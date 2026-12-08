using VoiceChanger.Core.Audio.Engine;
using Xunit;

namespace VoiceChanger.Core.Tests;

public class ElasticRingTests
{
    private const int Rate = 16000;
    private const int WriteBlock = 320;   // 20 ms capture packets
    private const int ReadBlock = 160;    // 10 ms render pulls
    private const float MaxStep = 0.06f;  // 200 Hz sine at 0.5: true max step ≈ 0.039

    /// <summary>
    /// Runs a capture clock that is <paramref name="drift"/> faster (or slower) than the render clock,
    /// feeding a continuous 200 Hz sine, and returns the rendered output plus the ring.
    /// <paramref name="stallFrom"/>/<paramref name="stallTo"/> (seconds) silence the writer to force an underrun.
    /// </summary>
    private static (float[] output, ElasticRing ring, int minFill, int maxFill) Run(
        double seconds, double drift, double stallFrom = -1, double stallTo = -1)
    {
        int target = Rate * 20 * 2 / 1000;
        var ring = new ElasticRing(Rate, Rate * 4, target);
        ring.WriteZeros(target);

        double writePeriod = WriteBlock / (double)Rate / (1 + drift);
        double readPeriod = ReadBlock / (double)Rate;
        double nextWrite = 0, nextRead = 0.005;
        long phase = 0;
        var block = new float[WriteBlock];
        var outBuf = new float[ReadBlock];
        var output = new List<float>();
        int minFill = int.MaxValue, maxFill = 0;

        while (nextRead < seconds)
        {
            if (nextWrite <= nextRead)
            {
                bool stalled = nextWrite >= stallFrom && nextWrite < stallTo;
                if (!stalled)
                {
                    for (int i = 0; i < WriteBlock; i++, phase++)
                        block[i] = 0.5f * MathF.Sin(2 * MathF.PI * 200 * phase / Rate);
                    ring.Write(block);
                }
                nextWrite += writePeriod;
            }
            else
            {
                ring.Read(outBuf, 0, ReadBlock);
                output.AddRange(outBuf);
                if (nextRead > 2)
                {
                    minFill = Math.Min(minFill, ring.Count);
                    maxFill = Math.Max(maxFill, ring.Count);
                }
                nextRead += readPeriod;
            }
        }
        return (output.ToArray(), ring, minFill, maxFill);
    }

    private static float MaxJump(float[] x, int from)
    {
        float m = 0;
        for (int i = Math.Max(1, from); i < x.Length; i++) m = Math.Max(m, MathF.Abs(x[i] - x[i - 1]));
        return m;
    }

    [Theory]
    [InlineData(0.003)]    // capture clock 0.3 % fast (real devices drift far less)
    [InlineData(-0.003)]   // capture clock 0.3 % slow
    [InlineData(0.0)]
    public void ClockDrift_IsAbsorbedWithoutClicksOrUnderruns(double drift)
    {
        var (output, ring, minFill, maxFill) = Run(60, drift);

        Assert.Equal(0, ring.Underruns);
        Assert.True(minFill > 0, $"buffer ran dry (min fill {minFill})");
        Assert.True(maxFill < ring.TargetFill * 3, $"backlog grew to {maxFill} samples");
        float jump = MaxJump(output, Rate);
        Assert.True(jump < MaxStep, $"discontinuity of {jump:F3} in the output");
    }

    [Fact]
    public void Underrun_FadesOutAndBackInWithoutClicks()
    {
        var (output, ring, _, _) = Run(5, 0, stallFrom: 2.0, stallTo: 2.15);

        Assert.Equal(1, ring.Underruns);
        float jump = MaxJump(output, Rate);
        Assert.True(jump < MaxStep, $"discontinuity of {jump:F3} around the underrun");
        // audio resumes after the stall
        float tailPeak = output.Skip(output.Length - Rate).Max(MathF.Abs);
        Assert.True(tailPeak > 0.45f, $"output did not resume (peak {tailPeak:F2})");
    }
}
