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

    // Reusable float scratch buffer owned exclusively by the capture callback thread.
    private float[] _captureFloatScratch = [];

    private OutputSlot _slotA = new("Output A");
    private OutputSlot _slotB = new("Output B");

    private bool _isRunning;
    private bool _disposed;
    private long _sessionId;

    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;

    public RouterStatusSnapshot Status => Volatile.Read(ref _status);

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

                // Shared-mode WASAPI loopback requires polling sync for reliable delivery across Windows audio drivers.
                _recorder = new WasapiRecorderBuilder()
                    .WithDevice(_sourceDevice)
                    .WithLoopbackCapture()
                    .WithPollingSync()
                    .WithBufferLength(LoopbackBufferMs)
                    .WithMmcssThreadPriority("Pro Audio")
                    .Build();

                _sourceFormat = _recorder.WaveFormat;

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
                    Volatile.Write(ref _status, snapshot);
                    goto Publish;
                }

                _recorder.DataAvailable += OnCaptureDataAvailable;
                _recorder.RecordingStopped += (sender, args) => OnCaptureStopped(session, args);
                _recorder.StartRecording();

                _isRunning = true;
                snapshot = BuildRunningSnapshotLocked(initWarning);
                Volatile.Write(ref _status, snapshot);
            }
            catch (Exception ex)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot(FormatFriendlyAudioError("Could not start audio routing", ex));
                Volatile.Write(ref _status, snapshot);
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
            Volatile.Write(ref _status, snapshot);
        }

        StatusChanged?.Invoke(snapshot);
    }

    public void UpdateOutputA(float gain, int delayMs, bool isMuted) =>
        UpdateSlot(_slotA, gain, delayMs, isMuted);

    public void UpdateOutputB(float gain, int delayMs, bool isMuted) =>
        UpdateSlot(_slotB, gain, delayMs, isMuted);

    public void NotifyDevicesChanged()
    {
        RouterStatusSnapshot? updated = null;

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
                    Volatile.Write(ref _status, updated);
                }
            }
            catch
            {
                // Device is still unavailable; keep waiting quietly until the next Windows endpoint notification.
            }
        }

        if (updated != null)
        {
            StatusChanged?.Invoke(updated);
        }
    }

    private void UpdateSlot(OutputSlot slot, float gain, int delayMs, bool isMuted)
    {
        RouterStatusSnapshot? updated = null;

        using (_sync.EnterScope())
        {
            slot.UpdateSettings(gain, delayMs, isMuted);
            if (_isRunning)
            {
                updated = BuildRunningSnapshotLocked(Status.ErrorMessage);
                Volatile.Write(ref _status, updated);
            }
        }

        if (updated != null)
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

        int sampleCount = frameCount * channels;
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
            frameCount = AudioFormatNormalizer.ConvertToFloat32(buffer, format, floatSpan);
            if (frameCount <= 0)
            {
                return;
            }
        }

        // Snapshot volatile pipeline references without locking on the real-time capture thread.
        BufferedOutputPipeline? pipelineA = Volatile.Read(ref _slotA.LivePipeline);
        BufferedOutputPipeline? pipelineB = Volatile.Read(ref _slotB.LivePipeline);

        ReadOnlySpan<float> readySamples = floatSpan[..(frameCount * channels)];
        pipelineA?.WriteSourceSamples(readySamples, frameCount);
        pipelineB?.WriteSourceSamples(readySamples, frameCount);
    }

    private void OnCaptureStopped(long session, StoppedEventArgs args)
    {
        if (args.Exception == null)
        {
            return;
        }

        // Marshal teardown off the WASAPI capture thread to avoid joining the current thread.
        _ = Task.Run(() => HandleCaptureFault(session, args.Exception));
    }

    private void HandleCaptureFault(long session, Exception exception)
    {
        RouterStatusSnapshot? snapshot = null;

        using (_sync.EnterScope())
        {
            if (_disposed || !_isRunning || _sessionId != session)
            {
                return;
            }

            StopCoreLocked();
            string message = FormatFriendlyAudioError("Source loopback device disconnected", exception);
            snapshot = BuildErrorSnapshot(message);
            Volatile.Write(ref _status, snapshot);
        }

        if (snapshot != null)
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

        // Marshal teardown off the WASAPI playback thread so Dispose can safely join it.
        _ = Task.Run(() => HandleOutputFault(session, slot, args.Exception));
    }

    private void HandleOutputFault(long session, OutputSlot slot, Exception exception)
    {
        RouterStatusSnapshot? snapshot = null;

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
            Volatile.Write(ref _status, snapshot);
        }

        if (snapshot != null)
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

            pipeline.AttachPlayback(device, player);
            player.PlaybackStopped += (sender, args) => OnOutputPlaybackStopped(session, slot, args);
            player.Init(pipeline);
            player.Play();

            slot.SetActivePipeline(pipeline, targetRate);
            return true;
        }
        catch (Exception ex)
        {
            if (pipeline != null)
            {
                pipeline.Dispose();
            }
            else
            {
                try { player?.Dispose(); } catch { }
                try { device?.Dispose(); } catch { }
            }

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
        _isRunning = false;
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

    private RouterStatusSnapshot BuildRunningSnapshotLocked(string? warningOrError)
    {
        int srcRate = _sourceFormat?.SampleRate ?? 0;
        int srcChannels = _sourceFormat?.Channels ?? 0;

        OutputPipelineState stateA = _slotA.ComputeDisplayState();
        OutputPipelineState stateB = _slotB.ComputeDisplayState();

        string rateLabel = FormatRate(srcRate);
        string statusText;

        if (stateA == OutputPipelineState.Disconnected && stateB == OutputPipelineState.Disconnected)
        {
            statusText = "Waiting for outputs to reconnect…";
        }
        else if (stateA == OutputPipelineState.Disconnected)
        {
            statusText = $"Running — {rateLabel} (Output A disconnected)";
        }
        else if (stateB == OutputPipelineState.Disconnected)
        {
            statusText = $"Running — {rateLabel} (Output B disconnected)";
        }
        else
        {
            statusText = $"Running — {rateLabel}";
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
        Volatile.Write(ref _status, snapshot);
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

    private static string FormatRate(int sampleRate)
    {
        if (sampleRate <= 0)
        {
            return "Active";
        }

        return (sampleRate % 1000) == 0
            ? $"{sampleRate / 1000} kHz"
            : $"{sampleRate / 1000.0:0.#} kHz";
    }

    private static string FormatFriendlyAudioError(string prefix, Exception exception)
    {
        if (exception is COMException comEx)
        {
            // Common WASAPI HRESULTs translated into user-friendly explanations.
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
            Volatile.Write(ref _status, RouterStatusSnapshot.Stopped);
        }
    }

    private sealed class OutputSlot(string name)
    {
        public string Name { get; } = name;
        public string? DeviceId { get; private set; }
        public float Gain { get; private set; } = BufferedOutputPipeline.DefaultGain;
        public int DelayMs { get; private set; }
        public bool IsMuted { get; private set; }
        public int SampleRate { get; set; }
        public OutputPipelineState State { get; set; } = OutputPipelineState.Idle;
        public string? LastError { get; set; }

        // Accessed lock-free on the real-time capture callback thread.
        public BufferedOutputPipeline? LivePipeline;

        public BufferedOutputPipeline? Pipeline => LivePipeline;

        public bool NeedsReconnect =>
            !string.IsNullOrWhiteSpace(DeviceId)
            && State == OutputPipelineState.Disconnected
            && LivePipeline == null;

        public void Configure(OutputChannelSettings settings)
        {
            DeviceId = settings.DeviceId;
            Gain = Math.Clamp(settings.Gain, BufferedOutputPipeline.MinGain, BufferedOutputPipeline.MaxGain);
            DelayMs = Math.Clamp(settings.DelayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
            IsMuted = settings.IsMuted;
            LastError = null;
        }

        public void UpdateSettings(float gain, int delayMs, bool isMuted)
        {
            Gain = Math.Clamp(gain, BufferedOutputPipeline.MinGain, BufferedOutputPipeline.MaxGain);
            DelayMs = Math.Clamp(delayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
            IsMuted = isMuted;

            BufferedOutputPipeline? pipeline = Volatile.Read(ref LivePipeline);
            if (pipeline != null)
            {
                pipeline.Gain = Gain;
                pipeline.DelayMs = DelayMs;
                pipeline.IsMuted = IsMuted;
            }
        }

        public void SetActivePipeline(BufferedOutputPipeline pipeline, int sampleRate)
        {
            SampleRate = sampleRate;
            LastError = null;
            State = OutputPipelineState.Active;
            Volatile.Write(ref LivePipeline, pipeline);
        }

        public void DisposeActivePipeline()
        {
            BufferedOutputPipeline? pipeline = Interlocked.Exchange(ref LivePipeline, null);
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
