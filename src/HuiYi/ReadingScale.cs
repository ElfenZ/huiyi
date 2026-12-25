using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace HuiYi.App;

/// Independent scale factors for the desktop interface, records text, and live panel text.
public sealed class ReadingScale : INotifyPropertyChanged
{
    public static ReadingScale Interface { get; } = new();
    public static ReadingScale Records { get; } = new();
    public static ReadingScale Instance { get; } = new();

    private double factor = 1;

    public double Factor
    {
        get => factor;
        set
        {
            value = AppSettings.ClampReadingScale(value);
            if (Math.Abs(value - factor) < 0.0001) return;
            factor = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Factor)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// Leave enough logical space for fixed-width controls; fit the zoom on small displays.
    internal static void ApplyTo(Window window, FrameworkElement viewport, FrameworkElement content, double minWidth, double minHeight = 0)
    {
        var chromeHeight = window.MinHeight - minHeight;
        var transform = new ScaleTransform();
        content.LayoutTransform = transform;

        void Fit()
        {
            var factor = Interface.Factor;
            if (viewport.ActualWidth > 0) factor = Math.Min(factor, viewport.ActualWidth / minWidth);
            if (minHeight > 0 && viewport.ActualHeight > 0) factor = Math.Min(factor, viewport.ActualHeight / minHeight);
            transform.ScaleX = transform.ScaleY = factor;
        }

        void Resize()
        {
            var area = SystemParameters.WorkArea;
            window.MinWidth = Math.Min(area.Width * 0.95, Math.Max(minWidth + 16, minWidth * Interface.Factor + 16));
            if (minHeight > 0)
                window.MinHeight = Math.Min(area.Height * 0.95, Math.Max(minHeight + chromeHeight, minHeight * Interface.Factor + chromeHeight));
            Fit();
        }

        viewport.SizeChanged += (_, _) => Fit();
        void ScaleChanged(object? sender, PropertyChangedEventArgs e) => Resize();
        Interface.PropertyChanged += ScaleChanged;
        window.Closed += (_, _) => Interface.PropertyChanged -= ScaleChanged;
        Resize();
    }
}
