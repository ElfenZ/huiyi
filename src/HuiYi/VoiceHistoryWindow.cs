using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

internal sealed class VoiceHistoryWindow : Window
{
    private readonly VoiceHistoryLearning learning;
    private readonly ModelStore models;
    private readonly StackPanel people = new();
    private readonly TextBlock summary = new() { FontSize = DesktopType.Label, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { FontSize = DesktopType.Detail, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly ProgressBar progress = new() { Height = 8, Visibility = Visibility.Collapsed, Margin = new(0, 10, 0, 0) };
    private readonly Button start, close;
    private readonly List<(string Name, CheckBox Box)> choices = [];
    private VoiceHistoryLearning.Preview? preview;
    private CancellationTokenSource? work;
    private bool running;
    internal event Action<VoiceHistoryProgress>? ProgressRendered;

    public VoiceHistoryWindow(VoiceHistoryLearning learning, ModelStore models, Window? owner = null)
    {
        (this.learning, this.models) = (learning, models);
        Owner = owner;
        Width = 580;
        Height = 450;
        MinWidth = 440;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        DesktopTheme.Attach(this);
        Background = DesktopTheme.Brush("Ground");
        Foreground = DesktopTheme.Brush("Ink");
        UiText.Set(this, nameof(Title), () => L.T("从历史会议学习声纹"));
        var root = new DockPanel { Margin = new Thickness(22) };
        var heading = UiText.Bind(new TextBlock { FontSize = DesktopType.Heading, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }, (nameof(TextBlock.Text), () => L.T("从历史会议学习声纹")));
        var header = new StackPanel { Children = { heading, summary } };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        start = UiText.Bind(new Button { Style = (Style)FindResource("PrimaryBtn"), IsEnabled = false },
            (nameof(ContentControl.Content), () => L.T("开始学习")));
        close = new Button { Style = (Style)FindResource("Btn"), Margin = new(0, 0, 8, 0) };
        SetCloseLabel();
        start.Click += async (_, _) => await Run();
        close.Click += (_, _) => Close();
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(progress, L.T("学习进度"));
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0), Children = { close, start } };
        var footer = new StackPanel { Children = { progress, status, buttons } };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new Border
        {
            Background = DesktopTheme.Brush("Surface"), BorderBrush = DesktopTheme.Brush("Line"),
            BorderThickness = new(1), CornerRadius = new(8), Margin = new(0, 14, 0, 0), Padding = new(12, 6, 12, 6),
            Child = new ScrollViewer { Content = people, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });
        var viewport = new Border { Child = root };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, root, minWidth: 425);
        Loaded += async (_, _) => { if (preview == null) await Refresh(); };
        Closing += (_, e) =>
        {
            if (!running) { work?.Cancel(); return; }
            e.Cancel = true;
            work?.Cancel();
            ShowStatus("正在停止学习…");
        };
    }

    private void SetCloseLabel() => UiText.Set(close, nameof(ContentControl.Content), () => L.T(running ? "停止学习" : "关闭"));
    private void ShowStatus(string key) => UiText.Set(status, nameof(TextBlock.Text), () => L.T(key));

    private async Task Refresh()
    {
        using var cancellation = new CancellationTokenSource();
        work = cancellation;
        start.IsEnabled = false;
        UiText.Set(summary, nameof(TextBlock.Text), () => L.T("正在扫描历史会议…"));
        try { RenderPreview(await Task.Run(() => learning.Scan(cancellation.Token), cancellation.Token)); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception) { ShowStatus("无法读取声纹学习记录，请检查数据目录后重试。"); }
        finally { work = null; }
    }

    internal void RenderPreview(VoiceHistoryLearning.Preview value)
    {
        preview = value;
        people.Children.Clear();
        choices.Clear();
        var settings = value.People;
        UiText.Set(summary, nameof(TextBlock.Text), () => L.F("将新增 {0} 人、更新 {1} 人 · 涉及 {2} 场会议", settings.Count(p => !p.Known),
            settings.Count(p => p.Known), value.Meetings) + Environment.NewLine + L.F("{0} 场无音频或无命名，已跳过。", value.SkippedMeetings));
        foreach (var person in settings)
        {
            var box = new CheckBox
            {
                IsChecked = true, FontSize = DesktopType.Label, Margin = new(2, 6, 2, 6), VerticalContentAlignment = VerticalAlignment.Center,
                Content = UiText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap }, (nameof(TextBlock.Text),
                    () => L.F("{0} · {1} 场 · {2} 秒", person.Name, person.Meetings, Math.Round(person.Seconds)) + " · " +
                        L.T(person.NeedsAudio ? "需要从录音提取" : "已有声纹向量"))),
            };
            box.Checked += (_, _) => UpdateStart();
            box.Unchecked += (_, _) => UpdateStart();
            choices.Add((person.Name, box));
            people.Children.Add(box);
        }
        if (settings.Count == 0) people.Children.Add(UiText.Bind(new TextBlock { FontSize = DesktopType.Label, Margin = new(2, 6, 2, 6), TextWrapping = TextWrapping.Wrap },
            (nameof(TextBlock.Text), () => L.T("没有待学习的声纹。"))));
        UpdateStart();
    }

    private void UpdateStart() => start.IsEnabled = !running && choices.Any(p => p.Box.IsChecked == true);

    private void RenderProgress(VoiceHistoryProgress p)
    {
        progress.Visibility = Visibility.Visible;
        progress.Maximum = Math.Max(1, p.Total);
        progress.Value = p.Done;
        UiText.Set(status, nameof(TextBlock.Text), () => L.F("已处理 {0}/{1} 场 · 已学习 {2} 条声纹 · 跳过 {3} 条", p.Done, p.Total, p.Enrolled, p.Skipped));
        if (System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(status) is { } peer)
            peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        ProgressRendered?.Invoke(p);
    }

    private async Task Run()
    {
        var plan = preview;
        var selected = choices.Where(p => p.Box.IsChecked == true).Select(p => p.Name).ToArray();
        if (running || plan == null || selected.Length == 0) return;
        using var cancellation = new CancellationTokenSource();
        work = cancellation;
        running = true;
        people.IsEnabled = false;
        UpdateStart();
        SetCloseLabel();
        Voiceprints? prints = null;
        try
        {
            if (plan.NeedsAudio(selected) && !await Task.Run(() => models.IsSpeakerReady, cancellation.Token))
            {
                ShowStatus("缺少声纹模型。请先在设置中安装模型，再学习录音。已有向量的发言人仍可单独学习。");
                return;
            }
            var reporter = new Progress<VoiceHistoryProgress>(p => { if (running && !cancellation.IsCancellationRequested) RenderProgress(p); });
            var result = await learning.Run(plan, selected, path => new WindowsAudioArchive.VoiceClipReader(path),
                audio => (prints ??= new Voiceprints(models, threads: 2)).Embed(audio), reporter, cancellation.Token);
            RenderProgress(result);
            await Refresh();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ShowStatus("已停止。下次学习将跳过已完成的声纹。");
            await Refresh();
        }
        catch (Exception) { ShowStatus("声纹学习失败。已完成的声纹会保留，请检查数据目录或模型后重试。"); }
        finally
        {
            prints?.Dispose();
            running = false;
            work = null;
            people.IsEnabled = true;
            SetCloseLabel();
            UpdateStart();
        }
    }
}
