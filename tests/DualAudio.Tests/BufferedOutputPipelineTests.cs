using System.Runtime.InteropServices;
using DualAudio.Audio;
using Xunit;

namespace DualAudio.Tests;

public sealed class BufferedOutputPipelineTests
{
    [Fact]
    public void AppliesIndependentSoftwareGainAndMuteWithSoftClamping()
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: 2,
            outputSampleRate: 48000,
            outputChannels: 2,
            initialGain: 1.5f,
            initialDelayMs: 0,
            isMuted: false,
            baseJitterBufferMs: 0);

        const int frames = 480;
        float[] source = new float[frames * 2];
        for (int i = 0; i < source.Length; i++)
        {
            source[i] = (i % 2 == 0) ? 0.5f : 0.9f;
        }

        byte[] outBytes = new byte[frames * 2 * sizeof(float)];

        // Pump a couple blocks past initial 32-frame fade-in.
        for (int block = 0; block < 3; block++)
        {
            pipeline.WriteSourceSamples(source, frames);
            int read = pipeline.Read(outBytes);
            Assert.Equal(outBytes.Length, read);
        }

        ReadOnlySpan<float> outFloats = MemoryMarshal.Cast<byte, float>(outBytes);
        // Left: 0.5 * 1.5 = 0.75; Right: 0.9 * 1.5 = 1.35 -> clamped to 1.0.
        Assert.Equal(0.75f, outFloats[^2], precision: 3);
        Assert.Equal(1.0f, outFloats[^1], precision: 3);

        // Toggle mute on and pump past the 5 ms gain ramp (~240 frames).
        pipeline.IsMuted = true;
        pipeline.WriteSourceSamples(source, frames);
        pipeline.Read(outBytes);

        outFloats = MemoryMarshal.Cast<byte, float>(outBytes);
        Assert.Equal(0.0f, outFloats[^2], precision: 5);
        Assert.Equal(0.0f, outFloats[^1], precision: 5);
    }

    [Theory]
    [InlineData(48000, 2, 44100, 2)]
    [InlineData(44100, 2, 48000, 2)]
    [InlineData(48000, 6, 44100, 2)]
    [InlineData(48000, 2, 16000, 1)]
    public void NormalizesSampleRateAndChannelMismatchesWithoutCrashing(
        int sourceRate,
        int sourceChannels,
        int outputRate,
        int outputChannels)
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: sourceRate,
            sourceChannels: sourceChannels,
            outputSampleRate: outputRate,
            outputChannels: outputChannels,
            initialGain: 1.0f,
            initialDelayMs: 10);

        int srcBlockFrames = sourceRate / 100; // 10 ms
        int dstBlockFrames = outputRate / 100; // 10 ms

        float[] src = new float[srcBlockFrames * sourceChannels];
        byte[] dstBytes = new byte[dstBlockFrames * outputChannels * sizeof(float)];

        double phase = 0;
        double phaseStep = 2.0 * Math.PI * 440.0 / sourceRate;
        float maxObserved = 0f;

        for (int block = 0; block < 25; block++)
        {
            for (int f = 0; f < srcBlockFrames; f++)
            {
                float sample = (float)(0.5 * Math.Sin(phase));
                phase += phaseStep;
                for (int ch = 0; ch < sourceChannels; ch++)
                {
                    src[(f * sourceChannels) + ch] = sample;
                }
            }

            pipeline.WriteSourceSamples(src, srcBlockFrames);
            int bytesRead = pipeline.Read(dstBytes);
            Assert.Equal(dstBytes.Length, bytesRead);

            ReadOnlySpan<float> outFloats = MemoryMarshal.Cast<byte, float>(dstBytes);
            for (int i = 0; i < outFloats.Length; i++)
            {
                Assert.False(float.IsNaN(outFloats[i]));
                Assert.False(float.IsInfinity(outFloats[i]));
                float abs = MathF.Abs(outFloats[i]);
                if (abs > maxObserved)
                {
                    maxObserved = abs;
                }
            }
        }

        // Confirm signal propagated cleanly through resampling & channel mapping.
        Assert.InRange(maxObserved, 0.25f, 1.0f);
    }

    [Fact]
    public void SteadyStateResampledPipelineAllocatesZeroBytes()
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: 2,
            outputSampleRate: 44100,
            outputChannels: 2,
            initialGain: 1.0f,
            initialDelayMs: 20);

        float[] src = new float[480 * 2];
        Array.Fill(src, 0.3f);
        byte[] dst = new byte[441 * 2 * sizeof(float)];

        // Warm up past .NET TieredCompilation / PGO call-counting thresholds (>30 calls) and internal buffers.
        for (int i = 0; i < 100; i++)
        {
            pipeline.WriteSourceSamples(src, 480);
            pipeline.Read(dst);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            pipeline.WriteSourceSamples(src, 480);
            pipeline.Read(dst);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }
}
