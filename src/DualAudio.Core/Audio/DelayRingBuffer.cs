using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DualAudio.Audio;

/// <summary>
/// Thread-safe, zero-allocation power-of-2 circular float buffer with a configurable manual sync delay
/// (0–300 ms), click-free delay adjustment, pause/resume re-priming, and clock drift protection.
/// Uses single-cycle bitmask indexing instead of modulo division.
/// </summary>
public sealed class DelayRingBuffer
{
    public const int MinDelayMs = 0;
    public const int MaxDelayMs = 300;
    public const int DefaultBaseJitterBufferMs = 25;

    private const int DriftGuardExtraMs = 140;
    private const int FadeFrames = 32;

    private static readonly float[] FadeInTable = BuildFadeTable();

    private readonly Lock _sync = new();
    private readonly float[] _buffer;
    private readonly float[] _fadeScratch;
    private readonly int _capacityMask;
    private readonly int _channelShift;
    private readonly int _baseJitterFrames;
    private readonly int _driftGuardFrames;

    private int _delayMs;
    private int _appliedDelayMs;
    private int _readFrame;
    private int _writeFrame;
    private int _bufferedFrames;
    private bool _primed;
    private int _appliedTargetFrames;
    private int _maxAllowedBuffered;
    private int _pendingSilenceFrames;
    private int _pendingSkipFrames;
    private int _fadeInRemaining;

    private long _overflowDrops;
    private long _underrunCount;

    public DelayRingBuffer(
        int sampleRate,
        int channels,
        int initialDelayMs = 0,
        int baseJitterBufferMs = DefaultBaseJitterBufferMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegative(baseJitterBufferMs);

        SampleRate = sampleRate;
        Channels = channels;
        _channelShift = BitOperations.IsPow2((uint)channels)
            ? BitOperations.TrailingZeroCount((uint)channels)
            : -1;
        _delayMs = Math.Clamp(initialDelayMs, MinDelayMs, MaxDelayMs);
        _appliedDelayMs = _delayMs;
        _baseJitterFrames = MsToFramesChecked(baseJitterBufferMs, sampleRate);
        _driftGuardFrames = MsToFramesChecked(DriftGuardExtraMs, sampleRate);

        long capacityMsLong = (long)baseJitterBufferMs + MaxDelayMs + 500L;
        long minCapacityFramesLong = Math.Max(1024L, checked(capacityMsLong * sampleRate) / 1000L);
        if (minCapacityFramesLong > (1L << 30))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Ring buffer capacity exceeds supported frame limit.");
        }

        uint capacityFramesU32 = BitOperations.RoundUpToPowerOf2((uint)minCapacityFramesLong);
        if (capacityFramesU32 > (uint)int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Ring buffer capacity exceeds supported frame limit.");
        }

        CapacityFrames = (int)capacityFramesU32;
        _capacityMask = CapacityFrames - 1;

        ulong bufferSamples = (ulong)(uint)CapacityFrames * (ulong)(uint)channels;
        if (bufferSamples > (ulong)Array.MaxLength || bufferSamples * sizeof(float) > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Ring buffer backing storage exceeds maximum supported array capacity.");
        }

        ulong fadeScratchSamples = (ulong)FadeFrames * (ulong)(uint)channels;
        if (fadeScratchSamples > (ulong)Array.MaxLength || fadeScratchSamples * sizeof(float) > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Ring buffer fade scratch exceeds maximum supported array capacity.");
        }

        _buffer = new float[(int)bufferSamples];
        _fadeScratch = new float[(int)fadeScratchSamples];
        _appliedTargetFrames = ComputeTargetFrames(_delayMs);
        _maxAllowedBuffered = Math.Min(CapacityFrames - 1, _appliedTargetFrames + _driftGuardFrames);
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public int CapacityFrames { get; }

    /// <summary>
    /// Configurable manual sync delay in milliseconds (0–300 ms). Safe to update live from the UI thread.
    /// </summary>
    public int DelayMs
    {
        get => Volatile.Read(ref _delayMs);
        set => Volatile.Write(ref _delayMs, Math.Clamp(value, MinDelayMs, MaxDelayMs));
    }

    public int BufferedFrames
    {
        get
        {
            lock (_sync)
            {
                return _bufferedFrames;
            }
        }
    }

    public long OverflowDrops => Volatile.Read(ref _overflowDrops);

    public long UnderrunCount => Volatile.Read(ref _underrunCount);

    /// <summary>
    /// Clears buffered audio and resets priming state.
    /// </summary>
    public void Reset()
    {
        lock (_sync)
        {
            _readFrame = 0;
            _writeFrame = 0;
            _bufferedFrames = 0;
            _primed = false;
            int delayMs = Volatile.Read(ref _delayMs);
            _appliedDelayMs = delayMs;
            _appliedTargetFrames = ComputeTargetFrames(delayMs);
            _maxAllowedBuffered = Math.Min(CapacityFrames - 1, _appliedTargetFrames + _driftGuardFrames);
            _pendingSilenceFrames = 0;
            _pendingSkipFrames = 0;
            _fadeInRemaining = 0;
        }
    }

    /// <summary>
    /// Appends interleaved float frames from the producer (capture thread).
    /// Performs zero heap allocations.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void WriteFrames(ReadOnlySpan<float> interleavedSamples)
    {
        int frameCount = SamplesToFrames(interleavedSamples.Length);
        if (frameCount <= 0)
        {
            return;
        }

        WriteFramesExact(interleavedSamples, frameCount);
    }

    /// <summary>
    /// Non-throwing real-time entry point for appending interleaved float frames without heap allocations.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public AudioProcessResult TryWritePreparedFrames(ReadOnlySpan<float> interleavedSamples, int frameCount)
    {
        if (frameCount <= 0 || (ulong)(uint)frameCount * (uint)Channels > (ulong)(uint)interleavedSamples.Length)
        {
            return AudioProcessResult.InvalidFrameCount;
        }

        if (frameCount > CapacityFrames)
        {
            return AudioProcessResult.CapacityExceeded;
        }

        WriteFramesCore(ref MemoryMarshal.GetReference(interleavedSamples), frameCount);
        return AudioProcessResult.Success;
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void WriteFramesExact(ReadOnlySpan<float> interleavedSamples, int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        if ((ulong)(uint)frameCount * (uint)Channels > (ulong)(uint)interleavedSamples.Length)
        {
            ThrowFrameCountOutOfRange();
        }

        WriteFramesCore(ref MemoryMarshal.GetReference(interleavedSamples), frameCount);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void WriteFramesCore(ref float srcRef, int frameCount)
    {
        lock (_sync)
        {
            if (!_primed)
            {
                PrimeLocked(frameCount);
            }

            if (frameCount > CapacityFrames - _bufferedFrames)
            {
                int skippedSamples = HandleWriteOverflowLocked(ref frameCount);
                if (skippedSamples > 0)
                {
                    srcRef = ref Unsafe.Add(ref srcRef, skippedSamples);
                }
            }

            WriteSamplesLocked(ref srcRef, frameCount);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int HandleWriteOverflowLocked(ref int frameCount)
    {
        int skippedSamples = 0;
        if (frameCount > CapacityFrames)
        {
            int excess = frameCount - CapacityFrames;
            skippedSamples = FramesToSamples(excess);
            frameCount = CapacityFrames;
            _overflowDrops += excess;
        }

        int freeFrames = CapacityFrames - _bufferedFrames;
        if (frameCount > freeFrames)
        {
            int dropFrames = frameCount - freeFrames;
            AdvanceReadLocked(dropFrames);
            _overflowDrops += dropFrames;
        }

        return skippedSamples;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PrimeLocked(int frameCount)
    {
        int delayMs = Volatile.Read(ref _delayMs);
        int targetFrames = ComputeTargetFrames(delayMs);
        _readFrame = 0;
        _writeFrame = 0;
        _bufferedFrames = 0;
        _appliedDelayMs = delayMs;
        _appliedTargetFrames = targetFrames;
        _maxAllowedBuffered = Math.Min(CapacityFrames - 1, targetFrames + _driftGuardFrames);
        _pendingSilenceFrames = 0;
        _pendingSkipFrames = 0;
        _fadeInRemaining = FadeFrames;

        int silenceToPrime = Math.Min(targetFrames, Math.Max(0, CapacityFrames - frameCount));
        WriteSilenceLocked(silenceToPrime);
        _primed = true;
    }

    /// <summary>
    /// Reads interleaved float frames into <paramref name="destination"/> for the consumer
    /// (render thread). Always fills the entire destination buffer (using silence on
    /// underrun or delay expansion) and performs zero heap allocations.
    /// Returns the number of real (non-underrun) frames read.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int ReadFrames(Span<float> destination)
    {
        int requestedFrames = SamplesToFrames(destination.Length);
        if (requestedFrames <= 0)
        {
            return 0;
        }

        return ReadFramesExact(destination, requestedFrames);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int ReadFramesExact(Span<float> destination, int requestedFrames)
    {
        if (requestedFrames <= 0)
        {
            return 0;
        }

        if ((ulong)(uint)requestedFrames * (uint)Channels > (ulong)(uint)destination.Length)
        {
            ThrowRequestedFramesOutOfRange();
        }

        ref float dstRef = ref MemoryMarshal.GetReference(destination);

        int result;
        lock (_sync)
        {
            if (_primed
                && Volatile.Read(ref _delayMs) == _appliedDelayMs
                && (_pendingSilenceFrames | _pendingSkipFrames | _fadeInRemaining) == 0
                && _bufferedFrames <= _maxAllowedBuffered
                && _bufferedFrames >= requestedFrames)
            {
                ReadSamplesLocked(ref dstRef, requestedFrames);
                result = requestedFrames;
            }
            else
            {
                result = ReadFramesSlowLocked(destination, ref dstRef, requestedFrames);
            }
        }

        return result;
    }

    /// <summary>
    /// Steady-state fused single-pass read + software gain/clamp + normalized peak calculation
    /// directly from the ring buffer into <paramref name="destination"/> (eliminating the
    /// intermediate copy-then-reload pass on unity-rate pipelines). Returns false on non-steady-state
    /// transitions (delay change, fade, drift correction, underrun) so the caller falls back cleanly.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool TryReadWithGainAndPeak(
        Span<float> destination,
        int requestedFrames,
        float gain,
        out float peak)
    {
        if (requestedFrames <= 0)
        {
            peak = 0.0f;
            return true;
        }

        if ((ulong)(uint)requestedFrames * (uint)Channels > (ulong)(uint)destination.Length)
        {
            ThrowRequestedFramesOutOfRange();
        }

        ref float dstRef = ref MemoryMarshal.GetReference(destination);

        bool ok = false;
        float localPeak = 0.0f;

        lock (_sync)
        {
            if (_primed
                && Volatile.Read(ref _delayMs) == _appliedDelayMs
                && (_pendingSilenceFrames | _pendingSkipFrames | _fadeInRemaining) == 0
                && _bufferedFrames <= _maxAllowedBuffered
                && _bufferedFrames >= requestedFrames)
            {
                int readFrame = _readFrame;

                if (requestedFrames <= CapacityFrames - readFrame)
                {
                    ref float srcRef = ref Unsafe.Add(
                        ref MemoryMarshal.GetArrayDataReference(_buffer),
                        FramesToSamples(readFrame));
                    int sampleCount = FramesToSamples(requestedFrames);

                    if (gain == 1.0f)
                    {
                        localPeak = BufferedOutputPipeline.CopyAndPeakSimd(ref srcRef, ref dstRef, sampleCount);
                    }
                    else if (gain > 1.0f)
                    {
                        localPeak = BufferedOutputPipeline.BoostAndPeakSimd(ref srcRef, ref dstRef, sampleCount, gain);
                    }
                    else
                    {
                        localPeak = BufferedOutputPipeline.AttenuateAndPeakSimd(ref srcRef, ref dstRef, sampleCount, gain);
                    }
                }
                else
                {
                    localPeak = ReadWithGainAndPeakWrapLocked(ref dstRef, readFrame, requestedFrames, gain);
                }

                _readFrame = (readFrame + requestedFrames) & _capacityMask;
                _bufferedFrames -= requestedFrames;
                ok = true;
            }
        }

        peak = localPeak;
        return ok;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float ReadWithGainAndPeakWrapLocked(
        ref float dstRef,
        int readFrame,
        int requestedFrames,
        float gain)
    {
        int channels = Channels;
        int firstChunk = CapacityFrames - readFrame;
        int firstSamples = firstChunk * channels;
        int remSamples = (requestedFrames - firstChunk) * channels;
        ref float bufferRef = ref MemoryMarshal.GetArrayDataReference(_buffer);
        ref float firstSrc = ref Unsafe.Add(ref bufferRef, readFrame * channels);
        ref float secondDst = ref Unsafe.Add(ref dstRef, firstSamples);

        float p0;
        float p1;
        if (gain == 1.0f)
        {
            p0 = BufferedOutputPipeline.CopyAndPeakSimd(ref firstSrc, ref dstRef, firstSamples);
            p1 = BufferedOutputPipeline.CopyAndPeakSimd(ref bufferRef, ref secondDst, remSamples);
        }
        else if (gain > 1.0f)
        {
            p0 = BufferedOutputPipeline.BoostAndPeakSimd(ref firstSrc, ref dstRef, firstSamples, gain);
            p1 = BufferedOutputPipeline.BoostAndPeakSimd(ref bufferRef, ref secondDst, remSamples, gain);
        }
        else
        {
            p0 = BufferedOutputPipeline.AttenuateAndPeakSimd(ref firstSrc, ref dstRef, firstSamples, gain);
            p1 = BufferedOutputPipeline.AttenuateAndPeakSimd(ref bufferRef, ref secondDst, remSamples, gain);
        }

        return p0 >= p1 ? p0 : p1;
    }

    /// <summary>
    /// Fast-path frame consumption when output is steadily muted (avoids copying samples just to zero them).
    /// Returns false on non-steady-state conditions so underrun/delay/fade transitions run identically.
    /// </summary>
    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryConsumeMutedSteady(int requestedFrames)
    {
        if (requestedFrames <= 0)
        {
            return true;
        }

        bool ok = false;
        lock (_sync)
        {
            if (_primed
                && Volatile.Read(ref _delayMs) == _appliedDelayMs
                && (_pendingSilenceFrames | _pendingSkipFrames | _fadeInRemaining) == 0
                && _bufferedFrames <= _maxAllowedBuffered
                && _bufferedFrames >= requestedFrames)
            {
                _readFrame = (_readFrame + requestedFrames) & _capacityMask;
                _bufferedFrames -= requestedFrames;
                ok = true;
            }
        }

        return ok;
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal int ReadStereoDeinterleavedExact(
        Span<float> dstLeft,
        Span<float> dstRight,
        Span<float> fallbackInterleaved,
        int requestedFrames)
    {
        if (requestedFrames <= 0)
        {
            return 0;
        }

        if (Channels != 2)
        {
            ThrowStereoRequired();
        }

        if ((uint)requestedFrames > (uint)dstLeft.Length || (uint)requestedFrames > (uint)dstRight.Length)
        {
            ThrowRequestedFramesOutOfRange();
        }

        ref float dstLRef = ref MemoryMarshal.GetReference(dstLeft);
        ref float dstRRef = ref MemoryMarshal.GetReference(dstRight);

        int read;
        lock (_sync)
        {
            if (_primed
                && Volatile.Read(ref _delayMs) == _appliedDelayMs
                && (_pendingSilenceFrames | _pendingSkipFrames | _fadeInRemaining) == 0
                && _bufferedFrames <= _maxAllowedBuffered
                && _bufferedFrames >= requestedFrames)
            {
                int readFrame = _readFrame;
                ref float bufferRef = ref MemoryMarshal.GetArrayDataReference(_buffer);
                if (requestedFrames <= CapacityFrames - readFrame)
                {
                    SimdSincResampler.DeinterleaveStereo(
                        ref Unsafe.Add(ref bufferRef, readFrame << 1),
                        ref dstLRef,
                        ref dstRRef,
                        requestedFrames);
                }
                else
                {
                    DeinterleaveStereoWrapLocked(ref bufferRef, readFrame, ref dstLRef, ref dstRRef, requestedFrames);
                }

                _readFrame = (readFrame + requestedFrames) & _capacityMask;
                _bufferedFrames -= requestedFrames;
                read = requestedFrames;
            }
            else
            {
                if ((ulong)(uint)requestedFrames * 2 > (ulong)(uint)fallbackInterleaved.Length)
                {
                    ThrowRequestedFramesOutOfRange();
                }

                ref float scratchRef = ref MemoryMarshal.GetReference(fallbackInterleaved);
                read = ReadFramesSlowLocked(fallbackInterleaved, ref scratchRef, requestedFrames);
                SimdSincResampler.DeinterleaveStereo(ref scratchRef, ref dstLRef, ref dstRRef, requestedFrames);
            }
        }

        return read;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DeinterleaveStereoWrapLocked(
        ref float bufferRef,
        int readFrame,
        ref float dstLRef,
        ref float dstRRef,
        int requestedFrames)
    {
        int firstChunk = CapacityFrames - readFrame;
        SimdSincResampler.DeinterleaveStereo(
            ref Unsafe.Add(ref bufferRef, readFrame << 1),
            ref dstLRef,
            ref dstRRef,
            firstChunk);
        SimdSincResampler.DeinterleaveStereo(
            ref bufferRef,
            ref Unsafe.Add(ref dstLRef, firstChunk),
            ref Unsafe.Add(ref dstRRef, firstChunk),
            requestedFrames - firstChunk);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private int ReadFramesSlowLocked(Span<float> destination, ref float dstRef, int requestedFrames)
    {
        if (!_primed || _bufferedFrames == 0)
        {
            destination[..(requestedFrames * Channels)].Clear();
            if (_primed)
            {
                _primed = false;
                _underrunCount++;
            }

            return 0;
        }

        int delayMs = Volatile.Read(ref _delayMs);
        if (delayMs != _appliedDelayMs)
        {
            ApplyLiveDelayDeltaLocked(delayMs);
        }

        ApplyClockDriftGuardLocked();

        int writtenFrames = 0;

        if (_pendingSilenceFrames > 0)
        {
            int silenceNow = Math.Min(_pendingSilenceFrames, requestedFrames);
            destination[..(silenceNow * Channels)].Clear();
            _pendingSilenceFrames -= silenceNow;
            writtenFrames += silenceNow;
            _fadeInRemaining = FadeFrames;

            if (writtenFrames == requestedFrames)
            {
                return 0;
            }
        }

        int crossfadeFrames = 0;
        if (_pendingSkipFrames > 0 && _bufferedFrames > 0)
        {
            int remainingDemand = requestedFrames - writtenFrames;
            int maxSkippable = Math.Max(0, _bufferedFrames - remainingDemand);
            int skipNow = Math.Min(_pendingSkipFrames, maxSkippable);

            if (skipNow > 0)
            {
                crossfadeFrames = Math.Min(FadeFrames, Math.Min(skipNow, remainingDemand));
                if (crossfadeFrames > 0)
                {
                    PeekSamplesLocked(ref MemoryMarshal.GetArrayDataReference(_fadeScratch), crossfadeFrames);
                }

                AdvanceReadLocked(skipNow);
                _pendingSkipFrames -= skipNow;
            }
        }

        int framesRemaining = requestedFrames - writtenFrames;
        int framesToRead = Math.Min(framesRemaining, _bufferedFrames);
        int dstSampleOffset = writtenFrames * Channels;

        if (framesToRead > 0)
        {
            int readSamples = framesToRead * Channels;
            ReadSamplesLocked(ref Unsafe.Add(ref dstRef, dstSampleOffset), framesToRead);

            if (crossfadeFrames > 0)
            {
                int cf = Math.Min(crossfadeFrames, framesToRead);
                ApplyCrossfade(_fadeScratch, destination.Slice(dstSampleOffset, readSamples), cf, Channels);
            }
            else if (_fadeInRemaining > 0)
            {
                ApplyFadeIn(destination.Slice(dstSampleOffset, readSamples), framesToRead, Channels, ref _fadeInRemaining);
            }

            writtenFrames += framesToRead;
        }

        if (writtenFrames < requestedFrames)
        {
            int missingFrames = requestedFrames - writtenFrames;
            destination.Slice(writtenFrames * Channels, missingFrames * Channels).Clear();
            _primed = false;
            _pendingSilenceFrames = 0;
            _pendingSkipFrames = 0;
            _underrunCount++;
        }

        return framesToRead;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SamplesToFrames(int samples) =>
        _channelShift >= 0 ? (samples >> _channelShift) : (samples / Channels);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FramesToSamples(int frames) =>
        _channelShift >= 0 ? (frames << _channelShift) : (frames * Channels);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ApplyLiveDelayDeltaLocked(int delayMs)
    {
        _appliedDelayMs = delayMs;
        int newTarget = ComputeTargetFrames(delayMs);
        int delta = newTarget - _appliedTargetFrames;
        if (delta == 0)
        {
            return;
        }

        _appliedTargetFrames = newTarget;
        _maxAllowedBuffered = Math.Min(CapacityFrames - 1, newTarget + _driftGuardFrames);

        if (delta > 0)
        {
            if (_pendingSkipFrames >= delta)
            {
                _pendingSkipFrames -= delta;
            }
            else
            {
                _pendingSilenceFrames += delta - _pendingSkipFrames;
                _pendingSkipFrames = 0;
            }
        }
        else
        {
            int reduce = -delta;
            if (_pendingSilenceFrames >= reduce)
            {
                _pendingSilenceFrames -= reduce;
            }
            else
            {
                _pendingSkipFrames += reduce - _pendingSilenceFrames;
                _pendingSilenceFrames = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ApplyClockDriftGuardLocked()
    {
        if (_pendingSilenceFrames > 0)
        {
            return;
        }

        int effectiveBuffered = _bufferedFrames - _pendingSkipFrames;
        if (effectiveBuffered > _maxAllowedBuffered)
        {
            int trimTarget = _appliedTargetFrames + (_driftGuardFrames >> 2);
            _pendingSkipFrames += Math.Max(0, effectiveBuffered - trimTarget);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ComputeTargetFrames(int delayMs) =>
        _baseJitterFrames + MsToFrames(delayMs, SampleRate);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MsToFrames(int ms, int sampleRate) =>
        (int)((long)ms * sampleRate / 1000L);

    private static int MsToFramesChecked(int ms, int sampleRate)
    {
        long frames = checked((long)ms * sampleRate) / 1000L;
        if (frames < 0 || frames > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        return (int)frames;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSilenceLocked(int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        int firstChunk = Math.Min(frameCount, CapacityFrames - _writeFrame);
        _buffer.AsSpan(FramesToSamples(_writeFrame), FramesToSamples(firstChunk)).Clear();

        int remaining = frameCount - firstChunk;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, FramesToSamples(remaining)).Clear();
        }

        _writeFrame = (_writeFrame + frameCount) & _capacityMask;
        _bufferedFrames += frameCount;
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteSamplesLocked(ref float sourceRef, int frameCount)
    {
        int writeFrame = _writeFrame;
        if (frameCount <= CapacityFrames - writeFrame)
        {
            ref float bufferRef = ref MemoryMarshal.GetArrayDataReference(_buffer);
            AudioFormatNormalizer.CopyFloatsNonOverlapping(
                ref sourceRef,
                ref Unsafe.Add(ref bufferRef, FramesToSamples(writeFrame)),
                FramesToSamples(frameCount));
        }
        else
        {
            WriteSamplesWrapLocked(ref sourceRef, writeFrame, frameCount);
        }

        _writeFrame = (writeFrame + frameCount) & _capacityMask;
        _bufferedFrames += frameCount;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteSamplesWrapLocked(ref float sourceRef, int writeFrame, int frameCount)
    {
        int channels = Channels;
        int firstChunk = CapacityFrames - writeFrame;
        int firstSamples = firstChunk * channels;
        int remSamples = (frameCount - firstChunk) * channels;
        ref float bufferRef = ref MemoryMarshal.GetArrayDataReference(_buffer);

        AudioFormatNormalizer.CopyFloatsNonOverlapping(
            ref sourceRef,
            ref Unsafe.Add(ref bufferRef, writeFrame * channels),
            firstSamples);
        AudioFormatNormalizer.CopyFloatsNonOverlapping(
            ref Unsafe.Add(ref sourceRef, firstSamples),
            ref bufferRef,
            remSamples);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PeekSamplesLocked(ref float destRef, int frameCount)
    {
        int readFrame = _readFrame;
        if (frameCount <= CapacityFrames - readFrame)
        {
            ref float bufferRef = ref MemoryMarshal.GetArrayDataReference(_buffer);
            AudioFormatNormalizer.CopyFloatsNonOverlapping(
                ref Unsafe.Add(ref bufferRef, FramesToSamples(readFrame)),
                ref destRef,
                FramesToSamples(frameCount));
        }
        else
        {
            PeekSamplesWrapLocked(ref destRef, readFrame, frameCount);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PeekSamplesWrapLocked(ref float destRef, int readFrame, int frameCount)
    {
        int channels = Channels;
        int firstChunk = CapacityFrames - readFrame;
        int firstSamples = firstChunk * channels;
        int remSamples = (frameCount - firstChunk) * channels;
        ref float bufferRef = ref MemoryMarshal.GetArrayDataReference(_buffer);

        AudioFormatNormalizer.CopyFloatsNonOverlapping(
            ref Unsafe.Add(ref bufferRef, readFrame * channels),
            ref destRef,
            firstSamples);
        AudioFormatNormalizer.CopyFloatsNonOverlapping(
            ref bufferRef,
            ref Unsafe.Add(ref destRef, firstSamples),
            remSamples);
    }

    [RealtimeAudio]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReadSamplesLocked(ref float destRef, int frameCount)
    {
        PeekSamplesLocked(ref destRef, frameCount);
        AdvanceReadLocked(frameCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AdvanceReadLocked(int frameCount)
    {
        _readFrame = (_readFrame + frameCount) & _capacityMask;
        _bufferedFrames -= frameCount;
    }

    private static float[] BuildFadeTable()
    {
        var table = new float[FadeFrames];
        float inv = 1.0f / FadeFrames;
        for (int i = 0; i < FadeFrames; i++)
        {
            table[i] = (i + 1) * inv;
        }

        return table;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyCrossfade(
        ReadOnlySpan<float> oldSamples,
        Span<float> newSamples,
        int frames,
        int channels)
    {
        float inv = 1.0f / frames;
        for (int f = 0; f < frames; f++)
        {
            float t = (f + 1) * inv;
            float invT = 1.0f - t;
            int offset = f * channels;
            for (int ch = 0; ch < channels; ch++)
            {
                int idx = offset + ch;
                newSamples[idx] = (oldSamples[idx] * invT) + (newSamples[idx] * t);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyFadeIn(
        Span<float> samples,
        int frames,
        int channels,
        ref int fadeRemaining)
    {
        int count = Math.Min(frames, fadeRemaining);
        int startStep = FadeFrames - fadeRemaining;
        ReadOnlySpan<float> table = FadeInTable;

        for (int f = 0; f < count; f++)
        {
            float gain = table[startStep + f];
            int offset = f * channels;
            for (int ch = 0; ch < channels; ch++)
            {
                samples[offset + ch] *= gain;
            }
        }

        fadeRemaining -= count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFrameCountOutOfRange() =>
        throw new ArgumentOutOfRangeException("frameCount");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowRequestedFramesOutOfRange() =>
        throw new ArgumentOutOfRangeException("requestedFrames");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStereoRequired() =>
        throw new InvalidOperationException("Direct stereo deinterleave requires a 2-channel ring buffer.");
}
