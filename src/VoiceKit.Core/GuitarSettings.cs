namespace VoiceKit.Core;

/// <summary>Guitar insert effects. Deliberately small: every stage is either zero-latency or a single STFT.</summary>
public enum GuitarEffect { Clean, Pitch, Vibrato, Chorus, Tremolo, Drive, Delay, Reverb }

/// <summary>
/// Guitar mode replaces the voice chain instead of adding to it: no vocoder, robot, echo or
/// calibrated pitch stage. The clean monitoring tap is taken before any DSP, so "clean" is sample-exact.
/// </summary>
public sealed record GuitarSettings
{
    public bool Enabled { get; init; }
    public GuitarEffect Effect { get; init; } = GuitarEffect.Clean;
    /// <summary>Dry/wet for insert effects; wet level for delay and reverb (dry is kept).</summary>
    public double Mix { get; init; } = 1;
    /// <summary>STFT size for PITCH only. Larger refuses transients better, smaller lowers latency.</summary>
    public int WindowSize { get; init; } = 1024;
    public double PitchSemitones { get; init; }
    /// <summary>Peak-to-peak vibrato excursion in cents; 100 = one semitone wide.</summary>
    public double VibratoDepthCents { get; init; } = 25;
    public double VibratoRateHz { get; init; } = 5;
    public double ChorusRateHz { get; init; } = .8;
    public double ChorusDepthMs { get; init; } = 4;
    public double TremoloRateHz { get; init; } = 4.5;
    public double TremoloDepth { get; init; } = .6;
    public double Drive { get; init; } = .35;
    public double DelayMs { get; init; } = 340;
    public double DelayFeedback { get; init; } = .28;
    public double ReverbSize { get; init; } = .55;
    /// <summary>-80 dB disables the gate; anything above closes on quiet input.</summary>
    public double GateThresholdDb { get; init; } = -70;
    public double InputGain { get; init; } = 1;
    /// <summary>Low-cut before the chain. 20 Hz is effectively off; 80-160 Hz removes boom/rumble.</summary>
    public double HighPassHz { get; init; } = 20;
    public double OutputGain { get; init; } = 1;
    public bool MonitorProcessed { get; init; } = true;
    /// <summary>Second, undelayed copy in headphones. Off by default: two copies of a guitar flam audibly.</summary>
    public bool MonitorClean { get; init; }

    public GuitarSettings Validated() => this with
    {
        Mix = Safe(Mix, 0, 1, 1),
        WindowSize = GuitarLatency.NormalizeWindow(WindowSize),
        PitchSemitones = Safe(PitchSemitones, -12, 12, 0),
        VibratoDepthCents = Safe(VibratoDepthCents, 0, 400, 25),
        VibratoRateHz = Safe(VibratoRateHz, .5, 10, 5),
        ChorusRateHz = Safe(ChorusRateHz, .1, 4, .8),
        ChorusDepthMs = Safe(ChorusDepthMs, .5, 10, 4),
        TremoloRateHz = Safe(TremoloRateHz, .5, 12, 4.5),
        TremoloDepth = Safe(TremoloDepth, 0, 1, .6),
        Drive = Safe(Drive, 0, 1, .35),
        DelayMs = Safe(DelayMs, 20, 1200, 340),
        DelayFeedback = Safe(DelayFeedback, 0, .85, .28),
        ReverbSize = Safe(ReverbSize, 0, .9, .55),
        GateThresholdDb = Safe(GateThresholdDb, -80, -30, -70),
        InputGain = Safe(InputGain, 0, 8, 1),
        HighPassHz = Safe(HighPassHz, 20, 400, 20),
        OutputGain = Safe(OutputGain, 0, 2, 1),
        Effect = Enum.IsDefined(Effect) ? Effect : GuitarEffect.Clean
    };

    private static double Safe(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>Microphone byte-format rules, kept free of NAudio so they can be unit-tested.</summary>
public static class CaptureFormat
{
    private static readonly Guid Float = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");

    /// <summary>Raw encoding is validated here; NAudio's extensible wrapper is unwrapped by the caller.</summary>
    public static (bool Floating, int Bits) Decode(int bits, bool ieeeFloat, bool pcm)
    {
        if (ieeeFloat)
        {
            if (bits != 32) throw new NotSupportedException($"Неподдерживаемый формат микрофона: float {bits} бит.");
            return (true, bits);
        }
        if (pcm && bits is 16 or 24 or 32) return (false, bits);
        throw new NotSupportedException($"Неподдерживаемый формат микрофона: {bits} бит.");
    }

    public static bool IsFloatSubFormat(Guid id) => id == Float;
    public static bool IsPcmSubFormat(Guid id) => id == Pcm;
}

/// <summary>Latency the chain adds by itself, excluding driver, VB-CABLE and application buffering.</summary>
public static class GuitarLatency
{
    /// <summary>Fixed delay line used by vibrato: 8 ms at 48 kHz.</summary>
    public const int VibratoDelaySamples = 384;

    public static int NormalizeWindow(int size) => size switch { <= 768 => 512, <= 1536 => 1024, _ => 2048 };

    public static int AlgorithmSamples(GuitarSettings settings)
    {
        if (!settings.Enabled) return 0;
        return settings.Effect switch
        {
            GuitarEffect.Pitch => NormalizeWindow(settings.WindowSize),
            GuitarEffect.Vibrato => VibratoDelaySamples,
            _ => 0
        };
    }

    public static double Milliseconds(GuitarSettings settings) =>
        AlgorithmSamples(settings) * 1000.0 / SoundMixer.SampleRate;
}
