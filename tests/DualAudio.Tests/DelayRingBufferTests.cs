using DualAudio.Audio;
using Xunit;

namespace DualAudio.Tests;

public sealed class DelayRingBufferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(150)]
    [InlineData(300)]
    public void ImpulseArrivesAtConfiguredDelay(int delayMs)
    {
        const int sampleRate = 48000;
        const int channels = 2;
        var ring = new DelayRingBuffer(sampleRate, channels, initialDelayMs: delayMs, baseJitterBufferMs: 0);

        int expectedDelayFrames = delayMs * sampleRate / 1000;
        int totalFramesToProcess = expectedDelayFrames + 480;

        float[] input = new float[totalFramesToProcess * channels];
        input[0] = 0.85f;
        input[1] = -0.85f;

        const int chunkFrames = 240;
        float[] output = new float[totalFramesToProcess * channels];

        int writeOffset = 0;
        int readOffset = 0;
        while (readOffset < totalFramesToProcess)
        {
            int count = Math.Min(chunkFrames, totalFramesToProcess - writeOffset);
            if (count > 0)
            {
                ring.WriteFrames(input.AsSpan(writeOffset * channels, count * channels));
                writeOffset += count;
            }

            int readCount = Math.Min(chunkFrames, totalFramesToProcess - readOffset);
            ring.ReadFrames(output.AsSpan(readOffset * channels, readCount * channels));
            readOffset += readCount;
        }

        // Verify silence strictly before the delayed impulse.
        for (int frame = 0; frame < expectedDelayFrames; frame++)
        {
            Assert.Equal(0f, output[frame * channels]);
            Assert.Equal(0f, output[(frame * channels) + 1]);
        }

        // Impulse appears at expectedDelayFrames (scaled by initial fade-in on frame 0).
        Assert.True(output[expectedDelayFrames * channels] > 0f);
        Assert.True(output[(expectedDelayFrames * channels) + 1] < 0f);
    }

    [Fact]
    public void LiveDelayIncreaseAndDecreaseAdjustBufferedFrames()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        var ring = new DelayRingBuffer(sampleRate, channels, initialDelayMs: 20, baseJitterBufferMs: 20);

        float[] chunk = new float[480 * channels];
        Array.Fill(chunk, 0.5f);
        float[] output = new float[480 * channels];

        // Prime and pump steady stream.
        for (int i = 0; i < 10; i++)
        {
            ring.WriteFrames(chunk);
            ring.ReadFrames(output);
        }

        int initialBuffered = ring.BufferedFrames;
        Assert.InRange(initialBuffered, 1500, 2500);

        // Increase delay from 20 ms to 120 ms (+4800 frames).
        ring.DelayMs = 120;
        for (int i = 0; i < 15; i++)
        {
            ring.WriteFrames(chunk);
            ring.ReadFrames(output);
        }

        Assert.InRange(ring.BufferedFrames, 6200, 7400);

        // Decrease delay back to 20 ms (-4800 frames).
        ring.DelayMs = 20;
        for (int i = 0; i < 10; i++)
        {
            ring.WriteFrames(chunk);
            ring.ReadFrames(output);
        }

        Assert.InRange(ring.BufferedFrames, 1500, 2500);
    }

    [Fact]
    public void UnderrunOutputsSilenceAndRePrimesCleanly()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        var ring = new DelayRingBuffer(sampleRate, channels, initialDelayMs: 50, baseJitterBufferMs: 0);

        float[] input = new float[480 * channels];
        Array.Fill(input, 0.7f);
        float[] output = new float[480 * channels];

        ring.WriteFrames(input);

        // Drain past all buffered samples to trigger underrun.
        for (int i = 0; i < 10; i++)
        {
            ring.ReadFrames(output);
        }

        Assert.True(ring.UnderrunCount > 0);
        Assert.All(output, sample => Assert.Equal(0f, sample));

        // Resume writing: ring should re-prime to 50 ms (2400 frames) + 480 written = 2880 frames.
        ring.WriteFrames(input);
        Assert.Equal(2880, ring.BufferedFrames);
    }

    [Fact]
    public void SteadyStateWriteAndReadAllocateZeroBytes()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        var ring = new DelayRingBuffer(sampleRate, channels, initialDelayMs: 40);

        float[] input = new float[480 * channels];
        Array.Fill(input, 0.25f);
        float[] output = new float[480 * channels];

        // Warm up past .NET TieredCompilation / PGO call-counting thresholds (>30 calls) and ring priming.
        for (int i = 0; i < 100; i++)
        {
            ring.WriteFrames(input);
            ring.ReadFrames(output);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            ring.WriteFrames(input);
            ring.ReadFrames(output);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }
}
