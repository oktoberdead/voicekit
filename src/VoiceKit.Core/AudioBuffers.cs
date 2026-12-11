namespace VoiceKit.Core;

/// <summary>One producer, one consumer. Full buffers drop NEW data; only the consumer advances read.</summary>
public sealed class SpscAudioBuffer
{
    private readonly float[] _data;
    private long _read, _write, _dropped;
    public SpscAudioBuffer(int capacity)
    {
        if (capacity < 4) throw new ArgumentOutOfRangeException(nameof(capacity));
        _data = new float[capacity];
    }
    public int Capacity => _data.Length;
    public int Count => (int)Math.Clamp(Volatile.Read(ref _write) - Volatile.Read(ref _read), 0, _data.Length);
    public long DroppedSamples => Interlocked.Read(ref _dropped);
    public bool Write(float sample)
    {
        long w = _write;
        if (w - Volatile.Read(ref _read) >= _data.Length)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }
        _data[(int)(w % _data.Length)] = float.IsFinite(sample) ? sample : 0;
        Volatile.Write(ref _write, w + 1);
        return true;
    }
    // Consumer-only methods; Peek requires offset < Count.
    public float Peek(int offset) => _data[(int)((_read + offset) % _data.Length)];
    public void Advance(int samples)
    {
        if (samples < 0 || samples > Count) throw new ArgumentOutOfRangeException(nameof(samples));
        Volatile.Write(ref _read, _read + samples);
    }
}

/// <summary>Bounded, fractional reader with slow occupancy feedback for independent device clocks.</summary>
public sealed class AdaptiveReader
{
    /// <summary>
    /// Largest resampling offset used to correct drift: 0.1% = 1.7 cents, which is inaudible and enough
    /// for any real device clock (they differ by a few hundred ppm at most).
    /// </summary>
    private const double CorrectionRate = .001;
    /// <summary>How fast the offset itself may move, per sample (1.7 cents over ~50 ms).</summary>
    private const double SlewLimit = 9.4e-7;
    /// <summary>
    /// Correction only starts when the average fill leaves +/-25% of the target and stops at +/-10%.
    /// Dead band plus hysteresis is what makes a steady clock settle at exactly zero correction instead
    /// of chasing the packet sawtooth, which is what modulated the pitch.
    /// </summary>
    private const double DeadBand = .25;

    private readonly SpscAudioBuffer _buffer;
    private readonly double _baseRatio;
    private readonly int _target, _maxLag;
    /// <summary>Samples in the fill average: 6000 at 48 kHz is 0.125 s.</summary>
    private const int FillWindow = 6000;
    private double _fraction, _fill, _correction;
    private int _fillSamples = 1, _correctionDirection;
    private bool _ready;
    private float _last;
    private int _fade, _starved;
    private bool _started, _resumeSilent;
    private long _underruns, _resyncs, _seenDrops;
    public AdaptiveReader(SpscAudioBuffer buffer, int inputRate, int outputRate, int targetSamples)
    {
        if (inputRate <= 0 || outputRate <= 0 || targetSamples < 2 || targetSamples * 4 >= buffer.Capacity)
            throw new ArgumentOutOfRangeException(nameof(targetSamples));
        _buffer = buffer;
        _baseRatio = (double)inputRate / outputRate;
        _target = targetSamples;
        _maxLag = targetSamples * 4;
        _fill = targetSamples;
    }
    public long Underruns => Interlocked.Read(ref _underruns);
    public long Resyncs => Interlocked.Read(ref _resyncs);
    public double CorrectionPpm => Volatile.Read(ref _correction) * 1_000_000;
    public float Read()
    {
        // Fill as it was *before* this sample was consumed: measuring after the read makes every level
        // look one sample low, and the servo then settles with a permanent +2.5% ratio error (a
        // quarter-tone sharp, which is exactly what the wobble fix initially produced).
        int count = _buffer.Count;
        // The servo scales its output by 50 and integrates, so the fill estimate must be a long running
        // mean (0.125 s). A one-pole update turns the sawtooth of the packet arrival into pitch
        // modulation, and the loop then latches at its correction limit.
        if (_fillSamples < FillWindow) _fillSamples++;
        _fill += (count - _fill) / _fillSamples;
        long dropped = _buffer.DroppedSamples;
        if (dropped != _seenDrops)
        {
            // After a stalled consumer, a full ring contains old audio, not the latest packet.
            // Discard it entirely and prefill with fresh capture instead of replaying history.
            _seenDrops = dropped;
            _buffer.Advance(count);
            _ready = false;
            _fraction = 0;
            _fill = _target;
            _resumeSilent = _started;
            _fade = 0;
            Interlocked.Increment(ref _resyncs);
            return _last *= .98f;
        }
        if (count > _maxLag)
        {
            // Safety valve only (4x the target backlog): drop the oldest audio, but keep the output
            // ramp where it is instead of fading back in from silence.
            _buffer.Advance(count - _target);
            count = _target;
            _fraction = 0;
            _fill = _target;
            Interlocked.Increment(ref _resyncs);
        }
        if (!_ready)
        {
            if (count < _target)
            {
                // Filling at startup is not a dropout; starving after playback started is.
                _fade = 0;
                if (_started && _starved++ == 480) Interlocked.Increment(ref _underruns);
                return _last *= .98f;
            }
            _ready = true;
            // Only a real gap (underrun or discarded backlog) fades back in; a slow capture callback
            // must not cost 5 ms of silence every time it happens, and the first block is silent already.
            _fade = _resumeSilent || !_started ? 0 : 240;
            _resumeSilent = false;
            _fraction = 0;
        }
        // Correct drift by resampling, but only as much as the average fill demands: a steady clock
        // ends up at exactly zero offset. Even a few percent of pitch modulation is heard as a wobble
        // ("a frightened sheep"), so the offset never exceeds 0.1% and moves slowly.
        double error = (_fill - _target) / _target;
        if (error > DeadBand) _correctionDirection = 1;
        else if (error < -DeadBand) _correctionDirection = -1;
        else if (Math.Abs(error) < DeadBand * .4) _correctionDirection = 0;
        double wanted = _correctionDirection * CorrectionRate;
        _correction += Math.Clamp(wanted - _correction, -SlewLimit, SlewLimit);
        // Never snap the read position here. In shared mode both devices run on the same audio engine
        // clock, so drift is tiny and the 0.1% range covers it; a hard resync would drop a whole packet,
        // which is heard as a click. Only the 4x-target safety valve above is allowed to discard audio.
        double correction = _correction;
        Volatile.Write(ref _correction, correction);
        double step = _baseRatio * (1 + correction);
        // Do not advance the read position until the sample is actually available. Advancing and then
        // returning silence skips audio, which is exactly what a dropout sounds like.
        int advance = (int)(_fraction + step);
        if (count < advance + 1)
        {
            // Underrun: hold the last sample, fade it down, and count it only when the starved state
            // persists for a while, so a single short tap is not reported as an audible dropout.
            _fade = 0;
            _resumeSilent = true;
            if (_started && _starved++ == 480) Interlocked.Increment(ref _underruns);
            return _last *= .98f;
        }
        _starved = 0;
        _started = true;
        float value = _buffer.Peek(0) + (_buffer.Peek(1) - _buffer.Peek(0)) * (float)_fraction;
        _fraction += step;
        _buffer.Advance((int)_fraction);
        _fraction -= (int)_fraction;
        float ramp = Math.Min(1, ++_fade / 240f);
        _last += ramp * (value - _last);
        return _last;
    }
}

public sealed class SpscQueue<T> where T : struct
{
    private readonly T[] _items;
    private long _read, _write;
    public SpscQueue(int capacity) => _items = new T[capacity];
    public bool TryEnqueue(T item)
    {
        long w = _write;
        if (w - Volatile.Read(ref _read) >= _items.Length) return false;
        _items[(int)(w % _items.Length)] = item;
        Volatile.Write(ref _write, w + 1);
        return true;
    }
    public bool TryDequeue(out T item)
    {
        long r = _read;
        if (r == Volatile.Read(ref _write)) { item = default; return false; }
        int i = (int)(r % _items.Length);
        item = _items[i];
        _items[i] = default;
        Volatile.Write(ref _read, r + 1);
        return true;
    }
}
