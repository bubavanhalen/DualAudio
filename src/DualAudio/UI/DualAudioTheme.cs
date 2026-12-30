using CushtyUI.Motion;

namespace DualAudio.UI;

/// <summary>
/// Curated Fluent / Studio palette carried on <see cref="Theme.AppColors"/>.
/// Designed for translucent Windows 11 Mica (<c>DesktopBlur</c>) + GPU Frosted Glass (<see cref="GlassStyle"/>)
/// with subtle ambient lighting blooms and zero loud borders or hardcoded dark/light checks in Render.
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
    ColorF CardBorder,
    ColorF CardBorderSubtle,
    ColorF AmbientLeftIdle,
    ColorF AmbientRightIdle,
    ColorF AmbientLeftLive,
    ColorF AmbientRightLive,
    ColorF AmbientMuted,
    ColorF MeterTrack,
    ColorF SignalRailIdle,
    GlassStyle CardGlass,
    GlassStyle HeroGlass,
    SwitchStyle MuteSwitchStyle);

/// <summary>
/// Calm, atmospheric Studio Dark and Frosted Porcelain Light themes for DualAudio.
/// </summary>
public static class DualAudioTheme
{
    public static readonly SpringSpec SpringSnappy = new(0.26, 0.14);
    public static readonly SpringSpec SpringSmooth = new(0.38, 0.06);
    public static readonly SpringSpec SpringMeter = new(0.16, 0.0);
    public static readonly SpringSpec SpringAmbient = new(0.65, 0.0);

    private static readonly DualAudioColors DarkPalette = new(
        ChannelA: ColorF.FromRgb(0x38BDF8),
        ChannelASoft: ColorF.FromRgb(0x38BDF8, 0.14f),
        ChannelAText: ColorF.FromRgb(0x7DD3FC),
        ChannelAGradientEnd: ColorF.FromRgb(0x60A5FA),
        ChannelB: ColorF.FromRgb(0xA78BFA),
        ChannelBSoft: ColorF.FromRgb(0xA78BFA, 0.14f),
        ChannelBText: ColorF.FromRgb(0xC4B5FD),
        ChannelBGradientEnd: ColorF.FromRgb(0xC084FC),
        Live: ColorF.FromRgb(0x10B981),
        LiveSoft: ColorF.FromRgb(0x10B981, 0.16f),
        LiveText: ColorF.FromRgb(0x34D399),
        Boost: ColorF.FromRgb(0xF59E0B),
        BoostSoft: ColorF.FromRgb(0xF59E0B, 0.16f),
        BoostText: ColorF.FromRgb(0xFBBF24),
        MuteAccent: ColorF.FromRgb(0xF43F5E),
        MuteSoft: ColorF.FromRgb(0xF43F5E, 0.15f),
        MuteText: ColorF.FromRgb(0xFDA4AF),
        CardBorder: ColorF.FromRgb(0xFFFFFF, 0.09f),
        CardBorderSubtle: ColorF.FromRgb(0xFFFFFF, 0.055f),
        AmbientLeftIdle: ColorF.FromRgb(0x38BDF8, 0.13f),
        AmbientRightIdle: ColorF.FromRgb(0x8B5CF6, 0.13f),
        AmbientLeftLive: ColorF.FromRgb(0x10B981, 0.20f),
        AmbientRightLive: ColorF.FromRgb(0x8B5CF6, 0.19f),
        AmbientMuted: ColorF.FromRgb(0xF43F5E, 0.16f),
        MeterTrack: ColorF.FromRgb(0xFFFFFF, 0.085f),
        SignalRailIdle: ColorF.FromRgb(0xFFFFFF, 0.11f),
        CardGlass: new GlassStyle
        {
            Blur = 16f,
            Depth = 0f,
            Haze = 0.04f,
            Grain = 0.014f,
            Saturation = 1.15f,
            Tint = ColorF.FromRgb(0x151822, 0.72f),
            Rim = ColorF.FromRgb(0xFFFFFF, 0.11f),
            MinContrast = 4.5f,
            Shadow = new BoxShadow(0f, 8f, 24f, ColorF.FromRgb(0x000000, 0.26f), 0f),
        },
        HeroGlass: new GlassStyle
        {
            Blur = 18f,
            Depth = 0f,
            Haze = 0.05f,
            Grain = 0.014f,
            Saturation = 1.18f,
            Tint = ColorF.FromRgb(0x171B26, 0.76f),
            Rim = ColorF.FromRgb(0xFFFFFF, 0.13f),
            MinContrast = 4.5f,
            Shadow = new BoxShadow(0f, 8f, 24f, ColorF.FromRgb(0x000000, 0.28f), 0f),
        },
        MuteSwitchStyle: new SwitchStyle { On = ColorF.FromRgb(0xF43F5E) });

    private static readonly DualAudioColors LightPalette = new(
        ChannelA: ColorF.FromRgb(0x0284C7),
        ChannelASoft: ColorF.FromRgb(0x0284C7, 0.10f),
        ChannelAText: ColorF.FromRgb(0x0369A1),
        ChannelAGradientEnd: ColorF.FromRgb(0x2563EB),
        ChannelB: ColorF.FromRgb(0x7C3AED),
        ChannelBSoft: ColorF.FromRgb(0x7C3AED, 0.10f),
        ChannelBText: ColorF.FromRgb(0x6D28D9),
        ChannelBGradientEnd: ColorF.FromRgb(0x9333EA),
        Live: ColorF.FromRgb(0x059669),
        LiveSoft: ColorF.FromRgb(0x059669, 0.11f),
        LiveText: ColorF.FromRgb(0x047857),
        Boost: ColorF.FromRgb(0xD97706),
        BoostSoft: ColorF.FromRgb(0xD97706, 0.12f),
        BoostText: ColorF.FromRgb(0xB45309),
        MuteAccent: ColorF.FromRgb(0xE11D48),
        MuteSoft: ColorF.FromRgb(0xE11D48, 0.10f),
        MuteText: ColorF.FromRgb(0xBE123C),
        CardBorder: ColorF.FromRgb(0x0F172A, 0.08f),
        CardBorderSubtle: ColorF.FromRgb(0x0F172A, 0.05f),
        AmbientLeftIdle: ColorF.FromRgb(0x38BDF8, 0.14f),
        AmbientRightIdle: ColorF.FromRgb(0xA78BFA, 0.14f),
        AmbientLeftLive: ColorF.FromRgb(0x10B981, 0.18f),
        AmbientRightLive: ColorF.FromRgb(0x8B5CF6, 0.16f),
        AmbientMuted: ColorF.FromRgb(0xF43F5E, 0.13f),
        MeterTrack: ColorF.FromRgb(0x0F172A, 0.085f),
        SignalRailIdle: ColorF.FromRgb(0x0F172A, 0.11f),
        CardGlass: new GlassStyle
        {
            Blur = 16f,
            Depth = 0f,
            Haze = 0.12f,
            Grain = 0.01f,
            Saturation = 1.12f,
            Tint = ColorF.FromRgb(0xFFFFFF, 0.78f),
            Rim = ColorF.FromRgb(0xFFFFFF, 0.75f),
            MinContrast = 4.5f,
            Shadow = new BoxShadow(0f, 6f, 20f, ColorF.FromRgb(0x0F172A, 0.07f), 0f),
        },
        HeroGlass: new GlassStyle
        {
            Blur = 18f,
            Depth = 0f,
            Haze = 0.14f,
            Grain = 0.01f,
            Saturation = 1.15f,
            Tint = ColorF.FromRgb(0xFFFFFF, 0.82f),
            Rim = ColorF.FromRgb(0xFFFFFF, 0.85f),
            MinContrast = 4.5f,
            Shadow = new BoxShadow(0f, 6f, 20f, ColorF.FromRgb(0x0F172A, 0.08f), 0f),
        },
        MuteSwitchStyle: new SwitchStyle { On = ColorF.FromRgb(0xE11D48) });

    public static Theme Dark { get; } = Theme.Dark.WithAccent(ColorF.FromRgb(0x3B82F6)) with
    {
        Background = ColorF.FromRgb(0x0C0E14),
        Surface = ColorF.FromRgb(0x161923),
        RaisedSurface = ColorF.FromRgb(0x1F2433),
        Border = ColorF.FromRgb(0x2B3142),
        MutedText = ColorF.FromRgb(0xA6AEC2),
        DesktopTint = 0.72f,
        CardRadius = 16f,
        Radius = 10f,
        CardShadow = new BoxShadow(0f, 8f, 24f, ColorF.FromRgb(0x000000, 0.28f), 0f),
        Spring = SpringSnappy,
        AppColors = DarkPalette,
    };

    public static Theme Light { get; } = Theme.Light.WithAccent(ColorF.FromRgb(0x2563EB)) with
    {
        Background = ColorF.FromRgb(0xEEF2F8),
        Surface = ColorF.FromRgb(0xFFFFFF),
        RaisedSurface = ColorF.FromRgb(0xFFFFFF),
        Border = ColorF.FromRgb(0xD8DFEC),
        MutedText = ColorF.FromRgb(0x475569),
        DesktopTint = 0.78f,
        CardRadius = 16f,
        Radius = 10f,
        CardShadow = new BoxShadow(0f, 6f, 18f, ColorF.FromRgb(0x0F172A, 0.07f), 0f),
        Spring = SpringSnappy,
        AppColors = LightPalette,
    };

    public static Theme System { get; } = Theme.Follow(Light, Dark);
}
