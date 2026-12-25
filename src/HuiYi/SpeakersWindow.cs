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
        public VoiceGuess? Guess;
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
        count = new TextBlock { FontSize = DesktopType.Heading, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink };
        heading.Children.Add(count);
        heading.Children.Add(UiText.Bind(new TextBlock
        {
            FontSize = DesktopType.Detail, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 16)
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
        var tools = new WrapPanel { Children = { libraryBtn } };
        var meetingVoices = UiText.Bind(new Button { Style = (Style)FindResource("Btn"), Margin = new(8, 0, 8, 0),
            IsEnabled = model.Store.LiveId != sessionId }, (nameof(ContentControl.Content), () => L.T("本场声纹")));
        meetingVoices.Click += (_, _) =>
        {
            var voicesWindow = new MeetingVoiceWindow(new(model.Store, model.Voices), model.Models, SessionId, this);
            Protect(voicesWindow);
            voicesWindow.ShowDialog();
            RefreshSpeakers();
        };
        tools.Children.Add(meetingVoices);
        Grid.SetColumnSpan(tools, 2);
        footer.Children.Add(tools);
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
        var viewport = new Border { Child = root };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, root, minWidth: 444);
        RefreshSpeakers();
        model.Store.Changed += StoreChanged;
        model.Voices.Changed += StoreChanged;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Closing += (_, _) => { foreach (var row in rows.Values.ToList()) Save(row); };
        Closed += (_, _) => { closed = true; model.Store.Changed -= StoreChanged; model.Voices.Changed -= StoreChanged; };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    /// Set when opened from the live panel: this window and its dialogs follow the capture setting.
    internal Func<bool>? Capturable { get; set; }

    private void Protect(Window dialog)
    {
        if (Capturable is { } capturable) Native.ProtectDialog(dialog, capturable);
    }

    private void StoreChanged() => Dispatcher.BeginInvoke(new Action(() => { if (!closed) RefreshSpeakers(); }));

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshSpeakers();

    private void RefreshSpeakers()
    {
        if (closed) return;
        var session = model.Store.Snapshot(SessionId) ?? new Session();
        var voices = SpeakerLabels.VoiceNumbers(session);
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
            row.Guess = session.VoiceNames?.ContainsKey(voice.ToString()) != true
                ? session.VoiceGuesses?.GetValueOrDefault(voice.ToString()) : null;
            var currentName = names.GetValueOrDefault(number, row.Guess?.Name ?? "");
            if (!row.Name.IsKeyboardFocusWithin && row.Name.Text.Trim() == row.Saved)
                row.Name.Text = row.Saved = currentName;
            row.Number = number;
            row.Badge.Text = number.ToString();
            ((Border)row.View.Children[0]).Background = Theme.Speaker(number);
            UiText.Set(row.Label, "Text", () => L.F("发言人 {0}", number));
            row.Name.ToolTip = row.Guess?.Evidence == VoiceLibrary.GuessEvidence
                ? L.F("疑似：{0}", row.Guess.Name) : row.Guess?.Evidence;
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
            FontSize = DesktopType.Caption, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        view.Children.Add(new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            HorizontalAlignment = HorizontalAlignment.Left, Child = badge });
        var label = new TextBlock { FontSize = DesktopType.Label, Foreground = Theme.Grey, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        view.Children.Add(label);
        var name = UiText.Bind(new TextBox
        {
            Style = (Style)FindResource("Field"), Text = current, FontSize = DesktopType.Label, VerticalAlignment = VerticalAlignment.Center
        }, ("Tag", () => L.T("起个名字")));
        Grid.SetColumn(name, 2);
        view.Children.Add(name);
        var remember = new Button
        {
            Style = (Style)FindResource("Btn"),
            FontSize = DesktopType.Label,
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
            var trimmed = row.Name.Text.Trim();
            if (trimmed.Length == 0) return;
            var confirming = row.Guess?.Name == trimmed;
            if (!confirming) Save(row);
            if (confirming ? model.ConfirmVoiceGuess(SessionId, row.Voice, trimmed)
                : model.EnrollVoice(SessionId, row.Voice, trimmed))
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
        row.Remember.Visibility = Visibility.Visible;
        var trimmed = row.Name.Text.Trim();
        var enrolled = trimmed.Length > 0 && model.Voices.HasName(trimmed);
        var confirming = row.Guess?.Name == trimmed && canEnroll;
        row.Remember.Content = confirming ? L.T("确认疑似") : enrolled ? L.T("✓ 已记声纹") : L.T("记住声纹");
        row.Remember.IsEnabled = canEnroll && trimmed.Length > 0;
        row.Remember.Foreground = !canEnroll ? Theme.Grey2 : enrolled && !confirming ? Theme.OnAir : Theme.Primary;
        row.Remember.ToolTip = canEnroll
            ? L.T("仅存声纹特征向量，不保留录音；跨会议自动认出老面孔")
            : L.T("历史会议未保存声纹特征，新版录制的会议可一键记住声纹");
    }

    private void ShowVoiceLibraryDialog()
    {
        var library = new VoiceLibraryWindow(model) { Owner = this };
        Protect(library);
        library.ShowDialog();
        RefreshSpeakers();
    }

    private void Save(SpeakerRow row)
    {
        var session = model.Store.Snapshot(SessionId);
        if (session == null || !SpeakerLabels.VoiceNumbers(session).ContainsKey(row.Voice)) return;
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
