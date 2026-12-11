namespace VoiceKit.Core;

/// <summary>Legacy single-effect selector, kept so settings.json files from earlier builds still load.</summary>
public enum GuitarEffect { Clean, Pitch, Vibrato, Chorus, Tremolo, Drive, Delay, Reverb }

/// <summary>
/// Insert slots for the guitar chain. Effects are always applied in the fixed pedalboard order
/// <c>Pitch → Boost → Drive → Cabinet → Vibrato → Chorus → Tremolo → Delay → Reverb</c>: dirt before
/// modulation, time effects last. Only Pitch (one STFT window) and Vibrato (8 ms delay line) add latency;
/// the rest are zero-latency, so enabling more of them does not make playing feel slower.
/// </summary>
[Flags]
public enum GuitarStages
{
    None = 0,
    Pitch = 1,
    /// <summary>Clean gain stage in front of Drive: turning Drive down and Boost up is the classic stack.</summary>
    Boost = 2,
    Drive = 4,
    Cabinet = 8,
    Vibrato = 16,
    Chorus = 32,
    Tremolo = 64,
    Delay = 128,
    Reverb = 256
}

/// <summary>
/// Guitar settings. The chain replaces the voice chain instead of adding to it: no vocoder, robot,
/// echo or calibrated pitch stage. The clean monitoring tap is taken before any DSP.
/// </summary>
public sealed record GuitarSettings
{
    public bool Enabled { get; init; }
    /// <summary>0 = settings written by the single-effect build; the chain is derived from <see cref="Effect"/>.</summary>
    public int ChainVersion { get; init; }
    public GuitarStages Stages { get; init; }
    /// <summary>Legacy single effect; only read while <see cref="ChainVersion"/> is 0.</summary>
    public GuitarEffect Effect { get; init; }

    /// <summary>Master dry/wet for the whole chain; 1 = all slots as configured.</summary>
    public double Mix { get; init; } = 1;
    /// <summary>STFT size used when the Pitch slot is active. Larger refuses transients better.</summary>
    public int WindowSize { get; init; } = 1024;
    public double PitchSemitones { get; init; }
    /// <summary>Peak-to-peak vibrato excursion in cents; 100 = one semitone wide.</summary>
    public double VibratoDepthCents { get; init; } = 25;
    public double VibratoRateHz { get; init; } = 5;
    public double ChorusRateHz { get; init; } = .8;
    public double ChorusDepthMs { get; init; } = 4;
    public double ChorusMix { get; init; } = .5;
    public double TremoloRateHz { get; init; } = 4.5;
    public double TremoloDepth { get; init; } = .6;
    public double Drive { get; init; } = .55;
    public double DriveMix { get; init; } = 1;
    /// <summary>Drive amount of the low-gain first stage, 0..1; it feeds Drive and Cabinet.</summary>
    public double Boost { get; init; } = .45;
    /// <summary>Output trim of the boost stage; the drive amount is what shapes the tone.</summary>
    public double BoostLevel { get; init; } = .8;
    /// <summary>Cabinet low-pass corner. Lower = darker and less fizzy.</summary>
    public double CabinetHz { get; init; } = 3800;
    public double DelayMs { get; init; } = 340;
    public double DelayFeedback { get; init; } = .28;
    public double DelayMix { get; init; } = .28;
    public double ReverbSize { get; init; } = .55;
    public double ReverbMix { get; init; } = .3;
    /// <summary>
    /// -80 dB disables the gate. The drive stage amplifies whatever is left above the threshold by roughly
    /// 20-30 dB, so set this just above the noise floor: every dB lower is noise pushed into distortion.
    /// </summary>
    public double GateThresholdDb { get; init; } = -60;
    /// <summary>
    /// Low cut before the gate and the chain, in Hz. 80-160 Hz removes rumble and desk noise; keeping it
    /// in front of the gate means the gate sees the instrument, not the room's low-frequency mud.
    /// </summary>
    public double HighPassHz { get; init; } = 80;
    public double InputGain { get; init; } = 1;
    public double OutputGain { get; init; } = 1;
    public bool MonitorProcessed { get; init; } = true;
    /// <summary>Second, undelayed copy in headphones. Off by default: two copies of a guitar flam audibly.</summary>
    public bool MonitorClean { get; init; }

    /// <summary>Slots that are actually running, after legacy migration and the master switch.</summary>
    public GuitarStages ActiveStages => !Enabled
        ? GuitarStages.None
        : ChainVersion >= 1 ? Stages : LegacyStage(Effect);

    /// <summary>Pitch is bypassed at 0 st instead of paying for a window that shifts nothing.</summary>
    public bool PitchActive => (ActiveStages & GuitarStages.Pitch) != 0 && Math.Abs(PitchSemitones) >= .05;

    /// <summary>Slots that will actually process audio: active slots minus the bypassed pitch stage.</summary>
    public GuitarStages RunningStages => PitchActive ? ActiveStages : ActiveStages & ~GuitarStages.Pitch;

    public static GuitarStages LegacyStage(GuitarEffect effect) => effect switch
    {
        GuitarEffect.Pitch => GuitarStages.Pitch,
        GuitarEffect.Vibrato => GuitarStages.Vibrato,
        GuitarEffect.Chorus => GuitarStages.Chorus,
        GuitarEffect.Tremolo => GuitarStages.Tremolo,
        // The old Drive was a bare waveshaper; pairing it with the cabinet keeps saved presets usable.
        GuitarEffect.Drive => GuitarStages.Drive | GuitarStages.Cabinet,
        GuitarEffect.Delay => GuitarStages.Delay,
        GuitarEffect.Reverb => GuitarStages.Reverb,
        _ => GuitarStages.None
    };

    public GuitarSettings Validated() => this with
    {
        ChainVersion = Math.Clamp(ChainVersion, 0, 1),
        Mix = Safe(Mix, 0, 1, 1),
        Stages = (GuitarStages)((int)Stages & (int)AllStages),
        WindowSize = GuitarLatency.NormalizeWindow(WindowSize),
        PitchSemitones = Safe(PitchSemitones, -12, 12, 0),
        VibratoDepthCents = Safe(VibratoDepthCents, 0, 400, 25),
        VibratoRateHz = Safe(VibratoRateHz, .5, 10, 5),
        ChorusRateHz = Safe(ChorusRateHz, .1, 4, .8),
        ChorusDepthMs = Safe(ChorusDepthMs, .5, 10, 4),
        ChorusMix = Safe(ChorusMix, 0, 1, .5),
        TremoloRateHz = Safe(TremoloRateHz, .5, 12, 4.5),
        TremoloDepth = Safe(TremoloDepth, 0, 1, .6),
        Drive = Safe(Drive, 0, 1, .55),
        DriveMix = Safe(DriveMix, 0, 1, 1),
        Boost = Safe(Boost, 0, 1, .45),
        BoostLevel = Safe(BoostLevel, 0, 1, .8),
        CabinetHz = Safe(CabinetHz, 1200, 9000, 3800),
        DelayMs = Safe(DelayMs, 20, 1200, 340),
        DelayFeedback = Safe(DelayFeedback, 0, .85, .28),
        DelayMix = Safe(DelayMix, 0, 1, .28),
        ReverbSize = Safe(ReverbSize, 0, .9, .55),
        ReverbMix = Safe(ReverbMix, 0, 1, .3),
        GateThresholdDb = Safe(GateThresholdDb, -80, -30, -60),
        HighPassHz = Safe(HighPassHz, 20, 400, 80),
        InputGain = Safe(InputGain, 0, 18, 1),
        OutputGain = Safe(OutputGain, 0, 2, 1),
        Effect = Enum.IsDefined(Effect) ? Effect : GuitarEffect.Clean
    };

    public const GuitarStages AllStages = GuitarStages.Pitch | GuitarStages.Boost | GuitarStages.Drive |
        GuitarStages.Cabinet | GuitarStages.Vibrato | GuitarStages.Chorus | GuitarStages.Tremolo |
        GuitarStages.Delay | GuitarStages.Reverb;

    private static double Safe(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>Latency the chain adds by itself, excluding driver, VB-CABLE and application buffering.</summary>
public static class GuitarLatency
{
    /// <summary>Fixed delay line used by vibrato: 8 ms at 48 kHz.</summary>
    public const int VibratoDelaySamples = 384;

    public static int NormalizeWindow(int size) => size switch { <= 768 => 512, <= 1536 => 1024, _ => 2048 };

    /// <summary>Latency of pitch and vibrato adds up; every other slot is zero-latency.</summary>
    public static int AlgorithmSamples(GuitarSettings settings)
    {
        var stages = settings.ActiveStages;
        int total = 0;
        if (settings.PitchActive) total += NormalizeWindow(settings.WindowSize);
        if ((stages & GuitarStages.Vibrato) != 0) total += VibratoDelaySamples;
        return total;
    }

    public static double Milliseconds(GuitarSettings settings) =>
        AlgorithmSamples(settings) * 1000.0 / SoundMixer.SampleRate;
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
