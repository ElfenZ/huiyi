using Avalonia;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace HuiYi.Mac;

/// The small line icons on the panel and subtitles, drawn as paths on a 16×16 grid (the Mac has no
/// Segoe Fluent Icons). Stroked, rounded, in the button's foreground colour.
public static class Glyphs
{
    public const string Mic = "M8,2.2 C6.8,2.2 6,3 6,4.2 L6,8 C6,9.2 6.8,10 8,10 C9.2,10 10,9.2 10,8 L10,4.2 C10,3 9.2,2.2 8,2.2 Z M3.8,7.6 C3.8,10 5.7,11.9 8,11.9 C10.3,11.9 12.2,10 12.2,7.6 M8,11.9 L8,14";
    public const string MicOff = Mic + " M2.5,2.5 L13.5,13.5";
    /// Half-filled circle: opacity.
    public const string Opacity = "M8,2 A6,6 0 1 1 7.99,2 Z M8,2 L8,14";
    /// A screen with a caption bar: the floating subtitles.
    public const string Subtitles = "M2,3.5 L14,3.5 L14,12.5 L2,12.5 Z M4.5,9.5 L8.5,9.5 M10,9.5 L11.5,9.5";
    /// A tall card: the live panel.
    public const string Panel = "M3.5,2 L12.5,2 L12.5,14 L3.5,14 Z M5.5,5 L10.5,5 M5.5,7.5 L10.5,7.5 M5.5,10 L8.5,10";
    public const string Pencil = "M10.5,2.8 L13.2,5.5 L6,12.7 L2.8,13.2 L3.3,10 Z M9.3,4 L12,6.7";
    /// A dashed frame: snip part of the screen.
    public const string Snip = "M2.5,5 L2.5,2.5 L5,2.5 M11,2.5 L13.5,2.5 L13.5,5 M13.5,11 L13.5,13.5 L11,13.5 M5,13.5 L2.5,13.5 L2.5,11";
    public const string Pause = "M5.5,3.5 L5.5,12.5 M10.5,3.5 L10.5,12.5";
    public const string Play = "M5,3 L12.5,8 L5,13 Z";
    public const string Stop = "M4,4 L12,12 M12,4 L4,12";

    public static Avalonia.Controls.Shapes.Path Icon(string data, double size = 14, double thickness = 1.4) => new()
    {
        Data = Geometry.Parse(data),
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        StrokeThickness = thickness,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        [!Shape.StrokeProperty] = new Avalonia.Data.Binding("Foreground")
        {
            RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor)
            { AncestorType = typeof(Avalonia.Controls.Primitives.TemplatedControl) },
        },
    };
}
