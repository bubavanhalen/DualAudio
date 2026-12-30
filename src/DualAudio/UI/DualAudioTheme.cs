using CushtyUI.Motion;

namespace DualAudio.UI;

/// <summary>
/// Curated semantic studio palette carried on <see cref="Theme.AppColors"/> so every UI surface
/// stays 100% theme-driven (zero literal colors or IsDark branches in Render) and passes WCAG contrast.
/// </summary>
public sealed record DualAudioColors(
    ColorF ChannelA,
    ColorF ChannelASoft,
    ColorF ChannelAText,
    ColorF ChannelAGradientEnd,
    ColorF ChannelB,
    ColorF ChannelBSoft,
    ColorF ChannelBText,
    ColorF ChannelBGradientEnd,
    ColorF Live,
    ColorF LiveSoft,
    ColorF LiveText,
    ColorF Boost,
    ColorF BoostSoft,
    ColorF BoostText,
    ColorF MuteAccent,
    ColorF MuteSoft,
    ColorF MuteText,
    ColorF CardSurface,
    ColorF CardBorder,
    ColorF CardBorderActive,
    ColorF DockSurface,
    ColorF DockBorder,
    ColorF MeterTrack,
    ColorF SignalRailIdle,
    ColorF HeroTintStart,
    ColorF HeroTintEnd,
    ColorF TitleBarDivider,
    SwitchStyle MuteSwitchStyle);

/// <summary>
/// Studio Light & Dark themes tuned for Windows 11 Mica/DesktopBlur frameless chrome and spring motion.
/// </summary>
public static class DualAudioTheme
{
    public static readonly SpringSpec SpringSnappy = new(0.28, 0.16);
    public static readonly SpringSpec SpringSmooth = new(0.36, 0.08);
    public static readonly SpringSpec SpringMeter = new(0.18, 0.0);
    public static readonly SpringSpec SpringGlow = new(0.45, 0.05);

    private static readonly DualAudioColors DarkPalette = new(
        ChannelA: ColorF.FromRgb(0x38BDF8),
        ChannelASoft: ColorF.FromRgb(0x38BDF8, 0.14f),
        ChannelAText: ColorF.FromRgb(0x7DD3FC),
        ChannelAGradientEnd: ColorF.FromRgb(0x3B82F6),
        ChannelB: ColorF.FromRgb(0xA78BFA),
        ChannelBSoft: ColorF.FromRgb(0xA78BFA, 0.15f),
        ChannelBText: ColorF.FromRgb(0xC4B5FD),
        ChannelBGradientEnd: ColorF.FromRgb(0xEC4899),
        Live: ColorF.FromRgb(0x10B981),
        LiveSoft: ColorF.FromRgb(0x10B981, 0.18f),
        LiveText: ColorF.FromRgb(0x34D399),
        Boost: ColorF.FromRgb(0xF59E0B),
        BoostSoft: ColorF.FromRgb(0xF59E0B, 0.18f),
        BoostText: ColorF.FromRgb(0xFBBF24),
        MuteAccent: ColorF.FromRgb(0xF43F5E),
        MuteSoft: ColorF.FromRgb(0xF43F5E, 0.16f),
        MuteText: ColorF.FromRgb(0xFDA4AF),
        CardSurface: ColorF.FromRgb(0x181B24, 0.88f),
        CardBorder: ColorF.FromRgb(0xFFFFFF, 0.08f),
        CardBorderActive: ColorF.FromRgb(0xFFFFFF, 0.16f),
        DockSurface: ColorF.FromRgb(0x141720, 0.92f),
        DockBorder: ColorF.FromRgb(0xFFFFFF, 0.10f),
        MeterTrack: ColorF.FromRgb(0xFFFFFF, 0.08f),
        SignalRailIdle: ColorF.FromRgb(0xFFFFFF, 0.11f),
        HeroTintStart: ColorF.FromRgb(0x181C27, 0.90f),
        HeroTintEnd: ColorF.FromRgb(0x141721, 0.88f),
        TitleBarDivider: ColorF.FromRgb(0xFFFFFF, 0.06f),
        MuteSwitchStyle: new SwitchStyle { On = ColorF.FromRgb(0xF43F5E) });

    private static readonly DualAudioColors LightPalette = new(
        ChannelA: ColorF.FromRgb(0x0284C7),
        ChannelASoft: ColorF.FromRgb(0x0284C7, 0.11f),
        ChannelAText: ColorF.FromRgb(0x0369A1),
        ChannelAGradientEnd: ColorF.FromRgb(0x2563EB),
        ChannelB: ColorF.FromRgb(0x7C3AED),
        ChannelBSoft: ColorF.FromRgb(0x7C3AED, 0.11f),
        ChannelBText: ColorF.FromRgb(0x6D28D9),
        ChannelBGradientEnd: ColorF.FromRgb(0xDB2777),
        Live: ColorF.FromRgb(0x059669),
        LiveSoft: ColorF.FromRgb(0x059669, 0.12f),
        LiveText: ColorF.FromRgb(0x047857),
        Boost: ColorF.FromRgb(0xD97706),
        BoostSoft: ColorF.FromRgb(0xD97706, 0.13f),
        BoostText: ColorF.FromRgb(0xB45309),
        MuteAccent: ColorF.FromRgb(0xE11D48),
        MuteSoft: ColorF.FromRgb(0xE11D48, 0.11f),
        MuteText: ColorF.FromRgb(0xBE123C),
        CardSurface: ColorF.FromRgb(0xFFFFFF, 0.84f),
        CardBorder: ColorF.FromRgb(0x0F172A, 0.08f),
        CardBorderActive: ColorF.FromRgb(0x0F172A, 0.16f),
        DockSurface: ColorF.FromRgb(0xFFFFFF, 0.90f),
        DockBorder: ColorF.FromRgb(0x0F172A, 0.10f),
        MeterTrack: ColorF.FromRgb(0x0F172A, 0.08f),
        SignalRailIdle: ColorF.FromRgb(0x0F172A, 0.12f),
        HeroTintStart: ColorF.FromRgb(0xF8FAFF, 0.90f),
        HeroTintEnd: ColorF.FromRgb(0xFFFFFF, 0.86f),
        TitleBarDivider: ColorF.FromRgb(0x0F172A, 0.06f),
        MuteSwitchStyle: new SwitchStyle { On = ColorF.FromRgb(0xE11D48) });

    public static Theme Dark { get; } = Theme.Dark.WithAccent(ColorF.FromRgb(0x3B82F6)) with
    {
        Background = ColorF.FromRgb(0x0F1118),
        Surface = ColorF.FromRgb(0x181B24),
        RaisedSurface = ColorF.FromRgb(0x212533),
        Border = ColorF.FromRgb(0x2E3446),
        MutedText = ColorF.FromRgb(0xA4ABC0),
        DesktopTint = 0.78f,
        CardRadius = 14f,
        Radius = 9f,
        CardShadow = new BoxShadow(0f, 6f, 20f, ColorF.FromRgb(0x000000, 0.28f), 0f),
        Spring = SpringSnappy,
        AppColors = DarkPalette,
    };

    public static Theme Light { get; } = Theme.Light.WithAccent(ColorF.FromRgb(0x2563EB)) with
    {
        Background = ColorF.FromRgb(0xF3F5FA),
        Surface = ColorF.FromRgb(0xFFFFFF),
        RaisedSurface = ColorF.FromRgb(0xFFFFFF),
        Border = ColorF.FromRgb(0xDCE2EE),
        MutedText = ColorF.FromRgb(0x475569),
        DesktopTint = 0.82f,
        CardRadius = 14f,
        Radius = 9f,
        CardShadow = new BoxShadow(0f, 4f, 16f, ColorF.FromRgb(0x0F172A, 0.07f), 0f),
        Spring = SpringSnappy,
        AppColors = LightPalette,
    };

    public static Theme System { get; } = Theme.Follow(Light, Dark);
}
