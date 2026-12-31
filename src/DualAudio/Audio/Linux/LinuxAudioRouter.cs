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
    private bool _captureThreadStarted;
    private PulseStreamLease? _captureLease;
    private LinuxSessionTargets? _sessionTargets;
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

            nint captureHandle = PulseSimpleNative.OpenStream(
                "DualAudio",
                PulseSimpleNative.PaStreamRecord,
                monitorSource,
                "Loopback Capture",
                _sourceRate,
                _sourceChannels,
                StreamLatencyMs,
                out string? captureError);

            if (captureHandle == 0)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot($"Could not open loopback monitor '{monitorSource}': {captureError}");
                _status = snapshot;
                goto Publish;
            }

            var captureLease = new PulseStreamLease(captureHandle, pipeline: null, cts: null);
            _captureLease = captureLease;
            string? initWarning = null;

            try
            {
                var sessionCts = new CancellationTokenSource();
                captureLease.AttachManagedResources(pipeline: null, sessionCts);
                _sessionCts = sessionCts;
                CancellationToken token = sessionCts.Token;

                var targets = new LinuxSessionTargets();
                _sessionTargets = targets;

                _slotA.Configure(outputA);
                _slotB.Configure(outputB);

                TryStartSlotLocked(_slotA, isSlotA: true, targets, devices, session, token, ref initWarning);
                TryStartSlotLocked(_slotB, isSlotA: false, targets, devices, session, token, ref initWarning);

                if (_slotA.LivePipeline == null && _slotB.LivePipeline == null)
                {
                    StopCoreLocked();
                    snapshot = BuildErrorSnapshot(initWarning ?? "Failed to open Linux output audio sinks.");
                    _status = snapshot;
                    goto Publish;
                }

                _isRunning = true;
                var captureThread = new Thread(() => RunCaptureLoop(session, captureLease, captureHandle, targets, _sourceRate, _sourceChannels, token))
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = "DualAudio Linux Capture",
                };
                _captureThread = captureThread;
                _captureThreadStarted = false;
                captureThread.Start();
                _captureThreadStarted = true;
            }
            catch (Exception ex)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot($"Failed to start Linux audio routing: {ex.Message}");
                _status = snapshot;
                goto Publish;
            }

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

            LinuxSessionTargets? targets = _sessionTargets;
            if (targets == null)
            {
                return;
            }

            IReadOnlyList<AudioDeviceInfo> devices = _deviceService.GetActiveRenderDevices();
            string? warning = null;
            bool recovered = false;

            if (_slotA.NeedsReconnect && TryStartSlotLocked(_slotA, isSlotA: true, targets, devices, _sessionId, _sessionCts.Token, ref warning))
            {
                recovered = true;
            }

            if (_slotB.NeedsReconnect && TryStartSlotLocked(_slotB, isSlotA: false, targets, devices, _sessionId, _sessionCts.Token, ref warning))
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

    private void RunCaptureLoop(
        long session,
        PulseStreamLease lease,
        nint captureHandle,
        LinuxSessionTargets targets,
        int rate,
        int channels,
        CancellationToken token)
    {
        try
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

                // Re-check cancellation immediately after blocking native Read returns so a
                // timed-out worker from a stopped session can never touch a replacement session.
                if (token.IsCancellationRequested)
                {
                    break;
                }

                BufferedOutputPipeline? pipeA = Volatile.Read(ref targets.PipelineA);
                BufferedOutputPipeline? pipeB = Volatile.Read(ref targets.PipelineB);
                if (pipeA == null && pipeB == null)
                {
                    continue;
                }

                ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(rawBuffer);
                Volatile.Write(ref _sourcePeak, BufferedOutputPipeline.ComputePeakNormalized(samples));
                pipeA?.WriteSourceSamples(samples, framesPerBlock);
                pipeB?.WriteSourceSamples(samples, framesPerBlock);
            }
        }
        finally
        {
            lease.OnWorkerExited();
        }
    }

    private void RunOutputLoop(
        long session,
        LinuxOutputSlot slot,
        PulseStreamLease lease,
        nint playHandle,
        BufferedOutputPipeline pipeline,
        CancellationToken token)
    {
        try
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
        finally
        {
            lease.OnWorkerExited();
        }
    }

    private bool TryStartSlotLocked(
        LinuxOutputSlot slot,
        bool isSlotA,
        LinuxSessionTargets targets,
        IReadOnlyList<AudioDeviceInfo> devices,
        long session,
        CancellationToken sessionToken,
        ref string? warning)
    {
        if (string.IsNullOrWhiteSpace(slot.DeviceId))
        {
            targets.Set(isSlotA, null);
            slot.State = OutputPipelineState.Disabled;
            slot.SampleRate = 0;
            return false;
        }

        targets.Set(isSlotA, null);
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

        var slotLease = new PulseStreamLease(handle, pipeline: null, cts: null);
        try
        {
            var pipeline = new BufferedOutputPipeline(
                sourceSampleRate: _sourceRate,
                sourceChannels: _sourceChannels,
                outputSampleRate: targetRate,
                outputChannels: targetChannels,
                initialGain: slot.Gain,
                initialDelayMs: slot.DelayMs,
                isMuted: slot.IsMuted);

            CancellationTokenSource slotCts;
            try
            {
                slotCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            }
            catch
            {
                pipeline.Dispose();
                throw;
            }

            slotLease.AttachManagedResources(pipeline, slotCts);

            var playThread = new Thread(() => RunOutputLoop(session, slot, slotLease, handle, pipeline, slotCts.Token))
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = $"DualAudio Linux {slot.Name}",
            };

            slot.SetActive(slotLease, pipeline, slotCts, playThread, threadStarted: false, targetRate);
            playThread.Start();
            slot.MarkThreadStarted();
            targets.Set(isSlotA, pipeline);
            return true;
        }
        catch (Exception ex)
        {
            targets.Set(isSlotA, null);
            slot.StopAndDisposeActive();
            slotLease.OnCallerStop(workerJoined: true);
            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = $"{slot.Name} unavailable: {ex.Message}";
            warning = warning == null ? slot.LastError : $"{warning} | {slot.LastError}";
            return false;
        }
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

            _sessionTargets?.Set(ReferenceEquals(slot, _slotA), null);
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

        LinuxSessionTargets? targets = _sessionTargets;
        _sessionTargets = null;
        targets?.Clear();

        CancellationTokenSource? cts = _sessionCts;
        _sessionCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }

        PulseStreamLease? capLease = _captureLease;
        _captureLease = null;

        Thread? capThread = _captureThread;
        _captureThread = null;
        bool capStarted = _captureThreadStarted;
        _captureThreadStarted = false;

        _slotA.StopAndDisposeActive();
        _slotB.StopAndDisposeActive();
        _slotA.ResetToIdle();
        _slotB.ResetToIdle();

        bool joined = !capStarted
            || capThread == null
            || (capThread != Thread.CurrentThread && capThread.Join(TimeSpan.FromMilliseconds(500)));

        if (capLease != null)
        {
            capLease.OnCallerStop(joined);
        }
        else if (joined)
        {
            cts?.Dispose();
        }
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

    private sealed class LinuxSessionTargets
    {
        public BufferedOutputPipeline? PipelineA;
        public BufferedOutputPipeline? PipelineB;

        public void Set(bool isSlotA, BufferedOutputPipeline? pipeline)
        {
            if (isSlotA)
            {
                Volatile.Write(ref PipelineA, pipeline);
            }
            else
            {
                Volatile.Write(ref PipelineB, pipeline);
            }
        }

        public void Clear()
        {
            Volatile.Write(ref PipelineA, null);
            Volatile.Write(ref PipelineB, null);
        }
    }

    private sealed class PulseStreamLease(
        nint pulseHandle,
        BufferedOutputPipeline? pipeline,
        CancellationTokenSource? cts)
    {
        private const int StateRunning = 0;
        private const int StateWorkerExited = 1;
        private const int StateCallerTimedOut = 2;

        private nint _pulseHandle = pulseHandle;
        private BufferedOutputPipeline? _pipeline = pipeline;
        private CancellationTokenSource? _cts = cts;
        private int _state = StateRunning;

        public void AttachManagedResources(BufferedOutputPipeline? pipeline, CancellationTokenSource? cts)
        {
            Volatile.Write(ref _pipeline, pipeline);
            Volatile.Write(ref _cts, cts);
        }

        /// <summary>
        /// Called from the worker thread's <c>finally</c> block after exiting all native
        /// <c>libpulse-simple</c> calls. Always frees the PulseAudio handle safely on exit,
        /// and frees the pipeline + CTS if the stopping caller previously timed out on Join.
        /// </summary>
        public void OnWorkerExited()
        {
            ReleaseHandle();
            int prev = Interlocked.CompareExchange(ref _state, StateWorkerExited, StateRunning);
            if (prev == StateCallerTimedOut)
            {
                ReleaseManagedResources();
            }
        }

        /// <summary>
        /// Called by the stopping thread after attempting <see cref="Thread.Join(TimeSpan)"/>.
        /// Never frees the native handle or disposes the pipeline/CTS while the worker thread
        /// may still be inside a blocking native PulseAudio call.
        /// </summary>
        public void OnCallerStop(bool workerJoined)
        {
            if (workerJoined)
            {
                ReleaseHandle();
                ReleaseManagedResources();
                return;
            }

            int prev = Interlocked.CompareExchange(ref _state, StateCallerTimedOut, StateRunning);
            if (prev == StateWorkerExited)
            {
                ReleaseHandle();
                ReleaseManagedResources();
            }
        }

        private void ReleaseHandle()
        {
            nint handle = Interlocked.Exchange(ref _pulseHandle, 0);
            if (handle != 0)
            {
                PulseSimpleNative.FlushAndFree(handle);
            }
        }

        private void ReleaseManagedResources()
        {
            BufferedOutputPipeline? pipeline = Interlocked.Exchange(ref _pipeline, null);
            pipeline?.Dispose();

            CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
            cts?.Dispose();
        }
    }

    private sealed class LinuxOutputSlot(string name)
    {
        private float _gain = BufferedOutputPipeline.DefaultGain;
        private int _delayMs;
        private bool _isMuted;

        private PulseStreamLease? _lease;
        private CancellationTokenSource? _cts;
        private Thread? _thread;
        private bool _threadStarted;

        public string Name { get; } = name;
        public string? DeviceId { get; private set; }
        public float Gain => Volatile.Read(ref _gain);
        public int DelayMs => Volatile.Read(ref _delayMs);
        public bool IsMuted => Volatile.Read(ref _isMuted);
        public int SampleRate { get; set; }
        public OutputPipelineState State { get; set; } = OutputPipelineState.Idle;
        public string? LastError { get; set; }

        private readonly Lock _settingsSync = new();

        public BufferedOutputPipeline? LivePipeline;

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

        public void SetActive(
            PulseStreamLease lease,
            BufferedOutputPipeline pipeline,
            CancellationTokenSource cts,
            Thread thread,
            bool threadStarted,
            int rate)
        {
            _lease = lease;
            _cts = cts;
            _thread = thread;
            _threadStarted = threadStarted;
            SampleRate = rate;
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

        public void MarkThreadStarted() => _threadStarted = true;

        public void StopAndDisposeActive()
        {
            BufferedOutputPipeline? pipeline;
            lock (_settingsSync)
            {
                pipeline = Interlocked.Exchange(ref LivePipeline, null);
            }
            CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
            Thread? thread = Interlocked.Exchange(ref _thread, null);
            PulseStreamLease? lease = Interlocked.Exchange(ref _lease, null);
            bool threadStarted = _threadStarted;
            _threadStarted = false;

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            bool joined = !threadStarted
                || thread == null
                || (thread != Thread.CurrentThread && thread.Join(TimeSpan.FromMilliseconds(500)));

            if (lease != null)
            {
                lease.OnCallerStop(joined);
            }
            else if (joined)
            {
                pipeline?.Dispose();
                cts?.Dispose();
            }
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
