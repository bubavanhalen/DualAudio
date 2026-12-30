using CushtyUI.Motion;

namespace DualAudio.UI;

/// <summary>
/// Windows 11 Fluent / Settings surface and semantic tokens carried on <see cref="Theme.AppColors"/>.
/// Cards lift gently ABOVE the frosted Mica backdrop via subtle translucent white veils with hairline
/// borders and zero dark drop shadows — matching native Windows 11 Settings polarity in both Dark and Light modes.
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
    ColorF CardSurfaceHover,
    ColorF CardBorder,
    ColorF CardDivider,
    ColorF ControlFill,
    ColorF ControlBorder,
    ColorF MeterTrack,
    ColorF SignalRailIdle,
    SwitchStyle MuteSwitchStyle);

/// <summary>
/// Authentic Windows 11 Settings Dark & Light themes (neutral Mica base + subtle light-lifted translucent cards)
/// with automatic Windows 11 system accent color synchronization.
/// </summary>
public static class DualAudioTheme
{
    public static readonly SpringSpec SpringSnappy = new(0.24, 0.12);
    public static readonly SpringSpec SpringSmooth = new(0.32, 0.04);
    public static readonly SpringSpec SpringMeter = new(0.16, 0.0);

    private static readonly ColorF DefaultDarkAccent = ColorF.FromRgb(0x3B82F6);
    private static readonly ColorF DefaultLightAccent = ColorF.FromRgb(0x005FB8);

    private static readonly DualAudioColors DarkPalette = new(
        ChannelA: ColorF.FromRgb(0x60CDFF),
        ChannelASoft: ColorF.FromRgb(0x60CDFF, 0.13f),
        ChannelAText: ColorF.FromRgb(0x7CD7FF),
        ChannelAGradientEnd: ColorF.FromRgb(0x4CC2FF),
        ChannelB: ColorF.FromRgb(0xB4A0FF),
        ChannelBSoft: ColorF.FromRgb(0xB4A0FF, 0.13f),
        ChannelBText: ColorF.FromRgb(0xC9BBFF),
        ChannelBGradientEnd: ColorF.FromRgb(0xD2A8FF),
        Live: ColorF.FromRgb(0x6CCB5F),
        LiveSoft: ColorF.FromRgb(0x6CCB5F, 0.15f),
        LiveText: ColorF.FromRgb(0x7AD96E),
        Boost: ColorF.FromRgb(0xFCE100),
        BoostSoft: ColorF.FromRgb(0xF59E0B, 0.16f),
        BoostText: ColorF.FromRgb(0xFCD34D),
        MuteAccent: ColorF.FromRgb(0xFF6B81),
        MuteSoft: ColorF.FromRgb(0xFF6B81, 0.15f),
        MuteText: ColorF.FromRgb(0xFF99A4),
        CardSurface: ColorF.FromRgb(0xFFFFFF, 0.052f),
        CardSurfaceHover: ColorF.FromRgb(0xFFFFFF, 0.068f),
        CardBorder: ColorF.FromRgb(0xFFFFFF, 0.062f),
        CardDivider: ColorF.FromRgb(0xFFFFFF, 0.065f),
        ControlFill: ColorF.FromRgb(0xFFFFFF, 0.060f),
        ControlBorder: ColorF.FromRgb(0xFFFFFF, 0.075f),
        MeterTrack: ColorF.FromRgb(0xFFFFFF, 0.085f),
        SignalRailIdle: ColorF.FromRgb(0xFFFFFF, 0.10f),
        MuteSwitchStyle: new SwitchStyle { On = ColorF.FromRgb(0xE11D48) });

    private static readonly DualAudioColors LightPalette = new(
        ChannelA: ColorF.FromRgb(0x005FB8),
        ChannelASoft: ColorF.FromRgb(0x005FB8, 0.09f),
        ChannelAText: ColorF.FromRgb(0x0052A3),
        ChannelAGradientEnd: ColorF.FromRgb(0x0078D4),
        ChannelB: ColorF.FromRgb(0x6B4EFF),
        ChannelBSoft: ColorF.FromRgb(0x6B4EFF, 0.09f),
        ChannelBText: ColorF.FromRgb(0x5B3FE0),
        ChannelBGradientEnd: ColorF.FromRgb(0x886CE4),
        Live: ColorF.FromRgb(0x0F7B0F),
        LiveSoft: ColorF.FromRgb(0x0F7B0F, 0.10f),
        LiveText: ColorF.FromRgb(0x0E6F0E),
        Boost: ColorF.FromRgb(0x9D5D00),
        BoostSoft: ColorF.FromRgb(0xD97706, 0.12f),
        BoostText: ColorF.FromRgb(0x92400E),
        MuteAccent: ColorF.FromRgb(0xC42B1C),
        MuteSoft: ColorF.FromRgb(0xC42B1C, 0.09f),
        MuteText: ColorF.FromRgb(0xB3261E),
        CardSurface: ColorF.FromRgb(0xFFFFFF, 0.70f),
        CardSurfaceHover: ColorF.FromRgb(0xFFFFFF, 0.84f),
        CardBorder: ColorF.FromRgb(0x000000, 0.058f),
        CardDivider: ColorF.FromRgb(0x000000, 0.06f),
        ControlFill: ColorF.FromRgb(0xFFFFFF, 0.72f),
        ControlBorder: ColorF.FromRgb(0x000000, 0.085f),
        MeterTrack: ColorF.FromRgb(0x000000, 0.08f),
        SignalRailIdle: ColorF.FromRgb(0x000000, 0.11f),
        MuteSwitchStyle: new SwitchStyle { On = ColorF.FromRgb(0xC42B1C) });

    public static Theme CreateDark(ColorF? systemAccent = null)
    {
        ColorF accent = systemAccent ?? DefaultDarkAccent;
        return Theme.Dark.WithAccent(accent) with
        {
            Background = ColorF.FromRgb(0x202020),
            Surface = ColorF.FromRgb(0x2B2B2B),
            RaisedSurface = ColorF.FromRgb(0x2C2C2C),
            Border = ColorF.FromRgb(0x383838),
            Field = ColorF.FromRgb(0xFFFFFF, 0.058f),
            FieldBorder = ColorF.FromRgb(0xFFFFFF, 0.085f),
            Well = ColorF.FromRgb(0xFFFFFF, 0.045f),
            Hover = ColorF.FromRgb(0xFFFFFF, 0.065f),
            Pressed = ColorF.FromRgb(0xFFFFFF, 0.04f),
            Text = ColorF.FromRgb(0xFFFFFF),
            MutedText = ColorF.FromRgb(0xC2C2C2),
            DesktopTint = 0.86f,
            CardRadius = 8f,
            Radius = 5f,
            CardShadow = default,
            Spring = SpringSnappy,
            AppColors = DarkPalette,
        };
    }

    public static Theme CreateLight(ColorF? systemAccent = null)
    {
        ColorF accent = systemAccent ?? DefaultLightAccent;
        return Theme.Light.WithAccent(accent) with
        {
            Background = ColorF.FromRgb(0xF3F3F3),
            Surface = ColorF.FromRgb(0xFBFBFB),
            RaisedSurface = ColorF.FromRgb(0xFFFFFF),
            Border = ColorF.FromRgb(0xE5E5E5),
            Field = ColorF.FromRgb(0xFFFFFF, 0.72f),
            FieldBorder = ColorF.FromRgb(0x000000, 0.095f),
            Well = ColorF.FromRgb(0x000000, 0.038f),
            Hover = ColorF.FromRgb(0x000000, 0.04f),
            Pressed = ColorF.FromRgb(0x000000, 0.025f),
            Text = ColorF.FromRgb(0x1B1B1B),
            MutedText = ColorF.FromRgb(0x5C5C5C),
            DesktopTint = 0.88f,
            CardRadius = 8f,
            Radius = 5f,
            CardShadow = default,
            Spring = SpringSnappy,
            AppColors = LightPalette,
        };
    }

    public static Theme Dark { get; } = CreateDark();
    public static Theme Light { get; } = CreateLight();
    public static Theme System { get; } = Theme.Follow(Light, Dark);
}
