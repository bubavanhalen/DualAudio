using CushtyUI.Compositing;
using DualAudio.Audio;
using DualAudio.Tray;

namespace DualAudio.UI;

/// <summary>
/// Frameless, Windows 11 Settings-style GPU-accelerated studio UI for DualAudio with unified custom
/// title bar chrome, DesktopBlur/Mica translucency, spring-driven micro-interactions, GPU-composited
/// live signal flow animations, lock-free VU metering, and native cross-platform System Tray support.
/// </summary>
public sealed partial class DualAudioApp : App
{
    private const int SourceSelectId = 1;
    private const int OutputACardId = 10;
    private const int OutputBCardId = 20;
    private const int DelayStepMs = 10;
    private const double MeterPollIntervalSeconds = 0.05;

    private static readonly string SourceHintText = OperatingSystem.IsMacOS()
        ? "Capture from a virtual loopback device (e.g., BlackHole 2ch)."
        : OperatingSystem.IsLinux()
            ? "Capture from a PipeWire/PulseAudio playback sink monitor."
            : "Capture via WASAPI Loopback (e.g., VB-Cable or an unused HDMI output).";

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
        bool showTagline = !Below(640);

        RenderUnifiedTitleBar(palette, showTagline);

        using (Content("DualAudio").PadX(compactChrome ? 14 : 20).PadTop(6).PadBottom(16).Gap(12))
        {
            using (Column().Grow().Gap(12).ScrollY())
            {
                if (_errorMessage != null)
                {
                    Banner(NoticeKind.Error, _errorMessage, DismissErrorCommand)
                        .Animate(DualAudioTheme.SpringSnappy);
                }

                RenderSourceHeroCard(palette, compactChrome);

                using (Row().Gap(12).Direction(stackedOutputs ? Axis.Column : Axis.Row))
                {
                    RenderOutputCard(
                        key: OutputACardId,
                        channelCode: "A",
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
                        channelCode: "B",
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

            RenderTransportDock(palette, compactChrome);
        }
    }

    private void RenderUnifiedTitleBar(DualAudioColors palette, bool showTagline)
    {
        bool isLive = _status.IsRunning;

        using (TitleBar().PadStart(12).Gap(8).ItemsCenter())
        {
            WindowButtons(TitleBarSide.Start);

            // Brand emblem morphs seamlessly between studio indigo (standby) and live emerald-cyan.
            Icon(isLive ? DualAudioIcons.BrandMarkLive : DualAudioIcons.BrandMarkIdle, id: "brand-mark")
                .Decorative()
                .Size(20)
                .Morph("brand-mark")
                .Animate(DualAudioTheme.SpringSnappy);

            Text("DualAudio").Small().Bold().Ellipsis();

            if (showTagline)
            {
                Box().Decorative().Size(3).Pill().Fill(Colors.MutedText).Opacity(0.45f);
                Text("Dual Bluetooth Studio").Caption().Muted().Ellipsis();
            }

            // Live / Standby status capsule directly in the seamless header bar.
            using (Row(id: "header-status-pill")
                .PadX(9)
                .PadY(3)
                .Gap(6)
                .ItemsCenter()
                .Pill()
                .Fill(isLive ? palette.LiveSoft : Colors.Well)
                .Border(1, isLive ? palette.Live.WithAlpha(0.35f) : palette.CardBorder)
                .PaintSpring(DualAudioTheme.SpringSnappy))
            {
                Box()
                    .Decorative()
                    .Size(7)
                    .Pill()
                    .Fill(isLive ? palette.Live : Colors.MutedText)
                    .Loop(isLive ? LoopKind.Bounce : LoopKind.None, 1.4f);

                if (isLive)
                {
                    Text("LIVE")
                        .Caption()
                        .Bold()
                        .TextColor(palette.LiveText)
                        .Loop(LoopKind.Shimmer, 2.2f, from: 0.65f);
                }
                else
                {
                    Text("STANDBY").Caption().Bold().Muted();
                }
            }

            Spacer();

            // Subtle quick theme switcher (Dark <-> Light) right inside the unified title bar.
            Button(
                    Colors.IsDark ? DualAudioIcons.Sun : DualAudioIcons.Moon,
                    ToggleThemeCommand,
                    ButtonKind.Ghost,
                    label: Colors.IsDark ? "Switch to Light Theme" : "Switch to Dark Theme")
                .Tooltip(Colors.IsDark ? "Switch to Light Theme" : "Switch to Dark Theme");

            WindowButtons(TitleBarSide.End);
        }
    }

    private void RenderSourceHeroCard(DualAudioColors palette, bool compact)
    {
        bool isLive = _status.IsRunning;
        ColorF borderColor = isLive ? palette.Live.WithAlpha(0.38f) : palette.CardBorder;
        ColorF railFrom = isLive ? palette.Live : palette.ChannelA;
        ColorF railTo = isLive ? palette.ChannelA : palette.ChannelB;

        using (Column(id: "source-hero-card")
            .Radius(14)
            .Clip()
            .Gradient(GradientFill.Linear(palette.HeroTintStart, palette.HeroTintEnd, 145f))
            .Border(1, borderColor)
            .Shadow(Colors.CardShadow)
            .PaintSpring(DualAudioTheme.SpringSmooth))
        {
            // Top luminous studio accent ribbon.
            Box()
                .Decorative()
                .FillWidth()
                .Height(3)
                .Gradient(GradientFill.Linear(railFrom, railTo, 90f))
                .Opacity(isLive ? 1f : 0.65f)
                .PaintSpring(DualAudioTheme.SpringSmooth);

            using (Column().PadX(16).PadY(13).Gap(10))
            {
                // Header row: icon badge + title + loopback format indicator
                using (Row().Gap(10).ItemsCenter())
                {
                    using (Row()
                        .Decorative()
                        .Size(34)
                        .Radius(10)
                        .JustifyCenter()
                        .ItemsCenter()
                        .Fill(isLive ? palette.LiveSoft : palette.ChannelASoft)
                        .PaintSpring(DualAudioTheme.SpringSmooth))
                    {
                        Icon(DualAudioIcons.AudioWave)
                            .Decorative()
                            .Size(18)
                            .TextColor(isLive ? palette.LiveText : palette.ChannelAText);
                    }

                    using (Column().Grow().Gap(1))
                    {
                        Text("Source Device").Heading().Bold();
                        Text(SourceHintText).Caption().Muted().Wrap();
                    }

                    if (isLive && _status.SourceSampleRate > 0)
                    {
                        RenderSampleRatePill(_status.SourceSampleRate, palette);
                    }
                    else if (!compact)
                    {
                        Badge("Loopback", NoticeKind.Neutral);
                    }
                }

                // Selector row: Loopback source dropdown + crisp icon Refresh button
                using (Row().Gap(10).ItemsStart().Direction(compact ? Axis.Column : Axis.Row))
                {
                    using (Field("Loopback Source").FillWidth(compact).Grow(compact ? 0 : 1))
                    {
                        Select(_sourceSelect, _sourceOptions, SourceDeviceChangedCommand, id: SourceSelectId)
                            .FillWidth()
                            .Disabled(_status.IsRunning || _devices.Count == 0);
                    }

                    if (compact)
                    {
                        Button(DualAudioIcons.Refresh, "Refresh Devices", RefreshDevicesCommand);
                    }
                    else
                    {
                        using (Field(""))
                        {
                            Button(DualAudioIcons.Refresh, "Refresh", RefreshDevicesCommand, label: "Refresh Devices");
                        }
                    }
                }

                // Animated dual signal-flow routing visualizer strip
                RenderSignalFlowStrip(palette, compact);
            }
        }
    }

    private void RenderSignalFlowStrip(DualAudioColors palette, bool compact)
    {
        bool isLive = _status.IsRunning;
        bool activeA = isLive && _status.OutputAState == OutputPipelineState.Active;
        bool activeB = isLive && _status.OutputBState == OutputPipelineState.Active;
        bool mutedA = _mutedA || _status.OutputAState == OutputPipelineState.Muted;
        bool mutedB = _mutedB || _status.OutputBState == OutputPipelineState.Muted;

        using (Row()
            .PadX(12)
            .PadY(8)
            .Gap(compact ? 8 : 12)
            .ItemsCenter()
            .Radius(10)
            .Fill(Colors.Well)
            .Border(1, palette.TitleBarDivider))
        {
            // Source badge + live input peak bar
            using (Row().Gap(6).ItemsCenter())
            {
                Text("SRC").Caption().Bold().TextColor(isLive ? palette.LiveText : Colors.MutedText);

                if (!compact)
                {
                    Progress(_smoothedSourceLevel, color: isLive ? palette.Live : palette.SignalRailIdle)
                        .Decorative()
                        .Width(44)
                        .Height(5)
                        .Radius(3)
                        .Animate(DualAudioTheme.SpringMeter);
                }
            }

            // Channel A animated stream conduit
            RenderSignalConduit(
                channelTag: "A",
                isLive: isLive,
                isActive: activeA,
                isMuted: mutedA,
                hasOutput: GetSelectedOutputId(_outputASelect) != null,
                accentColor: palette.ChannelA,
                softColor: palette.ChannelASoft,
                textColor: palette.ChannelAText,
                palette: palette,
                pulsePeriod: 1.35f);

            // Channel B animated stream conduit
            RenderSignalConduit(
                channelTag: "B",
                isLive: isLive,
                isActive: activeB,
                isMuted: mutedB,
                hasOutput: GetSelectedOutputId(_outputBSelect) != null,
                accentColor: palette.ChannelB,
                softColor: palette.ChannelBSoft,
                textColor: palette.ChannelBText,
                palette: palette,
                pulsePeriod: 1.55f);
        }
    }

    private void RenderSignalConduit(
        string channelTag,
        bool isLive,
        bool isActive,
        bool isMuted,
        bool hasOutput,
        ColorF accentColor,
        ColorF softColor,
        ColorF textColor,
        DualAudioColors palette,
        float pulsePeriod)
    {
        ColorF railColor = isActive
            ? accentColor.WithAlpha(0.32f)
            : isMuted && hasOutput
                ? palette.MuteAccent.WithAlpha(0.28f)
                : palette.SignalRailIdle;

        ColorF pillFill = isActive
            ? softColor
            : isMuted && hasOutput
                ? palette.MuteSoft
                : Colors.Surface;

        ColorF pillText = isActive
            ? textColor
            : isMuted && hasOutput
                ? palette.MuteText
                : Colors.MutedText;

        using (Row().Grow().Gap(6).ItemsCenter())
        {
            // Clipped horizontal conduit track with GPU-composited sliding photon pulse while active.
            using (Row()
                .Decorative()
                .Grow()
                .Height(5)
                .Pill()
                .Clip()
                .Fill(railColor)
                .PaintSpring(DualAudioTheme.SpringSmooth))
            {
                if (isActive)
                {
                    Box()
                        .Decorative()
                        .WidthOfParent(0.34f)
                        .Height(5)
                        .Pill()
                        .Gradient(GradientFill.Linear(accentColor.WithAlpha(0.15f), accentColor, 90f))
                        .Loop(LoopKind.Slide, pulsePeriod, from: -0.35f, span: 1.7f);
                }
            }

            // Target channel badge (A or B)
            using (Row()
                .Decorative()
                .PadX(8)
                .PadY(2)
                .Gap(4)
                .ItemsCenter()
                .Pill()
                .Fill(pillFill)
                .Border(1, isActive ? accentColor.WithAlpha(0.42f) : palette.CardBorder)
                .PaintSpring(DualAudioTheme.SpringSnappy))
            {
                Box()
                    .Decorative()
                    .Size(5)
                    .Pill()
                    .Fill(isActive ? accentColor : isMuted && hasOutput ? palette.MuteAccent : Colors.MutedText);

                Text(channelTag).Caption().Bold().TextColor(pillText);
            }
        }
    }

    private void RenderOutputCard(
        int key,
        string channelCode,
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
        bool isBoost = volumePercent > 100 && !isMuted;
        bool isLiveActive = _status.IsRunning && pipelineState == OutputPipelineState.Active;
        bool isDisabledOutput = GetSelectedOutputId(selectState) == null;

        ColorF topStart = isMuted
            ? palette.MuteAccent
            : isBoost
                ? palette.Boost
                : channelAccent;
        ColorF topEnd = isMuted
            ? palette.MuteAccent.WithAlpha(0.55f)
            : isBoost
                ? palette.ChannelBGradientEnd
                : channelGradEnd;

        ColorF cardBorder = isMuted
            ? palette.MuteAccent.WithAlpha(0.32f)
            : isLiveActive
                ? channelAccent.WithAlpha(0.42f)
                : palette.CardBorder;

        ColorF meterColor = isMuted
            ? palette.MuteAccent.WithAlpha(0.35f)
            : isBoost
                ? palette.Boost
                : channelAccent;

        float volumeArcDegrees = Math.Clamp((volumeSlider.Value / 150f) * 360f, 0f, 360f);

        using (Column(id: key)
            .MinWidth(0)
            .FillWidth(stacked)
            .Share(!stacked)
            .Radius(14)
            .Clip()
            .Fill(palette.CardSurface)
            .Border(1, cardBorder)
            .HoverBorder(isMuted ? palette.MuteAccent.WithAlpha(0.52f) : channelAccent.WithAlpha(0.55f))
            .Shadow(Colors.CardShadow)
            .PaintSpring(DualAudioTheme.SpringSmooth))
        {
            // Signature top gradient stripe reflecting channel identity & live/mute/boost state.
            Box()
                .Decorative()
                .FillWidth()
                .Height(3)
                .Gradient(GradientFill.Linear(topStart, topEnd, 90f))
                .Opacity(isDisabledOutput ? 0.25f : isLiveActive || isMuted ? 1f : 0.65f)
                .PaintSpring(DualAudioTheme.SpringSnappy);

            using (Column().MinWidth(0).PadX(15).PadY(13).Gap(10))
            {
                // Header: tinted channel emblem + title + live morphing status badge
                using (Row().MinWidth(0).Gap(10).ItemsCenter())
                {
                    using (Row()
                        .Decorative()
                        .Size(32)
                        .Radius(9)
                        .JustifyCenter()
                        .ItemsCenter()
                        .Fill(isMuted ? palette.MuteSoft : channelSoft)
                        .PaintSpring(DualAudioTheme.SpringSnappy))
                    {
                        Icon(DualAudioIcons.Headphones)
                            .Decorative()
                            .Size(17)
                            .TextColor(isMuted ? palette.MuteText : channelText);
                    }

                    using (Column().MinWidth(0).Grow().Gap(1))
                    {
                        Text(title).Heading().Bold().Ellipsis();
                        if (isLiveActive)
                        {
                            Text("Streaming live").Caption().TextColor(palette.LiveText).Ellipsis();
                        }
                        else if (isMuted)
                        {
                            Text("Channel muted").Caption().TextColor(palette.MuteText).Ellipsis();
                        }
                        else if (isDisabledOutput)
                        {
                            Text("Channel off").Caption().Muted().Ellipsis();
                        }
                        else
                        {
                            Text($"Channel {channelCode} ready").Caption().Muted().Ellipsis();
                        }
                    }

                    RenderOutputBadge(pipelineState, isMuted, activeSampleRate, isDisabledOutput);
                }

                // Output device picker
                using (Field(deviceFieldLabel))
                {
                    Select(selectState, _outputOptions, deviceChanged)
                        .FillWidth()
                        .Disabled(_status.IsRunning);
                }

                // Live spring-animated audio level meter bar
                Progress(isMuted ? 0f : liveLevel, color: meterColor)
                    .Decorative()
                    .FillWidth()
                    .Height(5)
                    .Radius(3)
                    .Animate(DualAudioTheme.SpringMeter);

                // Volume section with live RingArc gain dial + boost highlight
                using (Column().MinWidth(0).Gap(5))
                {
                    using (Row().MinWidth(0).Gap(7).ItemsCenter().WrapItems())
                    {
                        Icon(isMuted ? DualAudioIcons.VolumeMuted : DualAudioIcons.VolumeOn)
                            .Decorative()
                            .Size(14)
                            .TextColor(isMuted ? palette.MuteText : isBoost ? palette.BoostText : channelText);

                        Text("Volume").Decorative().Small().Bold().Grow();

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
                                Text("BOOST").Caption().Bold().TextColor(palette.BoostText);
                            }
                        }

                        Box()
                            .Decorative()
                            .Size(16)
                            .RingArc(
                                start: isMuted ? palette.MuteAccent : channelAccent,
                                end: isMuted ? palette.MuteAccent : isBoost ? palette.Boost : channelGradEnd,
                                angleDegrees: isMuted ? 0f : volumeArcDegrees,
                                thickness: 2.5f,
                                track: palette.MeterTrack,
                                radius: 8f)
                            .Animate(DualAudioTheme.SpringSnappy);

                        Text($"{volumePercent}%")
                            .Font(FontId.Monospace)
                            .Small()
                            .Bold()
                            .TextColor(isMuted ? Colors.MutedText : isBoost ? palette.BoostText : Colors.Text);
                    }

                    Slider(volumeSlider, volumeChanged, label: volumeLabel).FillWidth();
                }

                // Sync Delay section with precision ±10 ms tactile stepper pills + instant reset
                using (Column().MinWidth(0).Gap(5))
                {
                    using (Row().MinWidth(0).Gap(5).ItemsCenter().WrapItems())
                    {
                        Icon(DualAudioIcons.SyncClock)
                            .Decorative()
                            .Size(14)
                            .TextColor(delayMs > 0 ? channelText : Colors.MutedText);

                        Text("Sync Delay").Decorative().Small().Bold().Grow();

                        Button("-10", nudgeDelayDown, ButtonKind.Ghost, label: decDelayLabel)
                            .PadX(7)
                            .PadY(2)
                            .Radius(6)
                            .Fill(Colors.Well)
                            .Border(1, palette.CardBorder)
                            .HoverFill(Colors.Hover)
                            .Disabled(delayMs <= DelayRingBuffer.MinDelayMs);

                        Button("+10", nudgeDelayUp, ButtonKind.Ghost, label: incDelayLabel)
                            .PadX(7)
                            .PadY(2)
                            .Radius(6)
                            .Fill(Colors.Well)
                            .Border(1, palette.CardBorder)
                            .HoverFill(Colors.Hover)
                            .Disabled(delayMs >= DelayRingBuffer.MaxDelayMs);

                        if (delayMs > 0)
                        {
                            Button(DualAudioIcons.Reset, resetDelay, ButtonKind.Ghost, label: resetDelayLabel)
                                .PadX(5)
                                .PadY(2)
                                .Radius(6)
                                .Fill(Colors.Well)
                                .Border(1, palette.CardBorder)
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

                // Footer row: Mute switch with crimson-rose active track & tactile state feedback
                using (Row().MinWidth(0).PadTop(2).Gap(8).ItemsCenter().WrapItems())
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
                        Text($"+{extra}% gain").Caption().Bold().TextColor(palette.BoostText);
                    }
                    else
                    {
                        Text("0 dB nominal").Caption().Muted();
                    }
                }
            }
        }
    }

    private void RenderSampleRatePill(int sampleRate, DualAudioColors palette)
    {
        int wholeKhz = sampleRate / 1000;
        using (Row()
            .PadX(9)
            .PadY(4)
            .Gap(5)
            .ItemsCenter()
            .Pill()
            .Fill(palette.LiveSoft)
            .Border(1, palette.Live.WithAlpha(0.32f)))
        {
            if (sampleRate % 1000 == 0)
            {
                Text($"{wholeKhz} kHz").Font(FontId.Monospace).Caption().Bold().TextColor(palette.LiveText);
            }
            else
            {
                double khz = sampleRate / 1000.0;
                Text($"{khz:0.#} kHz").Font(FontId.Monospace).Caption().Bold().TextColor(palette.LiveText);
            }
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

    private void RenderTransportDock(DualAudioColors palette, bool compact)
    {
        bool isLive = _status.IsRunning;
        ColorF dotColor = GetStatusDotColor(palette);
        bool canStart = _devices.Count > 0
            && (GetSelectedOutputId(_outputASelect) != null || GetSelectedOutputId(_outputBSelect) != null);

        int delayDelta = Math.Abs((int)MathF.Round(_delayA.Value) - (int)MathF.Round(_delayB.Value));
        int activeOutputs = (GetSelectedOutputId(_outputASelect) != null ? 1 : 0)
            + (GetSelectedOutputId(_outputBSelect) != null ? 1 : 0);

        using (Row(id: "transport-dock")
            .PadX(14)
            .PadY(11)
            .Gap(12)
            .ItemsCenter()
            .WrapItems()
            .Radius(14)
            .Fill(palette.DockSurface)
            .Border(1, isLive ? palette.Live.WithAlpha(0.36f) : palette.DockBorder)
            .Shadow(Colors.CardShadow)
            .PaintSpring(DualAudioTheme.SpringSmooth))
        {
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

            using (Row().Grow().Gap(10).ItemsCenter())
            {
                // Glowing status orb
                using (Row()
                    .Decorative()
                    .Size(18)
                    .Pill()
                    .JustifyCenter()
                    .ItemsCenter()
                    .Fill(dotColor.WithAlpha(isLive ? 0.22f : 0.12f))
                    .PaintSpring(DualAudioTheme.SpringGlow))
                {
                    Box()
                        .Decorative()
                        .Size(8)
                        .Pill()
                        .Fill(dotColor)
                        .Loop(isLive ? LoopKind.Bounce : LoopKind.None, 1.5f);
                }

                using (Column().Grow().Gap(1))
                {
                    Text(_status.StatusText)
                        .Small()
                        .Bold()
                        .Wrap()
                        .Loop(isLive ? LoopKind.Shimmer : LoopKind.None, 2.6f, from: 0.72f);

                    if (!compact)
                    {
                        if (isLive)
                        {
                            Text($"{activeOutputs} {(activeOutputs == 1 ? "output" : "outputs")} · Sync offset {delayDelta} ms")
                                .Caption()
                                .Muted();
                        }
                        else if (canStart)
                        {
                            Text($"{activeOutputs} {(activeOutputs == 1 ? "output" : "outputs")} armed · Zero-copy DSP ready")
                                .Caption()
                                .Muted();
                        }
                        else
                        {
                            Text("Select at least one output device to enable routing")
                                .Caption()
                                .Muted();
                        }
                    }
                }
            }

            if (_trayService.IsActive)
            {
                Button(DualAudioIcons.TrayMinimize, "Hide to Tray", HideToTrayCommand, ButtonKind.Standard);
            }
        }
    }

    private ColorF GetStatusDotColor(DualAudioColors palette)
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
            // Deterministic levels in headless runs so Settle() finishes promptly with 0 B allocated.
            _smoothedSourceLevel = levels.SourcePeak;
            _smoothedLevelA = levels.OutputAPeak;
            _smoothedLevelB = levels.OutputBPeak;
            return;
        }

        _smoothedSourceLevel = SmoothMeter(_smoothedSourceLevel, levels.SourcePeak);
        _smoothedLevelA = SmoothMeter(_smoothedLevelA, levels.OutputAPeak);
        _smoothedLevelB = SmoothMeter(_smoothedLevelB, levels.OutputBPeak);

        // Schedule next 20 Hz lock-free meter sample; GPU SpringSpec interpolates smoothly at display refresh.
        RenderAt(Now + MeterPollIntervalSeconds);
    }

    private static float SmoothMeter(float current, float target)
    {
        float clamped = Math.Clamp(target, 0f, 1f);
        // Fast attack, graceful studio release decay.
        return clamped >= current
            ? current + ((clamped - current) * 0.65f)
            : MathF.Max(0f, current * 0.80f);
    }

    [Command]
    private void ToggleTheme()
    {
        Theme = Colors.IsDark ? DualAudioTheme.Light : DualAudioTheme.Dark;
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
