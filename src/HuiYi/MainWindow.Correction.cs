using HuiYi.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

/// Menus on selected text, bound to the field the selection is in, and the one path that commits a
/// correction by position. Whole-meeting replacement stays a separate, previewed choice.
public partial class MainWindow
{
    private (string Session, string Message, bool WordSaved)? corrected;
    private (string? Project, string Text, string Heard)? unsavedWord;

    private void Text_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is SelectableText box) FillTextMenu(box);
    }

    /// Selected words in the notes can go straight to the glossary; the notes are not edited by position.
    private void Notes_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || Owner(source) is not { ContextMenu: { } menu } box || selected is not { } id) return;
        var picked = box.Selection.Text.Trim();
        if (picked.Length is 0 or > 30 || picked.Contains('\n')) return;
        var add = new MenuItem { Header = L.F("把「{0}」加入词库…", picked) };
        add.Click += (_, _) => AddWord(id, picked);
        menu.Items.Add(add);

        static SelectableText? Owner(DependencyObject? node)
        {
            while (node != null && node is not SelectableText)
                node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
                    : LogicalTreeHelper.GetParent(node) ?? (node as FrameworkContentElement)?.Parent;
            return node as SelectableText;
        }
    }

    /// The menu for one box: the same whether it was opened by a right click or the keyboard.
    internal ContextMenu FillTextMenu(SelectableText box)
    {
        var menu = box.ContextMenu!;
        menu.Items.Clear();
        DesktopTheme.Attach(menu);
        menu.Items.Add(new MenuItem { Header = L.T("复制"), Command = ApplicationCommands.Copy, CommandTarget = box });
        if (selected is not { } id || model.Store.Get(id) is not { } session) return menu;
        var picked = box.Selection.Text.Trim();
        var usable = picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var transcript = box.DataContext is LineVM && Equals(box.Tag, "src");
        var cleaned = box.Tag is int;

        MenuItem Add(string header, Action? click, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            if (click != null) item.Click += (_, _) => click();
            menu.Items.Add(item);
            return item;
        }

        // Translations are copied only: a word there is not a spelling the recognizer produced.
        if (!Equals(box.Tag, "dst"))
        {
            var live = id == model.LiveSessionId;
            if (transcript || cleaned)
                Add(usable ? L.F("改正「{0}」…", picked) : L.T("先选中认错的字，再改正"), () => CorrectSelection(box),
                    usable && !live);
            if (usable) Add(L.F("把「{0}」加入词库…", picked), () => AddWord(id, picked));
            if (transcript && usable)
                Add(L.F("整场改正「{0}」…", picked), () => FixWord(id, picked), !live);
        }
        if (box.DataContext is LineVM vm)
        {
            menu.Items.Add(new Separator());
            Add(L.T("编辑此句…"), () => EditLine(vm));
            var delete = Add(L.T("删除此句"), () => DeleteLineConfirm(vm));
            delete.Foreground = DesktopTheme.Brush("DangerText");
        }
        return menu;
    }

    /// Where the selection sits in the box's own text, or null when the two do not line up.
    internal static (string Text, int Start, int Length)? SelectionIn(SelectableText box, string container)
    {
        var raw = box.Selection.Text;
        var picked = raw.Trim();
        if (picked.Length == 0) return null;
        var before = new TextRange(box.Document.ContentStart, box.Selection.Start).Text.Length;
        var start = before + raw.IndexOf(picked, StringComparison.Ordinal);
        // Styled runs can shift the count by a few characters: take the nearest real occurrence.
        var found = -1;
        for (var at = container.IndexOf(picked, StringComparison.Ordinal); at >= 0; at = container.IndexOf(picked, at + 1, StringComparison.Ordinal))
            if (found < 0 || Math.Abs(at - start) < Math.Abs(found - start)) found = at;
        return found < 0 ? null : (picked, found, picked.Length);
    }

    internal void CorrectSelection(SelectableText box)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } session) return;
        DraftSelection? selection = null;
        string picked;
        if (box.DataContext is LineVM vm && Equals(box.Tag, "src"))
        {
            if (SelectionIn(box, vm.Src) is not { } at) return;
            picked = at.Text;
            selection = new(MeetingDraft.Transcript, vm.Src, at.Start, at.Length, LineId: vm.Id);
        }
        else if (box.Tag is int index && session.Cleaned?.Paragraphs.ElementAtOrDefault(index) is { } paragraph)
        {
            if (SelectionIn(box, paragraph.Text) is not { } at) return;
            picked = at.Text;
            selection = new(MeetingDraft.Cleaned, paragraph.Text, at.Start, at.Length, ParagraphIndex: index);
        }
        else return;
        OpenCorrection(id, selection, picked);
    }

    /// A 待确认 tag: the same card, with 保留原词 and the flag's own note.
    internal void OpenFlag(string id, int paragraphIndex, int flagIndex)
    {
        if (model.Store.Get(id)?.Cleaned?.Paragraphs.ElementAtOrDefault(paragraphIndex) is not { Flags: { } flags } paragraph
            || flags.ElementAtOrDefault(flagIndex) is not { } flag) return;
        var (start, ambiguous) = FlagPosition(paragraph.Text, flag);
        if (start < 0)
        {
            // Never settle for another occurrence: the wrong word would be changed without anyone noticing.
            ShowCorrection(id, L.T(ambiguous ? "这个待确认词在本段出现多次。请在文中划选要改的那一处，右键改正。"
                : "这段已经改过，找不到这个待确认词。"), wordSaved: false, undo: false);
            return;
        }
        OpenCorrection(id, new(MeetingDraft.Cleaned, paragraph.Text, start, flag.Text.Length, ParagraphIndex: paragraphIndex, FlagIndex: flagIndex),
            flag.Text, flag: true, note: flag.Note);
    }

    /// Where a tag points. A recorded position counts only while the word is still there; without one,
    /// only a single occurrence is certain.
    internal static (int Start, bool Ambiguous) FlagPosition(string text, CleanFlag flag)
    {
        if (flag.Text.Length == 0) return (-1, false);
        if (flag.Start is { } at)
            return at >= 0 && at + flag.Text.Length <= text.Length && string.CompareOrdinal(text, at, flag.Text, 0, flag.Text.Length) == 0
                ? (at, false) : (-1, text.Contains(flag.Text, StringComparison.Ordinal));
        var first = text.IndexOf(flag.Text, StringComparison.Ordinal);
        if (first < 0) return (-1, false);
        return text.IndexOf(flag.Text, first + 1, StringComparison.Ordinal) < 0 ? (first, false) : (-1, true);
    }

    private void OpenCorrection(string id, DraftSelection selection, string picked, bool flag = false, string? note = null)
    {
        var preview = model.Store.PreviewDraftCorrection(id, selection);
        if (preview == null)
        {
            ShowCorrection(id, L.T("内容已变化或会议还在进行，请重新选择。"), wordSaved: false, undo: false);
            return;
        }
        var card = new DraftCorrectionWindow(model, id, preview, picked, flag, note, ReplayFor(id, preview)) { Owner = this };
        card.ShowDialog();
        if (card.Answer is { } answer) ApplyCorrection(id, preview, picked, answer);
    }

    private Action? ReplayFor(string id, SessionStore.DraftCorrectionPreview preview)
    {
        if (currentAudioPath == null || model.Store.Get(id) is not { } s) return null;
        var t = preview.Selection.LineId is { } line ? s.Lines.FirstOrDefault(l => l.Id == line)?.T
            : preview.Selection.ParagraphIndex is { } p ? s.Cleaned?.Paragraphs.ElementAtOrDefault(p)?.T : null;
        return t is { } at ? () => PlayFrom(at) : null;
    }

    /// The text first; the glossary after it and apart from it, so one failing never undoes the other.
    internal void ApplyCorrection(string id, SessionStore.DraftCorrectionPreview preview, string picked, DraftCorrectionWindow.Result answer)
    {
        unsavedWord = null;
        var changed = answer.Replacement != picked;
        var result = changed || answer.KeepOriginal
            ? model.Store.ApplyDraftCorrection(preview, answer.Replacement, answer.CandidateId)
            : SessionStore.TranscriptChange.Empty;
        if (result is SessionStore.TranscriptChange.Conflict or SessionStore.TranscriptChange.SaveFailed)
        {
            ShowCorrection(id, L.T(result == SessionStore.TranscriptChange.Conflict
                ? "内容已变化，没有改动。请重新选择。" : "保存失败，没有改动。请检查数据目录后重试。"), wordSaved: false, undo: false);
            return;
        }
        var applied = result == SessionStore.TranscriptChange.Success;
        var saved = false;
        if (answer.SaveWord)
        {
            var write = model.Glossary.LearnIn(answer.Project, answer.Replacement, answer.Heard.Length > 0 ? [answer.Heard] : []);
            saved = write == GlossaryWriteResult.Saved;
            if (!saved) unsavedWord = (answer.Project, answer.Replacement, answer.Heard);
        }
        var message = answer.KeepOriginal ? L.F("已保留「{0}」", picked)
            : applied ? answer.CandidateId == null
                ? L.F("已改正「{0}」→「{1}」，只改了本稿", picked, answer.Replacement)
                : L.F("已改正「{0}」→「{1}」，两份稿一起改了", picked, answer.Replacement)
            : "";
        if (answer.SaveWord)
            message += (message.Length > 0 ? " · " : "") + L.T(saved ? "已加入词库" : "词库保存失败，正文改动已保留");
        if (result == SessionStore.TranscriptChange.Success) model.Sync.RequestAutoSync(3000);
        cleanedKey = null;
        notesKey = null;
        ShowDetail(id, keepTab: true);
        RequestLibraryRefresh();
        ShowCorrection(id, message, saved, undo: applied);
    }

    /// Adds a correct spelling on its own; no draft changes.
    internal void AddWord(string id, string word)
    {
        var card = new DraftCorrectionWindow(model, id, preview: null, word) { Owner = this };
        card.ShowDialog();
        if (card.Answer is not { } answer) return;
        unsavedWord = null;
        var write = model.Glossary.LearnIn(answer.Project, answer.Replacement, answer.Heard.Length > 0 ? [answer.Heard] : []);
        if (write != GlossaryWriteResult.Saved) unsavedWord = (answer.Project, answer.Replacement, answer.Heard);
        ShowCorrection(id, write == GlossaryWriteResult.Saved
            ? L.F("已把「{0}」加入{1}", answer.Replacement, GlossaryScopeUi.ScopeName(model.Store, answer.Project))
            : GlossaryScopeUi.Error(write), write == GlossaryWriteResult.Saved, undo: false);
    }

    private void ShowCorrection(string id, string message, bool wordSaved, bool undo)
    {
        corrected = (id, message, wordSaved);
        CorrectionText.Text = message;
        CorrectionUndo.Visibility = undo && model.Store.HasDraftCorrectionUndo(id) ? Visibility.Visible : Visibility.Collapsed;
        CorrectionRetry.Visibility = unsavedWord != null ? Visibility.Visible : Visibility.Collapsed;
        CorrectionBar.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CorrectionClose_Click(object sender, RoutedEventArgs e) => HideCorrection();

    private void HideCorrection()
    {
        corrected = null;
        unsavedWord = null;
        CorrectionBar.Visibility = Visibility.Collapsed;
    }

    private void CorrectionUndo_Click(object sender, RoutedEventArgs e)
    {
        if (corrected is not { } last) return;
        var result = model.Store.UndoDraftCorrection(last.Session);
        var message = result == SessionStore.TranscriptChange.Success
            ? L.T(last.WordSaved ? "已撤销改正，词库里的词条保留" : "已撤销改正")
            : L.T("之后又有改动，无法撤销。");
        if (result == SessionStore.TranscriptChange.Success) model.Sync.RequestAutoSync(3000);
        cleanedKey = null;
        notesKey = null;
        ShowDetail(last.Session, keepTab: true);
        RequestLibraryRefresh();
        ShowCorrection(last.Session, message, last.WordSaved, undo: false);
    }

    private void CorrectionRetry_Click(object sender, RoutedEventArgs e)
    {
        if (corrected is not { } last || unsavedWord is not { } word) return;
        var write = model.Glossary.LearnIn(word.Project, word.Text, word.Heard.Length > 0 ? [word.Heard] : []);
        if (write == GlossaryWriteResult.Saved) unsavedWord = null;
        var undo = CorrectionUndo.Visibility == Visibility.Visible;
        ShowCorrection(last.Session, write == GlossaryWriteResult.Saved ? L.T("已加入词库") : GlossaryScopeUi.Error(write),
            write == GlossaryWriteResult.Saved, undo);
    }

    /// The cleaned draft's 待确认 entries, from the toolbar.
    private void Flags_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Get(id)?.Cleaned is not { } cleaned) return;
        var menu = new ContextMenu { PlacementTarget = FlagsBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        DesktopTheme.Attach(menu);
        menu.LayoutTransform = ZoomContent.LayoutTransform;
        for (var i = 0; i < cleaned.Paragraphs.Count; i++)
        {
            var paragraph = cleaned.Paragraphs[i];
            if (paragraph.Flags is not { } flags) continue;
            for (var f = 0; f < flags.Count; f++)
            {
                var (p, flag) = (i, f);
                var item = new MenuItem { Header = $"{TranscriptExport.Clock(paragraph.T)}  {flags[f].Text}" };
                item.Click += (_, _) => OpenFlag(id, p, flag);
                menu.Items.Add(item);
            }
        }
        menu.IsOpen = menu.Items.Count > 0;
    }

    /// Both drafts were changed apart on two devices: the other version is kept, readable here.
    private void RenderConflicts(Session s)
    {
        var tab = CurrentTab;
        ConflictNotice.Visibility = tab != MeetingTab.Notes && s.DraftConflicts is { Count: > 0 }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Conflicts_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { DraftConflicts: { Count: > 0 } conflicts } s) return;
        ConflictWindow(s, conflicts).Show();
    }

    internal Window ConflictWindow(Session s, IReadOnlyList<DraftConflict> conflicts)
    {
        var body = new StackPanel { Margin = new(20, 16, 20, 16) };
        foreach (var conflict in conflicts)
        {
            if (conflict.Cleaned is { Paragraphs.Count: > 0 } cleaned)
            {
                body.Children.Add(Heading(L.T("整理稿")));
                foreach (var p in cleaned.Paragraphs)
                    body.Children.Add(Line($"{TranscriptExport.Clock(p.T)}  {p.Text}"));
            }
            body.Children.Add(Heading(L.T("逐字稿")));
            foreach (var line in conflict.Lines)
                body.Children.Add(Line($"{TranscriptExport.Clock(line.T)}  {line.Src}"));
        }
        var window = new Window
        {
            Owner = this, Width = 640, Height = 520, MinWidth = 420, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Title = L.T("待核对的另一版本"), FontFamily = FontFamily,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        DesktopTheme.Attach(window);
        window.SetResourceReference(BackgroundProperty, "Ground");
        window.SetResourceReference(ForegroundProperty, "Ink");
        return window;

        TextBlock Heading(string text) => new() { Text = text, FontSize = DesktopType.Heading, FontWeight = FontWeights.SemiBold, Margin = new(0, 8, 0, 6) };
        SelectableText Line(string text) => new() { Text = text, FontSize = DesktopType.Label, Margin = new(0, 0, 0, 4) };
    }
}
