using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyGlossaryEditing(AppModel model, string project, string folder)
    {
        void Seed(string? scope, GlossaryTerm term) => SyncCheck(model.Glossary.SaveIn(scope, term) == GlossaryWriteResult.Saved, "Could not seed glossary editor fixture.");
        void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var file = Path.Combine(Paths.Roaming, "glossary.json");
        var globalBlock = file + ".tmp";
        var projectBlock = Path.ChangeExtension(file, ".projects.json") + ".tmp";
        var words = Enumerable.Range(0, 36).Select(i => new GlossaryTerm { Text = $"Range fixture {i:D2}" }).ToArray();
        foreach (var word in words) Seed(null, word);
        var selected = words[14];
        var existing = new GlossaryTerm { Text = selected.Text, Note = "Target note", Misheard = ["target alias"] };
        Seed(project, existing);
        var editor = new GlossaryWindow(model, termId: selected.Id);
        Prepare(editor);
        editor.SearchBox.Text = "Range fixture";
        void LeaveField(TextBox field) => field.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, field, editor.SearchBox)
        {
            RoutedEvent = Keyboard.LostKeyboardFocusEvent,
        });
        void ReopenCheck(string note, bool exact)
        {
            var saved = new Glossary(file).Original(null, selected.Id);
            SyncCheck(saved?.Note == note && saved.ExactOnly == exact, "Persisted glossary edit differs after reopening.");
        }
        editor.NoteBox.Text = "Persist on blur";
        ReopenCheck("", false);
        LeaveField(editor.NoteBox);
        ReopenCheck("Persist on blur", false);
        editor.ExactBox.IsChecked = true;
        ReopenCheck("Persist on blur", true);
        var composition = new TextComposition(InputManager.Current, editor.NoteBox, "");
        void CompositionEvent(RoutedEvent routedEvent) => editor.NoteBox.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = routedEvent });
        CompositionEvent(TextCompositionManager.PreviewTextInputStartEvent);
        editor.NoteBox.Text = "Pre-edit";
        LeaveField(editor.NoteBox);
        ReopenCheck("Persist on blur", true);
        CompositionEvent(TextCompositionManager.PreviewTextInputEvent);
        editor.NoteBox.Text = "Committed";
        Pump();
        ReopenCheck("Committed", true);
        editor.TextBox.Clear();
        LeaveField(editor.TextBox);
        SyncCheck(editor.TextBox.Text == "" && editor.SavedText.Text == L.T("请输入正确写法。") && editor.TextBox.IsEnabled,
            "Empty spelling must remain in the editor with validation feedback.");
        editor.TextBox.Text = selected.Text;
        Directory.CreateDirectory(globalBlock);
        try
        {
            editor.MisheardBox.Text = "source alias";
            LeaveField(editor.MisheardBox);
            SyncCheck(editor.SaveBtn.IsVisible && editor.MisheardBox.Text == "source alias" &&
                model.Glossary.Original(null, selected.Id)!.Misheard.Count == 0, "Failed auto-save discarded or wrote the draft.");
        }
        finally { Directory.Delete(globalBlock); }
        Click(editor.SaveBtn);
        SyncCheck(model.Glossary.Original(null, selected.Id)!.Misheard.SequenceEqual(new[] { "source alias" }), "The explicit retry did not save the retained draft.");

        void ChooseScope(GlossaryWindow window, string scope, string title, string button, string? image = null, bool popup = false)
        {
            var prompts = 0;
            Exception? error = null;
            // Drive each real modal, and close even an unexpected second one so the test can fail.
            var drive = new DispatcherTimer(DispatcherPriority.ApplicationIdle, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(25) };
            drive.Tick += (_, _) =>
            {
                var dialog = Application.Current.Windows.OfType<Dialog>().LastOrDefault(w => w.IsVisible);
                if (dialog == null) return;
                prompts++;
                try
                {
                    SyncCheck(prompts == 1 && dialog.Title == L.T(title), "Unexpected scope confirmation.");
                    if (image != null) SaveElement((FrameworkElement)dialog.Content, folder, image, dialog.Background);
                    Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T(button))));
                }
                catch (Exception e) { error = e; }
                finally { if (dialog.IsVisible) dialog.Close(); }
            };
            drive.Start();
            try
            {
                if (popup) window.TermScopeBox.IsDropDownOpen = true;
                window.TermScopeBox.SelectedValue = scope;
                Pump();
                if (popup)
                {
                    SyncCheck(prompts == 0, "Browsing the open popup prompted for a move.");
                    window.TermScopeBox.IsDropDownOpen = false;
                    // The WPF popup raises DropDownClosed after its closing animation.
                    var frame = new DispatcherFrame();
                    var wait = new DispatcherTimer(DispatcherPriority.ApplicationIdle, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
                    wait.Tick += (_, _) => { wait.Stop(); frame.Continue = false; };
                    wait.Start();
                    Dispatcher.PushFrame(frame);
                }
            }
            finally { drive.Stop(); }
            if (error != null) throw error;
            SyncCheck(prompts == 1, "Scope selection did not open the expected confirmation.");
        }
        editor.ListScroll.ScrollToVerticalOffset(330);
        Pump();
        var offset = editor.ListScroll.VerticalOffset;
        SyncCheck(offset > 0, "The glossary scroll fixture did not scroll.");
        Save(editor, folder, "glossary-move-scope", keepOpen: true);
        SaveDropDown(editor.TermScopeBox, folder, "glossary-move-scope-options");
        Pump();
        foreach (var key in new[] { Key.Left, Key.Right })
        {
            var scope = editor.TermScopeBox;
            void KeyDown(Key code) => scope.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(scope), Environment.TickCount, code)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            KeyDown(key);
            SyncCheck(scope.IsDropDownOpen && Equals(scope.SelectedValue, ""), $"{key} must open the range picker without selecting a destination.");
            KeyDown(Key.Escape);
            Pump();
            SyncCheck(!scope.IsDropDownOpen && Equals(scope.SelectedValue, ""), "Escape must restore the original range.");
        }
        ChooseScope(editor, project, "目标词库已有同名词条", "取消", popup: true);
        SyncCheck(Equals(editor.TermScopeBox.SelectedValue, "") && model.Glossary.Original(null, selected.Id) != null,
            "Cancelling the merge did not restore the original range.");

        Directory.CreateDirectory(globalBlock);
        try
        {
            ChooseScope(editor, project, "目标词库已有同名词条", "确认合并", "glossary-merge-confirm");
            SyncCheck(model.Glossary.Original(null, selected.Id) != null && model.Glossary.Original(project, existing.Id)!.Misheard.Count == 2 &&
                editor.SaveBtn.IsVisible && !editor.EditorPanel.IsEnabled, "Partial move did not expose the removal-only retry.");
        }
        finally { Directory.Delete(globalBlock); }
        Directory.CreateDirectory(projectBlock);
        try { Click(editor.SaveBtn); }
        finally { Directory.Delete(projectBlock); }
        Pump();
        SyncCheck(model.Glossary.Original(null, selected.Id) == null && model.Glossary.Original(project, existing.Id)!.Note == "Target note" &&
            editor.TextBox.Text == words[15].Text && Equals(editor.ScopeBox.SelectedValue, "") && editor.SearchBox.Text == "Range fixture" &&
            editor.ListScroll.VerticalOffset == offset, "Finishing a move did not keep the original view and select the next visible word.");
        ChooseScope(editor, project, "移到项目词库？", "移动");
        var projectName = GlossaryScopeUi.ScopeName(model.Store, project);
        SyncCheck(editor.TextBox.Text == words[16].Text && editor.SavedText.Text == L.F("「{0}」已移至{1}", words[15].Text, projectName),
            "The next move did not advance within the list or clearly name the word just moved.");
        Save(editor, folder, "glossary-move-saved", keepOpen: true);
        editor.SearchBox.Text = words[16].Text;
        ChooseScope(editor, project, "移到项目词库？", "移动");
        SyncCheck(editor.SearchBox.Text == words[16].Text && !editor.EditorPanel.IsEnabled &&
            editor.ListHost.Children.OfType<TextBlock>().Any(t => t.Text == L.T("没有匹配的词条。")), "The filtered empty list selected a word outside the filter or library.");

        Click(editor.NewBtn);
        editor.TextBox.Text = "New cross-scope fixture";
        LeaveField(editor.TextBox);
        SyncCheck(model.Glossary.Terms.All(t => t.Text != editor.TextBox.Text), "Blurring a draft saved a new word.");
        editor.TermScopeBox.SelectedValue = project;
        Pump();
        void LeaveDraft(string button) => DriveModal<Window>(editor.NewBtn, dialog =>
        {
            SyncCheck(dialog.Title == L.T("保存新词条？"), "Leaving a draft did not ask what to do.");
            Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T(button))));
        });
        LeaveDraft("取消");
        SyncCheck(editor.TextBox.Text == "New cross-scope fixture", "Cancelling draft navigation lost the draft.");
        LeaveDraft("保存");
        SyncCheck(model.Glossary.TermsIn(project).Any(t => t.Text == "New cross-scope fixture") && Equals(editor.ScopeBox.SelectedValue, ""),
            "Saving the new word on leaving changed the browser scope or wrote the wrong library.");
        editor.TextBox.Text = "Discard this new word";
        LeaveDraft("放弃修改");
        SyncCheck(editor.TextBox.Text == "" && model.Glossary.Terms.All(t => t.Text != "Discard this new word"), "Discarding saved a draft.");
        editor.TextBox.Text = "Named cross-scope fixture";
        editor.TermScopeBox.SelectedValue = project;
        Pump();
        Click(editor.SaveBtn);
        SyncCheck(editor.SavedText.Text == L.F("「{0}」已保存到{1}", "Named cross-scope fixture", projectName),
            "Saving a new word to a different scope did not name the saved word.");
        Save(editor, folder, "glossary-cross-scope-new");

        editor = new GlossaryWindow(model, termId: words[17].Id);
        Prepare(editor);
        editor.NoteBox.Text = "Retained edit";
        void BlockDestination()
        {
            Directory.CreateDirectory(projectBlock);
            try { ChooseScope(editor, project, "移到项目词库？", "移动"); }
            finally { Directory.Delete(projectBlock); }
            SyncCheck(!editor.EditorPanel.IsEnabled && editor.SaveBtn.IsEnabled && editor.CancelEditBtn.IsVisible &&
                Equals(editor.TermScopeBox.SelectedValue, project) && editor.NoteBox.Text == "Retained edit" &&
                model.Glossary.Original(null, words[17].Id)?.Note == "" && model.Glossary.Original(project, words[17].Id) == null,
                "A failed destination write lost the move request or altered the original term.");
        }
        BlockDestination();
        Save(editor, folder, "glossary-move-write-failed", keepOpen: true);
        Click(editor.CancelEditBtn);
        LeaveField(editor.NoteBox);
        SyncCheck(editor.EditorPanel.IsEnabled && Equals(editor.TermScopeBox.SelectedValue, "") &&
            editor.NoteBox.Text == "Retained edit" && model.Glossary.Original(null, words[17].Id)?.Note == "" &&
            editor.SavedText.Text == L.T("已取消移动，修改未保存。"), "Cancelling the failed move discarded or automatically saved the draft.");
        Save(editor, folder, "glossary-move-write-cancelled", keepOpen: true);
        BlockDestination();
        Click(editor.SaveBtn);
        SyncCheck(model.Glossary.Original(null, words[17].Id) == null && model.Glossary.Original(project, words[17].Id)?.Note == "Retained edit",
            "Retrying did not use the same confirmed destination and draft.");
        editor.Close();
        File.WriteAllText(Path.Combine(folder, "glossary-editor-verification.txt"),
            "PASS: WPF field blur/toggle and routed composition guard, persisted reopen, validation/write failure and retry, one merge prompt and cancellation, removal-only retry, consecutive moves, retained scope/search/scroll, filtered empty state, explicit draft save/cancel/discard, named cross-scope results, left/right navigation, and destination-write retry and cancel.");
    }
}
