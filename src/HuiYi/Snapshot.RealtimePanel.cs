using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HuiYi.Audio;
using HuiYi.Cli;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public static partial class Snapshot
{
    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    internal static async Task VerifyRealtimePanel(AppModel model, string folder, string? vadModel)
    {
        var previousLanguage = L.Language;
        L.SetLanguage("en");
        var zulu = model.Store.CreateGroup("Zulu workstream with a long name to check that the selected project does not cover the chevron");
        var alpha = model.Store.CreateGroup("Alpha workstream");
        var archived = model.Store.CreateGroup("Aardvark archived workstream");
        model.Store.SetGroupArchived(archived.Id, true);
        var app = (App)Application.Current;
        var defaultChoice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var otherChoice = AppSettings.RemoteAsrChoice(AsrBackends.QwenAligner);
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.OpenAi, "en", "snapshot-asr", "http://127.0.0.1:19571/v1")
            { PresetId = RemoteAsrPresets.Custom }, null, selectOpenAiPreset: true), "Could not configure the isolated OpenAI-compatible picker choice.");
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.QwenAligner, "auto", QwenAlignerRecognizer.DefaultModel,
            "http://127.0.0.1:19572"), null), "Could not configure the isolated self-hosted picker choice.");
        model.Settings.AsrRealtimeChoice = defaultChoice;
        model.Settings.HideFromCaptures = true;
        var panel = await VerifyStandbyTray(app, model, defaultChoice, folder);
        model.SetInterfaceScale(1.5);
        model.Settings.RecordsSidebarWidth = 252;
        var records = new MainWindow(model);
        records.Width = records.MinWidth;
        panel.Width = panel.MinWidth;
        panel.Height = panel.MinHeight;
        try
        {
            Prepare(records);
            CheckLiveShortcut(records, visible: false, "standby");
            Save(records, folder, "records-live-shortcut-standby", keepOpen: true);
            foreach (var picker in new[] { records.ListenProjectBox, panel.ProjectBox })
            {
                var groups = picker.Items.Cast<ComboBoxItem>().Select(item => (string)item.Tag).ToArray();
                SyncCheck(groups[0] == "" && !groups.Contains(archived.Id) && Array.IndexOf(groups, alpha.Id) < Array.IndexOf(groups, zulu.Id),
                    "The realtime picker should list No group, then active groups in name order.");
            }
            records.ListenProjectBox.SelectedValue = zulu.Id;
            records.ListenModelPicker.SelectedValue = otherChoice;
            SyncCheck(Equals(panel.ProjectBox.SelectedValue, zulu.Id) && panel.ModelPicker.Choice == otherChoice,
                "The records choices did not reach the board's selectors.");

            // 打开实时面板 and 打开会议记录 never open the microphone.
            model.Settings.TrayAction = TrayClickAction.RealtimePanel;
            Click(panel.HideBtn);
            await Task.Delay(1010); // The production tray handler debounces a rapid second click.
            await app.TrayClick();
            SyncCheck(panel.IsVisible && panel.StartOptions.IsVisible && !model.IsStartingMeeting && !model.IsListening
                && model.NextMeetingGroup == zulu.Id && model.NextMeetingModel == otherChoice,
                "Opening the panel from the tray started a meeting or lost the shared selection.");
            model.Settings.TrayAction = TrayClickAction.MeetingRecords;
            Click(panel.HideBtn);
            await Task.Delay(1010);
            await app.TrayClick();
            SyncCheck(!panel.IsVisible && !model.IsStartingMeeting && !model.IsListening
                && Application.Current.Windows.OfType<MainWindow>().Any(w => w.IsVisible),
                "Opening the records from the tray showed the panel or started a meeting.");
            panel.ShowStandby(null, offscreen: true);
            panel.ProjectBox.SelectedValue = alpha.Id;
            panel.ModelPicker.SelectedValue = defaultChoice;
            SyncCheck(Equals(records.ListenProjectBox.SelectedValue, alpha.Id) && records.ListenModelPicker.Choice == defaultChoice,
                "The board's choices did not reach the records window.");
            panel.ModelPicker.SelectedValue = otherChoice;
            SyncCheck(model.RealtimeChoice == defaultChoice && model.NextMeetingModel == otherChoice,
                "A one-meeting override changed the saved default or was not used for the next meeting.");

            var meetingId = model.Store.All.First().Id;
            model.Store.MoveToGroup(meetingId, alpha.Id);
            model.Store.SetGroupArchived(alpha.Id, true);
            var allScope = records.ArchiveFilters.Children.Cast<RadioButton>().Single(tab => Equals(tab.Tag, "1"));
            allScope.IsChecked = true;
            var row = records.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children).Single(r => r.Id == meetingId);
            records.PopulateTreeMenu(new ContextMenu(), row);
            SyncCheck(!records.ResumeBtn.IsEnabled && Equals(records.ResumeBtn.ToolTip, L.T(AppModel.RestoreMeetingGroupFirst)),
                "The details offered Resume while the group was archived.");
            await records.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var meetings = model.Store.All.Count;
            SyncCheck(panel.ProjectBox.SelectedIndex == -1 && panel.SelectionHint.Text == L.T(AppModel.UnavailableMeetingGroup),
                "Archiving the draft group did not invalidate the visible selection.");
            await panel.StartMeetingFromPanel();
            SyncCheck(panel.StartError.IsVisible && panel.StartErrorText.Text == L.T(AppModel.UnavailableMeetingGroup)
                && model.Store.All.Count == meetings && !model.IsListening,
                "Starting with an archived selection did not reject it inline without writing a meeting.");
            panel.ProjectBox.SelectedValue = "";
            model.Settings.QwenAlignerAsrBaseUrl = "";
            await panel.StartMeetingFromPanel();
            SyncCheck(panel.StartError.IsVisible && panel.StartErrorText.Text == L.T("请先完成识别模型下载") && model.NextMeetingModel == otherChoice
                && model.Store.All.Count == meetings && !model.IsListening && panel.IsVisible, "An unavailable model was replaced or not reported inline.");
            CheckLiveShortcut(records, visible: false, "unavailable model");
            model.Store.SetGroupArchived(alpha.Id, false);
            WaitFor(() => records.ResumeBtn.IsEnabled);
            SyncCheck(model.Store.IsArchived(meetingId), "Reopening the group also restored its archived meeting.");

            var scopes = records.ArchiveFilters.Children.Cast<RadioButton>().ToArray();
            SyncCheck(scopes.Length == 3 && scopes.All(tab => Math.Abs(tab.ActualWidth - scopes[0].ActualWidth) < 1
                && Descendants(tab).OfType<TextBlock>().Single() is { } text && text.ActualHeight <= text.FontSize * 1.6),
                "Archive filters are unequal or split onto multiple lines at 150% scale and minimum sidebar width.");
            SyncCheck(records.SearchBar.IsVisible && records.SearchBox.Focusable
                && AutomationProperties.GetName(records.SearchBox) == L.T("搜索全部会议"), "Library search is not keyboard-discoverable.");
            records.SearchBox.Text = "unique-snapshot-word-not-in-any-meeting";
            _ = records.SubmitLibrarySearch();
            WaitFor(() => !records.SessionList.Items.OfType<SessionGroupNode>().Any(g => g.Children.Count > 0));
            SyncCheck(records.SearchState.IsVisible, "The submitted query did not report its result.");
            Save(records, folder, "records-search-narrow-150", keepOpen: true);
            KeyEventArgs Escape(UIElement target)
            {
                var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(records), 0, Key.Escape)
                    { RoutedEvent = Keyboard.KeyDownEvent };
                target.RaiseEvent(key);
                return key;
            }
            records.ListenProjectBox.Focus();
            records.ListenProjectBox.IsDropDownOpen = true;
            Escape(records.ListenProjectBox);
            SyncCheck(!records.ListenProjectBox.IsDropDownOpen && records.SearchState.IsVisible,
                "Escape cleared Search before the dropdown could dismiss itself.");
            records.SearchBox.Focus();
            var escape = Escape(records.SearchBox);
            SyncCheck(escape.Handled && !records.SearchState.IsVisible && records.SearchBox.Text.Length == 0
                && records.SessionList.Items.OfType<SessionGroupNode>().Any(g => g.Children.Count > 0), "Esc did not clear and restore the unfiltered records.");

            panel.Preview(meetingId, notesTab: false);
            Prepare(panel);
            panel.OnStopped();
            await VerifyInlineSelectors(app, model, panel, records, zulu.Id, defaultChoice, otherChoice, folder);
            if (vadModel != null) await VerifyRealtimeRetry(app, model, records, panel, meetingId, zulu.Id, vadModel, folder);
            File.WriteAllText(Path.Combine(folder, "realtime-panel-checks.txt"),
                "Cold tray click opens the full idle board with inline selectors, two working tabs, no unrelated history, and no start request. Records navigation and bidirectional draft verified. Both tray paths preserve a draft while opening the same board. Invalid group/model errors stay inline. Records filters and dropdown-first Escape verified at minimum sidebar width and 150% interface scale.\n");
        }
        finally
        {
            records.Close();
            panel.Close();
            L.SetLanguage(previousLanguage);
        }
    }

    private static void ClickTrayStart(App app)
    {
        var menu = new ContextMenu();
        app.FillMenu(menu);
        ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static async Task<NotesWindow> VerifyStandbyTray(App app, AppModel model, string defaultChoice, string folder)
    {
        var language = L.Language;
        L.SetLanguage("zh-CN");
        model.SetInterfaceScale(1);
        DesktopTheme.Apply(DesktopThemeMode.Dark, windowsDark: true);
        var meetings = model.Store.All.Count;
        SyncCheck(meetings > 0 && model.Settings.TrayAction == TrayClickAction.RealtimePanel,
            "Cold tray fixture needs unrelated history and the default click preference.");
        model.Settings.Display = DisplayMode.Subtitles;
        model.SetMic(false);
        await app.TrayClick();
        var board = Application.Current.Windows.OfType<NotesWindow>().Single(w => w.IsVisible);
        board.UpdateLayout();
        CheckEmptyBoard(board, "cold tray click");
        SyncCheck(!model.IsStartingMeeting && !model.IsListening && model.Store.All.Count == meetings
            && board.ModelPicker.Choice == defaultChoice && board.AudioSources.Text == L.T("仅收听电脑声音。")
            && model.Settings.Display == DisplayMode.Subtitles && !Application.Current.Windows.OfType<SubtitleWindow>().Any(w => w.IsVisible),
            "Cold click changed the meeting state, selected model, audio source, or display preference.");
        CheckProtection(board, hidden: true);
        board.TabNotes.IsChecked = true;
        SyncCheck(board.NotesScroll.IsVisible && !board.LinesScroll.IsVisible && board.IdleHint.IsVisible,
            "The idle Notes tab did not stay selectable.");
        board.TabLines.IsChecked = true;
        Save(board, folder, "tray-board-standby-zh-CN", keepOpen: true);

        model.SetMic(true);
        SyncCheck(board.AudioSources.IsVisible && board.AudioSources.Text == L.T("收听电脑声音和麦克风。"),
            "The board did not update which sources would be heard.");
        model.Settings.AsrRealtimeChoice = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
        board.ShowStandby(lastMeetingId: null, offscreen: true);
        Click(board.StartBtn);
        SyncCheck(board.IsVisible && board.StartError.IsVisible
            && model.NextMeetingModelOverride == null && model.Store.All.Count == meetings
            && !Application.Current.Windows.OfType<SetupWindow>().Any(w => w.IsVisible), "Missing saved model did not stay inline.");
        model.Settings.AsrRealtimeChoice = defaultChoice;
        Click(board.RecordsBtn);
        var records = Application.Current.Windows.OfType<MainWindow>().Single(w => w.IsVisible);
        SyncCheck(!board.IsVisible, "The idle board's Records button did not open records and hide the board.");
        records.Close();
        L.SetLanguage(language);
        await Task.Delay(1010);
        await app.TrayClick();
        SyncCheck(board.IsVisible && board.StartOptions.IsVisible && !board.StartError.IsVisible && board.ModelPicker.Choice == defaultChoice,
            "Reopening the idle board did not reflect the restored default model.");
        return board;
    }

    private static void CheckEmptyBoard(NotesWindow panel, string phase)
    {
        SyncCheck(panel.IsVisible && panel.StateText.Text == L.T("未开始") && panel.StartBtn.IsVisible
            && panel.StartOptions.IsVisible && panel.ProjectBox.IsVisible && panel.ModelPicker.IsVisible && panel.RecordsBtn.IsVisible
            && panel.TabLines.IsVisible && panel.TabNotes.IsVisible && panel.IdleHint.IsVisible
            && !panel.StopBtn.IsVisible && !panel.PauseBtn.IsVisible && !panel.LiveDot.IsVisible && !panel.ClockText.IsVisible
            && !panel.LivePanel.IsVisible && !panel.ScratchpadBtn.IsVisible && panel.LinesList.Items.Count == 0 && panel.NotesHost.Content == null,
            $"The board had stale meeting content or controls during {phase}.");
    }

    private static void CheckProtection(Visual visual, bool hidden)
    {
        var source = (HwndSource)PresentationSource.FromVisual(visual);
        SyncCheck((GetWindowLong(source.Handle, -20) & 0x08000000) != 0
            && SendMessage(source.Handle, 0x0021, 0, 0) == 3, // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            "Overlay surface can activate or discards its click instead of returning MA_NOACTIVATE.");
        SyncCheck(GetWindowDisplayAffinity(source.Handle, out var affinity) && (hidden ? affinity is 0x11 or 0x1 : affinity == 0),
            "Overlay surface did not apply the capture preference.");
    }

    private static async Task VerifyInlineSelectors(App app, AppModel model, NotesWindow panel, MainWindow records,
        string longGroup, string defaultChoice, string otherChoice, string folder)
    {
        // Restore the model removed by the unavailable-model check and put a long name in the closed field.
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.QwenAligner, "auto", QwenAlignerRecognizer.DefaultModel,
            "http://127.0.0.1:19572"), null), "The second isolated model choice was not restored.");
        panel.ProjectBox.SelectedValue = longGroup;
        panel.ModelPicker.SelectedValue = defaultChoice;
        panel.UpdateLayout();
        var headerBottom = panel.Header.TranslatePoint(new Point(0, panel.Header.ActualHeight), panel).Y;
        var groupAt = panel.ProjectBox.TranslatePoint(new Point(), panel);
        var modelAt = panel.ModelPicker.TranslatePoint(new Point(), panel);
        var tabsAt = panel.MeetingTabs.TranslatePoint(new Point(), panel).Y;
        SyncCheck(groupAt.Y >= headerBottom && Math.Abs(groupAt.Y - modelAt.Y) < .5
            && modelAt.Y + panel.ModelPicker.ActualHeight <= tabsAt && groupAt.X + panel.ProjectBox.ActualWidth < modelAt.X
            && Math.Abs(panel.ProjectBox.ActualWidth - panel.ModelPicker.ActualWidth) < .5,
            "At 320 DIP the selectors do not occupy one equal-width row between the header and tabs.");
        var selectedName = (ContentPresenter)panel.ProjectBox.Template.FindName("shown", panel.ProjectBox);
        var label = Descendants(selectedName).OfType<TextBlock>().Single();
        SyncCheck(label.Text.Length > 80 && label.TextTrimming == TextTrimming.CharacterEllipsis && label.TextWrapping == TextWrapping.NoWrap
            && selectedName.TranslatePoint(new Point(selectedName.ActualWidth, 0), panel.ProjectBox).X <= panel.ProjectBox.ActualWidth - 25,
            "The closed long group name can cover its chevron or wrap to another line.");

        var lines = panel.LinesList.Items.Count;
        panel.LinesScroll.ScrollToVerticalOffset(68);
        panel.UpdateLayout();
        var offset = panel.LinesScroll.VerticalOffset;
        SyncCheck(lines > 0 && offset > 0, "The fixture has no scrollable transcript.");
        CheckProtection(panel, hidden: true);
        foreach (var box in new ComboBox[] { panel.ProjectBox, panel.ModelPicker })
        {
            var list = (Popup)box.Template.FindName("PART_Popup", box);
            box.IsDropDownOpen = true;
            await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var source = (HwndSource)PresentationSource.FromVisual(list.Child);
            var listContent = (FrameworkElement)list.Child;
            var listWidth = listContent.ActualWidth;
            var listLeft = box.TranslatePoint(new Point(list.HorizontalOffset + listContent.Margin.Left, 0), panel.StartOptions).X;
            SyncCheck(listWidth > box.ActualWidth + 60 && listLeft >= -.5 && listLeft + listWidth <= panel.StartOptions.ActualWidth + .5,
                $"The list has insufficient reading width or extends past the board ({listLeft} + {listWidth} DIP).");
            SyncCheck(source.Handle != new WindowInteropHelper(panel).Handle, "The list is not its own WPF popup HWND.");
            CheckProtection(list.Child, hidden: true);
            SaveElement((FrameworkElement)list.Child, folder, box == panel.ProjectBox ? "inline-start-groups" : "inline-start-models", Brushes.DimGray);
            model.Settings.HideFromCaptures = false;
            app.ApplyOverlayCapturePreference();
            CheckProtection(panel, hidden: false);
            CheckProtection(list.Child, hidden: false);
            model.Settings.HideFromCaptures = true;
            app.ApplyOverlayCapturePreference();
            CheckProtection(panel, hidden: true);
            CheckProtection(list.Child, hidden: true);

            var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
            panel.StartBtn.RaiseEvent(press);
            SyncCheck(press.Handled && !box.IsDropDownOpen && panel.IsVisible && !model.IsStartingMeeting && !model.IsListening,
                "The first press on Start did not just dismiss the open dropdown.");
            box.IsDropDownOpen = true;
            await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var item = box.ItemContainerGenerator.ContainerFromIndex(box == panel.ProjectBox ? 1 : 0) as ComboBoxItem;
            SyncCheck(item != null, "The board did not create the expected dropdown row.");
            item!.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            SyncCheck(!box.IsDropDownOpen && panel.IsVisible && box.SelectedItem != null &&
                (box == panel.ProjectBox ? Equals(records.ListenProjectBox.SelectedValue, box.SelectedValue) : records.ListenModelPicker.Choice == panel.ModelPicker.Choice),
                "Selecting a real WPF dropdown row did not keep the board open and update the shared selection.");

            // Simulate the lower and upper edges of a monitor work area with the real WPF list viewport.
            foreach (var alongBottom in new[] { true, false })
            {
                var roomAbove = alongBottom ? 68 : 8;
                var roomBelow = alongBottom ? 8 : 68;
                var left = box == panel.ProjectBox ? -12 : box.ActualWidth - panel.StartOptions.ActualWidth - 12;
                var work = new Rect(left, -roomAbove, panel.StartOptions.ActualWidth + 24, roomAbove + box.ActualHeight + roomBelow);
                NotesWindow.FitStartDropdown(box, list, work);
                box.IsDropDownOpen = true;
                await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var content = (FrameworkElement)list.Child;
                content.UpdateLayout();
                var scroll = Descendants(content).OfType<ScrollViewer>().First();
                var available = (alongBottom ? roomAbove : roomBelow) - Math.Abs(list.VerticalOffset);
                var height = content.ActualHeight + content.Margin.Top + content.Margin.Bottom;
                var width = content.ActualWidth + content.Margin.Left + content.Margin.Right;
                SyncCheck(list.Placement == (alongBottom ? PlacementMode.Top : PlacementMode.Bottom)
                    && height <= available + .5 && width <= work.Width + .5 && scroll.ScrollableHeight > 0,
                    $"{box.GetType().Name}: placement={list.Placement}, height={height}/{available}, width={width}/{work.Width}, "
                    + $"extent={scroll.ExtentHeight}, viewport={scroll.ViewportHeight}.");
                if (alongBottom)
                {
                    scroll.ScrollToEnd();
                    content.UpdateLayout();
                    SyncCheck(scroll.VerticalOffset > 0 && Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) < 1,
                        "The capped list cannot scroll to the last row.");
                }
                CheckProtection(content, hidden: true);
                box.IsDropDownOpen = false;
            }
        }
        SyncCheck(panel.TabLines.IsChecked == true && panel.LinesList.Items.Count == lines && panel.LinesScroll.VerticalOffset == offset,
            "Choosing the group and model moved or replaced the previous transcript.");

        panel.TabNotes.IsChecked = true;
        panel.NotesScroll.ScrollToVerticalOffset(82);
        panel.UpdateLayout();
        offset = panel.NotesScroll.VerticalOffset;
        var note = panel.NotesHost.Content;
        SyncCheck(offset > 0, "The fixture has no scrollable notes.");
        panel.ProjectBox.SelectedValue = longGroup;
        panel.ModelPicker.SelectedValue = otherChoice;
        panel.UpdateLayout();
        SyncCheck(panel.TabNotes.IsChecked == true && panel.NotesScroll.IsVisible && panel.NotesScroll.VerticalOffset == offset
            && ReferenceEquals(panel.NotesHost.Content, note), "Changing the inline selections changed the notes tab, content, or scroll position.");

        DesktopTheme.Apply(DesktopThemeMode.Light, windowsDark: false);
        Save(panel, folder, "inline-start-ended-narrow-light", keepOpen: true);
        DesktopTheme.Apply(DesktopThemeMode.Dark, windowsDark: true);
        Save(panel, folder, "inline-start-ended-narrow-dark", keepOpen: true);
        File.WriteAllText(Path.Combine(folder, "inline-start-selector-checks.txt"),
            "At 320 DIP and 150% scale, equal-width inline fields remain between header and tabs; long selections elide before the chevron. Actual WPF group/model rows and preview press exercised. Panel and both popup HWNDs refuse activation and follow capture preference. Work-area edges simulated at top and bottom; real lists expand inward for readable names, cap height and scroll to the last row. Light/dark renders saved. Changing selections preserves the transcript and notes tab and scroll offsets.\n");
    }

    private static void CheckLiveShortcut(MainWindow records, bool visible, string phase)
    {
        records.UpdateLayout();
        SyncCheck(visible ? records.LiveBtn.IsVisible : records.LiveBtn.Visibility == Visibility.Collapsed && records.LiveBtn.DesiredSize.Height == 0,
            $"The Records-to-panel shortcut has the wrong visibility or takes space during {phase}.");
    }

    private static async Task VerifyRealtimeRetry(App app, AppModel model, MainWindow records, NotesWindow panel, string meetingId,
        string groupId, string vadModel, string folder)
    {
        Directory.CreateDirectory(Paths.Models);
        File.Copy(vadModel, model.Models.Vad);
        File.WriteAllText(model.Models.Vad + ".ok", "isolated Silero VAD fixture");
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var root = $"http://127.0.0.1:{((IPEndPoint)reserve.LocalEndpoint).Port}/";
        using var receiver = new HttpListener();
        receiver.Prefixes.Add(root);
        reserve.Stop();
        receiver.Start();

        var choice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        model.Settings.AsrRealtimeChoice = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
        model.Settings.Display = DisplayMode.Subtitles;
        model.Settings.KeepAudio = false;
        model.Settings.TranslationOn = false;
        bool SaveRoute(string path, string name) => model.TrySaveAsrProvider(
            new(AsrBackends.OpenAi, "en", name, root + path + "/v1") { PresetId = RemoteAsrPresets.Custom }, null);
        SyncCheck(SaveRoute("old", "snapshot-model-old"), "The initial anonymous loopback preset was not saved.");
        model.FeedFile = Path.Combine(folder, "missing-start-input.wav");
        var meetingCount = model.Store.All.Count;
        var previousNotes = panel.NotesHost.Content;
        panel.ModelPicker.SelectedValue = choice;
        panel.TabLines.IsChecked = true;
        panel.UpdateLayout();
        panel.LinesScroll.ScrollToVerticalOffset(panel.LinesScroll.ScrollableHeight - 15);
        panel.UpdateLayout();
        var previousOffset = panel.LinesScroll.VerticalOffset;
        SyncCheck(Math.Abs(panel.LinesScroll.ScrollableHeight - previousOffset - 15) < .5
            && model.LoadedCloudAsrRoute?.Address != root + "old/v1", "The fixture did not start 15 DIP from the bottom with an unloaded model.");
        var previousLines = panel.LinesList.Items.Cast<LineVM>().ToArray();
        var starting = panel.StartMeetingFromPanel();
        SyncCheck(model.IsStartingMeeting && !model.IsListening && !panel.StartBtn.IsEnabled && !panel.ProjectBox.IsEnabled && !panel.ModelPicker.IsEnabled,
            "The board did not lock its choices and Start action while capture was preparing.");
        await panel.StartMeetingFromPanel(); // A repeated submission while disabled must not start another request.
        CheckLiveShortcut(records, visible: false, "startup pending");
        // A store notification during preparation must not follow the old transcript to its end.
        model.Store.Mutate(meetingId, s => s.Renamed = true);
        await starting;
        await panel.Dispatcher.InvokeAsync(() => panel.UpdateLayout(), DispatcherPriority.Background);
        SyncCheck(!model.IsListening && model.LoadedCloudAsrRoute?.Address == root + "old/v1" && model.Store.All.Count == meetingCount
            && panel.IsVisible && panel.StartError.IsVisible && panel.StartErrorText.Text == L.T("无法开始收听，请检查音频设备后重试。")
            && panel.StartBtn.IsEnabled && panel.TabLines.IsChecked == true && ReferenceEquals(previousNotes, panel.NotesHost.Content)
            && panel.LinesList.Items.Cast<LineVM>().SequenceEqual(previousLines) && panel.LinesScroll.VerticalOffset == previousOffset
            && panel.LinesScroll.ViewportHeight > 30,
            $"Failed capture changed the previous transcript or its reading area (offset {panel.LinesScroll.VerticalOffset}/{previousOffset}, "
            + $"viewport {panel.LinesScroll.ViewportHeight} DIP).");
        Save(panel, folder, "inline-start-capture-failed", keepOpen: true);
        CheckLiveShortcut(records, visible: false, "failed capture");
        Save(records, folder, "records-live-shortcut-start-failed", keepOpen: true);
        SyncCheck(SaveRoute("new", "snapshot-model-new"), "The edited loopback preset was not saved.");

        var clip = Path.Combine(folder, "realtime-retry-silence.wav");
        using (var writer = new Pcm16WavWriter(clip)) writer.Write(new float[16000]);
        model.FeedFile = clip;
        try
        {
            panel.TabNotes.IsChecked = true;
            panel.NotesScroll.ScrollToVerticalOffset(80);
            panel.UpdateLayout();
            Click(panel.StartBtn);
            SyncCheck(panel.TabNotes.IsChecked == true && panel.NotesScroll.IsVisible && !model.IsListening,
                "The last meeting disappeared before the new audio source was ready.");
            WaitFor(() => model.IsListening && panel.StopBtn.IsVisible);
            panel.UpdateLayout();
            SyncCheck(panel.IsVisible && !panel.StartOptions.IsVisible && !panel.StartBtn.IsVisible && model.Store.All.Count == meetingCount + 1
                && model.Store.GroupOf(model.LiveSessionId!) == groupId && model.LoadedCloudAsrRoute?.Address == root + "new/v1"
                && panel.TabLines.IsChecked == true && panel.LinesList.Items.Count == 0 && panel.LinesScroll.VerticalOffset == 0
                && model.Settings.Display == DisplayMode.Subtitles && !Application.Current.Windows.OfType<SubtitleWindow>().Any(w => w.IsVisible)
                && !Application.Current.Windows.OfType<SetupWindow>().Any(w => w.IsVisible),
                "One click did not start the selected group/model and switch the same board to the new meeting without navigation.");
            var startedRun = model.ListeningRun!;
            Click(panel.RecordsBtn);
            SyncCheck(!panel.IsVisible && model.IsListening && ReferenceEquals(model.ListeningRun, startedRun),
                "Opening Records from the board cancelled a meeting that had already started.");
            Application.Current.Windows.OfType<MainWindow>().Single(w => w != records && w.IsVisible).Close();
            model.StopListening(startedRun);
            model.Settings.AsrRealtimeChoice = choice;
            var cli = (ICliApp)model;
            SyncCheck(await cli.StartListening(meetingId) && model.LiveSessionId == meetingId,
                "The CLI model entry could not resume the existing record with the test file.");
            SyncCheck(!panel.IsVisible && model.Settings.Display == DisplayMode.Subtitles
                && !Application.Current.Windows.OfType<SubtitleWindow>().Any(w => w.IsVisible),
                "A CLI start reopened the hidden board or changed which overlay was shown.");
            records.ActiveScope.IsChecked = true;
            SessionRow? VisibleMeeting() => records.SessionList.Items.OfType<SessionGroupNode>()
                .SelectMany(group => group.Children).FirstOrDefault(row => row.Id == meetingId);
            SyncCheck(VisibleMeeting() is { Archived: false } && model.Store.IsArchived(meetingId),
                "Archived continuation was not shown in the active list without changing storage.");
            // Drain the queued state update, without waiting for application idle during capture.
            await records.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
            CheckLiveShortcut(records, visible: true, "recording");
            // The snapshot's standalone window does not receive the tray's primary-button refresh.
            records.Refresh();
            records.UpdateLayout();
            SaveElement((FrameworkElement)records.Content, folder, "records-live-shortcut-recording", records.Background);
            Click(records.LiveBtn);
            SyncCheck(panel.IsVisible && !panel.StartOptions.IsVisible, "The shortcut did not open the board without the selectors while recording.");
            model.SetPaused(true);
            SyncCheck(model.IsPaused && !panel.StartOptions.IsVisible && panel.PauseBtn.IsVisible,
                "Pause did not keep the selectors hidden while offering Resume.");
            CheckLiveShortcut(records, visible: true, "paused");
            SaveElement((FrameworkElement)records.Content, folder, "records-live-shortcut-paused", records.Background);
            panel.UpdateLayout();
            SaveElement((FrameworkElement)panel.Content, folder, "live-shortcut-panel-paused", Brushes.DimGray);
            model.SetPaused(false);
            model.Settings.HideFromCaptures = true;
            panel.ApplyCapturable();
            var settings = new SettingsWindow(model);
            try
            {
                Prepare(settings);
                settings.Capturable.IsChecked = false;
                SyncCheck(panel.IsVisible && model.Settings.Display == DisplayMode.Subtitles
                    && GetWindowDisplayAffinity(new WindowInteropHelper(panel).Handle, out var affinity) && affinity == 0,
                    "Changing capture visibility replaced the explicit panel with the saved subtitle view.");
            }
            finally { settings.Close(); }

            // The real recognizer sends synthetic samples only to the loopback receiver. The same
            // listener accepts either URL so a stale endpoint is observed, rather than timing out.
            var recognizer = model.Recognizer!;
            var tone = Enumerable.Range(0, 16000).Select(i => .12f * MathF.Sin(i * .17f)).ToArray();
            var recognition = Task.Run(() => recognizer.Recognize(tone));
            var exchange = await receiver.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(8));
            using var input = new StreamReader(exchange.Request.InputStream, Encoding.UTF8);
            var data = await input.ReadToEndAsync();
            var payload = Encoding.UTF8.GetBytes("{\"text\":\"fixture response\"}");
            exchange.Response.ContentType = "application/json";
            exchange.Response.ContentLength64 = payload.Length;
            await exchange.Response.OutputStream.WriteAsync(payload);
            exchange.Response.Close();
            await recognition.WaitAsync(TimeSpan.FromSeconds(8));
            SyncCheck(exchange.Request.RawUrl == "/new/v1/audio/transcriptions" && data.Contains("snapshot-model-new", StringComparison.Ordinal)
                && !data.Contains("snapshot-model-old", StringComparison.Ordinal), "Retry sent audio using stale settings.");

            model.StopListening(model.ListeningRun!);
            WaitFor(() => VisibleMeeting() == null && records.LiveBtn.Visibility == Visibility.Collapsed);
            CheckLiveShortcut(records, visible: false, "ended");
            records.Refresh();
            Save(records, folder, "records-live-shortcut-ended", keepOpen: true);
            model.Store.Flush();
            SyncCheck(new SessionStore().IsArchived(meetingId), "The resumed meeting did not retain its archive flag on disk.");

            // The tray must reopen the saved meeting in place, even with floating subtitles selected.
            panel.TabLines.IsChecked = true;
            panel.UpdateLayout();
            panel.LinesScroll.ScrollToVerticalOffset(panel.LinesScroll.ScrollableHeight - 15);
            panel.UpdateLayout();
            var endedLines = panel.LinesList.Items.Cast<LineVM>().ToArray();
            var endedOffset = panel.LinesScroll.VerticalOffset;
            var endedNotes = panel.NotesHost.Content;
            SyncCheck(endedLines.Length > 0 && endedOffset > 0 && Math.Abs(panel.LinesScroll.ScrollableHeight - endedOffset - 15) < .5,
                "The ended meeting needs a real near-bottom transcript for the reopen check.");
            Click(panel.HideBtn);
            model.Settings.TrayAction = TrayClickAction.RealtimePanel;
            await TrayClickAfterDebounce(app);
            panel.UpdateLayout();
            SyncCheck(panel.IsVisible && panel.TabLines.IsChecked == true && panel.StartOptions.IsVisible && !panel.StopBtn.IsVisible
                && panel.StateText.Text == L.T("已结束") && !model.IsListening
                && panel.LinesList.Items.Cast<LineVM>().SequenceEqual(endedLines) && panel.LinesScroll.VerticalOffset == endedOffset
                && ReferenceEquals(panel.NotesHost.Content, endedNotes), "Tray reopen changed the finished meeting's tab, content, or reading position.");

            await VerifyVisiblePanelCliStart(model, cli, panel, meetingId, folder);
            SyncCheck(model.NextMeetingModelOverride == null && model.Settings.LastNewMeeting is { } last
                && last.AsrChoice == model.NextMeetingModel && (last.Project ?? "") == (model.NextMeetingGroup ?? ""),
                "A successful start did not become the next meeting's starting point.");
            await VerifyStartCancellation(app, model, records, panel, folder);

            // The separate Records start displayed subtitles and ended without a transcript. The
            // hidden board was still on the previous meeting when that latest run ended empty.
            await TrayClickAfterDebounce(app);
            CheckEmptyBoard(panel, "reopening after an empty subtitle-only run");
            SyncCheck(await model.StartListening(choice: choice, resumeSessionId: meetingId), "The deleted-record check could not reopen its source meeting.");
            app.OpenLivePanel();
            model.StopListening(model.ListeningRun!);
            SyncCheck(panel.LinesList.Items.Count > 0 && panel.NotesHost.Content != null, "The deleted-record check needs a populated ended board.");
            Click(panel.HideBtn);
            model.Store.Delete(meetingId);
            await TrayClickAfterDebounce(app);
            CheckEmptyBoard(panel, "reopening after deleting the last meeting");

            model.Settings.Display = DisplayMode.Notes;
            model.Settings.TrayAction = TrayClickAction.QuickStart;
            ClickTrayStart(app);
            WaitFor(() => model.IsListening && panel.StopBtn.IsVisible);
            SyncCheck(!panel.StartOptions.IsVisible, "Right-click start still showed the selectors.");
            model.StopListening(model.ListeningRun!);
            await TrayClickAfterDebounce(app);
            SyncCheck(model.IsListening && panel.StopBtn.IsVisible && !panel.StartOptions.IsVisible,
                "Left-click quick start did not start a meeting.");
            var running = model.LiveSessionId;
            model.SetPaused(true);
            await TrayClickAfterDebounce(app);
            SyncCheck(model.IsPaused && model.LiveSessionId == running, "Quick start resumed or replaced a paused meeting.");
            model.StopListening(model.ListeningRun!);
            File.WriteAllText(Path.Combine(folder, "realtime-retry-checks.txt"),
                "Capture failure after model load stays inline and preserves the previous transcript 15 DIP from the bottom. One Start click retries with the selected group and updated model, then clears the old view only when audio starts. The same board stays open with the subtitle preference unchanged. Opening Records leaves an already-running meeting active. Records shortcut hides during startup/failure/end and shows while recording/paused. Selectors stay hidden while recording and paused. Synthetic audio went only to localhost. Capture preference preserved the explicit panel; archived continuation stayed archived on disk. Tray restored the finished meeting's tab, content and offset. Empty subtitle-only and deleted runs reset the board to idle with no stale content. Left and right direct starts work without a draft.\n");
        }
        finally
        {
            if (model.ListeningRun is { } run) model.StopListening(run);
            panel.Hide();
            model.FeedFile = null;
        }
    }

    private static async Task VerifyVisiblePanelCliStart(AppModel model, ICliApp cli, NotesWindow panel, string meetingId, string folder)
    {
        panel.TabNotes.IsChecked = true;
        var oldNotes = panel.NotesHost.Content;
        SyncCheck(oldNotes != null && panel.LinesList.Items.Count > 0, "The ended board needs notes and a transcript before the CLI start.");
        SyncCheck(await cli.StartListening(resumeId: null) && model.LiveSessionId != meetingId,
            "The CLI model entry could not start a fresh meeting.");
        panel.UpdateLayout();
        SyncCheck(panel.IsVisible && panel.StateText.Text == L.T("收听中") && panel.PauseBtn.IsVisible && panel.StopBtn.IsVisible
            && !panel.StartOptions.IsVisible && !panel.IdleHint.IsVisible && panel.TabLines.IsChecked == true
            && panel.LinesList.Items.Count == 0 && panel.LinesScroll.VerticalOffset == 0 && !ReferenceEquals(panel.NotesHost.Content, oldNotes),
            "The visible ended board did not bind to the new CLI recording and clear the old transcript and notes.");
        await cli.StopListening();
        CheckEmptyBoard(panel, "after stopping a fresh CLI meeting that had no transcript");

        SyncCheck(await cli.StartListening(meetingId) && model.LiveSessionId == meetingId && panel.StateText.Text == L.T("收听中")
            && panel.PauseBtn.IsVisible && panel.StopBtn.IsVisible && panel.LinesList.Items.Count > 0,
            "The visible idle board did not bind to the resumed CLI recording.");
        panel.TabNotes.IsChecked = true;
        panel.NotesScroll.ScrollToVerticalOffset(80);
        panel.UpdateLayout();
        var notes = panel.NotesHost.Content;
        var offset = panel.NotesScroll.VerticalOffset;
        Click(panel.PauseBtn);
        panel.UpdateLayout();
        SyncCheck(model.IsPaused && panel.StateText.Text == L.T("已暂停") && Equals(panel.PauseBtn.Content, L.T("继续"))
            && notes != null && offset > 0 && panel.TabNotes.IsChecked == true && panel.NotesScroll.VerticalOffset == offset
            && ReferenceEquals(panel.NotesHost.Content, notes), "Pause reset the current CLI run's notes tab, content, or reading position.");
        SaveElement((FrameworkElement)panel.Content, folder, "cli-visible-panel-paused", Brushes.DimGray);
        Click(panel.PauseBtn);
        panel.UpdateLayout();
        SyncCheck(!model.IsPaused && panel.StateText.Text == L.T("收听中") && panel.TabNotes.IsChecked == true
            && panel.NotesScroll.VerticalOffset == offset && ReferenceEquals(panel.NotesHost.Content, notes)
            && model.Settings.Display == DisplayMode.Subtitles
            && !Application.Current.Windows.OfType<SubtitleWindow>().Any(w => w.IsVisible),
            "Resume reset the reading view, opened subtitles, or changed the display preference.");
        await cli.StopListening();
        File.WriteAllText(Path.Combine(folder, "cli-visible-panel-checks.txt"),
            "Actual ICliApp model entry: a hidden board stayed hidden; a visible ended board switched to a fresh recording without old content; a visible idle board bound to a resumed record. Pause and Resume preserved the notes tab, document and scroll position. The subtitle preference stayed unchanged and no overlay opened as a side effect.\n");
    }

    private static async Task TrayClickAfterDebounce(App app)
    {
        await Task.Delay(1010);
        await app.TrayClick();
    }

    private static async Task VerifyStartCancellation(App app, AppModel model, MainWindow records, NotesWindow panel, string folder)
    {
        var closedBefore = model.Store.All.Count;
        var clip = model.FeedFile!;
        model.FeedFile = null;
        GatedCapture PrepareCapture()
        {
            var capture = new GatedCapture(clip);
            model.WindowsCaptureSources = () => (capture, null);
            return capture;
        }

        try
        {
            panel.TabNotes.IsChecked = true;
            panel.NotesScroll.ScrollToVerticalOffset(80);
            panel.UpdateLayout();
            var notes = panel.NotesHost.Content;
            var offset = panel.NotesScroll.VerticalOffset;
            SyncCheck(notes != null && offset > 0, "Cancellation needs the prior notes open at a reading position.");
            var cancelActions = new (Button Button, string Phase)[]
            {
                (panel.CancelStartBtn, "Cancel"), (panel.HideBtn, "Hide"), (panel.RecordsBtn, "Records"),
            };
            foreach (var (button, phase) in cancelActions)
            {
                var capture = PrepareCapture();
                var starting = panel.StartMeetingFromPanel();
                await capture.Preparing.Task.WaitAsync(TimeSpan.FromSeconds(8));
                SyncCheck(panel.IsVisible && panel.CancelStartBtn.IsEnabled && !panel.StartBtn.IsVisible && panel.TabNotes.IsChecked == true
                    && panel.BusyStartText.IsVisible && panel.BusyStartText.Text == L.T("正在开始会议…"),
                    $"The board lost the last meeting or the pending status before {phase}.");
                if (button == panel.CancelStartBtn)
                    Save(panel, folder, "inline-start-device-preparing", keepOpen: true);
                Click(button);
                if (button == panel.CancelStartBtn)
                    SyncCheck(panel.IsVisible && !panel.CancelStartBtn.IsEnabled && panel.BusyStartText.Text == L.T("正在取消…"),
                        "Cancel did not show the cancellation state on the same board.");
                else SyncCheck(!panel.IsVisible, $"{phase} did not hide the board.");
                if (button == panel.RecordsBtn)
                    Application.Current.Windows.OfType<MainWindow>().Single(w => w != records && w.IsVisible).Close();

                // Readiness can arrive immediately after the user leaves. It still must not write a meeting.
                capture.Ready.TrySetResult();
                await starting.WaitAsync(TimeSpan.FromSeconds(8));
                SyncCheck(capture.Disposed && !model.IsStartingMeeting && !model.IsListening && model.Store.All.Count == closedBefore,
                    $"{phase} let a late capture-ready signal start a meeting or left the capture open.");
                if (!panel.IsVisible) await TrayClickAfterDebounce(app);
                panel.UpdateLayout();
                SyncCheck(panel.IsVisible && panel.StartBtn.IsEnabled && !panel.BusyStartText.IsVisible && panel.TabNotes.IsChecked == true
                    && ReferenceEquals(panel.NotesHost.Content, notes) && panel.NotesScroll.VerticalOffset == offset,
                    $"{phase} did not restore the same notes view and reading position after cancellation.");
            }

            var recordsCapture = PrepareCapture();
            Click(records.ListenBtn);
            await recordsCapture.Preparing.Task.WaitAsync(TimeSpan.FromSeconds(8));
            SyncCheck(panel.IsVisible && !panel.CancelStartBtn.IsVisible && !panel.StartBtn.IsEnabled && panel.BusyStartText.IsVisible,
                "The board treated the Records request as its own or offered to start again.");
            Click(panel.RecordsBtn);
            Application.Current.Windows.OfType<MainWindow>().Single(w => w != records && w.IsVisible).Close();
            SyncCheck(!panel.IsVisible && model.IsStartingMeeting && !recordsCapture.Disposed,
                "Hiding or opening Records from the board cancelled the separate Records request.");
            recordsCapture.Ready.TrySetResult();
            var subtitles = () => Application.Current.Windows.OfType<SubtitleWindow>().Any(w => w.IsVisible);
            WaitFor(() => model.IsListening && subtitles());
            var emptyId = model.LiveSessionId!;
            SyncCheck(model.Store.All.Count == closedBefore + 1, "The Records start did not survive board navigation.");
            model.StopListening(model.ListeningRun!);
            SyncCheck(model.Store.Get(emptyId) == null && !subtitles() && !panel.IsVisible, "The empty fixture did not finish as a subtitle-only run.");
            File.WriteAllText(Path.Combine(folder, "inline-start-cancellation-checks.txt"),
                "Explicit Cancel, Hide and Records each released the board's gated audio request and rejected late readiness without writing a meeting. The previous notes tab, content and scroll position were retained. Opening Records from the board did not cancel a separate Records request; that request started and ended in the subtitle overlay.\n");
        }
        finally
        {
            model.WindowsCaptureSources = null;
            model.FeedFile = clip;
        }
    }

    // Uses the same fixture WAV as the retry checks, but gates device readiness at the real start boundary.
    private sealed class GatedCapture(string clip) : IPreparableAudioSource
    {
        private readonly FileSource source = new(clip);
        internal readonly TaskCompletionSource Preparing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }

        public event Action<float[]>? Samples { add => source.Samples += value; remove => source.Samples -= value; }
        public event Action<string>? Failed { add => source.Failed += value; remove => source.Failed -= value; }

        public async Task PrepareAsync()
        {
            await source.PrepareAsync();
            Preparing.TrySetResult();
            await Ready.Task;
        }

        public void Start() => source.Start();
        public void Stop() => source.Stop();
        public void Dispose()
        {
            source.Dispose();
            Disposed = true;
        }
    }
}
