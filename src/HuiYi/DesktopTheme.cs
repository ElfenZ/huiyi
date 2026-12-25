using Microsoft.Win32;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace HuiYi.App;

/// The desktop day / night palette. It is applied app-wide (see Apply), so every window follows it through
/// DynamicResource or the live brushes of `Theme`; the fixed-dark surfaces (live panel, subtitles, first-run
/// band) pick their own keys.
internal static class DesktopTheme
{
    private static readonly ResourceDictionary Resources = new();
    // Keep brush instances for code-built content and existing bindings so open views update in place.
    private static readonly (string Key, int Day, int Night)[] Palette =
    [
        ("Ground", 0xF5F6FA, 0x1B1E2B),
        ("Surface", 0xFFFFFF, 0x252939),
        ("Ink", 0x1E2235, 0xE8EAF2),
        ("Muted", 0x596176, 0xA7ADC0),
        ("Faint", 0x646B80, 0xA7ADC0),
        ("Line", 0xE3E6EE, 0x3A3F55),
        ("Primary", 0x4F5BD5, 0xAEB7FF),
        ("PrimarySoft", 0xECEEFC, 0x353B55),
        ("PrimaryFill", 0x4F5BD5, 0x4F5BD5),
        ("SuccessFill", 0x187454, 0x187454),
        ("DangerFill", 0xBB3039, 0xB93241),
        ("Night", 0xF5F6FA, 0x1B1E2B),
        ("NightRaised", 0xE8EBF2, 0x252939),
        ("NightText", 0x1E2235, 0xE8EAF2),
        ("NightMuted", 0x596176, 0xA7ADC0),
        ("ControlLine", 0xA4ADC1, 0x68708A),
        ("HoverLine", 0x7681BD, 0x8F9ADD),
        ("Hover", 0xEEF0F5, 0x2C3148),
        ("Pressed", 0xE3E7FA, 0x353B55),
        ("FocusHalo", 0xDDE2FA, 0x3C4674),
        ("InputBack", 0xF7F8FB, 0x202332),
        ("OverlayInput", 0xFFFFFF, 0x161925),
        ("PanelLine", 0xD5D9E3, 0x3A3F55),
        ("PopupBack", 0xFFFFFF, 0x1F2333),
        ("OverlayHover", 0xECEEFC, 0x2C3148),
        ("OverlaySelected", 0xFFFFFF, 0x3A3F55),
        ("OverlaySelectedText", 0x1E2235, 0xFFFFFF),
        ("OverlayPopup", 0xFFFFFF, 0x1F2333),
        ("OverlayPill", 0xE8EBF2, 0x2C3148),
        ("SubtitleBack", 0xFFFFFF, 0x111320),
        ("WarningBack", 0xFFF8EB, 0x3A2F22),
        ("SearchHitBack", 0xF5D77E, 0x74541E),
        ("SearchHitText", 0x392B0D, 0xFFF4CB),
        ("WarningLine", 0xF5DEB3, 0x68503A),
        ("PaperWarning", 0x885613, 0xF3C995),
        ("WarningIconFill", 0x9D5C1B, 0x9D5C1B),
        ("PaperSuccess", 0x1C7259, 0x72D8B1),
        ("DangerText", 0xAD3140, 0xFF9AA4),
        ("DangerBack", 0xFFF1F1, 0x482B37),
        ("DangerLine", 0xF6B9BB, 0x6F4350),
        ("ScrollbarThumb", 0x8590A8, 0x8E94A8),
        ("OverlayScrollbarThumb", 0x8590A8, 0xA7ADC0),
    ];

    private static readonly SolidColorBrush[] Colors = Palette.Select(_ => new SolidColorBrush()).ToArray();
    // Lighten the live speaker hues enough for the selected / hovered transcript rows.
    private static readonly int[] NightSpeakers = [0x8DAEFF, 0x62CDA9, 0xC39BF3, 0xE0B56B, 0x65C7D8, 0xF096B4];
    private static readonly SolidColorBrush[] SpeakerColors = NightSpeakers.Select(_ => new SolidColorBrush()).ToArray();
    private static readonly Brush[] SpeakerBrushes = SpeakerColors.Select(BoundBrush).ToArray();

    private static Brush BoundBrush(SolidColorBrush color)
    {
        // WPF seals freezable template resources. A bound colour keeps the shared brush live.
        var brush = new SolidColorBrush();
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty,
            new Binding(nameof(SolidColorBrush.Color)) { Source = color, Mode = BindingMode.OneWay });
        return brush;
    }
    private static bool? dark;
    internal static bool IsDark => dark == true;
    internal static event Action? Changed;

    internal static void Attach(FrameworkElement element)
    {
        if (!element.Resources.MergedDictionaries.Contains(Resources)) element.Resources.MergedDictionaries.Add(Resources);
    }
    internal static Brush Brush(string key) => (Brush)Resources[key];
    internal static Brush Speaker(int number) => SpeakerBrushes[(number - 1) % SpeakerBrushes.Length];

    internal static bool WindowsAppsDark() => Equals(Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1), 0);

    private static Color Rgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    internal static void Apply(DesktopThemeMode mode, bool windowsDark)
    {
        var next = mode switch { DesktopThemeMode.Light => false, DesktopThemeMode.Dark => true, _ => windowsDark };
        if (dark == next) return;
        for (var i = 0; i < Palette.Length; i++)
        {
            var (key, day, night) = Palette[i];
            var rgb = next ? night : day;
            Colors[i].Color = Rgb(rgb);
            if (dark == null) Resources.Add(key, BoundBrush(Colors[i]));
        }
        for (var i = 0; i < SpeakerColors.Length; i++)
            SpeakerColors[i].Color = next ? Rgb(NightSpeakers[i]) : ((SolidColorBrush)Theme.SpeakerOnPaper(i + 1)).Color;
        if (dark == null)
        {
            // The v0.8.0 controls share the same live brushes as the existing desktop UI.
            foreach (var (name, key) in new (string, string)[]
            {
                ("SurfaceRaised", "InputBack"), ("SurfaceHover", "Hover"), ("LineStrong", "ControlLine"),
                ("PrimaryHover", "HoverLine"), ("OnAir", "PaperSuccess"), ("OnAirSoft", "Hover"), ("OnAirBorder", "Line"),
                ("Warn", "PaperWarning"), ("WarnSoft", "WarningBack"), ("WarnBorder", "WarningLine"),
                ("Danger", "DangerText"), ("DangerSoft", "DangerBack"), ("DangerBorder", "DangerLine"),
                ("FieldBg", "Surface"), ("FieldFocusBg", "Surface"), ("SegTrack", "Hover"), ("TrackOff", "ControlLine"),
                ("ScrollThumb", "ScrollbarThumb"), ("PopupBg", "PopupBack"), ("PopupBorder", "Line"),
                ("SearchHighlightBg", "SearchHitBack"), ("SearchHighlightInk", "SearchHitText"),
            }) Resources.Add(name, Brush(key));
            Resources.Add(SystemColors.ControlTextBrushKey, Brush("Ink"));
            Resources.Add(SystemColors.WindowTextBrushKey, Brush("Ink"));
            Resources.Add(SystemColors.GrayTextBrushKey, Brush("Muted"));
            Resources.Add(SystemColors.HighlightBrushKey, Brush("PrimaryFill"));
            // App-wide, not per window: every window reads these through DynamicResource, so a dialog needs no
            // opt-in. The brushes are bound to the live colours above and follow later day / night switches.
            if (Application.Current is { } app)
                foreach (System.Collections.DictionaryEntry entry in Resources) app.Resources[entry.Key] = entry.Value;
        }
        dark = next;
        if (Application.Current is { } current)
            foreach (Window window in current.Windows) Native.SetDarkTitleBar(window, next);
        Changed?.Invoke();
    }
}
