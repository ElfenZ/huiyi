using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace HuiYi.Mac;

/// 会译's mark, drawn in code like the Windows app's (assets/icon.svg, 100×100 grid): a round white
/// AI buddy with a spark antenna, winking over a meeting note card, on mint.
/// The menu bar shows it too, as the Windows tray does.
public static class Icons
{
    private static Color Hex(string hex) => Color.Parse(hex);
    private static IBrush Solid(string hex, double opacity = 1) => new SolidColorBrush(Hex(hex), opacity);
    private static Geometry Path(string data) => Geometry.Parse(data);
    private static Pen RoundPen(IBrush brush, double width) => new(brush, width) { LineCap = PenLineCap.Round };

    /// A four-pointed spark centred on (x, y).
    private static Geometry Spark(double x, double y, double r)
    {
        var k = r * 0.18;
        string P(double a, double b) => string.Format(CultureInfo.InvariantCulture, "{0:0.###},{1:0.###}", a, b);
        return Path($"M{P(x, y - r)} C{P(x + k, y - k)} {P(x + k, y - k)} {P(x + r, y)} " +
                    $"C{P(x + k, y + k)} {P(x + k, y + k)} {P(x, y + r)} " +
                    $"C{P(x - k, y + k)} {P(x - k, y + k)} {P(x - r, y)} " +
                    $"C{P(x - k, y - k)} {P(x - k, y - k)} {P(x, y - r)} Z");
    }

    private static RenderTargetBitmap Render(int size, Action<DrawingContext> draw)
    {
        var bmp = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var dc = bmp.CreateDrawingContext())
        using (dc.PushTransform(Matrix.CreateScale(size / 100.0, size / 100.0)))
            draw(dc);
        return bmp;
    }

    /// The full-colour mark (windows, the app icon).
    public static Bitmap Mark(int size, bool live) => Render(size, dc =>
    {
        using var clip = dc.PushClip(new RoundedRect(new Rect(0, 0, 100, 100), 23));
        dc.FillRectangle(new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Hex("#34D6A8"), 0), new GradientStop(Hex("#119C7A"), 1) },
        }, new Rect(0, 0, 100, 100));
        dc.FillRectangle(new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromArgb(56, 255, 255, 255), 0), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1) },
        }, new Rect(0, 0, 100, 50));

        dc.DrawGeometry(null, RoundPen(Brushes.White, 3.5), Path("M50,30 Q46,22 50,14"));
        dc.DrawGeometry(Solid("#FFE066"), null, Spark(51, 11, 8));

        dc.DrawEllipse(Brushes.White, null, new Point(50, 64), 38, 34);
        var ink = Solid("#15171C");
        dc.DrawEllipse(ink, null, new Point(38, 54), 4.6, 6);
        dc.DrawEllipse(Brushes.White, null, new Point(39.4, 51.8), 1.6, 1.6);
        dc.DrawGeometry(null, RoundPen(ink, 3.6), Path("M57,54 Q62,49 67,54"));
        var blush = Solid("#FF9EB8", 0.75);
        dc.DrawEllipse(blush, null, new Point(30, 62), 4.2, 4.2);
        dc.DrawEllipse(blush, null, new Point(72, 62), 4.2, 4.2);
        dc.DrawGeometry(null, RoundPen(ink, 2.6), Path("M46,60 Q50,64 54,60"));

        var turn = Matrix.CreateTranslation(-50, -74) * Matrix.CreateRotation(-3 * Math.PI / 180) * Matrix.CreateTranslation(50, 74);
        using (dc.PushTransform(turn))
        {
            dc.DrawRectangle(Solid("#0B5E49", 0.25), null, new Rect(-6, 62.5, 104, 52), 12, 12);
            dc.DrawRectangle(new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Hex("#EEF0F7"), 1) },
            }, null, new Rect(-6, 64, 104, 52), 12, 12);
            dc.DrawLine(RoundPen(Solid("#1E2235"), 5.4), new Point(28, 77), new Point(76, 77));
            dc.DrawLine(RoundPen(Solid("#119C7A"), 5.4), new Point(28, 88), new Point(58, 88));
        }

        if (live)
        {
            dc.DrawEllipse(Brushes.White, null, new Point(82, 18), 15, 15);
            dc.DrawEllipse(Solid("#FF3B4E"), null, new Point(82, 18), 11, 11);
        }
    });

    /// The menu bar's icon: the full-colour mark as the Windows tray shows it (18 pt, drawn at 2×),
    /// with the red on-air dot while listening.
    public static Bitmap MenuBar(bool live) => Mark(36, live);

    public static Avalonia.Controls.WindowIcon Window() => new(Mark(256, false));
}
