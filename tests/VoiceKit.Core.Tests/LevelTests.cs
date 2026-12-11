using VoiceKit.Core;
using Xunit;

namespace VoiceKit.Core.Tests;

/// <summary>
/// The output ceiling used to start compressing at -6 dBFS, which a mic feeding the app sits above all
/// the time; that folded every waveform and was heard as constant grit, worst with Drive. These tests
/// pin the range down so the ceiling stays a safety net, not an effect.
/// </summary>
public class LevelTests
{
    [Fact]
    public void NormalLevelsPassUntouched()
    {
        // A mic at -12 dBFS and a loud one near -3 dBFS must come out identical.
        foreach (float peak in new[] { .05f, .25f, .5f, .9f })
        {
            for (int i = 0; i < 480; i++)
            {
                float x = peak * MathF.Sin(2 * MathF.PI * 220 * i / 48000);
                Assert.Equal(x, DspMath.Protect(x));
            }
        }
    }

    [Fact]
    public void PeaksAreBoundedButNotClippedIntoASquareWave()
    {
        float previous = 0;
        for (int i = 0; i < 480; i++)
        {
            float x = 4 * MathF.Sin(2 * MathF.PI * 220 * i / 48000);
            float y = DspMath.Protect(x);
            Assert.InRange(Math.Abs(y), 0, 1f);
            // Continuity: a folding knee would jump between adjacent samples of a 4x overdriven sine.
            Assert.InRange(Math.Abs(y - previous), 0, .2f);
            previous = y;
        }
    }

    [Fact]
    public void LimiterPullsTransientsDownAndRecoversWithoutFolding()
    {
        var gain = 1f;
        for (int i = 0; i < 480; i++)
        {
            float x = .3f * MathF.Sin(2 * MathF.PI * 220 * i / 48000);
            Assert.Equal(x, DspMath.Limit(ref gain, x));
        }
        for (int i = 0; i < 480; i++) DspMath.Limit(ref gain, 3f);
        Assert.InRange(gain, 0, .31f);
        for (int i = 0; i < 48000; i++) DspMath.Limit(ref gain, .1f);
        Assert.InRange(gain, .99f, 1f);
    }

    [Fact]
    public void GuitarChainStaysLinearForAContactPickupLevel()
    {
        // Contact pickup on a soundboard: peaks around -26 dBFS, no slots: output must equal input
        // sample for sample. Scaling and clamping used to add grit here.
        var graph = new GuitarGraph();
        graph.Publish(new()
        {
            Enabled = true, ChainVersion = 1, Stages = GuitarStages.None,
            GateThresholdDb = -80, HighPassHz = 20, InputGain = 1, OutputGain = 1
        });
        graph.BeginBlock();
        for (int i = 0; i < 4800; i++)
        {
            float x = .05f * MathF.Sin(2 * MathF.PI * 220 * i / 48000);
            graph.Process(x, out float output, out _);
            Assert.InRange(Math.Abs(output - x), 0, 1e-4f);
        }
    }
}
