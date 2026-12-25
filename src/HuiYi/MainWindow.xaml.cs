using HuiYi.Localization;
using HuiYi.Speech;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HuiYi.App;

/// The meeting records: every meeting with its notes and bilingual transcript. Rename, write the
/// notes again, export to Markdown, delete.
public partial class MainWindow : Window
{
    private readonly AppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private string? selected;
    private string? revealedLiveId;
    private string? titleBoxSessionId;
    private string renderedTitle = "";
    private string? userNotesSessionId;
    private bool refreshingList;
    private int searchRevision;
    /// A search hit: in the notes, a range of one of their text boxes; in the transcript (whose lines are
    /// only made while in view), the line, which of its two texts, and which hit in that text.
    private sealed record SearchMatch(SelectableText? Box, System.Windows.Documents.TextRange? Range, int Line = -1, bool InDst = false, int Nth = 0)
    {
        public bool Notes => Box != null;
    }
    private readonly List<SearchMatch> searchMatches = [];
    /// What the transcript's lines highlight as they come into view.
    private string highlighted = "";
    private int searchIndex = -1;
    private string appliedQuery = "";
    private string? appliedSession;
    private readonly System.Windows.Threading.DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    /// While a meeting runs the store changes several times a second (each line, each translation).
    /// Redrawing the list and the details for each kept the window busy most of the time and every
    /// click waited (issue #1): the list follows at most once a second, and not while minimised.
    private readonly System.Windows.Threading.DispatcherTimer listTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime listShown;
    private bool listPending;
    /// What the notes on show were built from: unchanged, they aren't built again.
    private string? notesKey;
    private string? waitingNotesSessionId;
    private int glossaryRevision;
    private readonly LocalAudioPlayer audioPlayer = new();
    private readonly System.Windows.Threading.DispatcherTimer audioTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string? currentAudioPath;
    private bool draggingAudioSlider;

    public MainWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        QuickRecordsScale.Use(ReadingScale.Records, model.SetReadingScale);
        ListenModelHost.Child = ListenModelPicker;
        ListenModelHintHost.Child = listenModelHint;
        listenPicker = new RealtimeStartPicker(model, ListenProjectBox, ListenModelPicker, listenModelHint,
            (DataTemplate)FindResource("ListenProjectText"));
        model.RealtimeSelectionChanged += RefreshListeningProject;
        Closed += (_, _) => model.RealtimeSelectionChanged -= RefreshListeningProject;
        DesktopTheme.Attach(this);
        DesktopTheme.Attach(ExportBtn.ContextMenu);
        SourceInitialized += (_, _) => Native.SetDarkTitleBar(this, DesktopTheme.IsDark);
        void ThemeChanged() => Dispatcher.BeginInvoke(() => { notesKey = null; Refresh(); });
        DesktopTheme.Changed += ThemeChanged;
        Closed += (_, _) => DesktopTheme.Changed -= ThemeChanged;
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshList(); };
        listTimer.Tick += (_, _) => { listTimer.Stop(); RefreshList(); };
        audioTimer.Tick += (_, _) => RefreshAudioBar();
        audioPlayer.StateChanged += () => Dispatcher.BeginInvoke(RefreshAudioBar);
        bool detailClosed = false;
        void WithRecordingReleased(string id, Action move)
        {
            void RenameRecording()
            {
                if (detailClosed || selected != id) { move(); return; }
                var position = audioPlayer.PositionSeconds;
                var playing = audioPlayer.IsPlaying;
                audioTimer.Stop();
                audioPlayer.Unload();
                try { move(); }
                finally
                {
                    ApplyAudioPath(AudioArchive.FindAudioFile(model.Store.SessionFolder(id)));
                    audioPlayer.Seek(position);
                    if (playing) audioPlayer.Play();
                    RefreshAudioBar();
                }
            }
            if (Dispatcher.CheckAccess()) RenameRecording();
            else Dispatcher.BeginInvoke((Action)RenameRecording);
        }
        model.Store.WithRecordingReleased = WithRecordingReleased;
        Closed += (_, _) =>
        {
            detailClosed = true;
            if (model.Store.WithRecordingReleased == WithRecordingReleased) model.Store.WithRecordingReleased = null;
            searchTimer.Stop(); listTimer.Stop(); audioTimer.Stop(); audioPlayer.Dispose();
            if (selected is { } id) model.Store.RetryRecordingTitle(id);
        };
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized && listPending) RefreshList(); };
        UiText.Set(this, "Title", () => L.F("{0} · 会议记录", L.T("会译")));
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(52, false);
        AppName.Text = Brand.Name;
        // Roomy by default, but never bigger than the screen it opens on.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width * 0.92);
        Height = Math.Min(Height, area.Height * 0.92);
        ReadingScale.ApplyTo(this, ZoomViewport, ZoomContent, minWidth: 764, minHeight: 480);
        InitializeSidebar();
        LinesList.ItemsSource = lines;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        model.Store.Changed += () => Dispatcher.BeginInvoke(RequestList);
        model.StateChanged += () => Dispatcher.BeginInvoke(() => { RefreshListeningProject(); RefreshSelectedDetails(); });
        model.NotesChanged += OnNotesChanged;
        model.CleanupChanged += OnCleanupChanged;
        Closed += (_, _) => model.CleanupChanged -= OnCleanupChanged;
        // Deletes also come from the command-line tool: let go of the audio before, refresh after.
        void BeforeDelete(IReadOnlyList<string> ids) { if (selected != null && ids.Contains(selected)) ApplyAudioPath(null); }
        void AfterDelete()
        {
            if (selected != null && model.Store.Get(selected) == null) LeaveRecordingDetail();
            RefreshList();
        }
        model.MeetingsDeleting += BeforeDelete;
        model.MeetingsDeleted += AfterDelete;
        Closed += (_, _) => { model.MeetingsDeleting -= BeforeDelete; model.MeetingsDeleted -= AfterDelete; };
        // 加入词库 buttons in the notes show what the glossary knows.
        void RefreshGlossaryReview() => Dispatcher.BeginInvoke(() => { glossaryRevision++; RefreshSelectedDetails(); });
        model.Glossary.Changed += RefreshGlossaryReview;
        model.GlossaryReview.Changed += RefreshGlossaryReview;
        Closed += (_, _) => { model.Glossary.Changed -= RefreshGlossaryReview; model.GlossaryReview.Changed -= RefreshGlossaryReview; };
        Refresh();
    }

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) Refresh();
        else Dispatcher.BeginInvoke(() => { if (!Dispatcher.HasShutdownStarted) Refresh(); });
    }

    public void Refresh()
    {
        AppName.Text = Brand.Name;
        var run = ListenBtn.ListeningRun = model.ListeningRun;
        UiText.Set(ListenBtn, "Content", () => run != null ? L.T("● 收听中 · 点击结束") : L.T("开始收听"));
        ListenBtn.Style = (Style)FindResource(run != null ? "OnAirBtn" : "PrimaryBtn");
        RefreshListeningProject();
        TranslateOn.IsChecked = model.Settings.TranslationOn;
        RefreshThemeToggle();
        RequestList();
    }

    /// The list and details again, soon: now if they were last drawn over a second ago, else once
    /// that second is up; when the window is minimised, as it comes back.
    private void RequestList()
    {
        listPending = true;
        if (WindowState == WindowState.Minimized || listTimer.IsEnabled) return;
        var wait = listShown + listTimer.Interval - DateTime.Now;
        if (wait <= TimeSpan.Zero) RefreshList();
        else
        {
            listTimer.Interval = wait;
            listTimer.Start();
        }
    }

    private void Live_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening) ((App)Application.Current).OpenLivePanel();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenSettings();

    private void ThemeToggle_Click(object sender, RoutedEventArgs e) =>
        model.SetTheme(Theme.IsDark ? AppTheme.Light : AppTheme.Dark);

    private void RefreshThemeToggle()
    {
        ThemeToggleIcon.Text = Theme.IsDark ? "\uE706" : "\uE708";
        ThemeToggleBtn.ToolTip = Theme.IsDark ? L.T("切换浅色外观") : L.T("切换深色外观");
    }

    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateOn.IsChecked == true);

    private void RefreshList()
    {
        // Timing per step, logged when the whole refresh is slow enough to be felt.
        var total = System.Diagnostics.Stopwatch.StartNew();
        var step = System.Diagnostics.Stopwatch.StartNew();
        long todoMs = 0, rowsMs = 0, treeMs = 0;
        void Report(string tail)
        {
            if (total.ElapsedMilliseconds >= 50)
                Log.Debug($"ui: list refresh {total.ElapsedMilliseconds} ms (todo {todoMs}, rows {rowsMs}, tree {treeMs}, {tail})");
        }
        RefreshListeningProject();
        listTimer.Stop();
        listTimer.Interval = TimeSpan.FromSeconds(1);
        listPending = false;
        listShown = DateTime.Now;
        RefreshListeningProject();
        RefreshTodoBadge();
        todoMs = step.ElapsedMilliseconds; step.Restart();
        var q = SearchBox.Text.Trim();
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var library = model.Store.CaptureLibrary(includeSearchText: q.Length > 0);
        var liveId = library.LiveId;
        if (liveId == null) revealedLiveId = null;
        // Filtered once: OrderGroups and the fallback below both need it, and full-text matching is
        // not free on a library searched with notes and transcripts.
        var visible = library.Meetings.Where(m => MatchesLibrary(m, q, liveId)).ToArray();
        var groups = library.OrderGroups(visible, includeArchivedGroups: archiveScope != 0).Select(group => (
            Group: group.Group ?? new SessionGroup("", L.T("未分组")),
            Rows: (IReadOnlyList<SessionRow>)group.Meetings.Select(meeting =>
            {
                var s = meeting.Session;
                return new SessionRow(s.Id, (s.Id == liveId ? "● " : "") + DisplayTitle(s),
                    L.F("{0:MM-dd HH:mm} · {1} · {2} 句", s.StartedAt.ToLocalTime(), Minutes(s), meeting.LineCount))
                    { Archived = IsArchivedInList(meeting, liveId) };
            }).ToArray(),
            ExportFolder: library.ExportFolders.GetValueOrDefault(group.Group?.Id ?? ""))).ToArray();
        var rowCount = groups.Sum(group => group.Rows.Count);
        rowsMs = step.ElapsedMilliseconds; step.Restart();
        var keep = selected;
        refreshingList = true;
        // Only counts and titles changed (a meeting running): those rows change in place. A new tree
        // would build every row again and drop the scroll position.
        var rebuilt = !UpdateMeetingTree(groups, q);
        if (rebuilt) BuildMeetingTree(groups, q);
        treeMs = step.ElapsedMilliseconds; step.Restart();
        EmptyText.Visibility = rowCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderLibraryEmpty(q);
        var shown = treeGroups.SelectMany(g => g.Children).ToList();
        var newLive = liveId != null && liveId != revealedLiveId ? shown.FirstOrDefault(r => r.Id == liveId) : null;
        var row = newLive ?? shown.FirstOrDefault(r => r.Id == keep);
        if (row == null)
        {
            // Groups start folded and 未分组 comes first, so the first row on show is not the newest
            // meeting any more. With nothing else to open, open the newest one (in the details,
            // without opening its group). The newest is found once here, not per row.
            var newestId = visible.MaxBy(m => m.Session.StartedAt)?.Session.Id;
            row = shown.FirstOrDefault(r => r.Id == newestId) ?? shown.FirstOrDefault();
        }
        if (row == null)
        {
            LeaveRecordingDetail();
            lines.Clear();
            refreshingList = false;
            searchRevision++;
            ClearHighlights();
            searchMatches.Clear();
            SearchNavigation.Visibility = Visibility.Collapsed;
            Detail.Visibility = Visibility.Collapsed;
            Report($"{rowCount} rows, rebuilt={rebuilt}, no detail");
            return;
        }
        // A new list drops the selection; selecting the same meeting again keeps its tab.
        if (newLive != null)
        {
            revealedLiveId = liveId;
            ClearMultiSelection();
            RevealMeetingRow(newLive.Id);
        }
        row.IsSelected = true;
        refreshingList = false;
        ShowDetail(row.Id, keepTab: true);
        Report($"{rowCount} rows, rebuilt={rebuilt}, detail {step.ElapsedMilliseconds}");
    }

    // Resuming opens the meeting for the live run without changing its saved archive state.
    private static bool IsArchivedInList(SessionStore.LibraryMeeting meeting, string? liveId) =>
        meeting.Archived && meeting.Session.Id != liveId;

    private static string Minutes(Session s)
    {
        var m = (int)Math.Round(s.Duration.TotalMinutes);
        return m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
    }

    private void Session_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!refreshingList && e.NewValue is SessionRow r) UiWatch.Time("open meeting", () => ShowDetail(r.Id, keepTab: false));
    }

    private void ShowDetail(string id, bool keepTab)
    {
        var s = model.Store.Get(id);
        if (s == null) { Detail.Visibility = Visibility.Collapsed; return; }
        var switched = selected != id;
        if (switched)
        {
            LeaveRecordingDetail();
            LibraryError.Visibility = Visibility.Collapsed;
        }
        selected = id;
        RefreshTranscriptActions(s);
        Detail.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        if (!TitleBox.IsKeyboardFocused) RenderTitle(s);
        // A live meeting can take over the details while the previous notes still have focus.
        if (userNotesSessionId != id) SaveUserNotes();
        if (userNotesSessionId != id || !UserNotesBox.IsKeyboardFocused)
        {
            userNotesSessionId = id;
            UserNotesBox.Text = s.UserNotes ?? "";
        }
        var starredCount = s.Lines.Count(l => l.Starred == true);
        UserNotesStarBadge.Visibility = starredCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (starredCount > 0) UiText.Set(UserNotesStarText, "Text", () => L.F("★ {0} 句已标星", starredCount));
        UserNotesSavedHint.Foreground = DesktopTheme.Brush("Muted");
        UiText.Set(UserNotesSavedHint, "Text", () => L.T("AI 整理纪要时会优先纳入"));
        var live = s.Id == model.LiveSessionId;
        UiText.Set(MeetingDate, "Text", () => L.F("{0:yyyy年M月d日 HH:mm}", s.StartedAt.ToLocalTime()));
        UiText.Set(MeetingMetrics, "Text", () => L.F("时长 {0} · {1} 句{2}",
            Minutes(s), s.Lines.Count, live ? L.T(" · 正在记录") : ""));
        RenderMeetingOrganization(s.Id);
        MeetingTodos.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        SetMeetingTodosChecked(s.IncludeInTodoCenter == true);
        if (switched) lines.Clear();
        var displayMode = model.SpeakerDisplayFor(s);
        var lap = System.Diagnostics.Stopwatch.StartNew();
        long headMs = lap.ElapsedMilliseconds, audioMs = 0, linesMs = 0, speakersMs = 0, snapsMs = 0;
        lap.Restart();
        if (model.Store.Snapshot(id) is { } snap)
        {
            audioMs = lap.ElapsedMilliseconds; lap.Restart();
            RenderAudioSection(snap);
            audioMs += lap.ElapsedMilliseconds; lap.Restart();
            LineVM.Sync(lines, snap, displayMode: displayMode, canReplay: currentAudioPath != null);
            linesMs = lap.ElapsedMilliseconds; lap.Restart();
            RenderSpeakers(snap);
            speakersMs = lap.ElapsedMilliseconds; lap.Restart();
            RenderSnapshots(snap);
            RenderCleaned(snap);
            snapsMs = lap.ElapsedMilliseconds; lap.Restart();
        }
        RenderSpeakerDisplayBox(s);
        RenderTemplateBox(s);
        var boxesMs = lap.ElapsedMilliseconds; lap.Restart();
        var generating = model.Notes.GeneratingId == id;
        var notesErr = !generating && model.Notes.LastFailedId == id ? model.Notes.LastError : null;
        UiText.Set(NotesBtn, "Content", () => generating ? L.T("整理中…") : s.Notes is { IsEmpty: false } ? L.T("重新整理纪要") : L.T("生成纪要"));
        NotesBtn.IsEnabled = !generating && s.Id != model.LiveSessionId;
        ResumeBtn.Visibility = s.Id != model.LiveSessionId && !model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        var groupArchived = model.Store.IsMeetingGroupArchived(id);
        ResumeBtn.IsEnabled = !groupArchived;
        UiText.Set(ResumeBtn, "ToolTip", () => L.T(groupArchived ? AppModel.RestoreMeetingGroupFirst : "继续此会议"));
        InsertLinesBtn.IsEnabled = s.Id != model.LiveSessionId;
        UiText.Set(NotesBtn, "ToolTip", () => generating ? L.T("AI 正在通读整场会议…") : s.Notes?.UpdatedAt is { } at ? L.F("纪要更新于 {0:M月d日 HH:mm}", at.ToLocalTime()) : "");
        var names = SpeakerLabels.NamesForNotes(s);
        var builtIn = model.TemplateFor(s).BuiltIn;
        var key = string.Join("|", s.Id, L.Language, model.Ai.HasKey, generating, notesErr ?? "", glossaryRevision, builtIn, displayMode, model.GlossaryFor(id),
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")),
            s.Notes is { IsEmpty: false } ? System.Text.Json.JsonSerializer.Serialize(s.Notes) : "");
        if (key == notesKey && NotesHost.Content != null)
        {
            var keyMs = lap.ElapsedMilliseconds; lap.Restart();
            FinishDetail(s, keepTab, switched);
            ReportDetail(keyMs);
            return;
        }
        notesKey = key;
        var keyBuiltMs = lap.ElapsedMilliseconds; lap.Restart();
        NotesHost.Content = BuildNotesContent(s, generating, notesErr, names, builtIn, displayMode);
        var notesMs = lap.ElapsedMilliseconds; lap.Restart();
        FinishDetail(s, keepTab, switched);
        ReportDetail(keyBuiltMs, notesMs);

        // Where a slow detail went, logged when the whole step is slow enough to be felt.
        void ReportDetail(long keyMs, long notes = 0)
        {
            var finish = lap.ElapsedMilliseconds;
            var all = audioMs + linesMs + speakersMs + snapsMs + boxesMs + keyMs + notes + finish;
            if (all >= 50)
                Log.Debug($"ui: detail {all} ms (audio {audioMs}, lines {linesMs}, speakers {speakersMs}, snapshots {snapsMs}, boxes {boxesMs}, key {keyMs}, notes {notes}, finish {finish}; {s.Lines.Count} lines)");
        }
    }

    private UIElement BuildNotesContent(Session s, bool generating, string? notesErr,
        IReadOnlyDictionary<int, string> names, bool builtIn, SpeakerDisplayMode displayMode)
    {
        if (s.Notes is { IsEmpty: false } n)
        {
            var context = model.GlossaryFor(s.Id);
            var view = model.Glossary.ScopeView(context.Template, context.Project);
            var review = new Dictionary<NoteTerm, TermReviewItem?>();
            TermReviewItem? Resolve(NoteTerm term)
            {
                if (!review.TryGetValue(term, out var item))
                    review[term] = item = model.GlossaryReview.Resolve(s.Id, term, context, model.Glossary, view);
                return item;
            }
            var rendered = NotesRenderer.Build(n, s.StartedAt, DesktopType.Body, cards: true, names: names, localizeHeadings: builtIn,
                termExtra: term => TermReviewButton(s.Id, term, Resolve(term)), displayMode: displayMode,
                termAction: () => ReviewButton(s.Id), foldTerm: term => Resolve(term)?.Status == TermReviewStatus.Known);
            if (!generating && string.IsNullOrEmpty(notesErr)) return rendered;

            var wrap = new StackPanel();
            wrap.Children.Add(BuildNotesStatusBanner(generating, notesErr, showingPrevious: true, previousAt: n.UpdatedAt));
            wrap.Children.Add(rendered);
            return wrap;
        }

        if (generating)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = L.T("AI 正在通读整场会议，整理完整纪要…"),
                FontSize = DesktopType.Label,
                FontWeight = FontWeights.SemiBold,
                Foreground = DesktopTheme.Brush("Primary"),
            });
            stack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Margin = new Thickness(0, 10, 0, 8),
                Foreground = DesktopTheme.Brush("Primary"),
                Background = DesktopTheme.Brush("PrimarySoft"),
                BorderThickness = new Thickness(0),
            });
            stack.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("DesktopHelper"),
                Margin = new Thickness(0),
                Text = L.T("较长的会议可能需要 10 ~ 40 秒，完成后会自动显示在这里。"),
            });
            return new Border { Style = (Style)FindResource("Panel"), Child = stack };
        }

        if (!string.IsNullOrEmpty(notesErr))
        {
            return BuildNotesStatusBanner(generating: false, notesErr);
        }

        var emptyStack = new StackPanel();
        emptyStack.Children.Add(UiText.Bind(new TextBlock
        {
            Style = (Style)FindResource("DesktopHelper"), FontSize = DesktopType.Label, Margin = new Thickness(0),
            Text = model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                                   : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"),
        }, ("Text", () => model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                                          : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"))));
        if (s.Id != model.LiveSessionId)
        {
            var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var btn = new Button
            {
                Content = model.Ai.HasKey ? L.T("生成纪要") : L.T("去配置 AI 服务"),
                Style = (Style)FindResource("PrimaryBtn"),
                Padding = new Thickness(16, 6, 16, 6),
            };
            btn.Click += Generate_Click;
            actionRow.Children.Add(btn);
            emptyStack.Children.Add(actionRow);
        }
        return new Border { Style = (Style)FindResource("Panel"), Child = emptyStack };
    }

    private Border BuildNotesStatusBanner(bool generating, string? notesErr, bool showingPrevious = false, DateTime? previousAt = null)
    {
        var stack = new StackPanel();
        if (generating)
        {
            stack.Children.Add(new TextBlock
            {
                Text = L.T("AI 正在重新整理整场会议纪要…"),
                FontSize = DesktopType.Label,
                FontWeight = FontWeights.SemiBold,
                Foreground = DesktopTheme.Brush("Primary"),
            });
            stack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = DesktopTheme.Brush("Primary"),
                Background = DesktopTheme.Brush("PrimarySoft"),
                BorderThickness = new Thickness(0),
            });
            return new Border
            {
                Background = DesktopTheme.Brush("PrimarySoft"),
                BorderBrush = DesktopTheme.Brush("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 12),
                Child = stack,
            };
        }

        stack.Children.Add(new TextBlock
        {
            Text = L.T(showingPrevious ? "本次纪要未更新" : "纪要生成未完成"),
            FontSize = DesktopType.Label,
            FontWeight = FontWeights.SemiBold,
            Foreground = DesktopTheme.Brush("PaperWarning"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = notesErr ?? L.T("纪要这次没刷新"),
            FontSize = DesktopType.Detail,
            Foreground = DesktopTheme.Brush("Ink"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10),
        });
        if (showingPrevious)
            stack.Children.Add(new TextBlock
            {
                Text = previousAt is { } at ? L.F("当前显示 {0:g} 版纪要。", at.ToLocalTime()) : L.T("当前仍显示上一次保存的纪要。"),
                FontSize = DesktopType.Detail,
                Foreground = DesktopTheme.Brush("Ink"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
            });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var retry = new Button
        {
            Content = L.T("重试生成"),
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 5, 14, 5),
        };
        retry.Click += Generate_Click;
        actions.Children.Add(retry);
        if (model.Notes.Status is NotesEngine.State.NoKey or NotesEngine.State.InvalidKey)
        {
            var cfg = new Button
            {
                Content = L.T("检查 AI 服务设置"),
                Style = (Style)FindResource("Btn"),
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(8, 0, 0, 0),
            };
            cfg.Click += Settings_Click;
            actions.Children.Add(cfg);
        }
        stack.Children.Add(actions);
        return new Border
        {
            Background = DesktopTheme.Brush("WarningBack"),
            BorderBrush = DesktopTheme.Brush("WarningLine"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack,
        };
    }

    private void OnNotesChanged()
    {
        if (waitingNotesSessionId is { } waiting && model.Notes.GeneratingId != waiting)
        {
            waitingNotesSessionId = null;
            if (model.Notes.LastFailedId == waiting && !string.IsNullOrWhiteSpace(model.Notes.LastError))
                model.Say(model.Notes.LastError);
        }
        RefreshSelectedDetails();
    }

    private void FinishDetail(Session s, bool keepTab, bool switched)
    {
        if (!keepTab && switched)
        {
            if (s.Notes is { IsEmpty: false }) TabNotes.IsChecked = true;
            else TabLines.IsChecked = true;
        }
        QueueSearch();
    }

    private bool settingMeetingTodos;

    private void SetMeetingTodosChecked(bool value)
    {
        settingMeetingTodos = true;
        try { MeetingTodos.IsChecked = value; }
        finally { settingMeetingTodos = false; }
    }

    private void MeetingTodos_Changed(object sender, RoutedEventArgs e)
    {
        // UI Automation toggles IsChecked without raising Click. Ignore only the state we render ourselves.
        if (settingMeetingTodos || selected is not { } id || id == model.LiveSessionId) return;
        if (model.Store.TrySetTodoCenterInclusion(id, MeetingTodos.IsChecked == true)) return;
        SetMeetingTodosChecked(model.Store.Get(id)?.IncludeInTodoCenter == true);
        Dialog.Confirm(this, L.T("未保存待办更改"), L.T("请检查会议文件是否可写，然后重试。"), L.T("确定"));
    }

    private SpeakersWindow? speakersWindow;
    private AskMeetingWindow? askWindow;
    private TodoCenterWindow? todoWindow;

    private void Todos_Click(object sender, RoutedEventArgs e)
    {
        if (todoWindow is { IsVisible: true })
        {
            todoWindow.Activate();
            return;
        }
        todoWindow = new TodoCenterWindow(model, id =>
        {
            ShowDetail(id, keepTab: false);
            TabNotes.IsChecked = true;
        }) { Owner = this };
        todoWindow.Closed += (_, _) => todoWindow = null;
        todoWindow.Show();
    }

    private void AskMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (askWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        askWindow?.Close();
        askWindow = new AskMeetingWindow(model, selected) { Owner = this };
        askWindow.Show();
    }

    private void RenderSpeakers(Session session)
    {
        var count = SpeakerLabels.VoiceNumbers(session).Count;
        SpeakersButton.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(SpeakersCount, "Text", () => L.F("发言人 · {0} 人", count));
    }

    private void Speakers_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (speakersWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        speakersWindow?.Close();
        speakersWindow = new SpeakersWindow(model, selected) { Owner = this };
        speakersWindow.Show();
    }

    public void ShowTab(bool notes)
    {
        TabNotes.IsChecked = notes;
        TabLines.IsChecked = !notes;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (NotesScroll == null || CleanedPane == null || LinesScroll == null || AudioReplayBar == null) return;
        var notes = TabNotes.IsChecked == true;
        var cleaned = TabCleaned.IsChecked == true;
        NotesScroll.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
        CleanedPane.Visibility = cleaned ? Visibility.Visible : Visibility.Collapsed;
        LinesScroll.Visibility = notes || cleaned ? Visibility.Collapsed : Visibility.Visible;
        if (cleaned && AudioReplayBar.Parent == LinesDock)
        {
            LinesDock.Children.Remove(AudioReplayBar);
            CleanedAudioSlot.Child = AudioReplayBar;
        }
        else if (!cleaned && AudioReplayBar.Parent == CleanedAudioSlot)
        {
            CleanedAudioSlot.Child = null;
            LinesDock.Children.Insert(1, AudioReplayBar);
        }
        if (selected != null && model.Store.Get(selected) is { } session) RefreshTranscriptActions(session);
    }

    // Let open dropdowns and other focused controls handle Escape before dismissing search.
    private void Records_KeyDown(object sender, KeyEventArgs e)
    {
        if (!SearchBar.IsKeyboardFocusWithin && !SearchToggle.IsKeyboardFocused)
            MeetingSelection_PreviewKeyDown(sender, e);
        if (e.Handled || e.Key != Key.Escape || SearchToggle.IsChecked != true) return;
        SearchToggle.IsChecked = false;
        e.Handled = true;
    }

    private void Find_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (SearchToggle.IsChecked == true) SearchBox.Focus();
        else SearchToggle.IsChecked = true;
        e.Handled = true;
    }

    private void SearchToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (SearchToggle.IsChecked == true)
        {
            SearchBar.Visibility = Visibility.Visible;
            SearchBox.Focus();
        }
        else
        {
            SearchBox.Clear();
            SearchBar.Visibility = Visibility.Collapsed;
            SearchToggle.Focus();
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        ClearMultiSelection();
        searchTimer.Stop();
        if (SearchBox.Text.Trim().Length == 0) RefreshList();
        else searchTimer.Start();
    }

    private void QueueSearch()
    {
        var revision = ++searchRevision;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision != searchRevision) return;
            var query = SearchBox.Text.Trim();
            var relocate = query != appliedQuery || selected != appliedSession;
            var previousIndex = searchIndex;
            if (query.Length == 0)
            {
                ClearHighlights();
                searchMatches.Clear();
                searchIndex = -1;
                appliedQuery = query;
                appliedSession = selected;
                SearchNavigation.Visibility = Visibility.Collapsed;
                return;
            }
            searchMatches.Clear();
            searchIndex = -1;
            foreach (var box in SelectableText.Descendants(NotesHost))
                foreach (var range in box.Highlight(query)) searchMatches.Add(new SearchMatch(box, range));
            // The transcript is searched in its lines' text, not in boxes: most of them aren't made.
            for (var i = 0; i < lines.Count; i++)
            {
                AddHits(i, lines[i].Src, false);
                if (lines[i].DstVisibility == Visibility.Visible) AddHits(i, lines[i].Dst ?? "", true);
            }
            void AddHits(int line, string text, bool dst)
            {
                var n = 0;
                for (var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
                    searchMatches.Add(new SearchMatch(null, null, line, dst, n++));
            }
            highlighted = query;
            foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight(query);
            appliedQuery = query;
            appliedSession = selected;
            SearchNavigation.Visibility = Visibility.Visible;
            if (searchMatches.Count > 0 && relocate) MoveSearch(1);
            else
            {
                searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(previousIndex, 0, searchMatches.Count - 1);
                SearchCount.Text = searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}";
            }
        }));
    }

    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0) return;
        searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        ShowTab(match.Notes);
        UpdateLayout();
        var (box, range) = match.Notes ? (match.Box, match.Range) : LineHit(match);
        if (box != null)
        {
            var rect = range?.Start.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward) ?? Rect.Empty;
            if (rect.IsEmpty) box.BringIntoView();
            else box.BringIntoView(rect);
        }
        SearchCount.Text = $"{searchIndex + 1} / {searchMatches.Count}";
    }

    /// A transcript hit's box and range: its line is brought into view first, which makes it.
    private (SelectableText? Box, System.Windows.Documents.TextRange? Range) LineHit(SearchMatch match)
    {
        if (match.Line < 0 || match.Line >= lines.Count) return (null, null);
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(match.Line);
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(match.Line) is not DependencyObject item) return (null, null);
        var boxes = SelectableText.Descendants(item).ToList();
        var box = match.InDst ? boxes.ElementAtOrDefault(1) : boxes.FirstOrDefault();
        var ranges = box?.Highlight(highlighted);
        return (box, ranges?.ElementAtOrDefault(match.Nth));
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// A transcript line coming into view takes the search's highlight.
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

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (searchTimer.IsEnabled)
        {
            searchTimer.Stop();
            RefreshList();
            e.Handled = true;
            return;
        }
        MoveSearch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
        e.Handled = true;
    }

    internal AsrChoicePicker ListenModelPicker { get; } = new();
    private readonly RealtimeStartPicker listenPicker;
    private bool? previousTodoPreference;
    private readonly TextBlock listenModelHint = new()
    {
        FontSize = DesktopType.Detail, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0),
    };

    private void RefreshListeningProject()
    {
        var listening = model.IsListening;
        LiveBtn.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
        ListenOptions.Visibility = listening ? Visibility.Collapsed : Visibility.Visible;
        ListenBtn.IsEnabled = listening || !model.IsStartingMeeting;
        ListenTodos.IsEnabled = !model.IsStartingMeeting;
        var todoPreference = model.Settings.IncludeNewMeetingsInTodoCenter;
        if (previousTodoPreference != todoPreference || listening)
            ListenTodos.IsChecked = previousTodoPreference = todoPreference;
        if (!listening) listenPicker.Refresh();
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        var app = (App)Application.Current;
        if (ListenBtn.ListeningRun is { } run) app.RequestEndMeeting(run, ListenBtn);
        else await app.StartSelectedMeeting(ListenTodos.IsChecked == true);
    }

    private async void ResumeMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        await ResumeSessionAsync(selected);
    }

    private async Task ResumeSessionAsync(string sessionId)
    {
        if (model.IsListening) return;
        if (model.Store.IsMeetingGroupArchived(sessionId))
        {
            model.Say(L.T(AppModel.RestoreMeetingGroupFirst));
            return;
        }
        await ((App)Application.Current).ResumeMeeting(sessionId);
        if (archiveScope == 2 && model.LiveSessionId == sessionId) ActiveScope.IsChecked = true;
        Refresh();
    }

    private void InsertLines_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || selected == model.LiveSessionId) return;
        var snap = model.Store.Snapshot(selected);
        if (snap == null) return;
        var entries = InsertLinesWindow.Ask(this, snap, model.Settings.SpeakerDisplay);
        if (entries == null || entries.Count == 0) return;
        var added = model.Store.InsertLines(selected, entries);
        if (added > 0)
        {
            ShowDetail(selected, keepTab: true);
            TabLines.IsChecked = true;
            model.Say(L.F("已补录 {0} 句内容，可点击「生成纪要」更新纪要", added));
        }
    }

    private bool fillingTemplates;
    private bool fillingSpeakerDisplay;

    private static string SpeakerDisplayLabel(SpeakerDisplayMode mode) => mode switch
    {
        SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"),
        SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"),
        _ => L.T("仅姓名"),
    };

    private void RenderSpeakerDisplayBox(Session s)
    {
        if (SpeakerDisplayBox.IsDropDownOpen) return;
        fillingSpeakerDisplay = true;
        SpeakerDisplayBox.Items.Clear();
        var current = s.SpeakerDisplay?.ToString() ?? "";
        var options = new (string Tag, string Text)[]
        {
            ("", L.F("跟随默认（{0}）", SpeakerDisplayLabel(model.Settings.SpeakerDisplay))),
            (nameof(SpeakerDisplayMode.Name), L.T("仅姓名")),
            (nameof(SpeakerDisplayMode.NameWithNumber), L.T("姓名（编号）")),
            (nameof(SpeakerDisplayMode.NumberOnly), L.T("仅编号（匿名）")),
        };
        var labelTemplate = (DataTemplate)FindResource("DesktopPhraseComboText");
        foreach (var (tag, text) in options)
        {
            var item = new ComboBoxItem { Content = text, ContentTemplate = labelTemplate, Tag = tag };
            SpeakerDisplayBox.Items.Add(item);
            if (tag == current) SpeakerDisplayBox.SelectedItem = item;
        }
        if (SpeakerDisplayBox.SelectedItem == null && SpeakerDisplayBox.Items.Count > 0) SpeakerDisplayBox.SelectedIndex = 0;
        fillingSpeakerDisplay = false;
    }

    private void SpeakerDisplay_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingSpeakerDisplay || selected == null || SpeakerDisplayBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        SpeakerDisplayMode? picked = Enum.TryParse<SpeakerDisplayMode>(tag, out var parsed) ? parsed : null;
        var s = model.Store.Get(selected);
        if (s == null || s.SpeakerDisplay == picked) return;
        model.Store.SetSpeakerDisplay(selected, picked);
        ShowDetail(selected, keepTab: true);
    }

    /// The meeting's template: its own pick, else the default (marked so).
    private void RenderTemplateBox(Session s)
    {
        if (TemplateBox.IsDropDownOpen) return;
        fillingTemplates = true;
        TemplateBox.Items.Clear();
        var chosen = model.TemplateFor(s).Id;
        var labelTemplate = (DataTemplate)FindResource("RecordTemplateText");
        foreach (var t in model.Templates)
        {
            var item = UiText.Bind(new ComboBoxItem
            {
                Content = t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name,
                ContentTemplate = labelTemplate, Tag = t.Id, ToolTip = t.BuiltIn ? L.T(t.Description) : t.Description,
            }, ("Content", () => t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name));
            TemplateBox.Items.Add(item);
            if (t.Id == chosen) TemplateBox.SelectedItem = item;
        }
        fillingTemplates = false;
    }

    /// A new template for this meeting: rewrite its notes in that shape (a live meeting picks it up
    /// at its next update).
    private void Template_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingTemplates || selected == null || TemplateBox.SelectedItem is not ComboBoxItem { Tag: string tid }) return;
        var s = model.Store.Get(selected);
        if (s == null || model.TemplateFor(s).Id == tid) return;
        model.Store.SetTemplate(selected, tid == model.Settings.DefaultTemplateId ? null : tid);
        if (selected == model.LiveSessionId)
        {
            UiText.Set(NotesBtn, "ToolTip", () => L.T("下一次更新起按新模板整理"));
            model.Notes.UpdateNow();
            return;
        }
        if (model.Ai.HasKey && s.Lines.Count > 0)
        {
            model.Notes.Generate(selected);
            ShowDetail(selected, keepTab: true);
            TabNotes.IsChecked = true;
        }
    }

    private void Glossary_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenGlossary();

    private void StickyNotes_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenStickyNotes();

    /// 整理术语…, with how many differences still wait, so the card says what is left without opening it.
    private UIElement ReviewButton(string id) => TermAction(ReviewLabel(id), () =>
    {
        if (model.Store.Get(id) is not { } session) return;
        ReviewTerms(id, model.GlossaryReview.Collect([session], s => model.GlossaryFor(s.Id), model.Glossary,
            new HashSet<string>(), includeKnown: true));
    });

    private string ReviewLabel(string id)
    {
        if (model.Store.Get(id) is not { } session) return L.T("整理术语…");
        var pending = model.GlossaryReview.Collect([session], s => model.GlossaryFor(s.Id), model.Glossary, new HashSet<string>()).Count;
        return pending > 0 ? L.F("整理术语（{0}）…", pending) : L.T("整理术语…");
    }

    internal UIElement? LearnButton(string id, NoteTerm term) =>
        TermReviewButton(id, term, model.GlossaryReview.Resolve(id, term, model.GlossaryFor(id), model.Glossary));

    private Button? TermReviewButton(string id, NoteTerm term, TermReviewItem? item)
    {
        if (item == null) return null;
        string Label(TermReviewItem row) => row.Status switch
        {
            TermReviewStatus.Known => L.F("{0} · 编辑词条…", GlossaryScopeUi.ScopeName(model.Store, row.Project)),
            TermReviewStatus.NewMisheard => L.F("{0} · 补充误听…", GlossaryScopeUi.ScopeName(model.Store, row.Project)),
            TermReviewStatus.Similar or TermReviewStatus.Conflict => L.T("查看词库对照…"),
            _ => L.T("编辑后加入…"),
        };
        return TermAction(Label(item), () =>
        {
            var context = model.GlossaryFor(id);
            var current = GlossaryReview.ReviewTerms(model.Store.Get(id)?.Notes).FirstOrDefault(t => Glossary.SameText(t.Name, term.Name.Trim()));
            if (current == null) { RefreshSelectedDetails(); return; }
            if (model.GlossaryReview.Resolve(id, current, context, model.Glossary) is not { } fresh) return;
            if (fresh is { Status: TermReviewStatus.Known, Target: { } known })
                new GlossaryWindow(model, initialProject: known.Project, termId: known.TermId, reviewItem: fresh) { Owner = this }.ShowDialog();
            else ReviewTerms(id, [fresh]);
        });
    }

    private Button TermAction(string label, Action action)
    {
        var b = new Button { Content = label, Style = (Style)FindResource("GhostBtn"), FontSize = DesktopType.Label,
            Padding = new Thickness(4, 3, 4, 3), HorizontalAlignment = HorizontalAlignment.Left };
        b.Click += (_, _) => action();
        return b;
    }

    private void ReviewTerms(string id, IReadOnlyList<TermReviewItem> terms)
    {
        var window = new GlossaryCandidatesWindow(model, terms, meetingId: id) { Owner = this };
        window.ShowDialog();
        glossaryRevision++;
        if (selected == id) RefreshSelectedDetails();
    }

    /// Right-click on a transcript line: copy, correct the selected word into the glossary, or edit/delete the line.
    private void Src_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not SelectableText box) return;
        var picked = box.Selection.Text.Trim();
        var menu = new ContextMenu();
        DesktopTheme.Attach(menu);
        menu.Items.Add(new MenuItem { Header = L.T("复制"), Command = ApplicationCommands.Copy, CommandTarget = box });
        var meetingId = selected;
        var usable = meetingId != null && picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var fix = new MenuItem
        {
            Header = usable ? L.F("改正「{0}」并加入词库…", picked) : L.T("选中认错的字，可以改正并加入词库"),
            IsEnabled = usable,
        };
        if (meetingId != null) fix.Click += (_, _) => FixWord(meetingId, picked);
        menu.Items.Add(fix);
        if (box.DataContext is LineVM vm && selected != null)
        {
            menu.Items.Add(new Separator());
            var edit = new MenuItem { Header = L.T("编辑此句…") };
            edit.Click += (_, _) => EditLine(vm);
            menu.Items.Add(edit);
            var del = new MenuItem
            {
                Header = L.T("删除此句"),
                Foreground = DesktopTheme.Brush("DangerText"),
            };
            del.Click += (_, _) => DeleteLineConfirm(vm);
            menu.Items.Add(del);
        }
        box.ContextMenu = menu;
    }

    private void EditLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm }) return;
        e.Handled = true;
        EditLine(vm);
    }

    private void EditLine(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var line = s.Lines.FirstOrDefault(l => l.Id == vm.Id);
        if (line == null) return;
        if (LineEditWindow.Ask(this, vm.Who, vm.Time, line.Src, line.Dst) is not { } answer) return;
        if (answer.Deleted)
        {
            if (model.DeleteLine(id, vm.Id))
            {
                ShowDetail(id, keepTab: true);
                model.Say(L.T("已删除该句"));
            }
            return;
        }
        if (model.UpdateLineText(id, vm.Id, answer.Src, answer.Dst))
        {
            ShowDetail(id, keepTab: true);
            model.Say(L.T("已保存修改"));
        }
    }

    private void DeleteLineConfirm(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        if (s.Lines.All(l => l.Id != vm.Id)) return;
        if (!LineEditWindow.ConfirmDelete(this)) return;
        if (model.DeleteLine(id, vm.Id))
        {
            ShowDetail(id, keepTab: true);
            model.Say(L.T("已删除该句"));
        }
    }

    internal void FixWord(string id, string heard)
    {
        if (model.Store.Get(id) is not { } s) return;
        var count = s.Lines.Sum(l => Glossary.CountOf(l.Src, heard));
        if (TermFixWindow.Ask(this, heard, count) is not { } answer) return;
        var context = model.GlossaryFor(id);
        // The correction the user typed is a new spelling for the transcript: resolve it as a candidate so
        // a word the glossary already has offers to append rather than make a second entry.
        var term = new NoteTerm { Name = answer.Text, Heard = answer.Text == heard ? [] : [heard] };
        var item = model.GlossaryReview.Resolve(id, term, context, model.Glossary, respectIgnored: false, useAssociation: false);
        if (item == null) return;
        if (item is { Status: TermReviewStatus.Known, TargetTerm: { } known })
        {
            // The first dialog already asked whether to correct this meeting. There is nothing left to
            // write to the glossary, but the user can still apply that correction to the old transcript.
            if (answer.Everywhere) ApplyMeetingCorrection(id, heard, known.Text);
            return;
        }
        var review = new GlossaryCandidatesWindow(model, [item with { Manual = true }], meetingId: id) { Owner = this };
        review.ShowDialog();
        if (review.SavedCount > 0 && answer.Everywhere) ApplyMeetingCorrection(id, heard, review.LastSavedText!);
    }


    internal void ApplyMeetingCorrection(string id, string heard, string text)
    {
        var changed = model.CorrectMeeting(id, heard, text);
        if (changed > 0) model.Say(L.F("已加入词库，这场会议改正了 {0} 处", changed));
    }

    private bool LearnForMeeting(string id, string text, IEnumerable<string> misheard, string note = "")
    {
        if (!model.Store.TryGroupOf(id, out var project))
        {
            model.Say(L.T("会议已不存在。"));
            return false;
        }
        var result = model.Glossary.LearnIn(project, text, misheard, note);
        if (result == GlossaryWriteResult.Saved) return true;
        model.Say(GlossaryScopeUi.Error(result));
        return false;
    }

    private void Templates_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).OpenTemplates(selected is { } id ? model.TemplateFor(model.Store.Get(id)).Id : null);

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        StartGenerateNotes(selected);
    }

    private void StartGenerateNotes(string id)
    {
        var s = model.Store.Get(id);
        if (s == null) return;
        if (!model.Ai.HasKey)
        {
            model.Say(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
            ((App)Application.Current).OpenSettings();
            return;
        }
        if (s.Lines.Count == 0)
        {
            model.Say(L.T("这场会议还没有对话内容"));
            return;
        }
        waitingNotesSessionId = id;
        TabNotes.IsChecked = true;
        model.Notes.Generate(id);
        notesKey = null;
        ShowDetail(id, keepTab: true);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var menu = ExportBtn.ContextMenu;
        if (!PrepareExportMenu(menu)) return;
        menu.IsOpen = true;
    }

    private void Export_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // WPF opens the existing menu after this event. Replacing or opening it here can re-enter Opening.
        e.Handled = !PrepareExportMenu(ExportBtn.ContextMenu);
    }

    internal ContextMenu BuildExportMenu()
    {
        var menu = new ContextMenu { Placement = ExportBtn.ContextMenu.Placement };
        DesktopTheme.Attach(menu);
        PrepareExportMenu(menu);
        return menu;
    }

    private bool PrepareExportMenu(ContextMenu menu)
    {
        if (menu.IsOpen) return true;
        menu.Items.Clear();
        if (selected is not { } id) return false;

        menu.PlacementTarget = ExportBtn;
        menu.LayoutTransform = ZoomContent.LayoutTransform;
        menu.Resources[typeof(MenuItem)] = FindResource("DesktopRecordMenuItem");
        var draftFormats = new (string Label, ManualDraftExport.Format Format)[]
        {
            ("Word 文档 (.docx)", ManualDraftExport.Format.Word),
            ("导出 Markdown…", ManualDraftExport.Format.Markdown),
            ("文本 (.txt)", ManualDraftExport.Format.Text),
        };
        foreach (var (label, format) in draftFormats)
        {
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += (_, _) => ChooseManualDrafts(id, format);
            menu.Items.Add(item);
        }
        if (model.Store.Get(id)?.Cleaned is { Paragraphs.Count: > 0 })
        {
            menu.Items.Add(new Separator());
            var cleanedItem = UiText.Bind(new MenuItem(), ("Header", () => L.T("整理稿（纯文本）")));
            cleanedItem.Click += async (_, _) => await ExportTo(id, "cleaned-txt");
            menu.Items.Add(cleanedItem);
        }
        var hasImages = model.Store.Get(id)?.Snapshots is { Count: > 0 };
        AddWebExport("HTML（不含图片）", "html");
        if (hasImages) AddWebExport("HTML（含图片）", "html-images");
        menu.Items.Add(new Separator());
        var subtitles = new (string Label, string Format)[]
        {
            ("双语字幕 (.srt)", "srt-bilingual"),
            ("原文字幕 (.srt)", "srt-source"),
            ("双语字幕 (.vtt)", "vtt-bilingual"),
        };
        foreach (var (label, format) in subtitles)
        {
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += async (_, _) => await ExportTo(id, format);
            menu.Items.Add(item);
        }
        var failedDrafts = model.Store.FailedGroupExports(id);
        if (failedDrafts.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var draft in failedDrafts)
            {
                var retry = UiText.Bind(new MenuItem(), ("Header", () => L.F("重试自动导出：{0}", AppModel.DraftLabel(draft))));
                retry.Click += (_, _) => model.Store.RetryGroupExport(id, draft);
                menu.Items.Add(retry);
            }
        }
        menu.Items.Add(new Separator());
        if (AudioArchive.Identify(model.Store.SessionFolder(id)) is { } recording)
        {
            AddRecordingAction("打开录音文件", (_, _) => LaunchRecording(id, reveal: false));
            AddRecordingAction("在文件夹中显示", (_, _) => LaunchRecording(id, reveal: true));
            AddRecordingAction(SaveRecordingLabel, async (_, _) => await SaveRecording(id, recording));
        }
        else
        {
            var hintKey = id == model.Store.LiveId
                ? "暂无本地录音" : "本场会议未保留本地录音，可在「设置 › 会议」开启录音回听";
            var hint = UiText.Bind(new TextBlock
            {
                Foreground = DesktopTheme.Brush("Muted"),
                FontSize = DesktopType.Detail,
                MaxWidth = 260,
                TextWrapping = TextWrapping.Wrap,
            }, ("Text", () => L.T(hintKey)));
            menu.Items.Add(new MenuItem { Header = hint, IsEnabled = false, Focusable = false });
        }
        return true;

        void AddWebExport(string label, string format)
        {
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += async (_, _) => await ExportTo(id, format);
            menu.Items.Add(item);
        }

        void AddRecordingAction(string label, RoutedEventHandler handler)
        {
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += handler;
            menu.Items.Add(item);
        }
    }

    private async Task ExportTo(string id, string format)
    {
        if (model.Store.Snapshot(id) is not { } s) return;
        if (format is "html" or "html-images" && !HtmlExport.CanExport(s))
        {
            model.Say(L.T("这场会议还没有对话内容"));
            return;
        }
        var (extension, filter) = format switch
        {
            "html" or "html-images" => (".html", "HTML (.html)"),
            "srt-bilingual" => (".srt", L.T("双语字幕 (.srt)")),
            "srt-source" => (".srt", L.T("原文字幕 (.srt)")),
            "vtt-bilingual" => (".vtt", L.T("双语字幕 (.vtt)")),
            _ => (".txt", L.T("文本 (.txt)")),
        };
        var protectExisting = format == "cleaned-txt";
        var target = PickExportFile(s.SuggestedFileName(extension), extension, filter, protectExisting);
        if (target == null) return;
        var folder = Path.GetDirectoryName(target)!;
        var temporary = Path.Combine(folder, $".huiyi-{Guid.NewGuid():N}.tmp");
        try
        {
            var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            switch (format)
            {
                case "html":
                case "html-images":
                    var images = format == "html-images" ? model.Store.SessionFolder(s.Id) : null;
                    var display = model.Settings.SpeakerDisplay;
                    await Task.Run(() =>
                    {
                        using var writer = new StreamWriter(temporary);
                        HtmlExport.Write(writer, s, display, images);
                    });
                    if (new FileInfo(temporary).Length == 0) return;
                    break;
                case "srt-bilingual":
                    File.WriteAllText(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, model.Settings.SpeakerDisplay), utf8NoBom);
                    break;
                case "srt-source":
                    File.WriteAllText(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.SourceOnly, includeSpeaker: false, model.Settings.SpeakerDisplay), utf8NoBom);
                    break;
                case "cleaned-txt":
                    File.WriteAllText(temporary, TranscriptExport.Cleaned(s, model.Settings.SpeakerDisplay, markdown: false), utf8NoBom);
                    break;
                case "vtt-bilingual":
                    File.WriteAllText(temporary, TranscriptExport.Vtt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, model.Settings.SpeakerDisplay), utf8NoBom);
                    break;
            }
            File.Move(temporary, target, overwrite: !protectExisting);
            Native.Open(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Debug($"export: failed {error.GetType().Name}");
            Dialog.Confirm(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"), L.T("确定"));
        }
        finally { if (File.Exists(temporary)) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }

    private void MeetingTitle_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 580;
        Grid.SetColumnSpan(TitleBox, compact ? 2 : 1);
        Grid.SetRow(MeetingTitleActions, compact ? 1 : 0);
        Grid.SetColumn(MeetingTitleActions, compact ? 0 : 1);
        Grid.SetColumnSpan(MeetingTitleActions, compact ? 2 : 1);
        MeetingTitleActions.Margin = compact ? new Thickness(0, 5, 0, 2) : default;
    }

    private void MeetingFacts_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        // Give the date and participation control the full row at the minimum detail width.
        var compact = e.NewSize.Width < 420;
        Grid.SetColumnSpan(MeetingSummary, compact ? 2 : 1);
        Grid.SetRow(SpeakersButton, compact ? 1 : 0);
        SpeakersButton.Margin = compact ? new Thickness(0, 4, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private void HeaderToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (NotesTools == null) return;
        var width = e.NewSize.Width;
        var separateTools = width < 700;
        var separateAction = width < 550;
        Grid.SetRow(NotesTools, separateTools ? 1 : 0);
        Grid.SetColumn(NotesTools, separateTools ? 0 : 1);
        Grid.SetColumnSpan(NotesTools, separateTools ? 2 : 1);
        NotesTools.Margin = separateTools ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);

        Grid.SetRow(NotesBtn, separateAction ? 1 : 0);
        Grid.SetColumn(NotesBtn, separateAction ? 0 : 2);
        Grid.SetColumnSpan(NotesBtn, separateAction ? 3 : 1);
        NotesBtn.Margin = separateAction ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);
        // On the minimum-width detail pane the capped selectors still have to fit side by side.
        var pickerSpace = Math.Max(0, width - TemplateBox.Margin.Left);
        SpeakerDisplayBox.MaxWidth = Math.Min(184, pickerSpace / 2);
        TemplateBox.MaxWidth = Math.Min(210, pickerSpace - SpeakerDisplayBox.MaxWidth);
    }

    private void AudioReplayBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 460;
        Grid.SetRow(AudioSlider, compact ? 1 : 0);
        Grid.SetColumn(AudioSlider, compact ? 0 : 2);
        Grid.SetColumnSpan(AudioSlider, compact ? 5 : 1);
        AudioSlider.Margin = compact ? new Thickness(0, 8, 0, 0) : default;
    }

    private void Title_LostFocus(object sender, RoutedEventArgs e) => SaveTitle();

    private void UserNotes_TextChanged(object sender, TextChangedEventArgs e)
    {
        UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UserNotes_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UserNotesCard.BorderBrush = DesktopTheme.Brush("Primary");
    }

    private void UserNotes_LostFocus(object sender, RoutedEventArgs e)
    {
        UserNotesCard.BorderBrush = DesktopTheme.Brush("Line");
        if (!SaveUserNotes()) return;
        UserNotesSavedHint.Foreground = DesktopTheme.Brush("PaperSuccess");
        UserNotesSavedHint.Text = L.T("✓ 已保存");
    }

    private bool SaveUserNotes()
    {
        if (userNotesSessionId is not { } id || model.Store.Get(id) is not { } s) return false;
        var next = string.IsNullOrWhiteSpace(UserNotesBox.Text) ? null : UserNotesBox.Text.Trim();
        if (string.Equals(s.UserNotes, next, StringComparison.Ordinal)) return false;
        model.Store.SetUserNotes(id, next);
        return true;
    }

    private async void CaptureSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var prevState = WindowState;
        WindowState = WindowState.Minimized;
        await Task.Delay(180);
        byte[]? png = null;
        try { png = ScreenSnipWindow.Capture(); }
        finally { WindowState = prevState == WindowState.Minimized ? WindowState.Normal : prevState; Activate(); }
        if (png == null) return;
        var t = s.Id == model.LiveSessionId
            ? Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds)
            : s.Lines.LastOrDefault()?.T ?? 0;
        model.AttachSnapshot(id, t, png);
        ShowDetail(id, keepTab: true);
    }

    private void RenderSnapshots(Session session)
    {
        SnapshotsStrip.Children.Clear();
        var items = session.Snapshots;
        if (items == null || items.Count == 0)
        {
            SnapshotsCard.Visibility = Visibility.Collapsed;
            return;
        }
        SnapshotsCard.Visibility = Visibility.Visible;
        SnapshotsCountText.Text = L.F("{0} 张截图", items.Count);
        var folder = Path.Combine(model.Store.SessionFolder(session.Id), "snapshots");
        var localStart = session.StartedAt.ToLocalTime();

        foreach (var snap in items.OrderBy(x => x.T))
        {
            var imgPath = Path.Combine(folder, snap.FileName);
            if (!File.Exists(imgPath)) continue;

            var tile = new Border
            {
                Width = 204,
                Background = DesktopTheme.Brush("InputBack"),
                BorderBrush = DesktopTheme.Brush("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 10, 0),
            };
            var stack = new StackPanel();

            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 360;
            bmp.UriSource = new Uri(imgPath);
            bmp.EndInit();
            bmp.Freeze();

            var thumbBorder = new Border
            {
                Height = 104,
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                Background = System.Windows.Media.Brushes.Black,
                Child = new Image { Source = bmp, Stretch = System.Windows.Media.Stretch.UniformToFill },
                ToolTip = L.T("点击查看大图"),
            };
            var capturedPath = imgPath;
            var capturedTime = NotesPrompt.ClockAt(localStart, snap.T);
            thumbBorder.MouseLeftButtonUp += (_, _) => ShowImageLightbox(capturedPath, capturedTime, snap.Caption);
            stack.Children.Add(thumbBorder);

            var meta = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            var delBtn = new Button
            {
                Content = "×",
                Style = (Style)FindResource("GhostBtn"),
                FontSize = 12,
                Padding = new Thickness(5, 0, 5, 0),
                ToolTip = L.T("删除截图"),
            };
            var snapId = snap.Id;
            var sid = session.Id;
            delBtn.Click += (_, _) =>
            {
                if (!Dialog.Confirm(this, L.T("删除截图"), L.T("截图删除后无法恢复。"), L.T("删除"), danger: true)) return;
                model.Store.RemoveSnapshot(sid, snapId);
                ShowDetail(sid, keepTab: true);
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            meta.Children.Add(delBtn);

            TextBlock? visionError = null;
            if (string.IsNullOrWhiteSpace(snap.Caption) && model.Ai.HasKey)
            {
                var visionBtn = new Button
                {
                    Content = L.T("AI 识图"),
                    Style = (Style)FindResource("GhostBtn"),
                    FontSize = DesktopType.Label,
                    Foreground = DesktopTheme.Brush("Primary"),
                    Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(0, 0, 2, 0),
                };
                visionError = new TextBlock
                {
                    Text = L.T("当前模型暂不支持识图，请换用支持视觉的模型"),
                    FontSize = DesktopType.Detail,
                    Foreground = DesktopTheme.Brush("PaperWarning"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                    Visibility = Visibility.Collapsed,
                };
                var errorText = visionError;
                visionBtn.Click += async (_, _) =>
                {
                    visionBtn.IsEnabled = false;
                    errorText.Visibility = Visibility.Collapsed;
                    visionBtn.Content = L.T("识图中…");
                    var ok = await model.DescribeSnapshotAsync(sid, snapId);
                    if (ok) { ShowDetail(sid, keepTab: true); return; }
                    // Stay on the card: say what happened where the button was, and let the user try again.
                    model.Say(L.T("当前模型暂不支持识图，请换用支持视觉的模型"));
                    errorText.Visibility = Visibility.Visible;
                    visionBtn.Content = L.T("AI 识图");
                    visionBtn.IsEnabled = true;
                };
                DockPanel.SetDock(visionBtn, Dock.Right);
                meta.Children.Add(visionBtn);
            }

            meta.Children.Add(new TextBlock
            {
                Text = capturedTime,
                FontSize = DesktopType.Detail,
                FontWeight = FontWeights.SemiBold,
                Foreground = DesktopTheme.Brush("Primary"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(meta);
            if (visionError != null) stack.Children.Add(visionError);

            if (!string.IsNullOrWhiteSpace(snap.Caption))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = snap.Caption,
                    FontSize = DesktopType.Detail,
                    Foreground = DesktopTheme.Brush("Muted"),
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 52,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 4, 0, 0),
                    ToolTip = snap.Caption,
                });
            }

            tile.Child = stack;
            SnapshotsStrip.Children.Add(tile);
        }
    }

    private void ShowImageLightbox(string imagePath, string clock, string? caption)
    {
        if (!File.Exists(imagePath)) return;
        var full = new System.Windows.Media.Imaging.BitmapImage();
        full.BeginInit();
        full.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        full.UriSource = new Uri(imagePath);
        full.EndInit();
        full.Freeze();

        var win = new Window
        {
            Owner = this,
            Title = $"{L.T("会议截图")} · {clock}",
            Width = Math.Min(1100, SystemParameters.WorkArea.Width * 0.85),
            Height = Math.Min(760, SystemParameters.WorkArea.Height * 0.85),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x18, 0x22)),
        };
        var dock = new DockPanel();
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var capBar = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x22, 0x33)),
                Padding = new Thickness(18, 12, 18, 12),
                Child = new TextBlock
                {
                    Text = caption,
                    Foreground = System.Windows.Media.Brushes.White,
                    FontSize = DesktopType.Caption,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            DockPanel.SetDock(capBar, Dock.Bottom);
            dock.Children.Add(capBar);
        }
        dock.Children.Add(new Image { Source = full, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(14) });
        win.Content = dock;
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
    }

    private void ExpandNotes_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        new ScratchpadWindow(s, text =>
        {
            model.Store.SetUserNotes(id, text);
            if (userNotesSessionId != id) return;
            UserNotesBox.Text = text ?? "";
            UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            UserNotesSavedHint.Foreground = DesktopTheme.Brush("PaperSuccess");
            UserNotesSavedHint.Text = L.T("✓ 已保存");
        }) { Owner = this }.ShowDialog();
    }

    private void LeaveRecordingDetail()
    {
        if (selected is not { } previous) return;
        // Clear selection so the rename coordinator does not reopen the old recording.
        selected = null;
        ApplyAudioPath(null);
        model.Store.RetryRecordingTitle(previous);
    }

    private void RenderAudioSection(Session session)
    {
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(session.Id));
        ApplyAudioPath(path);
    }

    private void ApplyAudioPath(string? path)
    {
        if (!string.Equals(path, currentAudioPath, StringComparison.OrdinalIgnoreCase))
        {
            audioTimer.Stop();
            audioPlayer.Unload();
        }
        currentAudioPath = path;
        foreach (var line in lines) line.CanReplay = path != null;
        AudioReplayBar.Visibility = path != null ? Visibility.Visible : Visibility.Collapsed;
        AudioFileMissing.Visibility = path == null && selected != model.Store.LiveId ? Visibility.Visible : Visibility.Collapsed;
        if (path != null)
        {
            audioPlayer.Load(path);
            RefreshAudioBar();
        }
    }

    private void RefreshAudioBar()
    {
        if (currentAudioPath == null || !audioPlayer.IsLoaded)
        {
            audioTimer.Stop();
            return;
        }
        AudioPlayBtn.Content = audioPlayer.IsPlaying ? "⏸" : "▶";
        var pos = audioPlayer.PositionSeconds;
        var dur = Math.Max(0.1, audioPlayer.DurationSeconds);
        AudioClockText.Text = $"{TranscriptExport.Clock(pos)} / {TranscriptExport.Clock(dur)}";
        if (!draggingAudioSlider)
        {
            AudioSlider.Maximum = dur;
            AudioSlider.Value = Math.Clamp(pos, 0, dur);
        }
        if (audioPlayer.IsPlaying && !audioTimer.IsEnabled) audioTimer.Start();
        else if (!audioPlayer.IsPlaying && audioTimer.IsEnabled) audioTimer.Stop();
    }

    private void PlayLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm }) return;
        e.Handled = true;
        PlayFrom(vm.T);
    }

    /// Plays the meeting's recording from `t` seconds (a transcript line's or a 整理稿 paragraph's start).
    private void PlayFrom(double t)
    {
        if (selected is not { } id) return;
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        ApplyAudioPath(path);
        if (path == null)
        {
            model.Say(L.T("本场会议未保留本地录音，可在「设置 › 会议」开启录音回听"));
            return;
        }
        if (!audioPlayer.IsLoaded)
        {
            model.Say(L.T("无法播放本机录音。"));
            return;
        }
        // Check the line itself, not the seek position after its 300 ms lead-in.
        if (t >= audioPlayer.DurationSeconds)
        {
            model.Say(L.T("这句话超出本地录音范围，无法回听。"));
            return;
        }
        audioPlayer.PlayFrom(path, Math.Max(0, t - 0.3));
        RefreshAudioBar();
    }

    private void AudioPlay_Click(object sender, RoutedEventArgs e)
    {
        if (currentAudioPath == null) return;
        if (!audioPlayer.IsLoaded) audioPlayer.Load(currentAudioPath);
        audioPlayer.Toggle();
        RefreshAudioBar();
    }

    private void AudioSlider_Down(object sender, MouseButtonEventArgs e) => draggingAudioSlider = true;

    private void AudioSlider_Up(object sender, MouseButtonEventArgs e)
    {
        draggingAudioSlider = false;
        if (audioPlayer.IsLoaded)
        {
            audioPlayer.Seek(AudioSlider.Value);
            RefreshAudioBar();
        }
    }

    private void AudioSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (draggingAudioSlider && audioPlayer.IsLoaded)
            AudioClockText.Text = $"{TranscriptExport.Clock(AudioSlider.Value)} / {TranscriptExport.Clock(audioPlayer.DurationSeconds)}";
    }

    private void AudioDelete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        var reviewed = model.Store.ReviewRecordingDeletion(id);
        if (reviewed.Length == 0) return;
        if (!Dialog.Confirm(this, L.T("删除本场本地录音？"), L.T("仅删除本机保存的录音文件，逐字稿与会议纪要不受影响。"), L.T("删除"), danger: true))
            return;
        audioTimer.Stop();
        audioPlayer.Unload();
        currentAudioPath = null;
        if (!model.Store.DeleteReviewedRecording(id, reviewed))
            model.Say(L.T("录音已变化，请重新确认删除。"));
        if (selected == id) ApplyAudioPath(AudioArchive.FindAudioFile(model.Store.SessionFolder(id)));
    }

    private void StarLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
    }

    private void LineSpeaker_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || selected is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, this, model, id, vm, () => ShowDetail(id, keepTab: true));
    }

    private void Title_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveTitle();
        Keyboard.ClearFocus();
    }

    private void RenderTitle(Session session)
    {
        titleBoxSessionId = session.Id;
        TitleBox.Text = renderedTitle = DisplayTitle(session);
    }

    private void SaveTitle()
    {
        var title = TitleBox.Text.Trim();
        // The notes can finish while the field still shows the old title. Only save an actual edit.
        if (titleBoxSessionId is { } id && model.Store.Get(id) is { } edited &&
            title.Length > 0 && title != renderedTitle.Trim() && title != DisplayTitle(edited))
            model.Store.Rename(id, title);
        if (selected is { } currentId && model.Store.Get(currentId) is { } current) RenderTitle(current);
    }

    private static string DisplayTitle(Session session) => session.DisplayTitleFor(L.Language);
}
