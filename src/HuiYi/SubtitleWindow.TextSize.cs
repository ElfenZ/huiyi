using System.Windows;

namespace HuiYi.App;

/// The subtitle size in the opacity popup: the same setting as 设置 › 字幕, applied at once.
public partial class SubtitleWindow
{
    private bool syncingFont = true;

    private void OpacityPopup_Opened(object? sender, EventArgs e) => SyncQuickFont();

    private void SyncQuickFont()
    {
        syncingFont = true;
        QuickFontSlider.Value = model.SubtitleSize;
        QuickFontValue.Text = $"{model.SubtitleSize:0}";
        syncingFont = false;
    }

    private void QuickFont_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!syncingFont) model.SetSubtitleSize(e.NewValue);
    }

    /// A larger size makes the bar taller; move it up when its bottom would leave the work area.
    private void KeepOnScreen(Rect area)
    {
        if (!IsVisible) return;
        UpdateLayout();
        Top = ClampTop(Top, ActualHeight, area);
    }

    internal static double ClampTop(double top, double height, Rect area) =>
        Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - height));
}
