using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using H.NotifyIcon;
using HuiYi.Speech;

namespace HuiYi.App;

/// Lives in the notification area (tray). Left click opens the panel or starts listening.
/// One instance per user.
public partial class App : Application
{
    public static AppModel Model { get; private set; } = null!;
    public static Updates Updates { get; } = new();
    private TaskbarIcon? tray;
    private Mutex? single;
    private SubtitleWindow? subtitles;
    private NotesWindow? notesWindow;
    private string? lastMeetingId;
    private MainWindow? mainWindow;
    private bool snapshot;
    private SettingsWindow? settingsWindow;
    private SetupWindow? setupWindow;
    private MeetingPromptWindow? meetingPromptWindow;
    private Window? endMeetingDialog;
    private object? endMeetingRun;
    // The button whose press just closed the end-meeting popover, and when: that click toggles it shut.
    private (FrameworkElement Anchor, DateTime At)? endMeetingDismissed;
    private readonly MeetingStartWatch meetingStartWatch = new();
    private Timer? meetingDetectTimer;
    private int meetingDetectBusy;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (Array.IndexOf(e.Args, "--export-icon") is var at and >= 0 && at + 1 < e.Args.Length)
        {
            Icons.SaveIco(e.Args[at + 1]);
            Shutdown();
            return;
        }
        snapshot = e.Args.Contains("--snapshot");
        if (snapshot)
        {
            // Snapshots work on a copy of the meetings: they must never touch the user's records,
            // and they can run beside the real app.
            var copy = Directory.CreateTempSubdirectory("HuiYi-snapshot-").FullName;
            // --demo: made-up meetings (for the README's screenshots) instead of a copy of the real ones.
            if (!e.Args.Contains("--sync-acceptance"))
            {
                if (e.Args.Contains("--demo") || e.Args.Contains("--theme-acceptance") || e.Args.Contains("--asr-ui-acceptance")
                    || e.Args.Contains("--records-groups-acceptance") || e.Args.Contains("--draft-export-acceptance"))
                    Demo.Write(Path.Combine(copy, "Sessions"));
                else CopyFolder(Path.Combine(Paths.Roaming, "Sessions"), Path.Combine(copy, "Sessions"));
            }
            Paths.Roaming = copy;
            Paths.Local = Path.Combine(copy, "Local");
        }
        // --data <folder>: settings, meetings and the glossary in that folder (tests, demos), running
        // beside the real app; the models stay shared.
        var dataAt = Array.IndexOf(e.Args, "--data");
        var data = dataAt >= 0 && dataAt + 1 < e.Args.Length ? e.Args[dataAt + 1] : null;
        if (!snapshot && data != null)
        {
            Directory.CreateDirectory(data);
            Paths.Roaming = Path.GetFullPath(data);
        }
        single = new Mutex(true, e.Args.Contains("--snapshot") ? @"Local\HuiYi.snapshot"
            : data != null ? @"Local\HuiYi.data." + Paths.Roaming.ToLowerInvariant().Replace('\\', '_').Replace(':', '_') : @"Local\HuiYi.single", out var first);
        if (!first)
        {
            Log.Debug("app: another copy is already running, asked it to show its window");
            // Already running (the desktop shortcut double-clicked again): ask that one to show the
            // meeting records, and leave quietly.
            if (!snapshot && !e.Args.Contains("--background") && EventWaitHandle.TryOpenExisting(OpenSignal, out var signal))
            {
                AllowSetForegroundWindow(-1); // let the running copy bring its window to the front
                signal.Set();
                signal.Dispose();
            }
            Shutdown();
            return;
        }
        if (!e.Args.Contains("--snapshot") && data == null) ListenForOpen();
        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Debug($"app: unhandled {ex.Exception}");
            ex.Handled = true;
        };
        Model = new AppModel(preview: snapshot);
        if (!snapshot) Microsoft.Win32.SystemEvents.UserPreferenceChanged += WindowsPreferenceChanged;
        Model.StateChanged += UpdateTray;
        Model.RealtimeSelectionChanged += UpdateTrayText;
        Model.Toast += ShowToast;
        Model.EndPending += OnEndPending;
        Model.Subtitle += s => subtitles?.Show(s);
        if (!e.Args.Contains("--snapshot")) CreateTray();
        Log.Debug("app: started");
        if (!e.Args.Contains("--snapshot")) UiWatch.Start(Dispatcher);

        // The command-line tool talks to this app: also when started in the tray, never for the off-screen snapshots.
        if (!e.Args.Contains("--snapshot")) Model.StartCli();
        var background = e.Args.Contains("--background");
        // Developer switches, for checking the app without clicking: --listen, --show main|settings|setup,
        // --feed <audio> (listen to a file instead of the PC, silently).
        string? Arg(string name) => Array.IndexOf(e.Args, name) is var i and >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null;
        var show = Arg("--show");
        Model.FeedFile = Arg("--feed");
        Model.FeedMicFile = Arg("--feed-mic");
        if (Arg("--ui-language") is { } language) L.SetLanguage(language);
        var themeArg = Arg("--theme");
        var initialTheme = themeArg?.ToLowerInvariant() switch
        {
            "dark" => DesktopThemeMode.Dark,
            "light" => DesktopThemeMode.Light,
            _ => snapshot && e.Args.Contains("--dark") ? DesktopThemeMode.Dark : Model.Settings.DesktopTheme,
        };
        DesktopTheme.Apply(initialTheme, initialTheme == DesktopThemeMode.System && DesktopTheme.WindowsAppsDark());
        L.Changed += RefreshLanguage;
        if (Arg("--snapshot") is { } shots)
        {
            // --snapshot <folder>: render every window to PNG off screen, then quit.
            Dispatcher.BeginInvoke(async () =>
            {
                var exitCode = 0;
                try
                {
                    if (e.Args.Contains("--sync-acceptance")) await Snapshot.VerifySync(Model, shots, Arg("--vad-model"), Arg("--synthetic-voice"));
                    else if (e.Args.Contains("--records-groups-acceptance")) await Snapshot.VerifyRecordsGroups(Model, shots);
                    else if (e.Args.Contains("--draft-export-acceptance")) await Snapshot.VerifyDraftExports(Model, shots);
                    else if (e.Args.Contains("--asr-ui-acceptance"))
                        await Snapshot.VerifyAsrUi(Model, shots, Arg("--asr-model-source") ?? throw new ArgumentException("Supply --asr-model-source"));
                    else if (e.Args.Contains("--theme-acceptance"))
                    {
                        Snapshot.VerifyDesktopTheme(Model, shots);
                        await Snapshot.VerifyRealtimePanel(Model, shots, Arg("--vad-model"));
                    }
                    else
                    {
                        await Snapshot.Run(Model, shots, demo: e.Args.Contains("--demo"), asrModelSource: Arg("--asr-model-source"));
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"snapshot failed {ex}");
                    exitCode = 1;
                    Directory.CreateDirectory(shots);
                    File.WriteAllText(Path.Combine(shots, "failure.txt"), ex.ToString());
                }
                Model.Sync.Dispose();
                Model.Store.Flush();
                single?.ReleaseMutex();
                Shutdown(exitCode);
            });
            return;
        }
        if (show == "main") OpenMain();
        else if (show == "settings") OpenSettings();
        else if (show == "sticky") OpenStickyNotes();
        else if (show == "setup" || !Model.Settings.OnboardingDone || !Model.ModelsReady) OpenSetup();
        // Opened from the shortcut: show the meeting records. Started with Windows: stay in the tray.
        else if (!background) OpenMain();
        if (e.Args.Contains("--listen")) _ = StartListening();
        StartUpdateChecks();
        StartMeetingDetection();
    }

    private void StartMeetingDetection()
    {
        meetingDetectTimer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref meetingDetectBusy, 1) == 1) return;
            try
            {
                if (!Model.ModelsReady || !Model.Settings.OnboardingDone) return;
                var active = MeetingController.DefaultMeetingApps();
                var hit = meetingStartWatch.Tick(DateTime.UtcNow, active, Model.IsListening, Model.Settings.MeetingDetectPrompt);
                if (hit is not { } detected) return;
                Dispatcher.BeginInvoke(() => ShowMeetingPrompt(detected.AppId, detected.AppName));
            }
            catch (Exception ex)
            {
                Log.Debug($"detect: failed ({ex.GetType().Name})");
            }
            finally
            {
                Interlocked.Exchange(ref meetingDetectBusy, 0);
            }
        }, null, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(3));
    }

    private void ShowMeetingPrompt(string appId, string appName)
    {
        if (Model.IsListening || meetingPromptWindow is { IsVisible: true }) return;
        meetingPromptWindow = new MeetingPromptWindow(
            appName,
            onStart: () => _ = StartListening(),
            onDismiss: () => meetingStartWatch.Dismiss(appId));
        meetingPromptWindow.Closed += (_, _) => meetingPromptWindow = null;
        meetingPromptWindow.Show();
    }

    private void RefreshLanguage()
    {
        UpdateTrayText();
        mainWindow?.Refresh();
        if (tray?.ContextMenu is { } menu) FillMenu(menu);
    }

    private const string OpenSignal = @"Local\HuiYi.open";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// A second launch sets this signal instead of starting another copy.
    private void ListenForOpen()
    {
        var signal = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSignal);
        var thread = new Thread(() =>
        {
            while (signal.WaitOne())
                Dispatcher.BeginInvoke(() =>
                {
                    if (!Model.Settings.OnboardingDone || !Model.ModelsReady) OpenSetup();
                    else OpenMain();
                });
        }) { IsBackground = true, Name = "open-signal" };
        thread.Start();
    }

    private System.Windows.Threading.DispatcherTimer? updateTimer;
    private string? toldAbout;

    /// Half a minute after start, then every six hours: check GitHub, download quietly, say so once.
    private void StartUpdateChecks()
    {
        if (Updates.PersonalBuild || !Updates.Installed) return;
        updateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        updateTimer.Tick += async (_, _) =>
        {
            updateTimer.Interval = TimeSpan.FromHours(6);
            // Found a newer version: ask once per version per run (下次提醒 means "next time I start").
            if (await Updates.Check() && Updates.AvailableVersion != toldAbout)
            {
                toldAbout = Updates.AvailableVersion;
                UpdateWindow.ShowFor(Model, Updates);
            }
        };
        updateTimer.Start();
    }

    /// Stops everything cleanly, then lets Velopack swap in the new version and start it.
    public void RestartToUpdate()
    {
        if (Updates.ReadyVersion == null) return;
        Model.Shutdown();
        tray?.Dispose();
        single?.ReleaseMutex();
        single = null;
        Updates.ApplyAndRestart();
    }

    private void CreateTray()
    {
        tray = new TaskbarIcon
        {
            Icon = Icons.Tray(false),
            NoLeftClickDelay = true,
            MenuActivation = H.NotifyIcon.Core.PopupActivationMode.RightClick,
        };
        tray.TrayLeftMouseUp += async (_, _) => await TrayClick();
        var menu = new ContextMenu();
        FillMenu(menu);
        // The items depend on whether we are listening: refill them each time the menu opens.
        menu.Opened += (_, _) => FillMenu(menu);
        tray.ContextMenu = menu;
        UpdateTrayText();
        tray.ForceCreate(false);
    }

    internal void FillMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        MenuItem Item(string header, Action click, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => click();
            menu.Items.Add(mi);
            return mi;
        }
        var run = Model.ListeningRun;
        var listening = run != null;
        if (run != null) Item(L.T("结束本场会议"), () => RequestEndMeeting(run));
        else Item(L.T("开始新会议"), () => _ = StartListening(), !Model.IsStartingMeeting);
        if (listening)
            Item(Model.IsPaused ? L.T("继续会议") : L.T("暂停会议"), () => Model.TogglePaused());
        Item(L.T("打开实时面板"), OpenPanel);
        if (Model.Settings.Display == DisplayMode.Subtitles) Item(L.T("打开悬浮字幕"), ShowLive, listening);
        var translate = Item(L.T("翻译字幕"), () => Model.SetTranslation(!Model.Settings.TranslationOn));
        translate.IsCheckable = false;
        translate.IsChecked = Model.Settings.TranslationOn;
        menu.Items.Add(new Separator());
        Item(L.T("会议记录"), OpenMain);
        Item(L.T("会议便签"), OpenStickyNotes);
        Item(L.T("纪要模板"), () => OpenTemplates());
        Item(L.T("词库"), () => OpenGlossary());
        Item(L.T("设置"), OpenSettings);
        menu.Items.Add(new Separator());
        if (Updates.ReadyVersion is { } next) Item(L.F("重启并更新到 {0}", next), RestartToUpdate);
        else if (Updates.AvailableVersion is { } found) Item(L.F("发现新版本 {0}", found), () => UpdateWindow.ShowFor(Model, Updates));
        Item(L.F("退出{0}", Brand.Name), Quit);
    }

    private DateTime lastTrayClick = DateTime.MinValue;

    /// Left click does what 设置 › 通用 says. Only 快速开始 may open the microphone, and a meeting that is
    /// starting, running or paused is only shown: never started twice, never resumed behind the user's back.
    internal async Task TrayClick()
    {
        if (DateTime.Now - lastTrayClick < TimeSpan.FromSeconds(1)) return;
        lastTrayClick = DateTime.Now;
        switch (Model.Settings.TrayAction)
        {
            case TrayClickAction.MeetingRecords:
                OpenMain();
                break;
            case TrayClickAction.RealtimePanel:
                OpenPanel();
                break;
            default:
                if (Model.IsListening) ShowLive();
                else if (Model.IsStartingMeeting) OpenStandbyPanel();
                else await StartListening();
                break;
        }
    }

    /// The live panel in whatever state it is in; opening it never starts capture.
    internal void OpenPanel()
    {
        if (Model.IsListening) OpenLivePanel();
        else OpenStandbyPanel();
    }

    private NotesWindow CreateLivePanel()
    {
        var panel = new NotesWindow(Model);
        panel.Closed += (_, _) => { if (ReferenceEquals(notesWindow, panel)) notesWindow = null; };
        return panel;
    }

    internal void OpenStandbyPanel()
    {
        if (Model.IsListening) return;
        notesWindow ??= CreateLivePanel();
        notesWindow.ShowStandby(lastMeetingId, offscreen: snapshot);
    }

    /// Explicit navigation to the active panel, without changing which overlay opens by default.
    public void OpenLivePanel()
    {
        if (!Model.IsListening) return;
        subtitles?.Hide();
        notesWindow ??= CreateLivePanel();
        notesWindow.ShowNoFocus(offscreen: snapshot);
        if (endMeetingDialog != null)
            Dispatcher.InvokeAsync(KeepEndContinueVisible, DispatcherPriority.Loaded);
    }

    internal void OpenRecordsFromPanel(NotesWindow panel)
    {
        panel.Hide();
        OpenMain();
    }

    /// Tray, meeting prompt and --listen: the same selection as the records window and the panel. A
    /// refused start shows the panel, which says why next to the choices.
    public async Task StartListening()
    {
        if (!Model.Settings.OnboardingDone && !Model.IsAsrChoiceReady(Model.NextMeetingModel, AsrScene.Realtime))
        {
            OpenSetup();
            return;
        }
        string? failure = null;
        await StartSelectedMeeting(onFailure: message => failure = message);
        if (failure == null || Model.IsListening) return;
        OpenStandbyPanel();
        notesWindow?.ShowStartError(failure);
    }

    internal async Task StartSelectedMeeting(Action<string>? onFailure = null, CancellationToken cancellation = default, bool showPanel = false)
    {
        if (Model.IsListening || Model.IsStartingMeeting) return;
        // No question on the way in: refinement runs only when this meeting's permission was given beside the choices.
        if (!await Model.StartListening(cancellation, Model.NextMeetingGroup, Model.NextMeetingModel,
                confirmRefinement: Model.ConfirmGrantedRefinement, includeInTodoCenter: Model.NextMeetingTodos,
                onFailure: onFailure) || !Model.IsListening) return;
        if (showPanel) OpenLivePanel();
        else ShowLive();
    }

    /// Asks before ending the meeting. `anchor`: the button that asked; the question opens as a small
    /// card under it. Without one (the tray menu) it is the centered box.
    internal void RequestEndMeeting(object? run, FrameworkElement? anchor = null)
    {
        if (run == null || !ReferenceEquals(run, Model.ListeningRun)) return;
        if (anchor != null && endMeetingDismissed is { } dismissed && ReferenceEquals(dismissed.Anchor, anchor)
            && DateTime.UtcNow - dismissed.At < TimeSpan.FromMilliseconds(600))
        {
            // The press on this button just closed its popover; its click must not open it again.
            endMeetingDismissed = null;
            return;
        }
        endMeetingDismissed = null;
        if (endMeetingDialog is { } open)
        {
            if (ReferenceEquals(endMeetingRun, run))
            {
                open.Activate();
                return;
            }
            open.Close();
        }

        // Stay independent of the opening window so the tray can bring the confirmation back.
        // Keep it modeless: the user can still cancel an automatic end on the live panel.
        if (anchor != null)
        {
            var popover = new EndMeetingPopover(anchor, () => Model.StopListening(run));
            popover.SourceInitialized += (_, _) => Native.SetCapturable(popover, !Model.Settings.HideFromCaptures);
            endMeetingRun = run;
            endMeetingDialog = popover;
            popover.Closed += (_, _) =>
            {
                if (popover.ClosedByAnchorPress) endMeetingDismissed = (anchor, DateTime.UtcNow);
                if (!ReferenceEquals(endMeetingDialog, popover)) return;
                endMeetingDialog = null;
                endMeetingRun = null;
            };
            if (popover.Open(EndContinuePixels())) return;
            // The button isn't on screen after all: ask in the middle instead.
            endMeetingDialog = null;
            endMeetingRun = null;
            popover.Close();
        }
        var dialog = Dialog.EndMeeting(() => Model.StopListening(run));
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        dialog.SourceInitialized += (_, _) => Native.SetCapturable(dialog, !Model.Settings.HideFromCaptures);
        dialog.Loaded += (_, _) => KeepEndContinueVisible();
        endMeetingRun = run;
        endMeetingDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            endMeetingDialog = null;
            endMeetingRun = null;
        };
        dialog.Show();
        dialog.Activate();
    }

    /// The live panel's 不结束，继续 in device pixels, or Empty when it isn't showing.
    private Rect EndContinuePixels() =>
        notesWindow is { IsVisible: true } panel ? panel.EndContinueBounds(System.Windows.Media.Matrix.Identity) : Rect.Empty;

    private void KeepEndContinueVisible()
    {
        if (endMeetingDialog is EndMeetingPopover { IsVisible: true } popover)
        {
            popover.Place(EndContinuePixels());
            return;
        }
        if (endMeetingDialog is not { IsVisible: true } dialog || notesWindow == null) return;
        if (PresentationSource.FromVisual(dialog)?.CompositionTarget is not { } target) return;
        var keep = notesWindow.EndContinueBounds(target.TransformFromDevice);
        var box = new Rect(dialog.Left, dialog.Top, dialog.ActualWidth, dialog.ActualHeight);
        if (keep.IsEmpty || !box.IntersectsWith(keep)) return;

        const double gap = 8;
        // Keep the automatic-end action clickable even when the confirmation opens over it.
        var choices = new Point[]
        {
            new(keep.Left - box.Width - gap, box.Top), new(keep.Right + gap, box.Top),
            new(box.Left, keep.Top - box.Height - gap), new(box.Left, keep.Bottom + gap),
        };
        foreach (var position in choices.OrderBy(p => (p - box.Location).LengthSquared))
        {
            if (!SystemParameters.WorkArea.Contains(new Rect(position, box.Size))) continue;
            dialog.Left = position.X;
            dialog.Top = position.Y;
            break;
        }
    }

    public async Task ResumeMeeting(string sessionId)
    {
        if (Model.IsListening || Model.IsStartingMeeting) return;
        if (Model.Store.IsMeetingGroupArchived(sessionId))
        {
            Model.Say(L.T(AppModel.RestoreMeetingGroupFirst));
            return;
        }
        if (!Model.ModelsReady)
        {
            OpenSetup();
            return;
        }
        if (await Model.StartListening(resumeSessionId: sessionId, confirmRefinement: ConfirmMeetingRefinement) && Model.IsListening) ShowLive();
    }

    private bool ConfirmMeetingRefinement(string message) => Dialog.Confirm(Windows.OfType<Window>().FirstOrDefault(w => w.IsActive),
        L.T("发送音频进行云识别？"), message, L.T("发送并识别"));

    public void ShowLive()
    {
        if (Model.Settings.Display == DisplayMode.Notes) OpenLivePanel();
        else
        {
            notesWindow?.Hide();
            subtitles ??= new SubtitleWindow(Model);
            subtitles.ShowNoFocus(offscreen: snapshot);
        }
    }

    /// The switch on the panel and the subtitles: the other view, now and for the next meetings.
    public void SetDisplay(DisplayMode mode)
    {
        if (Model.Settings.Display != mode)
        {
            Model.Settings.Display = mode;
            Model.Settings.Save();
            Log.Debug($"display: {mode}");
        }
        if (Model.IsListening) ShowLive();
    }

    /// The display mode changed in settings while listening.
    public void SwitchDisplay()
    {
        if (Model.IsListening) ShowLive();
    }

    internal void ApplyOverlayCapturePreference()
    {
        notesWindow?.ApplyCapturable();
        subtitles?.ApplyCapturable();
        if (endMeetingDialog is { } dialog) Native.SetCapturable(dialog, !Model.Settings.HideFromCaptures);
    }

    private void WindowsPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (Model.Settings.DesktopTheme == DesktopThemeMode.System) RefreshDesktopTheme();
        });

    internal static void RefreshDesktopTheme()
    {
        var mode = Model.Settings.DesktopTheme;
        DesktopTheme.Apply(mode, mode == DesktopThemeMode.System && DesktopTheme.WindowsAppsDark());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= WindowsPreferenceChanged;
        Model?.Shutdown();
        base.OnExit(e);
    }

    /// Applies the saved whole-window opacity immediately to both live panel and floating subtitles.
    public void ApplyOverlayOpacity()
    {
        notesWindow?.ApplyOpacity();
        subtitles?.ApplyOpacity();
    }

    private void UpdateTray()
    {
        if (!ReferenceEquals(endMeetingRun, Model.ListeningRun)) endMeetingDialog?.Close();
        var live = Model.IsListening;
        if (live)
        {
            lastMeetingId = Model.LiveSessionId;
            // A model-only start (for example, from the CLI) doesn't choose or open an overlay.
            if (notesWindow is { IsVisible: true } panel) panel.BindListeningRun();
        }
        else
        {
            subtitles?.Hide();
            notesWindow?.FinishListening();
        }
        if (tray != null)
        {
            tray.Icon = Icons.Tray(live);
            UpdateTrayText();
        }
        mainWindow?.Refresh();
    }

    private void UpdateTrayText()
    {
        if (tray == null) return;
        var records = Model.Settings.TrayAction == TrayClickAction.MeetingRecords;
        tray.ToolTipText = Model.IsListening
            ? L.F(Model.IsPaused
                ? records ? "{0} · 已暂停（单击打开会议记录，右键继续或结束）" : "{0} · 已暂停（单击打开面板，右键继续或结束）"
                : records ? "{0} · 收听中（单击打开会议记录，右键结束会议）" : "{0} · 收听中（单击打开面板，右键结束会议）", Brand.Name)
            : L.F(Model.Settings.TrayAction switch
            {
                TrayClickAction.QuickStart => "{0} · 单击开始收听",
                TrayClickAction.MeetingRecords => "{0} · 单击打开会议记录",
                _ => "{0} · 单击打开面板",
            }, Brand.Name);
    }

    public void OpenMain()
    {
        notesWindow?.CancelMeetingStart();
        if (mainWindow == null)
        {
            mainWindow = new MainWindow(Model);
            mainWindow.Closed += (_, _) => mainWindow = null;
        }
        if (snapshot)
        {
            mainWindow.ShowActivated = false;
            mainWindow.Left = mainWindow.Top = -30000;
            mainWindow.Show();
        }
        else Bring(mainWindow);
    }

    private TemplateWindow? templateWindow;
    private GlossaryWindow? glossaryWindow;
    private StickyNotesWindow? stickyNotesWindow;

    public void OpenStickyNotes()
    {
        if (stickyNotesWindow == null)
        {
            stickyNotesWindow = new StickyNotesWindow();
            stickyNotesWindow.Closed += (_, _) => stickyNotesWindow = null;
        }
        Bring(stickyNotesWindow);
    }

    public void OpenGlossary()
    {
        glossaryWindow ??= new GlossaryWindow(Model);
        glossaryWindow.Closed += (_, _) => glossaryWindow = null;
        Bring(glossaryWindow);
    }

    public void OpenTemplates(string? select = null)
    {
        templateWindow ??= new TemplateWindow(Model, select);
        templateWindow.Closed += (_, _) => templateWindow = null;
        Bring(templateWindow);
    }

    public void OpenSettings() => OpenSettingsTab(0);

    public void OpenAiSettings()
    {
        OpenSettingsTab(0);
        if (settingsWindow != null) settingsWindow.Pages.SelectedItem = settingsWindow.AiPage;
    }

    public void OpenSettingsTab(int tabIndex)
    {
        UiWatch.Time("open settings", () =>
        {
            settingsWindow ??= new SettingsWindow(Model);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
            if (tabIndex >= 0 && tabIndex < settingsWindow.Pages.Items.Count)
                settingsWindow.Pages.SelectedIndex = tabIndex;
            Bring(settingsWindow);
        });
    }

    public void OpenSetup()
    {
        setupWindow ??= new SetupWindow(Model);
        setupWindow.Closed += (_, _) => setupWindow = null;
        Bring(setupWindow);
    }

    private static void Bring(Window w)
    {
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
    }

    private bool hintedHidden;

    /// The panel was put away mid-meeting: say once where it went and that recording goes on.
    public void PanelHidden()
    {
        if (hintedHidden) return;
        hintedHidden = true;
        ShowToast(L.T("面板已收起，会议仍在记录。单击通知区域的图标可重新打开。"));
    }

    private void ShowToast(string message)
    {
        // Windows can refuse a notification (Focus Assist, notifications off, the shell busy): it is
        // only a hint, so a refusal is logged and dropped rather than surfacing as an app error.
        try
        {
            tray?.ShowNotification(Brand.Name, message);
            Log.Debug("toast shown");
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Debug($"toast refused: {e.GetType().Name}");
        }
    }

    private void OnEndPending(MeetingEndWatch.Pending? p)
    {
        notesWindow?.ShowEndPending(p);
        if (p != null && endMeetingDialog != null)
            Dispatcher.InvokeAsync(KeepEndContinueVisible, DispatcherPriority.Loaded);
        if (p != null && Model.Settings.Display == DisplayMode.Subtitles)
        {
            var why = p.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("{0} 的会议似乎已结束", a.Name) : L.T("已经有一阵没人说话");
            ShowToast(L.F("{0}，稍后将自动结束本场记录。如需继续，请打开实时面板点「不结束，继续」。", why));
        }
    }

    private static void CopyFolder(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), true);
    }

    public void Quit()
    {
        meetingDetectTimer?.Dispose();
        meetingDetectTimer = null;
        meetingPromptWindow?.Close();
        stickyNotesWindow?.Close();
        Model.StopCli();
        Model.Shutdown();
        Updates.ApplyOnExit();
        tray?.Dispose();
        single?.ReleaseMutex();
        Shutdown();
    }
}
