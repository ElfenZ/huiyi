using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

/// --snapshot --demo: the desktop interactions, driven on the real windows with made-up meetings and
/// localhost addresses only. Nothing here opens the microphone or sends audio anywhere.
public static partial class Snapshot
{
    internal static void VerifyDeskInteractions(AppModel model, string folder)
    {
        var report = new List<string>();
        VerifySharedSelection(model, folder, report);
        VerifyLibrarySearchAndFind(model, folder, report);
        VerifyDraftCorrections(model, folder, report);
        VerifyLivePanelSpeakers(model, folder, report);
        VerifyRealtimeSettings(model, folder, report);
        VerifySearchAtScale(model, folder, report);
        File.WriteAllText(Path.Combine(folder, "desk-interactions-verification.txt"), string.Join("\n", report) + "\n");
    }

    private static void Pump(Dispatcher dispatcher) => dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void VerifySharedSelection(AppModel model, string folder, List<string> report)
    {
        var group = model.Store.CreateGroup("一键开会验收组");
        var settings = model.Settings;
        var (translation, tray, last) = (settings.TranslationOn, settings.TrayAction, settings.LastNewMeeting);
        var main = new MainWindow(model);
        var panel = new NotesWindow(model);
        try
        {
            Prepare(main);
            panel.ShowStandby(null, offscreen: true);
            Pump(main.Dispatcher);
            main.ListenProjectBox.SelectedValue = group.Id;
            main.ListenTodos.IsChecked = !model.NextMeetingTodos;
            var todos = main.ListenTodos.IsChecked == true;
            Pump(main.Dispatcher);
            SyncCheck(Equals(panel.ProjectBox.SelectedValue, group.Id) && panel.TodosSwitch.IsChecked == todos
                && model.NextMeetingGroup == group.Id && model.NextMeetingTodos == todos,
                "The records window's choices did not reach the panel.");
            panel.TodosSwitch.IsChecked = !todos;
            Pump(main.Dispatcher);
            SyncCheck(main.ListenTodos.IsChecked == !todos, "The panel's Todo switch did not reach the records window.");
            // A successful start is what gets remembered; a saved snapshot survives a restart.
            var choice = model.NextMeetingModel;
            SyncCheck(settings.TryRememberNewMeeting(new(group.Id, choice, todos)), "Could not save the isolated meeting choices.");
            var reloaded = AppSettings.Load();
            SyncCheck(reloaded.LastNewMeeting == new AppSettings.NewMeetingChoices(group.Id, choice, todos),
                "The last started meeting's choices did not survive a reload.");

            foreach (var on in new[] { false, true })
            {
                main.TranslateOn.IsChecked = on;
                main.TranslateOn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Pump(main.Dispatcher);
                var menu = new ContextMenu();
                ((App)Application.Current).FillMenu(menu);
                SyncCheck(settings.TranslationOn == on && panel.TranslateSwitch.IsVisible && panel.TranslateSwitch.IsChecked == on
                    && menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, L.T("翻译字幕"))).IsChecked == on
                    && AppSettings.Load().TranslationOn == on,
                    "The translation switch is not one saved state across records, panel and tray.");
            }
            var trayItems = new ContextMenu();
            ((App)Application.Current).FillMenu(trayItems);
            SyncCheck(trayItems.Items.OfType<MenuItem>().Any(i => Equals(i.Header, L.T("开始新会议")))
                && trayItems.Items.OfType<MenuItem>().Any(i => Equals(i.Header, L.T("打开实时面板")) && i.IsEnabled),
                "The tray menu lost its explicit start or panel command.");

            foreach (var action in Enum.GetValues<TrayClickAction>())
            {
                settings.TrayAction = action;
                settings.Save();
                SyncCheck(AppSettings.Load().TrayAction == action, "The tray click choice was not saved.");
            }
            Save(main, folder, "desk-records-shared-choices", keepOpen: true);
            Save(panel, folder, "desk-panel-shared-choices", keepOpen: true);
            report.Add("PASS: 记录窗与实时面板共用分组/模型/待办；成功记忆经重读保留；翻译开关在记录窗、面板底部、托盘菜单一致并落盘；托盘三选一可保存。");
        }
        finally
        {
            panel.Close();
            main.Close();
            settings.LastNewMeeting = last;
            settings.TrayAction = tray;
            model.SetTranslation(translation);
            settings.Save();
            model.SelectNextMeetingGroup(null);
            model.Store.DeleteGroup(group.Id);
        }
    }

    private static void VerifyLibrarySearchAndFind(AppModel model, string folder, List<string> report)
    {
        var start = DateTime.UtcNow.AddHours(-3);
        var id = model.Store.Import(new Session
        {
            Title = "搜索验收会议", StartedAt = start, EndedAt = start.AddMinutes(5),
            Lines =
            [
                new() { Id = "s1", T = 1, Src = "逐字稿里说到蓝鲸方案。" },
                new() { Id = "s2", T = 8, Src = "蓝鲸方案下周评审，蓝鲸方案负责人待定。" },
            ],
            Cleaned = new() { Paragraphs = [new() { Lines = ["s1"], T = 1, Text = "整理稿专有词海豚计划。" }] },
        });
        var main = new MainWindow(model) { Width = 1304, Height = 842 };
        try
        {
            Prepare(main);
            var before = main.SessionList.Items.OfType<SessionGroupNode>().Sum(g => g.Count);
            // Composing text reaches the box as ImeProcessed: its Enter must not search.
            main.SearchBox.Text = "海豚计划";
            main.SearchBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.ImeProcessed)
                { RoutedEvent = Keyboard.KeyDownEvent });
            Pump(main.Dispatcher);
            SyncCheck(!main.SearchState.IsVisible && main.SessionList.Items.OfType<SessionGroupNode>().Sum(g => g.Count) == before,
                "An input-method keystroke or plain typing started a library search.");
            main.SearchBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Enter)
                { RoutedEvent = Keyboard.KeyDownEvent });
            List<SessionRow> Rows() => main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children).ToList();
            WaitFor(() => Rows().Count == 1 && Rows()[0].Id == id);
            SyncCheck(Rows()[0].Meta == L.F("命中：{0}", L.T("整理稿")), "A cleaned-only hit did not say which draft matched: " + Rows()[0].Meta);
            Save(main, folder, "desk-search-cleaned-hit", keepOpen: true);
            main.ClearLibrarySearch();
            Pump(main.Dispatcher);
            // The only hit is the meeting already on show, on another tab: submitting goes to the matching draft.
            main.PopulateTreeMenu(new ContextMenu(), Rows().Single(r => r.Id == id));
            main.TabNotes.IsChecked = true;
            main.SearchBox.Text = "海豚计划";
            _ = main.SubmitLibrarySearch();
            WaitFor(() => main.TabCleaned.IsChecked == true && main.SearchCount.Text == "1 / 1");
            main.ClearLibrarySearch();
            main.CloseFind();
            Pump(main.Dispatcher);
            main.OpenFind();
            main.FindBox.Text = "逐字稿里说到";
            Pump(main.Dispatcher);
            SyncCheck(main.SearchCount.Text == "0 / 0", "Text behind a folded original was counted: " + main.SearchCount.Text);
            main.CloseFind();

            var row = Rows().Single(r => r.Id == id);
            main.PopulateTreeMenu(new ContextMenu(), row);
            main.TabLines.IsChecked = true;
            main.OpenFind();
            main.FindBox.Text = "蓝鲸方案";
            Pump(main.Dispatcher);
            WaitFor(() => main.SearchCount.Text == "1 / 3");
            var enter = () => main.FindBox.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Enter)
                { RoutedEvent = Keyboard.KeyDownEvent });
            enter();
            SyncCheck(main.SearchCount.Text == "2 / 3" && main.TabLines.IsChecked == true, "Enter did not move within the draft on show.");
            Save(main, folder, "desk-find-transcript", keepOpen: true);
            main.TabCleaned.IsChecked = true;
            Pump(main.Dispatcher);
            WaitFor(() => main.SearchCount.Text == "0 / 0");
            SyncCheck(main.TabCleaned.IsChecked == true && main.FindBox.Text == "蓝鲸方案", "A draft without hits switched tab or lost the query.");
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Escape)
                { RoutedEvent = Keyboard.KeyDownEvent };
            main.FindBox.RaiseEvent(escape);
            SyncCheck(escape.Handled && !main.SearchNavigation.IsVisible, "Esc did not close the find bar first.");
            main.TabLines.IsChecked = true;
            main.SearchLibraryFor("蓝鲸方案");
            WaitFor(() => Rows().Count == 1);
            SyncCheck(main.SearchBox.Text == "蓝鲸方案", "Ctrl+Shift+F did not carry the query to the library search.");
            report.Add("PASS: 全库只在回车/按钮提交时检索，IME 处理键不触发；仅整理稿命中标注稿别；页内查找只在当前稿循环、零命中不跳页、Esc 先关查找。");
        }
        finally
        {
            main.Close();
            model.Store.Delete(id);
        }
    }

    /// A fixed made-up library: typing must cost no full-text work; the submitted search is timed.
    private static void VerifySearchAtScale(AppModel model, string folder, List<string> report)
    {
        const int Meetings = 400, LinesEach = 150;
        const string Needle = "麒麟里程碑";
        var ids = new List<string>();
        var start = DateTime.UtcNow.AddDays(-500);
        for (var m = 0; m < Meetings; m++)
        {
            var lines = Enumerable.Range(0, LinesEach).Select(i => new TranscriptLine
            {
                Id = $"b{m}-{i}", T = i * 4,
                Src = i == LinesEach - 1 && m % 40 == 0 ? $"最后确认{Needle}。" : $"第{m}场第{i}句，讨论接口联调、回归测试与上线排期的安排。",
                Dst = "We reviewed integration, regression testing and the release schedule.",
            }).ToList();
            ids.Add(model.Store.Import(new Session { Title = $"合成会议 {m}", StartedAt = start.AddDays(m), EndedAt = start.AddDays(m).AddMinutes(10), Lines = lines }));
        }
        var main = new MainWindow(model) { Width = 1304, Height = 842 };
        try
        {
            Prepare(main);
            Pump(main.Dispatcher);
            var shown = main.SessionList.Items.OfType<SessionGroupNode>().Sum(g => g.Count);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var slowest = 0d;
            for (var i = 1; i <= Needle.Length; i++)
            {
                clock.Restart();
                main.SearchBox.Text = Needle[..i];
                Pump(main.Dispatcher);
                slowest = Math.Max(slowest, clock.Elapsed.TotalMilliseconds);
            }
            // Long enough for any debounce to have fired.
            var idle = System.Diagnostics.Stopwatch.StartNew();
            while (idle.ElapsedMilliseconds < 600) { Pump(main.Dispatcher); Thread.Sleep(20); }
            SyncCheck(!main.SearchState.IsVisible && main.SessionList.Items.OfType<SessionGroupNode>().Sum(g => g.Count) == shown,
                "Typing started a full-text search of the library.");
            clock.Restart();
            _ = main.SubmitLibrarySearch();
            var returned = clock.Elapsed.TotalMilliseconds;
            WaitFor(() => main.SearchSummary.Text == L.F("「{0}」：{1} 场", Needle, Meetings / 40));
            var finished = clock.Elapsed.TotalMilliseconds;
            // What the removed as-you-type path computed on the UI thread for one query (computation only).
            clock.Restart();
            var former = model.Store.CaptureLibrary(includeSearchText: true).Meetings.Count(x => SessionSearch.Matches(x.Session, Needle));
            var formerMs = clock.Elapsed.TotalMilliseconds;
            SyncCheck(former == Meetings / 40, "The reference computation disagrees with the search.");
            report.Add(FormattableString.Invariant(
                $"MEASURED: 合成库 {Meetings} 场 × {LinesEach} 句（含译文）。逐字输入最慢一次界面处理 {slowest:F1} ms，未触发检索；提交调用返回 {returned:F1} ms，结果上屏 {finished:F0} ms（{Meetings / 40} 场命中）。参照：旧的界面线程同步匹配（仅计算，非旧版界面实测）单次 {formerMs:F0} ms。"));
        }
        finally
        {
            main.ClearLibrarySearch();
            main.Close();
            foreach (var id in ids) model.Store.Delete(id);
        }
    }

    /// Selects the n-th occurrence inside a read-only text box, as dragging over it would.
    private static void SelectIn(SelectableText box, string word, int occurrence = 0)
    {
        var found = new List<TextRange>();
        for (var at = box.Document.ContentStart; at != null && at.CompareTo(box.Document.ContentEnd) < 0; at = at.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (at.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
            var text = at.GetTextInRun(LogicalDirection.Forward);
            for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + 1, StringComparison.Ordinal))
                found.Add(new(at.GetPositionAtOffset(i)!, at.GetPositionAtOffset(i + word.Length)!));
        }
        box.Selection.Select(found[occurrence].Start, found[occurrence].End);
    }

    private static void VerifyDraftCorrections(AppModel model, string folder, List<string> report)
    {
        var project = model.Store.CreateGroup("校稿验收组");
        var start = DateTime.UtcNow.AddHours(-2);
        var id = model.Store.Import(new Session
        {
            Title = "双稿校对验收", StartedAt = start, EndedAt = start.AddMinutes(3),
            VoiceNames = new() { ["1"] = "金泽" },
            Lines =
            [
                new() { Id = "c1", T = 1, Src = "靖泽负责网关，网关周五修。", Voice = 1 },
                new() { Id = "c2", T = 9, Src = "压测报告周末给。", Voice = 1 },
            ],
            Cleaned = new()
            {
                Paragraphs =
                [
                    new()
                    {
                        Lines = ["c1"], T = 1, Text = "靖泽负责网关，网关周五修。",
                        SourceLines = [new("c1", "靖泽负责网关，网关周五修。", "靖泽负责网关，网关周五修。", null)],
                    },
                    new()
                    {
                        Lines = ["c2"], T = 9, Text = "压测报告周末给，压测完再发。",
                        SourceLines = [new("c2", "压测报告周末给。", "压测报告周末给。", null)],
                        Flags = [new() { Text = "压测" }, new() { Text = "压测", Start = 8 }],
                    },
                ],
            },
        }, project.Id);
        var main = new MainWindow(model) { Width = 1304, Height = 842 };
        try
        {
            Prepare(main);
            var row = main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children).Single(r => r.Id == id);
            main.PopulateTreeMenu(new ContextMenu(), row);
            main.TabLines.IsChecked = true;
            Pump(main.Dispatcher);
            SelectableText Box(string text) => SelectableText.Descendants(main.LinesList).First(b => Equals(b.Tag, "src")
                && ((LineVM)b.DataContext).Src == text);
            var line = Box("靖泽负责网关，网关周五修。");
            SelectIn(line, "靖泽");
            var menu = main.FillTextMenu(line);
            string Header(MenuItem item) => (string)item.Header;
            var headers = menu.Items.OfType<MenuItem>().Select(Header).ToArray();
            SyncCheck(headers.Contains(L.T("复制")) && headers.Contains(L.F("改正「{0}」…", "靖泽")) && headers.Contains(L.F("把「{0}」加入词库…", "靖泽"))
                && headers.Contains(L.T("编辑此句…")) && ReferenceEquals(line.ContextMenu, menu),
                "The selection menu lost copy, correct, add-to-glossary or the line commands: " + string.Join(",", headers));
            menu.PlacementTarget = line;
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            menu.Arrange(new Rect(menu.DesiredSize));
            SaveElement(menu, folder, "desk-selection-menu", Brushes.White);
            // Highlighting from the find bar must not change what the menu binds to.
            main.OpenFind();
            main.FindBox.Text = "网关";
            Pump(main.Dispatcher);
            SelectIn(line, "靖泽");
            SyncCheck(main.FillTextMenu(line).Items.OfType<MenuItem>().Any(i => Equals(i.Header, L.F("改正「{0}」…", "靖泽"))),
                "Find highlighting hid the selection from the menu.");
            main.CloseFind();
            Pump(main.Dispatcher);

            // Correct through the card: the confirmed name is offered, both drafts change, the word is saved apart.
            line = Box("靖泽负责网关，网关周五修。");
            SelectIn(line, "靖泽");
            var entry = new Button();
            entry.Click += (_, _) => main.CorrectSelection(line);
            DriveModal<DraftCorrectionWindow>(entry, card =>
            {
                SyncCheck(card.Sync.IsVisible && card.Sync.IsChecked == true && card.SaveWord.IsChecked != true,
                    "A unique match was not synced by default, or saving the word was pre-ticked.");
                var name = Elements<Button>(card).Single(b => Equals(b.Content, "金泽"));
                Click(name);
                card.SaveWord.IsChecked = true;
                card.UpdateLayout();
                SyncCheck(card.Replacement.Text == "金泽" && Equals(card.Scope.SelectedValue, project.Id),
                    "The confirmed name was not offered, or the project library was not preferred.");
                SaveElement((FrameworkElement)card.Content, folder, "desk-correction-card", Brushes.Gray);
                Click(card.Confirm);
            });
            var saved = model.Store.Get(id)!;
            SyncCheck(saved.Lines[0].Src == "金泽负责网关，网关周五修。" && saved.Cleaned!.Paragraphs[0].Text == "金泽负责网关，网关周五修。"
                && model.Glossary.TermsIn(project.Id).Any(t => t.Text == "金泽" && t.Misheard.Contains("靖泽"))
                && !model.Glossary.TermsIn(null).Any(t => t.Text == "金泽"),
                "The two drafts or the project glossary did not get the correction.");
            SyncCheck(main.CorrectionBar.IsVisible && main.CorrectionUndo.IsVisible, "No undo was offered after correcting.");
            Save(main, folder, "desk-correction-applied", keepOpen: true);
            Click(main.CorrectionUndo);
            saved = model.Store.Get(id)!;
            SyncCheck(saved.Lines[0].Src.StartsWith("靖泽", StringComparison.Ordinal) && saved.Cleaned!.Paragraphs[0].Text.StartsWith("靖泽", StringComparison.Ordinal)
                && model.Glossary.TermsIn(project.Id).Any(t => t.Text == "金泽"), "Undo did not restore both drafts or removed the glossary word.");

            // The same word twice in one line: the second occurrence is the one changed.
            Pump(main.Dispatcher);
            line = Box("靖泽负责网关，网关周五修。");
            SelectIn(line, "网关", occurrence: 1);
            var at = MainWindow.SelectionIn(line, "靖泽负责网关，网关周五修。");
            SyncCheck(at is { Start: 7, Length: 2 }, $"The second occurrence was not located: {at}.");
            entry = new Button();
            entry.Click += (_, _) => main.CorrectSelection(line);
            DriveModal<DraftCorrectionWindow>(entry, card =>
            {
                card.Replacement.Text = "网关组";
                card.UpdateLayout();
                if (card.Targets.Count > 0) card.Targets[^1].IsChecked = true;
                else card.Sync.IsChecked = false;
                Click(card.Confirm);
            });
            SyncCheck(model.Store.Get(id)!.Lines[0].Src == "靖泽负责网关，网关组周五修。", "The wrong occurrence was corrected.");

            // 待确认: a tag without a position and two matches never edits the first one; a positioned tag edits the second.
            main.TabCleaned.IsChecked = true;
            Pump(main.Dispatcher);
            SyncCheck(main.FlagsBtn.IsVisible && main.CleanedBtn.IsVisible && !main.NotesBtn.IsVisible && !main.TemplateBox.IsVisible,
                "The cleaned tab did not show just its own tools.");
            var untouched = model.Store.Get(id)!.Cleaned!.Paragraphs[1].Text;
            main.OpenFlag(id, 1, 0);
            SyncCheck(model.Store.Get(id)!.Cleaned!.Paragraphs[1].Text == untouched && main.CorrectionBar.IsVisible
                && !Application.Current.Windows.OfType<DraftCorrectionWindow>().Any(w => w.IsVisible),
                "An ambiguous tag without a position opened or changed the first occurrence.");
            Save(main, folder, "desk-flag-ambiguous", keepOpen: true);
            entry = new Button();
            entry.Click += (_, _) => main.OpenFlag(id, 1, 1);
            DriveModal<DraftCorrectionWindow>(entry, card =>
            {
                SyncCheck(card.Keep != null, "A tag did not offer to keep the word.");
                card.Replacement.Text = "压力测试";
                card.UpdateLayout();
                if (card.Targets.Count > 0) card.Targets[^1].IsChecked = true;
                else card.Sync.IsChecked = false;
                Click(card.Confirm);
            });
            var paragraph = model.Store.Get(id)!.Cleaned!.Paragraphs[1];
            SyncCheck(paragraph.Text == "压测报告周末给，压力测试完再发。" && paragraph.Flags is [{ Start: null or 0 }],
                "The positioned tag did not correct exactly the second occurrence: " + paragraph.Text);
            entry = new Button();
            entry.Click += (_, _) => main.OpenFlag(id, 1, 0);
            DriveModal<DraftCorrectionWindow>(entry, card => Click(card.Keep!));
            SyncCheck(model.Store.Get(id)!.Cleaned!.Paragraphs[1] is { Text: "压测报告周末给，压力测试完再发。", Flags: null },
                "Keeping the word did not just clear its tag.");

            // A glossary failure keeps the text change and offers a retry.
            SelectableText Cleaned() => SelectableText.Descendants(main.CleanedHost).First(b => Equals(b.Tag, 1));
            Pump(main.Dispatcher);
            var body = Cleaned();
            SelectIn(body, "报告");
            var preview = model.Store.PreviewDraftCorrection(id, new(MeetingDraft.Cleaned, paragraph.Text, 2, 2, ParagraphIndex: 1));
            main.ApplyCorrection(id, preview!, "报告", new("简报", null, false, true, "missing-project", "报告"));
            SyncCheck(model.Store.Get(id)!.Cleaned!.Paragraphs[1].Text == "压测简报周末给，压力测试完再发。" && main.CorrectionRetry.IsVisible,
                "A glossary failure lost the text change or did not offer a retry.");
            // Whole-meeting replacement is one store edit: translations are marked out of date, not redone.
            model.Store.Mutate(id, m => m.Lines[1].Dst = "Load test report this weekend.");
            SyncCheck(model.CorrectMeeting(id, "压测", "压力测试") == 1 && model.Store.Get(id)!.Lines[1] is
                { Src: "压力测试报告周末给。", TranslationStale: true, Dst: "Load test report this weekend." },
                "Whole-meeting correction did not keep the translation and mark it out of date.");

            // Two places in one paragraph: each choice marks its own occurrence, for eyes and screen readers.
            var twice = model.Store.Import(new Session
            {
                StartedAt = start, EndedAt = start.AddMinutes(1),
                Lines = [new() { Id = "d1", T = 1, Src = "网管负责网管系统。" }],
                Cleaned = new() { Paragraphs = [new() { Lines = ["d1"], T = 1, Text = "网管负责网管系统。",
                    SourceLines = [new("d1", "网管负责网管系统。", "网管负责网管系统。", null)] }] },
            }, project.Id);
            var shown = model.Store.PreviewDraftCorrection(twice, new(MeetingDraft.Transcript, "网管负责网管系统。", 4, 2, LineId: "d1"))!;
            var card = new DraftCorrectionWindow(model, twice, shown, "网管") { Owner = main };
            Prepare(card);
            var names = card.Targets.Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
            SyncCheck(names.Length >= 3 && names[0].Contains("【网管】负责", StringComparison.Ordinal) && names[1].Contains("负责【网管】", StringComparison.Ordinal)
                && names[0] != names[1], "Repeated words were offered without saying which is which: " + string.Join(" | ", names));
            card.Replacement.Text = "网关";
            card.UpdateLayout();
            SaveElement((FrameworkElement)card.Content, folder, "desk-correction-candidates", Brushes.Gray);
            card.Close();
            model.Store.Delete(twice);
            report.Add("PASS: 整场改正走存储接口、译文保留并标记过期；重复词候选标明第几处并高亮（读屏同样区分）。");
            report.Add("PASS: 划词菜单绑定所在字段（含查找高亮后）；本场人名为候选；唯一对应默认同步两稿、撤销恢复且保留词条；同词取第二处；待确认缺位置且重复不改、有 Start 只改第二处、保留原词只消标签；词库失败保留正文并可重试。");
        }
        finally
        {
            main.Close();
            model.Store.Delete(id);
            model.Store.DeleteGroup(project.Id);
        }
    }

    private static void VerifyLivePanelSpeakers(AppModel model, string folder, List<string> report)
    {
        var start = DateTime.UtcNow.AddHours(-1);
        var id = model.Store.Import(new Session
        {
            Title = "发言人验收", StartedAt = start, EndedAt = start.AddMinutes(1), VoiceNames = new() { ["1"] = "李雷" },
            Lines =
            [
                new() { Id = "p1", T = 1, Src = "第一位先说登录模块的进展。", Voice = 1 }, new() { Id = "p2", T = 2, Src = "第二位接着说支付接口。", Voice = 2 },
                new() { Id = "p3", T = 3, Src = "第二位补充退款流程的排期。", Voice = 2 }, new() { Id = "p4", T = 4, Src = "第一位确认周五前完成。", Voice = 1 },
            ],
        });
        var panel = new NotesWindow(model);
        SpeakersWindow? manager = null;
        var hidden = model.Settings.HideFromCaptures;
        try
        {
            model.Settings.HideFromCaptures = true;
            panel.Preview(id, notesTab: false);
            Prepare(panel);
            SyncCheck(panel.SpeakersBtn.IsVisible && panel.SpeakersCount.Text == "2" && panel.SpeakersLabel.IsVisible,
                "The panel has no explicit, labelled speaker entry.");
            double LeftOf(FrameworkElement element) => element.TranslatePoint(new Point(), panel).X;
            SyncCheck(LeftOf(panel.TranslateSwitch) < LeftOf(panel.RecordsBtn), "Translation is not at the lower left of the panel.");
            var width = panel.Width;
            panel.Width = panel.MinWidth;
            panel.UpdateLayout();
            Pump(panel.Dispatcher);
            SyncCheck(panel.SpeakersBtn.IsVisible && !panel.SpeakersLabel.IsVisible && panel.SpeakersBtn.ToolTip != null,
                "The narrow panel did not fall back to the icon with its tooltip.");
            Save(panel, folder, "desk-panel-speakers-narrow", keepOpen: true);
            panel.Width = width;
            panel.UpdateLayout();
            manager = panel.OpenSpeakers(id, offscreen: true);
            Pump(panel.Dispatcher);
            var source = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(manager!);
            SyncCheck(GetWindowDisplayAffinity(source.Handle, out var affinity) && affinity is 0x11 or 0x1,
                "The speaker editor opened from the panel was not kept out of captures.");
            model.Settings.HideFromCaptures = false;
            panel.ApplyCapturable();
            SyncCheck(GetWindowDisplayAffinity(source.Handle, out affinity) && affinity == 0, "Turning hiding off did not reach the open speaker editor.");
            model.Settings.HideFromCaptures = true;
            panel.ApplyCapturable();
            SyncCheck(GetWindowDisplayAffinity(source.Handle, out affinity) && affinity is 0x11 or 0x1, "Turning hiding back on did not reach the open speaker editor.");
            // The same name on a second voice renames it only: merging stays its own action.
            model.RenameVoice(id, 2, "李雷");
            var session = model.Store.Get(id)!;
            SyncCheck(session.Lines.Select(l => l.Voice).Distinct().Count() == 2, "A matching name merged two speakers.");
            Save(panel, folder, "desk-panel-speakers", keepOpen: true);
            panel.ShowStandby(null, offscreen: true);
            Pump(panel.Dispatcher);
            SyncCheck(!manager!.IsVisible, "The speaker editor stayed open after the meeting left the panel.");
            report.Add("PASS: 实时面板有显式发言人入口；编辑窗遵循共享隐藏；同名只改名不合并；换场/清空时编辑窗关闭。");
        }
        finally
        {
            manager?.Close();
            panel.Close();
            model.Settings.HideFromCaptures = hidden;
            model.Store.Delete(id);
        }
    }

    private static void VerifyRealtimeSettings(AppModel model, string folder, List<string> report)
    {
        var custom = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var soniox = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.OpenAi, "en", "desk-file-model", "http://127.0.0.1:19571/v1")
            { PresetId = RemoteAsrPresets.Custom }, null), "Could not seed the isolated file service.");
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.Soniox, "en", SonioxRecognizer.DefaultModel), "isolated-desk-soniox"),
            "Could not seed the isolated Soniox service.");
        var settings = new SettingsWindow(model);
        try
        {
            Prepare(settings);
            settings.Pages.SelectedItem = settings.AsrPage;
            settings.PreviewAsrProvider(RemoteAsrPresets.Custom);
            Pump(settings.Dispatcher);
            var live = settings.AsrLibraryEditor(RemoteAsrPresets.Custom)!;
            SyncCheck(live.Segmented.IsChecked == true && !live.Continuous.IsEnabled, "A file-only service offered continuous sending.");
            live.Protocol.SelectedItem = live.Protocol.Items.Cast<ComboBoxItem>().Single(i => Equals(i.Tag, RealtimeAsrProtocol.OpenAiRealtime));
            Pump(settings.Dispatcher);
            SyncCheck(live.Continuous.IsChecked == true && !live.Segmented.IsEnabled && !live.ModelCut.IsEnabled && live.LocalCut.IsChecked == true,
                "OpenAI Realtime did not offer exactly continuous sending with local sentence breaks.");
            live.Address.Text = "ws://127.0.0.1:19580/v1/realtime";
            live.ModelName.Text = "any-model-id";
            SyncCheck(!live.Save.IsEnabled, "A new live address could be saved without its own key.");
            live.Key.Password = "isolated-desk-live";
            SyncCheck(live.Apply(), "The live setup was not saved: " + live.Status.Text);
            var saved = AppSettings.Load().GetRealtimeAsrProfile(custom);
            SyncCheck(saved.Protocol == RealtimeAsrProtocol.OpenAiRealtime && saved.Model == "any-model-id" && saved.IsReady()
                && model.IsAsrChoiceReady(custom, AsrScene.Realtime), "The live setup did not reload as ready.");
            live.BringIntoView();
            Save(settings, folder, "desk-settings-openai-realtime", keepOpen: true);

            // A custom Soniox address with local segmentation: readiness and destination follow the live profile.
            settings.PreviewAsrProvider(AsrBackends.Soniox);
            Pump(settings.Dispatcher);
            var own = settings.AsrLibraryEditor(AsrBackends.Soniox)!;
            SyncCheck(own.Segmented.IsEnabled && own.Continuous.IsEnabled, "Soniox did not offer both ways of sending.");
            own.Address.Text = "ws://127.0.0.1:19581/transcribe-websocket";
            own.Segmented.IsChecked = true;
            own.Key.Password = "isolated-desk-custom-soniox";
            SyncCheck(own.Apply(), "The custom Soniox setup was not saved: " + own.Status.Text);
            var profile = model.Settings.GetRealtimeAsrProfile(soniox);
            SyncCheck(profile.Mode == RealtimeAsrMode.LocalSegmentation && profile.Destination == "ws://127.0.0.1:19581/transcribe-websocket"
                && model.IsAsrChoiceReady(soniox, AsrScene.Realtime) && model.LiveProfile(soniox) != null
                && AsrChoicePicker.ModelNameOf(model, soniox).Contains(profile.Model, StringComparison.Ordinal),
                "Custom Soniox with local segmentation is not ready on its own address.");
            own.Continuous.IsChecked = true;
            own.ModelCut.IsChecked = true;
            SyncCheck(own.Apply() && model.Settings.GetRealtimeAsrProfile(soniox).Mode == RealtimeAsrMode.ContinuousModel, "Model sentence breaks were not saved.");
            own.BringIntoView();
            Save(settings, folder, "desk-settings-soniox-realtime", keepOpen: true);

            // Replacing the live key, or going back to file transcription, retires the old key only after saving.
            var first = model.Settings.GetRealtimeAsrProfile(custom).Credential!.KeyId;
            settings.PreviewAsrProvider(RemoteAsrPresets.Custom);
            Pump(settings.Dispatcher);
            live = settings.AsrLibraryEditor(RemoteAsrPresets.Custom)!;
            live.Key.Password = "isolated-desk-live-2";
            SyncCheck(live.Apply(), "The replacement live key was not saved.");
            var second = model.Settings.GetRealtimeAsrProfile(custom).Credential!.KeyId;
            SyncCheck(first != second && AIKey.Read(first) == null && AIKey.Read(second) != null, "The replaced live key was left behind.");
            live.Protocol.SelectedItem = live.Protocol.Items.Cast<ComboBoxItem>().Single(i => Equals(i.Tag, RealtimeAsrProtocol.FileOrLocal));
            SyncCheck(live.Apply() && AIKey.Read(second) == null, "Going back to file transcription left the live key.");
            live.Protocol.SelectedItem = live.Protocol.Items.Cast<ComboBoxItem>().Single(i => Equals(i.Tag, RealtimeAsrProtocol.OpenAiRealtime));
            live.Address.Text = "ws://127.0.0.1:19580/v1/realtime";
            live.ModelName.Text = "any-model-id";
            live.Key.Password = "isolated-desk-live-3";
            SyncCheck(live.Apply(), "The live setup was not restored.");

            // Deleting the service used last time resets that model and keeps the group and Todo choice.
            var remembered = model.Settings.LastNewMeeting;
            SyncCheck(model.Settings.TryRememberNewMeeting(new("kept-group", custom, true)), "Could not seed the remembered model.");

            // Deleting a service removes its live setup and its own key, and nothing else.
            var keyId = model.Settings.GetRealtimeAsrProfile(custom).Credential!.KeyId;
            var other = model.Settings.GetRealtimeAsrProfile(soniox).Credential!.KeyId;
            SyncCheck(model.TryDeleteAsrProvider(AsrBackends.OpenAi, RemoteAsrPresets.Custom), "The file service was not deleted.");
            var reopened = AppSettings.Load();
            SyncCheck(reopened.GetRealtimeAsrProfile(custom).Protocol == RealtimeAsrProtocol.FileOrLocal
                && reopened.RealtimeAsrProfiles?.ContainsKey(custom) != true && AIKey.Read(keyId) == null
                && AIKey.Read(other) != null && reopened.GetRealtimeAsrProfile(soniox).Mode == RealtimeAsrMode.ContinuousModel,
                "Deleting one service left its live setup or key, or touched another's.");
            SyncCheck(reopened.LastNewMeeting is { Project: "kept-group", IncludeInTodoCenter: true } reset
                && reset.AsrChoice != custom && AppSettings.AsrChoiceLocalModel(reset.AsrChoice) != null,
                "Deleting a service kept it as the remembered model, or lost group and Todo.");
            model.Settings.LastNewMeeting = remembered;

            // A live-only service (no file configuration) is listed and can be removed.
            var groq = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Groq);
            var liveOnly = model.Settings.GetRealtimeAsrProfile(groq) with
            {
                Protocol = RealtimeAsrProtocol.OpenAiRealtime, Address = "ws://127.0.0.1:19582/v1/realtime", Model = "live-only",
                Mode = RealtimeAsrMode.ContinuousLocal,
            };
            var binding = liveOnly.CreateCredentialBinding()!;
            SyncCheck(AIKey.Save(binding.KeyId, "isolated-desk-live-only")
                && model.TrySetRealtimeAsrProfile(groq, liveOnly with { Credential = binding }), "Could not seed a live-only service.");
            var listing = new SettingsWindow(model);
            Prepare(listing);
            listing.Pages.SelectedItem = listing.AsrPage;
            listing.PreviewAsrProvider(RemoteAsrPresets.Groq);
            Pump(listing.Dispatcher);
            SyncCheck(Elements<TextBlock>(listing).Any(t => t.Text.Contains("live-only", StringComparison.Ordinal)),
                "A live-only service was missing from the configured list.");
            listing.Close();
            SyncCheck(model.TryDeleteAsrProvider(AsrBackends.OpenAi, RemoteAsrPresets.Groq) && AIKey.Read(binding.KeyId) == null
                && AppSettings.Load().RealtimeAsrProfiles?.ContainsKey(groq) != true, "The live-only service could not be deleted cleanly.");

            // Refinement readiness is one rule: a built-in service with an empty model box is offered and captured.
            var (refine, transcribe) = (model.Settings.RefineWithRemoteAsr, model.Settings.AsrTranscribeChoice);
            SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.DeepSeek, "auto"), "isolated-desk-deepseek"), "Could not seed DeepSeek.");
            model.Settings.RefineWithRemoteAsr = true;
            model.Settings.AsrTranscribeChoice = AppSettings.RemoteAsrChoice(AsrBackends.DeepSeek);
            var local = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
            model.SelectNextMeetingModel(local);
            var offer = model.OfferRefinement();
            SyncCheck(offer != null, "A built-in refinement service was not offered.");
            model.GrantRefinement(true);
            SyncCheck(model.CaptureMeetingRefinement(local, null, null, model.ConfirmGrantedRefinement) != null,
                "The offered permission did not produce refinement.");
            model.GrantRefinement(false);
            SyncCheck(model.CaptureMeetingRefinement(local, null, null, model.ConfirmGrantedRefinement) == null,
                "Refinement ran without this meeting's permission.");
            (model.Settings.RefineWithRemoteAsr, model.Settings.AsrTranscribeChoice) = (refine, transcribe);
            model.TryDeleteAsrProvider(AsrBackends.DeepSeek, AsrBackends.DeepSeek);
            report.Add("PASS: 替换实时 Key 或切回文件接口后旧 Key 清除；删除服务重置记忆模型并保留分组/待办；仅实时配置的服务可列出删除；云精修提供与执行同一就绪条件，未授权不执行。");
            report.Add("PASS: 文件接口只能按句；OpenAI Realtime 仅连续+本地断句且需独立 Key；自定义 Soniox 地址本地切分按实时配置就绪并用其地址；模型断句可保存；删除服务重读后实时配置与专属 Key 清除，其他保留。");
        }
        finally
        {
            settings.Close();
            model.TryDeleteAsrProvider(AsrBackends.Soniox, AsrBackends.Soniox);
        }
    }
}
