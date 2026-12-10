using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

internal sealed class MeetingVoiceWindow : Window
{
    private readonly VoiceHistoryLearning learning;
    private readonly ModelStore models;
    private readonly string id;
    private readonly TextBlock summary = new() { FontSize = DesktopType.Label, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { FontSize = DesktopType.Detail, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly StackPanel body = new();
    private readonly ProgressBar progress = new() { Height = 8, Visibility = Visibility.Collapsed, Margin = new(0, 10, 0, 0) };
    private readonly Button action, close;
    private readonly List<(VoiceHistoryLearning.Suggestion Suggestion, CheckBox Box)> choices = [];
    private VoiceHistoryLearning.MeetingPreview? preview;
    private CancellationTokenSource? work;
    private bool ready, finished;

    public MeetingVoiceWindow(VoiceHistoryLearning learning, ModelStore models, string id, Window? owner = null)
    {
        (this.learning, this.models, this.id) = (learning, models, id);
        Owner = owner;
        Width = 560;
        MinWidth = 410;
        Height = 370;
        MinHeight = 310;
        ShowInTaskbar = false;
        WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        DesktopTheme.Attach(this);
        Background = DesktopTheme.Brush("Ground");
        Foreground = DesktopTheme.Brush("Ink");
        UiText.Set(this, nameof(Title), () => L.T("本场声纹"));
        var root = new DockPanel { Margin = new(20) };
        var title = UiText.Bind(new TextBlock { FontSize = DesktopType.Heading, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 8) },
            (nameof(TextBlock.Text), () => L.T("本场声纹")));
        DockPanel.SetDock(title, Dock.Top);
        root.Children.Add(title);
        close = new Button { Style = (Style)FindResource("Btn"), Margin = new(0, 0, 8, 0), IsCancel = true };
        action = new Button { Style = (Style)FindResource("PrimaryBtn"), IsEnabled = false };
        Labels();
        action.Click += async (_, _) =>
        {
            if (finished) Apply();
            else await Run();
        };
        close.Click += (_, _) => { if (work == null) Close(); else work.Cancel(); };
        Closing += (_, e) => { if (work != null) { e.Cancel = true; work.Cancel(); } };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0), Children = { close, action } };
        var footer = new StackPanel { Children = { progress, status, buttons } };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(progress, L.T("学习进度"));
        body.Children.Add(summary);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var viewport = new Border { Child = root };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, root, minWidth: 395);
        Loaded += async (_, _) => await Scan();
    }

    private void Labels()
    {
        UiText.Set(action, nameof(ContentControl.Content), () => L.T(finished ? "采用所选姓名" : "开始学习和比对"));
        UiText.Set(close, nameof(ContentControl.Content), () => L.T(work != null ? "取消" : "关闭"));
    }

    private void Status(Func<string> text)
    {
        UiText.Set(status, nameof(TextBlock.Text), text);
        if (System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(status) is { } peer)
            peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
    }

    private async Task Scan()
    {
        Status(() => L.T("正在检查本场声纹…"));
        using var cancellation = new CancellationTokenSource();
        work = cancellation;
        Labels();
        try
        {
            var value = await Task.Run(() => learning.ScanMeeting(id), cancellation.Token);
            ready = value.NeedsAudio == 0 || models.IsSpeakerReady;
            cancellation.Token.ThrowIfCancellationRequested();
            preview = value;
            var learn = value.Learn - (ready ? 0 : value.LearnFromAudio);
            var recognize = value.Recognize - (ready ? 0 : value.RecognizeFromAudio);
            var skip = value.NoRecording + value.ShortSpeech + (ready ? 0 : value.NeedsAudio);
            UiText.Set(summary, nameof(TextBlock.Text), () => L.F("将学习 {0} 人 · 可比对 {1} 位未命名发言人 · 跳过 {2} 人", learn, recognize, skip)
                + (value.NoRecording > 0 ? Environment.NewLine + L.F("{0} 人没有声纹向量，也没有本机录音。", value.NoRecording) : "")
                + (value.ShortSpeech > 0 ? Environment.NewLine + L.F("{0} 人没有足够长的语音片段。", value.ShortSpeech) : ""));
            action.IsEnabled = learn + recognize > 0;
            Status(() => !ready ? L.T("缺少声纹模型。请在设置中安装；现在只能使用已有向量。") : "");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status(() => L.T("已取消，未写入声纹或姓名。")); }
        catch (Exception) { Status(() => L.T("无法处理本场声纹，请检查会议、录音或数据目录。")); }
        finally { work = null; Labels(); }
    }

    private async Task Run()
    {
        if (work != null || preview == null) return;
        using var cancellation = new CancellationTokenSource();
        work = cancellation;
        action.IsEnabled = false;
        Labels();
        if (ready) Status(() => "");
        progress.Visibility = Visibility.Visible;
        progress.IsIndeterminate = true;
        Voiceprints? prints = null;
        try
        {
            var reporter = new Progress<(int Done, int Total)>(p =>
            {
                if (work != cancellation || cancellation.IsCancellationRequested) return;
                progress.IsIndeterminate = false;
                progress.Maximum = Math.Max(1, p.Total);
                progress.Value = p.Done;
                Status(() => L.F("已处理 {0}/{1} 位发言人", p.Done, p.Total));
            });
            var result = await learning.RunMeeting(preview, ready && preview.NeedsAudio > 0, path => new WindowsAudioArchive.VoiceClipReader(path),
                audio => (prints ??= new Voiceprints(models, threads: 2)).Embed(audio), reporter, cancellation.Token);
            finished = true;
            RenderResult(result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Status(() => L.T("已取消，未写入声纹或姓名。"));
            action.IsEnabled = true;
        }
        catch (Exception)
        {
            Status(() => L.T("无法处理本场声纹，请检查会议、录音或数据目录。"));
            action.IsEnabled = true;
        }
        finally { prints?.Dispose(); work = null; progress.Visibility = Visibility.Collapsed; Labels(); }
    }

    private void RenderResult(VoiceHistoryLearning.MeetingResult result)
    {
        UiText.Set(summary, nameof(TextBlock.Text), () => L.F("已学习 {0} 人 · 跳过 {1} 人", result.Learned, result.Skipped)
            + Environment.NewLine + L.T(result.Suggestions.Count == 0 ? "没有达到匹配阈值的姓名建议。" : "只采用你确认的姓名；不勾选即可忽略。"));
        foreach (var suggestion in result.Suggestions)
        {
            var label = UiText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Label },
                (nameof(TextBlock.Text), () => L.F("发言人 {0}：可能是 {1}（达到匹配阈值）", suggestion.Number, suggestion.Name)));
            var box = new CheckBox { Content = label, Margin = new(2, 12, 2, 0) };
            box.Checked += (_, _) => UpdateSelection();
            box.Unchecked += (_, _) => UpdateSelection();
            choices.Add((suggestion, box));
            body.Children.Add(box);
        }
        Status(() => !ready ? L.T("缺少声纹模型。请在设置中安装；现在只能使用已有向量。") : "");
        UpdateSelection();
    }

    private void UpdateSelection() => action.IsEnabled = choices.Any(v => v.Box.IsChecked == true);

    private void Apply()
    {
        var selected = choices.Where(v => v.Box.IsChecked == true).Select(v => v.Suggestion).ToArray();
        if (preview == null || selected.Length == 0) return;
        var count = learning.ApplySuggestions(preview, selected);
        foreach (var (_, box) in choices) box.IsEnabled = false;
        action.IsEnabled = false;
        Status(() => L.F("已采用 {0}/{1} 个姓名。", count, selected.Length));
    }
}
