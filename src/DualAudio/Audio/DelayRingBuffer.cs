namespace DualAudio.Audio;

/// <summary>
/// Thread-safe, zero-allocation circular float buffer with a configurable manual sync delay
/// (0–300 ms), click-free delay adjustment, pause/resume re-priming, and clock drift protection.
/// </summary>
public sealed class DelayRingBuffer
{
    public const int MinDelayMs = 0;
    public const int MaxDelayMs = 300;
    public const int DefaultBaseJitterBufferMs = 25;

    private const int DriftGuardExtraMs = 140;
    private const int FadeFrames = 32;

    private readonly Lock _sync = new();
    private readonly float[] _buffer;
    private readonly float[] _fadeScratch;
    private readonly int _baseJitterFrames;
    private readonly int _driftGuardFrames;

    private int _delayMs;
    private int _readFrame;
    private int _writeFrame;
    private int _bufferedFrames;
    private bool _primed;
    private int _appliedTargetFrames;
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
        _delayMs = Math.Clamp(initialDelayMs, MinDelayMs, MaxDelayMs);
        _baseJitterFrames = MsToFrames(baseJitterBufferMs, sampleRate);
        _driftGuardFrames = MsToFrames(DriftGuardExtraMs, sampleRate);

        int capacityMs = baseJitterBufferMs + MaxDelayMs + 500;
        CapacityFrames = Math.Max(1024, MsToFrames(capacityMs, sampleRate));

        _buffer = new float[CapacityFrames * Channels];
        _fadeScratch = new float[FadeFrames * Channels];
        _appliedTargetFrames = ComputeTargetFrames(_delayMs);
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
            using (_sync.EnterScope())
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
        using (_sync.EnterScope())
        {
            _readFrame = 0;
            _writeFrame = 0;
            _bufferedFrames = 0;
            _primed = false;
            _appliedTargetFrames = ComputeTargetFrames(Volatile.Read(ref _delayMs));
            _pendingSilenceFrames = 0;
            _pendingSkipFrames = 0;
            _fadeInRemaining = 0;
        }
    }

    /// <summary>
    /// Appends interleaved float frames from the producer (WASAPI loopback capture thread).
    /// Performs zero heap allocations.
    /// </summary>
    public void WriteFrames(ReadOnlySpan<float> interleavedSamples)
    {
        int frameCount = interleavedSamples.Length / Channels;
        if (frameCount <= 0)
        {
            return;
        }

        using (_sync.EnterScope())
        {
            int targetFrames = ComputeTargetFrames(Volatile.Read(ref _delayMs));

            if (!_primed)
            {
                _readFrame = 0;
                _writeFrame = 0;
                _bufferedFrames = 0;
                _appliedTargetFrames = targetFrames;
                _pendingSilenceFrames = 0;
                _pendingSkipFrames = 0;
                _fadeInRemaining = FadeFrames;

                int silenceToPrime = Math.Min(targetFrames, Math.Max(0, CapacityFrames - frameCount));
                WriteSilenceLocked(silenceToPrime);
                _primed = true;
            }

            // If a single capture chunk exceeds capacity, keep only the most recent frames.
            int startSampleOffset = 0;
            if (frameCount > CapacityFrames)
            {
                int excess = frameCount - CapacityFrames;
                startSampleOffset = excess * Channels;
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

            ReadOnlySpan<float> toWrite = interleavedSamples.Slice(startSampleOffset, frameCount * Channels);
            WriteSamplesLocked(toWrite, frameCount);
        }
    }

    /// <summary>
    /// Reads interleaved float frames into <paramref name="destination"/> for the consumer
    /// (WASAPI render thread). Always fills the entire destination buffer (using silence on
    /// underrun or delay expansion) and performs zero heap allocations.
    /// Returns the number of real (non-underrun) frames read.
    /// </summary>
    public int ReadFrames(Span<float> destination)
    {
        int requestedFrames = destination.Length / Channels;
        if (requestedFrames <= 0)
        {
            return 0;
        }

        int totalSamples = requestedFrames * Channels;

        using (_sync.EnterScope())
        {
            if (!_primed || _bufferedFrames == 0)
            {
                destination[..totalSamples].Clear();
                if (_primed)
                {
                    _primed = false;
                    _underrunCount++;
                }

                return 0;
            }

            ApplyLiveDelayDeltaLocked();
            ApplyClockDriftGuardLocked();

            int writtenFrames = 0;

            // 1. If the user increased delay, emit the requested silence frames first so the stream shifts later.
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

            // 2. If the user decreased delay (or clock drift guard triggered), skip excess frames with micro-crossfade.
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
                        PeekSamplesLocked(_fadeScratch.AsSpan(0, crossfadeFrames * Channels), crossfadeFrames);
                    }

                    AdvanceReadLocked(skipNow);
                    _pendingSkipFrames -= skipNow;
                }
            }

            // 3. Copy available frames into destination.
            int framesRemaining = requestedFrames - writtenFrames;
            int framesToRead = Math.Min(framesRemaining, _bufferedFrames);
            int dstSampleOffset = writtenFrames * Channels;

            if (framesToRead > 0)
            {
                Span<float> readSlice = destination.Slice(dstSampleOffset, framesToRead * Channels);
                ReadSamplesLocked(readSlice, framesToRead);

                if (crossfadeFrames > 0)
                {
                    int cf = Math.Min(crossfadeFrames, framesToRead);
                    ApplyCrossfade(_fadeScratch, readSlice, cf, Channels);
                }
                else if (_fadeInRemaining > 0)
                {
                    ApplyFadeIn(readSlice, framesToRead, Channels, ref _fadeInRemaining);
                }

                writtenFrames += framesToRead;
            }

            // 4. Pad any tail underrun with silence and re-arm priming so next active audio preserves sync delay.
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
    }

    private void ApplyLiveDelayDeltaLocked()
    {
        int newTarget = ComputeTargetFrames(Volatile.Read(ref _delayMs));
        int delta = newTarget - _appliedTargetFrames;
        if (delta == 0)
        {
            return;
        }

        _appliedTargetFrames = newTarget;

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

    private void ApplyClockDriftGuardLocked()
    {
        if (_pendingSilenceFrames > 0)
        {
            return;
        }

        int maxAllowed = Math.Min(CapacityFrames - 1, _appliedTargetFrames + _driftGuardFrames);
        int effectiveBuffered = _bufferedFrames - _pendingSkipFrames;
        if (effectiveBuffered > maxAllowed)
        {
            int trimTarget = _appliedTargetFrames + (_driftGuardFrames / 4);
            _pendingSkipFrames += Math.Max(0, effectiveBuffered - trimTarget);
        }
    }

    private int ComputeTargetFrames(int delayMs) =>
        _baseJitterFrames + MsToFrames(delayMs, SampleRate);

    private static int MsToFrames(int ms, int sampleRate) =>
        (int)((long)ms * sampleRate / 1000L);

    private void WriteSilenceLocked(int frameCount)
    {
        if (frameCount <= 0)
        {
            return;
        }

        int firstChunk = Math.Min(frameCount, CapacityFrames - _writeFrame);
        _buffer.AsSpan(_writeFrame * Channels, firstChunk * Channels).Clear();

        int remaining = frameCount - firstChunk;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining * Channels).Clear();
        }

        _writeFrame = (_writeFrame + frameCount) % CapacityFrames;
        _bufferedFrames += frameCount;
    }

    private void WriteSamplesLocked(ReadOnlySpan<float> source, int frameCount)
    {
        int firstChunk = Math.Min(frameCount, CapacityFrames - _writeFrame);
        int firstSamples = firstChunk * Channels;
        source[..firstSamples].CopyTo(_buffer.AsSpan(_writeFrame * Channels, firstSamples));

        int remaining = frameCount - firstChunk;
        if (remaining > 0)
        {
            int remSamples = remaining * Channels;
            source.Slice(firstSamples, remSamples).CopyTo(_buffer.AsSpan(0, remSamples));
        }

        _writeFrame = (_writeFrame + frameCount) % CapacityFrames;
        _bufferedFrames += frameCount;
    }

    private void PeekSamplesLocked(Span<float> destination, int frameCount)
    {
        int firstChunk = Math.Min(frameCount, CapacityFrames - _readFrame);
        int firstSamples = firstChunk * Channels;
        _buffer.AsSpan(_readFrame * Channels, firstSamples).CopyTo(destination[..firstSamples]);

        int remaining = frameCount - firstChunk;
        if (remaining > 0)
        {
            int remSamples = remaining * Channels;
            _buffer.AsSpan(0, remSamples).CopyTo(destination.Slice(firstSamples, remSamples));
        }
    }

    private void ReadSamplesLocked(Span<float> destination, int frameCount)
    {
        PeekSamplesLocked(destination, frameCount);
        AdvanceReadLocked(frameCount);
    }

    private void AdvanceReadLocked(int frameCount)
    {
        _readFrame = (_readFrame + frameCount) % CapacityFrames;
        _bufferedFrames -= frameCount;
    }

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

    private static void ApplyFadeIn(
        Span<float> samples,
        int frames,
        int channels,
        ref int fadeRemaining)
    {
        int count = Math.Min(frames, fadeRemaining);
        int startStep = FadeFrames - fadeRemaining;
        float inv = 1.0f / FadeFrames;

        for (int f = 0; f < count; f++)
        {
            float gain = (startStep + f + 1) * inv;
            int offset = f * channels;
            for (int ch = 0; ch < channels; ch++)
            {
                samples[offset + ch] *= gain;
            }
        }

        fadeRemaining -= count;
    }
}
