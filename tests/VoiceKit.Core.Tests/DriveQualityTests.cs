using VoiceKit.Core;
using Xunit;

namespace VoiceKit.Core.Tests;

/// <summary>
/// Guards the two artefacts that made the drive unusable on a quiet source: aliasing from saturating
/// at 48 kHz, and crackle from running the chain into its ceiling.
/// </summary>
public class DriveQualityTests
{
    private static float[] Render(double drive, double level, int samples = 48000, double hz = 9000)
    {
        var graph = new GuitarGraph();
        graph.Publish(new()
        {
            Enabled = true, ChainVersion = 1, Stages = GuitarStages.Drive, Drive = drive, DriveMix = 1,
            GateThresholdDb = -80, HighPassHz = 20, InputGain = 1, OutputGain = 1
        });
        graph.BeginBlock();
        var output = new float[samples];
        for (int i = 0; i < samples; i++)
        {
            graph.Process((float)(level * Math.Sin(2 * Math.PI * hz * i / 48000)), out output[i], out _);
        }
        return output;
    }

    private static double PeakDb(float[] samples, double hz)
    {
        // Goertzel over the last 8192 samples: no FFT needed for a handful of probe frequencies.
        int start = samples.Length - 8192;
        double real = 0, imaginary = 0;
        for (int i = 0; i < 8192; i++)
        {
            double phase = 2 * Math.PI * hz * i / 48000;
            double w = .5 - .5 * Math.Cos(2 * Math.PI * i / 8192);
            real += samples[start + i] * w * Math.Cos(phase);
            imaginary += samples[start + i] * w * Math.Sin(phase);
        }
        return 20 * Math.Log10(Math.Sqrt(real * real + imaginary * imaginary) + 1e-12);
    }

    [Fact]
    public void SaturationDoesNotFoldHighFrequenciesBackIntoTheAudioBand()
    {
        // 9 kHz through a hard tanh at 48 kHz folds to 12/18/21 kHz. The shaper now runs four times per
        // sample, so the alias at 12 kHz stays below the note by a wide margin (measured ~53 dB; the old
        // single-rate tanh put it at the same level as the note).
        var output = Render(.9, .15); // hot enough that the shaper really saturates the 9 kHz probe
        double alias = PeakDb(output, 12000);
        double signal = PeakDb(output, 9000);
        Assert.True(signal - alias > 40, $"alias {alias:F1} dB, signal {signal:F1} dB");
    }

    [Fact]
    public void QuietInputStaysOutOfTheCeiling()
    {
        // A contact pickup at -34 dBFS with full drive must not sit at the limiter: the level is set by
        // the drive stage, not by the ceiling, so the output keeps headroom (measured peak about 0.28).
        var output = Render(.9, .02, 24000, 220);
        double peak = 0;
        foreach (float sample in output) peak = Math.Max(peak, Math.Abs(sample));
        Assert.InRange(peak, .05f, .85f);
    }

    [Fact]
    public void DriveKeepsTheLevelStableWhenTheAmountMoves()
    {
        // A growing makeup gain used to add +16.8 dB between these two settings, so the slider felt like
        // a volume knob. At a normal playing level (about -10 dBFS) the swing is now inside 6 dB.
        double small = Rms(Render(.2, .3, 24000, 220));
        double large = Rms(Render(.9, .3, 24000, 220));
        Assert.InRange(20 * Math.Log10(large / small), -6, 6);
    }

    private static double Rms(float[] samples)
    {
        double sum = 0;
        for (int i = samples.Length / 2; i < samples.Length; i++) sum += samples[i] * (double)samples[i];
        return Math.Sqrt(sum / (samples.Length / 2));
    }
}
