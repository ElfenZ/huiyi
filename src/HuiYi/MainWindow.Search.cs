using HuiYi.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace HuiYi.App;

/// Two searches that never stand in for each other. The box above the meeting list searches the whole
/// library when asked (Enter or the button) and marks which draft matched; Ctrl+F finds in the draft
/// on show only, and never changes tab to do it.
public partial class MainWindow
{
    /// What the library search was asked for; typing alone changes nothing.
    private string libraryQuery = "";
    private Dictionary<string, SessionSearchScope>? libraryHits;
    private CancellationTokenSource? librarySearch;
    private bool libraryFailed, libraryBusy, libraryStale;
    private SessionSearchScope searchScope = SessionSearchScope.All;
    private bool fillingSearchScopes;

    /// A search hit: in the notes or the cleaned draft, a range of one of their text boxes; in the
    /// transcript (whose lines are only made while in view), the line, which of its two texts and which hit.
    private sealed record SearchMatch(SelectableText? Box, TextRange? Range, int Line = -1, bool InDst = false, int Nth = 0);
    private readonly List<SearchMatch> searchMatches = [];
    /// What the transcript's lines highlight as they come into view.
    private string highlighted = "";
    private int searchIndex = -1;
    private string findQuery = "";
    private (string? Session, MeetingTab Tab) foundIn;
    private int searchRevision;

    internal enum MeetingTab { Notes, Cleaned, Transcript }

    private MeetingTab CurrentTab => TabNotes.IsChecked == true ? MeetingTab.Notes
        : TabCleaned.IsChecked == true ? MeetingTab.Cleaned : MeetingTab.Transcript;

    private void InitializeSearch()
    {
        FillSearchScopes();
        Loaded += (_, _) => RenderSearchHint();
    }

    private void FillSearchScopes()
    {
        fillingSearchScopes = true;
        try
        {
            SearchScopeBox.Items.Clear();
            foreach (var (scope, label) in new[]
            {
                (SessionSearchScope.All, "全部"), (SessionSearchScope.Title, "标题"), (SessionSearchScope.Notes, "纪要"),
                (SessionSearchScope.Cleaned, "整理稿"), (SessionSearchScope.Transcript, "逐字稿"),
            })
            {
                var item = UiText.Bind(new ComboBoxItem { Tag = scope, ContentTemplate = (DataTemplate)FindResource("DesktopPhraseComboText") },
                    ("Content", () => L.T(label)));
                SearchScopeBox.Items.Add(item);
                if (scope == searchScope) SearchScopeBox.SelectedItem = item;
            }
        }
        finally { fillingSearchScopes = false; }
    }

    private void SearchScope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingSearchScopes || SearchScopeBox.SelectedItem is not ComboBoxItem { Tag: SessionSearchScope scope } || scope == searchScope) return;
        searchScope = scope;
        if (libraryQuery.Length > 0) _ = RunLibrarySearch(libraryQuery, jump: true);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        RenderSearchHint();
        // Emptying the box is the one edit that acts at once: the unfiltered list comes back.
        if (SearchBox.Text.Length == 0 && libraryQuery.Length > 0) ClearLibrarySearch();
    }

    private void Search_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => RenderSearchHint();

    private void RenderSearchHint() => SearchHint.Visibility =
        SearchBox.Text.Length == 0 && !SearchBox.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        // While an input method is composing, WPF reports Key.ImeProcessed: its Enter commits the text only.
        if (e.Key == Key.Enter)
        {
            _ = SubmitLibrarySearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && (libraryQuery.Length > 0 || SearchBox.Text.Length > 0))
        {
            ClearLibrarySearch();
            e.Handled = true;
        }
    }

    private void SearchSubmit_Click(object sender, RoutedEventArgs e) => _ = SubmitLibrarySearch();

    private void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        ClearLibrarySearch();
        SearchBox.Focus();
    }

    internal Task SubmitLibrarySearch()
    {
        var query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            ClearLibrarySearch();
            return Task.CompletedTask;
        }
        return RunLibrarySearch(query, jump: true);
    }

    internal void ClearLibrarySearch()
    {
        librarySearch?.Cancel();
        librarySearch = null;
        var had = libraryQuery.Length > 0;
        libraryQuery = "";
        libraryHits = null;
        libraryFailed = libraryBusy = libraryStale = false;
        if (SearchBox.Text.Length > 0) SearchBox.Clear();
        RenderSearchState();
        RenderSearchHint();
        if (had) RefreshList();
    }

    /// `jump`: the user asked, so the meeting on show goes to its matching draft; a background refresh never moves them.
    private async Task RunLibrarySearch(string query, bool jump)
    {
        librarySearch?.Cancel();
        var request = librarySearch = new CancellationTokenSource();
        libraryBusy = true;
        libraryFailed = false;
        libraryQuery = query;
        ClearMultiSelection();
        RenderSearchState();
        try
        {
            bool? archived = archiveScope == 1 ? null : archiveScope == 2;
            var hits = await model.Store.SearchLibraryAsync(query, searchScope, archived, request.Token);
            // An older search answering late must not replace a newer one.
            if (!ReferenceEquals(librarySearch, request)) return;
            libraryHits = hits.ToDictionary(h => h.SessionId, h => h.Matches);
            libraryBusy = libraryStale = false;
            RefreshList();
            // The meeting on show, or the one the list just picked, may already be a hit: go to its draft now.
            if (jump && selected != null && libraryHits.ContainsKey(selected)) OpenSearchHit(selected);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!ReferenceEquals(librarySearch, request)) return;
            Log.Debug($"ui: library search failed ({e.GetType().Name})");
            libraryBusy = false;
            libraryFailed = true;
        }
        finally
        {
            if (ReferenceEquals(librarySearch, request)) RenderSearchState();
        }
    }

    /// Words changed, deleted or generated since the search: ask again for what is on show.
    private void RequestLibraryRefresh()
    {
        if (libraryQuery.Length == 0 || libraryStale) return;
        libraryStale = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (libraryStale && libraryQuery.Length > 0 && !model.IsListening) _ = RunLibrarySearch(libraryQuery, jump: false);
        });
    }

    private void RenderSearchState()
    {
        SearchState.Visibility = libraryQuery.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var (busy, failed, count, query) = (libraryBusy, libraryFailed, libraryHits?.Count ?? 0, libraryQuery);
        UiText.Set(SearchSummary, "Text", () => busy ? L.T("正在搜索…")
            : failed ? L.T("搜索失败，请按回车重试。") : L.F("「{0}」：{1} 场", query, count));
    }

    private string? MatchLabel(string id)
    {
        if (libraryHits == null || !libraryHits.TryGetValue(id, out var matched)) return null;
        var names = new[]
        {
            (SessionSearchScope.Title, "标题"), (SessionSearchScope.Notes, "纪要"),
            (SessionSearchScope.Cleaned, "整理稿"), (SessionSearchScope.Transcript, "逐字稿"),
        }.Where(x => matched.HasFlag(x.Item1)).Select(x => L.T(x.Item2));
        return L.F("命中：{0}", string.Join(" · ", names));
    }

    /// Opening a hit goes to the draft that matched, keeping the query highlighted there.
    private void OpenSearchHit(string id)
    {
        if (libraryHits == null || !libraryHits.TryGetValue(id, out var matched) || model.Store.Get(id) == null) return;
        var tab = CurrentTab;
        var fits = tab switch
        {
            MeetingTab.Notes => matched.HasFlag(SessionSearchScope.Notes),
            MeetingTab.Cleaned => matched.HasFlag(SessionSearchScope.Cleaned),
            _ => matched.HasFlag(SessionSearchScope.Transcript),
        };
        if (!fits)
        {
            if (matched.HasFlag(SessionSearchScope.Notes)) TabNotes.IsChecked = true;
            else if (matched.HasFlag(SessionSearchScope.Cleaned)) TabCleaned.IsChecked = true;
            else if (matched.HasFlag(SessionSearchScope.Transcript)) TabLines.IsChecked = true;
            else return; // A title-only hit keeps the draft the meeting opened with.
        }
        SetFind(libraryQuery, open: true);
    }

    // MARK: Find in the draft on show

    internal void OpenFind()
    {
        if (Detail.Visibility != Visibility.Visible) return;
        var box = Keyboard.FocusedElement as SelectableText;
        var picked = box?.Selection.Text.Trim() ?? "";
        SetFind(picked.Length is > 0 and <= 60 && !picked.Contains('\n') ? picked : findQuery, open: true);
        FindBox.Focus();
        FindBox.SelectAll();
    }

    private void SetFind(string query, bool open)
    {
        if (open) SearchNavigation.Visibility = Visibility.Visible;
        if (FindBox.Text != query) FindBox.Text = query;
        findQuery = query;
        RenderFindHint();
        foundIn = default;
        QueueFind();
    }

    private void RenderFindHint() => FindHint.Visibility = FindBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Find_Changed(object sender, TextChangedEventArgs e)
    {
        RenderFindHint();
        if (findQuery == FindBox.Text) return;
        findQuery = FindBox.Text;
        foundIn = default;
        QueueFind();
    }

    private void Find_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            MoveSearch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseFind();
            e.Handled = true;
        }
    }

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFind();

    internal void CloseFind()
    {
        searchRevision++;
        SearchNavigation.Visibility = Visibility.Collapsed;
        ClearHighlights();
        searchMatches.Clear();
        searchIndex = -1;
        foundIn = default;
        SessionList.Focus();
    }

    private void FindAll_Click(object sender, RoutedEventArgs e) => SearchLibraryFor(findQuery);

    /// Ctrl+Shift+F: the whole library, with the words already asked for.
    internal void SearchLibraryFor(string query)
    {
        var box = Keyboard.FocusedElement as SelectableText;
        var picked = box?.Selection.Text.Trim() ?? "";
        if (picked.Length is > 0 and <= 60 && !picked.Contains('\n')) query = picked;
        SearchBox.Focus();
        if (query.Trim().Length == 0) return;
        SearchBox.Text = query.Trim();
        SearchBox.SelectAll();
        _ = SubmitLibrarySearch();
    }

    private void QueueFind()
    {
        var revision = ++searchRevision;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision == searchRevision) RunFind();
        }));
    }

    private void RunFind()
    {
        if (SearchNavigation.Visibility != Visibility.Visible) return;
        var query = findQuery.Trim();
        var here = (selected, CurrentTab);
        var relocate = foundIn != here;
        var previousIndex = searchIndex;
        ClearHighlights();
        searchMatches.Clear();
        searchIndex = -1;
        foundIn = here;
        if (query.Length == 0)
        {
            SearchCount.Text = "";
            return;
        }
        if (here.CurrentTab == MeetingTab.Transcript)
        {
            // The transcript is searched in its lines' text, not in boxes: most of them aren't made.
            for (var i = 0; i < lines.Count; i++)
            {
                AddHits(i, lines[i].Src, false);
                if (lines[i].DstVisibility == Visibility.Visible) AddHits(i, lines[i].Dst ?? "", true);
            }
            highlighted = query;
            foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight(query);
        }
        else
        {
            var host = here.CurrentTab == MeetingTab.Notes ? NotesHost : CleanedHost;
            // Folded originals and hidden controls are not places the user can be taken to.
            foreach (var box in SelectableText.Descendants(host).Where(IsShown))
                foreach (var range in box.Highlight(query)) searchMatches.Add(new SearchMatch(box, range));
        }
        void AddHits(int line, string text, bool dst)
        {
            var n = 0;
            for (var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
                searchMatches.Add(new SearchMatch(null, null, line, dst, n++));
        }
        if (searchMatches.Count > 0 && relocate) MoveSearch(1);
        else
        {
            searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(previousIndex, 0, searchMatches.Count - 1);
            SearchCount.Text = searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}";
        }
    }

    private static bool IsShown(FrameworkElement element)
    {
        for (DependencyObject? node = element; node != null;
             node = LogicalTreeHelper.GetParent(node) ?? (node is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(node) : null))
            if (node is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    /// Cycles within the draft on show; no match stays put.
    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0 || foundIn != (selected, CurrentTab)) return;
        searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        UpdateLayout();
        var (box, range) = match.Box != null ? (match.Box, match.Range) : LineHit(match);
        if (box != null)
        {
            var rect = range?.Start.GetCharacterRect(LogicalDirection.Forward) ?? Rect.Empty;
            if (rect.IsEmpty) box.BringIntoView();
            else box.BringIntoView(rect);
        }
        SearchCount.Text = $"{searchIndex + 1} / {searchMatches.Count}";
    }

    /// A transcript hit's box and range: its line is brought into view first, which makes it.
    private (SelectableText? Box, TextRange? Range) LineHit(SearchMatch match)
    {
        if (match.Line < 0 || match.Line >= lines.Count) return (null, null);
        var item = MakeLineVisible(match.Line);
        if (item == null) return (null, null);
        var boxes = SelectableText.Descendants(item).ToList();
        var box = match.InDst ? boxes.ElementAtOrDefault(1) : boxes.FirstOrDefault();
        var ranges = box?.Highlight(highlighted);
        return (box, ranges?.ElementAtOrDefault(match.Nth));
    }

    private DependencyObject? MakeLineVisible(int index)
    {
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(index);
        LinesList.UpdateLayout();
        return LinesList.ItemContainerGenerator.ContainerFromIndex(index);
    }

    /// A transcript line coming into view takes the find's highlight.
    private void LineBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (highlighted.Length > 0 && sender is SelectableText box) box.Highlight(highlighted);
    }

    private void ClearHighlights()
    {
        highlighted = "";
        foreach (var box in searchMatches.Where(m => m.Box != null).Select(m => m.Box!).Distinct()) box.Highlight("");
        foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight("");
    }

    private void PreviousMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(-1));
    private void NextMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(1));
}
