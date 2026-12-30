namespace DualAudio.UI;

/// <summary>
/// Crisp resolution-independent vector icons (24x24 viewBox) for DualAudio's studio chrome and controls.
/// Built once at startup for zero steady-state allocations.
/// </summary>
public static class DualAudioIcons
{
    /// <summary>
    /// Full-color layered DualAudio brand emblem for the unified title bar.
    /// </summary>
    public static readonly VectorPath BrandMarkIdle = VectorPath.Layered(
        24f,
        [
            new IconLayer(
                VectorPath.Rect(1f, 1f, 22f, 22f, 6.5f),
                Gradient: IconGradient.Down(ColorF.FromRgb(0x3B82F6), ColorF.FromRgb(0x6366F1))),
            new IconLayer(
                VectorPath.Parse("M6.2 13.4V12a5.8 5.8 0 0 1 11.6 0v1.4").WithStroke(1.9f, LineCap.Round, LineJoin.Round),
                Color: ColorF.White),
            new IconLayer(
                VectorPath.Rect(4.8f, 12.6f, 3.0f, 5.4f, 1.5f),
                Color: ColorF.FromRgb(0xBAE6FD)),
            new IconLayer(
                VectorPath.Rect(16.2f, 12.6f, 3.0f, 5.4f, 1.5f),
                Color: ColorF.FromRgb(0xDDD6FE)),
            new IconLayer(
                VectorPath.Circle(10.3f, 15.6f, 1.25f),
                Color: ColorF.White),
            new IconLayer(
                VectorPath.Circle(13.7f, 15.6f, 1.25f),
                Color: ColorF.White),
        ]);

    /// <summary>
    /// Live emerald-to-cyan layered DualAudio brand emblem when audio routing is active.
    /// </summary>
    public static readonly VectorPath BrandMarkLive = VectorPath.Layered(
        24f,
        [
            new IconLayer(
                VectorPath.Rect(1f, 1f, 22f, 22f, 6.5f),
                Gradient: IconGradient.Down(ColorF.FromRgb(0x10B981), ColorF.FromRgb(0x0EA5E9))),
            new IconLayer(
                VectorPath.Parse("M6.2 13.4V12a5.8 5.8 0 0 1 11.6 0v1.4").WithStroke(1.9f, LineCap.Round, LineJoin.Round),
                Color: ColorF.White),
            new IconLayer(
                VectorPath.Rect(4.8f, 12.6f, 3.0f, 5.4f, 1.5f),
                Color: ColorF.White),
            new IconLayer(
                VectorPath.Rect(16.2f, 12.6f, 3.0f, 5.4f, 1.5f),
                Color: ColorF.White),
            new IconLayer(
                VectorPath.Circle(10.3f, 15.6f, 1.3f),
                Color: ColorF.FromRgb(0xD1FAE5)),
            new IconLayer(
                VectorPath.Circle(13.7f, 15.6f, 1.3f),
                Color: ColorF.FromRgb(0xBAE6FD)),
        ]);

    /// <summary>
    /// Loopback / studio audio waveform icon for the Source Device header.
    /// </summary>
    public static readonly VectorPath AudioWave = VectorPath
        .Parse("M3 12h2M7 8v8M11 5v14M15 8v8M19 10v4M21 12h0.01")
        .WithStroke(2f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Clean modern headphones icon for Output A & Output B cards.
    /// </summary>
    public static readonly VectorPath Headphones = VectorPath
        .Parse("M4 14v-2a8 8 0 0 1 16 0v2M4 14a2 2 0 0 1 2-2h1v7H6a2 2 0 0 1-2-2v-3zM20 14a2 2 0 0 0-2-2h-1v7h1a2 2 0 0 0 2-2v-3z")
        .WithStroke(1.85f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Active volume speaker glyph.
    /// </summary>
    public static readonly VectorPath VolumeOn = VectorPath
        .Parse("M11 5L6 9H3v6h3l5 4V5zM15.5 8.5a5 5 0 0 1 0 7M18.3 5.7a9 9 0 0 1 0 12.6")
        .WithStroke(1.85f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Muted speaker glyph with diagonal slash.
    /// </summary>
    public static readonly VectorPath VolumeMuted = VectorPath
        .Parse("M11 5L6 9H3v6h3l5 4V5zM22 9l-6 6M16 9l6 6")
        .WithStroke(1.85f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Sync delay / latency alignment clock glyph.
    /// </summary>
    public static readonly VectorPath SyncClock = VectorPath
        .Parse("M12 7v5l3.2 2M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0z")
        .WithStroke(1.85f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Filled rounded play triangle for Start Routing.
    /// </summary>
    public static readonly VectorPath Play = VectorPath
        .Parse("M7.5 5.4c0-1.1 1.2-1.8 2.1-1.2l10.2 6.6c0.9 0.6 0.9 1.8 0 2.4L9.6 19.8c-0.9 0.6-2.1-0.1-2.1-1.2V5.4z");

    /// <summary>
    /// Rounded square stop glyph for Stop Routing.
    /// </summary>
    public static readonly VectorPath Stop = VectorPath.Rect(6f, 6f, 12f, 12f, 2.8f);

    /// <summary>
    /// Circular device refresh icon.
    /// </summary>
    public static readonly VectorPath Refresh = VectorPath
        .Parse("M20 11a8.1 8.1 0 0 0-15.5-2M4 5v4h4M4 13a8.1 8.1 0 0 0 15.5 2M20 19v-4h-4")
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Minimize to system tray icon.
    /// </summary>
    public static readonly VectorPath TrayMinimize = VectorPath
        .Parse("M12 4v11M8 11l4 4 4-4M4 19h16")
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Sun icon for switching to Light theme.
    /// </summary>
    public static readonly VectorPath Sun = VectorPath
        .Parse("M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8zM12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4")
        .WithStroke(1.85f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Crescent moon icon for switching to Dark theme.
    /// </summary>
    public static readonly VectorPath Moon = VectorPath
        .Parse("M20.5 14.2A8.5 8.5 0 0 1 9.8 3.5a8.5 8.5 0 1 0 10.7 10.7z")
        .WithStroke(1.85f, LineCap.Round, LineJoin.Round);

    /// <summary>
    /// Reset delay arrow icon.
    /// </summary>
    public static readonly VectorPath Reset = VectorPath
        .Parse("M4 12a8 8 0 1 0 2.3-5.6L4 8.7M4 4v4.7h4.7")
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);
}
