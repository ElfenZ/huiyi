using Avalonia.Media;
using Avalonia.Media.Immutable;
using HuiYi.Localization;

namespace HuiYi.Mac;

/// The product name shown to users (the same rule as on Windows).
public static class Brand
{
    public static string Name => L.Language.StartsWith("zh") ? L.T("会译") : "HuiYi";
    public static string Tagline => L.T("会议实时字幕与纪要");
}

/// 会译's colours (the same as the Windows app's App.xaml), for code-built views.
public static class Palette
{
    public static readonly IBrush Ground = Solid(0xF5, 0xF6, 0xFA);
    public static readonly IBrush Ink = Solid(0x1E, 0x22, 0x35);
    public static readonly IBrush Primary = Solid(0x4F, 0x5B, 0xD5);
    public static readonly IBrush PrimarySoft = Solid(0xEC, 0xEE, 0xFC);
    public static readonly IBrush OnAir = Solid(0x22, 0xB0, 0x7D);
    public static readonly IBrush Warn = Solid(0xD9, 0x82, 0x2B);
    public static readonly IBrush Grey = Solid(0x64, 0x6B, 0x80);
    public static readonly IBrush Grey2 = Solid(0x9A, 0xA1, 0xB2);
    public static readonly IBrush Line = Solid(0xE3, 0xE6, 0xEE);
    public static readonly IBrush Surface = Solid(0xFF, 0xFF, 0xFF);
    public static readonly IBrush Night = Solid(0x1B, 0x1E, 0x2B);
    public static readonly IBrush NightText = Solid(0xE8, 0xEA, 0xF2);
    public static readonly IBrush NightMuted = Solid(0x8E, 0x94, 0xA8);
    public static readonly IBrush NightFaint = Solid(0x6E, 0x74, 0x88);
    public static readonly IBrush NightRaised = Solid(0x25, 0x29, 0x39);
    public static readonly IBrush NightPill = Solid(0x2C, 0x31, 0x48);
    public static readonly IBrush LiveDot = Solid(0xFF, 0x5C, 0x6C);
    public static readonly IBrush MicOff = Solid(0xFF, 0x6B, 0x78);
    public static readonly IBrush PauseFill = Solid(0x3A, 0x2F, 0x22);
    public static readonly IBrush PauseText = Solid(0xF3, 0xC9, 0x95);
    public static readonly IBrush PauseDot = Solid(0xE6, 0xA2, 0x3C);
    public static readonly IBrush White = Brushes.White;

    /// 发言人 1, 2…: told apart at a glance, readable on the dark panel and on white.
    private static readonly IBrush[] Speakers =
    [
        Solid(0x5B, 0x8D, 0xEF), Solid(0x2F, 0xB3, 0x8A), Solid(0xB0, 0x7C, 0xE8),
        Solid(0xE0, 0x9B, 0x3D), Solid(0x3B, 0xB4, 0xC9), Solid(0xE0, 0x6C, 0x9A),
    ];

    public static IBrush Speaker(int number) => Speakers[(Math.Max(1, number) - 1) % Speakers.Length];

    public static IBrush Solid(byte r, byte g, byte b, byte a = 0xFF) => new ImmutableSolidColorBrush(Color.FromArgb(a, r, g, b));
}
