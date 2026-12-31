using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualAudio.Audio.MacOS;

/// <summary>
/// Routes macOS loopback audio (e.g., from a virtual loopback device such as BlackHole 2ch)
/// simultaneously to two independent CoreAudio Bluetooth output devices via <c>AudioQueue</c>
/// callbacks, reusing the zero-allocation <see cref="BufferedOutputPipeline"/>,
/// <see cref="DelayRingBuffer"/>, and <see cref="SimdSincResampler"/> DSP engine.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed unsafe class MacOsAudioRouter : IAudioRouter
{
    private const int BufferCount = 3;
    private const int BufferDurationMs = 20;

    private readonly IAudioDeviceService _deviceService;
    private readonly Lock _sync = new();

    private nint _inputQueue;
    private GCHandle _routerHandle;
    private int _sourceRate;
    private int _sourceChannels;

    private string _cachedRunningText = "Running";
    private string _cachedOutputADisconnectedText = "Running (Output A disconnected)";
    private string _cachedOutputBDisconnectedText = "Running (Output B disconnected)";

    private readonly MacOutputSlot _slotA = new("Output A");
    private readonly MacOutputSlot _slotB = new("Output B");

    private bool _isRunning;
    private bool _disposed;
    private float _sourcePeak;
    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;

    public MacOsAudioRouter(IAudioDeviceService deviceService)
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
            PublishStoppedError("Select a loopback source device (e.g., BlackHole 2ch) before starting.");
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

        if (!CoreAudioNative.IsAvailable())
        {
            PublishStoppedError("macOS CoreAudio / AudioToolbox frameworks could not be loaded.");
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

            uint coreAudioSourceId = MacOsDeviceService.FindDeviceIdByUid(sourceDeviceId);
            if (coreAudioSourceId == 0)
            {
                snapshot = BuildErrorSnapshot("Selected source device is no longer connected.");
                _status = snapshot;
                goto Publish;
            }

            int inputChannels = CoreAudioNative.GetChannelCount(coreAudioSourceId, CoreAudioNative.KAudioDevicePropertyScopeInput);
            if (inputChannels <= 0)
            {
                snapshot = BuildErrorSnapshot("macOS requires a virtual loopback device with an input stream (e.g., BlackHole 2ch) as Source Device.");
                _status = snapshot;
                goto Publish;
            }

            IReadOnlyList<AudioDeviceInfo> devices = _deviceService.GetActiveRenderDevices();
            AudioDeviceInfo sourceInfo = FindDevice(devices, sourceDeviceId, 48000, inputChannels);
            _sourceRate = sourceInfo.SampleRate;
            _sourceChannels = Math.Clamp(inputChannels, 1, 8);
            CacheSessionStatusStringsLocked(_sourceRate);

            _routerHandle = GCHandle.Alloc(this);
            var inputDesc = CoreAudioNative.AudioStreamBasicDescription.CreateFloat32(_sourceRate, _sourceChannels);

            nint inputQueue = 0;
            int status = CoreAudioNative.AudioQueueNewInput(
                &inputDesc,
                &OnAudioQueueInput,
                GCHandle.ToIntPtr(_routerHandle),
                0,
                0,
                0,
                &inputQueue);

            if (status != 0 || inputQueue == 0)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot($"Could not create CoreAudio loopback input queue (OSStatus {status}).");
                _status = snapshot;
                goto Publish;
            }

            _inputQueue = inputQueue;
            if (!BindQueueToDeviceUid(inputQueue, sourceDeviceId))
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot("Could not bind CoreAudio input queue to the selected loopback device.");
                _status = snapshot;
                goto Publish;
            }

            uint inputBytes = (uint)(Math.Max(64, _sourceRate * BufferDurationMs / 1000) * _sourceChannels * sizeof(float));
            for (int i = 0; i < BufferCount; i++)
            {
                CoreAudioNative.AudioQueueBuffer* buf = null;
                if (CoreAudioNative.AudioQueueAllocateBuffer(inputQueue, inputBytes, &buf) != 0 || buf == null)
                {
                    StopCoreLocked();
                    snapshot = BuildErrorSnapshot("Failed to allocate CoreAudio capture buffers.");
                    _status = snapshot;
                    goto Publish;
                }

                CoreAudioNative.AudioQueueEnqueueBuffer(inputQueue, buf, 0, 0);
            }

            _slotA.Configure(outputA);
            _slotB.Configure(outputB);

            string? initWarning = null;
            TryStartSlotLocked(_slotA, devices, ref initWarning);
            TryStartSlotLocked(_slotB, devices, ref initWarning);

            if (_slotA.LivePipeline == null && _slotB.LivePipeline == null)
            {
                StopCoreLocked();
                snapshot = BuildErrorSnapshot(initWarning ?? "Failed to initialize CoreAudio output queues.");
                _status = snapshot;
                goto Publish;
            }

            // Publish running state BEFORE AudioQueueStart so early OnAudioQueueInput callbacks
            // always process audio and re-enqueue their AudioQueueBuffer* instead of stranding it.
            Volatile.Write(ref _isRunning, true);
            int startStatus = CoreAudioNative.AudioQueueStart(inputQueue, 0);
            if (startStatus != 0)
            {
                Volatile.Write(ref _isRunning, false);
                StopCoreLocked();
                snapshot = BuildErrorSnapshot($"Failed to start CoreAudio loopback capture (OSStatus {startStatus}).");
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
            if (_disposed || !_isRunning)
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

            if (_slotA.NeedsReconnect && TryStartSlotLocked(_slotA, devices, ref warning))
            {
                recovered = true;
            }

            if (_slotB.NeedsReconnect && TryStartSlotLocked(_slotB, devices, ref warning))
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

    private void UpdateSlot(MacOutputSlot slot, float gain, int delayMs, bool isMuted)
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

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAudioQueueInput(
        nint userData,
        nint queue,
        CoreAudioNative.AudioQueueBuffer* buffer,
        nint startTime,
        uint numPackets,
        nint packetDescs)
    {
        if (userData == 0 || buffer == null)
        {
            return;
        }

        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not MacOsAudioRouter self || !Volatile.Read(ref self._isRunning))
        {
            return;
        }

        int byteCount = (int)buffer->AudioDataByteSize;
        int channels = self._sourceChannels;
        int frameCount = byteCount / (channels * sizeof(float));

        if (frameCount > 0 && buffer->AudioData != null)
        {
            var floatSpan = new ReadOnlySpan<float>(buffer->AudioData, frameCount * channels);
            Volatile.Write(ref self._sourcePeak, BufferedOutputPipeline.ComputePeakNormalized(floatSpan));
            BufferedOutputPipeline? pipeA = Volatile.Read(ref self._slotA.LivePipeline);
            BufferedOutputPipeline? pipeB = Volatile.Read(ref self._slotB.LivePipeline);
            pipeA?.WriteSourceSamples(floatSpan, frameCount);
            pipeB?.WriteSourceSamples(floatSpan, frameCount);
        }

        if (Volatile.Read(ref self._isRunning))
        {
            CoreAudioNative.AudioQueueEnqueueBuffer(queue, buffer, 0, 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAudioQueueOutput(nint userData, nint queue, CoreAudioNative.AudioQueueBuffer* buffer)
    {
        if (userData == 0 || buffer == null || buffer->AudioData == null)
        {
            return;
        }

        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not MacOutputSlot slot)
        {
            return;
        }

        BufferedOutputPipeline? pipeline = Volatile.Read(ref slot.LivePipeline);
        if (pipeline == null || Volatile.Read(ref slot.Stopping))
        {
            return;
        }

        var destBytes = new Span<byte>(buffer->AudioData, (int)buffer->AudioDataBytesCapacity);
        int written = pipeline.Read(destBytes);
        buffer->AudioDataByteSize = (uint)written;

        if (!Volatile.Read(ref slot.Stopping))
        {
            CoreAudioNative.AudioQueueEnqueueBuffer(queue, buffer, 0, 0);
        }
    }

    private bool TryStartSlotLocked(MacOutputSlot slot, IReadOnlyList<AudioDeviceInfo> devices, ref string? warning)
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

        var pipeline = new BufferedOutputPipeline(
            sourceSampleRate: _sourceRate,
            sourceChannels: _sourceChannels,
            outputSampleRate: targetRate,
            outputChannels: targetChannels,
            initialGain: slot.Gain,
            initialDelayMs: slot.DelayMs,
            isMuted: slot.IsMuted);

        GCHandle slotHandle = GCHandle.Alloc(slot);
        var outDesc = CoreAudioNative.AudioStreamBasicDescription.CreateFloat32(targetRate, targetChannels);
        nint outQueue = 0;

        int status = CoreAudioNative.AudioQueueNewOutput(
            &outDesc,
            &OnAudioQueueOutput,
            GCHandle.ToIntPtr(slotHandle),
            0,
            0,
            0,
            &outQueue);

        if (status != 0 || outQueue == 0 || !BindQueueToDeviceUid(outQueue, slot.DeviceId))
        {
            if (outQueue != 0)
            {
                CoreAudioNative.AudioQueueDispose(outQueue, 1);
            }

            slotHandle.Free();
            pipeline.Dispose();
            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = $"{slot.Name} unavailable (CoreAudio OSStatus {status}).";
            warning = warning == null ? slot.LastError : $"{warning} | {slot.LastError}";
            return false;
        }

        slot.SetActive(outQueue, slotHandle, pipeline, targetRate);

        uint bufferBytes = (uint)(Math.Max(64, targetRate * BufferDurationMs / 1000) * targetChannels * sizeof(float));
        for (int i = 0; i < BufferCount; i++)
        {
            CoreAudioNative.AudioQueueBuffer* buf = null;
            if (CoreAudioNative.AudioQueueAllocateBuffer(outQueue, bufferBytes, &buf) != 0 || buf == null)
            {
                slot.StopAndDisposeActive();
                slot.State = OutputPipelineState.Disconnected;
                slot.LastError = $"{slot.Name}: failed to allocate AudioQueue buffers.";
                warning = warning == null ? slot.LastError : $"{warning} | {slot.LastError}";
                return false;
            }

            new Span<byte>(buf->AudioData, (int)bufferBytes).Clear();
            buf->AudioDataByteSize = bufferBytes;
            CoreAudioNative.AudioQueueEnqueueBuffer(outQueue, buf, 0, 0);
        }

        int startStatus = CoreAudioNative.AudioQueueStart(outQueue, 0);
        if (startStatus != 0)
        {
            slot.StopAndDisposeActive();
            slot.State = OutputPipelineState.Disconnected;
            slot.LastError = $"{slot.Name}: failed to start playback (OSStatus {startStatus}).";
            warning = warning == null ? slot.LastError : $"{warning} | {slot.LastError}";
            return false;
        }

        return true;
    }

    private static bool BindQueueToDeviceUid(nint queue, string deviceUid)
    {
        nint cfUid = CoreAudioNative.CreateCfString(deviceUid);
        if (cfUid == 0)
        {
            return false;
        }

        try
        {
            return CoreAudioNative.AudioQueueSetProperty(
                queue,
                CoreAudioNative.KAudioQueuePropertyCurrentDevice,
                &cfUid,
                (uint)sizeof(nint)) == 0;
        }
        finally
        {
            CoreAudioNative.CfRelease(cfUid);
        }
    }

    private void StopCoreLocked()
    {
        Volatile.Write(ref _isRunning, false);
        Volatile.Write(ref _sourcePeak, 0.0f);

        nint inQueue = Interlocked.Exchange(ref _inputQueue, 0);
        if (inQueue != 0)
        {
            CoreAudioNative.AudioQueueStop(inQueue, 1);
            CoreAudioNative.AudioQueueDispose(inQueue, 1);
        }

        _slotA.StopAndDisposeActive();
        _slotB.StopAndDisposeActive();
        _slotA.ResetToIdle();
        _slotB.ResetToIdle();

        if (_routerHandle.IsAllocated)
        {
            _routerHandle.Free();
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

    private sealed class MacOutputSlot(string name)
    {
        private float _gain = BufferedOutputPipeline.DefaultGain;
        private int _delayMs;
        private bool _isMuted;

        private nint _queue;
        private GCHandle _handle;

        public bool Stopping;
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

        public void SetActive(nint queue, GCHandle handle, BufferedOutputPipeline pipeline, int rate)
        {
            Volatile.Write(ref Stopping, false);
            _queue = queue;
            _handle = handle;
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

        public void StopAndDisposeActive()
        {
            Volatile.Write(ref Stopping, true);
            nint queue = Interlocked.Exchange(ref _queue, 0);
            if (queue != 0)
            {
                CoreAudioNative.AudioQueueStop(queue, 1);
                CoreAudioNative.AudioQueueDispose(queue, 1);
            }

            BufferedOutputPipeline? pipeline;
            lock (_settingsSync)
            {
                pipeline = Interlocked.Exchange(ref LivePipeline, null);
            }
            pipeline?.Dispose();

            if (_handle.IsAllocated)
            {
                _handle.Free();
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
