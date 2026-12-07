using HuiYi.Localization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace HuiYi.App;

/// 悬浮字幕: the translation of what is being said, large, with the original under it and the
/// speaker above. Never takes focus; drag it anywhere. Clears after a quiet spell.
public partial class SubtitleWindow : Window
{
    private readonly AppModel model;
    private readonly DispatcherTimer quiet = new() { Interval = TimeSpan.FromSeconds(6) };
    private bool placed;
    private bool syncingOpacity = true;

    public SubtitleWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        ApplyOpacity();
        SourceInitialized += (_, _) =>
        {
            Native.MakeNonActivating(this);
            ApplyCapturable();
            ApplyOpacity();
        };
        Bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        quiet.Tick += (_, _) =>
        {
            quiet.Stop();
            Idle();
        };
        model.StateChanged += RenderMic;
        RenderMic();
        Idle();
    }

    /// The microphone button, as on the panel: a crossed-out mic in red while it is closed.
    private void RenderMic()
    {
        var on = model.Settings.ListenMic;
        MicIcon.Text = on ? "" : "";
        MicBtn.Foreground = on ? Theme.NightMuted : MicOffBrush;
        UiText.Set(MicBtn, "ToolTip", () => on
            ? L.T("麦克风开着：点一下闭麦，只听电脑里的声音")
            : L.T("麦克风已关闭：点一下开启，同时收听你和会议室里的声音"));
    }

    private static readonly System.Windows.Media.Brush MicOffBrush = MakeFrozen(0xFF, 0x6B, 0x78);

    private static System.Windows.Media.Brush MakeFrozen(byte r, byte g, byte b)
    {
        var x = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }

    private void Mic_Click(object sender, RoutedEventArgs e) => model.SetMic(!model.Settings.ListenMic);

    private void Panel_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).SetDisplay(DisplayMode.Notes);

    private void Idle()
    {
        UiText.Set(WhoText, "Text", () => L.T("收听中 · 有人说话时字幕会出现在这里"));
        Bar.BorderBrush = Theme.Primary;
        TranslationText.Text = "";
        SourceText.Text = "";
        Fit();
    }

    /// Two lines for each stream, at the chosen size; the translation's only while translating.
    private void Fit()
    {
        var size = model.Settings.SubtitleFontSize;
        TranslationText.FontSize = size;
        TranslationText.LineHeight = Math.Round(size * 1.4);
        TranslationBox.Height = TranslationText.LineHeight * 2;
        TranslationBox.Visibility = model.Settings.TranslationOn ? Visibility.Visible : Visibility.Collapsed;
        // The original grows with the translation (15 at the default 26), so a big translation never sits over a tiny line.
        var source = Math.Max(15, Math.Round(size * 15 / 26));
        SourceText.FontSize = source;
        SourceText.LineHeight = Math.Round(source * 1.4);
        // With no translation the original is all there is: give it a third line.
        SourceBox.Height = SourceText.LineHeight * (model.Settings.TranslationOn ? 2 : 3);
    }

    public void ApplyCapturable()
    {
        Native.SetCapturable(this, !model.Settings.HideFromCaptures);
        Shared.Visibility = model.Settings.HideFromCaptures ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ApplyOpacity()
    {
        var value = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        Opacity = value;
        var pct = Math.Round(value * 100);
        syncingOpacity = true;
        if (QuickOpacitySlider != null) QuickOpacitySlider.Value = pct;
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{pct:0}%";
        syncingOpacity = false;
    }

    private void OpacityBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyOpacity();
        OpacityPopup.IsOpen = !OpacityPopup.IsOpen;
    }

    private void QuickOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{QuickOpacitySlider.Value:0}%";
        if (syncingOpacity) return;
        model.Settings.OverlayOpacity = AppSettings.ClampOpacity(QuickOpacitySlider.Value / 100.0);
        model.SaveSettings();
        ((App)Application.Current).ApplyOverlayOpacity();
    }

    public void ShowNoFocus()
    {
        if (!placed)
        {
            var area = SystemParameters.WorkArea;
            Width = Math.Min(1000, area.Width * 0.66);
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Bottom - 200;
            placed = true;
        }
        ApplyOpacity();
        Fit();
        Show();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(KeepOnScreen));
    }

    public void Show(MeetingController.Subtitle s)
    {
        if (!IsVisible) return;
        if (s.Source.Length == 0 && s.Translation.Length == 0)
        {
            Idle();
            return;
        }
        var (_, number) = model.SpeakerOf(s.LineId);
        UiText.Set(WhoText, "Text", () => s.Live
            ? L.F("{0} · 正在说", model.SpeakerOf(s.LineId).Who) : model.SpeakerOf(s.LineId).Who);
        Bar.BorderBrush = number is { } n ? Theme.Speaker(n) : Theme.Primary;
        Fit();
        // The boxes show the end of each stream; what is far out of sight needn't be laid out.
        TranslationText.Text = model.Settings.TranslationOn ? Tail(s.Translation, 400) : "";
        SourceText.Text = Tail(s.Source, 400);
        // The original sits right under the translation while it fits, and shows its end once it doesn't.
        SourceText.VerticalAlignment = VerticalAlignment.Top;
        SourceBox.UpdateLayout();
        if (SourceText.ActualHeight > SourceBox.Height + 1) SourceText.VerticalAlignment = VerticalAlignment.Bottom;
        quiet.Stop();
        if (!s.Live) quiet.Start();
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : s[^max..];

    private async void Stop_Click(object sender, RoutedEventArgs e) => await ((App)Application.Current).ToggleListening();
}
