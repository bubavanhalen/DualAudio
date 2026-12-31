using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using DualAudio.Audio;

namespace DualAudio.Benchmarks;

internal static class Program
{
    private const int AudioBlockDurationMs = 10;
    private const int WarmupIterations = 2_000;
    private const int MeasuredIterations = 20_000;

    // Reused across all 10 benchmarks to avoid 160 KB LOH allocation churn between measurements.
    private static readonly long[] SampleTicks = new long[MeasuredIterations];

    private static volatile float _floatSink;
    private static volatile int _intSink;

    private static int Main()
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        Console.WriteLine(string.Create(inv, $"DualAudio Performance & Allocation Suite (.NET {Environment.Version})"));
        Console.WriteLine(string.Create(inv, $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})"));
        Console.WriteLine(string.Create(inv, $"Runtime: {(RuntimeFeature.IsDynamicCodeCompiled ? "JIT" : "Native AOT")}"));
        Console.WriteLine(string.Create(inv, $"SIMD Vector<float>.Count: {Vector<float>.Count} ({Vector<float>.Count * 32}-bit), HardwareAccelerated: {Vector.IsHardwareAccelerated}, ISA: AVX2={Avx2.IsSupported} FMA={Fma.IsSupported} SSE41={Sse41.IsSupported}"));
        Console.WriteLine(string.Create(inv, $"Workload: {MeasuredIterations:N0} x {AudioBlockDurationMs} ms audio blocks ({MeasuredIterations * AudioBlockDurationMs / 1000.0:0.0} s simulated audio per benchmark)"));
        Console.WriteLine();
        Console.WriteLine(string.Create(inv, $"| {"Benchmark",-56} | {"Mean (ns)",10} | {"p99 (ns)",10} | {"CPU %",7} | {"Realtime",10} | {"Alloc",7} | {"GC 0/1/2",8} |"));
        Console.WriteLine($"|{new string('-', 58)}|{new string('-', 12)}|{new string('-', 12)}|{new string('-', 9)}|{new string('-', 12)}|{new string('-', 9)}|{new string('-', 10)}|");

        bool anyAllocationDetected = false;

        anyAllocationDetected |= BenchFloat32Decode();
        anyAllocationDetected |= BenchPcm16SimdDecode();
        anyAllocationDetected |= BenchPcm32SimdDecode();
        anyAllocationDetected |= BenchSurround51ToStereo();
        anyAllocationDetected |= BenchDelayRingBuffer();
        anyAllocationDetected |= BenchPipelineUnityRateBoost();
        anyAllocationDetected |= BenchPipelineResample48To441();
        anyAllocationDetected |= BenchPipelineSurround48To441();
        anyAllocationDetected |= BenchFullDualBluetoothFanOut();
        anyAllocationDetected |= BenchLiveUiSliderUpdates();

        Console.WriteLine();
        if (anyAllocationDetected)
        {
            Console.Error.WriteLine("FAILED: One or more real-time benchmarks allocated heap memory!");
            return 1;
        }

        if (float.IsNaN(_floatSink) && _intSink == int.MinValue)
        {
            Console.WriteLine();
        }

        Console.WriteLine("PASSED: All real-time audio & live-control hot paths achieved 0 B allocated and 0 GC collections.");
        return 0;
    }

    private static bool BenchFloat32Decode()
    {
        AudioDecoderPlan plan = AudioSampleFormat.CreateIeeeFloat32(48000, 2).CreateDecoderPlan();
        float[] srcFloats = CreateSine(480, 2, 48000);
        byte[] srcBytes = MemoryMarshal.AsBytes(srcFloats.AsSpan()).ToArray();
        float[] dst = new float[480 * 2];

        return RunBenchmark(
            "AudioFormatNormalizer.ConvertToFloat32 (Float32 48k 2ch)",
            () =>
            {
                int frames = AudioFormatNormalizer.ConvertToFloat32(srcBytes, in plan, dst);
                _floatSink = dst[0] + dst[^1];
                _intSink = frames;
            });
    }

    private static bool BenchPcm16SimdDecode()
    {
        AudioDecoderPlan plan = AudioSampleFormat.CreatePcm(48000, 16, 2).CreateDecoderPlan();
        short[] pcm = new short[480 * 2];
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (short)((i * 97) % 32767);
        }

        byte[] srcBytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
        float[] dst = new float[480 * 2];

        return RunBenchmark(
            "AudioFormatNormalizer.ConvertToFloat32 (PCM16 SIMD)",
            () =>
            {
                int frames = AudioFormatNormalizer.ConvertToFloat32(srcBytes, in plan, dst);
                _floatSink = dst[0] + dst[^1];
                _intSink = frames;
            });
    }

    private static bool BenchPcm32SimdDecode()
    {
        AudioDecoderPlan plan = AudioSampleFormat.CreatePcm(48000, 32, 2).CreateDecoderPlan();
        int[] pcm = new int[480 * 2];
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = i * 1_234_567;
        }

        byte[] srcBytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
        float[] dst = new float[480 * 2];

        return RunBenchmark(
            "AudioFormatNormalizer.ConvertToFloat32 (PCM32 SIMD)",
            () =>
            {
                int frames = AudioFormatNormalizer.ConvertToFloat32(srcBytes, in plan, dst);
                _floatSink = dst[0] + dst[^1];
                _intSink = frames;
            });
    }

    private static bool BenchSurround51ToStereo()
    {
        float[] src = CreateSine(480, 6, 48000);
        float[] dst = new float[480 * 2];

        return RunBenchmark(
            "AudioFormatNormalizer.RemapChannels (5.1 -> Stereo)",
            () =>
            {
                AudioFormatNormalizer.RemapChannels(src, 6, dst, 2, 480);
                _floatSink = dst[0] + dst[^1];
            });
    }

    private static bool BenchDelayRingBuffer()
    {
        var ring = new DelayRingBuffer(48000, 2, initialDelayMs: 150);
        float[] src = CreateSine(480, 2, 48000);
        float[] dst = new float[480 * 2];

        return RunBenchmark(
            "DelayRingBuffer Write+Read (48k 2ch, 150 ms delay)",
            () =>
            {
                ring.WriteFrames(src);
                ring.ReadFrames(dst);
                _floatSink = dst[0] + dst[^1];
            });
    }

    private static bool BenchPipelineUnityRateBoost()
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: 2,
            outputSampleRate: 48000,
            outputChannels: 2,
            initialGain: 1.25f,
            initialDelayMs: 40);

        float[] src = CreateSine(480, 2, 48000);
        byte[] dst = new byte[480 * 2 * sizeof(float)];

        return RunBenchmark(
            "BufferedOutputPipeline (48k -> 48k, 1.25x SIMD gain)",
            () =>
            {
                pipeline.WriteSourceSamples(src, 480);
                int read = pipeline.Read(dst);
                _intSink = read ^ dst[0] ^ dst[^1];
            });
    }

    private static bool BenchPipelineResample48To441()
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: 2,
            outputSampleRate: 44100,
            outputChannels: 2,
            initialGain: 1.25f,
            initialDelayMs: 85);

        float[] src = CreateSine(480, 2, 48000);
        byte[] dst = new byte[441 * 2 * sizeof(float)];

        return RunBenchmark(
            "BufferedOutputPipeline (48k -> 44.1k Sinc + SIMD gain)",
            () =>
            {
                pipeline.WriteSourceSamples(src, 480);
                int read = pipeline.Read(dst);
                _intSink = read ^ dst[0] ^ dst[^1];
            });
    }

    private static bool BenchPipelineSurround48To441()
    {
        using var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: 48000,
            sourceChannels: 6,
            outputSampleRate: 44100,
            outputChannels: 2,
            initialGain: 0.85f,
            initialDelayMs: 120);

        float[] src = CreateSine(480, 6, 48000);
        byte[] dst = new byte[441 * 2 * sizeof(float)];

        return RunBenchmark(
            "BufferedOutputPipeline (48k 5.1 -> 44.1k 2ch + 120 ms)",
            () =>
            {
                pipeline.WriteSourceSamples(src, 480);
                int read = pipeline.Read(dst);
                _intSink = read ^ dst[0] ^ dst[^1];
            });
    }

    private static bool BenchFullDualBluetoothFanOut()
    {
        // End-to-end simulation: 48 kHz loopback capture -> AirPods (44.1 kHz, 0 ms) + Pixel Buds (48 kHz, 85 ms).
        AudioDecoderPlan sourcePlan = AudioSampleFormat.CreateIeeeFloat32(48000, 2).CreateDecoderPlan();
        float[] rawFloats = CreateSine(480, 2, 48000);
        byte[] captureBytes = MemoryMarshal.AsBytes(rawFloats.AsSpan()).ToArray();
        float[] captureScratch = new float[480 * 2];

        using var airPods = new BufferedOutputPipeline(48000, 2, 44100, 2, initialGain: 1.15f, initialDelayMs: 0);
        using var pixelBuds = new BufferedOutputPipeline(48000, 2, 48000, 2, initialGain: 0.90f, initialDelayMs: 85);

        byte[] airPodsRender = new byte[441 * 2 * sizeof(float)];
        byte[] pixelBudsRender = new byte[480 * 2 * sizeof(float)];

        return RunBenchmark(
            "Full Dual BT Fan-Out (48k -> AirPods 44.1k + Buds 48k)",
            () =>
            {
                int frames = AudioFormatNormalizer.ConvertToFloat32(captureBytes, in sourcePlan, captureScratch);
                ReadOnlySpan<float> ready = captureScratch.AsSpan(0, frames * 2);
                airPods.WriteSourceSamples(ready, frames);
                pixelBuds.WriteSourceSamples(ready, frames);
                int r1 = airPods.Read(airPodsRender);
                int r2 = pixelBuds.Read(pixelBudsRender);
                _intSink = r1 ^ r2 ^ airPodsRender[0] ^ pixelBudsRender[^1];
            });
    }

    private static bool BenchLiveUiSliderUpdates()
    {
        using var devices = new HeadlessDeviceService();
        using var router = new HeadlessAudioRouter(devices);
        router.Start(
            "sim-vbcable",
            new OutputChannelSettings("sim-airpods", 1.0f, 0, false),
            new OutputChannelSettings("sim-pixelbuds", 1.0f, 50, false));

        int step = 0;
        return RunBenchmark(
            "Live UI Slider Update (Volume + Sync Delay + Mute off)",
            () =>
            {
                step = (step + 1) & 255;
                router.UpdateOutputA(0.5f + (step / 256.0f), step, false);
                router.UpdateOutputB(1.0f, 255 - step, false);
                _intSink = router.LastDelayMsA ^ router.LastDelayMsB;
            });
    }

    private static bool RunBenchmark(string name, Action action)
    {
        for (int i = 0; i < WarmupIterations; i++)
        {
            action();
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        long[] sampleTicks = SampleTicks;
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        // Compute mean from the exact same inner per-iteration sampleTicks distribution as p99
        // so outer-loop timestamp/store overhead never inflates mean above p99.
        long totalSampleTicks = 0;
        for (int i = 0; i < MeasuredIterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            long dt = Stopwatch.GetTimestamp() - t0;
            sampleTicks[i] = dt;
            totalSampleTicks += dt;
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        int gen0 = GC.CollectionCount(0) - gen0Before;
        int gen1 = GC.CollectionCount(1) - gen1Before;
        int gen2 = GC.CollectionCount(2) - gen2Before;

        Array.Sort(sampleTicks);
        double nsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;
        double meanNs = (totalSampleTicks * nsPerTick) / MeasuredIterations;
        double p99Ns = sampleTicks[(int)(MeasuredIterations * 0.99)] * nsPerTick;

        double budgetNs = AudioBlockDurationMs * 1_000_000.0; // 10,000,000 ns for a 10 ms audio block
        double cpuPercent = (meanNs / budgetNs) * 100.0;
        double realtimeFactor = budgetNs / Math.Max(1.0, meanNs);

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {name,-56} | {meanNs,10:N1} | {p99Ns,10:N1} | {cpuPercent,6:0.00}% | {realtimeFactor,9:N0}x | {allocDelta,5} B | {gen0}/{gen1}/{gen2,4} |"));

        return allocDelta > 0 || gen0 > 0 || gen1 > 0 || gen2 > 0;
    }

    private static float[] CreateSine(int frames, int channels, int sampleRate)
    {
        var data = new float[frames * channels];
        double step = 2.0 * Math.PI * 440.0 / sampleRate;
        for (int f = 0; f < frames; f++)
        {
            float sample = (float)(0.5 * Math.Sin(f * step));
            for (int ch = 0; ch < channels; ch++)
            {
                data[(f * channels) + ch] = sample;
            }
        }

        return data;
    }
}
