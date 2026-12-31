using DualAudio.Audio;
using Xunit;

namespace DualAudio.Tests;

public sealed class SimdSincResamplerTests
{
    [Theory]
    [InlineData(48000, 44100, 2)]
    [InlineData(44100, 48000, 2)]
    [InlineData(48000, 16000, 1)]
    [InlineData(96000, 44100, 2)]
    public void PreservesDcUnityGainAndAllocatesZeroBytes(int sourceRate, int outputRate, int channels)
    {
        var resampler = new SimdSincResampler(sourceRate, outputRate, channels);
        int outFrames = outputRate / 100; // 10 ms
        float[] output = new float[outFrames * channels];

        // Warm up past filter history and .NET TieredCompilation / PGO call-counting thresholds (>30 calls).
        for (int block = 0; block < 100; block++)
        {
            int needed = resampler.PrepareInput(outFrames, out Span<float> inBuf);
            inBuf.Fill(0.75f);
            resampler.Process(needed, output, outFrames);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int block = 0; block < 100; block++)
        {
            int needed = resampler.PrepareInput(outFrames, out Span<float> inBuf);
            inBuf.Fill(0.75f);
            resampler.Process(needed, output, outFrames);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);

        // Unity DC preservation within 0.001 tolerance.
        for (int i = 0; i < output.Length; i++)
        {
            Assert.InRange(output[i], 0.749f, 0.751f);
        }
    }

    [Fact]
    public void Preserves440HzToneFrequencyFrom48kTo441k()
    {
        const int sourceRate = 48000;
        const int outputRate = 44100;
        const int channels = 2;
        const double freq = 440.0;

        var resampler = new SimdSincResampler(sourceRate, outputRate, channels);
        int outFramesPerBlock = 441; // 10 ms
        float[] outBlock = new float[outFramesPerBlock * channels];

        double phase = 0.0;
        double phaseStep = 2.0 * Math.PI * freq / sourceRate;

        // Collect 100 ms of resampled left channel after warm-up.
        var collected = new List<float>(4410);
        for (int block = 0; block < 15; block++)
        {
            int needed = resampler.PrepareInput(outFramesPerBlock, out Span<float> inBuf);
            for (int f = 0; f < needed; f++)
            {
                float s = (float)(0.8 * Math.Sin(phase));
                phase += phaseStep;
                inBuf[f * 2] = s;
                inBuf[(f * 2) + 1] = -s;
            }

            resampler.Process(needed, outBlock, outFramesPerBlock);

            if (block >= 5)
            {
                for (int f = 0; f < outFramesPerBlock; f++)
                {
                    collected.Add(outBlock[f * 2]);
                    // Right channel must remain cleanly inverted relative to left.
                    Assert.InRange(outBlock[f * 2] + outBlock[(f * 2) + 1], -1e-4f, 1e-4f);
                }
            }
        }

        // Count positive-going zero crossings over 100 ms -> expect ~44 crossings for 440 Hz.
        int zeroCrossings = 0;
        for (int i = 1; i < collected.Count; i++)
        {
            if (collected[i - 1] <= 0f && collected[i] > 0f)
            {
                zeroCrossings++;
            }
        }

        Assert.InRange(zeroCrossings, 43, 45);
    }
}
