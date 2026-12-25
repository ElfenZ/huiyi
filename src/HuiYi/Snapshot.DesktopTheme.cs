using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;

namespace HuiYi.App;

public static partial class Snapshot
{
    // Runs only in the snapshot process, with generated sessions and a fresh settings folder.
    internal static void VerifyDesktopTheme(AppModel model, string folder)
    {
        Directory.CreateDirectory(folder);
        var steps = new List<string>();
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            steps.Add(description);
        }

        model.Settings.UiLanguage = "zh-CN";
        L.SetLanguage("zh-CN");
        var session = model.Store.All.First(s => s.Lines.Count > 0);
        if (session.Notes == null) model.Store.SetNotes(session.Id, Sample());
        Check(model.Settings.DesktopTheme == DesktopThemeMode.System, "Fresh settings follow Windows");
        DesktopTheme.Apply(DesktopThemeMode.System, windowsDark: false);
        model.Settings.TranslationOn = true;
        model.Settings.HideFromCaptures = true;
        model.SetInterfaceScale(1.1);
        model.SetLivePanelReadingScale(1.3);
        model.SetSubtitleSize(30);
        var main = new MainWindow(model);
        var settings = new SettingsWindow(model);
        var panel = new NotesWindow(model);
        var subs = new SubtitleWindow(model) { Width = 780 };
        Prepare(main);
        Prepare(settings);
        Prepare(panel);
        Prepare(subs);
        panel.Preview(session.Id, notesTab: true);
        var subtitle = new MeetingController.Subtitle("超时的问题定位到了，是网关的配置不对。",
            "We found the timeout: the gateway was misconfigured.", true);
        subs.Show(subtitle);
        settings.Pages.SelectedItem = settings.GeneralPage;
        var noteTree = main.NotesHost.Content;
        Check(noteTree != null, "Main notes contain a rendered document");
        Check(subs.Opacity == 1 && panel.Opacity == 1, "Initial 100% opacity on both overlays");

        void CapturePopup(Popup popup, string name)
        {
            // The popup's own themed subtree, without opening a desktop HWND that Windows may reposition.
            var content = (FrameworkElement)popup.Child;
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            SaveElement(content, folder, name, settings.Background);
        }

        void Capture(string stage)
        {
            main.ShowTab(notes: true);
            Save(main, folder, stage + "-records-notes", keepOpen: true);
            main.ShowTab(notes: false);
            Save(main, folder, stage + "-records-transcript", keepOpen: true);
            SaveExportMenu(main, folder, stage + "-records-menu");
            panel.TabNotes.IsChecked = true;
            Save(panel, folder, stage + "-panel-notes", keepOpen: true);
            panel.TabLines.IsChecked = true;
            Save(panel, folder, stage + "-panel-transcript", keepOpen: true);
            Save(subs, folder, stage + "-subtitle-bilingual", keepOpen: true);
            CapturePause(stage);
            CapturePopup(panel.OpacityPopup, stage + "-panel-quick");
            CapturePopup(subs.OpacityPopup, stage + "-subtitle-quick");
            Save(settings, folder, stage + "-settings-general", keepOpen: true);
        }

        Color Background(Window w) => ((SolidColorBrush)w.Background).Color;
        Color ColorOf(Brush b) => ((SolidColorBrush)b).Color;
        void CapturePause(string stage)
        {
            foreach (var paused in new[] { false, true })
            {
                panel.ShowPauseState(paused);
                subs.ShowPauseState(paused);
                var action = paused ? "resume" : "pause";
                Save(panel, folder, $"{stage}-panel-{action}", keepOpen: true);
                Save(subs, folder, $"{stage}-subtitle-{action}", keepOpen: true);
                var panelText = ColorOf(panel.PauseBtn.Foreground);
                var subtitleText = ColorOf(subs.PauseBtn.Foreground);
                Check(Contrast(panelText, ColorOf(panel.PauseBtn.Background)) >= 4.5
                    && Contrast(subtitleText, ColorOf(subs.Bar.Background)) >= 4.5
                    && Contrast(ColorOf(panel.StateText.Foreground), ColorOf(panel.OnAirPill.Background)) >= 4.5
                    && (!paused || Contrast(ColorOf(subs.WhoText.Foreground), ColorOf(subs.WhoBadge.Background)) >= 4.5),
                    $"{stage}: {action} controls and status have readable text contrast");
            }
            panel.ShowPauseState(false);
            panel.PauseBtn.Visibility = Visibility.Collapsed;
            subs.ShowPauseState(false);
            subs.Show(subtitle);
        }

        void CheckContrast(string stage)
        {
            var pairs = new[] { ("Ink", "Ground"), ("Ink", "Surface"), ("Muted", "Surface"), ("Muted", "Hover"),
                ("Primary", "PrimarySoft"), ("NightMuted", "Night"), ("NightMuted", "OverlayPopup"), ("NightText", "SubtitleBack"),
                ("OverlaySelectedText", "OverlaySelected"), ("PaperWarning", "WarningBack"), ("PaperSuccess", "Surface") };
            var ratios = pairs.Select(p => Contrast(ColorOf(DesktopTheme.Brush(p.Item1)), ColorOf(DesktopTheme.Brush(p.Item2))))
                .Append(Contrast(Colors.White, ColorOf(DesktopTheme.Brush("PrimaryFill"))))
                .Concat(Enumerable.Range(1, 6).Select(n => Contrast(ColorOf(DesktopTheme.Speaker(n)), ColorOf(DesktopTheme.Brush("PrimarySoft")))));
            var minimum = ratios.Min();
            Check(minimum >= 4.5, $"{stage}: representative solid text/background pairs at least {minimum:F2}:1");
        }

        var day = Background(main);
        var dayPanel = ColorOf(((Border)panel.Content).Background);
        var daySubtitle = ColorOf(subs.Bar.Background);
        CheckContrast("Light");
        var summaryText = SelectableText.Descendants(main.NotesHost).First(box =>
            new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text.Contains("支付接口"));
        var highlightedRange = summaryText.Highlight("支付接口").Single();
        Check(highlightedRange.Text == "支付接口", "Search highlights exactly the requested text");
        Save(main, folder, "05-day-search-highlight", keepOpen: true);
        Capture("01-day-110");
        settings.ThemeBox.SelectedIndex = 2;
        Check(model.Settings.DesktopTheme == DesktopThemeMode.Dark && AppSettings.Load().DesktopTheme == DesktopThemeMode.Dark,
            "Settings selection applies and persists explicit Dark");
        Check(Background(main) != day && Background(settings) != day && ColorOf(((Border)panel.Content).Background) != dayPanel
              && ColorOf(subs.Bar.Background) != daySubtitle, "Four already-open windows refresh their actual WPF backgrounds");
        Check(ReferenceEquals(noteTree, main.NotesHost.Content), "Theme switch preserves the displayed note tree");
        Check(subs.Opacity == 1 && panel.Opacity == 1 && AppSettings.Load().OverlayOpacity == 1, "Theme switch preserves 100% opacity");
        var night = Background(main);
        DesktopTheme.Apply(DesktopThemeMode.Dark, windowsDark: false);
        Check(Background(main) == night, "Explicit Dark ignores simulated Windows light");
        main.ShowTab(notes: true);
        var coloredSpan = summaryText.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<Span>()
            .Single(span => new TextRange(span.ContentStart, span.ContentEnd).Text == "支付接口");
        Check(coloredSpan.Inlines.FirstInline.Foreground == DesktopTheme.Brush("SearchHitText")
            && Contrast(ColorOf(coloredSpan.Inlines.FirstInline.Foreground), ColorOf(coloredSpan.Background)) >= 4.5,
            "An existing search highlight keeps a readable foreground and background after theme change");
        Save(main, folder, "05-night-search-highlight", keepOpen: true);
        summaryText.Highlight("");
        var originalBack = new SolidColorBrush(Colors.Transparent);
        var styled = new SelectableText { Foreground = DesktopTheme.Brush("Ink") };
        DesktopTheme.Attach(styled);
        var styledRun = new Run("合成词") { FontWeight = FontWeights.Bold, Foreground = DesktopTheme.Brush("Primary"), Background = originalBack,
            TextDecorations = TextDecorations.Underline, ToolTip = "样式样本" };
        var styledPara = new Paragraph();
        styledPara.Inlines.Add(new Run("跨"));
        styledPara.Inlines.Add(styledRun);
        styledPara.Inlines.Add(new Run("词尾词，合成词。"));
        styled.Document.Blocks.Add(styledPara);
        Check(styled.Highlight("跨合成").Single().Text == "跨合成", "Search spans adjacent runs with different styles");
        styled.Highlight("");
        var repeated = styled.Highlight("词").Select(hit => hit.Text).ToArray();
        Check(repeated.SequenceEqual(new[] { "词", "词", "词", "词" }), $"Repeated matches, including adjacent run boundaries, keep correct offsets: {string.Join(" | ", repeated)}");
        styled.Highlight("");
        var restored = styledPara.Inlines.OfType<Run>().Where(run => run.FontWeight == FontWeights.Bold).ToArray();
        Check(string.Concat(restored.Select(run => run.Text)) == "合成词" && restored.All(run =>
            run.Foreground == DesktopTheme.Brush("Primary") && run.Background == originalBack && run.TextDecorations.Count > 0
                && Equals(run.ToolTip, "样式样本")), "Clearing search restores original colours, emphasis, underline and tooltip");
        CheckContrast("Dark");
        Check(panel.Topmost && !panel.ShowActivated && subs.Topmost && !subs.ShowActivated
            && panel.Shared.Visibility == Visibility.Visible && subs.Shared.Visibility == Visibility.Visible,
            "Theme switch leaves overlay topmost, non-activation settings and capture protection badges intact");
        Capture("02-night-110");
        settings.ThemeBox.SelectedIndex = 1;
        DesktopTheme.Apply(DesktopThemeMode.Light, windowsDark: true);
        Check(Background(main) == day, "Explicit Light ignores simulated Windows dark");
        settings.ThemeBox.SelectedIndex = 0;
        DesktopTheme.Apply(DesktopThemeMode.System, windowsDark: true);
        Check(Background(main) == night, "Follow Windows applies simulated dark app theme");
        DesktopTheme.Apply(DesktopThemeMode.System, windowsDark: false);
        Check(Background(main) == day, "Follow Windows applies simulated light app theme to open views");

        var source = subs.SourceText.Text;
        var translation = subs.TranslationText.Text;
        Check(subs.TranslationText.FontSize == 30 && subs.SourceText.FontSize < 30, "Bilingual translation is 30 DIP with smaller original");
        model.SetTranslation(false);
        Check(subs.SourceText.FontSize == 30 && subs.SourceText.Text == source && subs.TranslationBox.Visibility == Visibility.Collapsed,
            "Turning off translation immediately shows the same original at 30 DIP");
        Save(subs, folder, "03-day-single-30dip", keepOpen: true);
        settings.FontSlider.Value = 44;
        Check(subs.SourceText.FontSize == 44 && subs.SourceText.Text == source && subs.QuickFontSlider.Value == 44 && subs.QuickFontValue.Text == "44",
            "Settings slider updates the on-screen original and quick value without a new subtitle");
        subs.QuickFontSlider.Value = 30;
        Check(subs.SourceText.FontSize == 30 && subs.SourceText.Text == source && settings.FontSlider.Value == 30 && settings.FontValue.Text == "30",
            "Quick slider updates the on-screen original and settings value without a new subtitle");
        model.SetTranslation(true);
        Check(subs.SourceText.FontSize < 30 && subs.TranslationText.Text == translation && subs.SourceText.Text == source,
            "Turning translation back on restores the cached translation and secondary size");
        Check(ReadingScale.Instance.Factor == 1.3, "Subtitle and interface settings do not change the panel reading scale");

        var nextSession = model.Store.All.First(s => s.Id != session.Id);
        subs.BeginSubtitleSession(session.Id);
        var oldFrame = new MeetingController.Subtitle("旧会议", "", true) { SessionId = session.Id };
        subs.Show(oldFrame);
        subs.BeginSubtitleSession(nextSession.Id);
        subs.Show(new MeetingController.Subtitle("新会议", "", true) { SessionId = nextSession.Id });
        subs.Show(oldFrame);
        var oldClear = new MeetingController.Subtitle("", "", false) { SessionId = session.Id, Ended = true };
        subs.Show(oldClear);
        Check(subs.SourceText.Text == "新会议", "Late previous-session text and clear frames cannot replace the new subtitle");
        subs.Show(oldClear with { SessionId = nextSession.Id });
        Check(subs.SourceText.Text.Length == 0, "The active subtitle's own end frame still clears it");
        var upperArea = new Rect(20, -460, 640, 400);
        var lowerArea = new Rect(-80, 780, 740, 220);
        Check(SubtitleWindow.ClampTop(-120, 250, upperArea) == -310
            && SubtitleWindow.ClampTop(920, 190, lowerArea) == 810,
            "Growing subtitles clamp within simulated upper and lower monitors, not the primary monitor");
        var body = SubtitleWindow.BodyHeights(lowerArea, true, 101, 59);
        Check(body.Translation + body.Source <= lowerArea.Height - 70 && body.Translation < 202,
            "Subtitle height uses the supplied monitor's work area and reserves room for the header");

        // Reopen after loading from disk, with opacity and theme coming from the isolated saved settings.
        settings.OpacitySlider.Value = 60;
        panel.ApplyOpacity();
        subs.ApplyOpacity();
        settings.ThemeBox.SelectedIndex = 2;
        Check(subs.Opacity == .6 && panel.Opacity == .6 && AppSettings.Load().OverlayOpacity == .6, "Changing theme preserves live and saved 60% opacity");
        main.Close(); settings.Close(); panel.Close(); subs.Close();
        var reloaded = new AppModel(preview: true);
        DesktopTheme.Apply(reloaded.Settings.DesktopTheme, windowsDark: false);
        reloaded.SetInterfaceScale(2);
        var coldMain = new MainWindow(reloaded);
        coldMain.Width = coldMain.MinWidth;
        var coldSettings = new SettingsWindow(reloaded);
        coldSettings.Width = coldSettings.MinWidth;
        var coldPanel = new NotesWindow(reloaded) { Width = 320 };
        var coldSubs = new SubtitleWindow(reloaded) { Width = 530 };
        Check(Background(coldMain) == night && coldSettings.ThemeBox.SelectedIndex == 2 && coldPanel.Opacity == .6 && coldSubs.Opacity == .6
            && coldPanel.QuickOpacitySlider.Value == 60 && coldSubs.QuickOpacitySlider.Value == 60 && coldSubs.QuickFontSlider.Value == 30,
            "Reloaded settings initialize Dark, both 60% overlays and 30 DIP subtitles");
        Prepare(coldPanel);
        coldPanel.Preview(session.Id, notesTab: false);
        Save(coldMain, folder, "04-night-200-narrow-records");
        coldSettings.Pages.SelectedItem = coldSettings.GeneralPage;
        Save(coldSettings, folder, "04-night-200-narrow-settings");
        Save(coldPanel, folder, "04-night-60-narrow-panel", showWindowOpacity: true);
        Prepare(coldSubs);
        reloaded.SetTranslation(false);
        coldSubs.QuickFontSlider.Value = 72;
        coldSubs.Show(new MeetingController.Subtitle("这是一段合成的长字幕，用来检查在屏幕空间有限、字号很大时原文依然换行，不溢出到边框外。最后一句仍可阅读。", "", true));
        Save(coldSubs, folder, "04-night-60-narrow-subtitle", keepOpen: true, showWindowOpacity: true);
        Check(coldSubs.SourceText.FontSize == 72 && coldSubs.SourceBox.ScrollableHeight > 0 && coldSubs.SourceBox.VerticalOffset == coldSubs.SourceBox.ScrollableHeight
            && coldSubs.ActualHeight <= SystemParameters.WorkArea.Height, "Narrow 72 DIP subtitle wraps, scrolls to its tail, and fits in the work area");
        coldSubs.Close();
        reloaded.Sync.Dispose();
        File.WriteAllLines(Path.Combine(folder, "checks.txt"), steps);
    }

    private static double Contrast(Color first, Color second)
    {
        static double Linear(double s) => s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        static double Luminance(Color c) => 0.2126 * Linear(c.R / 255.0) + 0.7152 * Linear(c.G / 255.0) + 0.0722 * Linear(c.B / 255.0);
        var a = Luminance(first) + 0.05;
        var b = Luminance(second) + 0.05;
        return Math.Max(a, b) / Math.Min(a, b);
    }
}
