using System.Windows.Media;

namespace HuiYi.App;

/// The same colours as App.xaml, for code-built views. The ones the desktop palette knows (DesktopTheme) are
/// live: they follow day / night, so a window built in code needs no theme code of its own.
public static class Theme
{
    public static bool IsDark => DesktopTheme.IsDark;
    public static Brush Ink => DesktopTheme.Brush("Ink");
    public static Brush Ground => DesktopTheme.Brush("Ground");
    public static Brush SurfaceRaised => DesktopTheme.Brush("InputBack");
    public static Brush SurfaceHover => DesktopTheme.Brush("Hover");
    public static Brush Muted => DesktopTheme.Brush("Muted");
    public static Brush Faint => DesktopTheme.Brush("Faint");
    public static Brush WarnSoft => DesktopTheme.Brush("WarningBack");
    public static Brush WarnBorder => DesktopTheme.Brush("WarningLine");
    public static Brush Danger => DesktopTheme.Brush("DangerText");
    public static Brush PopupBg => DesktopTheme.Brush("PopupBack");
    public static Brush Primary => DesktopTheme.Brush("Primary");
    public static Brush PrimarySoft => DesktopTheme.Brush("PrimarySoft");
    public static readonly Brush OnAir = Frozen(0x22, 0xB0, 0x7D);
    public static readonly Brush Warn = Frozen(0xD9, 0x82, 0x2B);
    public static Brush Grey => DesktopTheme.Brush("Muted");
    public static Brush Grey2 => DesktopTheme.Brush("Faint");
    public static Brush Line => DesktopTheme.Brush("Line");
    public static Brush Surface => DesktopTheme.Brush("Surface");
    // The fixed dark of the first-run band: it stays dark in day and night, so these do not follow the palette.
    public static readonly Brush NightText = Frozen(0xE8, 0xEA, 0xF2);
    public static readonly Brush NightMuted = Frozen(0x8E, 0x94, 0xA8);
    public static readonly Brush NightRaised = Frozen(0x25, 0x29, 0x39);

    /// 发言人 1, 2…: told apart at a glance, readable on the dark panel and on white.
    private static readonly Brush[] Speakers =
    [
        Frozen(0x5B, 0x8D, 0xEF), Frozen(0x2F, 0xB3, 0x8A), Frozen(0xB0, 0x7C, 0xE8),
        Frozen(0xE0, 0x9B, 0x3D), Frozen(0x3B, 0xB4, 0xC9), Frozen(0xE0, 0x6C, 0x9A),
    ];

    // Speaker labels on the light records surfaces need darker variants than the live overlay.
    private static readonly Brush[] PaperSpeakers =
    [
        Frozen(0x33, 0x59, 0xA8), Frozen(0x1C, 0x72, 0x59), Frozen(0x75, 0x48, 0xA4),
        Frozen(0x88, 0x56, 0x13), Frozen(0x16, 0x6C, 0x79), Frozen(0x99, 0x3C, 0x68),
    ];

    public static Brush PaperWarning => DesktopTheme.Brush("PaperWarning");
    public static Brush PaperSuccess => DesktopTheme.Brush("PaperSuccess");
    public static Brush SpeakerOnPaper(int number) => PaperSpeakers[(number - 1) % PaperSpeakers.Length];
    public static Brush Speaker(int number) => Speakers[(number - 1) % Speakers.Length];

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }
}

/// Desktop type sizes, in DIPs before interface zoom.
public static class DesktopType
{
    public const double Caption = 11;
    public const double Detail = 13;
    public const double Label = 14;
    public const double Body = 15;
    public const double Heading = 18;
    public const double Title = 22;
    public const double MeetingTitle = Title;
}
