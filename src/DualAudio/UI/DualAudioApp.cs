using CushtyUI.Compositing;
using DualAudio.Audio;
using DualAudio.Tray;

namespace DualAudio.UI;

/// <summary>
/// Native Windows 11 Settings-aligned Fluent frontend for DualAudio: frameless Mica translucency,
/// automatic Windows system accent color sync, live GPU audio waveform (Plot), music-reactive signal
/// bridge, peak-hold VU meters, Native AOT auto-save settings, Fluent toasts, and keyboard shortcuts.
/// </summary>
public sealed partial class DualAudioApp : App
{
    private const int SourceSelectId = 1;
    private const int OutputACardId = 10;
    private const int OutputBCardId = 20;
    private const int DelayStepMs = 10;
    private const int WaveformSlots = 48;
    private const double MeterPollIntervalSeconds = 0.05;
    private const double PeakHoldDurationSeconds = 0.85;

    private static readonly float[] VisualizerWeights = [0.38f, 0.70f, 0.96f, 1.00f, 0.88f, 0.64f, 0.34f];
    private static readonly float[] VisualizerPeriods = [1.20f, 0.95f, 0.82f, 0.76f, 0.88f, 1.02f, 1.28f];

    // Smooth deterministic waveform envelope used in headless mode so screenshots show realistic audio motion at 0 B.
    private static readonly float[] HeadlessLiveWave =
    [
        0.16f, 0.24f, 0.38f, 0.56f, 0.44f, 0.32f, 0.52f, 0.74f,
        0.62f, 0.48f, 0.36f, 0.64f, 0.82f, 0.70f, 0.46f, 0.30f,
        0.42f, 0.66f, 0.88f, 0.76f, 0.52f, 0.38f, 0.58f, 0.78f,
        0.68f, 0.44f, 0.28f, 0.50f, 0.72f, 0.84f, 0.60f, 0.42f,
        0.34f, 0.62f, 0.80f, 0.66f, 0.48f, 0.36f, 0.54f, 0.74f,
        0.64f, 0.46f, 0.32f, 0.52f, 0.68f, 0.54f, 0.38f, 0.24f,
    ];

    private static readonly string SourceModeLabel = OperatingSystem.IsMacOS()
        ? "CoreAudio"
        : OperatingSystem.IsLinux()
            ? "PipeWire"
            : "WASAPI";

    private readonly IAudioDeviceService _deviceService;
    private readonly IAudioRouter _router;
    private readonly ITrayService _trayService;
    private readonly string? _settingsDirectoryOverride;

    private Theme _darkTheme = DualAudioTheme.Dark;
    private Theme _lightTheme = DualAudioTheme.Light;
    private Theme _systemTheme = DualAudioTheme.System;
    private string _themePreference = "system";

    private readonly SelectState _sourceSelect = new(0);
    private readonly SelectState _outputASelect = new(0);
    private readonly SelectState _outputBSelect = new(0);

    // Volume sliders use 0–150% integer steps (mapped to 0.0–1.5 software gain, default 1.0 = 100%).
    private readonly SliderState _volumeA = new(min: 0f, max: 150f, value: 100f, step: 1f);
    private readonly SliderState _volumeB = new(min: 0f, max: 150f, value: 100f, step: 1f);

    // Manual sync delay sliders: 0–300 ms in 1 ms steps.
    private readonly SliderState _delayA = new(min: 0f, max: 300f, value: 0f, step: 1f);
    private readonly SliderState _delayB = new(min: 0f, max: 300f, value: 0f, step: 1f);

    // GPU scrolling waveform series (changed in place: 0 B steady-state allocations).
    private readonly PlotSeries _waveformSeries = new(WaveformSlots);
    private readonly float[] _waveformResetBuffer = new float[WaveformSlots];
    private readonly ToastState _toasts = new();

    private IReadOnlyList<AudioDeviceInfo> _devices = [];
    private SelectOption[] _sourceOptions = [new SelectOption("No active audio devices")];
    private SelectOption[] _outputOptions = [new SelectOption("None (Disabled)", "Skip this output")];

    private bool _mutedA;
    private bool _mutedB;
    private bool _isWindowVisible = true;
    private bool _quitRequested;
    private bool _settingsDirty;

    // Smoothed UI audio peak envelopes + studio peak-hold markers (0..1) updated lock-free while streaming.
    private float _smoothedSourceLevel;
    private float _smoothedLevelA;
    private float _smoothedLevelB;
    private float _peakHoldA;
    private float _peakHoldB;
    private double _peakHoldUntilA;
    private double _peakHoldUntilB;
    private double _waveformPhase;

    private readonly Lock _statusSync = new();
    private RouterStatusSnapshot _status = RouterStatusSnapshot.Stopped;
    private RouterStatusSnapshot _pendingStatus;
    private bool _hasPendingStatus;
    private string? _errorMessage;
    private bool _disposed;

    public DualAudioApp(
        IAudioDeviceService deviceService,
        IAudioRouter router,
        ITrayService? trayService = null,
        string? settingsDirectoryOverride = null)
    {
        _deviceService = deviceService ?? throw new ArgumentNullException(nameof(deviceService));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _trayService = trayService ?? new NoOpTrayService();
        _settingsDirectoryOverride = settingsDirectoryOverride;

        _waveformSeries.SetRange(0f, 1.05f);
        ResetWaveformToIdle();

        Theme = _systemTheme;
    }

    protected override void Started(UiContext ui)
    {
        _deviceService.DevicesChanged += OnSystemDevicesChanged;
        _router.StatusChanged += OnRouterStatusChanged;
        _trayService.CommandInvoked += OnTrayCommand;

        if (!IsHeadless)
        {
            ApplySystemAccentColor();
        }

        RefreshDevicesInternal(selectInitialDefaults: true);
        RestoreSavedSettingsIfAvailable();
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
        SaveSettingsIfEnabled(force: true);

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
        UpdateLiveMeterEnvelopes();

        // Global keyboard shortcuts (never conflict with focused button Space or slider arrow keys).
        Shortcut(Keys.Space, KeyModifiers.Ctrl, ToggleRoutingCommand);
        Shortcut(Keys.D1, KeyModifiers.Ctrl, ToggleMuteACommand);
        Shortcut(Keys.D2, KeyModifiers.Ctrl, ToggleMuteBCommand);
        Shortcut(Keys.R, KeyModifiers.Ctrl, RefreshDevicesCommand);

        DualAudioColors palette = Colors.App<DualAudioColors>();
        bool stackedOutputs = Below(680);
        bool compactChrome = Below(560);

        RenderUnifiedTitleBar(palette, compactChrome);

        using (Content("DualAudio").PadX(compactChrome ? 14 : 24).PadTop(8).PadBottom(18).Gap(14))
        {
            RenderPageHeader(palette, compactChrome);

            using (Column().Grow().Gap(12).ScrollY())
            {
                if (_errorMessage != null)
                {
                    Banner(NoticeKind.Error, _errorMessage, DismissErrorCommand)
                        .Animate(DualAudioTheme.SpringSnappy);
                }

                RenderSourceCard(palette, compactChrome);

                using (Row().Gap(12).Direction(stackedOutputs ? Axis.Column : Axis.Row))
                {
                    RenderOutputCard(
                        key: OutputACardId,
                        title: "Output A",
                        deviceFieldLabel: "Output A Device",
                        volumeLabel: "Output A Volume",
                        delayLabel: "Output A Sync Delay",
                        muteLabel: "Mute Output A",
                        muteTooltip: "Mute Output A (Ctrl+1)",
                        decDelayLabel: "Decrease Output A Sync Delay by 10 ms",
                        incDelayLabel: "Increase Output A Sync Delay by 10 ms",
                        resetDelayLabel: "Reset Output A Sync Delay",
                        selectState: _outputASelect,
                        volumeSlider: _volumeA,
                        delaySlider: _delayA,
                        isMuted: _mutedA,
                        pipelineState: _status.OutputAState,
                        activeSampleRate: _status.OutputASampleRate,
                        liveLevel: _smoothedLevelA,
                        peakHold: _peakHoldA,
                        channelAccent: palette.ChannelA,
                        channelSoft: palette.ChannelASoft,
                        channelText: palette.ChannelAText,
                        channelGradEnd: palette.ChannelAGradientEnd,
                        palette: palette,
                        stacked: stackedOutputs,
                        deviceChanged: OutputADeviceChangedCommand,
                        volumeChanged: OutputAVolumeChangedCommand,
                        delayChanged: OutputADelayChangedCommand,
                        nudgeDelayDown: NudgeDelayADownCommand,
                        nudgeDelayUp: NudgeDelayAUpCommand,
                        resetDelay: ResetDelayACommand,
                        toggleMute: ToggleMuteACommand);

                    RenderOutputCard(
                        key: OutputBCardId,
                        title: "Output B",
                        deviceFieldLabel: "Output B Device",
                        volumeLabel: "Output B Volume",
                        delayLabel: "Output B Sync Delay",
                        muteLabel: "Mute Output B",
                        muteTooltip: "Mute Output B (Ctrl+2)",
                        decDelayLabel: "Decrease Output B Sync Delay by 10 ms",
                        incDelayLabel: "Increase Output B Sync Delay by 10 ms",
                        resetDelayLabel: "Reset Output B Sync Delay",
                        selectState: _outputBSelect,
                        volumeSlider: _volumeB,
                        delaySlider: _delayB,
                        isMuted: _mutedB,
                        pipelineState: _status.OutputBState,
                        activeSampleRate: _status.OutputBSampleRate,
                        liveLevel: _smoothedLevelB,
                        peakHold: _peakHoldB,
                        channelAccent: palette.ChannelB,
                        channelSoft: palette.ChannelBSoft,
                        channelText: palette.ChannelBText,
                        channelGradEnd: palette.ChannelBGradientEnd,
                        palette: palette,
                        stacked: stackedOutputs,
                        deviceChanged: OutputBDeviceChangedCommand,
                        volumeChanged: OutputBVolumeChangedCommand,
                        delayChanged: OutputBDelayChangedCommand,
                        nudgeDelayDown: NudgeDelayBDownCommand,
                        nudgeDelayUp: NudgeDelayBUpCommand,
                        resetDelay: ResetDelayBCommand,
                        toggleMute: ToggleMuteBCommand);
                }
            }
        }

        // Non-intrusive Fluent toasts stacked in bottom-right corner.
        Toasts(_toasts, ToastChangedCommand);
    }

    private void RenderUnifiedTitleBar(DualAudioColors palette, bool compact)
    {
        bool isLive = _status.IsRunning;

        using (TitleBar().PadStart(14).Gap(8).ItemsCenter())
        {
            WindowButtons(TitleBarSide.Start);

            Icon(isLive ? DualAudioIcons.BrandMarkLive : DualAudioIcons.BrandMarkIdle, id: "brand-mark")
                .Decorative()
                .Size(16)
                .Morph("brand-mark")
                .Animate(DualAudioTheme.SpringSnappy);

            Text("DualAudio").Caption().Muted().Ellipsis();

            if (isLive && !compact)
            {
                using (Row(id: "title-live-pill")
                    .PadX(7)
                    .PadY(1)
                    .Gap(5)
                    .ItemsCenter()
                    .Pill()
                    .Fill(palette.LiveSoft)
                    .Animate(DualAudioTheme.SpringSnappy))
                {
                    Box()
                        .Decorative()
                        .Size(5)
                        .Pill()
                        .Fill(palette.Live)
                        .Loop(LoopKind.Bounce, 1.4f);

                    Text("Live")
                        .Caption()
                        .Bold()
                        .TextColor(palette.LiveText)
                        .Loop(LoopKind.Shimmer, 2.4f, from: 0.65f);
                }
            }

            Spacer();

            using (Row().PadEnd(4).ItemsCenter())
            {
                Button(
                        Colors.IsDark ? DualAudioIcons.Sun : DualAudioIcons.Moon,
                        ToggleThemeCommand,
                        ButtonKind.Ghost,
                        label: Colors.IsDark ? "Switch to Light Theme" : "Switch to Dark Theme")
                    .Tooltip(Colors.IsDark ? "Switch to Light Theme" : "Switch to Dark Theme");
            }

            WindowButtons(TitleBarSide.End);
        }
    }

    private void RenderPageHeader(DualAudioColors palette, bool compact)
    {
        bool isLive = _status.IsRunning;
        bool canStart = _devices.Count > 0
            && (GetSelectedOutputId(_outputASelect) != null || GetSelectedOutputId(_outputBSelect) != null);
        ColorF dotColor = GetStatusDotColor(palette, canStart);

        int delayDelta = Math.Abs((int)MathF.Round(_delayA.Value) - (int)MathF.Round(_delayB.Value));
        int activeOutputs = (GetSelectedOutputId(_outputASelect) != null ? 1 : 0)
            + (GetSelectedOutputId(_outputBSelect) != null ? 1 : 0);

        using (Row(id: "page-header")
            .Gap(12)
            .ItemsCenter()
            .WrapItems())
        {
            using (Column().MinWidth(0).Grow().Gap(3))
            {
                Text("DualAudio").Title().Bold().LetterSpacing(-0.3f).Ellipsis();

                using (Row().Gap(7).ItemsCenter())
                {
                    Box()
                        .Decorative()
                        .Size(7)
                        .Pill()
                        .Fill(dotColor)
                        .Loop(isLive ? LoopKind.Bounce : LoopKind.None, 1.5f);

                    if (isLive)
                    {
                        Text($"{_status.StatusText} · {activeOutputs} {(activeOutputs == 1 ? "output" : "outputs")} · Δ {delayDelta} ms")
                            .Caption()
                            .TextColor(palette.LiveText)
                            .Wrap()
                            .Loop(LoopKind.Shimmer, 2.6f, from: 0.72f);
                    }
                    else if (_errorMessage != null)
                    {
                        Text("Attention required").Caption().TextColor(Colors.Error);
                    }
                    else if (canStart)
                    {
                        Text($"Ready · {activeOutputs} {(activeOutputs == 1 ? "output" : "outputs")} selected")
                            .Caption()
                            .Muted();
                    }
                    else
                    {
                        Text("Select an output device to start routing")
                            .Caption()
                            .Muted();
                    }
                }
            }

            using (Row().Gap(8).ItemsCenter())
            {
                if (_trayService.IsActive && !compact)
                {
                    Button(DualAudioIcons.TrayMinimize, "Hide to Tray", HideToTrayCommand, ButtonKind.Standard);
                }

                if (isLive)
                {
                    Button(DualAudioIcons.Stop, "Stop Routing", ToggleRoutingCommand, ButtonKind.Destructive)
                        .Tooltip("Stop routing (Ctrl+Space)")
                        .Morph("routing-cta")
                        .Animate(DualAudioTheme.SpringSnappy);
                }
                else
                {
                    Button(DualAudioIcons.Play, "Start Routing", ToggleRoutingCommand, ButtonKind.Primary)
                        .Disabled(!canStart)
                        .Tooltip("Start routing (Ctrl+Space)")
                        .Morph("routing-cta")
                        .Animate(DualAudioTheme.SpringSnappy);
                }
            }
        }
    }

    private void RenderSourceCard(DualAudioColors palette, bool compact)
    {
        bool isLive = _status.IsRunning;
        ColorF cardBorder = isLive ? palette.Live.WithAlpha(0.26f) : palette.CardBorder;

        using (Column(id: "source-card")
            .Radius(8)
            .Fill(palette.CardSurface)
            .HoverFill(palette.CardSurfaceHover)
            .Border(1, cardBorder)
            .PaintSpring(DualAudioTheme.SpringSmooth))
        {
            // Section 1: Header + device selector + GPU live audio waveform
            using (Column().PadX(16).PadY(13).Gap(10))
            {
                using (Row().Gap(10).ItemsCenter())
                {
                    Icon(DualAudioIcons.AudioWave)
                        .Decorative()
                        .Size(16)
                        .TextColor(isLive ? palette.LiveText : Colors.Text);

                    using (Column().MinWidth(0).Grow().Gap(1))
                    {
                        Text("Audio source").Body().Bold().Ellipsis();
                        if (!compact)
                        {
                            Text("Loopback capture device").Caption().Muted().Ellipsis();
                        }
                    }

                    RenderAcousticVisualizer(palette, isLive);

                    if (isLive && _status.SourceSampleRate > 0)
                    {
                        RenderSampleRateText(_status.SourceSampleRate, palette.LiveText);
                    }
                    else if (!compact)
                    {
                        Text(SourceModeLabel).Caption().Muted();
                    }
                }

                using (Row().Gap(8).ItemsCenter().Direction(compact ? Axis.Column : Axis.Row))
                {
                    Select(_sourceSelect, _sourceOptions, SourceDeviceChangedCommand, id: SourceSelectId, label: "Loopback Source")
                        .FillWidth(compact)
                        .Grow(compact ? 0 : 1)
                        .Disabled(_status.IsRunning || _devices.Count == 0);

                    Button(DualAudioIcons.Refresh, "Refresh", RefreshDevicesCommand, ButtonKind.Standard, label: "Refresh Devices")
                        .Tooltip("Refresh audio devices (Ctrl+R)")
                        .FillWidth(compact);
                }

                // Live GPU oscilloscope waveform ribbon (serene flat hairline in standby, scrolling studio wave when live)
                Plot(_waveformSeries, lineWidth: isLive ? 1.8f : 1.2f, area: isLive ? 0.24f : 0.05f, fade: true)
                    .Decorative()
                    .FillWidth()
                    .Height(24)
                    .TextColor(isLive ? palette.Live : palette.SignalRailIdle);
            }

            // Hairline Windows 11 Settings inner divider
            Box().Decorative().FillWidth().Height(1).Fill(palette.CardDivider);

            // Section 2: Music-reactive symmetrical signal bridge
            using (Row().PadX(16).PadY(9))
            {
                RenderSymmetricalSignalBridge(palette);
            }
        }
    }

    private void RenderAcousticVisualizer(DualAudioColors palette, bool isLive)
    {
        float energy = isLive ? MathF.Max(0.20f, _smoothedSourceLevel) : 0f;
        ColorF barColor = isLive ? palette.Live : palette.SignalRailIdle;

        using (Row().Decorative().Height(16).Gap(3).ItemsCenter())
        {
            for (int i = 0; i < VisualizerWeights.Length; i++)
            {
                float height = isLive
                    ? Math.Clamp(3f + (13f * energy * VisualizerWeights[i]), 3f, 16f)
                    : 3f + (5f * VisualizerWeights[i]);

                Box(id: 500 + i)
                    .Decorative()
                    .Width(2.5f)
                    .Height(height)
                    .Pill()
                    .Fill(barColor)
                    .Animate(DualAudioTheme.SpringMeter)
                    .Loop(isLive && energy > 0.04f ? LoopKind.Bounce : LoopKind.None, VisualizerPeriods[i]);
            }
        }
    }

    private void RenderSymmetricalSignalBridge(DualAudioColors palette)
    {
        bool isLive = _status.IsRunning;
        float energy = isLive ? Math.Clamp(_smoothedSourceLevel, 0f, 1f) : 0f;
        float railAlpha = 0.20f + (0.24f * energy);
        float pulseOpacity = isLive ? (0.35f + (0.65f * energy)) : 0f;

        bool hasA = GetSelectedOutputId(_outputASelect) != null;
        bool hasB = GetSelectedOutputId(_outputBSelect) != null;
        bool activeA = isLive && _status.OutputAState == OutputPipelineState.Active;
        bool activeB = isLive && _status.OutputBState == OutputPipelineState.Active;
        bool mutedA = hasA && (_mutedA || _status.OutputAState == OutputPipelineState.Muted);
        bool mutedB = hasB && (_mutedB || _status.OutputBState == OutputPipelineState.Muted);

        ColorF railA = activeA
            ? palette.ChannelA.WithAlpha(railAlpha)
            : mutedA
                ? palette.MuteAccent.WithAlpha(0.24f)
                : palette.SignalRailIdle;

        ColorF railB = activeB
            ? palette.ChannelB.WithAlpha(railAlpha)
            : mutedB
                ? palette.MuteAccent.WithAlpha(0.24f)
                : palette.SignalRailIdle;

        using (Row().Decorative().Grow().Gap(8).ItemsCenter())
        {
            RenderBridgeNode("A", activeA, mutedA, hasA, palette.ChannelA, palette.ChannelASoft, palette.ChannelAText, palette);

            using (Row()
                .Decorative()
                .Grow()
                .Height(3)
                .Pill()
                .Clip()
                .Fill(railA)
                .PaintSpring(DualAudioTheme.SpringSmooth))
            {
                if (activeA)
                {
                    Box()
                        .Decorative()
                        .WidthOfParent(0.36f)
                        .Height(3)
                        .Pill()
                        .Opacity(pulseOpacity)
                        .Gradient(GradientFill.Linear(palette.ChannelA, palette.ChannelA.WithAlpha(0.12f), 90f))
                        .Loop(LoopKind.Slide, 1.35f, from: 1.05f, span: -1.45f);
                }
            }

            Box()
                .Decorative()
                .Size(6)
                .Pill()
                .Fill(isLive ? palette.Live : palette.SignalRailIdle)
                .PaintSpring(DualAudioTheme.SpringSnappy);

            using (Row()
                .Decorative()
                .Grow()
                .Height(3)
                .Pill()
                .Clip()
                .Fill(railB)
                .PaintSpring(DualAudioTheme.SpringSmooth))
            {
                if (activeB)
                {
                    Box()
                        .Decorative()
                        .WidthOfParent(0.36f)
                        .Height(3)
                        .Pill()
                        .Opacity(pulseOpacity)
                        .Gradient(GradientFill.Linear(palette.ChannelB.WithAlpha(0.12f), palette.ChannelB, 90f))
                        .Loop(LoopKind.Slide, 1.50f, from: -0.40f, span: 1.45f);
                }
            }

            RenderBridgeNode("B", activeB, mutedB, hasB, palette.ChannelB, palette.ChannelBSoft, palette.ChannelBText, palette);
        }
    }

    private void RenderBridgeNode(
        string code,
        bool isActive,
        bool isMuted,
        bool isEnabled,
        ColorF accent,
        ColorF soft,
        ColorF textColor,
        DualAudioColors palette)
    {
        ColorF fill = isActive ? soft : isMuted ? palette.MuteSoft : Colors.Well;
        ColorF dot = isActive ? accent : isMuted ? palette.MuteAccent : Colors.MutedText;
        ColorF labelColor = isActive ? textColor : isMuted ? palette.MuteText : Colors.MutedText;

        using (Row()
            .Decorative()
            .PadX(7)
            .PadY(2)
            .Gap(5)
            .ItemsCenter()
            .Pill()
            .Fill(fill)
            .Opacity(isEnabled ? 1f : 0.6f)
            .PaintSpring(DualAudioTheme.SpringSnappy))
        {
            Box().Decorative().Size(5).Pill().Fill(dot);
            Text(code).Caption().Bold().TextColor(labelColor);
        }
    }

    private void RenderOutputCard(
        int key,
        string title,
        string deviceFieldLabel,
        string volumeLabel,
        string delayLabel,
        string muteLabel,
        string muteTooltip,
        string decDelayLabel,
        string incDelayLabel,
        string resetDelayLabel,
        SelectState selectState,
        SliderState volumeSlider,
        SliderState delaySlider,
        bool isMuted,
        OutputPipelineState pipelineState,
        int activeSampleRate,
        float liveLevel,
        float peakHold,
        ColorF channelAccent,
        ColorF channelSoft,
        ColorF channelText,
        ColorF channelGradEnd,
        DualAudioColors palette,
        bool stacked,
        Command deviceChanged,
        Command volumeChanged,
        Command delayChanged,
        Command nudgeDelayDown,
        Command nudgeDelayUp,
        Command resetDelay,
        Command toggleMute)
    {
        int volumePercent = (int)MathF.Round(volumeSlider.Value);
        int delayMs = (int)MathF.Round(delaySlider.Value);
        bool isDisabledOutput = GetSelectedOutputId(selectState) == null;
        bool isBoost = !isDisabledOutput && volumePercent > 100 && !isMuted;
        bool isLiveActive = _status.IsRunning && pipelineState == OutputPipelineState.Active;

        ColorF cardBorder = isDisabledOutput
            ? palette.CardBorder
            : isMuted
                ? palette.MuteAccent.WithAlpha(0.28f)
                : isLiveActive
                    ? channelAccent.WithAlpha(0.28f)
                    : palette.CardBorder;

        ColorF meterColor = isMuted
            ? palette.MuteAccent.WithAlpha(0.35f)
            : isBoost
                ? palette.Boost
                : channelAccent;

        ColorF peakMarkerColor = isBoost || peakHold > 0.92f
            ? palette.Boost
            : channelText;

        float volumeArcDegrees = isDisabledOutput || isMuted
            ? 0f
            : Math.Clamp((volumeSlider.Value / 150f) * 360f, 0f, 360f);

        using (Column(id: key)
            .MinWidth(0)
            .FillWidth(stacked)
            .Share(!stacked)
            .Radius(8)
            .Fill(palette.CardSurface)
            .HoverFill(palette.CardSurfaceHover)
            .Border(1, cardBorder)
            .PaintSpring(DualAudioTheme.SpringSmooth))
        {
            // Section 1: Channel identity, status badge, device selector, and Peak-Hold VU meter
            using (Column().MinWidth(0).PadX(16).PadY(13).Gap(10))
            {
                using (Row().MinWidth(0).Gap(10).ItemsCenter())
                {
                    Icon(DualAudioIcons.Headphones)
                        .Decorative()
                        .Size(17)
                        .TextColor(isDisabledOutput ? Colors.MutedText : isMuted ? palette.MuteText : isLiveActive ? channelText : Colors.Text);

                    Text(title)
                        .Body()
                        .Bold()
                        .Ellipsis()
                        .Grow();

                    RenderOutputBadge(pipelineState, isMuted, activeSampleRate, isDisabledOutput);
                }

                Select(selectState, _outputOptions, deviceChanged, label: deviceFieldLabel)
                    .FillWidth()
                    .Disabled(_status.IsRunning);

                RenderPeakHoldMeter(
                    liveLevel: isDisabledOutput || isMuted ? 0f : liveLevel,
                    peakHold: isDisabledOutput || isMuted ? 0f : peakHold,
                    meterColor: meterColor,
                    peakColor: peakMarkerColor,
                    palette: palette);
            }

            // Hairline Windows 11 Settings inner divider
            Box().Decorative().FillWidth().Height(1).Fill(palette.CardDivider);

            // Section 2: Volume & Sync delay sliders (gracefully disabled when output is Off)
            using (Column().MinWidth(0).PadX(16).PadY(12).Gap(10).Disabled(isDisabledOutput))
            {
                using (Column().MinWidth(0).Gap(4))
                {
                    using (Row().MinWidth(0).Gap(7).ItemsCenter().WrapItems())
                    {
                        Icon(isMuted ? DualAudioIcons.VolumeMuted : DualAudioIcons.VolumeOn)
                            .Decorative()
                            .Size(14)
                            .TextColor(isMuted ? palette.MuteText : isBoost ? palette.BoostText : Colors.MutedText);

                        Text("Volume").Decorative().Small().Grow();

                        if (isBoost)
                        {
                            using (Row()
                                .Decorative()
                                .PadX(6)
                                .PadY(1)
                                .Pill()
                                .Fill(palette.BoostSoft)
                                .Animate(DualAudioTheme.SpringSnappy))
                            {
                                Text("Boost").Caption().Bold().TextColor(palette.BoostText);
                            }
                        }

                        Box()
                            .Decorative()
                            .Size(18)
                            .RingArc(
                                start: isMuted ? palette.MuteAccent : channelAccent,
                                end: isMuted ? palette.MuteAccent : isBoost ? palette.Boost : channelGradEnd,
                                angleDegrees: volumeArcDegrees,
                                thickness: 2.4f,
                                track: palette.MeterTrack,
                                radius: 9f)
                            .Animate(DualAudioTheme.SpringSnappy);

                        Text($"{volumePercent}%")
                            .Font(FontId.Monospace)
                            .Small()
                            .Bold()
                            .TextColor(isMuted ? Colors.MutedText : isBoost ? palette.BoostText : Colors.Text);
                    }

                    Slider(volumeSlider, volumeChanged, label: volumeLabel).FillWidth();
                }

                using (Column().MinWidth(0).Gap(4))
                {
                    using (Row().MinWidth(0).Gap(5).ItemsCenter().WrapItems())
                    {
                        Icon(DualAudioIcons.SyncClock)
                            .Decorative()
                            .Size(14)
                            .TextColor(delayMs > 0 ? channelText : Colors.MutedText);

                        Text("Sync delay").Decorative().Small().Grow();

                        Button("-10", nudgeDelayDown, ButtonKind.Ghost, label: decDelayLabel)
                            .PadX(6)
                            .PadY(2)
                            .Radius(5)
                            .Fill(palette.ControlFill)
                            .Border(1, palette.ControlBorder)
                            .HoverFill(Colors.Hover)
                            .Disabled(isDisabledOutput || delayMs <= DelayRingBuffer.MinDelayMs);

                        Button("+10", nudgeDelayUp, ButtonKind.Ghost, label: incDelayLabel)
                            .PadX(6)
                            .PadY(2)
                            .Radius(5)
                            .Fill(palette.ControlFill)
                            .Border(1, palette.ControlBorder)
                            .HoverFill(Colors.Hover)
                            .Disabled(isDisabledOutput || delayMs >= DelayRingBuffer.MaxDelayMs);

                        if (delayMs > 0)
                        {
                            Button(DualAudioIcons.Reset, resetDelay, ButtonKind.Ghost, label: resetDelayLabel)
                                .PadX(5)
                                .PadY(2)
                                .Radius(5)
                                .Fill(palette.ControlFill)
                                .Border(1, palette.ControlBorder)
                                .HoverFill(Colors.Hover)
                                .Tooltip("Reset sync delay to 0 ms");
                        }

                        Text($"{delayMs} ms")
                            .Font(FontId.Monospace)
                            .Small()
                            .Bold()
                            .TextColor(delayMs > 0 ? channelText : Colors.MutedText);
                    }

                    Slider(delaySlider, delayChanged, label: delayLabel).FillWidth();
                }
            }

            // Hairline Windows 11 Settings inner divider
            Box().Decorative().FillWidth().Height(1).Fill(palette.CardDivider);

            // Section 3: Clean Windows 11 Settings-style toggle row
            using (Row().MinWidth(0).PadX(16).PadY(10).Gap(8).ItemsCenter().WrapItems().Disabled(isDisabledOutput))
            {
                Switch("Mute", isMuted, toggleMute, style: palette.MuteSwitchStyle, label: muteLabel)
                    .Tooltip(muteTooltip);
                Spacer();

                if (isMuted)
                {
                    Text("Silenced").Caption().Bold().TextColor(palette.MuteText);
                }
                else if (isBoost)
                {
                    int extra = volumePercent - 100;
                    Text($"+{extra}% boost").Caption().Bold().TextColor(palette.BoostText);
                }
            }
        }
    }

    private void RenderPeakHoldMeter(
        float liveLevel,
        float peakHold,
        ColorF meterColor,
        ColorF peakColor,
        DualAudioColors palette)
    {
        using (Row()
            .Decorative()
            .FillWidth()
            .Height(4)
            .Pill()
            .Clip()
            .Fill(palette.MeterTrack))
        {
            Progress(liveLevel, color: meterColor)
                .Decorative()
                .FillWidth()
                .Height(4)
                .Radius(2)
                .Animate(DualAudioTheme.SpringMeter);

            // Luminous floating peak-hold pip positioned dynamically by percentage width.
            if (peakHold > 0.04f)
            {
                using (Row()
                    .Decorative()
                    .HitTest(false)
                    .Pin(Align.Start, Align.Center)
                    .FillWidth()
                    .Height(4)
                    .ItemsCenter())
                {
                    float offsetShare = Math.Clamp(peakHold - 0.016f, 0f, 0.984f);
                    Box().Decorative().WidthOfParent(offsetShare).Height(1);
                    Box()
                        .Decorative()
                        .Width(4)
                        .Height(4)
                        .Pill()
                        .Fill(peakColor)
                        .Animate(DualAudioTheme.SpringMeter);
                }
            }
        }
    }

    private void RenderSampleRateText(int sampleRate, ColorF color)
    {
        int wholeKhz = sampleRate / 1000;
        if (sampleRate % 1000 == 0)
        {
            Text($"{wholeKhz} kHz").Font(FontId.Monospace).Caption().Bold().TextColor(color);
        }
        else
        {
            double khz = sampleRate / 1000.0;
            Text($"{khz:0.#} kHz").Font(FontId.Monospace).Caption().Bold().TextColor(color);
        }
    }

    private void RenderOutputBadge(OutputPipelineState state, bool isMuted, int activeSampleRate, bool isDisabledOutput)
    {
        if (!_status.IsRunning)
        {
            if (isDisabledOutput)
            {
                Badge("Off", NoticeKind.Neutral);
            }
            else if (isMuted)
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

    private ColorF GetStatusDotColor(DualAudioColors palette, bool canStart)
    {
        if (!_status.IsRunning)
        {
            if (_errorMessage != null)
            {
                return Colors.Error;
            }

            return canStart ? palette.ChannelA : Colors.MutedText;
        }

        if (_status.OutputAState == OutputPipelineState.Disconnected
            || _status.OutputBState == OutputPipelineState.Disconnected)
        {
            return Colors.Warning;
        }

        return palette.Live;
    }

    private void UpdateLiveMeterEnvelopes()
    {
        if (!_status.IsRunning)
        {
            _smoothedSourceLevel = 0f;
            _smoothedLevelA = 0f;
            _smoothedLevelB = 0f;
            _peakHoldA = 0f;
            _peakHoldB = 0f;
            return;
        }

        AudioLevels levels = _router.ReadLevels();
        if (IsHeadless)
        {
            _smoothedSourceLevel = levels.SourcePeak;
            _smoothedLevelA = levels.OutputAPeak;
            _smoothedLevelB = levels.OutputBPeak;
            _peakHoldA = levels.OutputAPeak > 0.02f ? Math.Clamp(levels.OutputAPeak + 0.12f, 0f, 0.96f) : 0f;
            _peakHoldB = levels.OutputBPeak > 0.02f ? Math.Clamp(levels.OutputBPeak + 0.12f, 0f, 0.96f) : 0f;
            return;
        }

        _smoothedSourceLevel = SmoothMeter(_smoothedSourceLevel, levels.SourcePeak);
        _smoothedLevelA = SmoothMeter(_smoothedLevelA, levels.OutputAPeak);
        _smoothedLevelB = SmoothMeter(_smoothedLevelB, levels.OutputBPeak);

        UpdatePeakHold(_smoothedLevelA, ref _peakHoldA, ref _peakHoldUntilA);
        UpdatePeakHold(_smoothedLevelB, ref _peakHoldB, ref _peakHoldUntilB);

        // Push next scrolling GPU waveform sample (0 B allocated).
        _waveformPhase += 0.55;
        float wavePoint = _smoothedSourceLevel <= 0.01f
            ? 0.06f
            : Math.Clamp(
                0.08f + (_smoothedSourceLevel * (0.72f + (0.24f * MathF.Sin((float)_waveformPhase)))),
                0.06f,
                1.0f);
        _waveformSeries.Add(wavePoint);

        RenderAt(Now + MeterPollIntervalSeconds);
    }

    private void UpdatePeakHold(float currentLevel, ref float peakHold, ref double holdUntil)
    {
        if (currentLevel >= peakHold)
        {
            peakHold = currentLevel;
            holdUntil = Now + PeakHoldDurationSeconds;
        }
        else if (Now >= holdUntil)
        {
            peakHold = MathF.Max(currentLevel, peakHold - 0.032f);
        }
    }

    private void ResetWaveformToIdle()
    {
        Array.Fill(_waveformResetBuffer, 0.08f);
        _waveformSeries.Set(_waveformResetBuffer);
    }

    private static float SmoothMeter(float current, float target)
    {
        float clamped = Math.Clamp(target, 0f, 1f);
        return clamped >= current
            ? current + ((clamped - current) * 0.65f)
            : MathF.Max(0f, current * 0.80f);
    }

    private void ApplySystemAccentColor()
    {
        ColorF? accent = WindowsAccentColor.TryReadSystemAccent();
        if (accent == null)
        {
            return;
        }

        _darkTheme = DualAudioTheme.CreateDark(accent);
        _lightTheme = DualAudioTheme.CreateLight(accent);
        _systemTheme = Theme.Follow(_lightTheme, _darkTheme);
        ApplyThemePreference(_themePreference);
    }

    private void ApplyThemePreference(string preference)
    {
        _themePreference = preference;
        Theme = preference switch
        {
            "dark" => _darkTheme,
            "light" => _lightTheme,
            _ => _systemTheme,
        };
    }

    private bool ShouldPersistSettings => !IsHeadless || !string.IsNullOrWhiteSpace(_settingsDirectoryOverride);

    private void RestoreSavedSettingsIfAvailable()
    {
        if (!ShouldPersistSettings)
        {
            return;
        }

        DualAudioSettings? saved = AppSettingsStore.TryLoad(_settingsDirectoryOverride);
        if (saved == null)
        {
            return;
        }

        _volumeA.Value = saved.VolumeA;
        _volumeB.Value = saved.VolumeB;
        _delayA.Value = saved.DelayMsA;
        _delayB.Value = saved.DelayMsB;
        _mutedA = saved.MutedA;
        _mutedB = saved.MutedB;
        ApplyThemePreference(saved.ThemePreference);

        if (_devices.Count > 0)
        {
            int foundSrc = FindDeviceIndex(_devices, saved.SourceDeviceId);
            if (foundSrc >= 0)
            {
                _sourceSelect.Selected = foundSrc;
            }

            if (saved.OutputADeviceId == null)
            {
                _outputASelect.Selected = 0;
            }
            else
            {
                int foundA = FindDeviceIndex(_devices, saved.OutputADeviceId);
                if (foundA >= 0)
                {
                    _outputASelect.Selected = foundA + 1;
                }
            }

            if (saved.OutputBDeviceId == null)
            {
                _outputBSelect.Selected = 0;
            }
            else
            {
                int foundB = FindDeviceIndex(_devices, saved.OutputBDeviceId);
                if (foundB >= 0)
                {
                    _outputBSelect.Selected = foundB + 1;
                }
            }
        }
    }

    private void SaveSettingsIfEnabled(bool force = false)
    {
        if (!ShouldPersistSettings || (!force && !_settingsDirty))
        {
            return;
        }

        _settingsDirty = false;
        var snapshot = new DualAudioSettings
        {
            SourceDeviceId = GetSelectedSourceId(),
            OutputADeviceId = GetSelectedOutputId(_outputASelect),
            OutputBDeviceId = GetSelectedOutputId(_outputBSelect),
            VolumeA = (int)MathF.Round(_volumeA.Value),
            VolumeB = (int)MathF.Round(_volumeB.Value),
            DelayMsA = (int)MathF.Round(_delayA.Value),
            DelayMsB = (int)MathF.Round(_delayB.Value),
            MutedA = _mutedA,
            MutedB = _mutedB,
            ThemePreference = _themePreference,
        };

        AppSettingsStore.TrySave(snapshot, _settingsDirectoryOverride);
    }

    private void ShowLiveToast(string message, NoticeKind kind = NoticeKind.Info, double timeout = 2.6)
    {
        if (!IsHeadless)
        {
            _toasts.Show(message, kind, timeout: timeout);
        }
    }

    private void ClearStoppedErrorState()
    {
        _errorMessage = null;
        if (!_status.IsRunning && _status.ErrorMessage != null)
        {
            _status = RouterStatusSnapshot.Stopped;
            SyncTrayState();
        }
    }

    [Command]
    private void ToastChanged()
    {
        // ToastState handles dismissal & timeout transitions internally.
    }

    [Command]
    private void ToggleTheme()
    {
        ApplyThemePreference(Colors.IsDark ? "light" : "dark");
        _settingsDirty = true;
        SaveSettingsIfEnabled();
    }

    [Command]
    private void RefreshDevices()
    {
        ClearStoppedErrorState();
        RefreshDevicesInternal(selectInitialDefaults: false);
        _router.NotifyDevicesChanged();
        ShowLiveToast($"Audio devices refreshed ({_devices.Count} available)", NoticeKind.Info, timeout: 2.2);
    }

    [Command]
    private void SystemDevicesChanged()
    {
        IReadOnlyList<AudioDeviceInfo> previous = _devices;
        RefreshDevicesInternal(selectInitialDefaults: false);
        _router.NotifyDevicesChanged();
        NotifyDeviceHotplugToast(previous, _devices);
    }

    private void NotifyDeviceHotplugToast(IReadOnlyList<AudioDeviceInfo> previous, IReadOnlyList<AudioDeviceInfo> current)
    {
        if (IsHeadless)
        {
            return;
        }

        for (int i = 0; i < current.Count; i++)
        {
            if (FindDeviceIndex(previous, current[i].Id) < 0)
            {
                ShowLiveToast($"Connected: {current[i].FriendlyName}", NoticeKind.Success, timeout: 3.0);
                return;
            }
        }

        for (int i = 0; i < previous.Count; i++)
        {
            if (FindDeviceIndex(current, previous[i].Id) < 0)
            {
                ShowLiveToast($"Disconnected: {previous[i].FriendlyName}", NoticeKind.Warning, timeout: 3.0);
                return;
            }
        }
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
        if (!_status.IsRunning)
        {
            ResetWaveformToIdle();
        }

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
            ResetWaveformToIdle();
            SyncTrayState();
            SaveSettingsIfEnabled();
            ShowLiveToast("Routing stopped", NoticeKind.Info, timeout: 2.0);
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

        if (_status.IsRunning)
        {
            if (IsHeadless)
            {
                _waveformSeries.Set(HeadlessLiveWave);
            }

            ShowLiveToast(_status.StatusText, NoticeKind.Success, timeout: 2.4);
        }

        SyncTrayState();
        SaveSettingsIfEnabled();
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
        ClearStoppedErrorState();
        _settingsDirty = true;
        SaveSettingsIfEnabled();
    }

    [Command]
    private void OutputADeviceChanged()
    {
        ClearStoppedErrorState();
        _settingsDirty = true;
        SaveSettingsIfEnabled();
    }

    [Command]
    private void OutputBDeviceChanged()
    {
        ClearStoppedErrorState();
        _settingsDirty = true;
        SaveSettingsIfEnabled();
    }

    [Command]
    private void OutputAVolumeChanged()
    {
        _settingsDirty = true;
        PushOutputASettings(refreshStatus: false);
    }

    [Command]
    private void OutputBVolumeChanged()
    {
        _settingsDirty = true;
        PushOutputBSettings(refreshStatus: false);
    }

    [Command]
    private void OutputADelayChanged()
    {
        _settingsDirty = true;
        PushOutputASettings(refreshStatus: false);
    }

    [Command]
    private void OutputBDelayChanged()
    {
        _settingsDirty = true;
        PushOutputBSettings(refreshStatus: false);
    }

    [Command]
    private void NudgeDelayADown()
    {
        _delayA.Value = Math.Clamp(_delayA.Value - DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        _settingsDirty = true;
        PushOutputASettings(refreshStatus: false);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void NudgeDelayAUp()
    {
        _delayA.Value = Math.Clamp(_delayA.Value + DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        _settingsDirty = true;
        PushOutputASettings(refreshStatus: false);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void ResetDelayA()
    {
        _delayA.Value = 0f;
        _settingsDirty = true;
        PushOutputASettings(refreshStatus: false);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void NudgeDelayBDown()
    {
        _delayB.Value = Math.Clamp(_delayB.Value - DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        _settingsDirty = true;
        PushOutputBSettings(refreshStatus: false);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void NudgeDelayBUp()
    {
        _delayB.Value = Math.Clamp(_delayB.Value + DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        _settingsDirty = true;
        PushOutputBSettings(refreshStatus: false);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void ResetDelayB()
    {
        _delayB.Value = 0f;
        _settingsDirty = true;
        PushOutputBSettings(refreshStatus: false);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void ToggleMuteA()
    {
        if (GetSelectedOutputId(_outputASelect) == null)
        {
            return;
        }

        _mutedA = !_mutedA;
        _settingsDirty = true;
        PushOutputASettings(refreshStatus: true);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void ToggleMuteB()
    {
        if (GetSelectedOutputId(_outputBSelect) == null)
        {
            return;
        }

        _mutedB = !_mutedB;
        _settingsDirty = true;
        PushOutputBSettings(refreshStatus: true);
        SaveSettingsIfEnabled();
    }

    [Command]
    private void DismissError() => ClearStoppedErrorState();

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
