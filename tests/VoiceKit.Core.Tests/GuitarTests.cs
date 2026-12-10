using VoiceKit.Core;
using Xunit;

namespace VoiceKit.Core.Tests;

public class GuitarTests
{
    [Fact]
    public void CleanIsPassiveAndTakesNoLatency()
    {
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Clean, GateThresholdDb = -80 });
        graph.BeginBlock();
        for (int i = 0; i < 4800; i++)
        {
            float input = .25f * MathF.Sin(i * .02f);
            graph.Process(input, out float transmission, out _);
            Assert.Equal(input, transmission, 4f);
        }
        Assert.Equal(0, GuitarLatency.AlgorithmSamples(new() { Enabled = true, Effect = GuitarEffect.Clean }));
    }

    [Theory]
    [InlineData(GuitarEffect.Vibrato)]
    [InlineData(GuitarEffect.Chorus)]
    [InlineData(GuitarEffect.Tremolo)]
    [InlineData(GuitarEffect.Drive)]
    [InlineData(GuitarEffect.Delay)]
    [InlineData(GuitarEffect.Reverb)]
    [InlineData(GuitarEffect.Pitch)]
    public void EveryEffectStaysFiniteAndBounded(GuitarEffect effect)
    {
        var graph = new GuitarGraph();
        graph.Publish(new()
        {
            Enabled = true, Effect = effect, InputGain = 8, OutputGain = 2, Mix = 1,
            Drive = 1, DelayFeedback = .85, ReverbSize = .9, PitchSemitones = 12,
            MonitorClean = true, MonitorProcessed = true
        });
        graph.BeginBlock();
        for (int i = 0; i < 96000; i++)
        {
            float input = i % 4093 == 0 ? float.NaN : 4 * MathF.Sin(i * .017f);
            graph.Process(input, out float transmission, out float monitor);
            Assert.True(float.IsFinite(transmission) && float.IsFinite(monitor));
            Assert.InRange<float>(transmission, -.991f, .991f);
            Assert.InRange<float>(monitor, -.991f, .991f);
        }
    }

    [Fact]
    public void GuitarModeIgnoresAllVoiceEffects()
    {
        // Unlike the voice graph, the guitar graph has no way to reach the vocoder/robot/echo chain:
        // the clean tap plus zero-latency effects must reproduce a plain sine.
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Clean, GateThresholdDb = -80, OutputGain = 1 });
        graph.BeginBlock();
        double energy = 0;
        for (int i = 0; i < 48000; i++)
        {
            graph.Process(.25f * MathF.Sin(2 * MathF.PI * 196 * i / SoundMixer.SampleRate), out float output, out _);
            if (i > 1000) energy += output * output;
        }
        Assert.InRange(energy, 48000 * .25 * .25 * .5 * .85, 48000 * .25 * .25 * .5 * 1.15);
    }

    [Fact]
    public void PanicAndMuteSilenceBothTaps()
    {
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Delay, MonitorProcessed = true, MonitorClean = true });
        graph.BeginBlock();
        for (int i = 0; i < 20000; i++) graph.Process(.4f, out _, out _);
        graph.SetPanic(true);
        graph.BeginBlock();
        for (int i = 0; i < 2000; i++)
        {
            graph.Process(.4f, out float transmission, out float monitor);
            Assert.Equal(0, transmission);
            Assert.Equal(0, monitor);
        }
        graph.SetPanic(false);
        graph.SetMuted(true);
        graph.BeginBlock();
        for (int i = 0; i < 20000; i++) graph.Process(.4f, out _, out _);
        graph.Process(.4f, out float muted, out float mutedMonitor);
        Assert.InRange(Math.Abs(muted), 0, .001);
        Assert.InRange(Math.Abs(mutedMonitor), 0, .001);
    }

    [Fact]
    public void PitchShifterKeepsReportedLatencyForEveryWindow()
    {
        foreach (int size in new[] { 512, 1024, 2048 })
        {
            var settings = new GuitarSettings { Enabled = true, Effect = GuitarEffect.Pitch, WindowSize = size };
            Assert.Equal(size, GuitarLatency.AlgorithmSamples(settings));
            Assert.InRange(GuitarLatency.Milliseconds(settings), 10.6, 42.7);
        }
    }

    [Fact]
    public void PitchShifterRaisesFrequencyByAnOctave()
    {
        var processor = new GuitarProcessor();
        var settings = new GuitarSettings
        {
            Enabled = true, Effect = GuitarEffect.Pitch, PitchSemitones = 12, WindowSize = 512, GateThresholdDb = -80
        };
        var output = new float[SoundMixer.SampleRate];
        for (int i = 0; i < output.Length; i++)
            output[i] = processor.Process((float)Math.Sin(2 * Math.PI * 220 * i / SoundMixer.SampleRate) * .3f, settings);
        // Skip the start-up ramp; estimate from positive-going zero crossings.
        int count = 0;
        int start = 9600, end = 38400;
        for (int i = start + 1; i < end; i++)
            if (output[i - 1] <= 0 && output[i] > 0) count++;
        double hz = count * (double)SoundMixer.SampleRate / (end - start);
        Assert.InRange(hz, 410, 470);
        Assert.Equal(512, GuitarLatency.AlgorithmSamples(settings));
        Assert.Equal(512 * 1000.0 / SoundMixer.SampleRate, GuitarLatency.Milliseconds(settings), 3);
    }

    [Fact]
    public void VibratoDelayExcursionMatchesRequestedCents()
    {
        static double Excursion(double cents, double rateHz) =>
            (Math.Pow(2, cents / 1200.0) - 1) * SoundMixer.SampleRate / (2 * Math.PI * rateHz);
        // The DSP clamps the excursion so the delay stays positive; the test asserts the same bound.
        // 400 cents at 5 Hz needs ~397 samples, above the 352 limit, so the top of the UI range is
        // deliberately compressed rather than letting the delay line wrap.
        Assert.InRange(Excursion(25, 5), 0, GuitarLatency.VibratoDelaySamples - 32);
        Assert.InRange(Excursion(100, 5), 0, GuitarLatency.VibratoDelaySamples - 32);
        Assert.True(Excursion(400, 5) > GuitarLatency.VibratoDelaySamples - 32);
        Assert.Equal(384, GuitarLatency.VibratoDelaySamples);
        Assert.Equal(8, GuitarLatency.VibratoDelaySamples * 1000.0 / SoundMixer.SampleRate, 3);
    }

    [Fact]
    public void GateClosesOnSilenceAndReopensOnSignal()
    {
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Clean, GateThresholdDb = -50, InputGain = 1 });
        graph.BeginBlock();
        float quiet = 1;
        for (int i = 0; i < 24000; i++) graph.Process(.0005f * MathF.Sin(i * .1f), out quiet, out _);
        Assert.InRange(Math.Abs(quiet), 0, .001);
        float loud = 0;
        for (int i = 0; i < 24000; i++) graph.Process(.4f * MathF.Sin(i * .1f), out loud, out _);
        Assert.True(Math.Abs(loud) > .1f);
    }

    [Fact]
    public void GuitarSettingsAndModeSurviveSettingsRoundTrip()
    {
        var settings = new AppSettings { Guitar = new() { Enabled = true, Effect = GuitarEffect.Delay, DelayMs = 420, MonitorClean = true } };
        string json = System.Text.Json.JsonSerializer.Serialize(settings,
            new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        var restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json,
            new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        Assert.True(restored.Guitar.Enabled);
        Assert.Equal(GuitarEffect.Delay, restored.Guitar.Effect);
        Assert.Equal(420, restored.Guitar.DelayMs);
        Assert.True(restored.Guitar.MonitorClean);
        Assert.True(restored.Audio.Effects.Enabled); // voice defaults untouched by guitar mode
    }

    [Fact]
    public void HighPassRemovesRumbleButKeepsTheGuitar()
    {
        var processor = new GuitarProcessor();
        var settings = new GuitarSettings
        {
            Enabled = true, Effect = GuitarEffect.Clean, GateThresholdDb = -80, HighPassHz = 120
        };
        // Run long enough for the filter and its smoothing to settle, then measure a 50 Hz rumble
        // and a 196 Hz note (low G on the guitar).
        double energy(double hz)
        {
            var stage = new GuitarProcessor();
            double sum = 0;
            for (int i = 0; i < 96000; i++)
            {
                float y = stage.Process((float)(.3 * Math.Sin(2 * Math.PI * hz * i / SoundMixer.SampleRate)), settings);
                if (i > 48000) sum += y * y;
            }
            return sum;
        }
        double rumble = energy(50), note = energy(196);
        double reference = 96000 * .3 * .3 * .5;
        // One-pole at 120 Hz leaves ~64% of a 196 Hz sine but only ~15% of a 50 Hz rumble.
        Assert.True(rumble < reference * .25, $"50 Hz should be attenuated, energy {rumble}");
        Assert.True(note > reference * .40, $"196 Hz should pass, energy {note}");
    }

    [Fact]
    public void MuteAndEffectChangesAreObservableForTailFlush()
    {
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Delay });
        int start = graph.MuteEpoch;
        graph.SetMuted(true);
        Assert.Equal(start + 1, graph.MuteEpoch);
        graph.SetMuted(true); // idempotent, no spurious tail flush
        Assert.Equal(start + 1, graph.MuteEpoch);
        graph.SetMuted(false);
        Assert.Equal(start + 2, graph.MuteEpoch);
    }

    [Fact]
    public void SettingsAreClampedInsteadOfThrowing()
    {
        var settings = new GuitarSettings
        {
            WindowSize = 777, PitchSemitones = 99, Mix = double.NaN, GateThresholdDb = -500,
            DelayFeedback = 4, Effect = (GuitarEffect)42
        }.Validated();
        Assert.Equal(1024, settings.WindowSize);
        Assert.Equal(12, settings.PitchSemitones);
        Assert.Equal(1, settings.Mix);
        Assert.Equal(-80, settings.GateThresholdDb);
        Assert.Equal(.85, settings.DelayFeedback);
        Assert.Equal(GuitarEffect.Clean, settings.Effect);
        Assert.Equal(512, GuitarLatency.NormalizeWindow(1));
        Assert.Equal(2048, GuitarLatency.NormalizeWindow(4096));
        Assert.Equal(21.333, GuitarLatency.Milliseconds(new() { Enabled = true, Effect = GuitarEffect.Pitch, WindowSize = 1024 }), 2);
        Assert.Equal(0, GuitarLatency.Milliseconds(new() { Enabled = false, Effect = GuitarEffect.Pitch }));
    }

    [Fact]
    public void PublishRaisesEpochOnlyWhenTheEffectChanges()
    {
        var graph = new GuitarGraph();
        int before = graph.EffectEpoch;
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Chorus, ChorusDepthMs = 3 });
        Assert.Equal(before + 1, graph.EffectEpoch);
        int afterSwitch = graph.EffectEpoch;
        graph.Publish(new() { Enabled = true, Effect = GuitarEffect.Chorus, ChorusDepthMs = 8 });
        Assert.Equal(afterSwitch, graph.EffectEpoch);
        graph.Publish(new() { Enabled = false, Effect = GuitarEffect.Chorus });
        Assert.Equal(afterSwitch + 1, graph.EffectEpoch);
    }
}
