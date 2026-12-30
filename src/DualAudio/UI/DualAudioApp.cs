using CushtyUI.Compositing;
using DualAudio.Audio;
using DualAudio.Tray;

namespace DualAudio.UI;

/// <summary>
/// Native Windows 11 Settings-aligned Fluent frontend for DualAudio: frameless Mica translucency,
/// subtle light-lifted translucent cards with hairline inner dividers, top action header (zero dead
/// space on tall or snapped windows), live 7-bar acoustic visualizer, GPU signal-flow pulses,
/// spring-driven RingArc volume dials, and 0 B steady-state allocations.
/// </summary>
public sealed partial class DualAudioApp : App
{
    private const int SourceSelectId = 1;
    private const int OutputACardId = 10;
    private const int OutputBCardId = 20;
    private const int DelayStepMs = 10;
    private const double MeterPollIntervalSeconds = 0.05;

    private static readonly float[] VisualizerWeights = [0.38f, 0.70f, 0.96f, 1.00f, 0.88f, 0.64f, 0.34f];
    private static readonly float[] VisualizerPeriods = [1.20f, 0.95f, 0.82f, 0.76f, 0.88f, 1.02f, 1.28f];

    private static readonly string SourceModeLabel = OperatingSystem.IsMacOS()
        ? "CoreAudio"
        : OperatingSystem.IsLinux()
            ? "PipeWire"
            : "WASAPI";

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

    // Smoothed UI audio peak envelopes (0..1) updated lock-free while streaming.
    private float _smoothedSourceLevel;
    private float _smoothedLevelA;
    private float _smoothedLevelB;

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

        Theme = DualAudioTheme.System;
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
        UpdateLiveMeterEnvelopes();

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
            // Left: Windows 11 Settings-style page title + calm inline status line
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

            // Right: Primary Fluent action + subtle Hide to Tray directly beside the page title
            using (Row().Gap(8).ItemsCenter())
            {
                if (_trayService.IsActive && !compact)
                {
                    Button(DualAudioIcons.TrayMinimize, "Hide to Tray", HideToTrayCommand, ButtonKind.Standard);
                }

                if (isLive)
                {
                    Button(DualAudioIcons.Stop, "Stop Routing", ToggleRoutingCommand, ButtonKind.Destructive)
                        .Morph("routing-cta")
                        .Animate(DualAudioTheme.SpringSnappy);
                }
                else
                {
                    Button(DualAudioIcons.Play, "Start Routing", ToggleRoutingCommand, ButtonKind.Primary)
                        .Disabled(!canStart)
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
            // Top section: Fluent Settings row (icon + title + visualizer + selector)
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
                        .FillWidth(compact);
                }
            }

            // Hairline Windows 11 Settings inner divider
            Box().Decorative().FillWidth().Height(1).Fill(palette.CardDivider);

            // Integrated signal bridge strip
            using (Row().PadX(16).PadY(9))
            {
                RenderSymmetricalSignalBridge(palette);
            }
        }
    }

    private void RenderAcousticVisualizer(DualAudioColors palette, bool isLive)
    {
        float energy = isLive ? MathF.Max(0.28f, _smoothedSourceLevel) : 0f;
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
                    .Loop(isLive ? LoopKind.Bounce : LoopKind.None, VisualizerPeriods[i]);
            }
        }
    }

    private void RenderSymmetricalSignalBridge(DualAudioColors palette)
    {
        bool isLive = _status.IsRunning;
        bool hasA = GetSelectedOutputId(_outputASelect) != null;
        bool hasB = GetSelectedOutputId(_outputBSelect) != null;
        bool activeA = isLive && _status.OutputAState == OutputPipelineState.Active;
        bool activeB = isLive && _status.OutputBState == OutputPipelineState.Active;
        bool mutedA = hasA && (_mutedA || _status.OutputAState == OutputPipelineState.Muted);
        bool mutedB = hasB && (_mutedB || _status.OutputBState == OutputPipelineState.Muted);

        ColorF railA = activeA
            ? palette.ChannelA.WithAlpha(0.28f)
            : mutedA
                ? palette.MuteAccent.WithAlpha(0.24f)
                : palette.SignalRailIdle;

        ColorF railB = activeB
            ? palette.ChannelB.WithAlpha(0.28f)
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

        // Subtle Windows 11 Settings border: whisper-quiet neutral at rest, refined tint only when live/muted.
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
            // Section 1: Channel identity, status badge, device selector, and subtle peak meter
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

                Progress(isDisabledOutput || isMuted ? 0f : liveLevel, color: meterColor)
                    .Decorative()
                    .FillWidth()
                    .Height(3)
                    .Radius(2)
                    .Animate(DualAudioTheme.SpringMeter);
            }

            // Hairline Windows 11 Settings inner divider
            Box().Decorative().FillWidth().Height(1).Fill(palette.CardDivider);

            // Section 2: Volume & Sync delay sliders (gracefully disabled when output is Off)
            using (Column().MinWidth(0).PadX(16).PadY(12).Gap(10).Disabled(isDisabledOutput))
            {
                // Volume row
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

                // Sync delay row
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
                Switch("Mute", isMuted, toggleMute, style: palette.MuteSwitchStyle, label: muteLabel);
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
            return;
        }

        AudioLevels levels = _router.ReadLevels();
        if (IsHeadless)
        {
            _smoothedSourceLevel = levels.SourcePeak;
            _smoothedLevelA = levels.OutputAPeak;
            _smoothedLevelB = levels.OutputBPeak;
            return;
        }

        _smoothedSourceLevel = SmoothMeter(_smoothedSourceLevel, levels.SourcePeak);
        _smoothedLevelA = SmoothMeter(_smoothedLevelA, levels.OutputAPeak);
        _smoothedLevelB = SmoothMeter(_smoothedLevelB, levels.OutputBPeak);

        RenderAt(Now + MeterPollIntervalSeconds);
    }

    private static float SmoothMeter(float current, float target)
    {
        float clamped = Math.Clamp(target, 0f, 1f);
        return clamped >= current
            ? current + ((clamped - current) * 0.65f)
            : MathF.Max(0f, current * 0.80f);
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
    private void ToggleTheme()
    {
        Theme = Colors.IsDark ? DualAudioTheme.Light : DualAudioTheme.Dark;
    }

    [Command]
    private void RefreshDevices()
    {
        ClearStoppedErrorState();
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
    private void SourceDeviceChanged() => ClearStoppedErrorState();

    [Command]
    private void OutputADeviceChanged() => ClearStoppedErrorState();

    [Command]
    private void OutputBDeviceChanged() => ClearStoppedErrorState();

    [Command]
    private void OutputAVolumeChanged() => PushOutputASettings(refreshStatus: false);

    [Command]
    private void OutputBVolumeChanged() => PushOutputBSettings(refreshStatus: false);

    [Command]
    private void OutputADelayChanged() => PushOutputASettings(refreshStatus: false);

    [Command]
    private void OutputBDelayChanged() => PushOutputBSettings(refreshStatus: false);

    [Command]
    private void NudgeDelayADown()
    {
        _delayA.Value = Math.Clamp(_delayA.Value - DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        PushOutputASettings(refreshStatus: false);
    }

    [Command]
    private void NudgeDelayAUp()
    {
        _delayA.Value = Math.Clamp(_delayA.Value + DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        PushOutputASettings(refreshStatus: false);
    }

    [Command]
    private void ResetDelayA()
    {
        _delayA.Value = 0f;
        PushOutputASettings(refreshStatus: false);
    }

    [Command]
    private void NudgeDelayBDown()
    {
        _delayB.Value = Math.Clamp(_delayB.Value - DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        PushOutputBSettings(refreshStatus: false);
    }

    [Command]
    private void NudgeDelayBUp()
    {
        _delayB.Value = Math.Clamp(_delayB.Value + DelayStepMs, DelayRingBuffer.MinDelayMs, DelayRingBuffer.MaxDelayMs);
        PushOutputBSettings(refreshStatus: false);
    }

    [Command]
    private void ResetDelayB()
    {
        _delayB.Value = 0f;
        PushOutputBSettings(refreshStatus: false);
    }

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
