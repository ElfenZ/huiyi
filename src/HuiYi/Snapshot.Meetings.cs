using HuiYi.Localization;
using HuiYi.Speech;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static async Task VerifyNotesStayWithMeeting(AppModel model, string folder)
    {
        const string previousNotes = "Previous meeting draft";
        const string currentNotes = "New meeting draft";
        var store = model.Store;
        var start = DateTime.UtcNow.AddMinutes(-10);
        var previous = store.Import(new Session { Title = "Previous meeting", StartedAt = start,
            EndedAt = start.AddMinutes(1), Lines = [new() { Src = "Fixture" }] });
        var group = store.CreateGroup("Notes switching check");
        var main = new MainWindow(model);
        string? liveId = null;
        long searchMs;
        try
        {
            Prepare(main);
            var previousRow = main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children)
                .Single(r => r.Id == previous);
            main.PopulateTreeMenu(new ContextMenu(), previousRow);
            main.ShowTab(notes: true);
            FocusManager.SetFocusedElement(main, main.UserNotesBox);
            SyncCheck(main.UserNotesBox.IsFocused, "The previous meeting's notes did not get focus.");
            main.UserNotesBox.Text = previousNotes;

            // Begin on a worker as a listen started elsewhere would. The normal store event and
            // throttled list refresh, not a manual selection event, open the new session.
            liveId = await Task.Run(() =>
            {
                var meeting = store.Begin(group.Id);
                store.SetUserNotes(meeting.Id, currentNotes);
                return meeting.Id;
            });
            bool LiveIsSelected() => main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children)
                .Any(r => r.Id == liveId && r.IsSelected);
            for (var i = 0; i < 30 && !LiveIsSelected(); i++) await Task.Delay(100);
            SyncCheck(LiveIsSelected(), "The background recording was not auto-selected.");
            SyncCheck(main.UserNotesBox.Text == currentNotes, "The new meeting displayed the previous meeting's draft.");
            FocusManager.SetFocusedElement(main, main.SearchBox);
            SyncCheck(!main.UserNotesBox.IsFocused, "The notes box did not lose focus.");
            SyncCheck(store.Get(previous)?.UserNotes == previousNotes && store.Get(liveId)?.UserNotes == currentNotes,
                "Losing focus after a new recording changed which meeting owned the notes.");
            var search = System.Diagnostics.Stopwatch.StartNew();
            main.SearchBox.Text = "Fixture";
            _ = main.SubmitLibrarySearch();
            for (var i = 0; i < 30 && LiveIsSelected(); i++) await Task.Delay(100);
            SyncCheck(!LiveIsSelected() && main.TitleBox.Text == "Previous meeting", "Full-text search did not return the previous meeting.");
            searchMs = search.ElapsedMilliseconds;
        }
        finally
        {
            main.Close();
            if (liveId != null) store.End(); // The empty live fixture is discarded by End().
            store.Delete(previous);
            store.DeleteGroup(group.Id);
        }
        SyncCheck(store.Get(previous) == null && store.Get(liveId!) == null && !store.HasGroup(group.Id),
            "The meeting-switch check left data in the demo library.");
        File.WriteAllText(Path.Combine(folder, "notes-meeting-switch-verification.txt"),
            "PASS: focused notes editing, background recording selection, loss of focus, and separate note ownership. " +
            $"Demo library search updated the list in {searchMs} ms after submission.");
    }

    private static void VerifyMeetingMultiSelection(AppModel model, string folder)
    {
        var store = model.Store;
        var first = store.CreateGroup("多选演示甲");
        var hidden = store.CreateGroup("多选演示折叠组");
        var last = store.CreateGroup("多选演示乙");
        string Add(SessionGroup group, string name)
        {
            var now = DateTime.UtcNow;
            var id = store.Import(new Session { Id = "multi-" + Guid.NewGuid().ToString("N"), Title = name,
                StartedAt = now.AddMinutes(-5), EndedAt = now.AddMinutes(-4), Lines = [new() { Src = name }],
                Notes = new() { Todos = [new() { Text = "Snapshot todo: " + name }] } });
            store.MoveToGroup(id, group.Id);
            return id;
        }
        var a = Add(first, "多选演示：甲");
        var b = Add(last, "多选演示：乙");
        var folded = Add(hidden, "多选演示：折叠会议");
        var live = store.Begin(first.Id).Id;
        var main = new MainWindow(model);
        try
        {
            Prepare(main);
            IEnumerable<SessionGroupNode> Groups() => main.SessionList.Items.OfType<SessionGroupNode>();
            IEnumerable<SessionRow> Rows() => Groups().SelectMany(g => g.Children);
            SessionRow Row(string id) => Rows().Single(r => r.Id == id);
            void Selected(params string[] expected) => SyncCheck(expected.ToHashSet().SetEquals(Rows().Where(r => r.IsMultiSelected).Select(r => r.Id)),
                "Meeting multiselection did not match the expected IDs.");
            void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            ContextMenu Batch()
            {
                var menu = new ContextMenu();
                SyncCheck(main.PopulateTreeMenu(menu, Row(a)), "No batch context menu.");
                SyncCheck(menu.Items[0] is MenuItem { IsEnabled: false } heading && Equals(heading.Header, L.F("已选 {0} 场", 2))
                    && menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, L.F("合并已选的 {0} 场会议…", 2))),
                    "Batch actions or count did not match.");
                return menu;
            }
            Groups().Single(g => g.Id == "").IsExpanded = false;
            Groups().Single(g => g.Id == hidden.Id).IsExpanded = false;
            // Every group now starts folded; open the two the Shift check spans.
            Groups().Single(g => g.Id == first.Id).IsExpanded = true;
            Groups().Single(g => g.Id == last.Id).IsExpanded = true;
            main.UpdateLayout();
            var single = new ContextMenu();
            main.PopulateTreeMenu(single, Row(a));
            var detail = main.TitleBox.Text;
            SyncCheck(main.ApplyMeetingSelection(Row(b), ModifierKeys.Control), "Ctrl-click did not claim the row.");
            Selected(a, b);
            main.ApplyMeetingSelection(Row(b), ModifierKeys.Control);
            Selected(a);
            main.ApplyMeetingSelection(Row(a), ModifierKeys.Shift);
            Selected(a, b);
            main.ApplyMeetingSelection(Row(live), ModifierKeys.Control);
            Selected(a, b);
            SyncCheck(main.TitleBox.Text == detail && !Row(folded).IsMultiSelected, "Multiselect switched the details or included a folded row.");
            // The bottom fixture can be outside the virtualized viewport at high interface zoom.
            var meetingScroll = Descendants(main.SessionList).OfType<ScrollViewer>().First();
            meetingScroll.ScrollToBottom();
            main.UpdateLayout();
            Descendants(main.SessionList).OfType<TreeViewItem>().Single(item => ReferenceEquals(item.DataContext, Row(b))).BringIntoView();
            Save(main, folder, "records-multiselect", keepOpen: true);
            SyncCheck(!main.ApplyMeetingSelection(Row(a), ModifierKeys.None), "Ordinary click was intercepted.");
            Selected();
            main.ApplyMeetingSelection(Row(b), ModifierKeys.Control);
            var escape = new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, Key.Escape)
                { RoutedEvent = Keyboard.KeyDownEvent };
            main.RaiseEvent(escape);
            Selected();
            SyncCheck(escape.Handled, "Escape was not handled.");
            main.ApplyMeetingSelection(Row(b), ModifierKeys.Control);
            VerifyMeetingBatchTodos(model, main, a, b, folded, Batch, folder);
            Selected(a, b);
            var move = (MenuItem)Batch().Items[1];
            Click(move.Items.OfType<MenuItem>().Single(item => item.Header is TextBlock label && label.Text == last.Name));
            SyncCheck(store.GroupOf(a) == last.Id && store.GroupOf(b) == last.Id && Groups().Single(g => g.Id == last.Id).Count == 2,
                "Batch move did not update the store and displayed group count.");
            Selected(a, b);
            Click((MenuItem)Batch().Items[2]);
            SyncCheck(store.IsArchived(a) && store.IsArchived(b) && !Rows().Any(r => r.Id == a || r.Id == b), "Batch archive did not update the active list.");
            Selected();
            main.MergeModeBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            main.UpdateLayout();
            var row = Row(folded);
            Groups().Single(g => g.Id == hidden.Id).IsExpanded = true;
            main.UpdateLayout();
            SyncCheck(!main.ApplyMeetingSelection(row, ModifierKeys.Control) && row.CheckVisibility == Visibility.Visible
                && Row(live).CheckVisibility == Visibility.Collapsed, "Multiselect interfered with merge-mode checkboxes.");
            var checkbox = Descendants(main.SessionList).OfType<CheckBox>().Single(c => ReferenceEquals(c.DataContext, row));
            checkbox.IsChecked = true;
            checkbox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            SyncCheck(row.IsChecked && main.MergeCountText.Text == L.F("已选 {0} 场", 1), "Existing merge checkbox did not update its count.");
            File.WriteAllText(Path.Combine(folder, "records-multiselect-verification.txt"),
                "PASS: Ctrl toggle, Shift across expanded groups, folded and live exclusion, details unchanged, plain click, Escape, batch menu/count, move/list counts, archive/list pruning, and existing merge checkbox.");
        }
        finally
        {
            main.Close();
            store.End();
            foreach (var id in new[] { a, b, folded }) store.Delete(id);
            foreach (var group in new[] { first, hidden, last }) store.DeleteGroup(group.Id);
        }
    }

    private static void VerifyMeetingBatchTodos(AppModel model, MainWindow main, string a, string b, string folded,
        Func<ContextMenu> batch, string folder)
    {
        var store = model.Store;
        var defaultChoice = model.Settings.IncludeNewMeetingsInTodoCenter;
        var savedDefault = AppSettings.Load().IncludeNewMeetingsInTodoCenter;
        // An unsaved pick for the next meeting, which the batch below must leave alone.
        var draft = !model.NextMeetingTodos;
        main.ListenTodos.IsChecked = draft;
        var baseCount = TodoCenter.CountIncludedPending(store);
        var notes = store.Get(a)!.Notes;
        var todos = new TodoCenterWindow(model, _ => { });
        var messages = new List<string>();
        void Observe(string message) => messages.Add(message);
        model.Toast += Observe;
        try
        {
            Prepare(todos);
            todos.Query.Text = "Snapshot todo:";
            void Click(string key) => batch().Items.OfType<MenuItem>().Single(item => Equals(item.Header, L.T(key)))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            void CheckState(bool? expectedA, bool? expectedB, int pending)
            {
                main.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                var reopened = new SessionStore();
                var badge = L.T("待办中心") + " · " + L.F("{0} 项待完成", baseCount + pending);
                SyncCheck(reopened.Get(a) is { } reopenedA && reopenedA.IncludeInTodoCenter == expectedA
                    && reopened.Get(b) is { } reopenedB && reopenedB.IncludeInTodoCenter == expectedB
                    && reopened.Get(folded) is { IncludeInTodoCenter: null }
                    && store.Get(a)?.IncludeInTodoCenter == expectedA && store.Get(b)?.IncludeInTodoCenter == expectedB,
                    "Batch participation state did not survive reload, or a non-selected record changed.");
                SyncCheck(main.MeetingTodos.IsChecked == (expectedA == true) && todos.Rows.Items.Count == pending
                    && (baseCount + pending == 0 ? main.TodoBadge.Visibility == Visibility.Collapsed
                        : System.Windows.Automation.AutomationProperties.GetName(main.TodoButton) == badge),
                    "The detail toggle, sidebar badge or open Todo Center did not follow the saved batch.");
                SyncCheck(ReferenceEquals(store.Get(a)!.Notes, notes) && model.Settings.IncludeNewMeetingsInTodoCenter == defaultChoice
                    && AppSettings.Load().IncludeNewMeetingsInTodoCenter == savedDefault && main.ListenTodos.IsChecked == draft,
                    "Batch participation changed notes or the new-meeting default/draft.");
            }
            CheckState(null, null, 0);
            var menu = batch();
            DesktopTheme.Attach(menu);
            menu.Resources[typeof(MenuItem)] = main.FindResource("DesktopRecordMenuItem");
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            menu.Arrange(new Rect(menu.DesiredSize));
            SaveElement(menu, folder, "records-todo-batch-menu", main.Background,
                ((System.Windows.Media.ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX);
            using (File.Open(Path.Combine(store.SessionFolder(b), "session.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Click("加入待办中心");
            CheckState(true, null, 1);
            var feedback = new[] { L.F("已加入待办中心：{0} 场会议。", 1),
                L.F("{0} 场会议未保存。请确认会议仍可操作、文件可写后重试。", 1), "• " + store.Get(b)!.Title };
            SyncCheck(main.LibraryError.IsVisible && main.LibraryError.Text == string.Join("\n", feedback) && messages.Count == 0,
                "Partial batch save did not report the exact saved count and failed meeting.");
            Save(main, folder, "records-todo-batch-partial", keepOpen: true);

            todos.UpdateLayout();
            var done = Descendants(todos.Rows).OfType<CheckBox>().Single(check => check.Name == "RowDone");
            using (File.Open(Path.Combine(store.SessionFolder(a), "session.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                done.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
                done.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }
            SyncCheck(done.IsChecked == false && todos.Feedback.IsVisible && todos.Feedback.Text == L.T("请检查会议文件是否可写，然后重试。"),
                "The single Todo Center completion did not restore its checkbox and report the failed save.");
            Save(todos, folder, "records-todo-single-save-failure", keepOpen: true);
            CheckState(true, null, 1);

            Click("移出待办中心");
            CheckState(false, false, 0);
            SyncCheck(messages.Last() == L.F("已移出待办中心：{0} 场会议。", 2) && !main.LibraryError.IsVisible,
                "Batch removal did not count the legacy record or clear the previous failure.");
            Click("加入待办中心");
            CheckState(true, true, 2);
            Click("加入待办中心");
            SyncCheck(messages.Last() == L.F("{0} 场会议无需更改。", 2), "Already included meetings were reported as new saves.");
            File.WriteAllText(Path.Combine(folder, "records-todo-batch-verification.txt"),
                "PASS: legacy null starts hidden, one locked meeting produces exact partial feedback, detail/badge/open list follow committed saves, single to-do completion rolls back on failure, explicit removal persists false even from null, and notes/default are preserved.");
        }
        finally
        {
            model.Toast -= Observe;
            todos.Close();
        }
    }

    private static async Task VerifyMeetingMergeUi(AppModel model, string folder)
    {
        var sessions = model.Store.All.Where(s => s.EndedAt != null && s.Lines.Count > 0).Take(2).ToArray();
        var settings = model.Settings;
        var local = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
        var cloud = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var saved = (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice, settings.WindowsOpenAiSlots, settings.RefineWithRemoteAsr);
        const string initial = "http://127.0.0.1:19571/v1";
        const string changed = "http://127.0.0.1:19572/v1";
        settings.AsrRealtimeChoice = local;
        settings.AsrTranscribeChoice = cloud;
        settings.WindowsOpenAiSlots = new() { [RemoteAsrPresets.Custom] = new(initial, "snapshot-model", "auto") };
        settings.RefineWithRemoteAsr = true;
        try
        {
            var approvals = 0;
            var dispatched = 0;
            Recognized Dispatch(AppModel.CloudAsrRoute route, float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
            {
                SyncCheck(route.CredentialDestination == initial + "/audio/transcriptions" && route.Model == "snapshot-model", "Refinement route was not frozen");
                dispatched++;
                return new("Refined", "en");
            }
            SyncCheck(model.CaptureMeetingRefinement(local, sessions[0].Id, null, message =>
            {
                approvals++;
                SyncCheck(message.Contains(initial) && message.Contains("snapshot-model"), "Refinement confirmation omitted the destination/model");
                return false;
            }, Dispatch) == null && approvals == 1 && dispatched == 0, "Refused refinement produced an uploader");
            SyncCheck(model.CaptureMeetingRefinement(cloud, null, null, _ => throw new InvalidOperationException()) == null,
                "Remote live recognition incorrectly enabled refinement");
            var confirmed = model.CaptureMeetingRefinement(local, null, null, _ =>
            {
                settings.WindowsOpenAiSlots[RemoteAsrPresets.Custom] = new(changed, "different-model", "en");
                return true;
            }, Dispatch);
            SyncCheck(confirmed != null, "Accepted refinement did not produce an uploader");
            settings.AsrTranscribeChoice = local;
            settings.RefineWithRemoteAsr = false;
            SyncCheck((await confirmed!([0.1f], CancellationToken.None))?.Text == "Refined" && dispatched == 1,
                "Queued refinement did not keep its original authorization after settings changed");
            settings.RefineWithRemoteAsr = true;
            settings.AsrTranscribeChoice = cloud;
            settings.WindowsOpenAiSlots[RemoteAsrPresets.Custom] = new(initial, "snapshot-model", "auto");

            var window = new SettingsWindow(model);
            window.Width = window.MinWidth;
            Prepare(window);
            window.AsrScenesHost.BringIntoView();
            Save(window, folder, "merge-settings-refinement", keepOpen: true);
            window.AsrLibraryHost.BringIntoView(new Rect(0, 0, window.AsrLibraryHost.ActualWidth, 165));
            Save(window, folder, "merge-settings-model-library");

            var main = new MainWindow(model);
            if (ReadingScale.Interface.Factor >= 1.5) main.Width = main.MinWidth;
            Prepare(main);
            main.ShowTab(notes: false);
            Save(main, folder, "merge-records-resume-and-insert", keepOpen: true);
            main.MergeModeBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Save(main, folder, "merge-records-selection", keepOpen: true);
            var zoom = ((System.Windows.Media.ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX;
            SaveElement(main.SidebarTools, folder, "merge-sidebar-listen", main.Background, zoom);
            main.Close();

            var mergeIds = sessions.Select(s => s.Id).ToArray();
            var mergePreview = model.Store.ComputeMergePreview(mergeIds);
            Save(new MergeSessionsWindow(mergePreview, hasAiKey: false), folder, "merge-confirmation");
            foreach (var source in mergePreview.Sources.Where(src => !src.HasLocalAudio))
            {
                using var wav = new HuiYi.Audio.Pcm16WavWriter(Path.Combine(model.Store.SessionFolder(source.Id), "audio.wav"));
                wav.Write(new float[16_000]);
            }
            Save(new MergeSessionsWindow(model.Store.ComputeMergePreview(mergeIds), hasAiKey: true), folder, "merge-confirmation-audio");
            foreach (var source in mergePreview.Sources.Where(src => !src.HasLocalAudio))
                File.Delete(Path.Combine(model.Store.SessionFolder(source.Id), "audio.wav"));
            Save(new InsertLinesWindow(sessions[0], settings.SpeakerDisplay), folder, "merge-insert-dialog");
            File.WriteAllText(Path.Combine(folder, "merge-refinement-verification.txt"), "Refusal, local-live eligibility and immutable authorized destination/model passed; no network transport was used.");
        }
        finally
        {
            (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice, settings.WindowsOpenAiSlots, settings.RefineWithRemoteAsr) = saved;
        }
    }
}
