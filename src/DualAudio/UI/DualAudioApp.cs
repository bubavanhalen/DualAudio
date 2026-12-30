using DualAudio.Audio;
using DualAudio.Tray;

namespace DualAudio.UI;

/// <summary>
/// Clean, compact single-window CushtyUI frontend for DualAudio with native cross-platform
/// System Tray / Menu Bar integration (Windows, Linux, macOS) and close-to-tray support.
/// </summary>
public sealed partial class DualAudioApp : App
{
    private const int SourceSelectId = 1;
    private const int OutputACardId = 10;
    private const int OutputBCardId = 20;

    private static readonly string SourceHintText = OperatingSystem.IsMacOS()
        ? "Choose a virtual loopback device to capture system audio (e.g., BlackHole 2ch)."
        : OperatingSystem.IsLinux()
            ? "Choose a PipeWire/PulseAudio playback sink to capture via its loopback monitor."
            : "Choose the playback endpoint to capture via WASAPI Loopback (e.g., VB-Cable or an unused HDMI output).";

    private readonly IAudioDeviceService _deviceService;
    private readonly IAudioRouter _router;
    private readonly ITrayService _trayService;

    private readonly SelectState _sourceSelect = new(0);
    private readonly SelectState _outputASelect = new(0);
    private readonly SelectState _outputBSelect = new(0);

    // Volume sliders use 0–150% integer steps (mapped to 0.0–1.5 software gain, default 1.0 = 100%).
    private readonly SliderState _volumeA = new(min: 0f, max: 150f, value: 100f, step: 1f);
    private readonly SliderState _volumeB = new(min: 0f, max: 150f, value: 100f, step: 1f);

    // Manual sync delay sliders: 0–300 ms in 1 ms steps.
    private readonly SliderState _delayA = new(min: 0f, max: 300f, value: 0f, step: 1f);
    private readonly SliderState _delayB = new(min: 0f, max: 300f, value: 0f, step: 1f);

    private IReadOnlyList<AudioDeviceInfo> _devices = [];
    private SelectOption[] _sourceOptions = [new SelectOption("No active audio devices")];
    private SelectOption[] _outputOptions = [new SelectOption("None (Disabled)", "Skip this output")];

    private bool _mutedA;
    private bool _mutedB;
    private bool _isWindowVisible = true;
    private bool _quitRequested;

    private readonly Lock _statusSync = new();
    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;
    private RouterStatusSnapshot _pendingStatus;
    private bool _hasPendingStatus;
    private string? _errorMessage;
    private bool _disposed;

    public DualAudioApp(
        IAudioDeviceService deviceService,
        IAudioRouter router,
        ITrayService? trayService = null)
    {
        _deviceService = deviceService ?? throw new ArgumentNullException(nameof(deviceService));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _trayService = trayService ?? new NoOpTrayService();
    }

    protected override void Started(UiContext ui)
    {
        _deviceService.DevicesChanged += OnSystemDevicesChanged;
        _router.StatusChanged += OnRouterStatusChanged;
        _trayService.CommandInvoked += OnTrayCommand;

        RefreshDevicesInternal(selectInitialDefaults: true);
        _trayService.Start(Window.Native, BuildTrayState());
    }

    public override bool OnCloseRequested(UiContext ui, CloseReason reason)
    {
        if (_quitRequested || reason is CloseReason.Shutdown or CloseReason.LogOff || !_trayService.IsActive)
        {
            return true;
        }

        HideWindowToTray();
        return false;
    }

    public override void OnClosed(UiContext ui)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _trayService.CommandInvoked -= OnTrayCommand;
        _deviceService.DevicesChanged -= OnSystemDevicesChanged;
        _router.StatusChanged -= OnRouterStatusChanged;

        _router.Stop();
        _router.Dispose();
        _deviceService.Dispose();
        _trayService.Dispose();
    }

    protected override void Render()
    {
        bool stackedOutputs = Below(640);
        bool narrowSource = Below(480);

        using (Content("DualAudio").Pad(18).Gap(12))
        {
            RenderHeader();

            using (Column().Grow().Gap(12).ScrollY())
            {
                if (_errorMessage != null)
                {
                    Banner(NoticeKind.Error, _errorMessage, DismissErrorCommand);
                }

                RenderSourceCard(narrowSource);

                using (Row().Gap(12).Direction(stackedOutputs ? Axis.Column : Axis.Row))
                {
                    RenderOutputCard(
                        key: OutputACardId,
                        title: "Output A",
                        deviceFieldLabel: "Output A Device",
                        volumeLabel: "Output A Volume",
                        delayLabel: "Output A Sync Delay",
                        muteLabel: "Mute Output A",
                        selectState: _outputASelect,
                        volumeSlider: _volumeA,
                        delaySlider: _delayA,
                        isMuted: _mutedA,
                        pipelineState: _status.OutputAState,
                        activeSampleRate: _status.OutputASampleRate,
                        stacked: stackedOutputs,
                        deviceChanged: OutputADeviceChangedCommand,
                        volumeChanged: OutputAVolumeChangedCommand,
                        delayChanged: OutputADelayChangedCommand,
                        toggleMute: ToggleMuteACommand);

                    RenderOutputCard(
                        key: OutputBCardId,
                        title: "Output B",
                        deviceFieldLabel: "Output B Device",
                        volumeLabel: "Output B Volume",
                        delayLabel: "Output B Sync Delay",
                        muteLabel: "Mute Output B",
                        selectState: _outputBSelect,
                        volumeSlider: _volumeB,
                        delaySlider: _delayB,
                        isMuted: _mutedB,
                        pipelineState: _status.OutputBState,
                        activeSampleRate: _status.OutputBSampleRate,
                        stacked: stackedOutputs,
                        deviceChanged: OutputBDeviceChangedCommand,
                        volumeChanged: OutputBVolumeChangedCommand,
                        delayChanged: OutputBDelayChangedCommand,
                        toggleMute: ToggleMuteBCommand);
                }
            }

            Divider();
            RenderTransportBar();
        }
    }

    private void RenderHeader()
    {
        using (Row().Gap(12).ItemsCenter())
        {
            using (Column().Grow().Gap(2))
            {
                Text("DualAudio").Title().Bold();
                Text("Route system audio simultaneously to two Bluetooth outputs").Small().Muted().Wrap();
            }

            if (_status.IsRunning)
            {
                Badge("LIVE", NoticeKind.Success);
            }
            else
            {
                Badge("STOPPED", NoticeKind.Neutral);
            }
        }
    }

    private void RenderSourceCard(bool narrow)
    {
        using (Card().Pad(14).Gap(8))
        {
            Text("Source Device").Heading().Bold();
            Text(SourceHintText)
                .Small()
                .Muted()
                .Wrap();

            using (Row().Gap(10).ItemsStart().Direction(narrow ? Axis.Column : Axis.Row))
            {
                using (Field("Loopback Source").FillWidth(narrow).Grow(narrow ? 0 : 1))
                {
                    Select(_sourceSelect, _sourceOptions, SourceDeviceChangedCommand, id: SourceSelectId)
                        .FillWidth()
                        .Disabled(_status.IsRunning || _devices.Count == 0);
                }

                if (narrow)
                {
                    Button("Refresh Devices", RefreshDevicesCommand);
                }
                else
                {
                    using (Field(""))
                    {
                        Button("Refresh", RefreshDevicesCommand, label: "Refresh Devices");
                    }
                }
            }
        }
    }

    private void RenderOutputCard(
        int key,
        string title,
        string deviceFieldLabel,
        string volumeLabel,
        string delayLabel,
        string muteLabel,
        SelectState selectState,
        SliderState volumeSlider,
        SliderState delaySlider,
        bool isMuted,
        OutputPipelineState pipelineState,
        int activeSampleRate,
        bool stacked,
        Command deviceChanged,
        Command volumeChanged,
        Command delayChanged,
        Command toggleMute)
    {
        int volumePercent = (int)MathF.Round(volumeSlider.Value);
        int delayMs = (int)MathF.Round(delaySlider.Value);

        using (Card(id: key).Pad(14).Gap(10).FillWidth(stacked).Share(!stacked))
        {
            using (Row().Gap(8).ItemsCenter())
            {
                Text(title).Heading().Bold().Grow();
                RenderOutputBadge(pipelineState, isMuted, activeSampleRate);
            }

            using (Field(deviceFieldLabel))
            {
                Select(selectState, _outputOptions, deviceChanged)
                    .FillWidth()
                    .Disabled(_status.IsRunning);
            }

            using (Column().Gap(4))
            {
                using (Row().Gap(8).ItemsCenter())
                {
                    Text("Volume").Decorative().Small().Bold().Grow();
                    Text($"{volumePercent}%").Small().Muted();
                }

                Slider(volumeSlider, volumeChanged, label: volumeLabel).FillWidth();
            }

            using (Column().Gap(4))
            {
                using (Row().Gap(8).ItemsCenter())
                {
                    Text("Sync Delay").Decorative().Small().Bold().Grow();
                    Text($"{delayMs} ms").Small().Muted();
                }

                Slider(delaySlider, delayChanged, label: delayLabel).FillWidth();
            }

            Switch("Mute", isMuted, toggleMute, label: muteLabel);
        }
    }

    private void RenderOutputBadge(OutputPipelineState state, bool isMuted, int activeSampleRate)
    {
        if (!_status.IsRunning)
        {
            if (isMuted)
            {
                Badge("Muted", NoticeKind.Warning);
            }
            else
            {
                Badge("Ready", NoticeKind.Neutral);
            }

            return;
        }

        switch (state)
        {
            case OutputPipelineState.Active:
                if (activeSampleRate > 0)
                {
                    int wholeKhz = activeSampleRate / 1000;
                    if (activeSampleRate % 1000 == 0)
                    {
                        Badge($"{wholeKhz} kHz", NoticeKind.Success);
                    }
                    else
                    {
                        double khz = activeSampleRate / 1000.0;
                        Badge($"{khz:0.#} kHz", NoticeKind.Success);
                    }
                }
                else
                {
                    Badge("Active", NoticeKind.Success);
                }

                break;

            case OutputPipelineState.Muted:
                Badge("Muted", NoticeKind.Warning);
                break;

            case OutputPipelineState.Disconnected:
                Badge("Disconnected", NoticeKind.Error);
                break;

            case OutputPipelineState.Disabled:
                Badge("Off", NoticeKind.Neutral);
                break;

            default:
                Badge("Error", NoticeKind.Error);
                break;
        }
    }

    private void RenderTransportBar()
    {
        ColorF dotColor = GetStatusDotColor();
        bool canStart = _devices.Count > 0 && (GetSelectedOutputId(_outputASelect) != null || GetSelectedOutputId(_outputBSelect) != null);

        using (Row().Gap(12).ItemsCenter().WrapItems())
        {
            if (_status.IsRunning)
            {
                Button("Stop Routing", ToggleRoutingCommand, ButtonKind.Destructive);
            }
            else
            {
                Button("Start Routing", ToggleRoutingCommand, ButtonKind.Primary).Disabled(!canStart);
            }

            using (Row().Grow().Gap(8).ItemsCenter())
            {
                Box().Decorative().Size(10).Fill(dotColor).Pill();
                Text(_status.StatusText).Small().Bold().Grow().Wrap();
            }

            if (_trayService.IsActive)
            {
                Button("Hide to Tray", HideToTrayCommand, ButtonKind.Standard);
            }
        }
    }

    private ColorF GetStatusDotColor()
    {
        if (!_status.IsRunning)
        {
            return _errorMessage != null ? Colors.Error : Colors.MutedText;
        }

        if (_status.OutputAState == OutputPipelineState.Disconnected
            || _status.OutputBState == OutputPipelineState.Disconnected)
        {
            return Colors.Warning;
        }

        return Colors.Success;
    }

    [Command]
    private void RefreshDevices()
    {
        RefreshDevicesInternal(selectInitialDefaults: false);
        _router.NotifyDevicesChanged();
    }

    [Command]
    private void SystemDevicesChanged()
    {
        RefreshDevicesInternal(selectInitialDefaults: false);
        _router.NotifyDevicesChanged();
    }

    [Command]
    private void SyncRouterStatus()
    {
        RouterStatusSnapshot latest;
        using (_statusSync.EnterScope())
        {
            if (!_hasPendingStatus)
            {
                return;
            }

            latest = _pendingStatus;
            _hasPendingStatus = false;
        }

        _status = latest;
        _errorMessage = latest.ErrorMessage;
        SyncTrayState();
    }

    [Command]
    private void ToggleRouting()
    {
        if (_status.IsRunning)
        {
            _errorMessage = null;
            _router.Stop();
            _status = _router.Status;
            SyncTrayState();
            return;
        }

        string? sourceId = GetSelectedSourceId();
        if (sourceId == null)
        {
            _errorMessage = "No active source audio device found. Connect an audio endpoint and click Refresh.";
            return;
        }

        var outputA = new OutputChannelSettings(
            DeviceId: GetSelectedOutputId(_outputASelect),
            Gain: _volumeA.Value / 100.0f,
            DelayMs: (int)MathF.Round(_delayA.Value),
            IsMuted: _mutedA);

        var outputB = new OutputChannelSettings(
            DeviceId: GetSelectedOutputId(_outputBSelect),
            Gain: _volumeB.Value / 100.0f,
            DelayMs: (int)MathF.Round(_delayB.Value),
            IsMuted: _mutedB);

        _errorMessage = null;
        _router.Start(sourceId, outputA, outputB);
        _status = _router.Status;
        _errorMessage = _status.ErrorMessage;
        SyncTrayState();
    }

    [Command]
    private void HideToTray() => HideWindowToTray();

    [Command]
    private void HandleTrayCommand(int commandCode)
    {
        switch ((TrayCommand)commandCode)
        {
            case TrayCommand.ToggleWindow:
                if (_isWindowVisible)
                {
                    HideWindowToTray();
                }
                else
                {
                    RestoreWindowFromTray();
                }

                break;

            case TrayCommand.ShowWindow:
                RestoreWindowFromTray();
                break;

            case TrayCommand.HideWindow:
                HideWindowToTray();
                break;

            case TrayCommand.ToggleRouting:
                ToggleRouting();
                break;

            case TrayCommand.ToggleMuteA:
                ToggleMuteA();
                break;

            case TrayCommand.ToggleMuteB:
                ToggleMuteB();
                break;

            case TrayCommand.RefreshDevices:
                RefreshDevices();
                break;

            case TrayCommand.Quit:
                _quitRequested = true;
                Window.Close();
                break;
        }
    }

    [Command]
    private void SourceDeviceChanged()
    {
        _errorMessage = null;
    }

    [Command]
    private void OutputADeviceChanged()
    {
        _errorMessage = null;
    }

    [Command]
    private void OutputBDeviceChanged()
    {
        _errorMessage = null;
    }

    [Command]
    private void OutputAVolumeChanged() => PushOutputASettings(refreshStatus: false);

    [Command]
    private void OutputBVolumeChanged() => PushOutputBSettings(refreshStatus: false);

    [Command]
    private void OutputADelayChanged() => PushOutputASettings(refreshStatus: false);

    [Command]
    private void OutputBDelayChanged() => PushOutputBSettings(refreshStatus: false);

    [Command]
    private void ToggleMuteA()
    {
        _mutedA = !_mutedA;
        PushOutputASettings(refreshStatus: true);
    }

    [Command]
    private void ToggleMuteB()
    {
        _mutedB = !_mutedB;
        PushOutputBSettings(refreshStatus: true);
    }

    [Command]
    private void DismissError()
    {
        _errorMessage = null;
    }

    private void HideWindowToTray()
    {
        if (!_trayService.SetWindowVisible(Window.Native, visible: false))
        {
            Window.Minimize();
        }

        _isWindowVisible = false;
        SyncTrayState();
    }

    private void RestoreWindowFromTray()
    {
        if (!_trayService.SetWindowVisible(Window.Native, visible: true))
        {
            Window.State = WindowState.Normal;
        }

        Window.Raise();
        _isWindowVisible = true;
        SyncTrayState();
    }

    private void PushOutputASettings(bool refreshStatus)
    {
        _router.UpdateOutputA(
            gain: _volumeA.Value / 100.0f,
            delayMs: (int)MathF.Round(_delayA.Value),
            isMuted: _mutedA);

        if (refreshStatus)
        {
            _status = _router.Status;
            SyncTrayState();
        }
    }

    private void PushOutputBSettings(bool refreshStatus)
    {
        _router.UpdateOutputB(
            gain: _volumeB.Value / 100.0f,
            delayMs: (int)MathF.Round(_delayB.Value),
            isMuted: _mutedB);

        if (refreshStatus)
        {
            _status = _router.Status;
            SyncTrayState();
        }
    }

    private void SyncTrayState() => _trayService.UpdateState(BuildTrayState());

    private TrayState BuildTrayState() => new(
        IsRunning: _status.IsRunning,
        IsWindowVisible: _isWindowVisible,
        IsOutputAMuted: _mutedA,
        IsOutputBMuted: _mutedB,
        StatusText: _status.StatusText);

    private void OnTrayCommand(TrayCommand command)
    {
        if (!_disposed)
        {
            Post(HandleTrayCommandCommand((int)command));
        }
    }

    private void OnSystemDevicesChanged()
    {
        if (!_disposed)
        {
            Post(SystemDevicesChangedCommand);
        }
    }

    private void OnRouterStatusChanged(RouterStatusSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        using (_statusSync.EnterScope())
        {
            _pendingStatus = snapshot;
            _hasPendingStatus = true;
        }

        Post(SyncRouterStatusCommand);
    }

    private void RefreshDevicesInternal(bool selectInitialDefaults)
    {
        string? prevSourceId = selectInitialDefaults ? null : GetSelectedSourceId();
        string? prevOutputAId = selectInitialDefaults ? null : GetSelectedOutputId(_outputASelect);
        string? prevOutputBId = selectInitialDefaults ? null : GetSelectedOutputId(_outputBSelect);

        IReadOnlyList<AudioDeviceInfo> devices = _deviceService.GetActiveRenderDevices();
        _devices = devices;

        if (devices.Count == 0)
        {
            _sourceOptions = [new SelectOption("No active audio devices")];
            _outputOptions = [new SelectOption("None (Disabled)", "Connect a Bluetooth or audio device")];
            _sourceSelect.Selected = 0;
            _outputASelect.Selected = 0;
            _outputBSelect.Selected = 0;
            return;
        }

        var sourceOptions = new SelectOption[devices.Count];
        var outputOptions = new SelectOption[devices.Count + 1];
        outputOptions[0] = new SelectOption("None (Disabled)", "Skip this output");

        for (int i = 0; i < devices.Count; i++)
        {
            AudioDeviceInfo device = devices[i];
            string secondary = FormatDeviceSubtitle(device);
            var option = new SelectOption(device.FriendlyName, secondary);
            sourceOptions[i] = option;
            outputOptions[i + 1] = option;
        }

        _sourceOptions = sourceOptions;
        _outputOptions = outputOptions;

        if (selectInitialDefaults)
        {
            _sourceSelect.Selected = 0;
            _outputASelect.Selected = devices.Count > 1 ? 2 : 0;
            _outputBSelect.Selected = devices.Count > 2 ? 3 : 0;
            return;
        }

        int foundSource = FindDeviceIndex(devices, prevSourceId);
        _sourceSelect.Selected = foundSource >= 0 ? foundSource : 0;

        int foundA = FindDeviceIndex(devices, prevOutputAId);
        _outputASelect.Selected = foundA >= 0 ? foundA + 1 : 0;

        int foundB = FindDeviceIndex(devices, prevOutputBId);
        _outputBSelect.Selected = foundB >= 0 ? foundB + 1 : 0;
    }

    private string? GetSelectedSourceId()
    {
        int idx = _sourceSelect.Selected;
        return (uint)idx < (uint)_devices.Count ? _devices[idx].Id : null;
    }

    private string? GetSelectedOutputId(SelectState select)
    {
        int idx = select.Selected - 1;
        return (uint)idx < (uint)_devices.Count ? _devices[idx].Id : null;
    }

    private static int FindDeviceIndex(IReadOnlyList<AudioDeviceInfo> devices, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return -1;
        }

        for (int i = 0; i < devices.Count; i++)
        {
            if (string.Equals(devices[i].Id, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string FormatDeviceSubtitle(AudioDeviceInfo device)
    {
        string rate = (device.SampleRate % 1000) == 0
            ? $"{device.SampleRate / 1000} kHz"
            : $"{device.SampleRate / 1000.0:0.#} kHz";

        string channels = device.Channels switch
        {
            1 => "Mono",
            2 => "Stereo",
            6 => "5.1",
            8 => "7.1",
            _ => $"{device.Channels} ch",
        };

        return device.IsDefault
            ? $"{rate} · {channels} · Default"
            : $"{rate} · {channels}";
    }
}
