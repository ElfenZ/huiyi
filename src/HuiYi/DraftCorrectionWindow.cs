using HuiYi.Localization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace HuiYi.App;

/// One card for every single correction: a selected word in either draft, or a 待确认 tag. It changes
/// only the place picked (and, when it can be matched, the same place in the other draft); saving the
/// word to the glossary is a separate tick. Without a selection to change it just adds a word.
internal sealed class DraftCorrectionWindow : Window
{
    internal sealed record Result(string Replacement, int? CandidateId, bool KeepOriginal, bool SaveWord, string? Project, string Heard);

    internal TextBox Replacement { get; }
    internal TextBox Heard { get; }
    internal CheckBox Sync { get; }
    internal IReadOnlyList<RadioButton> Targets => targets;
    internal CheckBox SaveWord { get; }
    internal ComboBox Scope { get; }
    internal TextBlock Conflict { get; }
    internal Button Confirm { get; }
    internal Button? Keep { get; }
    internal Button? Replay { get; }
    internal Result? Answer { get; private set; }

    private readonly List<RadioButton> targets = [];
    private readonly AppModel model;
    private readonly SessionStore.DraftCorrectionPreview? preview;
    private readonly string selected;

    /// `preview` null: add `selected` to the glossary as the right spelling, changing no draft.
    internal DraftCorrectionWindow(AppModel model, string sessionId, SessionStore.DraftCorrectionPreview? preview, string selected,
        bool flag = false, string? note = null, Action? replay = null)
    {
        this.model = model;
        this.preview = preview;
        this.selected = selected;
        var adding = preview == null;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        DesktopTheme.Attach(this);

        var body = new StackPanel { Width = 440 };
        var heading = adding ? L.T("加入词库") : flag ? L.F("确认「{0}」", selected) : L.F("改正「{0}」", selected);
        Title = heading;
        body.Children.Add(Text(heading, DesktopType.Heading, "Ink", FontWeights.SemiBold));
        if (!string.IsNullOrWhiteSpace(note)) body.Children.Add(Text(note, DesktopType.Detail, "PaperWarning", margin: new(0, 4, 0, 0)));

        body.Children.Add(Text(L.T("正确写法"), DesktopType.Detail, "Muted", margin: new(0, 12, 0, 4)));
        Replacement = Field(selected, "正确写法");
        body.Children.Add(Replacement);

        // Names confirmed in this meeting are only suggestions: nothing is replaced until the user says so.
        var names = adding ? [] : NameCandidates(model, sessionId, selected);
        if (names.Count > 0)
        {
            var row = new WrapPanel { Margin = new(0, 6, 0, 0) };
            row.Children.Add(Text(L.T("本场人名："), DesktopType.Detail, "Muted", margin: new(0, 4, 4, 0)));
            foreach (var name in names)
            {
                var pick = new Button { Content = name, Style = (Style)FindResource("Btn"), Padding = new(8, 2, 8, 2), Margin = new(0, 0, 6, 0) };
                pick.Click += (_, _) => { Replacement.Text = name; Replacement.CaretIndex = name.Length; };
                row.Children.Add(pick);
            }
            body.Children.Add(row);
        }

        Heard = Field("", "常被听成（可选）");
        if (adding)
        {
            body.Children.Add(Text(L.T("常被听成（可选）"), DesktopType.Detail, "Muted", margin: new(0, 10, 0, 4)));
            body.Children.Add(Heard);
        }

        Sync = new CheckBox { Style = (Style)FindResource("SwitchRow"), Margin = new(0, 14, 0, 0), Visibility = Visibility.Collapsed };
        if (preview != null)
        {
            var other = preview.Selection.Draft == MeetingDraft.Cleaned ? "逐字稿" : "整理稿";
            var mine = preview.Selection.Draft == MeetingDraft.Cleaned ? "整理稿" : "逐字稿";
            if (preview.DefaultCandidate is { } only)
            {
                Sync.Content = L.F("同时改正{0}里的对应位置", L.T(other));
                Sync.IsChecked = true;
                Sync.Visibility = Visibility.Visible;
                body.Children.Add(Sync);
                body.Children.Add(Context(only));
            }
            else if (preview.Candidates.Count > 0)
            {
                body.Children.Add(Text(L.F("{0}里无法唯一对应，请选要一起改的位置：", L.T(other)), DesktopType.Detail, "Muted", margin: new(0, 14, 0, 4)));
                var list = new StackPanel();
                foreach (var candidate in preview.Candidates)
                {
                    var (ordinal, total) = Occurrence(candidate);
                    var where = total > 1 ? L.F("第 {0} 处（共 {1} 处）", ordinal, total) : "";
                    var content = new StackPanel();
                    content.Children.Add(Text($"{Clock(candidate.Time)}  {candidate.Text}  {where}".TrimEnd(), DesktopType.Detail, "Ink", FontWeights.SemiBold));
                    content.Children.Add(Highlighted(candidate));
                    AddTarget(list, content, candidate.Id,
                        $"{Clock(candidate.Time)} {where} {candidate.Context[..candidate.Start]}【{candidate.Text}】{candidate.Context[(candidate.Start + candidate.Text.Length)..]}");
                }
                AddTarget(list, Text(L.F("仅改{0}", L.T(mine)), DesktopType.Detail, "Ink"), -1, L.F("仅改{0}", L.T(mine)));
                body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            }
            else
                body.Children.Add(Text(L.F("{0}里找不到对应位置，只改{1}。", L.T(other), L.T(mine)), DesktopType.Detail, "Muted", margin: new(0, 14, 0, 0)));

            var original = Text(preview.OriginalText, DesktopType.Detail, "Muted", margin: new(0, 4, 0, 0));
            original.Visibility = Visibility.Collapsed;
            var tools = new WrapPanel { Margin = new(0, 10, 0, 0) };
            var show = new Button { Content = L.T("查看原句"), Style = (Style)FindResource("GhostBtn"), Padding = new(6, 2, 6, 2), Margin = new(-6, 0, 8, 0) };
            show.Click += (_, _) => original.Visibility = original.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            tools.Children.Add(show);
            if (replay != null)
            {
                Replay = new Button { Content = "▶ " + L.T("回听"), Style = (Style)FindResource("GhostBtn"), Padding = new(6, 2, 6, 2) };
                Replay.Click += (_, _) => replay();
                tools.Children.Add(Replay);
            }
            body.Children.Add(tools);
            body.Children.Add(original);
        }

        // The glossary is its own decision, saved apart from the text and only into the library shown.
        SaveWord = new CheckBox { Style = (Style)FindResource("SwitchRow"), Margin = new(0, 14, 0, 0), IsChecked = adding,
            Content = L.T("同时加入词库"), Visibility = adding ? Visibility.Collapsed : Visibility.Visible };
        body.Children.Add(SaveWord);
        var scopeRow = new DockPanel { Margin = new(0, 8, 0, 0) };
        var scopeLabel = Text(L.T("保存到"), DesktopType.Detail, "Muted", margin: new(0, 0, 8, 0));
        scopeLabel.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(scopeLabel, Dock.Left);
        scopeRow.Children.Add(scopeLabel);
        Scope = new ComboBox();
        GlossaryScopeUi.Fill(Scope, model.Store, model.Store.GroupOf(sessionId), allProjects: false);
        AutomationProperties.SetName(Scope, L.T("保存到"));
        scopeRow.Children.Add(Scope);
        body.Children.Add(scopeRow);
        Conflict = Text("", DesktopType.Detail, "PaperWarning", margin: new(0, 6, 0, 0));
        body.Children.Add(Conflict);

        Confirm = new Button { Style = (Style)FindResource("PrimaryBtn"), Padding = new(18, 6, 18, 6), IsDefault = true };
        Confirm.Click += (_, _) => Submit(keep: false);
        var buttons = new DockPanel { Margin = new(0, 20, 0, 0), LastChildFill = false };
        DockPanel.SetDock(Confirm, Dock.Right);
        buttons.Children.Add(Confirm);
        var cancel = new Button { Content = L.T("取消"), Style = (Style)FindResource("Btn"), Padding = new(16, 6, 16, 6), Margin = new(0, 0, 8, 0), IsCancel = true };
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(cancel);
        if (flag)
        {
            Keep = new Button { Content = L.T("保留原词"), Style = (Style)FindResource("Btn"), Padding = new(14, 6, 14, 6) };
            Keep.Click += (_, _) => Submit(keep: true);
            DockPanel.SetDock(Keep, Dock.Left);
            buttons.Children.Add(Keep);
        }
        body.Children.Add(buttons);

        var surface = new Border
        {
            CornerRadius = new(12), Padding = new(22, 20, 22, 18), Margin = new(16), BorderThickness = new(1), Child = body,
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.18, Color = Color.FromRgb(0x1B, 0x14, 0x60) },
        };
        surface.SetResourceReference(Border.BackgroundProperty, "Surface");
        surface.SetResourceReference(Border.BorderBrushProperty, "Line");
        SetResourceReference(ForegroundProperty, "Ink");
        Content = surface;

        Replacement.TextChanged += (_, _) => Render();
        Heard.TextChanged += (_, _) => Render();
        SaveWord.Checked += (_, _) => Render();
        SaveWord.Unchecked += (_, _) => Render();
        Sync.Checked += (_, _) => Render();
        Sync.Unchecked += (_, _) => Render();
        Scope.SelectionChanged += (_, _) => Render();
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not TextBox) DragMove(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => { Replacement.Focus(); Replacement.SelectAll(); };
        Render();

        void AddTarget(Panel list, FrameworkElement content, int id, string accessible)
        {
            var option = new RadioButton { Content = content, Tag = id, GroupName = "target", Margin = new(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Top };
            option.SetResourceReference(ForegroundProperty, "Ink");
            AutomationProperties.SetName(option, accessible);
            option.Checked += (_, _) => Render();
            targets.Add(option);
            list.Children.Add(option);
        }
    }

    private void Render()
    {
        var text = Replacement.Text.Trim();
        var saving = SaveWord.IsChecked == true;
        Scope.IsEnabled = saving;
        ((UIElement)Scope.Parent).Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        var changes = preview != null && text != selected;
        var picked = targets.Count == 0 || targets.Any(t => t.IsChecked == true);
        Confirm.Content = preview == null ? L.T("加入词库")
            : targets.FirstOrDefault(t => t.IsChecked == true)?.Tag is -1 ? L.F("仅改{0}", L.T(preview.Selection.Draft == MeetingDraft.Cleaned ? "整理稿" : "逐字稿"))
            : L.T("改正");
        // Saving the word alone is allowed: the text may already read right.
        Confirm.IsEnabled = text.Length > 0 && (preview == null || changes && picked || !changes && saving);

        var claim = saving ? Claim(text) : null;
        Conflict.Visibility = claim == null ? Visibility.Collapsed : Visibility.Visible;
        Conflict.Text = claim ?? "";
    }

    private string MisheardSpelling(string text) => preview == null ? Heard.Text.Trim()
        : Glossary.SameText(text, selected) ? "" : selected;

    /// What the chosen library already says about these spellings; saving stays the user's call.
    private string? Claim(string text)
    {
        var project = GlossaryScopeUi.Project(Scope);
        var heard = MisheardSpelling(text);
        foreach (var spelling in new[] { heard, text }.Where(s => s.Length > 0))
            if (model.Glossary.Claimants(project, spelling).FirstOrDefault(t => !Glossary.SameText(t.Text, text)) is { } other)
                return L.F("「{0}」已在{1}的词条「{2}」里，保存后两条会冲突。", spelling,
                    GlossaryScopeUi.ScopeName(model.Store, project), other.Text);
        return null;
    }

    private void Submit(bool keep)
    {
        var text = keep ? selected : Replacement.Text.Trim();
        if (text.Length == 0) return;
        int? candidate = null;
        if (preview != null && !keep)
            candidate = preview.DefaultCandidate is { } only ? Sync.IsChecked == true ? only.Id : null
                : targets.FirstOrDefault(t => t.IsChecked == true)?.Tag is int id and >= 0 ? id : null;
        Answer = new(text, candidate, keep, !keep && SaveWord.IsChecked == true, GlossaryScopeUi.Project(Scope), MisheardSpelling(text));
        Close();
    }

    /// Confirmed names of this meeting that sound like the selected word (guesses are left out).
    internal static List<string> NameCandidates(AppModel model, string sessionId, string selected)
    {
        if (model.Store.Snapshot(sessionId) is not { } session || selected.Length is < 2 or > 8) return [];
        return SpeakerLabels.Names(session).Values.Select(n => n.Trim())
            .Where(name => name.Length == selected.Length && name != selected && name.All(Pinyin.IsHan) && selected.All(Pinyin.IsHan)
                && name.Zip(selected).All(pair => Pinyin.Alike(Pinyin.Of(pair.First), Pinyin.Of(pair.Second), loose: true)))
            .Distinct().ToList();
    }

    private static (int Ordinal, int Total) Occurrence(DraftCorrectionCandidate candidate)
    {
        var starts = new List<int>();
        for (var at = candidate.Context.IndexOf(candidate.Text, StringComparison.Ordinal); at >= 0;
             at = candidate.Context.IndexOf(candidate.Text, at + 1, StringComparison.Ordinal))
            starts.Add(at);
        return (starts.IndexOf(candidate.Start) + 1, starts.Count);
    }

    /// The candidate's sentence with exactly this occurrence marked.
    private static TextBlock Highlighted(DraftCorrectionCandidate candidate)
    {
        var text = Text("", DesktopType.Detail, "Muted");
        var mark = new System.Windows.Documents.Run(candidate.Text) { FontWeight = FontWeights.SemiBold };
        mark.SetResourceReference(System.Windows.Documents.TextElement.BackgroundProperty, "SearchHitBack");
        mark.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "SearchHitText");
        text.Inlines.Add(new System.Windows.Documents.Run(candidate.Context[..candidate.Start]));
        text.Inlines.Add(mark);
        text.Inlines.Add(new System.Windows.Documents.Run(candidate.Context[(candidate.Start + candidate.Text.Length)..]));
        return text;
    }

    private static string Clock(double t) => TranscriptExport.Clock(t);

    private static FrameworkElement Context(DraftCorrectionCandidate candidate)
    {
        var text = Text($"{Clock(candidate.Time)}  {candidate.Context}", DesktopType.Detail, "Muted", margin: new(0, 4, 0, 0));
        text.MaxHeight = 60;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    private static TextBlock Text(string value, double size, string brush, FontWeight? weight = null, Thickness margin = default)
    {
        var text = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = margin };
        if (weight is { } w) text.FontWeight = w;
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return text;
    }

    private TextBox Field(string value, string name)
    {
        var box = new TextBox { Text = value, Style = (Style)FindResource("Field") };
        AutomationProperties.SetName(box, L.T(name));
        return box;
    }
}
