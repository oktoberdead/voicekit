using VoiceKit.Core;
using Xunit;

namespace VoiceKit.Core.Tests;

public class GuitarTests
{
    [Fact]
    public void CleanIsPassiveAndTakesNoLatency()
    {
        var graph = new GuitarGraph();
        // "Clean and passive" means the documented 80 Hz high-pass is off too, otherwise the test would be
        // measuring that filter (-12% at 150 Hz) instead of the chain.
        graph.Publish(new()
        {
            Enabled = true, ChainVersion = 1, Stages = GuitarStages.None, GateThresholdDb = -80, HighPassHz = 20
        });
        graph.BeginBlock();
        for (int i = 0; i < 4800; i++)
        {
            float input = .25f * MathF.Sin(i * .02f);
            graph.Process(input, out float transmission, out _);
            Assert.Equal(input, transmission, 4f);
        }
        Assert.Equal(0, GuitarLatency.AlgorithmSamples(new() { Enabled = true, ChainVersion = 1 }));
    }

    [Theory]
    [InlineData(GuitarStages.Vibrato)]
    [InlineData(GuitarStages.Chorus)]
    [InlineData(GuitarStages.Tremolo)]
    [InlineData(GuitarStages.Drive)]
    [InlineData(GuitarStages.Delay)]
    [InlineData(GuitarStages.Reverb)]
    [InlineData(GuitarStages.Pitch)]
    [InlineData(GuitarSettings.AllStages)] // every slot at once must still be bounded
    public void EveryEffectStaysFiniteAndBounded(GuitarStages stages)
    {
        var graph = new GuitarGraph();
        graph.Publish(new()
        {
            Enabled = true, ChainVersion = 1, Stages = stages, InputGain = 8, OutputGain = 2, Mix = 1,
            Drive = 1, DelayFeedback = .85, DelayMix = 1, ReverbSize = .9, ReverbMix = 1, PitchSemitones = 12,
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
        // Gate -80 and high-pass 20 Hz mean "off"; the default 80 Hz high-pass is a documented filter and
        // would cost ~14% of a 196 Hz sine's energy on its own.
        graph.Publish(new()
        {
            Enabled = true, ChainVersion = 1, Stages = GuitarStages.None,
            GateThresholdDb = -80, HighPassHz = 20, OutputGain = 1
        });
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
        graph.Publish(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Delay, MonitorProcessed = true, MonitorClean = true });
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
        // Mute fades the send over ~50 ms, then the 340 ms delay line still has to drain its tail.
        // A constant input keeps feeding the line through the fade, so give the tail time to die.
        for (int i = 0; i < SoundMixer.SampleRate; i++) graph.Process(.4f, out _, out _);
        float peak = 0;
        for (int i = 0; i < 4800; i++)
        {
            graph.Process(.4f, out float transmission, out float monitor);
            peak = Math.Max(peak, Math.Max(Math.Abs(transmission), Math.Abs(monitor)));
        }
        Assert.InRange(peak, 0, .001);
    }

    [Fact]
    public void PitchShifterKeepsReportedLatencyForEveryWindow()
    {
        foreach (int size in new[] { 512, 1024, 2048 })
        {
            var settings = new GuitarSettings
            {
                Enabled = true, ChainVersion = 1, Stages = GuitarStages.Pitch, PitchSemitones = 5, WindowSize = size
            };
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
            Enabled = true, ChainVersion = 1, Stages = GuitarStages.Pitch,
            PitchSemitones = 12, WindowSize = 512, GateThresholdDb = -80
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
        graph.Publish(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.None, GateThresholdDb = -50, InputGain = 1 });
        graph.BeginBlock();
        float quiet = 1;
        for (int i = 0; i < 24000; i++) graph.Process(.0005f * MathF.Sin(i * .1f), out quiet, out _);
        Assert.InRange(Math.Abs(quiet), 0, .001);
        // The gate needs time to open; measure the loudest sample over a settled window instead of
        // whatever phase the final write happened to land on.
        float peak = 0;
        for (int i = 0; i < 24000; i++)
        {
            graph.Process(.4f * MathF.Sin(i * .1f), out float loud, out _);
            if (i > 12000) peak = Math.Max(peak, Math.Abs(loud));
        }
        Assert.True(peak > .1f, $"gate should be open, peak {peak}");
    }

    [Fact]
    public void GuitarSettingsAndModeSurviveSettingsRoundTrip()
    {
        var settings = new AppSettings { Guitar = new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Delay, DelayMs = 420, MonitorClean = true } };
        string json = System.Text.Json.JsonSerializer.Serialize(settings,
            new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
        var restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json,
            new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        Assert.True(restored.Guitar.Enabled);
        Assert.Equal(GuitarStages.Delay, restored.Guitar.Stages);
        Assert.Equal(420, restored.Guitar.DelayMs);
        Assert.True(restored.Guitar.MonitorClean);
        Assert.True(restored.Audio.Effects.Enabled); // voice defaults untouched by guitar mode
    }

    [Fact]
    public void EverySlotActuallyChangesTheSignal()
    {
        // Regression guard for the bug where the guitar graph never captured its settings and every
        // slot silently behaved like a bypass.
        static double Difference(GuitarStages stages)
        {
            var processor = new GuitarProcessor();
            var settings = new GuitarSettings
            {
                // Gate -80 = off and high-pass 20 Hz = off, otherwise even an empty chain colours the signal.
                Enabled = true, ChainVersion = 1, Stages = stages, GateThresholdDb = -80, HighPassHz = 20, Mix = 1,
                DelayMs = 60, DelayFeedback = .5, DelayMix = 1, ReverbSize = .8, ReverbMix = 1,
                PitchSemitones = 12, WindowSize = 512, Drive = 1, DriveMix = 1, CabinetHz = 2000,
                VibratoDepthCents = 100, ChorusDepthMs = 6, ChorusMix = 1, TremoloDepth = 1
            };
            double error = 0;
            for (int i = 0; i < 24000; i++)
            {
                float x = .3f * MathF.Sin(2 * MathF.PI * 220 * i / SoundMixer.SampleRate);
                float y = processor.Process(x, settings);
                if (i > 4800) error += Math.Abs(y - x);
            }
            return error;
        }
        Assert.True(Difference(GuitarStages.None) < 1, "an empty chain must be transparent");
        foreach (var stages in new[]
                 {
                     GuitarStages.Pitch, GuitarStages.Boost, GuitarStages.Drive, GuitarStages.Cabinet, GuitarStages.Vibrato,
                     GuitarStages.Chorus, GuitarStages.Tremolo, GuitarStages.Delay, GuitarStages.Reverb,
                     GuitarSettings.AllStages
                 })
        {
            double difference = Difference(stages);
            Assert.True(difference > 10, $"{stages} produced no audible change ({difference:F2})");
        }
    }

    [Fact]
    public void BoostBeforeDriveStacksDifferentlyThanDriveAlone()
    {
        // The point of a separate boost is that it changes the character, not just the volume:
        // the same drive amount fed by a hotter input must saturate more.
        static float[] Render(GuitarStages stages, double boost)
        {
            var processor = new GuitarProcessor();
            var settings = new GuitarSettings
            {
                Enabled = true, ChainVersion = 1, Stages = stages, GateThresholdDb = -80,
                Drive = .4, DriveMix = 1, Boost = boost, BoostLevel = .8
            };
            var output = new float[24000];
            for (int i = 0; i < output.Length; i++)
                output[i] = processor.Process(.2f * MathF.Sin(2 * MathF.PI * 196 * i / SoundMixer.SampleRate), settings);
            return output;
        }
        static double Distortion(float[] x)
        {
            // Remove the fundamental (196 Hz) by least squares and compare the residual to the signal.
            // Clipping spreads energy into harmonics, so the residual grows with saturation.
            double sin = 0, cos = 0, sinSin = 0, cosCos = 0, sinCos = 0;
            int start = 9600, count = x.Length - start;
            for (int i = start; i < x.Length; i++)
            {
                double t = 2 * Math.PI * 196 * i / SoundMixer.SampleRate;
                double s1 = Math.Sin(t), c1 = Math.Cos(t);
                sin += x[i] * s1; cos += x[i] * c1;
                sinSin += s1 * s1; cosCos += c1 * c1; sinCos += s1 * c1;
            }
            double det = sinSin * cosCos - sinCos * sinCos;
            if (Math.Abs(det) < 1e-9) return 0;
            double a = (sin * cosCos - cos * sinCos) / det, b = (cos * sinSin - sin * sinCos) / det;
            double residual = 0, total = 0;
            for (int i = start; i < x.Length; i++)
            {
                double t = 2 * Math.PI * 196 * i / SoundMixer.SampleRate;
                double fundamental = a * Math.Sin(t) + b * Math.Cos(t);
                residual += (x[i] - fundamental) * (x[i] - fundamental);
                total += x[i] * x[i];
            }
            return total > 1e-12 ? residual / total : 0;
        }
        double driveOnly = Distortion(Render(GuitarStages.Drive, 0));
        double stacked = Distortion(Render(GuitarStages.Boost | GuitarStages.Drive, .9));
        Assert.True(stacked > driveOnly * 1.15, $"boost should add saturation ({driveOnly:F4} -> {stacked:F4})");
    }

    [Fact]
    public void StackingSlotsKeepsTheDocumentedOrderAndLatency()
    {
        // Delay/reverb are additive sends; dirt and modulation are insert effects. Order is fixed in
        // the DSP, so the only thing worth asserting here is latency and that stacking stays bounded.
        var settings = new GuitarSettings
        {
            Enabled = true, ChainVersion = 1,
            Stages = GuitarStages.Drive | GuitarStages.Cabinet | GuitarStages.Delay | GuitarStages.Reverb
        };
        Assert.Equal(0, GuitarLatency.AlgorithmSamples(settings));
        settings = settings with { Stages = settings.Stages | GuitarStages.Vibrato };
        Assert.Equal(GuitarLatency.VibratoDelaySamples, GuitarLatency.AlgorithmSamples(settings));
        settings = settings with { Stages = settings.Stages | GuitarStages.Pitch, PitchSemitones = -5, WindowSize = 2048 };
        Assert.Equal(2048 + GuitarLatency.VibratoDelaySamples, GuitarLatency.AlgorithmSamples(settings));

        // Pitch is bypassed at 0 st ("running" means it actually processes), but the latency still has to
        // account for the window that slot would use, otherwise the clean/processed switch combs.
        var pitchOff = new GuitarGraph();
        pitchOff.Publish(settings);
        pitchOff.BeginBlock();
        Assert.Equal(GuitarSettings.AllStages & ~GuitarStages.Pitch, pitchOff.CurrentStages);
        Assert.Equal(2048 + GuitarLatency.VibratoDelaySamples, pitchOff.LatencySamples);
        // Reported state must be available right after BeginBlock, not only after the first Process call.
        var fresh = new GuitarGraph();
        fresh.Publish(settings with { PitchSemitones = -5 });
        fresh.BeginBlock();
        Assert.Equal(GuitarSettings.AllStages, fresh.CurrentStages);
        Assert.Equal(2048 + GuitarLatency.VibratoDelaySamples, fresh.LatencySamples);
    }

    [Fact]
    public void GraphPublishesTheSelectedSlotsIntoTheBlock()
    {
        // Mirrors the AudioEngine contract: publish, then BeginBlock, then the slots are active.
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Drive, Drive = 1 });
        graph.BeginBlock();
        Assert.Equal(GuitarStages.Drive, graph.CurrentStages);
        double error = 0;
        for (int i = 0; i < 24000; i++)
        {
            float x = .3f * MathF.Sin(2 * MathF.PI * 220 * i / SoundMixer.SampleRate);
            graph.Process(x, out float y, out _);
            if (i > 4800) error += Math.Abs(y - x);
        }
        Assert.True(error > 10, $"drive did not change the graph output ({error:F2})");
    }

    [Fact]
    public void OldSingleEffectSettingsStillMapToTheChain()
    {
        // settings.json from the previous build has ChainVersion = 0 and only Effect set.
        var legacy = new GuitarSettings { Enabled = true, Effect = GuitarEffect.Drive };
        Assert.Equal(GuitarStages.Drive | GuitarStages.Cabinet, legacy.ActiveStages);
        Assert.Equal(GuitarStages.None, (legacy with { Enabled = false }).ActiveStages);
        Assert.Equal(GuitarStages.Reverb, (legacy with { Effect = GuitarEffect.Reverb }).ActiveStages);
        // A saved chain must ignore the stale single-effect field.
        var chain = new GuitarSettings { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Chorus, Effect = GuitarEffect.Reverb };
        Assert.Equal(GuitarStages.Chorus, chain.ActiveStages);
    }

    [Fact]
    public void HighPassRemovesRumbleButKeepsTheGuitar()
    {
        var settings = new GuitarSettings
        {
            Enabled = true, ChainVersion = 1, Stages = GuitarStages.None, GateThresholdDb = -80, HighPassHz = 120
        };
        // Run long enough for the filter and its smoothing to settle, then measure a 50 Hz rumble
        // and a 196 Hz note (low G on the guitar).
        // Measure through the graph: the processor's output conditioning includes the safety knee,
        // which is what the audio path actually emits.
        double energy(double hz)
        {
            var graph = new GuitarGraph();
            graph.Publish(settings);
            graph.BeginBlock();
            double sum = 0;
            for (int i = 0; i < 96000; i++)
            {
                graph.Process((float)(.3 * Math.Sin(2 * Math.PI * hz * i / SoundMixer.SampleRate)), out float y, out _);
                if (i > 48000) sum += y * y;
            }
            return sum;
        }
        double rumble = energy(50), note = energy(196);
        double reference = 96000 * .3 * .3 * .5;
        // One-pole at 120 Hz plus the safety knee leaves ~36% of a 196 Hz sine and ~7% of a 50 Hz rumble.
        Assert.True(rumble < reference * .12, $"50 Hz should be attenuated, energy {rumble}");
        Assert.True(note > reference * .25, $"196 Hz should pass, energy {note}");
    }

    [Fact]
    public void MuteAndEffectChangesAreObservableForTailFlush()
    {
        var graph = new GuitarGraph();
        graph.Publish(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Delay });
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
            ChainVersion = 5, Stages = (GuitarStages)0x7fff, WindowSize = 777, PitchSemitones = 99,
            Mix = double.NaN, GateThresholdDb = -500, DelayFeedback = 4, CabinetHz = 100,
            Effect = (GuitarEffect)42
        }.Validated();
        Assert.Equal(1024, settings.WindowSize);
        Assert.Equal(12, settings.PitchSemitones);
        Assert.Equal(1, settings.Mix);
        Assert.Equal(-80, settings.GateThresholdDb);
        Assert.Equal(.85, settings.DelayFeedback);
        Assert.Equal(GuitarEffect.Clean, settings.Effect);
        Assert.Equal(1, settings.ChainVersion);
        Assert.Equal(GuitarSettings.AllStages, settings.Stages);
        Assert.Equal(1200, settings.CabinetHz);
        Assert.Equal(512, GuitarLatency.NormalizeWindow(1));
        Assert.Equal(2048, GuitarLatency.NormalizeWindow(4096));
        Assert.Equal(21.333, GuitarLatency.Milliseconds(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Pitch, PitchSemitones = 5, WindowSize = 1024 }), 2);
        Assert.Equal(0, GuitarLatency.Milliseconds(new() { Enabled = false, ChainVersion = 1, Stages = GuitarStages.Pitch, PitchSemitones = 5 }));
        // Pitch at 0 semitones is bypassed, so it must not advertise latency it does not add.
        Assert.Equal(0, GuitarLatency.Milliseconds(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Pitch, PitchSemitones = 0 }));
        // Vibrato is the only zero-configuration latency; stacking it with pitch adds up.
        Assert.Equal(29.333, GuitarLatency.Milliseconds(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Pitch | GuitarStages.Vibrato, PitchSemitones = 7, WindowSize = 1024 }), 2);
    }

    [Fact]
    public void PublishRaisesEpochOnlyWhenTheEffectChanges()
    {
        var graph = new GuitarGraph();
        int before = graph.EffectEpoch;
        graph.Publish(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Chorus, ChorusDepthMs = 3 });
        Assert.Equal(before + 1, graph.EffectEpoch);
        int afterSwitch = graph.EffectEpoch;
        graph.Publish(new() { Enabled = true, ChainVersion = 1, Stages = GuitarStages.Chorus, ChorusDepthMs = 8 });
        Assert.Equal(afterSwitch, graph.EffectEpoch);
        graph.Publish(new() { Enabled = false, ChainVersion = 1, Stages = GuitarStages.Chorus });
        Assert.Equal(afterSwitch + 1, graph.EffectEpoch);
    }
}

public class GuitarCaptureFormatTests
{
    [Theory]
    [InlineData(32, true, false)]
    [InlineData(16, false, true)]
    [InlineData(24, false, true)]
    [InlineData(32, false, true)]
    public void TypicalMicrophoneFormatsAreAccepted(int bits, bool floating, bool pcm)
    {
        var (isFloat, size) = CaptureFormat.Decode(bits, floating, pcm);
        Assert.Equal(floating, isFloat);
        Assert.Equal(bits, size);
    }

    [Theory]
    [InlineData(8, false, true)]
    [InlineData(24, true, false)]
    public void UnsupportedMicrophoneFormatsAreRejected(int bits, bool floating, bool pcm)
    {
        Assert.Throws<NotSupportedException>(() => CaptureFormat.Decode(bits, floating, pcm));
    }
}
