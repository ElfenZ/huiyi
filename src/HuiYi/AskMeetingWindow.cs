using HuiYi.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

/// Non-modal AI Q&A window for asking follow-up questions about a single meeting or all meetings in its group.
public sealed class AskMeetingWindow : Window
{
    private readonly AppModel model;
    private readonly string sessionId;
    private readonly string? groupId;
    private readonly string? groupName;
    private readonly List<QaTurn> history = [];

    private readonly StackPanel chatPanel = new() { Margin = new Thickness(0, 0, 4, 8) };
    private readonly ScrollViewer chatScroll;
    private readonly TextBox inputBox;
    private readonly Button sendBtn;
    private readonly TextBlock statusText;
    private readonly RadioButton? scopeSingle;
    private readonly RadioButton? scopeGroup;
    private bool groupScope;
    private bool busy;

    public string SessionId => sessionId;

    public AskMeetingWindow(AppModel model, string sessionId, bool startInGroup = false)
    {
        this.model = model;
        this.sessionId = sessionId;

        var session = model.Store.Snapshot(sessionId);
        groupId = session != null ? model.Store.GroupOf(sessionId) : null;
        groupName = groupId != null ? model.Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name : null;
        groupScope = startInGroup && !string.IsNullOrEmpty(groupId);

        Title = L.T("AI 追问");
        Width = 560;
        Height = 660;
        MinWidth = 420;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF6, 0xFA));
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 14) };

        // Top Header + Scope Toggle
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var titleRow = new DockPanel();
        var title = new TextBlock
        {
            Text = session?.DisplayTitle ?? L.T("AI 追问"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrEmpty(groupId) && !string.IsNullOrEmpty(groupName))
        {
            var groupCount = GroupSessions().Count;
            var segBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xEB, 0xF2)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var segStack = new StackPanel { Orientation = Orientation.Horizontal };
            scopeSingle = new RadioButton { Content = L.T("仅本场"), GroupName = "qaScope", Style = (Style)Application.Current.FindResource("Seg"), IsChecked = !groupScope };
            scopeGroup = new RadioButton { Content = L.F("同分组 ({0})", groupCount), GroupName = "qaScope", Style = (Style)Application.Current.FindResource("Seg"), IsChecked = groupScope };
            scopeSingle.Checked += (_, _) => { groupScope = false; };
            scopeGroup.Checked += (_, _) => { groupScope = true; };
            segStack.Children.Add(scopeSingle);
            segStack.Children.Add(scopeGroup);
            segBorder.Child = segStack;
            DockPanel.SetDock(segBorder, Dock.Right);
            titleRow.Children.Add(segBorder);
        }
        titleRow.Children.Add(title);
        header.Children.Add(titleRow);

        // Quick prompt chips
        var chips = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var qp in MeetingQa.QuickPrompts)
        {
            var captured = qp;
            var chip = new Button
            {
                Content = L.T(captured.LabelKey),
                Style = (Style)Application.Current.FindResource("Btn"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 12,
                Foreground = Theme.Primary,
                Background = Theme.PrimarySoft,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xD5, 0xDA, 0xFA)),
            };
            chip.Click += (_, _) => _ = SendAsync(L.T(captured.PromptKey));
            chips.Children.Add(chip);
        }
        header.Children.Add(chips);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Bottom Input Bar
        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        statusText = new TextBlock
        {
            Foreground = Theme.Grey,
            FontSize = 12,
            Margin = new Thickness(2, 0, 0, 6),
            Visibility = Visibility.Collapsed,
        };
        bottom.Children.Add(statusText);

        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        inputBox = new TextBox
        {
            Style = (Style)Application.Current.FindResource("Field"),
            Padding = new Thickness(10, 8, 10, 8),
            FontSize = 13.5,
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 96,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ToolTip = L.T("输入想追问的问题，按回车发送"),
        };
        inputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                _ = SendAsync(inputBox.Text);
            }
        };
        sendBtn = new Button
        {
            Content = L.T("发送"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(16, 8, 16, 8),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        sendBtn.Click += (_, _) => _ = SendAsync(inputBox.Text);

        Grid.SetColumn(inputBox, 0);
        Grid.SetColumn(sendBtn, 1);
        inputGrid.Children.Add(inputBox);
        inputGrid.Children.Add(sendBtn);
        bottom.Children.Add(inputGrid);

        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        // Chat Scroll Area
        AddWelcomeCard();
        chatScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = chatPanel,
        };
        root.Children.Add(chatScroll);

        Content = root;
        Loaded += (_, _) => inputBox.Focus();
    }

    private List<Session> GroupSessions()
    {
        if (string.IsNullOrEmpty(groupId)) return [];
        return model.Store.All
            .Where(s => !model.Store.IsArchived(s.Id) && model.Store.GroupOf(s.Id) == groupId)
            .Select(s => model.Store.Snapshot(s.Id) ?? s)
            .ToList();
    }

    private void AddWelcomeCard()
    {
        var card = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = new TextBlock
            {
                Text = model.Ai.HasKey
                    ? L.T("可以针对本场会议逐字稿和个人笔记追问细节、生成跟进邮件，或切换到「同分组」跨多场会议对比进展。")
                    : L.T("请先在「设置 › AI 服务」里配置一个大模型后，即可使用 AI 追问功能。"),
                Foreground = Theme.Grey,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        chatPanel.Children.Add(card);
    }

    private async Task SendAsync(string raw)
    {
        var q = (raw ?? "").Trim();
        if (busy || q.Length == 0) return;
        if (!model.Ai.HasKey)
        {
            statusText.Text = L.T("请先在「设置 › AI 服务」配置大模型。");
            statusText.Visibility = Visibility.Visible;
            return;
        }

        busy = true;
        sendBtn.IsEnabled = false;
        inputBox.Text = "";
        statusText.Text = L.T("AI 正在阅读会议内容并回答…");
        statusText.Visibility = Visibility.Visible;
        AppendUserBubble(q);

        try
        {
            string answer;
            if (groupScope && !string.IsNullOrEmpty(groupId))
            {
                var sessions = GroupSessions();
                if (sessions.Count == 0 && model.Store.Snapshot(sessionId) is { } single) sessions = [single];
                answer = await MeetingQa.AskGroupAsync(model.Ai, sessions, groupName ?? "", q, history, model.Settings.SpeakerDisplay);
            }
            else
            {
                var snap = model.Store.Snapshot(sessionId);
                if (snap == null)
                {
                    statusText.Text = L.T("会议不存在或已被删除");
                    return;
                }
                answer = await MeetingQa.AskSessionAsync(model.Ai, snap, q, history, model.Settings.SpeakerDisplay);
            }

            history.Add(new QaTurn(q, answer, DateTime.UtcNow));
            AppendAssistantCard(answer);
            statusText.Visibility = Visibility.Collapsed;
        }
        catch (AiException ex)
        {
            statusText.Text = ex.Failure switch
            {
                AiFailure.InvalidKey => L.T("AI 服务的 key 不可用，请到设置里检查。"),
                AiFailure.RateLimited => L.T("请求有点频繁，稍等几秒再试。"),
                _ => L.T("这次没连上 AI 服务，请稍后再试。"),
            };
            statusText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Log.Debug($"qa: failed ({ex.GetType().Name})");
            statusText.Text = L.T("回答失败，请稍后再试。");
            statusText.Visibility = Visibility.Visible;
        }
        finally
        {
            busy = false;
            sendBtn.IsEnabled = true;
            inputBox.Focus();
        }
    }

    private void AppendUserBubble(string text)
    {
        var bubble = new Border
        {
            Background = Theme.Primary,
            CornerRadius = new CornerRadius(12, 12, 3, 12),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(56, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock
            {
                Text = text,
                Foreground = Brushes.White,
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        chatPanel.Children.Add(bubble);
        chatScroll.ScrollToEnd();
    }

    private void AppendAssistantCard(string answer)
    {
        var box = new StackPanel();
        var body = new TextBox
        {
            Text = answer,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Theme.Ink,
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
        };
        var copyBtn = new Button
        {
            Content = L.T("复制"),
            Style = (Style)Application.Current.FindResource("GhostBtn"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 12,
        };
        copyBtn.Click += (_, _) =>
        {
            try { Clipboard.SetText(answer); copyBtn.Content = L.T("已复制"); } catch { }
        };
        box.Children.Add(body);
        box.Children.Add(copyBtn);

        var card = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12, 12, 12, 3),
            Padding = new Thickness(14, 12, 14, 8),
            Margin = new Thickness(0, 0, 28, 12),
            Child = box,
        };
        chatPanel.Children.Add(card);
        chatScroll.ScrollToEnd();
    }
}
