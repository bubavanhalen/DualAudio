using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace DualAudio.Audio;

/// <summary>
/// Independent audio output pipeline combining channel normalization, configurable delay ring buffer
/// (0–300 ms), sample-rate resampling (e.g. 48 kHz to 44.1 kHz), click-free software gain (0.0–1.5),
/// and mute. Implements zero-copy <see cref="IWaveProvider"/> directly for <see cref="WasapiPlayer"/>.
/// </summary>
public sealed class BufferedOutputPipeline : IWaveProvider, IDisposable
{
    public const float MinGain = 0.0f;
    public const float MaxGain = 1.5f;
    public const float DefaultGain = 1.0f;

    private readonly DelayRingBuffer _ringBuffer;
    private readonly WdlResampler? _resampler;
    private readonly int _sourceChannels;
    private readonly int _outputChannels;
    private readonly float _gainStepPerFrame;

    // Reusable producer-side scratch buffer for channel remapping (grown only on unexpected burst).
    private float[] _channelScratch;

    private float _targetGain;
    private float _currentGain;
    private bool _isMuted;
    private bool _disposed;

    // Optional owned WASAPI playback resources attached by AudioRouter on Windows.
    private WasapiPlayer? _player;
    private MMDevice? _device;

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

        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(outputSampleRate, outputChannels);
        _ringBuffer = new DelayRingBuffer(sourceSampleRate, outputChannels, initialDelayMs, baseJitterBufferMs);

        _targetGain = Math.Clamp(initialGain, MinGain, MaxGain);
        _isMuted = isMuted;
        _currentGain = isMuted ? 0.0f : _targetGain;

        // Smooth gain ramp (~5 ms for a full 1.0 change) to prevent zipper noise and clicks.
        float rampFrames = MathF.Max(1.0f, outputSampleRate * 0.005f);
        _gainStepPerFrame = 1.0f / rampFrames;

        // Pre-allocate scratch buffer for up to 200 ms of source audio to avoid callback allocations.
        int initialScratchFrames = Math.Max(2048, sourceSampleRate / 5);
        _channelScratch = sourceChannels == outputChannels
            ? []
            : new float[initialScratchFrames * outputChannels];

        if (sourceSampleRate != outputSampleRate)
        {
            _resampler = new WdlResampler();
            _resampler.SetMode(interp: true, filtercnt: 2, sinc: true, sinc_size: 16, sinc_interpsize: 32);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(wantInputDriven: false);
            _resampler.SetRates(sourceSampleRate, outputSampleRate);

            // Pre-warm internal WdlResampler scratch buffer so steady-state audio callbacks never allocate.
            int warmupFrames = Math.Max(2048, outputSampleRate / 5);
            _ = _resampler.ResamplePrepare(warmupFrames, outputChannels, out _);
            _resampler.Reset();
        }
    }

    public WaveFormat WaveFormat { get; }

    public int SourceSampleRate { get; }

    public int OutputSampleRate { get; }

    public int OutputChannels => _outputChannels;

    /// <summary>
    /// Software gain multiplier clamped to [0.0, 1.5]. Safe to update from the UI thread.
    /// </summary>
    public float Gain
    {
        get => Volatile.Read(ref _targetGain);
        set => Volatile.Write(ref _targetGain, Math.Clamp(value, MinGain, MaxGain));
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
    /// Attaches the owning Windows <see cref="MMDevice"/> and <see cref="WasapiPlayer"/>
    /// so <see cref="Dispose"/> deterministically stops playback and releases COM objects.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal void AttachPlayback(MMDevice device, WasapiPlayer player)
    {
        _device = device;
        _player = player;
    }

    /// <summary>
    /// Feeds normalized 32-bit float samples captured from the loopback source into this pipeline.
    /// Called on the WASAPI capture thread; zero heap allocations in steady state.
    /// </summary>
    public void WriteSourceSamples(ReadOnlySpan<float> sourceSamples, int frameCount)
    {
        if (frameCount <= 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        if (_sourceChannels == _outputChannels)
        {
            _ringBuffer.WriteFrames(sourceSamples[..(frameCount * _sourceChannels)]);
            return;
        }

        int requiredSamples = frameCount * _outputChannels;
        if (_channelScratch.Length < requiredSamples)
        {
            _channelScratch = new float[requiredSamples];
        }

        Span<float> remapped = _channelScratch.AsSpan(0, requiredSamples);
        AudioFormatNormalizer.RemapChannels(sourceSamples, _sourceChannels, remapped, _outputChannels, frameCount);
        _ringBuffer.WriteFrames(remapped);
    }

    /// <summary>
    /// Resets the ring buffer and resampler state (e.g. after device recovery).
    /// </summary>
    public void Reset()
    {
        _ringBuffer.Reset();
        _resampler?.Reset();
    }

    /// <summary>
    /// Fills WASAPI's native render buffer directly without heap allocations.
    /// Always returns the full requested frame byte count so shared-mode playback remains live.
    /// </summary>
    public int Read(Span<byte> buffer)
    {
        int bytesPerFrame = _outputChannels * sizeof(float);
        int requestedFrames = buffer.Length / bytesPerFrame;
        if (requestedFrames <= 0)
        {
            return 0;
        }

        int totalSamples = requestedFrames * _outputChannels;
        Span<float> outputSamples = MemoryMarshal.Cast<byte, float>(buffer[..(requestedFrames * bytesPerFrame)]);

        if (_resampler == null)
        {
            _ringBuffer.ReadFrames(outputSamples);
        }
        else
        {
            int neededInputFrames = _resampler.ResamplePrepare(requestedFrames, _outputChannels, out Span<float> inBuffer);
            if (neededInputFrames > 0)
            {
                Span<float> inputSlice = inBuffer[..(neededInputFrames * _outputChannels)];
                _ringBuffer.ReadFrames(inputSlice);
            }

            int producedFrames = _resampler.ResampleOut(
                outputSamples,
                neededInputFrames,
                requestedFrames,
                _outputChannels);

            if (producedFrames < requestedFrames)
            {
                outputSamples[(producedFrames * _outputChannels)..].Clear();
            }
        }

        ApplyGainAndMute(outputSamples, requestedFrames);
        return totalSamples * sizeof(float);
    }

    private void ApplyGainAndMute(Span<float> samples, int frameCount)
    {
        float desiredGain = Volatile.Read(ref _isMuted) ? 0.0f : Volatile.Read(ref _targetGain);
        float current = _currentGain;

        // Fast path when steady and silent.
        if (current == 0.0f && desiredGain == 0.0f)
        {
            samples.Clear();
            return;
        }

        // Fast path when steady at unity gain (1.0).
        if (current == 1.0f && desiredGain == 1.0f)
        {
            return;
        }

        // Fast path when steady at non-unity gain.
        if (MathF.Abs(current - desiredGain) < 1e-6f)
        {
            current = desiredGain;
            _currentGain = current;

            if (current > 1.0f)
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = Math.Clamp(samples[i] * current, -1.0f, 1.0f);
                }
            }
            else
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] *= current;
                }
            }

            return;
        }

        // Smooth per-frame gain ramp to prevent clicks on mute/unmute or slider movement.
        float step = _gainStepPerFrame;
        int channels = _outputChannels;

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
            if (current > 1.0f)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    int idx = offset + ch;
                    samples[idx] = Math.Clamp(samples[idx] * current, -1.0f, 1.0f);
                }
            }
            else
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    samples[offset + ch] *= current;
                }
            }
        }

        _currentGain = current;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            DisposeWindowsResources();
        }
    }

    [SupportedOSPlatform("windows")]
    private void DisposeWindowsResources()
    {
        WasapiPlayer? player = Interlocked.Exchange(ref _player, null);
        MMDevice? device = Interlocked.Exchange(ref _device, null);

        try
        {
            player?.Stop();
        }
        catch
        {
            // Device may already be invalidated/disconnected during teardown.
        }

        try
        {
            player?.Dispose();
        }
        catch
        {
            // Ignore teardown errors on invalidated audio endpoints.
        }

        try
        {
            device?.Dispose();
        }
        catch
        {
            // Ignore teardown errors on invalidated audio endpoints.
        }
    }
}
