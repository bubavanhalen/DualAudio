using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DualAudio.Audio;

/// <summary>
/// Independent zero-dependency audio output pipeline combining channel normalization, configurable
/// delay ring buffer (0–300 ms), SIMD polyphase Kaiser-sinc resampling (e.g. 48 kHz to 44.1 kHz),
/// SIMD-accelerated click-free software gain (0.0–1.5), and mute with 0 B steady-state allocations.
/// </summary>
public sealed class BufferedOutputPipeline : IDisposable
{
    public const float MinGain = 0.0f;
    public const float MaxGain = 1.5f;
    public const float DefaultGain = 1.0f;

    private readonly DelayRingBuffer _ringBuffer;
    private readonly SimdSincResampler? _resampler;
    private readonly int _sourceChannels;
    private readonly int _outputChannels;
    private readonly int _bytesPerFrame;
    private readonly int _bytesPerFrameShift;
    private readonly float _gainStepPerFrame;

    // Reusable producer-side scratch buffer for channel remapping (grown only on unexpected burst).
    private float[] _channelScratch;

    private float _targetGain;
    private float _currentGain;
    private float _peakLevel;
    private bool _isMuted;
    private bool _disposed;

    public BufferedOutputPipeline(
        int sourceSampleRate,
        int sourceChannels,
        int outputSampleRate,
        int outputChannels,
        float initialGain = DefaultGain,
        int initialDelayMs = 0,
        bool isMuted = false,
        int baseJitterBufferMs = DelayRingBuffer.DefaultBaseJitterBufferMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceChannels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputChannels);

        SourceSampleRate = sourceSampleRate;
        _sourceChannels = sourceChannels;
        OutputSampleRate = outputSampleRate;
        _outputChannels = outputChannels;
        _bytesPerFrame = checked(outputChannels * sizeof(float));
        _bytesPerFrameShift = BitOperations.IsPow2((uint)_bytesPerFrame)
            ? BitOperations.TrailingZeroCount((uint)_bytesPerFrame)
            : -1;

        _ringBuffer = new DelayRingBuffer(sourceSampleRate, outputChannels, initialDelayMs, baseJitterBufferMs);

        _targetGain = SanitizeGain(initialGain);
        _isMuted = isMuted;
        _currentGain = isMuted ? 0.0f : _targetGain;

        // Smooth gain ramp (~5 ms for a full 1.0 change) to prevent zipper noise and clicks.
        float rampFrames = MathF.Max(1.0f, outputSampleRate * 0.005f);
        _gainStepPerFrame = 1.0f / rampFrames;

        // Pre-allocate scratch buffer for up to 200 ms of source audio to avoid callback allocations.
        int initialScratchFrames = Math.Max(2048, sourceSampleRate / 5);
        if (sourceChannels == outputChannels)
        {
            _channelScratch = [];
            MaxPreparedSourceFrames = _ringBuffer.CapacityFrames;
        }
        else
        {
            ulong scratchSamples = (ulong)(uint)initialScratchFrames * (ulong)(uint)outputChannels;
            if (scratchSamples > (ulong)Array.MaxLength)
            {
                throw new ArgumentOutOfRangeException(nameof(outputChannels), "Channel scratch buffer exceeds supported array capacity.");
            }

            _channelScratch = new float[(int)scratchSamples];
            MaxPreparedSourceFrames = initialScratchFrames;
        }

        if (sourceSampleRate != outputSampleRate)
        {
            int preallocatedOutFrames = Math.Max(2048, outputSampleRate / 5);
            _resampler = new SimdSincResampler(
                sourceSampleRate,
                outputSampleRate,
                outputChannels,
                initialMaxOutputFrames: preallocatedOutFrames);
        }
    }

    /// <summary>
    /// Clamps finite gain values into [0.0, 1.5] and maps non-finite values (NaN/±Inf) safely to 0.0.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SanitizeGain(float gain) =>
        float.IsFinite(gain) ? Math.Clamp(gain, MinGain, MaxGain) : MinGain;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float ClampPeak(float peak) =>
        peak > 1.0f ? 1.0f : (peak > 0.0f ? peak : 0.0f);

    public int SourceSampleRate { get; }

    public int OutputSampleRate { get; }

    public int OutputChannels => _outputChannels;

    /// <summary>
    /// Maximum source frame count guaranteed to process with zero allocations via <see cref="TryWritePreparedSamples"/>.
    /// </summary>
    public int MaxPreparedSourceFrames { get; }

    /// <summary>
    /// Software gain multiplier clamped to [0.0, 1.5]. Safe to update from the UI thread.
    /// </summary>
    public float Gain
    {
        get => Volatile.Read(ref _targetGain);
        set => Volatile.Write(ref _targetGain, SanitizeGain(value));
    }

    /// <summary>
    /// Mute toggle. Safe to update from the UI thread.
    /// </summary>
    public bool IsMuted
    {
        get => Volatile.Read(ref _isMuted);
        set => Volatile.Write(ref _isMuted, value);
    }

    /// <summary>
    /// Sync delay in milliseconds [0, 300]. Safe to update from the UI thread.
    /// </summary>
    public int DelayMs
    {
        get => _ringBuffer.DelayMs;
        set => _ringBuffer.DelayMs = value;
    }

    public int BufferedFrames => _ringBuffer.BufferedFrames;

    public long OverflowDrops => _ringBuffer.OverflowDrops;

    public long UnderrunCount => _ringBuffer.UnderrunCount;

    /// <summary>
    /// Latest lock-free normalized output peak level in [0..1] computed on the audio render callback.
    /// </summary>
    public float PeakLevel => Volatile.Read(ref _peakLevel);

    /// <summary>
    /// Bounded real-time producer entry point that never resizes internal scratch buffers or allocates.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public AudioProcessResult TryWritePreparedSamples(ReadOnlySpan<float> sourceSamples, int frameCount)
    {
        if (Volatile.Read(ref _disposed))
        {
            return AudioProcessResult.SessionStopped;
        }

        if (frameCount <= 0)
        {
            return AudioProcessResult.InvalidFrameCount;
        }

        if (_sourceChannels == _outputChannels)
        {
            return _ringBuffer.TryWritePreparedFrames(sourceSamples, frameCount);
        }

        ulong requiredSrc = (ulong)(uint)frameCount * (ulong)(uint)_sourceChannels;
        if (requiredSrc > (ulong)(uint)sourceSamples.Length)
        {
            return AudioProcessResult.InvalidFrameCount;
        }

        ulong requiredDst = (ulong)(uint)frameCount * (ulong)(uint)_outputChannels;
        if (requiredDst > (ulong)(uint)_channelScratch.Length)
        {
            return AudioProcessResult.CapacityExceeded;
        }

        Span<float> remapped = _channelScratch.AsSpan(0, (int)requiredDst);
        AudioFormatNormalizer.RemapChannels(sourceSamples, _sourceChannels, remapped, _outputChannels, frameCount);
        return _ringBuffer.TryWritePreparedFrames(remapped, frameCount);
    }

    /// <summary>
    /// Feeds normalized 32-bit float samples captured from the loopback source into this pipeline.
    /// Called on the capture thread; zero heap allocations in steady state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void WriteSourceSamples(ReadOnlySpan<float> sourceSamples, int frameCount)
    {
        if (frameCount <= 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        if (_sourceChannels == _outputChannels)
        {
            _ringBuffer.WriteFramesExact(sourceSamples, frameCount);
            return;
        }

        ulong requiredSrc = (ulong)(uint)frameCount * (ulong)(uint)_sourceChannels;
        if (requiredSrc > (ulong)(uint)sourceSamples.Length)
        {
            ThrowFrameCountOutOfRange();
        }

        ulong requiredDst = (ulong)(uint)frameCount * (ulong)(uint)_outputChannels;
        if (requiredDst > (ulong)(uint)_channelScratch.Length)
        {
            GrowChannelScratchOrThrow(requiredDst);
        }

        Span<float> remapped = _channelScratch.AsSpan(0, (int)requiredDst);
        AudioFormatNormalizer.RemapChannels(sourceSamples, _sourceChannels, remapped, _outputChannels, frameCount);
        _ringBuffer.WriteFramesExact(remapped, frameCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowChannelScratchOrThrow(ulong requiredDst)
    {
        if (requiredDst > (ulong)Array.MaxLength)
        {
            ThrowFrameCountOutOfRange();
        }

        _channelScratch = new float[(int)requiredDst];
    }

    /// <summary>
    /// Resets the ring buffer and resampler state (e.g. after device recovery).
    /// </summary>
    public void Reset()
    {
        _ringBuffer.Reset();
        _resampler?.Reset();
        Volatile.Write(ref _peakLevel, 0.0f);
    }

    /// <summary>
    /// Fills a native float32 render buffer directly without steady-state heap allocations.
    /// Always returns the full requested frame byte count so shared-mode playback remains live.
    /// For strictly non-growing real-time callbacks, use <see cref="TryReadPrepared"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int Read(Span<byte> buffer)
    {
        int requestedFrames = _bytesPerFrameShift >= 0
            ? buffer.Length >> _bytesPerFrameShift
            : buffer.Length / _bytesPerFrame;
        if (requestedFrames <= 0)
        {
            return 0;
        }

        int totalSamples = requestedFrames * _outputChannels;
        int totalBytes = totalSamples * sizeof(float);
        Span<float> outputSamples = MemoryMarshal.CreateSpan(
            ref Unsafe.As<byte, float>(ref MemoryMarshal.GetReference(buffer)),
            totalSamples);

        SimdSincResampler? resampler = _resampler;
        if (resampler == null)
        {
            float desiredGain = Volatile.Read(ref _isMuted) ? 0.0f : Volatile.Read(ref _targetGain);
            float current = _currentGain;

            if (desiredGain == 0.0f && current < 1e-6f)
            {
                _currentGain = 0.0f;
                if (!_ringBuffer.TryConsumeMutedSteady(requestedFrames))
                {
                    _ringBuffer.ReadFramesExact(outputSamples, requestedFrames);
                }

                outputSamples.Clear();
                Volatile.Write(ref _peakLevel, 0.0f);
                return totalBytes;
            }

            if (MathF.Abs(current - desiredGain) < 1e-6f)
            {
                _currentGain = desiredGain;
                if (_ringBuffer.TryReadWithGainAndPeak(outputSamples, requestedFrames, desiredGain, out float fusedPeak))
                {
                    Volatile.Write(ref _peakLevel, fusedPeak);
                    return totalBytes;
                }
            }

            _ringBuffer.ReadFramesExact(outputSamples, requestedFrames);
        }
        else if (_outputChannels == 2)
        {
            int neededInputFrames = resampler.PrepareStereoDeinterleaved(
                requestedFrames,
                out Span<float> dstLeft,
                out Span<float> dstRight,
                out Span<float> fallbackInterleaved);
            if (neededInputFrames > 0)
            {
                _ringBuffer.ReadStereoDeinterleavedExact(dstLeft, dstRight, fallbackInterleaved, neededInputFrames);
            }

            resampler.ProcessPreparedStereo(neededInputFrames, outputSamples, requestedFrames);
        }
        else
        {
            int neededInputFrames = resampler.PrepareInput(requestedFrames, out Span<float> inputBuffer);
            if (neededInputFrames > 0)
            {
                _ringBuffer.ReadFramesExact(inputBuffer, neededInputFrames);
            }

            resampler.Process(neededInputFrames, outputSamples, requestedFrames);
        }

        float peak = ApplyGainMuteAndPeak(outputSamples, requestedFrames);
        Volatile.Write(ref _peakLevel, peak);
        return totalBytes;
    }

    /// <summary>
    /// Strictly bounded, zero-allocation real-time render entry point that never grows internal
    /// resampler scratch buffers. Returns <see cref="AudioProcessResult.CapacityExceeded"/> if
    /// <paramref name="buffer"/> exceeds pre-allocated resampler capacity.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public AudioProcessResult TryReadPrepared(Span<byte> buffer, out int bytesRead)
    {
        if (Volatile.Read(ref _disposed))
        {
            bytesRead = 0;
            return AudioProcessResult.SessionStopped;
        }

        int requestedFrames = _bytesPerFrameShift >= 0
            ? buffer.Length >> _bytesPerFrameShift
            : buffer.Length / _bytesPerFrame;
        if (requestedFrames <= 0)
        {
            bytesRead = 0;
            return AudioProcessResult.InvalidFrameCount;
        }

        int totalSamples = requestedFrames * _outputChannels;
        int totalBytes = totalSamples * sizeof(float);
        Span<float> outputSamples = MemoryMarshal.CreateSpan(
            ref Unsafe.As<byte, float>(ref MemoryMarshal.GetReference(buffer)),
            totalSamples);

        SimdSincResampler? resampler = _resampler;
        if (resampler == null)
        {
            float desiredGain = Volatile.Read(ref _isMuted) ? 0.0f : Volatile.Read(ref _targetGain);
            float current = _currentGain;

            if (desiredGain == 0.0f && current < 1e-6f)
            {
                _currentGain = 0.0f;
                if (!_ringBuffer.TryConsumeMutedSteady(requestedFrames))
                {
                    _ringBuffer.ReadFramesExact(outputSamples, requestedFrames);
                }

                outputSamples.Clear();
                Volatile.Write(ref _peakLevel, 0.0f);
                bytesRead = totalBytes;
                return AudioProcessResult.Success;
            }

            if (MathF.Abs(current - desiredGain) < 1e-6f)
            {
                _currentGain = desiredGain;
                if (_ringBuffer.TryReadWithGainAndPeak(outputSamples, requestedFrames, desiredGain, out float fusedPeak))
                {
                    Volatile.Write(ref _peakLevel, fusedPeak);
                    bytesRead = totalBytes;
                    return AudioProcessResult.Success;
                }
            }

            _ringBuffer.ReadFramesExact(outputSamples, requestedFrames);
        }
        else if (_outputChannels == 2)
        {
            AudioProcessResult prep = resampler.TryPrepareStereoDeinterleaved(
                requestedFrames,
                out int neededInputFrames,
                out Span<float> dstLeft,
                out Span<float> dstRight,
                out Span<float> fallbackInterleaved);
            if (prep != AudioProcessResult.Success)
            {
                bytesRead = 0;
                return prep;
            }

            if (neededInputFrames > 0)
            {
                _ringBuffer.ReadStereoDeinterleavedExact(dstLeft, dstRight, fallbackInterleaved, neededInputFrames);
            }

            resampler.ProcessPreparedStereo(neededInputFrames, outputSamples, requestedFrames);
        }
        else
        {
            AudioProcessResult prep = resampler.TryPrepareInput(
                requestedFrames,
                out int neededInputFrames,
                out Span<float> inputBuffer);
            if (prep != AudioProcessResult.Success)
            {
                bytesRead = 0;
                return prep;
            }

            if (neededInputFrames > 0)
            {
                _ringBuffer.ReadFramesExact(inputBuffer, neededInputFrames);
            }

            resampler.Process(neededInputFrames, outputSamples, requestedFrames);
        }

        float peak = ApplyGainMuteAndPeak(outputSamples, requestedFrames);
        Volatile.Write(ref _peakLevel, peak);
        bytesRead = totalBytes;
        return AudioProcessResult.Success;
    }

    /// <summary>
    /// SIMD-accelerated peak magnitude measurement clamped to [0..1] with zero allocations.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static float ComputePeakNormalized(ReadOnlySpan<float> samples)
    {
        int length = samples.Length;
        if (length == 0)
        {
            return 0.0f;
        }

        ref float ptr = ref MemoryMarshal.GetReference(samples);
        nuint i = 0;
        nuint len = (nuint)length;
        float peak = 0.0f;

        if (Avx.IsSupported)
        {
            Vector256<float> signMask = Vector256.Create(-0.0f);
            Vector256<float> max0 = Vector256<float>.Zero;
            Vector256<float> max1 = Vector256<float>.Zero;
            Vector256<float> max2 = Vector256<float>.Zero;
            Vector256<float> max3 = Vector256<float>.Zero;

            while (i + 32 <= len)
            {
                // Place finite accumulators as 2nd operand: x86 vmaxps(NaN, acc) preserves acc.
                max0 = Avx.Max(Avx.AndNot(signMask, Vector256.LoadUnsafe(ref ptr, i)), max0);
                max1 = Avx.Max(Avx.AndNot(signMask, Vector256.LoadUnsafe(ref ptr, i + 8)), max1);
                max2 = Avx.Max(Avx.AndNot(signMask, Vector256.LoadUnsafe(ref ptr, i + 16)), max2);
                max3 = Avx.Max(Avx.AndNot(signMask, Vector256.LoadUnsafe(ref ptr, i + 24)), max3);
                i += 32;
            }

            while (i + 8 <= len)
            {
                max0 = Avx.Max(Avx.AndNot(signMask, Vector256.LoadUnsafe(ref ptr, i)), max0);
                i += 8;
            }

            peak = HorizontalMaxAvx(Avx.Max(Avx.Max(max0, max1), Avx.Max(max2, max3)));
        }
        else if (Sse.IsSupported)
        {
            Vector128<float> signMask = Vector128.Create(-0.0f);
            Vector128<float> max0 = Vector128<float>.Zero;
            Vector128<float> max1 = Vector128<float>.Zero;

            while (i + 8 <= len)
            {
                max0 = Sse.Max(Sse.AndNot(signMask, Vector128.LoadUnsafe(ref ptr, i)), max0);
                max1 = Sse.Max(Sse.AndNot(signMask, Vector128.LoadUnsafe(ref ptr, i + 4)), max1);
                i += 8;
            }

            while (i + 4 <= len)
            {
                max0 = Sse.Max(Sse.AndNot(signMask, Vector128.LoadUnsafe(ref ptr, i)), max0);
                i += 4;
            }

            peak = HorizontalMaxSse(Sse.Max(max0, max1));
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> max0 = Vector128<float>.Zero;
            while (i + 4 <= len)
            {
                max0 = Vector128.MaxNumber(max0, Vector128.Abs(Vector128.LoadUnsafe(ref ptr, i)));
                i += 4;
            }

            peak = HorizontalMaxPortable128(max0);
        }

        for (; i < len; i++)
        {
            float v = MathF.Abs(Unsafe.Add(ref ptr, i));
            if (v > peak)
            {
                peak = v;
            }
        }

        return ClampPeak(peak);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private float ApplyGainMuteAndPeak(Span<float> samples, int frameCount)
    {
        float desiredGain = Volatile.Read(ref _isMuted) ? 0.0f : Volatile.Read(ref _targetGain);
        float current = _currentGain;

        if (desiredGain == 0.0f && current < 1e-6f)
        {
            _currentGain = 0.0f;
            samples.Clear();
            return 0.0f;
        }

        if (current == 1.0f && desiredGain == 1.0f)
        {
            return ComputePeakNormalized(samples);
        }

        if (MathF.Abs(current - desiredGain) < 1e-6f)
        {
            current = desiredGain;
            _currentGain = current;
            ref float sampleRef = ref MemoryMarshal.GetReference(samples);

            return current > 1.0f
                ? BoostAndPeakSimd(ref sampleRef, ref sampleRef, samples.Length, current)
                : AttenuateAndPeakSimd(ref sampleRef, ref sampleRef, samples.Length, current);
        }

        // Smooth per-frame gain ramp to prevent clicks on mute/unmute or slider movement,
        // computing peak magnitude in the same pass.
        float step = _gainStepPerFrame;
        int channels = _outputChannels;
        ref float ptr = ref MemoryMarshal.GetReference(samples);
        float peak = 0.0f;

        if (channels == 2)
        {
            for (int frame = 0; frame < frameCount; frame++)
            {
                if (current < desiredGain)
                {
                    current = MathF.Min(desiredGain, current + step);
                }
                else if (current > desiredGain)
                {
                    current = MathF.Max(desiredGain, current - step);
                }

                if (current == 0.0f)
                {
                    if (desiredGain == 0.0f)
                    {
                        samples.Slice(frame * 2).Clear();
                        break;
                    }

                    Unsafe.Add(ref ptr, frame * 2) = 0.0f;
                    Unsafe.Add(ref ptr, (frame * 2) + 1) = 0.0f;
                    continue;
                }

                int offset = frame * 2;
                float l = Unsafe.Add(ref ptr, offset) * current;
                float r = Unsafe.Add(ref ptr, offset + 1) * current;
                if (current > 1.0f)
                {
                    l = AudioFormatNormalizer.ClampFiniteSample(l);
                    r = AudioFormatNormalizer.ClampFiniteSample(r);
                }

                Unsafe.Add(ref ptr, offset) = l;
                Unsafe.Add(ref ptr, offset + 1) = r;
                float al = MathF.Abs(l);
                float ar = MathF.Abs(r);
                if (al > peak) peak = al;
                if (ar > peak) peak = ar;
            }
        }
        else
        {
            for (int frame = 0; frame < frameCount; frame++)
            {
                if (current < desiredGain)
                {
                    current = MathF.Min(desiredGain, current + step);
                }
                else if (current > desiredGain)
                {
                    current = MathF.Max(desiredGain, current - step);
                }

                int offset = frame * channels;
                if (current == 0.0f)
                {
                    if (desiredGain == 0.0f)
                    {
                        samples.Slice(offset).Clear();
                        break;
                    }

                    for (int ch = 0; ch < channels; ch++)
                    {
                        Unsafe.Add(ref ptr, offset + ch) = 0.0f;
                    }

                    continue;
                }

                if (current > 1.0f)
                {
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float v = AudioFormatNormalizer.ClampFiniteSample(Unsafe.Add(ref ptr, offset + ch) * current);
                        Unsafe.Add(ref ptr, offset + ch) = v;
                        float a = MathF.Abs(v);
                        if (a > peak) peak = a;
                    }
                }
                else
                {
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float v = Unsafe.Add(ref ptr, offset + ch) * current;
                        Unsafe.Add(ref ptr, offset + ch) = v;
                        float a = MathF.Abs(v);
                        if (a > peak) peak = a;
                    }
                }
            }
        }

        _currentGain = current;
        return ClampPeak(peak);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static float CopyAndPeakSimd(ref float src, ref float dst, int count)
    {
        nuint i = 0;
        nuint len = (nuint)count;
        float peak = 0.0f;

        if (Avx.IsSupported)
        {
            Vector256<float> signMask = Vector256.Create(-0.0f);
            Vector256<float> max0 = Vector256<float>.Zero;
            Vector256<float> max1 = Vector256<float>.Zero;
            Vector256<float> max2 = Vector256<float>.Zero;
            Vector256<float> max3 = Vector256<float>.Zero;

            while (i + 32 <= len)
            {
                Vector256<float> v0 = Vector256.LoadUnsafe(ref src, i);
                Vector256<float> v1 = Vector256.LoadUnsafe(ref src, i + 8);
                Vector256<float> v2 = Vector256.LoadUnsafe(ref src, i + 16);
                Vector256<float> v3 = Vector256.LoadUnsafe(ref src, i + 24);
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 8);
                v2.StoreUnsafe(ref dst, i + 16);
                v3.StoreUnsafe(ref dst, i + 24);
                max0 = Avx.Max(Avx.AndNot(signMask, v0), max0);
                max1 = Avx.Max(Avx.AndNot(signMask, v1), max1);
                max2 = Avx.Max(Avx.AndNot(signMask, v2), max2);
                max3 = Avx.Max(Avx.AndNot(signMask, v3), max3);
                i += 32;
            }

            while (i + 8 <= len)
            {
                Vector256<float> v0 = Vector256.LoadUnsafe(ref src, i);
                v0.StoreUnsafe(ref dst, i);
                max0 = Avx.Max(Avx.AndNot(signMask, v0), max0);
                i += 8;
            }

            peak = HorizontalMaxAvx(Avx.Max(Avx.Max(max0, max1), Avx.Max(max2, max3)));
        }
        else if (Sse.IsSupported)
        {
            Vector128<float> signMask = Vector128.Create(-0.0f);
            Vector128<float> max0 = Vector128<float>.Zero;
            Vector128<float> max1 = Vector128<float>.Zero;
            Vector128<float> max2 = Vector128<float>.Zero;
            Vector128<float> max3 = Vector128<float>.Zero;

            while (i + 16 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i);
                Vector128<float> v1 = Vector128.LoadUnsafe(ref src, i + 4);
                Vector128<float> v2 = Vector128.LoadUnsafe(ref src, i + 8);
                Vector128<float> v3 = Vector128.LoadUnsafe(ref src, i + 12);
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 4);
                v2.StoreUnsafe(ref dst, i + 8);
                v3.StoreUnsafe(ref dst, i + 12);
                max0 = Sse.Max(Sse.AndNot(signMask, v0), max0);
                max1 = Sse.Max(Sse.AndNot(signMask, v1), max1);
                max2 = Sse.Max(Sse.AndNot(signMask, v2), max2);
                max3 = Sse.Max(Sse.AndNot(signMask, v3), max3);
                i += 16;
            }

            while (i + 4 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i);
                v0.StoreUnsafe(ref dst, i);
                max0 = Sse.Max(Sse.AndNot(signMask, v0), max0);
                i += 4;
            }

            peak = HorizontalMaxSse(Sse.Max(Sse.Max(max0, max1), Sse.Max(max2, max3)));
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> max0 = Vector128<float>.Zero;
            while (i + 4 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i);
                v0.StoreUnsafe(ref dst, i);
                max0 = Vector128.MaxNumber(max0, Vector128.Abs(v0));
                i += 4;
            }

            peak = HorizontalMaxPortable128(max0);
        }

        for (; i < len; i++)
        {
            float v = Unsafe.Add(ref src, i);
            Unsafe.Add(ref dst, i) = v;
            float a = MathF.Abs(v);
            if (a > peak)
            {
                peak = a;
            }
        }

        return ClampPeak(peak);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static float AttenuateAndPeakSimd(ref float src, ref float dst, int count, float gain)
    {
        nuint i = 0;
        nuint len = (nuint)count;
        float peak = 0.0f;

        if (Avx.IsSupported)
        {
            Vector256<float> gainVec = Vector256.Create(gain);
            Vector256<float> signMask = Vector256.Create(-0.0f);
            Vector256<float> max0 = Vector256<float>.Zero;
            Vector256<float> max1 = Vector256<float>.Zero;
            Vector256<float> max2 = Vector256<float>.Zero;
            Vector256<float> max3 = Vector256<float>.Zero;

            while (i + 32 <= len)
            {
                Vector256<float> v0 = Vector256.LoadUnsafe(ref src, i) * gainVec;
                Vector256<float> v1 = Vector256.LoadUnsafe(ref src, i + 8) * gainVec;
                Vector256<float> v2 = Vector256.LoadUnsafe(ref src, i + 16) * gainVec;
                Vector256<float> v3 = Vector256.LoadUnsafe(ref src, i + 24) * gainVec;
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 8);
                v2.StoreUnsafe(ref dst, i + 16);
                v3.StoreUnsafe(ref dst, i + 24);
                max0 = Avx.Max(Avx.AndNot(signMask, v0), max0);
                max1 = Avx.Max(Avx.AndNot(signMask, v1), max1);
                max2 = Avx.Max(Avx.AndNot(signMask, v2), max2);
                max3 = Avx.Max(Avx.AndNot(signMask, v3), max3);
                i += 32;
            }

            while (i + 8 <= len)
            {
                Vector256<float> v0 = Vector256.LoadUnsafe(ref src, i) * gainVec;
                v0.StoreUnsafe(ref dst, i);
                max0 = Avx.Max(Avx.AndNot(signMask, v0), max0);
                i += 8;
            }

            peak = HorizontalMaxAvx(Avx.Max(Avx.Max(max0, max1), Avx.Max(max2, max3)));
        }
        else if (Sse.IsSupported)
        {
            Vector128<float> gainVec = Vector128.Create(gain);
            Vector128<float> signMask = Vector128.Create(-0.0f);
            Vector128<float> max0 = Vector128<float>.Zero;
            Vector128<float> max1 = Vector128<float>.Zero;
            Vector128<float> max2 = Vector128<float>.Zero;
            Vector128<float> max3 = Vector128<float>.Zero;

            while (i + 16 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i) * gainVec;
                Vector128<float> v1 = Vector128.LoadUnsafe(ref src, i + 4) * gainVec;
                Vector128<float> v2 = Vector128.LoadUnsafe(ref src, i + 8) * gainVec;
                Vector128<float> v3 = Vector128.LoadUnsafe(ref src, i + 12) * gainVec;
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 4);
                v2.StoreUnsafe(ref dst, i + 8);
                v3.StoreUnsafe(ref dst, i + 12);
                max0 = Sse.Max(Sse.AndNot(signMask, v0), max0);
                max1 = Sse.Max(Sse.AndNot(signMask, v1), max1);
                max2 = Sse.Max(Sse.AndNot(signMask, v2), max2);
                max3 = Sse.Max(Sse.AndNot(signMask, v3), max3);
                i += 16;
            }

            while (i + 4 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i) * gainVec;
                v0.StoreUnsafe(ref dst, i);
                max0 = Sse.Max(Sse.AndNot(signMask, v0), max0);
                i += 4;
            }

            peak = HorizontalMaxSse(Sse.Max(Sse.Max(max0, max1), Sse.Max(max2, max3)));
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> gainVec = Vector128.Create(gain);
            Vector128<float> max0 = Vector128<float>.Zero;

            while (i + 4 <= len)
            {
                Vector128<float> v0 = Vector128.LoadUnsafe(ref src, i) * gainVec;
                v0.StoreUnsafe(ref dst, i);
                max0 = Vector128.MaxNumber(max0, Vector128.Abs(v0));
                i += 4;
            }

            peak = HorizontalMaxPortable128(max0);
        }

        for (; i < len; i++)
        {
            float v = Unsafe.Add(ref src, i) * gain;
            Unsafe.Add(ref dst, i) = v;
            float a = MathF.Abs(v);
            if (a > peak)
            {
                peak = a;
            }
        }

        return ClampPeak(peak);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static float BoostAndPeakSimd(ref float src, ref float dst, int count, float gain)
    {
        nuint i = 0;
        nuint len = (nuint)count;
        float peak = 0.0f;

        if (Avx.IsSupported)
        {
            Vector256<float> gainVec = Vector256.Create(gain);
            Vector256<float> minVec = Vector256.Create(-1.0f);
            Vector256<float> maxVec = Vector256.Create(1.0f);
            Vector256<float> signMask = Vector256.Create(-0.0f);
            Vector256<float> max0 = Vector256<float>.Zero;
            Vector256<float> max1 = Vector256<float>.Zero;
            Vector256<float> max2 = Vector256<float>.Zero;
            Vector256<float> max3 = Vector256<float>.Zero;

            while (i + 32 <= len)
            {
                Vector256<float> v0 = AudioFormatNormalizer.ClampFiniteAvx(Vector256.LoadUnsafe(ref src, i) * gainVec, minVec, maxVec);
                Vector256<float> v1 = AudioFormatNormalizer.ClampFiniteAvx(Vector256.LoadUnsafe(ref src, i + 8) * gainVec, minVec, maxVec);
                Vector256<float> v2 = AudioFormatNormalizer.ClampFiniteAvx(Vector256.LoadUnsafe(ref src, i + 16) * gainVec, minVec, maxVec);
                Vector256<float> v3 = AudioFormatNormalizer.ClampFiniteAvx(Vector256.LoadUnsafe(ref src, i + 24) * gainVec, minVec, maxVec);
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 8);
                v2.StoreUnsafe(ref dst, i + 16);
                v3.StoreUnsafe(ref dst, i + 24);
                max0 = Avx.Max(Avx.AndNot(signMask, v0), max0);
                max1 = Avx.Max(Avx.AndNot(signMask, v1), max1);
                max2 = Avx.Max(Avx.AndNot(signMask, v2), max2);
                max3 = Avx.Max(Avx.AndNot(signMask, v3), max3);
                i += 32;
            }

            while (i + 8 <= len)
            {
                Vector256<float> v0 = AudioFormatNormalizer.ClampFiniteAvx(Vector256.LoadUnsafe(ref src, i) * gainVec, minVec, maxVec);
                v0.StoreUnsafe(ref dst, i);
                max0 = Avx.Max(Avx.AndNot(signMask, v0), max0);
                i += 8;
            }

            peak = HorizontalMaxAvx(Avx.Max(Avx.Max(max0, max1), Avx.Max(max2, max3)));
        }
        else if (Sse.IsSupported)
        {
            Vector128<float> gainVec = Vector128.Create(gain);
            Vector128<float> minVec = Vector128.Create(-1.0f);
            Vector128<float> maxVec = Vector128.Create(1.0f);
            Vector128<float> signMask = Vector128.Create(-0.0f);
            Vector128<float> max0 = Vector128<float>.Zero;
            Vector128<float> max1 = Vector128<float>.Zero;
            Vector128<float> max2 = Vector128<float>.Zero;
            Vector128<float> max3 = Vector128<float>.Zero;

            while (i + 16 <= len)
            {
                Vector128<float> v0 = AudioFormatNormalizer.ClampFiniteSse(Vector128.LoadUnsafe(ref src, i) * gainVec, minVec, maxVec);
                Vector128<float> v1 = AudioFormatNormalizer.ClampFiniteSse(Vector128.LoadUnsafe(ref src, i + 4) * gainVec, minVec, maxVec);
                Vector128<float> v2 = AudioFormatNormalizer.ClampFiniteSse(Vector128.LoadUnsafe(ref src, i + 8) * gainVec, minVec, maxVec);
                Vector128<float> v3 = AudioFormatNormalizer.ClampFiniteSse(Vector128.LoadUnsafe(ref src, i + 12) * gainVec, minVec, maxVec);
                v0.StoreUnsafe(ref dst, i);
                v1.StoreUnsafe(ref dst, i + 4);
                v2.StoreUnsafe(ref dst, i + 8);
                v3.StoreUnsafe(ref dst, i + 12);
                max0 = Sse.Max(Sse.AndNot(signMask, v0), max0);
                max1 = Sse.Max(Sse.AndNot(signMask, v1), max1);
                max2 = Sse.Max(Sse.AndNot(signMask, v2), max2);
                max3 = Sse.Max(Sse.AndNot(signMask, v3), max3);
                i += 16;
            }

            while (i + 4 <= len)
            {
                Vector128<float> v0 = AudioFormatNormalizer.ClampFiniteSse(Vector128.LoadUnsafe(ref src, i) * gainVec, minVec, maxVec);
                v0.StoreUnsafe(ref dst, i);
                max0 = Sse.Max(Sse.AndNot(signMask, v0), max0);
                i += 4;
            }

            peak = HorizontalMaxSse(Sse.Max(Sse.Max(max0, max1), Sse.Max(max2, max3)));
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> gainVec = Vector128.Create(gain);
            Vector128<float> minVec = Vector128.Create(-1.0f);
            Vector128<float> maxVec = Vector128.Create(1.0f);
            Vector128<float> max0 = Vector128<float>.Zero;

            while (i + 4 <= len)
            {
                Vector128<float> raw = Vector128.LoadUnsafe(ref src, i) * gainVec;
                Vector128<float> clamped = Vector128.MinNative(Vector128.MaxNative(raw, minVec), maxVec);
                Vector128<float> v0 = Vector128.BitwiseAnd(clamped, Vector128.Equals(raw, raw));
                v0.StoreUnsafe(ref dst, i);
                max0 = Vector128.MaxNumber(max0, Vector128.Abs(v0));
                i += 4;
            }

            peak = HorizontalMaxPortable128(max0);
        }

        for (; i < len; i++)
        {
            float v = AudioFormatNormalizer.ClampFiniteSample(Unsafe.Add(ref src, i) * gain);
            Unsafe.Add(ref dst, i) = v;
            float a = MathF.Abs(v);
            if (a > peak)
            {
                peak = a;
            }
        }

        return ClampPeak(peak);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalMaxAvx(Vector256<float> v)
    {
        Vector128<float> v128 = Sse.Max(v.GetLower(), v.GetUpper());
        return HorizontalMaxSse(v128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalMaxSse(Vector128<float> v)
    {
        Vector128<float> m1 = Sse.Max(v, Sse.MoveHighToLow(v, v));
        Vector128<float> m2 = Sse.MaxScalar(m1, Sse.Shuffle(m1, m1, 0x55));
        return m2.ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalMaxPortable128(Vector128<float> v)
    {
        float m0 = MathF.Max(v.GetElement(0), v.GetElement(1));
        float m1 = MathF.Max(v.GetElement(2), v.GetElement(3));
        return MathF.Max(m0, m1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFrameCountOutOfRange() =>
        throw new ArgumentOutOfRangeException("frameCount");

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, true);
    }
}
