using HuiYi.Localization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

/// The live notes window: subtitles as a running transcript, and the notes the AI keeps. A panel
/// that never takes focus from the meeting app and stays out of screen captures unless the user
/// lets it show (then it wears a badge).
public partial class NotesWindow : Window
{
    private readonly AppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? sessionId;
    private DateTime startedAt;
    private MeetingEndWatch.Pending? pending;
    private bool placed;
    private string speakDraft = "";
    private bool syncingOpacity = true;
    private bool compactHeader;
    private (bool HasKey, bool LiveNotes, bool BuiltIn, SpeakerDisplayMode Display)? notesPresentation;

    public NotesWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        DesktopTheme.Attach(this);
        ModelPicker.Style = (Style)FindResource("MeetingPicker");
        ModelHost.Child = ModelPicker;
        startPicker = new RealtimeStartPicker(model, ProjectBox, ModelPicker, SelectionHint,
            TodosSwitch, RefineSwitch, RefineHint, (DataTemplate)FindResource("MeetingGroupText"));
        startDropdowns = [ProtectStartDropdown(ProjectBox), ProtectStartDropdown(ModelPicker)];
        WireMeetingStart();
        Native.ProtectOverlayPopup(OpacityPopup, this, () => !model.Settings.HideFromCaptures);
        ApplyOpacity();
        LinesList.ItemsSource = lines;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        SourceInitialized += (_, _) =>
        {
            Native.MakeNonActivating(this);
            ApplyCapturable();
            ApplyOpacity();
        };
        // Any blank spot moves the panel, not only the header: its margins, the tabs row, the strip at
        // the bottom. Controls and the scrolling transcript / notes keep their own clicks.
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && !InsideInteractive(e.OriginalSource as DependencyObject)) DragMove();
        };
        Header.SizeChanged += (_, _) => FitHeader();
        // On a narrow panel the speaker button keeps its icon and count; the tooltip says what it is.
        MeetingTabs.SizeChanged += (_, e) => SpeakersLabel.Visibility = e.NewSize.Width < 300 ? Visibility.Collapsed : Visibility.Visible;
        HeaderRight.SizeChanged += (_, _) => FitHeader();
        OnAirPill.SizeChanged += (_, _) => FitHeader();
        model.LineChanged += OnLine;
        void OnStoreChanged() => Dispatcher.BeginInvoke(() =>
        {
            // Changes can rename speakers, delete the record being read, or invalidate a draft group.
            if (sessionId != null && !model.IsListening && model.Store.Get(sessionId) == null)
            {
                ResetMeetingView(null);
                RenderStoppedState();
            }
            else OnLine("");
            if (IsVisible) RefreshMeetingStart();
        });
        model.Store.Changed += OnStoreChanged;
        Closed += (_, _) => model.Store.Changed -= OnStoreChanged;
        model.Subtitle += OnSubtitle;
        model.NotesChanged += RenderNotes;
        model.SpeakChanged += RenderSpeak;
        model.StateChanged += RenderSpeak;
        model.StateChanged += RenderTranslate;
        model.StateChanged += RenderMic;
        model.StateChanged += RenderPauseState;
        model.StateChanged += () => RenderNotes(onlyWhenPresentationChanges: true);
        clock.Tick += (_, _) => Tick();
        RenderTranslate();
        RenderMic();
        RenderPauseState();
    }

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnLine("");
        RenderNotes();
        RenderSpeak();
        RefreshMeetingStart();
    }

    /// The translation switch follows the setting (it can change from the tray or settings too);
    /// switched off, the transcript shows only what was said.
    private void RenderTranslate()
    {
        if (TranslateSwitch.IsChecked == model.Settings.TranslationOn) return;
        TranslateSwitch.IsChecked = model.Settings.TranslationOn;
        OnLine("");
    }

    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateSwitch.IsChecked == true);

    /// The microphone button: a mic, or a crossed-out one in red while it is closed.
    private void RenderMic()
    {
        var on = model.Settings.ListenMic;
        MicIcon.Text = on ? "" : "";
        MicBtn.Foreground = on ? DesktopTheme.Brush("NightMuted") : DesktopTheme.Brush("DangerText");
        UiText.Set(MicBtn, "ToolTip", () => on
            ? L.T("麦克风开着：点一下闭麦，只听电脑里的声音")
            : L.T("麦克风已关闭：点一下开启，同时收听你和会议室里的声音"));
    }

    private void Mic_Click(object sender, RoutedEventArgs e) => model.SetMic(!model.Settings.ListenMic);

    private void Pause_Click(object sender, RoutedEventArgs e) => model.TogglePaused();

    private void RenderPauseState()
    {
        if (!model.IsListening || !ReferenceEquals(listeningRun, model.ListeningRun)) return;
        ShowPauseState(model.IsPaused);
        Tick();
    }

    internal void ShowPauseState(bool paused)
    {
        LiveDot.Visibility = Visibility.Visible;
        var label = paused ? "继续" : "暂停";
        LiveDot.Fill = DesktopTheme.Brush(paused ? "PaperWarning" : "DangerText");
        UiText.Set(StateText, "Text", () => L.T(paused ? "已暂停" : "收听中"));
        StateText.Foreground = DesktopTheme.Brush(paused ? "PaperWarning" : "NightText");
        OnAirPill.Background = DesktopTheme.Brush(paused ? "WarningBack" : "OverlayPill");
        PauseBtn.Visibility = Visibility.Visible;
        PauseBtn.Tag = paused ? "Paused" : null;
        UiText.Set(PauseBtn, "Content", () => L.T(label));
        UiText.Set(PauseBtn, "ToolTip", () => L.T(paused ? "继续收听本场会议" : "暂停收听（不结束本场会议）"));
        if (paused) LivePanel.Visibility = Visibility.Collapsed;
        FitHeader();
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).SetDisplay(DisplayMode.Subtitles);

    public void ApplyCapturable()
    {
        Native.SetCapturable(this, !model.Settings.HideFromCaptures);
        Native.SetPopupCapturable(OpacityPopup, !model.Settings.HideFromCaptures);
        foreach (var (_, popup) in startDropdowns) Native.SetPopupCapturable(popup, !model.Settings.HideFromCaptures);
        if (speakerManager != null)
        {
            Native.SetCapturable(speakerManager, !model.Settings.HideFromCaptures);
            foreach (Window dialog in speakerManager.OwnedWindows) Native.SetCapturable(dialog, !model.Settings.HideFromCaptures);
        }
        foreach (Window dialog in OwnedWindows) Native.SetCapturable(dialog, !model.Settings.HideFromCaptures);
        // Name menus and the rename box are their own windows as well.
        foreach (var window in Application.Current.Windows.OfType<SpeakerNameWindow>())
            Native.SetCapturable(window, !model.Settings.HideFromCaptures);
        if (speakerMenu?.IsOpen == true && PresentationSource.FromVisual(speakerMenu) is HwndSource menuSource)
            Native.SetCapturable(menuSource.Handle, !model.Settings.HideFromCaptures);
        Shared.Visibility = model.Settings.HideFromCaptures ? Visibility.Visible : Visibility.Collapsed;
        FitHeader();
    }

    public void ApplyOpacity()
    {
        var value = AppSettings.ClampOpacity(model.Settings.OverlayOpacity);
        Opacity = value;
        var pct = Math.Round(value * 100);
        syncingOpacity = true;
        if (QuickOpacitySlider != null) QuickOpacitySlider.Value = pct;
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{pct:0}%";
        syncingOpacity = false;
    }

    private void OpacityBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyOpacity();
        OpacityPopup.IsOpen = !OpacityPopup.IsOpen;
    }

    private void QuickOpacity_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QuickOpacityValue != null) QuickOpacityValue.Text = $"{QuickOpacitySlider.Value:0}%";
        if (syncingOpacity) return;
        model.Settings.OverlayOpacity = AppSettings.ClampOpacity(QuickOpacitySlider.Value / 100.0);
        model.SaveSettings();
        ((App)Application.Current).ApplyOverlayOpacity();
    }

    /// 对方看不到 keeps only its eye when the words would not fit beside the buttons
    /// (a narrow panel, or 开始新会议 showing); the tooltip still says what it means.
    private void FitHeader()
    {
        if (Header.ActualWidth <= 0) return;
        // Keep the recording state and capture badge visible before the optional words and clock.
        var compact = Header.ActualWidth < 380;
        if (compact != compactHeader)
        {
            compactHeader = compact;
            ModeLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            if (compact) StopBtn.Padding = HideBtn.Padding = new Thickness(4, 6, 4, 6);
            else
            {
                StopBtn.ClearValue(PaddingProperty);
                HideBtn.ClearValue(PaddingProperty);
            }
            UiText.Set(StopBtn, "Content", () => L.T(compact ? "结束" : "结束会议"));
        }
        HeaderRight.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var room = Header.ActualWidth - HeaderRight.DesiredSize.Width;
        // Measure the optional labels without making them visible. Toggling them during SizeChanged
        // can continuously invalidate layout when their text doesn't fit.
        var left = TextWidth(StateText) + Horizontal(OnAirPill.Padding);
        if (LiveDot.Visibility == Visibility.Visible) left += LiveDot.Width + Horizontal(LiveDot.Margin);
        var shared = Shared.Visibility == Visibility.Visible;
        if (shared) left += TextWidth(SharedIcon) + Horizontal(Shared.Padding) + Horizontal(Shared.Margin);
        var shareLabel = shared ? TextWidth(SharedText) : 0;
        var clockWidth = sessionId != null ? TextWidth(ClockText) : 0;
        var showShareLabel = shared && left + shareLabel + clockWidth <= room;
        if (showShareLabel) left += shareLabel;
        var showClock = sessionId != null && left + clockWidth <= room;
        if (showClock) left += clockWidth;
        SharedText.Visibility = showShareLabel ? Visibility.Visible : Visibility.Collapsed;
        ClockText.Visibility = showClock ? Visibility.Visible : Visibility.Collapsed;
        var twoRows = left > room;
        Grid.SetColumnSpan(HeaderLeft, twoRows ? 2 : 1);
        Grid.SetRow(HeaderRight, twoRows ? 1 : 0);
        Grid.SetColumn(HeaderRight, twoRows ? 0 : 1);
        Grid.SetColumnSpan(HeaderRight, twoRows ? 2 : 1);
    }

    private static double Horizontal(Thickness spacing) => spacing.Left + spacing.Right;

    private static double TextWidth(TextBlock label) => new FormattedText(label.Text, label.Language.GetSpecificCulture(),
        label.FlowDirection, new Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch), label.FontSize,
        label.Foreground, VisualTreeHelper.GetDpi(label).PixelsPerDip).WidthIncludingTrailingWhitespace + Horizontal(label.Margin);

    /// Top right of the work area, fully on screen (shorter than the screen when it must be).
    private void PlaceTopRight()
    {
        var area = SystemParameters.WorkArea;
        Height = Math.Min(Height, area.Height - 48);
        Left = area.Right - Width - 24;
        Top = area.Top + 24;
    }

    private void Records_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenRecordsFromPanel(this);

    public void ShowNoFocus(bool offscreen = false)
    {
        BindListeningRun();
        ShowPanel(offscreen);
    }

    internal void BindListeningRun()
    {
        if (model.ListeningRun is not { } run || ReferenceEquals(listeningRun, run)) return;
        showMeetingStart = false;
        RefreshMeetingStart();
        if (model.LiveSessionId != sessionId)
        {
            ResetMeetingView(model.LiveSessionId);
            startedAt = DateTime.Now;
            OnLine("");
        }
        listeningRun = run;
        UpdateMeetingControls(hasMeeting: true);
        UiText.Set(EmptyHint, "Text", () => L.T("电脑里有人说话时，逐字稿会一句句出现在这里。"));
        UiText.Set(HideBtn, "ToolTip", () => L.T("收起面板，继续在后台收听"));
        StopBtn.Visibility = Visibility.Visible;
        ModeBtn.Visibility = Visibility.Visible;
        RenderPauseState();
        clock.Start();
        RenderNotes();
        RenderSpeak();
    }

    internal void ShowStandby(string? lastMeetingId, bool offscreen = false)
    {
        // The last run may have stayed in subtitles, ended empty, or been deleted since it stopped.
        var last = lastMeetingId == null ? null : model.Store.Get(lastMeetingId);
        if (sessionId != last?.Id)
        {
            ResetMeetingView(last?.Id);
            if (last != null)
            {
                OnLine("");
                if (model.Notes.ShownId != last.Id) model.Notes.Show(last.Id);
                RenderNotes();
                ClockText.Text = TranscriptExport.Clock(Math.Max(0, ((last.EndedAt ?? last.StartedAt) - last.StartedAt).TotalSeconds));
            }
        }
        // For the same finished meeting, leave its selected tab and reading position alone.
        RenderStoppedState();
        ShowPanel(offscreen);
    }

    private void ResetMeetingView(string? id)
    {
        sessionId = id;
        lines.Clear();
        LiveSrc.Text = LiveDst.Text = "";
        LivePanel.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        pending = null;
        ClockText.Text = "00:00";
        NotesHost.Content = null;
        UiText.Set(NotesState, "Text", () => "");
        CloseMeetingWindows();
        notesPresentation = null;
        TabLines.IsChecked = true;
        LinesScroll.ScrollToTop();
        NotesScroll.ScrollToTop();
        RefreshScratchpadDot();
    }

    private void UpdateMeetingControls(bool hasMeeting)
    {
        var visibility = hasMeeting ? Visibility.Visible : Visibility.Collapsed;
        ClockText.Visibility = MicBtn.Visibility = ScratchpadBtn.Visibility = SnipBtn.Visibility = visibility;
        IdleHint.Visibility = hasMeeting ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowPanel(bool offscreen)
    {
        offscreenPanel = offscreen;
        var first = !placed;
        if (first)
        {
            if (offscreen) Left = Top = -30000;
            else PlaceTopRight();
            placed = true;
        }
        ApplyOpacity();
        Show();
        // Windows may place a tool window on its own the first time it appears: put it back.
        if (first && !offscreen) PlaceTopRight();
    }

    /// Developer snapshot: show a stored meeting's lines and notes as the live panel would.
    public void Preview(string id, bool notesTab)
    {
        sessionId = id;
        if (model.Store.Snapshot(id) is { } s) LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
        RefreshScratchpadDot();
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderSpeakersButton();
        model.Notes.Show(id);
        RenderNotes();
        TabNotes.IsChecked = notesTab;
        TabLines.IsChecked = !notesTab;
        ClockText.Text = "12:34";
        ModeBtn.Visibility = Visibility.Visible;
    }

    /// Developer snapshot: the 对方看不到 mark, as when hidden from captures.
    public void PreviewShared()
    {
        Shared.Visibility = Visibility.Visible;
        UpdateLayout();
        FitHeader();
    }

    internal void FinishListening()
    {
        if (listeningRun != null) OnStopped();
    }

    public void OnStopped()
    {
        if (sessionId != null && model.Store.Get(sessionId) == null) ResetMeetingView(null);
        RenderStoppedState();
        // The notes are being rewritten over the whole meeting: show them.
        if (sessionId != null && IsVisible && model.Ai.HasKey) TabNotes.IsChecked = true;
    }

    private void RenderStoppedState()
    {
        listeningRun = null;
        clock.Stop();
        var hasMeeting = sessionId != null;
        UpdateMeetingControls(hasMeeting);
        LiveDot.Visibility = Visibility.Collapsed;
        UiText.Set(StateText, "Text", () => !hasMeeting ? L.T("未开始")
            : model.Ai.HasKey ? L.T("已结束 · 正在整理纪要") : L.T("已结束"));
        StateText.Foreground = DesktopTheme.Brush("NightMuted");
        OnAirPill.Background = DesktopTheme.Brush("NightRaised");
        PauseBtn.Visibility = Visibility.Collapsed;
        PauseBtn.Tag = null;
        RenderSpeakersButton();
        StopBtn.Visibility = Visibility.Collapsed;
        ModeBtn.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = hasMeeting && lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(EmptyHint, "Text", () => L.T("这场会议还没有逐字稿内容。"));
        UiText.Set(HideBtn, "ToolTip", () => L.T("收起"));
        showMeetingStart = true;
        RefreshMeetingStart();
        RenderSpeak();
        FitHeader();
    }

    private void Tick()
    {
        var elapsed = model.Meeting?.IsListening == true
            ? model.Meeting.ElapsedSeconds
            : (DateTime.Now - startedAt).TotalSeconds;
        ClockText.Text = TranscriptExport.Clock(elapsed);
        if (pending != null)
        {
            var left = Math.Max(0, (int)(pending.Deadline - DateTime.Now).TotalSeconds);
            var why = pending.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("看起来 {0} 的会议已经结束", a.Name) : L.T("已经有一阵没人说话了");
            UiText.Set(EndText, "Text", () => L.F("{0}，{1} 秒后自动结束本场记录。", why, left));
        }
    }

    internal Rect EndContinueBounds(System.Windows.Media.Matrix toDip)
    {
        if (!KeepGoingBtn.IsVisible) return Rect.Empty;
        return new Rect(toDip.Transform(KeepGoingBtn.PointToScreen(new Point(0, 0))),
            toDip.Transform(KeepGoingBtn.PointToScreen(new Point(KeepGoingBtn.ActualWidth, KeepGoingBtn.ActualHeight))));
    }

    public void ShowEndPending(MeetingEndWatch.Pending? p)
    {
        pending = p;
        EndBanner.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
        Tick();
    }

    /// A click on a speaker's name opens the same transcript actions as in meeting records.
    private void Who_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || sessionId is not { } id) return;
        e.Handled = true;
        speakerMenu = LineSpeakerMenu.Open(chip, this, model, id, vm, () =>
        {
            if (model.Store.Snapshot(id) is { } s)
                LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
            RefreshScratchpadDot();
        });
    }

    private SpeakersWindow? speakerManager;
    private ContextMenu? speakerMenu;

    private void RenderSpeakersButton()
    {
        var voices = sessionId != null && model.Store.Snapshot(sessionId) is { } s ? SpeakerLabels.VoiceNumbers(s).Count : 0;
        SpeakersBtn.Visibility = voices > 0 ? Visibility.Visible : Visibility.Collapsed;
        SpeakersCount.Text = voices.ToString();
        if (sessionId != null) return;
        CloseMeetingWindows();
    }

    /// Typing needs focus, which the panel never takes: a separate window opened on purpose, kept out of
    /// captures like the panel, and closed when another meeting takes its place.
    private void Speakers_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is { } id) OpenSpeakers(id);
    }

    internal SpeakersWindow? OpenSpeakers(string id, bool offscreen = false)
    {
        if (speakerManager is { IsVisible: true } open && open.SessionId == id)
        {
            open.Activate();
            return open;
        }
        speakerManager?.Close();
        var window = speakerManager = new SpeakersWindow(model, id) { Topmost = true, Capturable = () => !model.Settings.HideFromCaptures };
        // Focus goes back to whatever the user was in (the meeting app) when this window closes.
        var previous = Native.Foreground();
        window.SourceInitialized += (_, _) => Native.SetCapturable(window, !model.Settings.HideFromCaptures);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(speakerManager, window)) speakerManager = null;
            if (window.IsActive) Native.Activate(previous);
        };
        if (offscreen)
        {
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
        }
        window.Show();
        return window;
    }

    private void CloseMeetingWindows() => speakerManager?.Close();

    private void Star_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || sessionId is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
    }

    private async void Snip_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var wasVisible = IsVisible;
        if (wasVisible) Hide();
        await Task.Delay(120);
        byte[]? png = null;
        try { png = ScreenSnipWindow.Capture(); }
        finally { if (wasVisible) Show(); }
        if (png == null) return;
        var elapsed = Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds);
        model.AttachSnapshot(id, elapsed, png);
    }

    private void Scratchpad_Click(object sender, RoutedEventArgs e)
    {
        if (sessionId is not { } id || model.Store.Snapshot(id) is not { } s) return;
        new ScratchpadWindow(s, text =>
        {
            model.Store.SetUserNotes(id, text);
            RefreshScratchpadDot();
        }).ShowDialog();
    }

    private void RefreshScratchpadDot()
    {
        var hasNotes = sessionId != null && !string.IsNullOrWhiteSpace(model.Store.Snapshot(sessionId)?.UserNotes);
        ScratchpadDot.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
    }

    // Once the panel is showing a finished record, even a refresh near the bottom must not scroll it.
    private bool FollowLiveTranscript() => listeningRun != null && ReferenceEquals(listeningRun, model.ListeningRun)
        && LinesScroll.VerticalOffset >= LinesScroll.ScrollableHeight - 30;

    private void OnLine(string id)
    {
        if (sessionId == null) return;
        var follow = FollowLiveTranscript();
        if (model.Store.Snapshot(sessionId) is { } s) LineVM.Sync(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null, model.SpeakerDisplayFor(s));
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderSpeakersButton();
        if (follow) LinesScroll.ScrollToEnd();
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (!IsVisible || listeningRun == null) return;
        // Only the line being said shows here; finished lines are in the list.
        if (s.Live)
        {
            var follow = FollowLiveTranscript();
            LivePanel.Visibility = Visibility.Visible;
            EmptyHint.Visibility = Visibility.Collapsed;
            LiveSrc.Text = s.Partial;
            LiveDst.Text = model.Settings.TranslationOn ? s.PartialTranslation : "";
            LiveDst.Visibility = LiveDst.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UiText.Set(LiveWho, "Text", () => L.T("正在说…"));
            if (follow) LinesScroll.ScrollToEnd();
        }
        else
        {
            LivePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderNotes() => RenderNotes(onlyWhenPresentationChanges: false);

    private void RenderNotes(bool onlyWhenPresentationChanges)
    {
        var n = model.Notes;
        // A different session may be binding while this panel still displays the last meeting.
        if (sessionId == null || n.ShownId != sessionId) return;
        var shown = n.ShownId is { } id ? model.Store.Get(id) : null;
        var presentation = (HasKey: model.Ai.HasKey, LiveNotes: model.Settings.LiveNotes,
            BuiltIn: model.TemplateFor(shown).BuiltIn, Display: model.SpeakerDisplayFor(shown));
        // ASR preparation and other unrelated state updates must not rebuild the open notes view.
        if (onlyWhenPresentationChanges && notesPresentation == presentation) return;
        notesPresentation = presentation;
        NotesHost.Content = n.Notes.IsEmpty
            ? new System.Windows.Controls.TextBlock
            {
                FontSize = DesktopType.Detail, Foreground = DesktopTheme.Brush("NightMuted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
                Text = !presentation.HasKey ? L.T("在「设置 › AI 与内容整理」里接入一个大模型，开会时就会自动整理纪要。")
                    : presentation.LiveNotes ? L.T("聊上几句后，AI 会在这里整理纪要，之后大约每 45 秒刷新一次。")
                    : L.T("开会时不实时整理纪要，会议结束后会整理一次（可以在「设置 › AI 与内容整理」里打开）。"),
            }
            : NotesRenderer.Build(n.Notes, shown?.StartedAt ?? DateTime.Now,
                names: n.ShownId is { } named && model.Store.Snapshot(named) is { } s ? SpeakerLabels.Names(s) : null,
                localizeHeadings: presentation.BuiltIn, displayMode: presentation.Display);
        UiText.Set(NotesState, "Text", () => n.Status switch
        {
            NotesEngine.State.Updating => L.T("纪要整理中…"),
            NotesEngine.State.RateLimited => L.T("请求太多，稍后再试"),
            NotesEngine.State.InvalidKey => L.T("AI 服务的 key 不可用"),
            NotesEngine.State.Failed => L.T("纪要这次没刷新"),
            _ => "",
        });
    }

    // Whether the virtual cable is there, as last read off the UI thread: reading it asks Windows about
    // every audio device, and this redraws on every state change of the meeting.
    private bool? cable;
    private DateTime cableRead;

    private void CheckCable()
    {
        if (DateTime.Now - cableRead < TimeSpan.FromSeconds(15)) return;
        cableRead = DateTime.Now;
        _ = Task.Run(() => VirtualCable.Installed).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && cable != t.Result) Dispatcher.BeginInvoke(() => { cable = t.Result; RenderSpeak(); });
        });
    }

    private void RenderSpeak()
    {
        var on = sessionId != null && model.Settings.SpeakEnabled;
        SpeakSection.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        var key = model.Settings.SpeakKey == SpeakKey.RightAlt ? L.T("右 Alt") : L.T("右 Ctrl");
        var state = model.Speak?.Status ?? SpeakEngine.State.Idle;
        CheckCable();
        SpeakDot.Fill = state == SpeakEngine.State.Idle ? DesktopTheme.Brush("NightMuted") : DesktopTheme.Brush("Primary");
        UiText.Set(SpeakText, "Text", () => state switch
        {
            SpeakEngine.State.Recording => L.T("录音中 · 松开按键后翻译"),
            SpeakEngine.State.Working => L.T("正在翻译…"),
            SpeakEngine.State.Speaking => L.T("正在播报给对方"),
            _ => cable == false ? L.T("同声传译：需要先安装虚拟麦克风（设置 › 翻译与字幕）")
                : L.F("同声传译：按住 {0} 说，松开后译成{1}播报", key, L.T(Languages.ChineseName(model.Speak?.Target() ?? "en"))),
        });
        SpeakInputBar.Visibility = cable == false ? Visibility.Collapsed : Visibility.Visible;
        var idle = state == SpeakEngine.State.Idle;
        SpeakSendBtn.IsEnabled = idle;
        SpeakInputBox.IsEnabled = idle;
        SpeakInputBox.Opacity = idle ? 1.0 : 0.6;
        RenderSpeakDraft();
    }

    private void RenderSpeakDraft()
    {
        if (string.IsNullOrWhiteSpace(speakDraft))
        {
            UiText.Set(SpeakInputText, "Text", () => L.T("输入文字，转译后播报给对方…"));
            SpeakInputText.Foreground = DesktopTheme.Brush("NightMuted");
        }
        else
        {
            UiText.Set(SpeakInputText, "Text", () => speakDraft);
            SpeakInputText.Foreground = DesktopTheme.Brush("NightText");
        }
    }

    private void SpeakInput_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenSpeakInput();
    }

    private void SpeakSend_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(speakDraft))
        {
            var text = speakDraft;
            if (model.Speak?.SpeakText(text) == true)
            {
                speakDraft = "";
                RenderSpeakDraft();
            }
            return;
        }
        OpenSpeakInput();
    }

    private void OpenSpeakInput()
    {
        if (model.Speak == null || model.Speak.Status != SpeakEngine.State.Idle) return;
        var at = SpeakInputBar.PointToScreen(new Point(0, 0));
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            at = target.TransformFromDevice.Transform(at);
        SpeakInputWindow.Open(
            at,
            SpeakInputBar.ActualWidth,
            speakDraft,
            model.Settings.HideFromCaptures,
            model.Settings.OverlayOpacity,
            text => model.Speak?.SpeakText(text),
            draft =>
            {
                speakDraft = draft;
                RenderSpeakDraft();
            });
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (LinesScroll == null) return;
        var notes = TabNotes.IsChecked == true;
        LinesScroll.Visibility = notes ? Visibility.Collapsed : Visibility.Visible;
        NotesScroll.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
    }

    private object? listeningRun;

    private void Stop_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).RequestEndMeeting(listeningRun, sender as FrameworkElement);

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        if (model.IsListening) ((App)Application.Current).PanelHidden();
    }

    private void KeepGoing_Click(object sender, RoutedEventArgs e)
    {
        model.KeepGoing();
        ShowEndPending(null);
    }

    private static bool InsideInteractive(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.TextBoxBase or Slider or System.Windows.Controls.Primitives.ScrollBar
                or ScrollViewer or ComboBox or System.Windows.Controls.Primitives.ResizeGrip) return true;
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }
}
