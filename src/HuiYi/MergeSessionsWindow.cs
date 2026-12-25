using HuiYi.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace HuiYi.App;

/// User confirmation payload from MergeSessionsWindow.
public sealed record MergeSessionsResult(string Title, bool GenerateNotes, bool KeepSources);

/// Modal confirmation showing the source meetings and whether their recordings can be included.
public sealed class MergeSessionsWindow : Window
{
    private readonly TextBox titleBox;
    private readonly CheckBox generateNotesCheck;
    private MergeSessionsResult? result;

    /// Shows the merge preview over `owner`. Returns the chosen merged title and auto-notes option, or null when cancelled.
    public static MergeSessionsResult? Ask(Window owner, SessionMergePreview preview, bool hasAiKey = true)
    {
        var w = new MergeSessionsWindow(preview, hasAiKey) { Owner = owner?.IsVisible == true ? owner : null };
        if (w.Owner == null) w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.ShowDialog();
        return w.result;
    }

    internal MergeSessionsWindow(SessionMergePreview preview, bool hasAiKey)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        UiText.Set(this, "Title", () => L.T("合并会议记录"));

        var ink = DesktopTheme.Brush("Ink");
        var muted = DesktopTheme.Brush("Muted");

        var body = new StackPanel { Width = 492 };
        var missingAudio = preview.Sources.Any(src => !src.HasLocalAudio);
        var omitAudio = missingAudio || preview.AudioGapLimitExceeded;

        body.Children.Add(new TextBlock
        {
            Text = L.F("合并 {0} 场会议记录", preview.Sources.Count),
            FontSize = DesktopType.Heading,
            FontWeight = FontWeights.SemiBold,
            Foreground = ink,
        });

        body.Children.Add(new TextBlock
        {
            Text = L.F("将按时间顺序拼接为 1 场完整会议（共 {0} 句逐字稿）。", preview.TotalLines),
            FontSize = DesktopType.Detail,
            Foreground = muted,
            Margin = new Thickness(0, 4, 0, 12),
            TextWrapping = TextWrapping.Wrap,
        });

        // Chronological source list
        var listCard = new Border
        {
            Background = DesktopTheme.Brush("InputBack"),
            BorderBrush = DesktopTheme.Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 12),
        };
        var listStack = new StackPanel();
        for (var i = 0; i < preview.Sources.Count; i++)
        {
            var src = preview.Sources[i];
            var local = src.StartedAt.ToLocalTime();
            var row = new DockPanel { Margin = new Thickness(0, i == 0 ? 0 : 4, 0, 0) };
            var meta = new TextBlock
            {
                Text = $"{local:MM-dd HH:mm} · {L.F("{0} 句", src.LineCount)}",
                FontSize = DesktopType.Detail,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            if (!src.HasLocalAudio)
                UiText.Set(meta, "Text", () => $"{local:MM-dd HH:mm} · {L.F("{0} 句", src.LineCount)} · {L.T("无本地录音")}");
            DockPanel.SetDock(meta, Dock.Right);
            row.Children.Add(meta);
            row.Children.Add(new TextBlock
            {
                Text = $"{i + 1}. {src.Title}",
                FontSize = DesktopType.Detail,
                Foreground = ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            listStack.Children.Add(row);
        }
        var listScroll = new ScrollViewer
        {
            Content = listStack,
            MaxHeight = 140,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        listCard.Child = listScroll;
        body.Children.Add(listCard);

        // Merged title input
        body.Children.Add(new TextBlock
        {
            Text = L.T("合并后的会议标题"),
            FontSize = DesktopType.Detail,
            FontWeight = FontWeights.SemiBold,
            Foreground = muted,
            Margin = new Thickness(0, 0, 0, 6),
        });
        titleBox = new TextBox
        {
            Text = preview.SuggestedTitle,
            Style = (Style)Application.Current.FindResource("Field"),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 12),
        };
        body.Children.Add(titleBox);

        // Speaker anti-collision summary
        string spNote;
        if (preview.TotalSpeakers == 0)
            spNote = L.T("发言人处理：当前记录未包含多发言人标签。");
        else if (preview.MatchedSpeakerCount > 0)
            spNote = L.F("发言人对齐：共 {0} 位发言人，其中 {1} 位已按姓名或声纹自动合并；其余未匹配发言人将各自保留独立编号，防止串号。",
                preview.TotalSpeakers, preview.MatchedSpeakerCount);
        else
            spNote = L.F("发言人防串号：共 {0} 位发言人，不同片段中未命名的发言人将自动错开编号，合并后可在「发言人」面板中随时改名合并。",
                preview.TotalSpeakers);
        body.Children.Add(new TextBlock
        {
            Text = spNote,
            FontSize = DesktopType.Detail,
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });

        // Auto-generate notes option
        generateNotesCheck = new CheckBox
        {
            Content = hasAiKey
                ? L.T("合并后立即生成完整 AI 纪要")
                : L.T("合并后立即生成完整 AI 纪要（需先在设置中配置 AI 服务）"),
            IsChecked = hasAiKey,
            IsEnabled = hasAiKey,
            FontSize = DesktopType.Detail,
            Foreground = hasAiKey ? ink : muted,
            Margin = new Thickness(0, 0, 0, 12),
        };
        body.Children.Add(generateNotesCheck);

        var keepSources = UiText.Bind(new CheckBox
        {
            IsChecked = true, FontSize = DesktopType.Detail, Foreground = ink, Margin = new Thickness(0, 0, 0, 12),
        }, ("Content", () => L.T("合并后保留原会议和录音")));
        body.Children.Add(keepSources);

        // Explain the recording outcome and what happens to the original records.
        var warnBox = new Border
        {
            Background = DesktopTheme.Brush("WarningBack"),
            BorderBrush = DesktopTheme.Brush("WarningLine"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 16),
            Child = new TextBlock
            {
                Text = "",
                FontSize = DesktopType.Detail,
                Foreground = DesktopTheme.Brush("PaperWarning"),
                TextWrapping = TextWrapping.Wrap,
            },
        };
        void UpdateWarning() => UiText.Set((TextBlock)warnBox.Child, "Text", () => L.T(preview.AudioGapLimitExceeded
            ? "会议之间的空档累计超过 2 小时，新记录不含录音。"
            : missingAudio ? "有会议缺少本地录音，新记录不含录音。" : "将按真实时间拼接本地录音。")
            + " " + L.T(keepSources.IsChecked == true ? "合并成功后，原会议和录音仍保留。"
                : "合并成功后将删除原会议和录音，无法撤销。"));
        UpdateWarning();
        keepSources.Checked += (_, _) => UpdateWarning();
        keepSources.Unchecked += (_, _) => UpdateWarning();
        body.Children.Add(warnBox);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button
        {
            Content = L.T("取消"),
            Style = (Style)Application.Current.FindResource("Btn"),
            Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(0, 0, 8, 0),
        };
        cancelBtn.Click += (_, _) => Close();
        var confirmBtn = new Button
        {
            Content = omitAudio ? L.T("仍然合并（不带录音）") : L.T("确认合并"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(18, 6, 18, 6),
        };
        UiText.Set(confirmBtn, "Content", () => L.T(missingAudio ? "仍然合并（不带录音）" : "合并"));
        confirmBtn.Click += (_, _) =>
        {
            var title = string.IsNullOrWhiteSpace(titleBox.Text) ? preview.SuggestedTitle : titleBox.Text.Trim();
            result = new MergeSessionsResult(title, generateNotesCheck.IsChecked == true, keepSources.IsChecked == true);
            Close();
        };
        actions.Children.Add(cancelBtn);
        actions.Children.Add(confirmBtn);
        body.Children.Add(actions);

        var card = new Border
        {
            Background = DesktopTheme.Brush("Surface"),
            BorderBrush = DesktopTheme.Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(22, 20, 22, 18),
            Margin = new Thickness(16),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.14, Color = Colors.Black },
            Child = body,
        };
        card.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        var workArea = SystemParameters.WorkArea;
        var scale = Math.Min(ReadingScale.Interface.Factor, (workArea.Width - 24) / (body.Width + 78));
        card.LayoutTransform = new ScaleTransform(scale, scale);
        Content = new ScrollViewer { Content = card, MaxHeight = workArea.Height - 32, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };
        Loaded += (_, _) => { titleBox.Focus(); titleBox.SelectAll(); };
    }
}
