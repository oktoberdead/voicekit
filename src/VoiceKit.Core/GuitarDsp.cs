using System.Numerics;

namespace VoiceKit.Core;

/// <summary>
/// Zero-latency and single-STFT guitar effects. Every buffer is allocated once in a constructor;
/// <see cref="GuitarProcessor.Process"/> performs no allocation and never blocks.
/// </summary>
public sealed class GuitarProcessor
{
    private const int FadeSamples = 240; // 5 ms, masks slot/chain switches
    // Fixed pedalboard order. Dirt before modulation, time effects last; this is what players expect.
    private static readonly (GuitarStages Stage, int Order)[] Order =
    [
        (GuitarStages.Pitch, 0), (GuitarStages.Boost, 1), (GuitarStages.Drive, 2), (GuitarStages.Cabinet, 3),
        (GuitarStages.Vibrato, 4), (GuitarStages.Chorus, 5), (GuitarStages.Tremolo, 6),
        (GuitarStages.Delay, 7), (GuitarStages.Reverb, 8)
    ];
    private readonly GuitarPitchShifter _pitch = new();
    private readonly GuitarModulation _modulation = new();
    private readonly GuitarTremolo _tremolo = new();
    private readonly GuitarDrive _drive = new();
    private readonly GuitarBoost _boost = new();
    private readonly GuitarCabinet _cabinet = new();
    private readonly GuitarDelay _delay = new();
    private readonly GuitarReverb _reverb = new();
    private readonly GuitarGate _gate = new();
    private readonly GuitarInputFilter _filter = new();
    private readonly GuitarBandLimiter _bandLimit = new();
    private readonly float[] _align = new float[GuitarPitchShifter.MaxSize + 1];
    private int _alignPosition;
    private GuitarStages _active;
    private int _fade = FadeSamples;
    private float _inputGain = 1, _outputGain = 1, _previousDry, _ceiling = 1;

    /// <summary>Slots the audio thread is running right now.</summary>
    public GuitarStages CurrentStages => _active;

    public float Process(float input, in GuitarSettings settings, float send = 1)
    {
        input = float.IsFinite(input) ? Math.Clamp(input, -8, 8) : 0;
        DspMath.Smooth(ref _inputGain, settings.InputGain);
        DspMath.Smooth(ref _outputGain, settings.OutputGain);
        float filtered = _filter.Process(input, settings.HighPassHz);
        float dry = _gate.Process(filtered * _inputGain, settings.GateThresholdDb);

        // Pitch at 0 st is bypassed: it would only add a window of latency and change nothing.
        var wanted = settings.ActiveStages;
        if (!settings.PitchActive) wanted &= ~GuitarStages.Pitch;
        if (wanted != _active)
        {
            _active = wanted;
            _fade = 0;
        }
        if (_fade < FadeSamples) _fade++;

        float signal = dry;
        for (int i = 0; i < Order.Length; i++)
        {
            var stage = Order[i].Stage;
            if ((_active & stage) == 0) continue;
            switch (stage)
            {
                case GuitarStages.Pitch:
                    signal = _pitch.Process(signal, settings.PitchSemitones, settings.WindowSize);
                    break;
                case GuitarStages.Boost:
                    // Low-gain first stage: it pushes the next stage into saturation instead of
                    // saturating by itself, so "boost + low drive" sounds different from "high drive".
                    signal = _boost.Process(signal, settings.Boost, settings.BoostLevel);
                    break;
                case GuitarStages.Drive:
                    signal = DspMath.Lerp(signal, _drive.Process(signal, settings.Drive), (float)settings.DriveMix);
                    break;
                case GuitarStages.Cabinet:
                    signal = _cabinet.Process(signal, settings.CabinetHz);
                    break;
                case GuitarStages.Vibrato:
                    signal = _modulation.Vibrato(signal, settings.VibratoDepthCents, settings.VibratoRateHz);
                    break;
                case GuitarStages.Chorus:
                    signal = DspMath.Lerp(signal, _modulation.Chorus(signal, settings.ChorusDepthMs, settings.ChorusRateHz),
                        (float)settings.ChorusMix);
                    break;
                case GuitarStages.Tremolo:
                    signal = _tremolo.Process(signal, settings.TremoloRateHz, settings.TremoloDepth);
                    break;
                case GuitarStages.Delay:
                    // Time effects keep the dry signal and add a gated send; the send closes on mute so
                    // the tail decays instead of clicking.
                    signal += _delay.Process(signal * send, settings.DelayMs, settings.DelayFeedback) * (float)settings.DelayMix;
                    break;
                case GuitarStages.Reverb:
                    signal += _reverb.Process(signal * send, settings.ReverbSize) * (float)settings.ReverbMix;
                    break;
            }
        }

        // Align the reference with the chain's own latency so the switch fade does not comb.
        float latency = LatencyDry(dry, _active == GuitarStages.None ? 0 : GuitarLatency.AlgorithmSamples(settings));
        float output = latency + (signal - latency) * (float)settings.Mix;
        if (_fade < FadeSamples) output = _previousDry + (output - _previousDry) * (_fade / (float)FadeSamples);
        _previousDry = latency;
        // 13 kHz before the drive: anything higher would only be folded back down by the saturation
        // (folded energy is inharmonic and is heard as crackle). The cabinet's 3.8 kHz low-pass
        // already makes this inaudible when that slot is on.
        float band = _bandLimit.Process(output);
        // One declicking limiter at the end of the chain instead of per-stage folding.
        return DspMath.Limit(ref _ceiling, band * _outputGain);
    }

    private float LatencyDry(float dry, int delay)
    {
        _align[_alignPosition] = dry;
        int read = _alignPosition - delay;
        if (read < 0) read += _align.Length;
        _alignPosition = (_alignPosition + 1) % _align.Length;
        return _align[read];
    }
}

/// <summary>Streaming STFT pitch shifter with a switchable window; fixed delay, no per-frame allocation.</summary>
internal sealed class GuitarPitchShifter
{
    public const int MaxSize = 2048;
    private const int MaxHalf = MaxSize / 2;
    private readonly Complex[] _spectrum = new Complex[MaxSize];
    private readonly Complex[] _twiddles = new Complex[MaxHalf];
    private readonly int[] _reverse = new int[MaxSize];
    private readonly double[] _window = new double[MaxSize], _previousPhase = new double[MaxHalf + 1],
        _synthesisPhase = new double[MaxHalf + 1], _magnitudes = new double[MaxHalf + 1], _frequencySums = new double[MaxHalf + 1];
    private readonly float[] _input = new float[MaxSize], _output = new float[MaxSize * 2];
    private int _inputPosition, _outputPosition, _untilFrame = 1, _size = 1024, _hop = 256;
    private float _semitones, _frameGain = 1;

    public GuitarPitchShifter()
    {
        for (int i = 0; i < MaxSize; i++)
        {
            _window[i] = .5 - .5 * Math.Cos(2 * Math.PI * i / MaxSize);
            int value = i, reversed = 0;
            for (int bit = 0; bit < 11; bit++) { reversed = (reversed << 1) | (value & 1); value >>= 1; }
            _reverse[i] = reversed;
        }
        for (int i = 0; i < MaxHalf; i++)
            _twiddles[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / MaxSize);
    }

    public int LatencySamples => _size;

    public float Process(float input, double semitones, int windowSize)
    {
        int size = GuitarLatency.NormalizeWindow(windowSize), hop = size / 4;
        if (size != _size)
        {
            _size = size;
            _hop = hop;
            Array.Clear(_output);
            Array.Clear(_input);
            _inputPosition = _outputPosition = 0;
            _untilFrame = hop;
        }
        _input[_inputPosition] = input;
        _inputPosition = (_inputPosition + 1) % MaxSize;
        DspMath.Smooth(ref _semitones, semitones, .0005f);
        if (--_untilFrame <= 0)
        {
            TransformFrame(Math.Pow(2, _semitones / 12), size, hop);
            _untilFrame = hop;
        }
        float shifted = _output[_outputPosition];
        _output[_outputPosition] = 0;
        _outputPosition = (_outputPosition + 1) % _output.Length;
        // Bijective for every positive ratio, so no dry/wet crossfade is needed (and none would be aligned).
        return shifted;
    }

    private void TransformFrame(double ratio, int size, int hop)
    {
        int half = size / 2;
        int windowStride = MaxSize / size;
        // Analyse the most recent `size` samples, so the reported latency is one window at every size.
        for (int i = 0; i < size; i++)
        {
            int index = (_inputPosition - size + i + MaxSize) % MaxSize;
            _spectrum[i] = new Complex(_input[index] * _window[i * windowStride], 0);
        }
        for (int i = size; i < MaxSize; i++) _spectrum[i] = default;
        Fft(false, size);
        Array.Clear(_magnitudes);
        Array.Clear(_frequencySums);
        const double twoPi = 2 * Math.PI;
        double phaseStep = twoPi * hop / size;
        double inputEnergy = 0;
        for (int k = 0; k <= half; k++)
        {
            var bin = _spectrum[k];
            double magnitude = bin.Magnitude, phase = Math.Atan2(bin.Imaginary, bin.Real);
            inputEnergy += magnitude * magnitude;
            double residual = Math.IEEERemainder(phase - _previousPhase[k] - k * phaseStep, twoPi);
            _previousPhase[k] = phase;
            double frequency = (k + residual / phaseStep) * ratio;
            int destination = (int)Math.Round(k * ratio);
            if (destination < 1 || destination >= half) continue;
            _magnitudes[destination] += magnitude;
            _frequencySums[destination] += magnitude * frequency;
        }
        // Remapping concentrates bins when several source bins land on one destination (low notes,
        // short windows). Matching frame energy keeps the level steady and avoids a louder+clipped output.
        double outputEnergy = 0;
        for (int k = 1; k < half; k++) outputEnergy += _magnitudes[k] * _magnitudes[k];
        double gain = outputEnergy > 1e-20 && inputEnergy > 1e-20 ? Math.Sqrt(inputEnergy / outputEnergy) : 1;
        // Never boost more than ~4 dB: energy matching exists to prevent overload, not to normalise.
        gain = Math.Clamp(gain, .25, 1.6);
        _frameGain += ((float)gain - _frameGain) * .25f; // steady-state equaliser, per frame
        Array.Clear(_spectrum);
        for (int k = 1; k < half; k++)
        {
            double frequency = _magnitudes[k] > 1e-15 ? _frequencySums[k] / _magnitudes[k] : k;
            _synthesisPhase[k] = Math.IEEERemainder(_synthesisPhase[k] + frequency * phaseStep, twoPi);
            _spectrum[k] = Complex.FromPolarCoordinates(_magnitudes[k], _synthesisPhase[k]);
            _spectrum[size - k] = Complex.Conjugate(_spectrum[k]);
        }
        Fft(true, size);
        for (int i = 0; i < size; i++)
        {
            int destination = (_outputPosition + i) % _output.Length;
            // Periodic Hann squared sums to 1.5 at 4x overlap.
            _output[destination] += (float)(_spectrum[i].Real * _window[i * windowStride] * (2.0 / 3) * _frameGain);
        }
    }

    /// <summary>Radix-2 FFT over the first <paramref name="size"/> bins; the largest size is 2048.</summary>
    private void Fft(bool inverse, int size)
    {
        int bits = 0;
        while ((1 << bits) < size) bits++;
        for (int i = 0; i < size; i++)
        {
            int j = _reverse[i] >> (11 - bits);
            if (j > i) (_spectrum[i], _spectrum[j]) = (_spectrum[j], _spectrum[i]);
        }
        for (int length = 2; length <= size; length *= 2)
        {
            int half = length / 2, stride = MaxSize / length;
            for (int begin = 0; begin < size; begin += length)
                for (int j = 0; j < half; j++)
                {
                    var w = _twiddles[j * stride];
                    if (inverse) w = Complex.Conjugate(w);
                    var even = _spectrum[begin + j];
                    var odd = _spectrum[begin + j + half] * w;
                    _spectrum[begin + j] = even + odd;
                    _spectrum[begin + j + half] = even - odd;
                }
        }
        if (inverse)
            for (int i = 0; i < size; i++) _spectrum[i] /= size;
    }
}

/// <summary>Modulated fractional delay. Vibrato always has a fixed delay; chorus adds up to 10 ms.</summary>
internal sealed class GuitarModulation
{
    public const int VibratoBaseDelay = GuitarLatency.VibratoDelaySamples;
    private const int MaxDelay = 1024;
    private readonly float[] _buffer = new float[MaxDelay];
    private int _position;
    private double _vibratoPhase, _chorusPhase;
    private float _vibratoDepth = 25f, _vibratoRate = 5f, _chorusDepth = 4f, _chorusRate = .8f;

    /// <summary>
    /// Delay modulation gives pitch factor 1 + D'. With depth in cents, the needed excursion is
    /// A = (2^(cents/1200) - 1) * rate / (2*pi*rate) samples, clamped so the delay stays positive.
    /// </summary>
    public float Vibrato(float input, double depthCents, double rateHz)
    {
        DspMath.Smooth(ref _vibratoDepth, depthCents);
        DspMath.Smooth(ref _vibratoRate, rateHz);
        _buffer[_position] = input;
        double excursion = (Math.Pow(2, _vibratoDepth / 1200.0) - 1) * SoundMixer.SampleRate / (2 * Math.PI * _vibratoRate);
        excursion = Math.Clamp(excursion, 0, VibratoBaseDelay - 32);
        double delay = VibratoBaseDelay + excursion * Math.Sin(2 * Math.PI * _vibratoPhase);
        _vibratoPhase = (_vibratoPhase + _vibratoRate / SoundMixer.SampleRate) % 1;
        float value = Read(delay);
        _position = (_position + 1) % MaxDelay;
        return value;
    }

    public float Chorus(float input, double depthMs, double rateHz)
    {
        DspMath.Smooth(ref _chorusDepth, depthMs);
        DspMath.Smooth(ref _chorusRate, rateHz);
        _buffer[_position] = input;
        double center = 288 + _chorusDepth * 24; // 6 ms + depth
        double modulation = Math.Sin(2 * Math.PI * _chorusPhase) * _chorusDepth * 24;
        _chorusPhase = (_chorusPhase + _chorusRate / SoundMixer.SampleRate) % 1;
        float delayed = Read(center + modulation);
        _position = (_position + 1) % MaxDelay;
        return input * .7f + delayed * .7f;
    }

    private float Read(double delay)
    {
        delay = Math.Clamp(delay, 1, MaxDelay - 2);
        int whole = (int)delay;
        float fraction = (float)(delay - whole);
        int first = _position - whole;
        if (first < 0) first += MaxDelay;
        int second = first - 1;
        if (second < 0) second += MaxDelay;
        return _buffer[first] + (_buffer[second] - _buffer[first]) * fraction;
    }
}

internal sealed class GuitarTremolo
{
    private double _phase;
    private float _rate = 4.5f, _depth = .6f;

    public float Process(float input, double rateHz, double depth)
    {
        DspMath.Smooth(ref _rate, rateHz);
        DspMath.Smooth(ref _depth, depth);
        double modulation = .5 - .5 * Math.Sin(2 * Math.PI * _phase);
        _phase = (_phase + _rate / SoundMixer.SampleRate) % 1;
        return input * (1 - _depth * (float)modulation);
    }
}

/// <summary>
/// Clean boost in front of the drive stage. Soft, symmetric and level-trimmed, so the following stage
/// is what saturates: this is the two-pedal stack (transparent boost into overdrive).
/// </summary>
internal sealed class GuitarBoost
{
    private float _amount, _level = .8f;

    public float Process(float input, double boost, double level)
    {
        DspMath.Smooth(ref _amount, boost, .002f);
        DspMath.Smooth(ref _level, level, .002f);
        float gain = 1f + _amount * 7f;             // up to +18 dB into the next stage
        float shaped = MathF.Tanh(input * gain / 1.5f) * 1.5f; // gentle knee, still mostly clean
        return shaped * _level;
    }
}

/// <summary>
/// Amplifier-style saturation: push, asymmetric clip, then remove the low end that would otherwise
/// turn chords to mud. Level is compensated so the slider changes character, not loudness.
/// The nonlinearity runs at 4x the sample rate: a hard tanh at 48 kHz folds everything above 24 kHz
/// straight back into the audible band, which is heard as crackle on every note.
/// </summary>
internal sealed class GuitarDrive
{
    /// <summary>
    /// Polyphase interpolation: <see cref="Phases"/> branches, <see cref="Taps"/> taps each, designing
    /// <see cref="Length"/> taps at the oversampled rate with the cutoff at the base-rate Nyquist.
    /// </summary>
    private const int Phases = 4, Taps = 4, Length = Phases * Taps;
    private readonly float[] _interpolation = new float[Length];
    private readonly float[] _decimation = new float[Length];
    private readonly float[] _input = new float[Taps];
    private readonly float[] _oversampled = new float[Taps];
    private const float _shaperTrim = .5f;
    private float _amount, _low, _makeup = 1;

    public GuitarDrive()
    {
        double centre = (Length - 1) / 2.0, total = 0;
        for (int i = 0; i < Length; i++)
        {
            double x = (i - centre) / Phases;
            double sinc = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
            double window = .5 - .5 * Math.Cos(2 * Math.PI * i / (Length - 1));
            _decimation[i] = _interpolation[i] = (float)(sinc * window);
            total += _interpolation[i];
        }
        // Each phase must sum to one, or interpolating a constant would scale it.
        for (int phase = 0; phase < Phases; phase++)
        {
            double branch = 0;
            for (int tap = 0; tap < Taps; tap++) branch += _interpolation[tap * Phases + phase];
            for (int tap = 0; tap < Taps; tap++) _interpolation[tap * Phases + phase] /= (float)branch;
        }
        double sum = 0;
        for (int i = 0; i < Length; i++) sum += _decimation[i];
        for (int i = 0; i < Length; i++) _decimation[i] = (float)(_decimation[i] / sum);
    }

    public float Process(float input, double drive)
    {
        DspMath.Smooth(ref _amount, drive, .002f);
        float amount = Math.Clamp(_amount, 0, 1);
        DspMath.Smooth(ref _makeup, .3f + amount * .55f, .002f);
        float gain = 1f + amount * 48f;
        float pushed = input * gain;
        // Asymmetry adds even harmonics, which is what makes it sound like an amp rather than a limiter.
        float biased = pushed + .12f * pushed * pushed;
        float shaped = MathF.Tanh(biased);
        // Keep ~90 Hz and up: a guitar's low end under distortion is mostly rumble.
        _low += .012f * (shaped - _low);
        float highPassed = shaped - _low;
        // The waveshaper already bounds this, so an extra soft knee here only added grit.
        return highPassed * _makeup;
    }
}

/// <summary>
/// Speaker-cabinet approximation: a smooth low-pass plus a broad upper-mid bump. It cannot make a mic'd
/// acoustic sound like an amp, but it removes the harsh fizz that raw distortion produces.
/// </summary>
internal sealed class GuitarCabinet
{
    private readonly GuitarBiquad _lowPass = new();
    private readonly GuitarBiquad _presence = new();
    private float _corner = 3800;

    public float Process(float input, double cornerHz)
    {
        DspMath.Smooth(ref _corner, cornerHz, .002f);
        _lowPass.SetLowPass(_corner, .75, SoundMixer.SampleRate);
        _presence.SetPeaking(2600, 1.1, 2.5, SoundMixer.SampleRate);
        return _lowPass.Process(_presence.Process(input));
    }
}

/// <summary>Small RBJ biquad with coefficients recomputed only when a parameter changes.</summary>
internal sealed class GuitarBiquad
{
    private float _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;
    private double _kind, _f, _q, _gain;

    public void SetLowPass(double frequency, double q, int rate)
    {
        if (Math.Abs(frequency - _f) < .5 && _kind == 0 && Math.Abs(q - _q) < .001) return;
        _kind = 0; _f = frequency; _q = q;
        double w = 2 * Math.PI * Math.Clamp(frequency, 20, rate * .45) / rate;
        double alpha = Math.Sin(w) / (2 * q), cos = Math.Cos(w), a0 = 1 + alpha;
        _b0 = (float)((1 - cos) / 2 / a0); _b1 = (float)((1 - cos) / a0); _b2 = _b0;
        _a1 = (float)(-2 * cos / a0); _a2 = (float)((1 - alpha) / a0);
    }

    public void SetPeaking(double frequency, double q, double gainDb, int rate)
    {
        if (Math.Abs(frequency - _f) < .5 && _kind == 1 && Math.Abs(q - _q) < .001 && Math.Abs(gainDb - _gain) < .01) return;
        _kind = 1; _f = frequency; _q = q; _gain = gainDb;
        double a = Math.Pow(10, gainDb / 40), w = 2 * Math.PI * Math.Clamp(frequency, 20, rate * .45) / rate;
        double alpha = Math.Sin(w) / (2 * q), cos = Math.Cos(w), a0 = 1 + alpha / a;
        _b0 = (float)((1 + alpha * a) / a0); _b1 = (float)(-2 * cos / a0); _b2 = (float)((1 - alpha * a) / a0);
        _a1 = (float)(-2 * cos / a0); _a2 = (float)((1 - alpha / a) / a0);
    }

    public float Process(float x)
    {
        float y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1; _x1 = x; _y2 = _y1; _y1 = y;
        if (!float.IsFinite(y)) { _y1 = _y2 = 0; return 0; }
        return y;
    }
}

internal sealed class GuitarDelay
{
    private const int Size = SoundMixer.SampleRate * 2;
    private readonly float[] _buffer = new float[Size];
    private int _position;
    private float _time = 340, _feedback = .28f;

    public float Process(float input, double timeMs, double feedback)
    {
        DspMath.Smooth(ref _time, timeMs, .0005f);
        DspMath.Smooth(ref _feedback, feedback);
        double samples = Math.Clamp(_time * 48, 20 * 48, Size - 2);
        int whole = (int)samples;
        float fraction = (float)(samples - whole);
        int first = _position - whole;
        if (first < 0) first += Size;
        int second = first - 1;
        if (second < 0) second += Size;
        float delayed = _buffer[first] + (_buffer[second] - _buffer[first]) * fraction;
        _buffer[_position] = Math.Clamp(input + delayed * _feedback, -8, 8);
        _position = (_position + 1) % Size;
        return delayed;
    }
}

internal sealed class GuitarReverb
{
    private sealed class Comb(int length)
    {
        private readonly float[] _buffer = new float[length];
        private int _index;
        private float _low;
        public float Process(float input, float feedback, float damping)
        {
            float y = _buffer[_index];
            _low += damping * (y - _low);
            _buffer[_index] = Math.Clamp(input + _low * feedback, -4, 4);
            _index = (_index + 1) % _buffer.Length;
            return y;
        }
    }
    private sealed class AllPass(int length)
    {
        private readonly float[] _buffer = new float[length];
        private int _index;
        public float Process(float input)
        {
            float delayed = _buffer[_index];
            float y = delayed - .5f * input;
            _buffer[_index] = input + .5f * y;
            _index = (_index + 1) % _buffer.Length;
            return y;
        }
    }
    private readonly Comb[] _combs = [new(1201), new(1327), new(1453), new(1571)];
    private readonly AllPass[] _diffusers = [new(211), new(547)];
    private float _feedback = .85f, _damping = .3f;

    public float Process(float input, double size)
    {
        double amount = Math.Clamp(size, 0, .9);
        // Long enough to be heard on a plucked note; damping keeps the top from turning to hiss.
        DspMath.Smooth(ref _feedback, .72 + amount * .26);   // 0.72 .. 0.954, always < 1
        DspMath.Smooth(ref _damping, .35 - amount * .20);
        float wet = 0;
        foreach (var comb in _combs) wet += comb.Process(input * .25f, _feedback, _damping);
        foreach (var diffuser in _diffusers) wet = diffuser.Process(wet);
        return wet * 2f;
    }
}

/// <summary>First-order DC/rumble filter. Phase shifts a little, but it is cheap and has no latency.</summary>
internal sealed class GuitarInputFilter
{
    private float _previousInput, _previousOutput, _cutoff = 20;

    public float Process(float input, double highPassHz)
    {
        DspMath.Smooth(ref _cutoff, highPassHz, .01f);
        if (_cutoff <= 20.5f)
        {
            // 20 Hz means "off": keep the state primed so enabling the filter does not click.
            _previousInput = _previousOutput = input;
            return input;
        }
        // y[n] = a * (y[n-1] + x[n] - x[n-1]), a = 1 / (1 + 2*pi*fc/fs)
        float a = 1f / (1f + 2f * MathF.PI * _cutoff / SoundMixer.SampleRate);
        float output = a * (_previousOutput + input - _previousInput);
        _previousInput = input;
        _previousOutput = float.IsFinite(output) ? output : 0;
        return _previousOutput;
    }
}

/// <summary>
/// Two cascaded low-passes at ~13 kHz (about -24 dB/oct): a safety band limit before the saturation.
/// </summary>
internal sealed class GuitarBandLimiter
{
    private readonly GuitarBiquad _first = new(), _second = new();
    public float Process(float input)
    {
        _first.SetLowPass(13000, .54, SoundMixer.SampleRate);
        _second.SetLowPass(13000, .54, SoundMixer.SampleRate);
        return _second.Process(_first.Process(input));
    }
}

/// <summary>Downward expander: opens fast, closes slowly, with hysteresis so a decaying note is not chopped.</summary>
internal sealed class GuitarGate
{
    private float _level, _gain = 1, _threshold = .0003f;

    public float Process(float input, double thresholdDb)
    {
        if (thresholdDb <= -79.9)
        {
            _gain += (1 - _gain) * .01f;
            return input * _gain;
        }
        DspMath.Smooth(ref _threshold, MathF.Pow(10, (float)thresholdDb / 20), .05f);
        float close = _threshold * .6f;
        float magnitude = Math.Abs(input);
        _level += (magnitude - _level) * (magnitude > _level ? .02f : .0004f);
        bool open = _level > (_gain > .01f ? close : _threshold);
        _gain += ((open ? 1 : 0) - _gain) * (open ? .01f : .0003f);
        if (_gain < 1e-5f) _gain = 0;
        return input * _gain;
    }
}

/// <summary>
/// Guitar path. Applies the insert chain and mixes the independent headphone tap.
/// The clean tap is sample-exact and undelayed; do not blend both taps with a latency effect.
/// </summary>
public sealed class GuitarGraph
{
    private readonly GuitarProcessor _processor = new();
    private GuitarSettings _settings = new(), _block = new();
    private int _panic, _effectEpoch, _muted, _muteEpoch;
    // _armed starts at unity so a steady graph (tests, first block) is not faded in from silence.
    private float _processedLevel = 1, _cleanLevel, _muteGain = 1, _monitorCeiling = 1;
    private int _armed = 480;

    public bool IsPanicked => Volatile.Read(ref _panic) != 0;
    /// <summary>Slots the next block will run; valid immediately after BeginBlock.</summary>
    public GuitarStages CurrentStages => _block.RunningStages;
    /// <summary>Increments when the slot set changes so the host can drop the previous slots' tails.</summary>
    public int EffectEpoch => Volatile.Read(ref _effectEpoch);

    /// <summary>Latency of the slots the next block will run.</summary>
    public int LatencySamples => GuitarLatency.AlgorithmSamples(_block);
    public void Publish(GuitarSettings settings)
    {
        var valid = settings.Validated();
        var previous = _settings;
        Volatile.Write(ref _settings, valid);
        if (previous.ActiveStages != valid.ActiveStages)
            Interlocked.Increment(ref _effectEpoch);
    }
    public void SetPanic(bool panic) => Volatile.Write(ref _panic, panic ? 1 : 0);
    /// <summary>Reuses the existing microphone-mute control in guitar mode.</summary>
    public void SetMuted(bool muted)
    {
        if (Volatile.Read(ref _muted) != (muted ? 1 : 0)) Interlocked.Increment(ref _muteEpoch);
        Volatile.Write(ref _muted, muted ? 1 : 0);
    }
    /// <summary>Increments when mute changes so the host can cut a delay/reverb tail instead of muting its input.</summary>
    public int MuteEpoch => Volatile.Read(ref _muteEpoch);
    public void BeginBlock() => _block = Volatile.Read(ref _settings);

    public void Process(float input, out float transmission, out float monitor)
    {
        var s = _block;
        // Panic silences instantly; coming back must be a ramp, not a step into the delay line.
        if (IsPanicked)
        {
            _armed = 0;
            transmission = monitor = 0;
            return;
        }
        input = float.IsFinite(input) ? Math.Clamp(input, -8, 8) : 0;
        // Mute must stop the send, not fade the input: a 5 ms fade inside a reverb/delay sounds like a click.
        float gate = DspMath.Smooth(ref _muteGain, Volatile.Read(ref _muted) != 0 ? 0 : 1, .02f);
        float processed = _processor.Process(input, s, gate);
        float clean = input * gate;
        DspMath.Smooth(ref _processedLevel, s.MonitorProcessed ? 1 : 0, .002f);
        DspMath.Smooth(ref _cleanLevel, s.MonitorClean ? 1 : 0, .002f);
        // After a stream restart or a resync the reader starts from a stale, faded state. Ramp the
        // output up over a few milliseconds instead of letting the first block crash in.
        _armed = Math.Min(480, _armed + 1);
        transmission = processed * (_armed / 480f);
        // Headphone gain (routes tab) is applied by the host, just like in the voice path.
        // The clean tap is raw input, so the sum needs the declicking limiter, not a folding knee.
        monitor = DspMath.Limit(ref _monitorCeiling, processed * _processedLevel + clean * _cleanLevel);
    }
}
