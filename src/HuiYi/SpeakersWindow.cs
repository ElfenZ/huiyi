using HuiYi.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HuiYi.App;

/// A bounded, searchable editor keeps large meetings out of the records window's header.
public sealed class SpeakersWindow : Window
{
    public string SessionId { get; }
    private readonly TextBox search;
    private readonly StackPanel list = new();
    private sealed class SpeakerRow(int voice, Grid view, TextBox name, TextBlock label, TextBlock badge, Button remember)
    {
        public int Voice = voice;
        public int Number;
        public Grid View = view;
        public TextBox Name = name;
        public TextBlock Label = label;
        public TextBlock Badge = badge;
        public Button Remember = remember;
        public string Saved = name.Text;
    }
    private readonly Dictionary<int, SpeakerRow> rows = [];
    private readonly AppModel model;
    private readonly TextBlock count;
    private readonly Button libraryBtn;
    private bool closed;
    private readonly TextBlock empty;

    public SpeakersWindow(AppModel model, string sessionId)
    {
        SessionId = sessionId;
        this.model = model;
        // As tall as its people (two voices shouldn't sit over an empty page), scrolling past 70 % of the screen.
        Width = 600;
        SizeToContent = SizeToContent.Height;
        MinWidth = 460;
        MinHeight = 240;
        MaxHeight = SystemParameters.WorkArea.Height * .7;
        Background = Theme.Surface;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UiText.Set(this, "Title", () => L.T("管理发言人"));
        var root = new DockPanel { Margin = new Thickness(22, 20, 22, 16) };
        var heading = new StackPanel();
        DockPanel.SetDock(heading, Dock.Top);
        count = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink };
        heading.Children.Add(count);
        heading.Children.Add(UiText.Bind(new TextBlock
        {
            FontSize = 12, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 16)
        }, ("Text", () => L.T("回车或离开输入框保存，留空恢复默认名称。"))));
        search = UiText.Bind(new TextBox { Style = (Style)FindResource("Field"), Margin = new Thickness(0, 0, 0, 14) },
            ("Tag", () => L.T("搜索发言人或姓名")));
        search.TextChanged += (_, _) => Filter();
        heading.Children.Add(search);
        root.Children.Add(heading);
        var footer = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        libraryBtn = new Button
        {
            Style = (Style)FindResource("Btn"),
            Padding = new Thickness(14, 6, 14, 6),
        };
        libraryBtn.Click += (_, _) => ShowVoiceLibraryDialog();
        footer.Children.Add(libraryBtn);
        var close = UiText.Bind(new Button
        {
            Style = (Style)FindResource("Btn"), HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(22, 6, 22, 6)
        }, ("Content", () => L.T("关闭")));
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 2);
        footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        empty = UiText.Bind(new TextBlock { Foreground = Theme.Grey, Margin = new Thickness(0, 20, 0, 0), Visibility = Visibility.Collapsed },
            ("Text", () => L.T("没有匹配的发言人")));
        list.Children.Add(empty);
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        RefreshSpeakers();
        model.Store.Changed += StoreChanged;
        model.Voices.Changed += StoreChanged;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Closing += (_, _) => { foreach (var row in rows.Values.ToList()) Save(row); };
        Closed += (_, _) => { closed = true; model.Store.Changed -= StoreChanged; model.Voices.Changed -= StoreChanged; };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void StoreChanged() => Dispatcher.BeginInvoke(new Action(() => { if (!closed) RefreshSpeakers(); }));

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshSpeakers();

    private void RefreshSpeakers()
    {
        if (closed) return;
        var session = model.Store.Snapshot(SessionId) ?? new Session();
        var voices = SpeakerLabels.VoiceNumbers(session.Lines);
        var names = SpeakerLabels.Names(session);
        foreach (var voice in rows.Keys.Where(v => !voices.ContainsKey(v)).ToList())
        {
            list.Children.Remove(rows[voice].View);
            rows.Remove(voice);
        }
        var index = 1;
        foreach (var (voice, number) in voices.OrderBy(v => v.Value))
        {
            if (!rows.TryGetValue(voice, out var row))
            {
                row = CreateRow(voice, names.GetValueOrDefault(number, ""));
                rows.Add(voice, row);
            }
            var currentName = names.GetValueOrDefault(number, "");
            if (!row.Name.IsKeyboardFocusWithin && row.Name.Text.Trim() == row.Saved)
                row.Name.Text = row.Saved = currentName;
            row.Number = number;
            row.Badge.Text = number.ToString();
            ((Border)row.View.Children[0]).Background = Theme.Speaker(number);
            UiText.Set(row.Label, "Text", () => L.F("发言人 {0}", number));
            row.Name.ToolTip = session.VoiceNames?.ContainsKey(voice.ToString()) != true
                && session.VoiceGuesses?.GetValueOrDefault(voice.ToString()) is { } guess ? guess.Evidence : null;
            UpdateRememberButton(row);
            if (list.Children.IndexOf(row.View) != index)
            {
                list.Children.Remove(row.View);
                list.Children.Insert(index, row.View);
            }
            index++;
        }
        UiText.Set(count, "Text", () => L.F("发言人 · {0} 人", voices.Count));
        var libCount = model.Voices.Count;
        UiText.Set(libraryBtn, "Content", () => L.F("声纹库（{0}）", libCount));
        Filter();
    }

    private SpeakerRow CreateRow(int voice, string current)
    {
        var view = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        view.ColumnDefinitions.Add(new ColumnDefinition());
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var badge = new TextBlock { Foreground = System.Windows.Media.Brushes.White,
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        view.Children.Add(new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            HorizontalAlignment = HorizontalAlignment.Left, Child = badge });
        var label = new TextBlock { FontSize = 12, Foreground = Theme.Grey, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        view.Children.Add(label);
        var name = UiText.Bind(new TextBox
        {
            Style = (Style)FindResource("Field"), Text = current, FontSize = 13, VerticalAlignment = VerticalAlignment.Center
        }, ("Tag", () => L.T("起个名字")));
        Grid.SetColumn(name, 2);
        view.Children.Add(name);
        var remember = new Button
        {
            Style = (Style)FindResource("Btn"),
            FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = L.T("仅存声纹特征向量，不保留录音；跨会议自动认出老面孔"),
        };
        Grid.SetColumn(remember, 3);
        view.Children.Add(remember);
        var row = new SpeakerRow(voice, view, name, label, badge, remember);
        name.TextChanged += (_, _) => UpdateRememberButton(row);
        name.LostKeyboardFocus += (_, _) => { Save(row); Filter(); };
        name.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Save(row);
            e.Handled = true;
        };
        remember.Click += (_, _) =>
        {
            Save(row);
            var trimmed = row.Name.Text.Trim();
            if (trimmed.Length == 0) return;
            if (model.EnrollVoice(SessionId, row.Voice, trimmed))
            {
                model.Say(L.F("已记住「{0}」的声纹", trimmed));
                RefreshSpeakers();
            }
        };
        return row;
    }

    private void UpdateRememberButton(SpeakerRow row)
    {
        var canEnroll = model.CanEnrollVoice(SessionId, row.Voice);
        row.Remember.Visibility = canEnroll ? Visibility.Visible : Visibility.Collapsed;
        if (!canEnroll) return;
        var trimmed = row.Name.Text.Trim();
        var enrolled = trimmed.Length > 0 && model.Voices.HasName(trimmed);
        row.Remember.Content = enrolled ? L.T("✓ 已记声纹") : L.T("记住声纹");
        row.Remember.IsEnabled = trimmed.Length > 0;
        row.Remember.Foreground = enrolled ? Theme.OnAir : Theme.Primary;
    }

    private void ShowVoiceLibraryDialog()
    {
        var dlg = new Window
        {
            Owner = this,
            Title = L.T("声纹库管理"),
            Width = 460,
            MinHeight = 240,
            MaxHeight = SystemParameters.WorkArea.Height * .65,
            SizeToContent = SizeToContent.Height,
            Background = Theme.Surface,
            FontFamily = FontFamily,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var root = new DockPanel { Margin = new Thickness(20, 18, 20, 16) };
        var head = new StackPanel();
        DockPanel.SetDock(head, Dock.Top);
        head.Children.Add(new TextBlock { Text = L.T("声纹库管理"), FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink });
        head.Children.Add(new TextBlock
        {
            Text = L.T("仅存声纹特征向量，不保留录音；跨会议自动认出老面孔"),
            FontSize = 12,
            Foreground = Theme.Grey,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 14),
        });
        root.Children.Add(head);

        var closeBtn = new Button
        {
            Style = (Style)FindResource("Btn"),
            Content = L.T("关闭"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(20, 6, 20, 6),
        };
        closeBtn.Click += (_, _) => dlg.Close();
        DockPanel.SetDock(closeBtn, Dock.Bottom);
        root.Children.Add(closeBtn);

        var items = new StackPanel();
        void Rebuild()
        {
            items.Children.Clear();
            var profiles = model.Voices.Profiles;
            if (profiles.Count == 0)
            {
                items.Children.Add(new TextBlock
                {
                    Text = L.T("还没有记住任何发言人声纹。在会议里给发言人起名后点「记住声纹」，以后开会即可自动认出。"),
                    Foreground = Theme.Grey,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 8, 0, 8),
                });
                return;
            }
            foreach (var p in profiles.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock { Text = p.Name, FontSize = 14, FontWeight = FontWeights.Medium, Foreground = Theme.Ink });
                info.Children.Add(new TextBlock { Text = L.F("已学习 {0} 次发言", p.Samples), FontSize = 11.5, Foreground = Theme.Grey });
                row.Children.Add(info);
                var del = new Button
                {
                    Style = (Style)FindResource("Btn"),
                    Content = L.T("移除"),
                    FontSize = 12,
                    Padding = new Thickness(12, 4, 12, 4),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var id = p.Id;
                del.Click += (_, _) => { model.Voices.Remove(id); Rebuild(); };
                Grid.SetColumn(del, 1);
                row.Children.Add(del);
                items.Children.Add(new Border
                {
                    Background = Theme.PrimarySoft,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = row,
                });
            }
        }
        Rebuild();
        root.Children.Add(new ScrollViewer { Content = items, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dlg.Content = root;
        dlg.KeyDown += (_, e) => { if (e.Key == Key.Escape) dlg.Close(); };
        dlg.ShowDialog();
    }

    private void Save(SpeakerRow row)
    {
        var session = model.Store.Snapshot(SessionId);
        if (session == null || !SpeakerLabels.VoiceNumbers(session.Lines).ContainsKey(row.Voice)) return;
        var value = row.Name.Text.Trim();
        if (value == row.Saved) return;
        row.Saved = value;
        model.RenameVoice(SessionId, row.Voice, value);
    }

    private void Filter()
    {
        var query = search.Text.Trim();
        foreach (var row in rows.Values)
            row.View.Visibility = row.Name.IsKeyboardFocusWithin || query.Length == 0 || row.Name.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                || L.F("发言人 {0}", row.Number).Contains(query, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = rows.Values.All(r => r.View.Visibility == Visibility.Collapsed) ? Visibility.Visible : Visibility.Collapsed;
    }
}
