using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HuiYi.Localization;

namespace HuiYi.App;

public sealed class GlossaryCandidatesWindow : Window
{
    private readonly AppModel model;
    private readonly string? meetingId;
    private readonly StackPanel list = new();
    private readonly TextBlock empty;
    private readonly Button add;
    private readonly Button close;
    private readonly Button? ignore;
    private readonly TextBlock summary;
    private readonly List<Row> rows = [];
    internal int SavedCount { get; private set; }
    internal string? LastSavedText { get; private set; }
    private sealed record Row(TermReviewCandidate Candidate, CheckBox Pick, TextBox Text, TextBox Heard,
        TextBox Note, ComboBox Scope, TextBlock Status)
    {
        public CandidateTermLink? AwaitingLink { get; set; }
        public bool Done { get; set; }
    }

    public GlossaryCandidatesWindow(AppModel model) : this(model, model.GlossaryReview.Collect(model.Store.All,
        s => model.GlossaryFor(s.Id), model.Glossary, new GlossaryDismissed().Names), fromLibrary: true) { }

    internal GlossaryCandidatesWindow(AppModel model, IReadOnlyList<TermReviewCandidate> candidates, bool fromLibrary = false, string? meetingId = null)
    {
        this.model = model;
        this.meetingId = meetingId;
        var titleKey = fromLibrary ? "从会议里找词" : "整理术语";
        UiText.Set(this, "Title", () => L.T(titleKey));
        Width = 680; Height = 680; MinWidth = 505; MinHeight = 420;
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("Ground");
        Foreground = Theme.Ink;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var root = new DockPanel { Margin = new Thickness(20, 18, 20, 16) };
        var viewport = new Border { Child = root };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, root, minWidth: 480, minHeight: 365);

        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        head.Children.Add(UiText.Bind(new TextBlock { FontSize = DesktopType.MeetingTitle, FontWeight = FontWeights.SemiBold },
            ("Text", () => L.T(titleKey))));
        head.Children.Add(UiText.Bind(Helper(""), ("Text", () => L.T(fromLibrary
            ? "候选来自过往会议的 AI 纪要，包括新词和新的误听写法。可先编辑，再勾选加入。识别、翻译和纪要会在所选范围内参考词条，原纪要不变。"
            : "编辑要保存的条目，勾选后一起加入。纪要原文不会改动。"))));
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        summary = Helper("");
        summary.Visibility = Visibility.Collapsed;
        footer.Children.Add(summary);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        close = Button(L.T("取消"));
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);
        if (fromLibrary)
        {
            ignore = UiText.Bind(Button(""), ("Content", () => L.T("忽略所选")));
            ignore.Click += (_, _) => Ignore();
            buttons.Children.Add(ignore);
        }
        add = Button("", "PrimaryBtn");
        add.Click += (_, _) => AddPicked();
        buttons.Children.Add(add);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list });
        empty = UiText.Bind(Helper(""), ("Text", () => L.T("没有新的候选词")));
        list.Children.Add(empty);
        foreach (var candidate in candidates) AddRow(candidate, candidates.Count == 1);
        UpdateButtons();
    }

    private static Button Button(string label, string style = "Btn") => new()
    {
        Content = label, Style = (Style)Application.Current.FindResource(style),
        Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 4, 0, 0),
    };

    private static TextBlock Helper(string text) => new()
    {
        Text = text, Style = (Style)Application.Current.FindResource("DesktopHelper"), TextWrapping = TextWrapping.Wrap,
    };

    private static T Field<T>(Panel host, string label, T field) where T : Control
    {
        var title = new Label { Content = label, Target = field, Padding = new Thickness(0, 6, 0, 3), FontSize = DesktopType.Label };
        AutomationProperties.SetName(field, label);
        host.Children.Add(title);
        host.Children.Add(field);
        return field;
    }

    private void AddRow(TermReviewCandidate c, bool single)
    {
        var fields = new StackPanel();
        var card = new Border { Style = (Style)Application.Current.FindResource("Panel"), Child = fields };
        list.Children.Add(card);
        var pick = new CheckBox
        {
            Content = new TextBlock { Text = c.Name, FontSize = DesktopType.Body, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
            IsChecked = single || c.Heard.Count > 0, VerticalContentAlignment = VerticalAlignment.Center,
        };
        fields.Children.Add(pick);
        fields.Children.Add(Helper(GlossaryScopeUi.ScopeName(model.Store, c.Project) + (c.Sources.Count > 0 ? " · " + L.F("{0} 场会议", c.Sources.Count) : "")));
        var scope = Field(fields, L.T("保存到"), new ComboBox { MinHeight = 32 });
        GlossaryScopeUi.Fill(scope, model.Store, c.Project, allProjects: false);
        scope.IsEnabled = meetingId == null;
        var text = Field(fields, L.T("正确写法"), new TextBox { Text = c.Name });
        var heard = Field(fields, L.T("常被听成"), new TextBox { Text = string.Join("，", c.Heard) });
        var note = Field(fields, L.T("说明"), new TextBox { Text = c.Note });
        var status = Helper("");
        status.Visibility = Visibility.Collapsed;
        fields.Children.Add(status);
        var row = new Row(c, pick, text, heard, note, scope, status);
        rows.Add(row);
        pick.Checked += (_, _) => UpdateButtons();
        pick.Unchecked += (_, _) => UpdateButtons();
        // A previously reviewed row in a single-meeting batch already points to its saved entry.
        if (c.Sources.Count > 0 && model.GlossaryReview.Linked(c.Sources[0], model.Glossary) is { } linked)
            Finish(row, linked.Link, linked.Term);
        else if (c.Sources.Count > 0 && GlossaryReview.Known(new NoteTerm { Name = c.Name, Heard = c.Heard.ToList() },
            new(model.GlossaryFor(c.Sources.FirstOrDefault()?.Session).Template, c.Project), model.Glossary) is { } known)
            Finish(row, new(c.Project, known.Id), known);
    }

    private static void SetStatus(Row row, string text)
    {
        row.Status.Text = text;
        row.Status.Visibility = Visibility.Visible;
    }

    private List<Row> Picked() => rows.Where(r => !r.Done && r.Pick.IsChecked == true).ToList();

    private void UpdateButtons()
    {
        var n = Picked().Count;
        UiText.Set(add, "Content", () => L.F("加入所选（{0}）", n));
        empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        add.IsEnabled = n > 0;
        if (ignore != null) ignore.IsEnabled = n > 0;
    }

    private void AddPicked()
    {
        var picked = Picked();
        var duplicate = picked.Where(r => r.AwaitingLink == null && r.Text.Text.Trim().Length > 0)
            .GroupBy(r => (GlossaryScopeUi.Project(r.Scope), r.Text.Text.Trim().ToUpperInvariant()))
            .Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        foreach (var row in picked)
        {
            if (duplicate.Contains(row)) { SetStatus(row, L.T("本次所选在同一词库内有重名，请改名或取消勾选。")); continue; }
            SaveRow(row);
        }
        if (rows.Count == 1 && picked.Count == 1 && picked[0].Done) { Close(); return; }
        summary.Visibility = Visibility.Visible;
        summary.Text = L.F("已保存 {0} 项，所选仍待处理 {1} 项", SavedCount, Picked().Count);
        UpdateButtons();
    }

    private void SaveRow(Row row)
    {
        var term = new GlossaryTerm { Text = row.Text.Text.Trim(), Note = row.Note.Text.Trim(), Misheard = GlossaryTerm.ParseList(row.Heard.Text) };
        if (row.AwaitingLink == null)
        {
            if (row.Scope.SelectedItem == null) { SetStatus(row, GlossaryScopeUi.Error(GlossaryWriteResult.InvalidProject)); return; }
            var project = GlossaryScopeUi.Project(row.Scope);
            if (meetingId != null && !model.Store.TryGroupOf(meetingId, out project))
            {
                SetStatus(row, L.T("会议已不存在。"));
                return;
            }
            var existing = model.Glossary.TermsIn(project).FirstOrDefault(t => Glossary.SameText(t.Text, term.Text));
            if (existing != null)
            {
                if (project == null)
                {
                    SetStatus(row, L.T("全局已有同名词条。改名、另选范围，或打开已有词条维护。"));
                    ShowEditor(row, new(project, existing.Id));
                    return;
                }
                if (!Dialog.Confirm(this, L.T("项目已有同名词条"),
                    L.F("现有词条：\n{0}\n\n本次编辑：\n{1}\n\n确认后按本次填写的误听和说明保存。", GlossaryScopeUi.Describe(existing), GlossaryScopeUi.Describe(term)), L.T("确认保存"))) return;
                term.Id = existing.Id;
                term.Enabled = existing.Enabled;
                term.ExactOnly = existing.ExactOnly;
                term.Translations = existing.Translations;
            }
            var result = model.Glossary.SaveIn(project, term, existing);
            if (result != GlossaryWriteResult.Saved) { SetStatus(row, GlossaryScopeUi.Error(result)); return; }
            row.AwaitingLink = new(project, term.Id);
            LockFields(row);
        }
        var link = row.AwaitingLink;
        if (row.Candidate.Sources.Count > 0 && !model.GlossaryReview.Record(row.Candidate.Sources, link))
        {
            SetStatus(row, L.F("已写入{0}，候选状态未保存；可重试。", GlossaryScopeUi.ScopeName(model.Store, link.Project)));
            return;
        }
        SavedCount++;
        close.Content = L.T("关闭");
        LastSavedText = term.Text;
        Finish(row, link, term);
    }

    private static void LockFields(Row row)
    {
        row.Text.IsReadOnly = row.Heard.IsReadOnly = row.Note.IsReadOnly = true;
        row.Scope.IsEnabled = false;
    }

    private void Finish(Row row, CandidateTermLink link, GlossaryTerm term)
    {
        row.Done = true;
        row.Pick.IsChecked = false;
        row.Pick.IsEnabled = false;
        row.Text.Text = term.Text;
        row.Heard.Text = string.Join("，", term.Misheard);
        row.Note.Text = term.Note;
        if (link.Project != row.Candidate.Project) GlossaryScopeUi.Fill(row.Scope, model.Store, link.Project, allProjects: false);
        LockFields(row);
        SetStatus(row, L.F("已保存到{0}", GlossaryScopeUi.ScopeName(model.Store, link.Project)));
        ShowEditor(row, link);
    }

    private void ShowEditor(Row row, CandidateTermLink link)
    {
        if (row.Status.Parent is not StackPanel panel) return;
        var index = panel.Children.IndexOf(row.Status) + 1;
        if (index < panel.Children.Count) panel.Children.RemoveAt(index);
        var edit = Button(L.T("编辑词条…"), "GhostBtn");
        edit.HorizontalAlignment = HorizontalAlignment.Left;
        edit.Click += (_, _) => new GlossaryWindow(model, initialProject: link.Project, termId: link.TermId, sources: row.Candidate.Sources) { Owner = this }.ShowDialog();
        panel.Children.Insert(index, edit);
    }

    private void Ignore()
    {
        summary.Visibility = Visibility.Visible;
        var picked = Picked().Where(r => r.AwaitingLink == null).ToList();
        if (picked.Count == 0) return;
        if (!model.GlossaryReview.Dismiss(picked.Select(r => r.Candidate)))
        {
            summary.Text = GlossaryScopeUi.Error(GlossaryWriteResult.Failed);
            return;
        }
        foreach (var row in picked)
        {
            rows.Remove(row);
            if (row.Status.Parent is StackPanel { Parent: Border card }) list.Children.Remove(card);
        }
        summary.Text = L.F("已忽略 {0} 个词，以后不再提示", picked.Count);
        UpdateButtons();
    }
}
