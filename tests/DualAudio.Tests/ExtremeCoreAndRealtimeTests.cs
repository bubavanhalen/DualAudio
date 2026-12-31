using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using DualAudio.Audio;
using DualAudio.UI;
using Xunit;

namespace DualAudio.Tests;

public sealed class ExtremeCoreAndRealtimeTests
{
    private const float InvSqrt2 = 0.70710678f;
    private const float SurroundScale = 0.65f;

    private static float ReferenceClampFinite(float value)
    {
        if (float.IsNaN(value))
        {
            return 0.0f;
        }

        if (value > 1.0f)
        {
            return 1.0f;
        }

        if (value < -1.0f)
        {
            return -1.0f;
        }

        return value;
    }

    private static void ReferenceDownmix51(ReadOnlySpan<float> src, Span<float> dst, int frameCount)
    {
        for (int f = 0; f < frameCount; f++)
        {
            int si = f * 6;
            int di = f * 2;
            float fl = src[si + 0];
            float fr = src[si + 1];
            float fc = src[si + 2];
            float bl = src[si + 4];
            float br = src[si + 5];
            float left = fl + (InvSqrt2 * (fc + bl));
            float right = fr + (InvSqrt2 * (fc + br));
            dst[di + 0] = ReferenceClampFinite(left * SurroundScale);
            dst[di + 1] = ReferenceClampFinite(right * SurroundScale);
        }
    }

    private static void ReferenceDownmix71(ReadOnlySpan<float> src, Span<float> dst, int frameCount)
    {
        for (int f = 0; f < frameCount; f++)
        {
            int si = f * 8;
            int di = f * 2;
            float fl = src[si + 0];
            float fr = src[si + 1];
            float fc = src[si + 2];
            float bl = src[si + 4];
            float br = src[si + 5];
            float sl = src[si + 6];
            float sr = src[si + 7];
            float left = fl + (InvSqrt2 * (fc + bl + sl));
            float right = fr + (InvSqrt2 * (fc + br + sr));
            dst[di + 0] = ReferenceClampFinite(left * SurroundScale);
            dst[di + 1] = ReferenceClampFinite(right * SurroundScale);
        }
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public void SurroundToStereoMatchesReferenceAcrossChannelIsolationsAndResidualLengths(int sourceChannels)
    {
        int[] lengths = [0, 1, 2, 3, 4, 5, 7, 8, 9, 15, 16, 17, 31, 32, 33, 64, 65, 480];

        // 1. Channel-isolated impulses: verify each individual channel contributes with exact weight
        //    and zero cross-channel bleed across vector loop boundaries (4-frame, 8-frame, tails).
        foreach (int frameCount in lengths)
        {
            float[] src = new float[frameCount * sourceChannels];
            float[] actual = new float[frameCount * 2];
            float[] expected = new float[frameCount * 2];

            for (int activeCh = 0; activeCh < sourceChannels; activeCh++)
            {
                Array.Clear(src);
                for (int f = 0; f < frameCount; f++)
                {
                    // Distinct per-frame amplitude to catch lane shuffles or swapped pairs.
                    float amp = ((f & 1) == 0 ? 1.0f : -1.0f) * (0.1f + (0.017f * (f % 37)));
                    src[(f * sourceChannels) + activeCh] = amp;
                }

                Array.Fill(actual, -999.0f);
                AudioFormatNormalizer.RemapChannels(src, sourceChannels, actual, 2, frameCount);

                if (sourceChannels == 6)
                {
                    ReferenceDownmix51(src, expected, frameCount);
                }
                else
                {
                    ReferenceDownmix71(src, expected, frameCount);
                }

                for (int i = 0; i < actual.Length; i++)
                {
                    Assert.True(
                        MathF.Abs(actual[i] - expected[i]) <= 1e-5f,
                        $"Mismatch ch={activeCh} len={frameCount} idx={i}: actual={actual[i]} expected={expected[i]}");
                }
            }
        }

        // 2. Mixed random + over-range + NaN/Inf clamping across all lengths.
        var rng = new Random(1337 + sourceChannels);
        foreach (int frameCount in lengths)
        {
            float[] src = new float[frameCount * sourceChannels];
            for (int i = 0; i < src.Length; i++)
            {
                src[i] = (float)((rng.NextDouble() * 3.0) - 1.5);
            }

            if (frameCount > 0)
            {
                src[0] = float.NaN;
                if (src.Length > sourceChannels + 1)
                {
                    src[sourceChannels + 1] = float.PositiveInfinity;
                }

                if (src.Length > (2 * sourceChannels) + 2)
                {
                    src[(2 * sourceChannels) + 2] = float.NegativeInfinity;
                }
            }

            float[] actual = new float[frameCount * 2];
            float[] expected = new float[frameCount * 2];
            AudioFormatNormalizer.RemapChannels(src, sourceChannels, actual, 2, frameCount);

            if (sourceChannels == 6)
            {
                ReferenceDownmix51(src, expected, frameCount);
            }
            else
            {
                ReferenceDownmix71(src, expected, frameCount);
            }

            for (int i = 0; i < actual.Length; i++)
            {
                Assert.False(float.IsNaN(actual[i]));
                Assert.False(float.IsInfinity(actual[i]));
                Assert.True(
                    MathF.Abs(actual[i] - expected[i]) <= 1e-5f,
                    $"Mixed mismatch chs={sourceChannels} len={frameCount} idx={i}: actual={actual[i]} expected={expected[i]}");
            }
        }
    }

    [Fact]
    public void RemapAndConvertEnforceOverlapAndBoundsContracts()
    {
        // Exact in-place shrinking (5.1 -> Stereo) must succeed and match out-of-place.
        const int frames = 33;
        float[] src = new float[frames * 6];
        for (int i = 0; i < src.Length; i++)
        {
            src[i] = MathF.Sin(i * 0.13f) * 0.4f;
        }

        float[] outOfPlace = new float[frames * 2];
        AudioFormatNormalizer.RemapChannels(src, 6, outOfPlace, 2, frames);

        float[] inPlace = (float[])src.Clone();
        AudioFormatNormalizer.RemapChannels(inPlace.AsSpan(0, frames * 6), 6, inPlace.AsSpan(0, frames * 2), 2, frames);
        for (int i = 0; i < outOfPlace.Length; i++)
        {
            Assert.Equal(outOfPlace[i], inPlace[i], precision: 5);
        }

        // Exact in-place expanding (Mono -> Stereo) must succeed.
        float[] monoExpand = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            monoExpand[i] = (i - 16) * 0.05f;
        }

        AudioFormatNormalizer.RemapChannels(monoExpand.AsSpan(0, frames), 1, monoExpand.AsSpan(0, frames * 2), 2, frames);
        for (int i = 0; i < frames; i++)
        {
            float expectedVal = (i - 16) * 0.05f;
            Assert.Equal(expectedVal, monoExpand[i * 2], precision: 6);
            Assert.Equal(expectedVal, monoExpand[(i * 2) + 1], precision: 6);
        }

        // Unsafe partial overlap must throw ArgumentException.
        float[] partial = new float[64];
        Assert.Throws<ArgumentException>(() =>
            AudioFormatNormalizer.RemapChannels(partial.AsSpan(0, 24), 6, partial.AsSpan(2, 8), 2, 4));

        // Destination too small must throw ArgumentOutOfRangeException.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AudioFormatNormalizer.RemapChannels(src, 6, new float[frames * 2 - 1], 2, frames));

        // ConvertToFloat32 unsafe partial overlap must throw ArgumentException.
        byte[] raw = new byte[128];
        Assert.Throws<ArgumentException>(() =>
            AudioFormatNormalizer.ConvertToFloat32(
                raw.AsSpan(4, 32),
                AudioSampleFormat.CreatePcm(48000, 16, 2),
                MemoryMarshal.Cast<byte, float>(raw.AsSpan(0, 64))));
    }

    [Theory]
    [InlineData(2, 1.0f, false)]
    [InlineData(2, 0.45f, false)]
    [InlineData(2, 1.45f, false)]
    [InlineData(2, 1.0f, true)]
    [InlineData(1, 1.35f, false)]
    public void FusedUnityPipelineMatchesReferenceAcrossWrapAroundAndGainModes(
        int channels,
        float gain,
        bool isMuted)
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: channels,
            outputSampleRate: 48000,
            outputChannels: channels,
            initialGain: gain,
            initialDelayMs: 0,
            isMuted: isMuted,
            baseJitterBufferMs: 0);

        // Ring capacity is 65,536 frames; pumping 150 blocks of 480 frames = 72,000 frames
        // guarantees multiple contiguous + wrap-around boundary crossings!
        const int blockFrames = 480;
        float[] src = new float[blockFrames * channels];
        byte[] outBytes = new byte[blockFrames * channels * sizeof(float)];
        float[] expected = new float[blockFrames * channels];

        for (int block = 0; block < 150; block++)
        {
            for (int i = 0; i < src.Length; i++)
            {
                int sampleIndex = (block * src.Length) + i;
                src[i] = MathF.Sin(sampleIndex * 0.037f) * 0.92f;
            }

            // Inject non-finite edge values on block 140 (post wrap-around) to verify NaN/Inf safety in fused path.
            if (block == 140 && src.Length >= 8)
            {
                src[3] = float.NaN;
                src[5] = float.PositiveInfinity;
                src[7] = float.NegativeInfinity;
            }

            AudioProcessResult writeResult = pipeline.TryWritePreparedSamples(src, blockFrames);
            Assert.Equal(AudioProcessResult.Success, writeResult);

            int bytesRead = pipeline.Read(outBytes);
            Assert.Equal(outBytes.Length, bytesRead);

            // After the first 2 blocks, initial 32-frame fade-in is completely finished.
            if (block >= 2)
            {
                ReadOnlySpan<float> actual = MemoryMarshal.Cast<byte, float>(outBytes);
                float expectedPeak = 0.0f;

                for (int i = 0; i < actual.Length; i++)
                {
                    float e;
                    if (isMuted)
                    {
                        e = 0.0f;
                    }
                    else if (MathF.Abs(gain - 1.0f) <= 0.0005f)
                    {
                        e = src[i];
                    }
                    else if (gain < 1.0f)
                    {
                        e = src[i] * gain;
                    }
                    else
                    {
                        float scaled = src[i] * gain;
                        e = float.IsNaN(scaled) ? 0.0f : Math.Clamp(scaled, -1.0f, 1.0f);
                    }

                    expected[i] = e;
                    if (!float.IsNaN(e))
                    {
                        float abs = MathF.Abs(e);
                        if (abs > expectedPeak)
                        {
                            expectedPeak = abs;
                        }
                    }

                    if (float.IsNaN(expected[i]))
                    {
                        // Unity pass copies raw floats; PeakLevel must still stay finite.
                        continue;
                    }

                    if (float.IsInfinity(expected[i]))
                    {
                        Assert.Equal(expected[i], actual[i]);
                        continue;
                    }

                    Assert.True(
                        MathF.Abs(actual[i] - expected[i]) <= 1e-5f,
                        $"Fused mismatch block={block} idx={i} gain={gain} muted={isMuted}: actual={actual[i]} expected={expected[i]}");
                }

                float clampedExpectedPeak = Math.Clamp(expectedPeak, 0.0f, 1.0f);
                Assert.False(float.IsNaN(pipeline.PeakLevel));
                Assert.True(
                    MathF.Abs(pipeline.PeakLevel - clampedExpectedPeak) <= 1e-4f,
                    $"Peak mismatch block={block}: actual={pipeline.PeakLevel} expected={clampedExpectedPeak}");
            }
        }
    }

    [Fact]
    public void FusedUnityPipelineHandlesDynamicDelayChangesRampsAndPreparedBoundsZeroAlloc()
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: 2,
            outputSampleRate: 48000,
            outputChannels: 2,
            initialGain: 1.0f,
            initialDelayMs: 0,
            isMuted: false,
            baseJitterBufferMs: 10);

        const int frames = 480;
        float[] src = new float[frames * 2];
        Array.Fill(src, 0.4f);
        byte[] dst = new byte[frames * 2 * sizeof(float)];

        // Test TryWritePreparedSamples validation & capacity limits.
        Assert.Equal(AudioProcessResult.InvalidFrameCount, pipeline.TryWritePreparedSamples(src, -1));
        Assert.Equal(AudioProcessResult.InvalidFrameCount, pipeline.TryWritePreparedSamples(src.AsSpan(0, 10), frames));
        Assert.Equal(
            AudioProcessResult.CapacityExceeded,
            pipeline.TryWritePreparedSamples(
                new float[(pipeline.MaxPreparedSourceFrames + 1) * 2],
                pipeline.MaxPreparedSourceFrames + 1));

        // Warm up steady state + all dynamic transitions (delay increase/decrease, boost, mute/unmute, fade/crossfade)
        // across multiple cycles so static initializers (FadeInTable) and tiered-JIT/PGO thresholds (>30 calls)
        // complete before entering the 0-alloc measurement window.
        for (int cycle = 0; cycle < 4; cycle++)
        {
            pipeline.DelayMs = 0;
            pipeline.Gain = 1.0f;
            pipeline.IsMuted = false;
            for (int i = 0; i < 60; i++)
            {
                if (i == 10) pipeline.DelayMs = 25;
                if (i == 20) pipeline.Gain = 1.4f;
                if (i == 30) pipeline.IsMuted = true;
                if (i == 40) pipeline.IsMuted = false;
                if (i == 50) pipeline.DelayMs = 5;
                Assert.Equal(AudioProcessResult.Success, pipeline.TryWritePreparedSamples(src, frames));
                Assert.Equal(dst.Length, pipeline.Read(dst));
            }
        }

        pipeline.DelayMs = 0;
        pipeline.Gain = 1.0f;
        pipeline.IsMuted = false;
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal(AudioProcessResult.Success, pipeline.TryWritePreparedSamples(src, frames));
            Assert.Equal(dst.Length, pipeline.Read(dst));
        }

        // Measure 0 B allocation across steady state, gain ramp, mute toggle, and live delay change!
        // Keep xUnit Assert.* calls outside the allocation measurement window because xUnit v3's
        // generic Assert.Equal allocates comparer wrappers per call.
        bool allOk = true;
        bool allFinite = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 60; i++)
        {
            if (i == 10) pipeline.DelayMs = 25;
            if (i == 20) pipeline.Gain = 1.4f;
            if (i == 30) pipeline.IsMuted = true;
            if (i == 40) pipeline.IsMuted = false;
            if (i == 50) pipeline.DelayMs = 5;

            if (pipeline.TryWritePreparedSamples(src, frames) != AudioProcessResult.Success)
            {
                allOk = false;
            }

            if (pipeline.Read(dst) != dst.Length)
            {
                allOk = false;
            }

            ReadOnlySpan<float> outFloats = MemoryMarshal.Cast<byte, float>(dst);
            for (int s = 0; s < outFloats.Length; s++)
            {
                if (!float.IsFinite(outFloats[s]))
                {
                    allFinite = false;
                }
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allOk);
        Assert.True(allFinite);
        Assert.Equal(0L, allocated);

        // Also verify CapacityExceeded on a remapped (5.1 -> Stereo) pipeline where scratch is bounded.
        using (var remappedPipe = new BufferedOutputPipeline(48000, 6, 48000, 2, initialDelayMs: 0, baseJitterBufferMs: 0))
        {
            int overFrames = remappedPipe.MaxPreparedSourceFrames + 1;
            Assert.Equal(
                AudioProcessResult.CapacityExceeded,
                remappedPipe.TryWritePreparedSamples(new float[overFrames * 6], overFrames));
        }

        // After Dispose, TryWritePreparedSamples returns SessionStopped cleanly without throwing.
        pipeline.Dispose();
        Assert.Equal(AudioProcessResult.SessionStopped, pipeline.TryWritePreparedSamples(src, frames));
    }

    [Fact]
    public void InvariantGlobalizationHandlesUnicodeDeviceNamesSettingsAndHeadlessUi()
    {
        var unicodeDevices = new List<AudioDeviceInfo>
        {
            new("dev-source-üöäß", "Lautsprecher (Übung Großstraße — 48 kHz)", 48000, 2, true),
            new("dev-bt-tr-İıŞĞ", "İstanbul Şehir Kulaklık 🎧 (BT)", 44100, 2, false),
            new("dev-bt-jp-ar", "ソニー ヘッドホン / سماعات بلوتوث 🔊", 48000, 2, false),
        };

        string tempDir = Path.Combine(Path.GetTempPath(), $"dualaudio-unicode-{Guid.NewGuid():N}");
        try
        {
            var initialSettings = new DualAudioSettings
            {
                SourceDeviceId = unicodeDevices[0].Id,
                OutputADeviceId = unicodeDevices[1].Id,
                OutputBDeviceId = unicodeDevices[2].Id,
                VolumeA = 125,
                VolumeB = 85,
                DelayMsA = 40,
                DelayMsB = 15,
                MutedA = false,
                MutedB = false,
                ThemePreference = "dark",
            };

            Assert.True(AppSettingsStore.TrySave(initialSettings, tempDir));
            DualAudioSettings? loaded = AppSettingsStore.TryLoad(tempDir);
            Assert.NotNull(loaded);
            Assert.Equal(unicodeDevices[0].Id, loaded.SourceDeviceId);
            Assert.Equal(unicodeDevices[1].Id, loaded.OutputADeviceId);
            Assert.Equal(unicodeDevices[2].Id, loaded.OutputBDeviceId);
            Assert.Equal(125, loaded.VolumeA);
            Assert.Equal(40, loaded.DelayMsA);

            // Verify invariant numeric formatting is deterministic regardless of system locale.
            Assert.Equal("44.1", (44100 / 1000.0).ToString("0.#", CultureInfo.InvariantCulture));

            // Run DualAudioApp headless with the Unicode device list & persisted settings.
            using var devices = new StaticUnicodeDeviceService(unicodeDevices);
            using var router = new HeadlessAudioRouter(devices);
            using FontLibrary? fonts = FontLibrary.CreateDefault();
            var app = new DualAudioApp(devices, router, settingsDirectoryOverride: tempDir);

            using var host = new HeadlessHost(
                app,
                new HeadlessOptions
                {
                    Width = 840,
                    Height = 616,
                    Frame = WindowFrame.Custom,
                    Fonts = fonts,
                    Render = false,
                });

            host.Settle();
            Assert.Empty(host.Check());

            host.Click("Start Routing", Role.Button);
            host.Settle();
            Assert.True(router.Status.IsRunning);
            Assert.Empty(host.Check());

            host.Click("Stop Routing", Role.Button);
            host.Settle();
            Assert.False(router.Status.IsRunning);
            host.Close();
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void DelayRingBufferOversizedWriteRetainsNewestFrames()
    {
        var ring = new DelayRingBuffer(sampleRate: 48000, channels: 2, initialDelayMs: 0, baseJitterBufferMs: 0);
        int cap = ring.CapacityFrames;
        int totalFrames = cap + 5;
        float[] src = new float[totalFrames * 2];
        for (int f = 0; f < totalFrames; f++)
        {
            src[f * 2] = f + 1.0f;
            src[(f * 2) + 1] = -(f + 1.0f);
        }

        ring.WriteFrames(src);
        Assert.Equal(5L, ring.OverflowDrops);

        // Drain the entire ring in chunks; first frame read must be frame index 5 (value 6.0f),
        // skipping the 32-frame initial fade-in ramp when verifying exact steady samples.
        float[] outBuf = new float[cap * 2];
        int read = ring.ReadFrames(outBuf);
        Assert.Equal(cap, read);

        // Frame 32 in outBuf corresponds to source frame index (5 + 32 = 37 -> value 38.0f),
        // and final frame (cap - 1) corresponds to source frame index (totalFrames - 1 -> value totalFrames).
        Assert.Equal(38.0f, outBuf[32 * 2], precision: 4);
        Assert.Equal(-38.0f, outBuf[(32 * 2) + 1], precision: 4);
        Assert.Equal((float)totalFrames, outBuf[(cap - 1) * 2], precision: 4);
        Assert.Equal(-(float)totalFrames, outBuf[((cap - 1) * 2) + 1], precision: 4);
    }

    [Fact]
    public void AudioDecoderPlanRejectsMalformedFormatsAndPreservesUnsupportedSilence()
    {
        // Invalid SampleRate <= 0 must produce IsValid == false.
        var badRate = new AudioSampleFormat(0, 2, 8, AudioSampleEncoding.Float32).CreateDecoderPlan();
        Assert.False(badRate.IsValid);

        // Stereo PCM16 requires exact packed BlockAlign == 4; 2 or 6 must be rejected.
        var badAlignSmall = new AudioSampleFormat(48000, 2, 2, AudioSampleEncoding.Pcm16).CreateDecoderPlan();
        var badAlignWide = new AudioSampleFormat(48000, 2, 6, AudioSampleEncoding.Pcm16).CreateDecoderPlan();
        Assert.False(badAlignSmall.IsValid);
        Assert.False(badAlignWide.IsValid);

        float[] dst = [1.0f, 1.0f, 1.0f, 1.0f];
        byte[] raw = new byte[16];
        Assert.Equal(0, AudioFormatNormalizer.ConvertToFloat32(raw, in badAlignSmall, dst));
        Assert.Equal(0, AudioFormatNormalizer.ConvertToFloat32(raw, in badAlignWide, dst));

        // Unsupported encoding with positive rate/channels/blockAlign remains valid and outputs silence.
        var unsupported = new AudioSampleFormat(48000, 2, 4, AudioSampleEncoding.Unsupported).CreateDecoderPlan();
        Assert.True(unsupported.IsValid);
        int frames = AudioFormatNormalizer.ConvertToFloat32(raw.AsSpan(0, 8), in unsupported, dst);
        Assert.Equal(2, frames);
        Assert.Equal([0.0f, 0.0f, 0.0f, 0.0f], dst);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public void RampToMuteWithInfiniteSamplesProducesZeroWithoutNaN(int channels)
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: channels,
            outputSampleRate: 48000,
            outputChannels: channels,
            initialGain: 1.0f,
            initialDelayMs: 0,
            isMuted: false,
            baseJitterBufferMs: 0);

        const int frames = 480; // 10 ms > 5 ms gain ramp (240 frames), so ramp reaches 0.0f mid-block
        float[] warm = new float[frames * channels];
        Array.Fill(warm, 0.25f);
        byte[] dst = new byte[frames * channels * sizeof(float)];

        // Warm past 32-frame fade-in so pipeline is steady at gain 1.0.
        for (int b = 0; b < 2; b++)
        {
            pipeline.WriteSourceSamples(warm, frames);
            pipeline.Read(dst);
        }

        // Trigger ramp-to-mute and feed ±Inf samples across the ramp-to-zero transition.
        float[] infBlock = new float[frames * channels];
        for (int i = 0; i < infBlock.Length; i++)
        {
            infBlock[i] = (i & 1) == 0 ? float.PositiveInfinity : float.NegativeInfinity;
        }

        pipeline.IsMuted = true;
        pipeline.WriteSourceSamples(infBlock, frames);
        pipeline.Read(dst);

        ReadOnlySpan<float> outFloats = MemoryMarshal.Cast<byte, float>(dst);
        // Once the 5 ms ramp (~240 frames) finishes, every remaining frame MUST be exact 0.0f (no NaN from ±Inf * 0.0f!).
        for (int f = 250; f < frames; f++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                float v = outFloats[(f * channels) + ch];
                Assert.False(float.IsNaN(v), $"NaN detected at frame {f} ch {ch} after ramp-to-mute!");
                Assert.Equal(0.0f, v);
            }
        }
    }

    [Theory]
    [InlineData(false, 48000)]
    [InlineData(true, 48000)]
    [InlineData(false, 44100)]
    [InlineData(true, 44100)]
    public void SplitBlockRampToMuteResidualProducesExactZeroForInfiniteSamples(bool usePrepared, int outputRate)
    {
        // Reproduces exact float32 residual (7.85e-7f < 1e-6f) after 240 downward ramp steps at 48 kHz
        // across consecutive 240-frame blocks so block #2 must clear directly instead of multiplying ±Inf * 0.0f.
        const int channels = 2;
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: channels,
            outputSampleRate: outputRate,
            outputChannels: channels,
            initialGain: 1.0f,
            initialDelayMs: 0,
            isMuted: false,
            baseJitterBufferMs: 0);

        int rampFrames = (int)MathF.Max(1.0f, outputRate * 0.005f);
        int srcFrames = outputRate == 48000 ? rampFrames : 260;
        float[] warm = new float[srcFrames * channels];
        Array.Fill(warm, 0.25f);
        byte[] dst = new byte[rampFrames * channels * sizeof(float)];

        for (int b = 0; b < 3; b++)
        {
            pipeline.WriteSourceSamples(warm, srcFrames);
            if (usePrepared)
            {
                Assert.Equal(AudioProcessResult.Success, pipeline.TryReadPrepared(dst, out _));
            }
            else
            {
                pipeline.Read(dst);
            }
        }

        // Block 1: ramps down exactly rampFrames steps to float32 residual (~7.85e-7f at 48 kHz).
        pipeline.IsMuted = true;
        pipeline.WriteSourceSamples(warm, srcFrames);
        if (usePrepared)
        {
            Assert.Equal(AudioProcessResult.Success, pipeline.TryReadPrepared(dst, out _));
        }
        else
        {
            pipeline.Read(dst);
        }

        // Block 2: feed ±Inf samples when currentGain is the tiny < 1e-6f residual and desiredGain == 0.0f.
        float[] infBlock = new float[srcFrames * channels];
        for (int i = 0; i < infBlock.Length; i++)
        {
            infBlock[i] = (i & 1) == 0 ? float.PositiveInfinity : float.NegativeInfinity;
        }

        pipeline.WriteSourceSamples(infBlock, srcFrames);
        if (usePrepared)
        {
            Assert.Equal(AudioProcessResult.Success, pipeline.TryReadPrepared(dst, out int br));
            Assert.Equal(dst.Length, br);
        }
        else
        {
            Assert.Equal(dst.Length, pipeline.Read(dst));
        }

        ReadOnlySpan<float> outFloats = MemoryMarshal.Cast<byte, float>(dst);
        for (int i = 0; i < outFloats.Length; i++)
        {
            Assert.False(float.IsNaN(outFloats[i]), $"NaN leaked at sample {i} on split-block residual mute!");
            Assert.Equal(0.0f, outFloats[i]);
        }
        Assert.Equal(0.0f, pipeline.PeakLevel);
    }

    [Theory]
    [InlineData(48000, 2, 48000, 2)]
    [InlineData(48000, 2, 44100, 2)]
    [InlineData(48000, 1, 44100, 1)]
    public void TryReadPreparedRespectsBoundsAndAllocatesZeroBytes(
        int srcRate,
        int srcCh,
        int dstRate,
        int dstCh)
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: srcRate,
            sourceChannels: srcCh,
            outputSampleRate: dstRate,
            outputChannels: dstCh,
            initialGain: 1.15f,
            initialDelayMs: 10);

        int srcFrames = srcRate / 100;
        int dstFrames = dstRate / 100;
        float[] src = new float[srcFrames * srcCh];
        Array.Fill(src, 0.3f);
        byte[] dst = new byte[dstFrames * dstCh * sizeof(float)];

        Assert.Equal(AudioProcessResult.InvalidFrameCount, pipeline.TryReadPrepared(Span<byte>.Empty, out int zeroBytes));
        Assert.Equal(0, zeroBytes);

        if (srcRate != dstRate)
        {
            // Exceeding the 200 ms pre-allocated resampler capacity must return CapacityExceeded without allocating.
            byte[] oversized = new byte[(dstRate) * dstCh * sizeof(float)];
            Assert.Equal(AudioProcessResult.CapacityExceeded, pipeline.TryReadPrepared(oversized, out int overBytes));
            Assert.Equal(0, overBytes);
        }

        // Warm up steady state past .NET TieredCompilation / PGO call-counting thresholds (>30 calls).
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(AudioProcessResult.Success, pipeline.TryWritePreparedSamples(src, srcFrames));
            Assert.Equal(AudioProcessResult.Success, pipeline.TryReadPrepared(dst, out int br));
            Assert.Equal(dst.Length, br);
        }

        bool allOk = true;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 60; i++)
        {
            if (pipeline.TryWritePreparedSamples(src, srcFrames) != AudioProcessResult.Success)
            {
                allOk = false;
            }

            if (pipeline.TryReadPrepared(dst, out int br) != AudioProcessResult.Success || br != dst.Length)
            {
                allOk = false;
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allOk);
        Assert.Equal(0L, allocated);

        pipeline.Dispose();
        Assert.Equal(AudioProcessResult.SessionStopped, pipeline.TryReadPrepared(dst, out int stoppedBytes));
        Assert.Equal(0, stoppedBytes);
    }

    [Fact]
    public void RealtimeAudioKernelsContainZeroHeapAllocatingIlInstructions()
    {
        Assembly coreAssembly = typeof(BufferedOutputPipeline).Assembly;
        string assemblyPath = coreAssembly.Location;
        Assert.False(string.IsNullOrWhiteSpace(assemblyPath));
        Assert.True(File.Exists(assemblyPath));

        using FileStream stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();

        var worklist = new Queue<MethodDefinitionHandle>();
        var visited = new HashSet<MethodDefinitionHandle>();
        int rootCount = 0;

        foreach (MethodDefinitionHandle methodHandle in reader.MethodDefinitions)
        {
            MethodDefinition methodDef = reader.GetMethodDefinition(methodHandle);
            if (HasRealtimeAudioAttribute(reader, methodDef))
            {
                rootCount++;
                if (visited.Add(methodHandle))
                {
                    worklist.Enqueue(methodHandle);
                }
            }
        }

        var violations = new List<string>();
        while (worklist.Count > 0)
        {
            MethodDefinitionHandle currentHandle = worklist.Dequeue();
            MethodDefinition methodDef = reader.GetMethodDefinition(currentHandle);
            int rva = methodDef.RelativeVirtualAddress;
            if (rva <= 0)
            {
                continue;
            }

            bool isColdThrowHelper = IsColdThrowHelper(reader, methodDef);
            MethodBodyBlock body = peReader.GetMethodBody(rva);
            ReadOnlySpan<byte> il = body.GetILBytes();
            ScanIlForAllocationsAndCallees(reader, methodDef, il, isColdThrowHelper, visited, worklist, violations);
        }

        // Guard against silently auditing 0 methods or missing transitive callees.
        Assert.True(rootCount >= 12, $"Expected at least 12 [RealtimeAudio] roots in DualAudio.Core, found {rootCount}.");
        Assert.True(visited.Count > rootCount, $"Expected transitive callees beyond {rootCount} roots, visited only {visited.Count}.");
        Assert.True(
            violations.Count == 0,
            $"Heap-allocating IL opcodes detected in [RealtimeAudio] transitive call graph:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    private static bool IsColdThrowHelper(MetadataReader reader, MethodDefinition methodDef)
    {
        string name = reader.GetString(methodDef.Name);
        return name.StartsWith("Throw", StringComparison.Ordinal);
    }

    private static bool HasRealtimeAudioAttribute(MetadataReader reader, MethodDefinition methodDef)
    {
        foreach (CustomAttributeHandle attrHandle in methodDef.GetCustomAttributes())
        {
            CustomAttribute attr = reader.GetCustomAttribute(attrHandle);
            EntityHandle ctor = attr.Constructor;
            string? typeName = ctor.Kind switch
            {
                HandleKind.MethodDefinition => GetDeclaringTypeName(reader, reader.GetMethodDefinition((MethodDefinitionHandle)ctor)),
                HandleKind.MemberReference => GetMemberRefParentName(reader, reader.GetMemberReference((MemberReferenceHandle)ctor)),
                _ => null,
            };

            if (string.Equals(typeName, nameof(RealtimeAudioAttribute), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetDeclaringTypeName(MetadataReader reader, MethodDefinition methodDef)
    {
        TypeDefinition typeDef = reader.GetTypeDefinition(methodDef.GetDeclaringType());
        return reader.GetString(typeDef.Name);
    }

    private static string? GetMemberRefParentName(MetadataReader reader, MemberReference memberRef)
    {
        EntityHandle parent = memberRef.Parent;
        return parent.Kind switch
        {
            HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Name),
            HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)parent).Name),
            _ => null,
        };
    }

    private static string FormatMethodName(MetadataReader reader, MethodDefinition methodDef)
    {
        string typeName = GetDeclaringTypeName(reader, methodDef);
        string methodName = reader.GetString(methodDef.Name);
        return $"{typeName}.{methodName}";
    }

    private static void ScanIlForAllocationsAndCallees(
        MetadataReader reader,
        MethodDefinition methodDef,
        ReadOnlySpan<byte> il,
        bool isColdThrowHelper,
        HashSet<MethodDefinitionHandle> visited,
        Queue<MethodDefinitionHandle> worklist,
        List<string> violations)
    {
        string fullName = FormatMethodName(reader, methodDef);
        int pc = 0;

        while (pc < il.Length)
        {
            int offset = pc;
            byte op = il[pc++];

            if (op == 0xFE)
            {
                byte op2 = il[pc++];
                if (op2 == 0x06 || op2 == 0x07) // ldftn / ldvirtftn <methodToken>
                {
                    int token = MemoryMarshal.Read<int>(il.Slice(pc, 4));
                    EnqueueInternalCallee(reader, token, visited, worklist);
                }

                pc += GetTwoByteOperandSize(op2);
                continue;
            }

            if (op == 0x27 || op == 0x28 || op == 0x6F) // jmp / call / callvirt <methodToken>
            {
                int token = MemoryMarshal.Read<int>(il.Slice(pc, 4));
                EnqueueInternalCallee(reader, token, visited, worklist);
                pc += 4;
                continue;
            }

            if (op == 0x8D) // newarr <token>
            {
                violations.Add($"{fullName} @ IL_{offset:X4}: forbidden 'newarr' instruction.");
                pc += 4;
                continue;
            }

            if (op == 0x8C) // box <token>
            {
                violations.Add($"{fullName} @ IL_{offset:X4}: forbidden 'box' instruction.");
                pc += 4;
                continue;
            }

            if (op == 0x73) // newobj <ctorToken>
            {
                int token = MemoryMarshal.Read<int>(il.Slice(pc, 4));
                pc += 4;

                if (!IsValueTypeConstructorToken(reader, token, out string ctorDesc))
                {
                    if (!(isColdThrowHelper && ctorDesc.EndsWith("Exception", StringComparison.Ordinal)))
                    {
                        violations.Add($"{fullName} @ IL_{offset:X4}: forbidden reference-type 'newobj {ctorDesc}'.");
                    }
                }

                continue;
            }

            if (op == 0x45) // switch <uint32 count> <count * int32>
            {
                uint count = MemoryMarshal.Read<uint>(il.Slice(pc, 4));
                pc += 4 + checked((int)(count * 4));
                continue;
            }

            pc += GetSingleByteOperandSize(op);
        }
    }

    private static void EnqueueInternalCallee(
        MetadataReader reader,
        int token,
        HashSet<MethodDefinitionHandle> visited,
        Queue<MethodDefinitionHandle> worklist)
    {
        EntityHandle handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        }

        if (handle.Kind == HandleKind.MethodDefinition)
        {
            var defHandle = (MethodDefinitionHandle)handle;
            if (visited.Add(defHandle))
            {
                worklist.Enqueue(defHandle);
            }
        }
    }

    private static bool IsValueTypeConstructorToken(MetadataReader reader, int token, out string description)
    {
        EntityHandle handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token);
        EntityHandle parent;

        if (handle.Kind == HandleKind.MethodDefinition)
        {
            MethodDefinition ctorDef = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            parent = ctorDef.GetDeclaringType();
        }
        else if (handle.Kind == HandleKind.MemberReference)
        {
            MemberReference memberRef = reader.GetMemberReference((MemberReferenceHandle)handle);
            parent = memberRef.Parent;
        }
        else
        {
            description = $"token 0x{token:X8}";
            return false;
        }

        if (parent.Kind == HandleKind.TypeDefinition)
        {
            TypeDefinition td = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
            string name = reader.GetString(td.Name);
            description = name;
            return IsValueTypeBase(reader, td.BaseType);
        }

        if (parent.Kind == HandleKind.TypeReference)
        {
            TypeReference tr = reader.GetTypeReference((TypeReferenceHandle)parent);
            string ns = reader.GetString(tr.Namespace);
            string name = reader.GetString(tr.Name);
            description = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            return IsKnownBclValueType(ns, name);
        }

        if (parent.Kind == HandleKind.TypeSpecification)
        {
            // Generic instantiation (e.g. ReadOnlySpan<T>, Span<T>, Vector128<T>, Vector256<T>).
            // Inspect signature bytes for ELEMENT_TYPE_VALUETYPE (0x11) inside GENERICINST (0x15).
            TypeSpecification ts = reader.GetTypeSpecification((TypeSpecificationHandle)parent);
            BlobReader blob = reader.GetBlobReader(ts.Signature);
            byte first = blob.ReadByte();
            if (first == 0x15 && blob.RemainingBytes > 0) // ELEMENT_TYPE_GENERICINST
            {
                byte kind = blob.ReadByte();
                if (kind == 0x11) // ELEMENT_TYPE_VALUETYPE
                {
                    description = "generic valuetype";
                    return true;
                }
            }

            description = "generic reference type";
            return false;
        }

        description = $"parentKind={parent.Kind}";
        return false;
    }

    private static bool IsValueTypeBase(MetadataReader reader, EntityHandle baseType)
    {
        if (baseType.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        TypeReference tr = reader.GetTypeReference((TypeReferenceHandle)baseType);
        return string.Equals(reader.GetString(tr.Namespace), "System", StringComparison.Ordinal)
            && string.Equals(reader.GetString(tr.Name), "ValueType", StringComparison.Ordinal);
    }

    private static bool IsKnownBclValueType(string ns, string name) =>
        (ns == "System" && name is "Span`1" or "ReadOnlySpan`1" or "TimeSpan" or "Guid" or "DateTime")
        || (ns == "System.Runtime.Intrinsics" && name is "Vector64`1" or "Vector128`1" or "Vector256`1" or "Vector512`1")
        || (ns == "System.Numerics" && name is "Vector`1");

    private static int GetSingleByteOperandSize(byte op) => op switch
    {
        // InlineNone (0 bytes)
        0x00 or 0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x07 or 0x08 or 0x09 or 0x0A or 0x0B or 0x0C or 0x0D
            or 0x14 or 0x15 or 0x16 or 0x17 or 0x18 or 0x19 or 0x1A or 0x1B or 0x1C or 0x1D or 0x1E
            or 0x25 or 0x26 or 0x2A
            or 0x46 or 0x47 or 0x48 or 0x49 or 0x4A or 0x4B or 0x4C or 0x4D or 0x4E or 0x4F
            or 0x50 or 0x51 or 0x52 or 0x53 or 0x54 or 0x55 or 0x56 or 0x57 or 0x58 or 0x59 or 0x5A or 0x5B or 0x5C or 0x5D or 0x5E or 0x5F
            or 0x60 or 0x61 or 0x62 or 0x63 or 0x64 or 0x65 or 0x66 or 0x67 or 0x68 or 0x69 or 0x6A or 0x6B or 0x6C or 0x6D or 0x6E
            or 0x76 or 0x7A
            or 0x82 or 0x83 or 0x84 or 0x85 or 0x86 or 0x87 or 0x88 or 0x89 or 0x8A or 0x8B or 0x8E
            or 0x90 or 0x91 or 0x92 or 0x93 or 0x94 or 0x95 or 0x96 or 0x97 or 0x98 or 0x99 or 0x9A or 0x9B or 0x9C or 0x9D or 0x9E or 0x9F
            or 0xA0 or 0xA1 or 0xA2
            or 0xB3 or 0xB4 or 0xB5 or 0xB6 or 0xB7 or 0xB8 or 0xB9 or 0xBA or 0xBB or 0xBC or 0xBD or 0xBE or 0xBF
            or 0xC3
            or 0xD1 or 0xD2 or 0xD3 or 0xD4 or 0xD5 or 0xD6 or 0xD7 or 0xD8 or 0xD9 or 0xDA or 0xDB or 0xDC or 0xDF or 0xE0 => 0,

        // ShortInlineVar / ShortInlineI / ShortInlineBrTarget (1 byte)
        0x0E or 0x0F or 0x10 or 0x11 or 0x12 or 0x13 or 0x1F
            or 0x2B or 0x2C or 0x2D or 0x2E or 0x2F
            or 0x30 or 0x31 or 0x32 or 0x33 or 0x34 or 0x35 or 0x36 or 0x37
            or 0xDE => 1,

        // InlineI / ShortInlineR / InlineBrTarget / InlineMethod / InlineSig / InlineType / InlineField / InlineString / InlineTok (4 bytes)
        0x20 or 0x22 or 0x27 or 0x28 or 0x29
            or 0x38 or 0x39 or 0x3A or 0x3B or 0x3C or 0x3D or 0x3E or 0x3F
            or 0x40 or 0x41 or 0x42 or 0x43 or 0x44
            or 0x6F or 0x70 or 0x71 or 0x72 or 0x73 or 0x74 or 0x75 or 0x79
            or 0x7B or 0x7C or 0x7D or 0x7E or 0x7F or 0x80 or 0x81
            or 0x8C or 0x8D or 0x8F
            or 0xA3 or 0xA4 or 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xDD => 4,

        // InlineI8 / InlineR (8 bytes)
        0x21 or 0x23 => 8,

        _ => throw new InvalidOperationException($"Unhandled single-byte CIL opcode 0x{op:X2}."),
    };

    private static int GetTwoByteOperandSize(byte op2) => op2 switch
    {
        // InlineNone (0 bytes)
        0x00 or 0x01 or 0x02 or 0x03 or 0x04 or 0x05
            or 0x0F or 0x11 or 0x13 or 0x14 or 0x17 or 0x18 or 0x1A => 0,

        // ShortInlineI (1 byte): unaligned., no.
        0x12 or 0x19 => 1,

        // InlineVar (2 bytes): ldarg, ldarga, starg, ldloc, ldloca, stloc
        0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x0E => 2,

        // InlineMethod / InlineType (4 bytes): ldftn, ldvirtftn, initobj, constrained., sizeof
        0x06 or 0x07 or 0x15 or 0x16 or 0x1C => 4,

        _ => throw new InvalidOperationException($"Unhandled two-byte CIL opcode 0xFE 0x{op2:X2}."),
    };

    private sealed class StaticUnicodeDeviceService(IReadOnlyList<AudioDeviceInfo> devices) : IAudioDeviceService
    {
        public event Action? DevicesChanged { add { } remove { } }
        public IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices() => devices;
        public string? GetDefaultRenderDeviceId() => devices.Count > 0 ? devices[0].Id : null;
        public void Dispose() { }
    }
}
