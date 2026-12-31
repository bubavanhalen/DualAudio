using System.Runtime.CompilerServices;

namespace DualAudio.Audio;

/// <summary>
/// Simulated audio device service used only in headless UI verification mode (--headless)
/// or on hosts where native endpoints are unavailable.
/// </summary>
public sealed class HeadlessDeviceService : IAudioDeviceService
{
    private readonly AudioDeviceInfo[] _devices =
    [
        new AudioDeviceInfo("sim-vbcable", "CABLE Input (VB-Audio Virtual Cable)", 48000, 2, IsDefault: true),
        new AudioDeviceInfo("sim-airpods", "AirPods Pro Stereo (Bluetooth)", 44100, 2, IsDefault: false),
        new AudioDeviceInfo("sim-pixelbuds", "Pixel Buds Pro Stereo (Bluetooth)", 48000, 2, IsDefault: false),
        new AudioDeviceInfo("sim-hdmi", "HDMI Monitor Audio (NVIDIA High Definition)", 48000, 2, IsDefault: false),
    ];

    public event Action? DevicesChanged;

    public IReadOnlyList<AudioDeviceInfo> GetActiveRenderDevices() => _devices;

    public void SimulateDevicesChanged() => DevicesChanged?.Invoke();

    public void Dispose()
    {
    }
}

/// <summary>
/// Zero-allocation simulated audio router used only in headless UI verification mode (--headless)
/// or UI unit tests to exercise Start/Stop, validation, mute, gain, and sync delay without hardware.
/// </summary>
public sealed class HeadlessAudioRouter : IAudioRouter
{
    private readonly IAudioDeviceService _deviceService;
    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;
    private bool _mutedA;
    private bool _mutedB;
    private bool _hasA;
    private bool _hasB;
    private int _rateSource;
    private int _rateA;
    private int _rateB;
    private string _cachedRunningText = "Running — 48 kHz";

    public HeadlessAudioRouter(IAudioDeviceService deviceService)
    {
        _deviceService = deviceService;
    }

    public RouterStatusSnapshot Status => _status;

    public event Action<RouterStatusSnapshot>? StatusChanged;

    public float LastGainA { get; private set; } = BufferedOutputPipeline.DefaultGain;
    public int LastDelayMsA { get; private set; }
    public bool LastMutedA => _mutedA;

    public float LastGainB { get; private set; } = BufferedOutputPipeline.DefaultGain;
    public int LastDelayMsB { get; private set; }
    public bool LastMutedB => _mutedB;

    public bool Start(string sourceDeviceId, OutputChannelSettings outputA, OutputChannelSettings outputB)
    {
        if (string.IsNullOrWhiteSpace(sourceDeviceId))
        {
            PublishError("Select a source loopback device before starting.");
            return false;
        }

        _hasA = !string.IsNullOrWhiteSpace(outputA.DeviceId);
        _hasB = !string.IsNullOrWhiteSpace(outputB.DeviceId);

        if (!_hasA && !_hasB)
        {
            PublishError("Select at least one output device (Output A or Output B).");
            return false;
        }

        if (_hasA && string.Equals(sourceDeviceId, outputA.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            PublishError("Source device cannot match Output A — routing loopback back to itself causes audio feedback.");
            return false;
        }

        if (_hasB && string.Equals(sourceDeviceId, outputB.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            PublishError("Source device cannot match Output B — routing loopback back to itself causes audio feedback.");
            return false;
        }

        IReadOnlyList<AudioDeviceInfo> devices = _deviceService.GetActiveRenderDevices();
        _rateSource = FindRate(devices, sourceDeviceId, 48000);
        _rateA = _hasA ? FindRate(devices, outputA.DeviceId!, 44100) : 0;
        _rateB = _hasB ? FindRate(devices, outputB.DeviceId!, 48000) : 0;
        _cachedRunningText = FormatRunningRate(_rateSource);

        LastGainA = BufferedOutputPipeline.SanitizeGain(outputA.Gain);
        LastDelayMsA = Math.Clamp(outputA.DelayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        _mutedA = outputA.IsMuted;

        LastGainB = BufferedOutputPipeline.SanitizeGain(outputB.Gain);
        LastDelayMsB = Math.Clamp(outputB.DelayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        _mutedB = outputB.IsMuted;

        PublishRunning();
        return true;
    }

    public void Stop()
    {
        _status = RouterStatusSnapshot.Stopped;
        StatusChanged?.Invoke(_status);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UpdateOutputA(float gain, int delayMs, bool isMuted)
    {
        LastGainA = BufferedOutputPipeline.SanitizeGain(gain);
        LastDelayMsA = Math.Clamp(delayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        if (_mutedA != isMuted)
        {
            _mutedA = isMuted;
            if (_status.IsRunning)
            {
                PublishRunning();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UpdateOutputB(float gain, int delayMs, bool isMuted)
    {
        LastGainB = BufferedOutputPipeline.SanitizeGain(gain);
        LastDelayMsB = Math.Clamp(delayMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        if (_mutedB != isMuted)
        {
            _mutedB = isMuted;
            if (_status.IsRunning)
            {
                PublishRunning();
            }
        }
    }

    public void NotifyDevicesChanged()
    {
    }

    public AudioLevels ReadLevels()
    {
        if (!_status.IsRunning)
        {
            return AudioLevels.Zero;
        }

        const float sourcePeak = 0.72f;
        float peakA = (!_hasA || _mutedA) ? 0.0f : Math.Clamp(sourcePeak * LastGainA, 0.0f, 1.0f);
        float peakB = (!_hasB || _mutedB) ? 0.0f : Math.Clamp(sourcePeak * LastGainB, 0.0f, 1.0f);
        return new AudioLevels(sourcePeak, peakA, peakB);
    }

    public void Dispose()
    {
        _status = RouterStatusSnapshot.Stopped;
    }

    private void PublishRunning()
    {
        _status = new RouterStatusSnapshot(
            IsRunning: true,
            SourceSampleRate: _rateSource,
            SourceChannels: 2,
            StatusText: _cachedRunningText,
            ErrorMessage: null,
            OutputAState: !_hasA ? OutputPipelineState.Disabled : _mutedA ? OutputPipelineState.Muted : OutputPipelineState.Active,
            OutputASampleRate: _rateA,
            OutputBState: !_hasB ? OutputPipelineState.Disabled : _mutedB ? OutputPipelineState.Muted : OutputPipelineState.Active,
            OutputBSampleRate: _rateB);

        StatusChanged?.Invoke(_status);
    }

    private void PublishError(string message)
    {
        _status = new RouterStatusSnapshot(
            IsRunning: false,
            SourceSampleRate: 0,
            SourceChannels: 0,
            StatusText: "Stopped — Error",
            ErrorMessage: message,
            OutputAState: OutputPipelineState.Idle,
            OutputASampleRate: 0,
            OutputBState: OutputPipelineState.Idle,
            OutputBSampleRate: 0);

        StatusChanged?.Invoke(_status);
    }

    private static string FormatRunningRate(int sampleRate) => sampleRate switch
    {
        48000 => "Running — 48 kHz",
        44100 => "Running — 44.1 kHz",
        96000 => "Running — 96 kHz",
        192000 => "Running — 192 kHz",
        _ when (sampleRate % 1000) == 0 => $"Running — {sampleRate / 1000} kHz",
        _ => $"Running — {sampleRate / 1000.0:0.#} kHz",
    };

    private static int FindRate(IReadOnlyList<AudioDeviceInfo> devices, string id, int fallback)
    {
        for (int i = 0; i < devices.Count; i++)
        {
            if (string.Equals(devices[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return devices[i].SampleRate;
            }
        }

        return fallback;
    }
}
