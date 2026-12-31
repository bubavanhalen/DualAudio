using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace DualAudio.Audio;

/// <summary>
/// Zero-allocation, SIMD-vectorized polyphase Kaiser-windowed sinc audio resampler.
/// Uses contiguous de-interleaved per-channel history buffers and 256-phase 64-byte-aligned
/// filter banks for high-quality, ultra-low-latency sample-rate conversion (e.g., 48 kHz ↔ 44.1 kHz,
/// 48 kHz → 16 kHz Bluetooth HFP) with 0 B steady-state heap allocations.
/// </summary>
public sealed class SimdSincResampler
{
    private const int PhaseCount = 256;
    private const double KaiserBeta = 6.0;
    private const double FixedPointScale = 4294967296.0; // 2^32 for Q32.32 fixed-point phase

    private readonly int _channels;
    private readonly int _taps;
    private readonly double _step; // input frames consumed per output frame (sourceRate / outputRate)
    private readonly ulong _stepFixed; // round(_step * 2^32) for zero-branch Q32.32 inner-loop indexing
    private readonly float[] _phaseTable; // Pinned POH array with +16 floats padding for 64-byte cache-line alignment
    private readonly int _phaseTableOffset;

    // De-interleaved per-channel contiguous history buffers: [history (_taps) | new input frames].
    private float[][] _channelBuffers;
    private float[] _leftBuffer;
    private float[]? _rightBuffer;
    private int _channelCapacity;

    // Reusable interleaved scratch buffer for pulling frames from the ring buffer.
    private float[] _interleavedScratch;

    private double _fractionalPos;

    public SimdSincResampler(int sourceSampleRate, int outputSampleRate, int channels, int initialMaxOutputFrames = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);

        SourceSampleRate = sourceSampleRate;
        OutputSampleRate = outputSampleRate;
        _channels = channels;
        _step = (double)sourceSampleRate / outputSampleRate;

        double scaledStep = Math.Round(_step * FixedPointScale);
        if (!double.IsFinite(scaledStep) || scaledStep < 0.0 || scaledStep > ulong.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate), "Resample ratio exceeds supported fixed-point range.");
        }

        _stepFixed = (ulong)scaledStep;

        // 16 taps (4x Vector128 / 2x Vector256) for standard rates like 48k <-> 44.1k (~0.17 ms latency);
        // 32 taps (8x Vector128 / 4x Vector256) for steeper downsampling like 48k -> 16k HFP.
        _taps = _step > 1.5 ? 32 : 16;

        int tableLength = checked(PhaseCount * _taps);
        _phaseTable = GC.AllocateArray<float>(checked(tableLength + 16), pinned: true);
        _phaseTableOffset = ComputeAlignedOffset64(_phaseTable);
        BuildPolyphaseKaiserTable(_phaseTable.AsSpan(_phaseTableOffset, tableLength), _taps, PhaseCount, _step);

        int clampedInitOut = Math.Max(1024, initialMaxOutputFrames);
        MaxPreparedOutputFrames = clampedInitOut;
        int maxInputFrames = checked(ComputeRequiredInputFrames(clampedInitOut) + 16);
        int channelCap = checked(_taps + maxInputFrames);
        ulong interleavedLen = (ulong)(uint)maxInputFrames * (ulong)(uint)channels;
        if (channelCap > Array.MaxLength || interleavedLen > (ulong)Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(initialMaxOutputFrames), "Resampler buffer size exceeds supported array limits.");
        }

        _channelCapacity = channelCap;
        _channelBuffers = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            _channelBuffers[ch] = new float[_channelCapacity];
        }

        _leftBuffer = _channelBuffers[0];
        _rightBuffer = channels >= 2 ? _channelBuffers[1] : null;

        _interleavedScratch = new float[(int)interleavedLen];
        _fractionalPos = 0.0;
    }

    private static unsafe int ComputeAlignedOffset64(float[] pinnedArray)
    {
        nuint address = (nuint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(pinnedArray));
        nuint misalignBytes = address & 63u;
        return misalignBytes == 0 ? 0 : (int)((64u - misalignBytes) >> 2);
    }

    public int SourceSampleRate { get; }

    public int OutputSampleRate { get; }

    public int Channels => _channels;

    public int TapCount => _taps;

    public int MaxPreparedOutputFrames { get; private set; }

    /// <summary>
    /// Clears filter history and fractional phase without allocating.
    /// </summary>
    public void Reset()
    {
        for (int ch = 0; ch < _channels; ch++)
        {
            Array.Clear(_channelBuffers[ch], 0, _taps);
        }

        _fractionalPos = 0.0;
    }

    /// <summary>
    /// Returns the exact number of new input frames required to produce <paramref name="outputFrames"/>
    /// output frames from the current fractional phase, and provides a pre-allocated interleaved scratch buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PrepareInput(int outputFrames, out Span<float> interleavedInputBuffer)
    {
        int neededInputFrames = ComputeRequiredInputFrames(outputFrames);
        long requiredHistoryCap = (long)_taps + neededInputFrames;
        if (requiredHistoryCap > _channelCapacity)
        {
            GrowOrThrow(requiredHistoryCap, neededInputFrames, outputFrames);
        }

        ulong requiredInterleavedU64 = (ulong)(uint)neededInputFrames * (ulong)(uint)_channels;
        if (requiredInterleavedU64 > (ulong)(uint)_interleavedScratch.Length)
        {
            GrowInterleavedOrThrow(requiredInterleavedU64);
        }

        interleavedInputBuffer = _interleavedScratch.AsSpan(0, (int)requiredInterleavedU64);
        return neededInputFrames;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PrepareStereoDeinterleaved(
        int outputFrames,
        out Span<float> dstLeft,
        out Span<float> dstRight,
        out Span<float> fallbackInterleaved)
    {
        int neededInputFrames = ComputeRequiredInputFrames(outputFrames);
        long requiredHistoryCap = (long)_taps + neededInputFrames;
        if (requiredHistoryCap > _channelCapacity)
        {
            GrowOrThrow(requiredHistoryCap, neededInputFrames, outputFrames);
        }

        ulong requiredInterleavedU64 = (ulong)(uint)neededInputFrames * 2UL;
        if (requiredInterleavedU64 > (ulong)(uint)_interleavedScratch.Length)
        {
            GrowInterleavedOrThrow(requiredInterleavedU64);
        }

        dstLeft = _leftBuffer.AsSpan(_taps, neededInputFrames);
        dstRight = _rightBuffer!.AsSpan(_taps, neededInputFrames);
        fallbackInterleaved = _interleavedScratch.AsSpan(0, (int)requiredInterleavedU64);
        return neededInputFrames;
    }

    /// <summary>
    /// Bounded real-time preparation that never allocates or grows internal scratch buffers.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal AudioProcessResult TryPrepareStereoDeinterleaved(
        int outputFrames,
        out int neededInputFrames,
        out Span<float> dstLeft,
        out Span<float> dstRight,
        out Span<float> fallbackInterleaved)
    {
        if (outputFrames <= 0)
        {
            neededInputFrames = 0;
            dstLeft = default;
            dstRight = default;
            fallbackInterleaved = default;
            return AudioProcessResult.InvalidFrameCount;
        }

        double total = _fractionalPos + ((double)outputFrames * _step);
        if (!double.IsFinite(total) || total > int.MaxValue)
        {
            neededInputFrames = 0;
            dstLeft = default;
            dstRight = default;
            fallbackInterleaved = default;
            return AudioProcessResult.CapacityExceeded;
        }

        int needed = (int)total;
        if ((uint)needed > (uint)(_channelCapacity - _taps) || (ulong)(uint)needed * 2UL > (ulong)(uint)_interleavedScratch.Length)
        {
            neededInputFrames = 0;
            dstLeft = default;
            dstRight = default;
            fallbackInterleaved = default;
            return AudioProcessResult.CapacityExceeded;
        }

        neededInputFrames = needed;
        dstLeft = _leftBuffer.AsSpan(_taps, needed);
        dstRight = _rightBuffer!.AsSpan(_taps, needed);
        fallbackInterleaved = _interleavedScratch.AsSpan(0, needed * 2);
        return AudioProcessResult.Success;
    }

    /// <summary>
    /// Bounded real-time general-channel preparation that never allocates or grows internal scratch buffers.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal AudioProcessResult TryPrepareInput(
        int outputFrames,
        out int neededInputFrames,
        out Span<float> interleavedInputBuffer)
    {
        if (outputFrames <= 0)
        {
            neededInputFrames = 0;
            interleavedInputBuffer = default;
            return AudioProcessResult.InvalidFrameCount;
        }

        double total = _fractionalPos + ((double)outputFrames * _step);
        if (!double.IsFinite(total) || total > int.MaxValue)
        {
            neededInputFrames = 0;
            interleavedInputBuffer = default;
            return AudioProcessResult.CapacityExceeded;
        }

        int needed = (int)total;
        ulong requiredInterleavedU64 = (ulong)(uint)needed * (ulong)(uint)_channels;
        if ((uint)needed > (uint)(_channelCapacity - _taps)
            || requiredInterleavedU64 > (ulong)(uint)_interleavedScratch.Length)
        {
            neededInputFrames = 0;
            interleavedInputBuffer = default;
            return AudioProcessResult.CapacityExceeded;
        }

        neededInputFrames = needed;
        interleavedInputBuffer = _interleavedScratch.AsSpan(0, (int)requiredInterleavedU64);
        return AudioProcessResult.Success;
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void ProcessPreparedStereo(int inputFrames, Span<float> outputInterleaved, int outputFrames)
    {
        if (outputFrames <= 0)
        {
            return;
        }

        int historyLen = _taps;
        if ((uint)inputFrames > (uint)(_channelCapacity - historyLen)
            || (ulong)(uint)outputFrames * 2UL > (ulong)(uint)outputInterleaved.Length)
        {
            ThrowOutputOutOfRange();
        }

        double startPos = _fractionalPos;
        double endPos = startPos + ((double)outputFrames * _step);
        if (!double.IsFinite(endPos) || endPos < 0.0 || endPos > inputFrames + 1.0)
        {
            ThrowOutputOutOfRange();
        }

        long consumedLong = (long)endPos;
        if (consumedLong > inputFrames)
        {
            ThrowOutputOutOfRange();
        }

        int consumedWhole = (int)consumedLong;
        ulong posFixed = (ulong)(startPos * FixedPointScale);
        ulong stepFixed = _stepFixed;

        // Prove final fixed-point frame index stays within [0, inputFrames] even under rounded Q32.32 step.
        ulong lastIntPos = (posFixed + ((ulong)(uint)(outputFrames - 1) * stepFixed)) >> 32;
        if (lastIntPos > (ulong)(uint)inputFrames)
        {
            ThrowOutputOutOfRange();
        }

        ref float coeffBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_phaseTable), _phaseTableOffset);
        ref float leftHist = ref MemoryMarshal.GetArrayDataReference(_leftBuffer);
        ref float rightHist = ref MemoryMarshal.GetArrayDataReference(_rightBuffer!);

        if (historyLen == 16)
        {
            ProcessStereo16(
                ref leftHist,
                ref rightHist,
                ref coeffBase,
                ref MemoryMarshal.GetReference(outputInterleaved),
                (nuint)outputFrames,
                posFixed,
                stepFixed);
        }
        else
        {
            ProcessStereoGeneral(
                ref leftHist,
                ref rightHist,
                ref coeffBase,
                ref MemoryMarshal.GetReference(outputInterleaved),
                outputFrames,
                historyLen,
                posFixed,
                stepFixed);
        }

        ShiftHistory(ref leftHist, consumedWhole, historyLen);
        ShiftHistory(ref rightHist, consumedWhole, historyLen);
        _fractionalPos = endPos - consumedWhole;
    }

    /// <summary>
    /// Resamples <paramref name="inputFrames"/> interleaved input frames from the scratch buffer returned by
    /// <see cref="PrepareInput"/> into <paramref name="outputInterleaved"/> (<paramref name="outputFrames"/> frames).
    /// Zero heap allocations in steady state.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Process(int inputFrames, Span<float> outputInterleaved, int outputFrames)
    {
        if (outputFrames <= 0)
        {
            return;
        }

        int historyLen = _taps;
        if ((uint)inputFrames > (uint)(_channelCapacity - historyLen)
            || (ulong)(uint)inputFrames * (uint)_channels > (ulong)(uint)_interleavedScratch.Length)
        {
            ThrowInputOutOfRange();
        }

        if ((ulong)(uint)outputFrames * (uint)_channels > (ulong)(uint)outputInterleaved.Length)
        {
            ThrowOutputOutOfRange();
        }

        double startPos = _fractionalPos;
        double endPos = startPos + ((double)outputFrames * _step);
        if (!double.IsFinite(endPos) || endPos < 0.0 || endPos > inputFrames + 1.0)
        {
            ThrowOutputOutOfRange();
        }

        long consumedLong = (long)endPos;
        if (consumedLong > inputFrames)
        {
            ThrowOutputOutOfRange();
        }

        int consumedWhole = (int)consumedLong;
        ulong posFixed = (ulong)(startPos * FixedPointScale);
        ulong stepFixed = _stepFixed;

        ulong lastIntPos = (posFixed + ((ulong)(uint)(outputFrames - 1) * stepFixed)) >> 32;
        if (lastIntPos > (ulong)(uint)inputFrames)
        {
            ThrowOutputOutOfRange();
        }

        DeinterleaveIntoChannelBuffers(inputFrames, historyLen);

        int taps = _taps;
        ref float coeffBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_phaseTable), _phaseTableOffset);

        if (_channels == 2)
        {
            ref float leftHist = ref MemoryMarshal.GetArrayDataReference(_leftBuffer);
            ref float rightHist = ref MemoryMarshal.GetArrayDataReference(_rightBuffer!);

            if (taps == 16)
            {
                ProcessStereo16(
                    ref leftHist,
                    ref rightHist,
                    ref coeffBase,
                    ref MemoryMarshal.GetReference(outputInterleaved),
                    (nuint)outputFrames,
                    posFixed,
                    stepFixed);
            }
            else
            {
                ProcessStereoGeneral(
                    ref leftHist,
                    ref rightHist,
                    ref coeffBase,
                    ref MemoryMarshal.GetReference(outputInterleaved),
                    outputFrames,
                    taps,
                    posFixed,
                    stepFixed);
            }

            ShiftHistory(ref leftHist, consumedWhole, historyLen);
            ShiftHistory(ref rightHist, consumedWhole, historyLen);
            _fractionalPos = endPos - consumedWhole;
            return;
        }

        if (_channels == 1)
        {
            ref float hist = ref MemoryMarshal.GetArrayDataReference(_leftBuffer);
            ProcessMono(
                ref hist,
                ref coeffBase,
                ref MemoryMarshal.GetReference(outputInterleaved),
                outputFrames,
                taps,
                posFixed,
                stepFixed);

            ShiftHistory(ref hist, consumedWhole, historyLen);
            _fractionalPos = endPos - consumedWhole;
            return;
        }

        ProcessMultiChannel(
            ref coeffBase,
            ref MemoryMarshal.GetReference(outputInterleaved),
            outputFrames,
            taps,
            posFixed,
            stepFixed);

        for (int ch = 0; ch < _channels; ch++)
        {
            ShiftHistory(ref MemoryMarshal.GetArrayDataReference(_channelBuffers[ch]), consumedWhole, historyLen);
        }

        _fractionalPos = endPos - consumedWhole;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ComputeRequiredInputFrames(int outputFrames)
    {
        if (outputFrames <= 0)
        {
            return 0;
        }

        double total = _fractionalPos + ((double)outputFrames * _step);
        if (!double.IsFinite(total) || total > int.MaxValue)
        {
            ThrowOutputOutOfRange();
        }

        return (int)total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowOrThrow(long requiredHistoryCap, int neededInputFrames, int outputFrames)
    {
        if (requiredHistoryCap > Array.MaxLength)
        {
            ThrowOutputOutOfRange();
        }

        GrowBuffers((int)requiredHistoryCap, neededInputFrames);
        if (outputFrames > MaxPreparedOutputFrames)
        {
            MaxPreparedOutputFrames = outputFrames;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowInterleavedOrThrow(ulong requiredInterleavedU64)
    {
        if (requiredInterleavedU64 > (ulong)Array.MaxLength)
        {
            ThrowOutputOutOfRange();
        }

        _interleavedScratch = new float[(int)requiredInterleavedU64];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowBuffers(int newChannelCapacity, int neededInputFrames)
    {
        int historyLen = _taps;
        long grownCapLong = Math.Max((long)newChannelCapacity, (long)_channelCapacity * 2L);
        int grownCap = (int)Math.Min(grownCapLong, Array.MaxLength);
        for (int ch = 0; ch < _channels; ch++)
        {
            var next = new float[grownCap];
            _channelBuffers[ch].AsSpan(0, historyLen).CopyTo(next);
            _channelBuffers[ch] = next;
        }

        _leftBuffer = _channelBuffers[0];
        _rightBuffer = _channels >= 2 ? _channelBuffers[1] : null;
        _channelCapacity = grownCap;

        long interleavedLenLong = Math.Max((long)neededInputFrames * _channels, (long)_interleavedScratch.Length * 2L);
        int interleavedLen = (int)Math.Min(interleavedLenLong, Array.MaxLength);
        _interleavedScratch = new float[interleavedLen];
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftHistory(ref float bufRef, int consumedWhole, int historyLen)
    {
        if (consumedWhole <= 0)
        {
            return;
        }

        // Load all history vectors into registers before storing so overlapping shifts remain exact.
        if (historyLen == 16)
        {
            nuint src = (nuint)consumedWhole;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<float> h0 = Vector256.LoadUnsafe(ref bufRef, src);
                Vector256<float> h1 = Vector256.LoadUnsafe(ref bufRef, src + 8);
                h0.StoreUnsafe(ref bufRef, 0);
                h1.StoreUnsafe(ref bufRef, 8);
                return;
            }

            if (Vector128.IsHardwareAccelerated)
            {
                Vector128<float> h0 = Vector128.LoadUnsafe(ref bufRef, src);
                Vector128<float> h1 = Vector128.LoadUnsafe(ref bufRef, src + 4);
                Vector128<float> h2 = Vector128.LoadUnsafe(ref bufRef, src + 8);
                Vector128<float> h3 = Vector128.LoadUnsafe(ref bufRef, src + 12);
                h0.StoreUnsafe(ref bufRef, 0);
                h1.StoreUnsafe(ref bufRef, 4);
                h2.StoreUnsafe(ref bufRef, 8);
                h3.StoreUnsafe(ref bufRef, 12);
                return;
            }
        }
        else if (historyLen == 32 && Vector256.IsHardwareAccelerated)
        {
            nuint src = (nuint)consumedWhole;
            Vector256<float> h0 = Vector256.LoadUnsafe(ref bufRef, src);
            Vector256<float> h1 = Vector256.LoadUnsafe(ref bufRef, src + 8);
            Vector256<float> h2 = Vector256.LoadUnsafe(ref bufRef, src + 16);
            Vector256<float> h3 = Vector256.LoadUnsafe(ref bufRef, src + 24);
            h0.StoreUnsafe(ref bufRef, 0);
            h1.StoreUnsafe(ref bufRef, 8);
            h2.StoreUnsafe(ref bufRef, 16);
            h3.StoreUnsafe(ref bufRef, 24);
            return;
        }

        MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref bufRef, consumedWhole), historyLen)
            .CopyTo(MemoryMarshal.CreateSpan(ref bufRef, historyLen));
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void DeinterleaveIntoChannelBuffers(int inputFrames, int historyLen)
    {
        if (inputFrames <= 0)
        {
            return;
        }

        ref float src = ref MemoryMarshal.GetArrayDataReference(_interleavedScratch);

        if (_channels == 2)
        {
            ref float dstL = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_leftBuffer), historyLen);
            ref float dstR = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_rightBuffer!), historyLen);
            DeinterleaveStereo(ref src, ref dstL, ref dstR, inputFrames);
            return;
        }

        if (_channels == 1)
        {
            AudioFormatNormalizer.CopyFloatsNonOverlapping(
                ref src,
                ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_leftBuffer), historyLen),
                inputFrames);
            return;
        }

        int channels = _channels;
        for (int f = 0; f < inputFrames; f++)
        {
            int frameBase = f * channels;
            int dstIndex = historyLen + f;
            for (int ch = 0; ch < channels; ch++)
            {
                Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_channelBuffers[ch]), dstIndex) =
                    Unsafe.Add(ref src, frameBase + ch);
            }
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void DeinterleaveStereo(ref float src, ref float dstL, ref float dstR, int inputFrames)
    {
        nuint i = 0;
        nuint frames = (nuint)inputFrames;

        if (Avx2.IsSupported)
        {
            while (i + 16 <= frames)
            {
                nuint s = i * 2;
                Vector256<float> a0 = Vector256.LoadUnsafe(ref src, s);
                Vector256<float> b0 = Vector256.LoadUnsafe(ref src, s + 8);
                Vector256<float> a1 = Vector256.LoadUnsafe(ref src, s + 16);
                Vector256<float> b1 = Vector256.LoadUnsafe(ref src, s + 24);

                Vector256<float> lo0 = Avx.Shuffle(a0, b0, 0x88);
                Vector256<float> hi0 = Avx.Shuffle(a0, b0, 0xDD);
                Vector256<float> lo1 = Avx.Shuffle(a1, b1, 0x88);
                Vector256<float> hi1 = Avx.Shuffle(a1, b1, 0xDD);

                Avx2.Permute4x64(lo0.AsInt64(), 0xD8).AsSingle().StoreUnsafe(ref dstL, i);
                Avx2.Permute4x64(hi0.AsInt64(), 0xD8).AsSingle().StoreUnsafe(ref dstR, i);
                Avx2.Permute4x64(lo1.AsInt64(), 0xD8).AsSingle().StoreUnsafe(ref dstL, i + 8);
                Avx2.Permute4x64(hi1.AsInt64(), 0xD8).AsSingle().StoreUnsafe(ref dstR, i + 8);
                i += 16;
            }

            while (i + 8 <= frames)
            {
                nuint s = i * 2;
                Vector256<float> a = Vector256.LoadUnsafe(ref src, s);
                Vector256<float> b = Vector256.LoadUnsafe(ref src, s + 8);
                Vector256<float> lo = Avx.Shuffle(a, b, 0x88);
                Vector256<float> hi = Avx.Shuffle(a, b, 0xDD);
                Avx2.Permute4x64(lo.AsInt64(), 0xD8).AsSingle().StoreUnsafe(ref dstL, i);
                Avx2.Permute4x64(hi.AsInt64(), 0xD8).AsSingle().StoreUnsafe(ref dstR, i);
                i += 8;
            }
        }
        else if (Sse.IsSupported)
        {
            while (i + 8 <= frames)
            {
                nuint s = i * 2;
                Vector128<float> a0 = Vector128.LoadUnsafe(ref src, s);
                Vector128<float> b0 = Vector128.LoadUnsafe(ref src, s + 4);
                Vector128<float> a1 = Vector128.LoadUnsafe(ref src, s + 8);
                Vector128<float> b1 = Vector128.LoadUnsafe(ref src, s + 12);

                Sse.Shuffle(a0, b0, 0x88).StoreUnsafe(ref dstL, i);
                Sse.Shuffle(a0, b0, 0xDD).StoreUnsafe(ref dstR, i);
                Sse.Shuffle(a1, b1, 0x88).StoreUnsafe(ref dstL, i + 4);
                Sse.Shuffle(a1, b1, 0xDD).StoreUnsafe(ref dstR, i + 4);
                i += 8;
            }

            while (i + 4 <= frames)
            {
                nuint s = i * 2;
                Vector128<float> a = Vector128.LoadUnsafe(ref src, s);
                Vector128<float> b = Vector128.LoadUnsafe(ref src, s + 4);
                Sse.Shuffle(a, b, 0x88).StoreUnsafe(ref dstL, i);
                Sse.Shuffle(a, b, 0xDD).StoreUnsafe(ref dstR, i);
                i += 4;
            }
        }

        for (; i < frames; i++)
        {
            nuint pair = i * 2;
            Unsafe.Add(ref dstL, i) = Unsafe.Add(ref src, pair);
            Unsafe.Add(ref dstR, i) = Unsafe.Add(ref src, pair + 1);
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ProcessStereo16(
        ref float leftHist,
        ref float rightHist,
        ref float coeffBase,
        ref float output,
        nuint outputFrames,
        ulong posFixed,
        ulong stepFixed)
    {
        // Dual independent Q32.32 phase accumulators break the serial add chain across paired frames.
        ulong p0 = posFixed;
        ulong p1 = unchecked(posFixed + stepFixed);
        ulong pairStep = unchecked(stepFixed << 1);
        nuint f = 0;

        while (f + 2 <= outputFrames)
        {
            nuint intPos0 = (nuint)(p0 >> 32);
            nuint coeffOff0 = ((uint)p0 >> 20) & 0xFF0u;
            nuint intPos1 = (nuint)(p1 >> 32);
            nuint coeffOff1 = ((uint)p1 >> 20) & 0xFF0u;

            p0 = unchecked(p0 + pairStep);
            p1 = unchecked(p1 + pairStep);

            Dot16StereoX2Store(
                ref leftHist,
                ref rightHist,
                ref coeffBase,
                intPos0,
                coeffOff0,
                intPos1,
                coeffOff1,
                ref Unsafe.Add(ref output, f * 2));

            f += 2;
        }

        if (f < outputFrames)
        {
            nuint intPos = (nuint)(p0 >> 32);
            nuint coeffOff = ((uint)p0 >> 20) & 0xFF0u;

            Dot16Stereo(
                ref Unsafe.Add(ref leftHist, intPos),
                ref Unsafe.Add(ref rightHist, intPos),
                ref Unsafe.Add(ref coeffBase, coeffOff),
                out float outL,
                out float outR);

            nuint outIdx = f * 2;
            Unsafe.Add(ref output, outIdx) = outL;
            Unsafe.Add(ref output, outIdx + 1) = outR;
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void ProcessStereoGeneral(
        ref float leftHist,
        ref float rightHist,
        ref float coeffBase,
        ref float output,
        int outputFrames,
        int taps,
        ulong posFixed,
        ulong stepFixed)
    {
        for (int f = 0; f < outputFrames; f++)
        {
            nuint intPos = (nuint)(posFixed >> 32);
            nuint phase = (nuint)((uint)posFixed >> 24);
            posFixed = unchecked(posFixed + stepFixed);

            ref float c = ref Unsafe.Add(ref coeffBase, phase * (nuint)taps);
            ref float l = ref Unsafe.Add(ref leftHist, intPos);
            ref float r = ref Unsafe.Add(ref rightHist, intPos);

            nuint outIdx = (nuint)f * 2;
            if (taps == 32)
            {
                Dot32Stereo(ref l, ref r, ref c, out float outL, out float outR);
                Unsafe.Add(ref output, outIdx) = outL;
                Unsafe.Add(ref output, outIdx + 1) = outR;
            }
            else
            {
                Unsafe.Add(ref output, outIdx) = DotSimd(ref l, ref c, taps);
                Unsafe.Add(ref output, outIdx + 1) = DotSimd(ref r, ref c, taps);
            }
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ProcessMono(
        ref float hist,
        ref float coeffBase,
        ref float output,
        int outputFrames,
        int taps,
        ulong posFixed,
        ulong stepFixed)
    {
        for (int f = 0; f < outputFrames; f++)
        {
            nuint intPos = (nuint)(posFixed >> 32);
            nuint phase = (nuint)((uint)posFixed >> 24);
            posFixed = unchecked(posFixed + stepFixed);

            ref float c = ref Unsafe.Add(ref coeffBase, phase * (nuint)taps);
            ref float h = ref Unsafe.Add(ref hist, intPos);
            Unsafe.Add(ref output, f) = DotSimd(ref h, ref c, taps);
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ProcessMultiChannel(
        ref float coeffBase,
        ref float output,
        int outputFrames,
        int taps,
        ulong posFixed,
        ulong stepFixed)
    {
        int channels = _channels;

        for (int f = 0; f < outputFrames; f++)
        {
            nuint intPos = (nuint)(posFixed >> 32);
            nuint phase = (nuint)((uint)posFixed >> 24);
            posFixed = unchecked(posFixed + stepFixed);

            ref float c = ref Unsafe.Add(ref coeffBase, phase * (nuint)taps);
            int outBase = f * channels;
            for (int ch = 0; ch < channels; ch++)
            {
                ref float h = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_channelBuffers[ch]), intPos);
                Unsafe.Add(ref output, outBase + ch) = DotSimd(ref h, ref c, taps);
            }
        }
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot16StereoX2Store(
        ref float leftHist,
        ref float rightHist,
        ref float coeffBase,
        nuint intPos0,
        nuint coeffOff0,
        nuint intPos1,
        nuint coeffOff1,
        ref float output)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> c0a = Vector256.LoadUnsafe(ref coeffBase, coeffOff0);
            Vector256<float> c0b = Vector256.LoadUnsafe(ref coeffBase, coeffOff0 + 8);
            Vector256<float> c1a = Vector256.LoadUnsafe(ref coeffBase, coeffOff1);
            Vector256<float> c1b = Vector256.LoadUnsafe(ref coeffBase, coeffOff1 + 8);

            // Evaluate initial products into locals first so RyuJIT folds the +8 loads directly into vfmadd231ps [mem].
            Vector256<float> l0 = c0a * Vector256.LoadUnsafe(ref leftHist, intPos0);
            Vector256<float> r0 = c0a * Vector256.LoadUnsafe(ref rightHist, intPos0);
            Vector256<float> l1 = c1a * Vector256.LoadUnsafe(ref leftHist, intPos1);
            Vector256<float> r1 = c1a * Vector256.LoadUnsafe(ref rightHist, intPos1);

            if (Fma.IsSupported)
            {
                l0 = Fma.MultiplyAdd(c0b, Vector256.LoadUnsafe(ref leftHist, intPos0 + 8), l0);
                r0 = Fma.MultiplyAdd(c0b, Vector256.LoadUnsafe(ref rightHist, intPos0 + 8), r0);
                l1 = Fma.MultiplyAdd(c1b, Vector256.LoadUnsafe(ref leftHist, intPos1 + 8), l1);
                r1 = Fma.MultiplyAdd(c1b, Vector256.LoadUnsafe(ref rightHist, intPos1 + 8), r1);
            }
            else
            {
                l0 += c0b * Vector256.LoadUnsafe(ref leftHist, intPos0 + 8);
                r0 += c0b * Vector256.LoadUnsafe(ref rightHist, intPos0 + 8);
                l1 += c1b * Vector256.LoadUnsafe(ref leftHist, intPos1 + 8);
                r1 += c1b * Vector256.LoadUnsafe(ref rightHist, intPos1 + 8);
            }

            // 256-bit 4-way tree reduction into [sumL0, sumR0, sumL1, sumR1] with only a single vextractf128.
            Vector256<float> t0 = Avx.UnpackLow(l0, r0) + Avx.UnpackHigh(l0, r0);
            Vector256<float> t1 = Avx.UnpackLow(l1, r1) + Avx.UnpackHigh(l1, r1);
            Vector256<float> u = Avx.Shuffle(t0, t1, 0x44) + Avx.Shuffle(t0, t1, 0xEE);
            Vector128<float> total = u.GetLower() + u.GetUpper();
            total.StoreUnsafe(ref output, 0);
            return;
        }

        if (Sse.IsSupported)
        {
            Vector128<float> k00 = Vector128.LoadUnsafe(ref coeffBase, coeffOff0);
            Vector128<float> k01 = Vector128.LoadUnsafe(ref coeffBase, coeffOff0 + 4);
            Vector128<float> k02 = Vector128.LoadUnsafe(ref coeffBase, coeffOff0 + 8);
            Vector128<float> k03 = Vector128.LoadUnsafe(ref coeffBase, coeffOff0 + 12);

            Vector128<float> a =
                ((Vector128.LoadUnsafe(ref leftHist, intPos0) * k00) + (Vector128.LoadUnsafe(ref leftHist, intPos0 + 4) * k01)) +
                ((Vector128.LoadUnsafe(ref leftHist, intPos0 + 8) * k02) + (Vector128.LoadUnsafe(ref leftHist, intPos0 + 12) * k03));
            Vector128<float> b =
                ((Vector128.LoadUnsafe(ref rightHist, intPos0) * k00) + (Vector128.LoadUnsafe(ref rightHist, intPos0 + 4) * k01)) +
                ((Vector128.LoadUnsafe(ref rightHist, intPos0 + 8) * k02) + (Vector128.LoadUnsafe(ref rightHist, intPos0 + 12) * k03));

            Vector128<float> k10 = Vector128.LoadUnsafe(ref coeffBase, coeffOff1);
            Vector128<float> k11 = Vector128.LoadUnsafe(ref coeffBase, coeffOff1 + 4);
            Vector128<float> k12 = Vector128.LoadUnsafe(ref coeffBase, coeffOff1 + 8);
            Vector128<float> k13 = Vector128.LoadUnsafe(ref coeffBase, coeffOff1 + 12);

            Vector128<float> c =
                ((Vector128.LoadUnsafe(ref leftHist, intPos1) * k10) + (Vector128.LoadUnsafe(ref leftHist, intPos1 + 4) * k11)) +
                ((Vector128.LoadUnsafe(ref leftHist, intPos1 + 8) * k12) + (Vector128.LoadUnsafe(ref leftHist, intPos1 + 12) * k13));
            Vector128<float> d =
                ((Vector128.LoadUnsafe(ref rightHist, intPos1) * k10) + (Vector128.LoadUnsafe(ref rightHist, intPos1 + 4) * k11)) +
                ((Vector128.LoadUnsafe(ref rightHist, intPos1 + 8) * k12) + (Vector128.LoadUnsafe(ref rightHist, intPos1 + 12) * k13));

            Vector128<float> s0 = Sse.UnpackLow(a, b) + Sse.UnpackHigh(a, b);
            Vector128<float> s1 = Sse.UnpackLow(c, d) + Sse.UnpackHigh(c, d);
            Vector128<float> total = Sse.MoveLowToHigh(s0, s1) + Sse.MoveHighToLow(s1, s0);
            total.StoreUnsafe(ref output, 0);
            return;
        }

        Dot16Stereo(
            ref Unsafe.Add(ref leftHist, intPos0),
            ref Unsafe.Add(ref rightHist, intPos0),
            ref Unsafe.Add(ref coeffBase, coeffOff0),
            out float sl0,
            out float sr0);
        Dot16Stereo(
            ref Unsafe.Add(ref leftHist, intPos1),
            ref Unsafe.Add(ref rightHist, intPos1),
            ref Unsafe.Add(ref coeffBase, coeffOff1),
            out float sl1,
            out float sr1);
        output = sl0;
        Unsafe.Add(ref output, 1) = sr0;
        Unsafe.Add(ref output, 2) = sl1;
        Unsafe.Add(ref output, 3) = sr1;
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot16Stereo(
        ref float left,
        ref float right,
        ref float coeffs,
        out float sumLeft,
        out float sumRight)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> c0 = Vector256.LoadUnsafe(ref coeffs, 0);
            Vector256<float> c1 = Vector256.LoadUnsafe(ref coeffs, 8);

            Vector256<float> l = c0 * Vector256.LoadUnsafe(ref left, 0);
            Vector256<float> r = c0 * Vector256.LoadUnsafe(ref right, 0);

            if (Fma.IsSupported)
            {
                l = Fma.MultiplyAdd(c1, Vector256.LoadUnsafe(ref left, 8), l);
                r = Fma.MultiplyAdd(c1, Vector256.LoadUnsafe(ref right, 8), r);
            }
            else
            {
                l += c1 * Vector256.LoadUnsafe(ref left, 8);
                r += c1 * Vector256.LoadUnsafe(ref right, 8);
            }

            Vector128<float> l128 = l.GetLower() + l.GetUpper();
            Vector128<float> r128 = r.GetLower() + r.GetUpper();
            HorizontalSumPairSse(l128, r128, out sumLeft, out sumRight);
            return;
        }

        Vector128<float> k0 = Vector128.LoadUnsafe(ref coeffs, 0);
        Vector128<float> k1 = Vector128.LoadUnsafe(ref coeffs, 4);
        Vector128<float> k2 = Vector128.LoadUnsafe(ref coeffs, 8);
        Vector128<float> k3 = Vector128.LoadUnsafe(ref coeffs, 12);

        Vector128<float> lSum =
            ((Vector128.LoadUnsafe(ref left, 0) * k0) + (Vector128.LoadUnsafe(ref left, 4) * k1)) +
            ((Vector128.LoadUnsafe(ref left, 8) * k2) + (Vector128.LoadUnsafe(ref left, 12) * k3));
        Vector128<float> rSum =
            ((Vector128.LoadUnsafe(ref right, 0) * k0) + (Vector128.LoadUnsafe(ref right, 4) * k1)) +
            ((Vector128.LoadUnsafe(ref right, 8) * k2) + (Vector128.LoadUnsafe(ref right, 12) * k3));

        if (Sse.IsSupported)
        {
            HorizontalSumPairSse(lSum, rSum, out sumLeft, out sumRight);
            return;
        }

        sumLeft = Vector128.Sum(lSum);
        sumRight = Vector128.Sum(rSum);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Dot32Stereo(
        ref float left,
        ref float right,
        ref float coeffs,
        out float sumLeft,
        out float sumRight)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> c0 = Vector256.LoadUnsafe(ref coeffs, 0);
            Vector256<float> c1 = Vector256.LoadUnsafe(ref coeffs, 8);
            Vector256<float> c2 = Vector256.LoadUnsafe(ref coeffs, 16);
            Vector256<float> c3 = Vector256.LoadUnsafe(ref coeffs, 24);

            Vector256<float> l0 = c0 * Vector256.LoadUnsafe(ref left, 0);
            Vector256<float> l1 = c1 * Vector256.LoadUnsafe(ref left, 8);
            Vector256<float> r0 = c0 * Vector256.LoadUnsafe(ref right, 0);
            Vector256<float> r1 = c1 * Vector256.LoadUnsafe(ref right, 8);

            if (Fma.IsSupported)
            {
                l0 = Fma.MultiplyAdd(c2, Vector256.LoadUnsafe(ref left, 16), l0);
                l1 = Fma.MultiplyAdd(c3, Vector256.LoadUnsafe(ref left, 24), l1);
                r0 = Fma.MultiplyAdd(c2, Vector256.LoadUnsafe(ref right, 16), r0);
                r1 = Fma.MultiplyAdd(c3, Vector256.LoadUnsafe(ref right, 24), r1);
            }
            else
            {
                l0 += c2 * Vector256.LoadUnsafe(ref left, 16);
                l1 += c3 * Vector256.LoadUnsafe(ref left, 24);
                r0 += c2 * Vector256.LoadUnsafe(ref right, 16);
                r1 += c3 * Vector256.LoadUnsafe(ref right, 24);
            }

            Vector256<float> l = l0 + l1;
            Vector256<float> r = r0 + r1;
            HorizontalSumPairSse(l.GetLower() + l.GetUpper(), r.GetLower() + r.GetUpper(), out sumLeft, out sumRight);
            return;
        }

        Vector128<float> accL0 = Vector128<float>.Zero;
        Vector128<float> accL1 = Vector128<float>.Zero;
        Vector128<float> accR0 = Vector128<float>.Zero;
        Vector128<float> accR1 = Vector128<float>.Zero;

        for (nuint i = 0; i < 32; i += 8)
        {
            Vector128<float> k0 = Vector128.LoadUnsafe(ref coeffs, i);
            Vector128<float> k1 = Vector128.LoadUnsafe(ref coeffs, i + 4);
            accL0 += Vector128.LoadUnsafe(ref left, i) * k0;
            accL1 += Vector128.LoadUnsafe(ref left, i + 4) * k1;
            accR0 += Vector128.LoadUnsafe(ref right, i) * k0;
            accR1 += Vector128.LoadUnsafe(ref right, i + 4) * k1;
        }

        if (Sse.IsSupported)
        {
            HorizontalSumPairSse(accL0 + accL1, accR0 + accR1, out sumLeft, out sumRight);
            return;
        }

        sumLeft = Vector128.Sum(accL0 + accL1);
        sumRight = Vector128.Sum(accR0 + accR1);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DotSimd(ref float samples, ref float coeffs, int taps)
    {
        if (Avx.IsSupported)
        {
            Vector256<float> acc0 = Vector256<float>.Zero;
            Vector256<float> acc1 = Vector256<float>.Zero;
            nuint i = 0;
            nuint count = (nuint)taps;

            if (Fma.IsSupported)
            {
                while (i + 16 <= count)
                {
                    acc0 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref samples, i), Vector256.LoadUnsafe(ref coeffs, i), acc0);
                    acc1 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref samples, i + 8), Vector256.LoadUnsafe(ref coeffs, i + 8), acc1);
                    i += 16;
                }

                while (i + 8 <= count)
                {
                    acc0 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref samples, i), Vector256.LoadUnsafe(ref coeffs, i), acc0);
                    i += 8;
                }
            }
            else
            {
                while (i + 16 <= count)
                {
                    acc0 += Vector256.LoadUnsafe(ref samples, i) * Vector256.LoadUnsafe(ref coeffs, i);
                    acc1 += Vector256.LoadUnsafe(ref samples, i + 8) * Vector256.LoadUnsafe(ref coeffs, i + 8);
                    i += 16;
                }

                while (i + 8 <= count)
                {
                    acc0 += Vector256.LoadUnsafe(ref samples, i) * Vector256.LoadUnsafe(ref coeffs, i);
                    i += 8;
                }
            }

            Vector256<float> sum256 = acc0 + acc1;
            return HorizontalSumSse(sum256.GetLower() + sum256.GetUpper());
        }

        Vector128<float> sum0 = Vector128<float>.Zero;
        Vector128<float> sum1 = Vector128<float>.Zero;
        nuint idx = 0;
        nuint len = (nuint)taps;

        while (idx + 8 <= len)
        {
            sum0 += Vector128.LoadUnsafe(ref samples, idx) * Vector128.LoadUnsafe(ref coeffs, idx);
            sum1 += Vector128.LoadUnsafe(ref samples, idx + 4) * Vector128.LoadUnsafe(ref coeffs, idx + 4);
            idx += 8;
        }

        Vector128<float> v128 = sum0 + sum1;
        return Sse.IsSupported ? HorizontalSumSse(v128) : Vector128.Sum(v128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HorizontalSumPairSse(
        Vector128<float> l128,
        Vector128<float> r128,
        out float sumLeft,
        out float sumRight)
    {
        Vector128<float> sum2 = Sse.UnpackLow(l128, r128) + Sse.UnpackHigh(l128, r128);
        Vector128<float> total = sum2 + Sse.MoveHighToLow(sum2, sum2);
        sumLeft = total.ToScalar();
        sumRight = Sse.Shuffle(total, total, 0x55).ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float HorizontalSumSse(Vector128<float> v128)
    {
        Vector128<float> sums = v128 + Sse.MoveHighToLow(v128, v128);
        return Sse.AddScalar(sums, Sse.Shuffle(sums, sums, 0x55)).ToScalar();
    }

    private static void BuildPolyphaseKaiserTable(Span<float> table, int taps, int phases, double step)
    {
        double half = (taps - 1) * 0.5;
        // Cutoff strictly below Nyquist of the lower sample rate to prevent aliasing.
        double cutoff = step > 1.0 ? (0.45 / step) : 0.45;
        double invI0Beta = 1.0 / BesselI0(KaiserBeta);

        for (int p = 0; p < phases; p++)
        {
            double frac = (double)p / phases;
            double sum = 0.0;
            int rowBase = p * taps;

            for (int t = 0; t < taps; t++)
            {
                // Distance from filter center shifted by fractional phase.
                double x = (t - half) - frac;
                double normalized = x / (half + 1.0);
                double window = Math.Abs(normalized) < 1.0
                    ? BesselI0(KaiserBeta * Math.Sqrt(1.0 - (normalized * normalized))) * invI0Beta
                    : 0.0;

                double sincArg = 2.0 * cutoff * x;
                double sinc = Math.Abs(sincArg) < 1e-12
                    ? 1.0
                    : Math.Sin(Math.PI * sincArg) / (Math.PI * sincArg);

                double weight = 2.0 * cutoff * sinc * window;
                table[rowBase + t] = (float)weight;
                sum += weight;
            }

            // Normalize phase weights to exact unity DC gain (0.00 dB).
            if (Math.Abs(sum) > 1e-12)
            {
                double invSum = 1.0 / sum;
                for (int t = 0; t < taps; t++)
                {
                    table[rowBase + t] = (float)(table[rowBase + t] * invSum);
                }
            }
        }
    }

    // Zeroth-order modified Bessel function of the first kind for Kaiser window construction.
    private static double BesselI0(double x)
    {
        double sum = 1.0;
        double term = 1.0;
        double halfX = x * 0.5;

        for (int k = 1; k <= 25; k++)
        {
            term *= (halfX / k) * (halfX / k);
            sum += term;
            if (term < 1e-15 * sum)
            {
                break;
            }
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInputOutOfRange() =>
        throw new ArgumentOutOfRangeException("inputFrames");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowOutputOutOfRange() =>
        throw new ArgumentOutOfRangeException("outputFrames");
}
