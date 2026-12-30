using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualAudio.Audio.Linux;

/// <summary>
/// Routes Linux PipeWire / PulseAudio sink monitor audio (<c>{sink}.monitor</c>) simultaneously
/// to two independent Bluetooth output sinks via <c>libpulse-simple</c>, reusing the exact
/// zero-allocation <see cref="BufferedOutputPipeline"/>, <see cref="DelayRingBuffer"/>, and
/// <see cref="SimdSincResampler"/> DSP engine.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxAudioRouter : IAudioRouter
{
    private const int CaptureBlockMs = 10;
    private const int PlaybackBlockMs = 10;
    private const int StreamLatencyMs = 25;

    private readonly IAudioDeviceService _deviceService;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _sessionCts;
    private Thread? _captureThread;
    private nint _captureHandle;
    private int _sourceRate;
    private int _sourceChannels;

    private string _cachedRunningText = "Running";
    private string _cachedOutputADisconnectedText = "Running (Output A disconnected)";
    private string _cachedOutputBDisconnectedText = "Running (Output B disconnected)";

    private readonly LinuxOutputSlot _slotA = new("Output A");
    private readonly LinuxOutputSlot _slotB = new("Output B");

    private bool _isRunning;
    private bool _disposed;
    private long _sessionId;
    private float _sourcePeak;
    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;

    public LinuxAudioRouter(IAudioDeviceService deviceService)
    {
        _deviceService = deviceService;
    }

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
            PublishStoppedError("Select a source loopback sink before starting.");
            return false;
        }

        bool hasA = !string.IsNullOrWhiteSpace(outputA.DeviceId);
        bool hasB = !string.IsNullOrWhiteSpace(outputB.DeviceId);
        if (!hasA && !hasB)
        {
            PublishStoppedError("Select at least one output device (Output A or Output B).");
            return false;
        }

        if (hasA && string.Equals(sourceDeviceId, outputA.DeviceId, StringComparison.Ordinal))
        {
            PublishStoppedError("Source device cannot match Output A — routing loopback back to itself causes audio feedback.");
            return false;
        }

        if (hasB && string.Equals(sourceDeviceId, outputB.DeviceId, StringComparison.Ordinal))
        {
            PublishStoppedError("Source device cannot match Output B — routing loopback back to itself causes audio feedback.");
            return false;
        }

        if (!PulseSimpleNative.IsAvailable())
        {
            PublishStoppedError("PipeWire/PulseAudio (libpulse-simple.so.0) is not available on this system.");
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
            IReadOnlyList<AudioDeviceInfo> devices = _deviceService.GetActiveRenderDevices();

            AudioDeviceInfo sourceInfo = FindDevice(devices, sourceDeviceId, 48000, 2);
            _sourceRate = sourceInfo.SampleRate;
            _sourceChannels = Math.Clamp(sourceInfo.Channels, 1, 8);
            CacheSessionStatusStringsLocked(_sourceRate);

            string monitorSource = sourceDeviceId.EndsWith(".monitor", StringComparison.Ordinal)
                ? sourceDeviceId
                : $"{sourceDeviceId}.monitor";

            _captureHandle = PulseSimpleNative.OpenStream(
                "DualAudio",
                PulseSimpleNative.PaStreamRecord,
                monitorSource,
                "Loopback Capture",
                _sourceRate,
                _sourceChannels,
                StreamLatencyMs,
                out string? captureError);

            if (_captureHandle == 0)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot($"Could not open loopback monitor '{monitorSource}': {captureError}");
                _status = snapshot;
                goto Publish;
            }

            _sessionCts = new CancellationTokenSource();
            CancellationToken token = _sessionCts.Token;

            _slotA.Configure(outputA);
            _slotB.Configure(outputB);

            string? initWarning = null;
            TryStartSlotLocked(_slotA, devices, session, token, ref initWarning);
            TryStartSlotLocked(_slotB, devices, session, token, ref initWarning);

            if (_slotA.LivePipeline == null && _slotB.LivePipeline == null)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot(initWarning ?? "Failed to open Linux output audio sinks.");
                _status = snapshot;
                goto Publish;
            }

            _isRunning = true;
            _captureThread = new Thread(() => RunCaptureLoop(session, _captureHandle, _sourceRate, _sourceChannels, token))
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "DualAudio Linux Capture",
            };
            _captureThread.Start();

            snapshot = BuildRunningSnapshotLocked(initWarning);
            _status = snapshot;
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
            if (_disposed || !_isRunning || _sessionCts == null)
            {
                return;
            }

            if (!_slotA.NeedsReconnect && !_slotB.NeedsReconnect)
            {
                return;
            }

            IReadOnlyList<AudioDeviceInfo> devices = _deviceService.GetActiveRenderDevices();
            string? warning = null;
            bool recovered = false;

            if (_slotA.NeedsReconnect && TryStartSlotLocked(_slotA, devices, _sessionId, _sessionCts.Token, ref warning))
            {
                recovered = true;
            }

            if (_slotB.NeedsReconnect && TryStartSlotLocked(_slotB, devices, _sessionId, _sessionCts.Token, ref warning))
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

    private void UpdateSlot(LinuxOutputSlot slot, float gain, int delayMs, bool isMuted)
    {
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

    private void RunCaptureLoop(long session, nint captureHandle, int rate, int channels, CancellationToken token)
    {
        int framesPerBlock = Math.Max(64, rate * CaptureBlockMs / 1000);
        byte[] rawBuffer = new byte[framesPerBlock * channels * sizeof(float)];

        while (!token.IsCancellationRequested)
        {
            if (!PulseSimpleNative.Read(captureHandle, rawBuffer, out int err))
            {
                if (!token.IsCancellationRequested)
                {
                    string message = $"Source monitor disconnected: {PulseSimpleNative.GetErrorString(err)}";
                    _ = Task.Run(() => HandleCaptureFault(session, message));
                }

                break;
            }

            ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(rawBuffer);
            Volatile.Write(ref _sourcePeak, BufferedOutputPipeline.ComputePeakNormalized(samples));
            BufferedOutputPipeline? pipeA = Volatile.Read(ref _slotA.LivePipeline);
            BufferedOutputPipeline? pipeB = Volatile.Read(ref _slotB.LivePipeline);
            pipeA?.WriteSourceSamples(samples, framesPerBlock);
            pipeB?.WriteSourceSamples(samples, framesPerBlock);
        }
    }

    private void RunOutputLoop(
        long session,
        LinuxOutputSlot slot,
        nint playHandle,
        BufferedOutputPipeline pipeline,
        CancellationToken token)
    {
        int framesPerBlock = Math.Max(64, pipeline.OutputSampleRate * PlaybackBlockMs / 1000);
        byte[] renderBuffer = new byte[framesPerBlock * pipeline.OutputChannels * sizeof(float)];

        while (!token.IsCancellationRequested)
        {
            int bytesRead = pipeline.Read(renderBuffer);
            if (bytesRead <= 0)
            {
                continue;
            }

            if (!PulseSimpleNative.Write(playHandle, renderBuffer.AsSpan(0, bytesRead), out int err))
            {
                if (!token.IsCancellationRequested)
                {
                    string message = $"{slot.Name} disconnected: {PulseSimpleNative.GetErrorString(err)}";
                    _ = Task.Run(() => HandleOutputFault(session, slot, message));
                }

                break;
            }
        }
    }

    private bool TryStartSlotLocked(
        LinuxOutputSlot slot,
        IReadOnlyList<AudioDeviceInfo> devices,
        long session,
        CancellationToken sessionToken,
        ref string? warning)
    {
        if (string.IsNullOrWhiteSpace(slot.DeviceId))
        {
            slot.State = OutputPipelineState.Disabled;
            slot.SampleRate = 0;
            return false;
        }

        slot.StopAndDisposeActive();

        AudioDeviceInfo devInfo = FindDevice(devices, slot.DeviceId, 48000, 2);
        int targetRate = devInfo.SampleRate > 0 ? devInfo.SampleRate : _sourceRate;
        int targetChannels = Math.Clamp(devInfo.Channels, 1, 2);

        nint handle = PulseSimpleNative.OpenStream(
            "DualAudio",
            PulseSimpleNative.PaStreamPlayback,
            slot.DeviceId,
            slot.Name,
            targetRate,
            targetChannels,
            StreamLatencyMs,
            out string? openError);

        if (handle == 0)
        {
            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = $"{slot.Name} unavailable: {openError}";
            warning = warning == null ? slot.LastError : $"{warning} | {slot.LastError}";
            return false;
        }

        var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: _sourceRate,
            sourceChannels: _sourceChannels,
            outputSampleRate: targetRate,
            outputChannels: targetChannels,
            initialGain: slot.Gain,
            initialDelayMs: slot.DelayMs,
            isMuted: slot.IsMuted);

        var slotCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        var playThread = new Thread(() => RunOutputLoop(session, slot, handle, pipeline, slotCts.Token))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = $"DualAudio Linux {slot.Name}",
        };

        slot.SetActive(handle, pipeline, slotCts, playThread, targetRate);
        playThread.Start();
        return true;
    }

    private void HandleCaptureFault(long session, string message)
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
            snapshot = BuildErrorSnapshot(message);
            _status = snapshot;
            shouldPublish = true;
        }

        if (shouldPublish)
        {
            StatusChanged?.Invoke(snapshot);
        }
    }

    private void HandleOutputFault(long session, LinuxOutputSlot slot, string message)
    {
        bool shouldPublish = false;
        RouterStatusSnapshot snapshot = default;

        using (_sync.EnterScope())
        {
            if (_disposed || !_isRunning || _sessionId != session)
            {
                return;
            }

            slot.StopAndDisposeActive();
            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = message;
            snapshot = BuildRunningSnapshotLocked(message);
            _status = snapshot;
            shouldPublish = true;
        }

        if (shouldPublish)
        {
            StatusChanged?.Invoke(snapshot);
        }
    }

    private void StopCoreLocked()
    {
        Volatile.Write(ref _isRunning, false);
        Volatile.Write(ref _sourcePeak, 0.0f);
        _sessionId++;

        CancellationTokenSource? cts = _sessionCts;
        _sessionCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        nint capHandle = _captureHandle;
        _captureHandle = 0;

        Thread? capThread = _captureThread;
        _captureThread = null;

        _slotA.StopAndDisposeActive();
        _slotB.StopAndDisposeActive();
        _slotA.ResetToIdle();
        _slotB.ResetToIdle();

        if (capThread != null && capThread != Thread.CurrentThread)
        {
            capThread.Join(TimeSpan.FromMilliseconds(500));
        }

        if (capHandle != 0)
        {
            PulseSimpleNative.FlushAndFree(capHandle);
        }

        cts?.Dispose();
    }

    private void CacheSessionStatusStringsLocked(int sampleRate)
    {
        string rateLabel = sampleRate switch
        {
            44100 => "44.1 kHz",
            48000 => "48 kHz",
            96000 => "96 kHz",
            _ when (sampleRate % 1000) == 0 => $"{sampleRate / 1000} kHz",
            _ => $"{sampleRate / 1000.0:0.#} kHz",
        };

        _cachedRunningText = $"Running — {rateLabel}";
        _cachedOutputADisconnectedText = $"Running — {rateLabel} (Output A disconnected)";
        _cachedOutputBDisconnectedText = $"Running — {rateLabel} (Output B disconnected)";
    }

    private RouterStatusSnapshot BuildRunningSnapshotLocked(string? warningOrError)
    {
        OutputPipelineState stateA = _slotA.ComputeDisplayState();
        OutputPipelineState stateB = _slotB.ComputeDisplayState();

        string statusText = (stateA, stateB) switch
        {
            (OutputPipelineState.Disconnected, OutputPipelineState.Disconnected) => "Waiting for outputs to reconnect…",
            (OutputPipelineState.Disconnected, _) => _cachedOutputADisconnectedText,
            (_, OutputPipelineState.Disconnected) => _cachedOutputBDisconnectedText,
            _ => _cachedRunningText,
        };

        return new RouterStatusSnapshot(
            IsRunning: true,
            SourceSampleRate: _sourceRate,
            SourceChannels: _sourceChannels,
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

    private static AudioDeviceInfo FindDevice(IReadOnlyList<AudioDeviceInfo> devices, string id, int defaultRate, int defaultCh)
    {
        for (int i = 0; i < devices.Count; i++)
        {
            if (string.Equals(devices[i].Id, id, StringComparison.Ordinal))
            {
                return devices[i];
            }
        }

        return new AudioDeviceInfo(id, id, defaultRate, defaultCh, false);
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

    private sealed class LinuxOutputSlot(string name)
    {
        private float _gain = BufferedOutputPipeline.DefaultGain;
        private int _delayMs;
        private bool _isMuted;

        private nint _pulseHandle;
        private CancellationTokenSource? _cts;
        private Thread? _thread;

        public string Name { get; } = name;
        public string? DeviceId { get; private set; }
        public float Gain => Volatile.Read(ref _gain);
        public int DelayMs => Volatile.Read(ref _delayMs);
        public bool IsMuted => Volatile.Read(ref _isMuted);
        public int SampleRate { get; set; }
        public OutputPipelineState State { get; set; } = OutputPipelineState.Idle;
        public string? LastError { get; set; }

        public BufferedOutputPipeline? LivePipeline;

        public bool NeedsReconnect =>
            !string.IsNullOrWhiteSpace(DeviceId)
            && State == OutputPipelineState.Disconnected
            && LivePipeline == null;

        public void Configure(OutputChannelSettings settings)
        {
            DeviceId = settings.DeviceId;
            Volatile.Write(ref _gain, Math.Clamp(settings.Gain, BufferedOutputPipeline.MinGain, BufferedOutputPipeline.MaxGain));
            Volatile.Write(ref _delayMs, Math.Clamp(settings.DelayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs));
            Volatile.Write(ref _isMuted, settings.IsMuted);
            LastError = null;
        }

        public bool UpdateSettingsLockFree(float gain, int delayMs, bool isMuted)
        {
            float clampedGain = Math.Clamp(gain, BufferedOutputPipeline.MinGain, BufferedOutputPipeline.MaxGain);
            int clampedDelay = Math.Clamp(delayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);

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

        public void SetActive(nint handle, BufferedOutputPipeline pipeline, CancellationTokenSource cts, Thread thread, int rate)
        {
            _pulseHandle = handle;
            _cts = cts;
            _thread = thread;
            SampleRate = rate;
            LastError = null;
            State = OutputPipelineState.Active;
            Volatile.Write(ref LivePipeline, pipeline);
        }

        public void StopAndDisposeActive()
        {
            BufferedOutputPipeline? pipeline = Interlocked.Exchange(ref LivePipeline, null);
            CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
            Thread? thread = Interlocked.Exchange(ref _thread, null);
            nint handle = Interlocked.Exchange(ref _pulseHandle, 0);

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            if (thread != null && thread != Thread.CurrentThread)
            {
                thread.Join(TimeSpan.FromMilliseconds(500));
            }

            if (handle != 0)
            {
                PulseSimpleNative.FlushAndFree(handle);
            }

            pipeline?.Dispose();
            cts?.Dispose();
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
