using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualAudio.Audio;

/// <summary>
/// Routes Windows WASAPI loopback audio from a chosen render endpoint simultaneously into
/// two independent <see cref="BufferedOutputPipeline"/> outputs (Output A and Output B)
/// with zero steady-state allocations on audio callbacks, disconnect resilience, and clean COM disposal.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AudioRouter : IAudioRouter
{
    private const int LoopbackBufferMs = 20;
    private const int PlaybackLatencyMs = 30;

    private readonly Lock _sync = new();

    private MMDevice? _sourceDevice;
    private WasapiRecorder? _recorder;
    private WaveFormat? _sourceFormat;
    private AudioDecoderPlan _sourceDecoderPlan;

    // Reusable float scratch buffer owned exclusively by the capture callback thread.
    private float[] _captureFloatScratch = [];

    // Cached status strings built once per session so live mute/state updates allocate 0 bytes.
    private string _cachedRunningText = "Running";
    private string _cachedOutputADisconnectedText = "Running (Output A disconnected)";
    private string _cachedOutputBDisconnectedText = "Running (Output B disconnected)";

    private readonly OutputSlot _slotA = new("Output A");
    private readonly OutputSlot _slotB = new("Output B");

    private bool _isRunning;
    private bool _disposed;
    private long _sessionId;
    private float _sourcePeak;

    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;

    public RouterStatusSnapshot Status
    {
        get
        {
            using (_sync.EnterScope())
            {
                return _status;
            }
        }
    }

    public event Action<RouterStatusSnapshot>? StatusChanged;

    public bool Start(string sourceDeviceId, OutputChannelSettings outputA, OutputChannelSettings outputB)
    {
        if (string.IsNullOrWhiteSpace(sourceDeviceId))
        {
            PublishStoppedError("Select a source loopback device before starting.");
            return false;
        }

        bool hasA = !string.IsNullOrWhiteSpace(outputA.DeviceId);
        bool hasB = !string.IsNullOrWhiteSpace(outputB.DeviceId);
        if (!hasA && !hasB)
        {
            PublishStoppedError("Select at least one output device (Output A or Output B).");
            return false;
        }

        if (hasA && string.Equals(sourceDeviceId, outputA.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            PublishStoppedError("Source device cannot match Output A — routing loopback back to itself causes audio feedback.");
            return false;
        }

        if (hasB && string.Equals(sourceDeviceId, outputB.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            PublishStoppedError("Source device cannot match Output B — routing loopback back to itself causes audio feedback.");
            return false;
        }

        RouterStatusSnapshot snapshot;

        using (_sync.EnterScope())
        {
            if (_disposed)
            {
                return false;
            }

            StopCoreLocked();
            long session = ++_sessionId;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                _sourceDevice = GetActiveDevice(enumerator, sourceDeviceId, "Source device");

                // Shared-mode WASAPI loopback uses polling sync for reliability across all Windows drivers,
                // and WithHiddenFromVolumeMixer (NAudio 3.5) prevents cluttering Windows Volume Mixer.
                _recorder = new WasapiRecorderBuilder()
                    .WithDevice(_sourceDevice)
                    .WithLoopbackCapture()
                    .WithPollingSync()
                    .WithBufferLength(LoopbackBufferMs)
                    .WithMmcssThreadPriority("Pro Audio")
                    .WithHiddenFromVolumeMixer()
                    .Build();

                _sourceFormat = _recorder.WaveFormat;
                _sourceDecoderPlan = WindowsWaveFormatAdapter.CreateDecoderPlan(_sourceFormat);
                CacheSessionStatusStringsLocked(_sourceFormat.SampleRate);

                int initialScratchSamples = Math.Max(4096, (_sourceFormat.SampleRate / 5) * _sourceFormat.Channels);
                if (_captureFloatScratch.Length < initialScratchSamples)
                {
                    _captureFloatScratch = new float[initialScratchSamples];
                }

                _slotA.Configure(outputA);
                _slotB.Configure(outputB);

                string? initWarning = null;
                TryStartSlotLocked(enumerator, _slotA, _sourceFormat, session, ref initWarning);
                TryStartSlotLocked(enumerator, _slotB, _sourceFormat, session, ref initWarning);

                bool anyActive = _slotA.Pipeline != null || _slotB.Pipeline != null;
                if (!anyActive)
                {
                    StopCoreLocked();
                    snapshot = BuildErrorSnapshot(initWarning ?? "Failed to initialize output audio devices.");
                    _status = snapshot;
                    goto Publish;
                }

                _recorder.DataAvailable += OnCaptureDataAvailable;
                _recorder.RecordingStopped += (sender, args) => OnCaptureStopped(session, args);
                _recorder.StartRecording();

                _isRunning = true;
                snapshot = BuildRunningSnapshotLocked(initWarning);
                _status = snapshot;
            }
            catch (Exception ex)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot(FormatFriendlyAudioError("Could not start audio routing", ex));
                _status = snapshot;
                goto Publish;
            }
        }

    Publish:
        StatusChanged?.Invoke(snapshot);
        return snapshot.IsRunning;
    }

    public void Stop()
    {
        RouterStatusSnapshot snapshot;

        using (_sync.EnterScope())
        {
            StopCoreLocked();
            snapshot = RouterStatusSnapshot.Stopped;
            _status = snapshot;
        }

        StatusChanged?.Invoke(snapshot);
    }

    public void UpdateOutputA(float gain, int delayMs, bool isMuted) =>
        UpdateSlot(_slotA, gain, delayMs, isMuted);

    public void UpdateOutputB(float gain, int delayMs, bool isMuted) =>
        UpdateSlot(_slotB, gain, delayMs, isMuted);

    public void NotifyDevicesChanged()
    {
        bool shouldPublish = false;
        RouterStatusSnapshot updated = default;

        using (_sync.EnterScope())
        {
            if (_disposed || !_isRunning || _sourceFormat == null)
            {
                return;
            }

            bool slotANeedsRecovery = _slotA.NeedsReconnect;
            bool slotBNeedsRecovery = _slotB.NeedsReconnect;
            if (!slotANeedsRecovery && !slotBNeedsRecovery)
            {
                return;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                string? warning = null;
                bool recovered = false;

                if (slotANeedsRecovery && TryStartSlotLocked(enumerator, _slotA, _sourceFormat, _sessionId, ref warning))
                {
                    recovered = true;
                }

                if (slotBNeedsRecovery && TryStartSlotLocked(enumerator, _slotB, _sourceFormat, _sessionId, ref warning))
                {
                    recovered = true;
                }

                if (recovered)
                {
                    updated = BuildRunningSnapshotLocked(warning);
                    _status = updated;
                    shouldPublish = true;
                }
            }
            catch
            {
                // Device is still unavailable; keep waiting quietly until the next Windows endpoint notification.
            }
        }

        if (shouldPublish)
        {
            StatusChanged?.Invoke(updated);
        }
    }

    public AudioLevels ReadLevels()
    {
        if (!Volatile.Read(ref _isRunning))
        {
            return AudioLevels.Zero;
        }

        float src = Volatile.Read(ref _sourcePeak);
        BufferedOutputPipeline? pipeA = Volatile.Read(ref _slotA.LivePipeline);
        BufferedOutputPipeline? pipeB = Volatile.Read(ref _slotB.LivePipeline);
        return new AudioLevels(
            SourcePeak: src,
            OutputAPeak: pipeA?.PeakLevel ?? 0.0f,
            OutputBPeak: pipeB?.PeakLevel ?? 0.0f);
    }

    private void UpdateSlot(OutputSlot slot, float gain, int delayMs, bool isMuted)
    {
        // Zero-allocation, lock-free fast path for live gain and delay slider updates.
        bool muteChanged = slot.UpdateSettingsLockFree(gain, delayMs, isMuted);
        if (!muteChanged)
        {
            return;
        }

        bool shouldPublish = false;
        RouterStatusSnapshot updated = default;

        using (_sync.EnterScope())
        {
            if (_isRunning)
            {
                updated = BuildRunningSnapshotLocked(_status.ErrorMessage);
                _status = updated;
                shouldPublish = true;
            }
        }

        if (shouldPublish)
        {
            StatusChanged?.Invoke(updated);
        }
    }

    private void OnCaptureDataAvailable(
        ReadOnlySpan<byte> buffer,
        AudioClientBufferFlags flags,
        long devicePosition,
        long qpcPosition)
    {
        WaveFormat? format = _sourceFormat;
        if (format == null || buffer.IsEmpty)
        {
            return;
        }

        int blockAlign = format.BlockAlign;
        int channels = format.Channels;
        if (blockAlign <= 0 || channels <= 0)
        {
            return;
        }

        int frameCount = buffer.Length / blockAlign;
        if (frameCount <= 0)
        {
            return;
        }

        long sampleCount64 = (long)frameCount * channels;
        if (sampleCount64 <= 0 || sampleCount64 > Array.MaxLength)
        {
            return;
        }

        int sampleCount = (int)sampleCount64;
        if (_captureFloatScratch.Length < sampleCount)
        {
            _captureFloatScratch = new float[sampleCount];
        }

        Span<float> floatSpan = _captureFloatScratch.AsSpan(0, sampleCount);

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            floatSpan.Clear();
        }
        else
        {
            frameCount = AudioFormatNormalizer.ConvertToFloat32(buffer, in _sourceDecoderPlan, floatSpan);
            if (frameCount <= 0)
            {
                return;
            }
        }

        BufferedOutputPipeline? pipelineA = Volatile.Read(ref _slotA.LivePipeline);
        BufferedOutputPipeline? pipelineB = Volatile.Read(ref _slotB.LivePipeline);

        ReadOnlySpan<float> readySamples = floatSpan[..(frameCount * channels)];
        Volatile.Write(
            ref _sourcePeak,
            (flags & AudioClientBufferFlags.Silent) != 0
                ? 0.0f
                : BufferedOutputPipeline.ComputePeakNormalized(readySamples));
        pipelineA?.WriteSourceSamples(readySamples, frameCount);
        pipelineB?.WriteSourceSamples(readySamples, frameCount);
    }

    private void OnCaptureStopped(long session, StoppedEventArgs args)
    {
        if (args.Exception == null)
        {
            return;
        }

        _ = Task.Run(() => HandleCaptureFault(session, args.Exception));
    }

    private void HandleCaptureFault(long session, Exception exception)
    {
        bool shouldPublish = false;
        RouterStatusSnapshot snapshot = default;

        using (_sync.EnterScope())
        {
            if (_disposed || !_isRunning || _sessionId != session)
            {
                return;
            }

            StopCoreLocked();
            string message = FormatFriendlyAudioError("Source loopback device disconnected", exception);
            snapshot = BuildErrorSnapshot(message);
            _status = snapshot;
            shouldPublish = true;
        }

        if (shouldPublish)
        {
            StatusChanged?.Invoke(snapshot);
        }
    }

    private void OnOutputPlaybackStopped(long session, OutputSlot slot, StoppedEventArgs args)
    {
        if (args.Exception == null)
        {
            return;
        }

        _ = Task.Run(() => HandleOutputFault(session, slot, args.Exception));
    }

    private void HandleOutputFault(long session, OutputSlot slot, Exception exception)
    {
        bool shouldPublish = false;
        RouterStatusSnapshot snapshot = default;

        using (_sync.EnterScope())
        {
            if (_disposed || !_isRunning || _sessionId != session)
            {
                return;
            }

            slot.DisposeActivePipeline();
            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = FormatFriendlyAudioError($"{slot.Name} disconnected", exception);

            snapshot = BuildRunningSnapshotLocked(slot.LastError);
            _status = snapshot;
            shouldPublish = true;
        }

        if (shouldPublish)
        {
            StatusChanged?.Invoke(snapshot);
        }
    }

    private bool TryStartSlotLocked(
        MMDeviceEnumerator enumerator,
        OutputSlot slot,
        WaveFormat sourceFormat,
        long session,
        ref string? warning)
    {
        if (string.IsNullOrWhiteSpace(slot.DeviceId))
        {
            slot.State = OutputPipelineState.Disabled;
            slot.SampleRate = 0;
            return false;
        }

        slot.DisposeActivePipeline();

        MMDevice? device = null;
        WasapiPlayer? player = null;
        BufferedOutputPipeline? pipeline = null;

        try
        {
            device = GetActiveDevice(enumerator, slot.DeviceId, slot.Name);
            player = new WasapiPlayerBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(PlaybackLatencyMs)
                .WithMmcssThreadPriority("Pro Audio")
                .Build();

            WaveFormat deviceMix = player.DeviceMixFormat;
            int targetRate = deviceMix.SampleRate > 0 ? deviceMix.SampleRate : sourceFormat.SampleRate;
            int targetChannels = deviceMix.Channels > 0 ? deviceMix.Channels : 2;

            pipeline = new BufferedOutputPipeline(
                sourceSampleRate: sourceFormat.SampleRate,
                sourceChannels: sourceFormat.Channels,
                outputSampleRate: targetRate,
                outputChannels: targetChannels,
                initialGain: slot.Gain,
                initialDelayMs: slot.DelayMs,
                isMuted: slot.IsMuted);

            var provider = new WasapiOutputProvider(pipeline);
            player.PlaybackStopped += (sender, args) => OnOutputPlaybackStopped(session, slot, args);
            player.Init(provider);
            player.Play();

            slot.SetActivePlayback(device, player, pipeline, targetRate);
            return true;
        }
        catch (Exception ex)
        {
            try { player?.Stop(); } catch { }
            try { player?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            pipeline?.Dispose();

            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = FormatFriendlyAudioError($"{slot.Name} unavailable", ex);
            warning = warning == null ? slot.LastError : $"{warning} | {slot.LastError}";
            return false;
        }
    }

    private static MMDevice GetActiveDevice(MMDeviceEnumerator enumerator, string deviceId, string label)
    {
        MMDevice device = enumerator.GetDevice(deviceId);
        if (device.State != DeviceState.Active)
        {
            string friendly = device.FriendlyName;
            device.Dispose();
            throw new InvalidOperationException($"{label} ({friendly}) is not currently active.");
        }

        return device;
    }

    private void StopCoreLocked()
    {
        Volatile.Write(ref _isRunning, false);
        Volatile.Write(ref _sourcePeak, 0.0f);
        _sessionId++;

        WasapiRecorder? recorder = _recorder;
        _recorder = null;
        if (recorder != null)
        {
            recorder.DataAvailable -= OnCaptureDataAvailable;
            try { recorder.StopRecording(); } catch { }
            try { recorder.Dispose(); } catch { }
        }

        _slotA.DisposeActivePipeline();
        _slotB.DisposeActivePipeline();
        _slotA.ResetToIdle();
        _slotB.ResetToIdle();

        MMDevice? sourceDevice = _sourceDevice;
        _sourceDevice = null;
        if (sourceDevice != null)
        {
            try { sourceDevice.Dispose(); } catch { }
        }

        _sourceFormat = null;
    }

    private void CacheSessionStatusStringsLocked(int sampleRate)
    {
        string rateLabel = FormatRate(sampleRate);
        _cachedRunningText = $"Running — {rateLabel}";
        _cachedOutputADisconnectedText = $"Running — {rateLabel} (Output A disconnected)";
        _cachedOutputBDisconnectedText = $"Running — {rateLabel} (Output B disconnected)";
    }

    private RouterStatusSnapshot BuildRunningSnapshotLocked(string? warningOrError)
    {
        int srcRate = _sourceFormat?.SampleRate ?? 0;
        int srcChannels = _sourceFormat?.Channels ?? 0;

        OutputPipelineState stateA = _slotA.ComputeDisplayState();
        OutputPipelineState stateB = _slotB.ComputeDisplayState();

        string statusText;
        if (stateA == OutputPipelineState.Disconnected && stateB == OutputPipelineState.Disconnected)
        {
            statusText = "Waiting for outputs to reconnect…";
        }
        else if (stateA == OutputPipelineState.Disconnected)
        {
            statusText = _cachedOutputADisconnectedText;
        }
        else if (stateB == OutputPipelineState.Disconnected)
        {
            statusText = _cachedOutputBDisconnectedText;
        }
        else
        {
            statusText = _cachedRunningText;
        }

        return new RouterStatusSnapshot(
            IsRunning: true,
            SourceSampleRate: srcRate,
            SourceChannels: srcChannels,
            StatusText: statusText,
            ErrorMessage: warningOrError,
            OutputAState: stateA,
            OutputASampleRate: _slotA.SampleRate,
            OutputBState: stateB,
            OutputBSampleRate: _slotB.SampleRate);
    }

    private void PublishStoppedError(string message)
    {
        RouterStatusSnapshot snapshot = BuildErrorSnapshot(message);
        using (_sync.EnterScope())
        {
            _status = snapshot;
        }

        StatusChanged?.Invoke(snapshot);
    }

    private static RouterStatusSnapshot BuildErrorSnapshot(string message) => new(
        IsRunning: false,
        SourceSampleRate: 0,
        SourceChannels: 0,
        StatusText: "Stopped — Error",
        ErrorMessage: message,
        OutputAState: OutputPipelineState.Idle,
        OutputASampleRate: 0,
        OutputBState: OutputPipelineState.Idle,
        OutputBSampleRate: 0);

    private static string FormatRate(int sampleRate) => sampleRate switch
    {
        <= 0 => "Active",
        44100 => "44.1 kHz",
        48000 => "48 kHz",
        96000 => "96 kHz",
        192000 => "192 kHz",
        _ when (sampleRate % 1000) == 0 => $"{sampleRate / 1000} kHz",
        _ => $"{sampleRate / 1000.0:0.#} kHz",
    };

    private static string FormatFriendlyAudioError(string prefix, Exception exception)
    {
        if (exception is COMException comEx)
        {
            const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
            const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
            const int AudclntEExclusiveModeNotAllowed = unchecked((int)0x8889000E);
            const int AudclntEEndpointCreateFailed = unchecked((int)0x8889000F);

            string detail = comEx.HResult switch
            {
                AudclntEDeviceInvalidated => "The audio device was disconnected or changed format.",
                AudclntEDeviceInUse => "The audio device is currently in exclusive use by another app.",
                AudclntEExclusiveModeNotAllowed => "Exclusive audio mode is disabled on this endpoint.",
                AudclntEEndpointCreateFailed => "Windows could not initialize the audio endpoint.",
                _ => comEx.Message,
            };

            return $"{prefix}: {detail}";
        }

        return $"{prefix}: {exception.Message}";
    }

    public void Dispose()
    {
        using (_sync.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopCoreLocked();
            _status = RouterStatusSnapshot.Stopped;
        }
    }

    private sealed class OutputSlot(string name)
    {
        private float _gain = BufferedOutputPipeline.DefaultGain;
        private int _delayMs;
        private bool _isMuted;

        public string Name { get; } = name;
        public string? DeviceId { get; private set; }
        public float Gain => Volatile.Read(ref _gain);
        public int DelayMs => Volatile.Read(ref _delayMs);
        public bool IsMuted => Volatile.Read(ref _isMuted);
        public int SampleRate { get; set; }
        public OutputPipelineState State { get; set; } = OutputPipelineState.Idle;
        public string? LastError { get; set; }

        // Accessed lock-free on the real-time capture callback thread and live UI slider updates.
        public BufferedOutputPipeline? LivePipeline;

        private readonly Lock _settingsSync = new();
        private WasapiPlayer? _player;
        private MMDevice? _device;

        public BufferedOutputPipeline? Pipeline => LivePipeline;

        public bool NeedsReconnect =>
            !string.IsNullOrWhiteSpace(DeviceId)
            && State == OutputPipelineState.Disconnected
            && LivePipeline == null;

        public void Configure(OutputChannelSettings settings)
        {
            lock (_settingsSync)
            {
                DeviceId = settings.DeviceId;
                Volatile.Write(ref _gain, BufferedOutputPipeline.SanitizeGain(settings.Gain));
                Volatile.Write(ref _delayMs, Math.Clamp(settings.DelayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs));
                Volatile.Write(ref _isMuted, settings.IsMuted);
                LastError = null;
            }
        }

        public bool UpdateSettingsLockFree(float gain, int delayMs, bool isMuted)
        {
            float clampedGain = BufferedOutputPipeline.SanitizeGain(gain);
            int clampedDelay = Math.Clamp(delayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);

            lock (_settingsSync)
            {
                Volatile.Write(ref _gain, clampedGain);
                Volatile.Write(ref _delayMs, clampedDelay);
                bool previousMute = Interlocked.Exchange(ref _isMuted, isMuted);

                BufferedOutputPipeline? pipeline = Volatile.Read(ref LivePipeline);
                if (pipeline != null)
                {
                    pipeline.Gain = clampedGain;
                    pipeline.DelayMs = clampedDelay;
                    pipeline.IsMuted = isMuted;
                }

                return previousMute != isMuted;
            }
        }

        public void SetActivePlayback(MMDevice device, WasapiPlayer player, BufferedOutputPipeline pipeline, int sampleRate)
        {
            _device = device;
            _player = player;
            SampleRate = sampleRate;
            LastError = null;
            State = OutputPipelineState.Active;

            lock (_settingsSync)
            {
                pipeline.Gain = Gain;
                pipeline.DelayMs = DelayMs;
                pipeline.IsMuted = IsMuted;
                Interlocked.Exchange(ref LivePipeline, pipeline);
            }
        }

        public void DisposeActivePipeline()
        {
            BufferedOutputPipeline? pipeline;
            lock (_settingsSync)
            {
                pipeline = Interlocked.Exchange(ref LivePipeline, null);
            }
            WasapiPlayer? player = Interlocked.Exchange(ref _player, null);
            MMDevice? device = Interlocked.Exchange(ref _device, null);

            try { player?.Stop(); } catch { }
            try { player?.Dispose(); } catch { }
            try { device?.Dispose(); } catch { }
            pipeline?.Dispose();
        }

        public void ResetToIdle()
        {
            SampleRate = 0;
            LastError = null;
            State = OutputPipelineState.Idle;
        }

        public OutputPipelineState ComputeDisplayState()
        {
            if (string.IsNullOrWhiteSpace(DeviceId))
            {
                return OutputPipelineState.Disabled;
            }

            if (State == OutputPipelineState.Disconnected || LivePipeline == null)
            {
                return OutputPipelineState.Disconnected;
            }

            return IsMuted ? OutputPipelineState.Muted : OutputPipelineState.Active;
        }
    }
}
