using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyConfigurableNotes(AppModel model, string folder)
    {
        const string id = "project-delivery";
        var preset = NoteTemplates.Find(id, []);
        var editor = new TemplateWindow(model, id);
        editor.Width = editor.MinWidth;
        Save(editor, folder, "templates-project-delivery", keepOpen: true);
        editor.CopyForSnapshot();
        var toggles = editor.DetailHost.Children.OfType<Border>().SelectMany(b => ((StackPanel)b.Child).Children.OfType<DockPanel>())
            .SelectMany(p => p.Children.OfType<CheckBox>()).ToList();
        var timeline = toggles.Single(sw => AutomationProperties.GetName(sw) == L.T("议题时间线"));
        var summary = toggles.Single(sw => AutomationProperties.GetName(sw) == L.T("概要"));
        if (!timeline.IsTabStop || !summary.IsTabStop) throw new InvalidOperationException("Template switches are not keyboard reachable.");
        timeline.IsChecked = false;
        summary.IsChecked = false;
        Save(editor, folder, "templates-project-delivery-mine", keepOpen: true);
        editor.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var mine = NoteTemplates.LoadMine().Single(t => t.Configurable);
        if (mine.Topics || mine.Summary || !mine.Sections.Select(s => s.Key).SequenceEqual(preset.Sections.Select(s => s.Key)))
            throw new InvalidOperationException("Changing scope changed the configured columns or was not saved.");
        var templatesFile = Path.Combine(Paths.Roaming, "templates.json");
        var backup = templatesFile + ".original";
        File.Move(templatesFile, backup);
        try
        {
            Directory.CreateDirectory(templatesFile);
            editor.NameBox.Text = "Unsaved demo edit";
            editor.SaveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (model.MyTemplates.Single(t => t.Id == mine.Id).Name != mine.Name
                || editor.SavedText.Text != L.T("保存失败，请检查数据目录的写入权限后重试。")
                || editor.NameBox.Text != "Unsaved demo edit")
                throw new InvalidOperationException("A failed template write changed saved state or discarded the draft.");
        }
        finally
        {
            Directory.Delete(templatesFile);
            File.Move(backup, templatesFile);
            editor.Close();
        }

        var notes = NotesPrompt.Parse("""
            {"summary":"本次评审确认了发布策略，预发布权限还需安排。", "topics":[
              {"title":"发布策略", "evidence":["L1"], "sections": {
                "decisions":[{"text":"先在预发布环境灰度，再逐步扩大范围。", "evidence":["L1"]}],
                "causes":[{"text":"下游接口还没跑完兼容性测试。", "evidence":["L2"]}],
                "todos":[
                  {"text":"补一轮接口回归测试", "owner":"林晓", "due":"本周五前", "evidence":["L2"], "accepted":true},
                  {"text":"核对订单、库存与退款三条链路的灰度配置，把异常响应、复测步骤和回滚触发条件汇总到联合验收清单。", "owner":"周宁", "due":"下周二前", "evidence":["L2"], "accepted":true},
                  {"text":"更新值班手册", "owner":"赵青", "evidence":["L2"], "accepted":true},
                  {"text":"整理权限清单", "due":"月底前", "evidence":["L3"], "accepted":true},
                  {"text":"同步联调进度", "evidence":["L3"], "accepted":true}]}},
              {"title":"预发布权限", "evidence":["L3"], "sections": {
                "conclusions":[{"text":"先核对现有权限，再决定是否开新账号。", "evidence":["L3"]}]}}
            ], "terms":[]}
            """, [0, 65, 150], 0, preset) ?? throw new InvalidOperationException("Could not parse the demo notes.");
        var start = DateTime.Today.AddHours(14);
        var done = notes.Todos.Single(t => t.Owner == "林晓");
        done.Done = true;
        var decision = notes.Conclusions.Single(t => t.Text.StartsWith("先在预发布环境"));
        decision.Owner = "顾言";
        decision.Due = "发布前";
        var legacy = new MeetingNotes { Summary = notes.Summary, Conclusions = notes.Conclusions, Todos = notes.Todos };
        var conclusionCount = L.F("{0} 项结论", 2);
        if (notes.Conclusions.Count != 2 || !OverviewCounts(NotesRenderer.Build(legacy, start)).Contains(conclusionCount))
            throw new InvalidOperationException("The legacy conclusion count or compatibility fixture changed.");
        foreach (var (name, width, cards) in new[] { ("notes-project-delivery", 620d, true), ("panel-notes-project-delivery", 380d, false) })
        {
            var sheet = new Border
            {
                Width = width, Padding = new Thickness(14), Background = DesktopTheme.Brush("Ground"),
                Child = NotesRenderer.Build(notes, start, cards: cards),
            };
            var counts = OverviewCounts(sheet.Child);
            if (counts.Contains(conclusionCount) || !counts.Contains(L.F("{0} 个议题", 2)) || !counts.Contains(L.F("{0} 项待办", 5)))
                throw new InvalidOperationException("A configurable overview must count topics and tasks without labeling all checked items as conclusions.");
            sheet.Measure(new Size(width, double.PositiveInfinity));
            sheet.Arrange(new Rect(sheet.DesiredSize));
            sheet.UpdateLayout();
            SaveElement(sheet, folder, name, sheet.Background);
        }
        VerifyTodoRows(model, folder, start, notes, legacy);
        File.WriteAllText(Path.Combine(folder, "notes-template-verification.txt"), "Project Delivery, editable copy, keyboard-reachable switches, persisted layout, failed-write rollback, topic rendering and overview counts passed.");

        static List<string> OverviewCounts(UIElement rendered)
        {
            var overview = (StackPanel)((Border)((StackPanel)rendered).Children[0]).Child;
            return overview.Children.OfType<WrapPanel>().SelectMany(row => row.Children.OfType<Border>())
                .Select(chip => (SelectableText)chip.Child)
                .Select(text => new TextRange(text.Document.ContentStart, text.Document.ContentEnd).Text.Trim()).ToList();
        }
    }

    private static void VerifyTodoRows(AppModel model, string folder, DateTime start, MeetingNotes configured, MeetingNotes legacy)
    {
        var previousNotesId = model.Notes.ShownId;
        var deadline = L.T("截止 ");
        foreach (var (kind, notes) in new[] { ("configurable", configured), ("legacy", legacy) })
        {
            var title = kind == "configurable" ? "发布评审 · 可配置纪要" : "发布评审 · 旧版纪要";
            var id = model.Store.Import(new Session
            {
                Title = title, StartedAt = start, EndedAt = start.AddMinutes(4), Notes = notes, TemplateId = notes.TemplateId,
                Lines = [new() { Src = "演示会议逐字稿" }],
            });
            var main = new MainWindow(model);
            var panel = new NotesWindow(model);
            try
            {
                Prepare(main);
                var row = main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children).Single(r => r.Id == id);
                main.PopulateTreeMenu(new ContextMenu(), row);
                main.ShowTab(notes: true);
                Save(main, folder, $"records-todos-{kind}", keepOpen: true);
                var mainTask = CheckRows(main.NotesHost, narrow: false);
                var originalStyles = TextStyles(ParagraphOf(mainTask)).ToArray();

                panel.Width = panel.MinWidth;
                panel.Preview(id, notesTab: true);
                Prepare(panel);
                var panelTask = CheckRows(panel.NotesHost, narrow: true);
                var viewport = Descendants(panel.NotesScroll).OfType<ScrollContentPresenter>().First();
                var firstRow = (FrameworkElement)panelTask.Parent;
                var lastRow = (FrameworkElement)SelectableText.Descendants(panel.NotesHost).Single(box => Plain(box) == "同步联调进度").Parent;
                panel.NotesScroll.ScrollToVerticalOffset(panel.NotesScroll.VerticalOffset + firstRow.TranslatePoint(new Point(), viewport).Y - 32);
                panel.UpdateLayout();
                SyncCheck(firstRow.TranslatePoint(new Point(), viewport).Y >= 0
                    && lastRow.TranslatePoint(new Point(0, lastRow.ActualHeight), viewport).Y <= viewport.ActualHeight,
                    $"{kind}: the full todo list is not visible in the narrow panel capture.");
                Save(panel, folder, $"panel-todos-{kind}-narrow", keepOpen: true);

                var navigated = false;
                main.NotesScroll.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
                    new RequestBringIntoViewEventHandler((_, e) => navigated |= ReferenceEquals(e.TargetObject, mainTask)), true);
                main.SearchToggle.IsChecked = true;
                foreach (var query in new[] { "林晓", "本周五前", "补一轮接口回归测试" })
                {
                    navigated = false;
                    main.ShowTab(notes: false);
                    main.SearchBox.Text = query;
                    WaitFor(() => navigated);
                    SyncCheck(navigated && main.NotesScroll.IsVisible && main.SearchCount.Text == "1 / 1",
                        $"{kind}: search did not navigate to '{query}' in the note.");
                    CheckHighlight(query);
                }
                Save(main, folder, $"records-todos-{kind}-search", keepOpen: true);
                main.SearchToggle.IsChecked = false;
                WaitFor(() => !main.SearchNavigation.IsVisible);
                CheckOriginalStyles();

                // The records filter indexes fields separately; exercise the shared highlighter
                // directly for one match crossing the styled deadline and the plain body.
                const string acrossRuns = "前　补一轮";
                SyncCheck(mainTask.Highlight(acrossRuns).Single().Text == acrossRuns,
                    $"{kind}: a match across inline styles did not return the exact range.");
                CheckHighlight(acrossRuns);
                mainTask.Highlight("");
                CheckOriginalStyles();

                void CheckHighlight(string query)
                {
                    var at = new string(originalStyles.Select(style => style.Character).ToArray()).IndexOf(query, StringComparison.Ordinal);
                    var expected = originalStyles.Select((style, index) => index >= at && index < at + query.Length
                        ? style with { Foreground = DesktopTheme.Brush("SearchHitText"), Background = DesktopTheme.Brush("SearchHitBack") }
                        : style);
                    SyncCheck(at >= 0 && TextStyles(ParagraphOf(mainTask)).SequenceEqual(expected),
                        $"{kind}: search did not apply the highlight only to '{query}' while preserving the other inline styles.");
                }

                void CheckOriginalStyles()
                {
                    SyncCheck(TextStyles(ParagraphOf(mainTask)).SequenceEqual(originalStyles)
                        && ReferenceEquals(mainTask, CheckRows(main.NotesHost, narrow: false)),
                        $"{kind}: clearing search did not restore the original task and inline styles.");
                }
            }
            finally
            {
                main.Close();
                panel.Close();
                model.Store.Delete(id);
                model.Notes.Show(previousNotesId ?? "");
            }
        }
        File.WriteAllText(Path.Combine(folder, "notes-todo-row-verification.txt"),
            "PASS: configurable and legacy to-dos in both windows; inline owner/deadline/body, missing fields, wrapping and complete list visibility at minimum panel width, completion marks, evidence time, unchanged non-todo metadata; records search and navigation for owner/deadline/body, exact highlighting across styled runs, and original styles restored on clear.");

        SelectableText CheckRows(ContentControl host, bool narrow)
        {
            var boxes = SelectableText.Descendants(host).ToArray();
            SelectableText WithText(string text) => boxes.Single(box => Plain(box).Contains(text));
            var task = WithText("补一轮接口回归测试");
            var grid = (Grid)task.Parent;
            const string owner = "林晓　";
            var due = $"{deadline}本周五前　";
            var paragraph = ParagraphOf(task);
            var expected = $"{owner}{due}补一轮接口回归测试";
            var styles = TextStyles(paragraph).ToArray();
            SyncCheck(Plain(task) == expected && styles.Length == expected.Length
                && styles.Take(owner.Length).All(c => c.Weight == FontWeights.SemiBold && c.Foreground == DesktopTheme.Brush("Primary"))
                && styles.Skip(owner.Length).Take(due.Length).All(c => c.Weight == FontWeights.SemiBold && c.Foreground == DesktopTheme.Brush("PaperWarning"))
                && styles.Skip(owner.Length + due.Length).All(c => c.Weight == FontWeights.Normal && c.Foreground == DesktopTheme.Brush("Ink"))
                && grid.Children[0] is Grid && Plain((SelectableText)grid.Children[2]) == "14:01",
                "Task fields, inline styles, completion mark or original timestamp changed.");
            double Y(TextPointer p, LogicalDirection direction) => p.GetCharacterRect(direction).Y;
            var longTask = WithText("联合验收清单");
            var longBody = ParagraphOf(longTask).Inlines.OfType<Run>().Last();
            if (!narrow)
                SyncCheck(Y(paragraph.ContentEnd, LogicalDirection.Backward) == Y(paragraph.ContentStart, LogicalDirection.Forward),
                    "The short task did not fit on one line in the records window.");
            if (narrow)
                SyncCheck(Y(longBody.ContentEnd, LogicalDirection.Backward) > Y(longBody.ContentStart, LogicalDirection.Forward)
                    && host.ActualWidth <= 320, "The long task did not wrap inside the narrow panel.");
            SyncCheck(((Grid)longTask.Parent).Children[0] is Border
                && Plain(WithText("更新值班手册")) == "赵青　更新值班手册"
                && Plain(WithText("整理权限清单")) == $"{deadline}月底前　整理权限清单"
                && Plain(WithText("同步联调进度")) == "同步联调进度",
                "An open task lost its mark, or missing metadata left a label or separator.");
            var decision = WithText("先在预发布环境");
            SyncCheck(decision.Parent is StackPanel tags && tags.Children[1] is WrapPanel meta
                && SelectableText.Descendants(meta).Select(Plain).SequenceEqual(new[] { "顾言", deadline + "发布前" }),
                "A non-todo decision lost its existing metadata row.");
            return task;
        }

        static Paragraph ParagraphOf(SelectableText box) => (Paragraph)box.Document.Blocks.FirstBlock;
        static string Plain(SelectableText box) => new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text.TrimEnd('\r', '\n');
    }

    private readonly record struct NoteCharacterStyle(char Character, FontWeight Weight, Brush Foreground, Brush? Background);

    private static IEnumerable<NoteCharacterStyle> TextStyles(Paragraph paragraph) => ReadInlines(paragraph.Inlines, paragraph.Background);

    private static IEnumerable<NoteCharacterStyle> ReadInlines(InlineCollection inlines, Brush? background)
    {
        foreach (var inline in inlines)
        {
            var currentBackground = inline.Background ?? background;
            if (inline is Run run)
                foreach (var character in run.Text)
                    yield return new NoteCharacterStyle(character, run.FontWeight, run.Foreground, currentBackground);
            else if (inline is Span span)
                foreach (var style in ReadInlines(span.Inlines, currentBackground))
                    yield return style;
        }
    }
}
