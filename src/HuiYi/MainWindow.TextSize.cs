using System.Windows;

namespace HuiYi.App;

/// Quick access to the same Windows interface zoom as Settings.
public partial class MainWindow
{
    private bool syncingTextSize;

    private void TextSizeBtn_Click(object sender, RoutedEventArgs e)
    {
        var pct = Math.Round(AppSettings.ClampReadingScale(model.Settings.ReadingScale) * 100);
        syncingTextSize = true;
        QuickTextSizeSlider.Value = pct;
        QuickTextSizeValue.Text = $"{pct:0}%";
        syncingTextSize = false;
        TextSizePopup.IsOpen = !TextSizePopup.IsOpen;
    }

    private void QuickTextSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickTextSizeValue != null) QuickTextSizeValue.Text = $"{QuickTextSizeSlider.Value:0}%";
        // The slider reports a change while the window is still being built: only a hand on it counts.
        if (syncingTextSize || !IsLoaded) return;
        model.SetInterfaceScale(QuickTextSizeSlider.Value / 100.0);
    }
}
