using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyRecordsLayout(AppModel model, string folder)
    {
        var english = L.Language == "en";
        var zoom = ReadingScale.Interface.Factor;
        var oldWidth = model.Settings.RecordsSidebarWidth;
        var title = english
            ? "Regional Payments Platform Migration, Partner Integration, and Production Readiness Review for the December Rollout"
            : "华东区域支付平台迁移与合作伙伴接口联调专题会议：十二月正式上线前的风险复核与应急预案确认";
        var project = model.Store.CreateGroup(title);
        var id = model.Store.Import(new Session
        {
            Id = "snapshot-records-layout", Title = title, StartedAt = DateTime.UtcNow.AddMinutes(-2), EndedAt = DateTime.UtcNow.AddMinutes(-1),
            Lines = [new() { Id = "fixture", Src = title }],
            Notes = new() { Todos = Enumerable.Range(1, 120).Select(i => new NoteItem { Text = $"Fixture task {i}" }).ToList() },
        });
        static void Check(bool condition, string failure)
        {
            if (!condition) throw new InvalidOperationException(failure);
        }
        try
        {
            using (var wav = new HuiYi.Audio.Pcm16WavWriter(Path.Combine(model.Store.SessionFolder(id), "audio.wav")))
                wav.Write(new float[16000]);
            model.Settings.RecordsSidebarWidth = 290;
            var main = new MainWindow(model);
            try
            {
                // Start roomy enough to permit ordered keyboard and native GridSplitter changes,
                // then test the actual zoom/window-size path in the same instance.
                ReadingScale.Interface.Factor = 1;
                main.Width = 1230;
                Prepare(main);
                var fixtureRow = main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(group => group.Children).Single(row => row.Id == id);
                main.PopulateTreeMenu(new ContextMenu(), fixtureRow);
                var splitter = main.SidebarSplitter;
                double Width() => main.SidebarColumn.ActualWidth;
                void Arrow(Key key)
                {
                    var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(splitter), 0, key)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    splitter.RaiseEvent(args);
                    Check(args.Handled, "Splitter ignored arrow key.");
                    main.UpdateLayout();
                }
                void Drag(double delta, bool canceled = false)
                {
                    splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                    splitter.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
                    main.UpdateLayout();
                    splitter.RaiseEvent(new DragCompletedEventArgs(delta, 0, canceled) { RoutedEvent = Thumb.DragCompletedEvent });
                    main.UpdateLayout();
                }
                void CheckTools()
                {
                    var options = new FrameworkElement[] { main.ListenProjectBox, main.ListenModelHost };
                    for (var i = 0; i < main.SidebarActions.Children.Count; i++)
                    {
                        var option = options[i % options.Length];
                        var button = (FrameworkElement)main.SidebarActions.Children[i];
                        var x = option.TranslatePoint(new Point(), main.ZoomContent).X;
                        Check(Math.Abs(x - button.TranslatePoint(new Point(), main.ZoomContent).X) < 1
                            && Math.Abs(option.ActualWidth - button.ActualWidth) < 1,
                            $"Sidebar tool {i} did not align with its picker column.");
                    }
                    foreach (var notes in new[] { false, true })
                    {
                        main.ShowTab(notes);
                        main.UpdateLayout();
                        var tools = main.NotesTools.Children.OfType<FrameworkElement>().ToArray();
                        var positions = tools.Select(tool => tool.TranslatePoint(new Point(), main.NotesTools)).ToArray();
                        var columns = main.HeaderToolbar.ActualWidth < 480 ? 2 : 3;
                        Check(main.NotesTools.Columns == columns && tools.Length == 3
                            && tools.All(tool => Math.Abs(tool.ActualWidth - tools[0].ActualWidth) < 1)
                            && positions.Select(p => Math.Round(p.Y)).Distinct().Count() == (columns == 2 ? 2 : 1)
                            && tools.Zip(positions).All(p => p.Second.X >= 0 && p.Second.X + p.First.ActualWidth <= main.NotesTools.ActualWidth + 1),
                            "The toolbar did not fit in three equal columns.");
                        var retranscribe = main.RecordingTranscriptButton;
                        Check(main.AudioReplayBar.IsAncestorOf(retranscribe) && retranscribe.IsVisible == !notes
                            && (notes || (retranscribe.IsEnabled && main.AudioSlider.ActualWidth >= 80 && main.AudioDeleteBtn.IsVisible)),
                            $"Retranscribe playback layout: notes={notes}, visible={retranscribe.IsVisible}, enabled={retranscribe.IsEnabled}, "
                            + $"bar={main.AudioReplayBar.Visibility}, slider={main.AudioSlider.ActualWidth:F0}, meeting={main.TitleBox.Text}.");
                    }
                }
                Check(Width() == 290, $"Default sidebar width: {Width()}.");
                Arrow(Key.Right);
                Check(Width() == 302 && AppSettings.Load().RecordsSidebarWidth == 302, $"Keyboard sidebar width: {Width()}.");
                Drag(128);
                Check(Width() == 430 && AppSettings.Load().RecordsSidebarWidth == 430, $"Dragged sidebar width: {Width()}.");
                Drag(-50, canceled: true);
                Check(Width() == 430 && AppSettings.Load().RecordsSidebarWidth == 430, "Canceled resize lost the chosen width.");
                main.ListenProjectBox.SelectedValue = project.Id;
                var projectTip = (ToolTip)main.ListenProjectBox.ToolTip;
                projectTip.PlacementTarget = main.ListenProjectBox;
                var projectTipText = (TextBlock)((StackPanel)projectTip.Content).Children[1];
                Check(projectTipText.Text == title && main.ListenProjectBox.SelectionBoxItemTemplate != null,
                    "Project picker did not expose the full selection or apply the display template.");
                ReadingScale.Interface.Factor = zoom;
                main.Width = main.MinWidth;
                main.UpdateLayout();
                Check(Width() < 430 && main.ZoomContent.ColumnDefinitions[2].ActualWidth >= 419.9, $"Narrow window did not reserve detail room: {Width()}.");
                Arrow(Key.Right);
                Check(AppSettings.Load().RecordsSidebarWidth == 430, "Clamped sidebar width was written to disk.");
                Check(main.TodoBadgeText.Text == "99+" && main.TodoButton.IsVisible, "The synthetic pending count did not reach the sidebar.");
                var count = TodoCenter.Collect(model.Store).Count(t => !t.Done);
                Check(AutomationProperties.GetName(main.TodoButton).Contains(L.F("{0} 项待完成", count)), "The accessible pending count was lost.");
                CheckTools();
                Save(main, folder, "records-layout-narrow", keepOpen: true);
                main.ShowTab(notes: false);
                Save(main, folder, "records-layout-narrow-transcript", keepOpen: true);
                main.Width = Math.Max(main.MinWidth + 440, 1320 * Math.Max(1, zoom));
                main.UpdateLayout();
                CheckTools();
                Save(main, folder, "records-layout-wide", keepOpen: true);
                main.ShowTab(notes: false);
                Save(main, folder, "records-layout-wide-transcript", keepOpen: true);
                Check(Width() == 430, $"Widening did not recover the preferred width: {Width()}.");
                Check(main.TodoBadge.IsVisible && main.TodoBadgeText.ActualWidth >= main.TodoBadgeText.DesiredSize.Width, "Wide layout lost or clipped the badge.");
                var projectZoom = ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX;
                SaveDropDown(main.ListenProjectBox, folder, "records-layout-project-picker", projectZoom);
                if (english)
                {
                    Drag(-400);
                    Check(!main.TodoBadge.IsVisible && AutomationProperties.GetName(main.TodoButton).Contains(L.F("{0} 项待完成", count)),
                        "The narrowest sidebar did not hide the badge while retaining the accessible count.");
                    main.Width = main.MinWidth;
                    Save(main, folder, "records-layout-badge-hidden", keepOpen: true);
                    Check(main.SessionList.ActualHeight >= 70 && main.SessionList.Items.Count > 0,
                        $"The narrowest sidebar squeezed out the meeting list ({main.SessionList.ActualHeight} DIP).");
                    Check(AutomationProperties.GetName(main.ActiveScope) == L.T("未归档") &&
                        AutomationProperties.GetName(main.TranslateOn) == L.T("翻译字幕"), "A narrow control lost its full accessible name.");
                    if (main.SidebarTools.ScrollableHeight > 0)
                    {
                        main.SidebarTools.ScrollToBottom();
                        Save(main, folder, "records-layout-tools-scrolled", keepOpen: true);
                        Check(main.SidebarTools.VerticalOffset == main.SidebarTools.ScrollableHeight,
                            "The upper tools did not scroll to the search field.");
                        main.SidebarTools.ScrollToTop();
                    }
                    File.WriteAllText(Path.Combine(folder, "records-layout-compact-verification.txt"),
                        $"PASS: English {zoom:P0}, sidebar {Width():F0} DIP, meeting list {main.SessionList.ActualHeight:F0} DIP; archive tab and translation switch retain full UI Automation names.");
                    main.Width = Math.Max(main.MinWidth + 440, 1320);
                    main.UpdateLayout();
                    Drag(430 - Width());
                    Check(AppSettings.Load().RecordsSidebarWidth == 430, "The preferred width could not be restored after the badge check.");
                }
            }
            finally { main.Close(); }

            model.Settings.RecordsSidebarWidth = AppSettings.Load().RecordsSidebarWidth;
            var reopened = new MainWindow(model) { Width = 1320 };
            ReadingScale.Interface.Factor = 1;
            try
            {
                Prepare(reopened);
                Check(reopened.SidebarColumn.ActualWidth == 430, "Reopened sidebar did not use the saved width.");
            }
            finally
            {
                reopened.Close();
                ReadingScale.Interface.Factor = zoom;
            }

            var message = L.F("逐字稿和纪要会被删除。这场会议有 {0} 个本地录音文件，可以先另存，或连同会议一起删除。", 2);
            var dialog = Dialog.MeetingDeletion(L.F("删除「{0}」？", title), message, hasRecording: true);
            if (english) dialog.Width = Math.Min(dialog.Width, 460);
            try
            {
                Prepare(dialog);
                var buttons = Elements<Button>(dialog).ToArray();
                var root = (FrameworkElement)dialog.Content;
                var rows = buttons.Select(b => b.TranslatePoint(new Point(), root).Y).Distinct().Count();
                var heading = Elements<TextBlock>(dialog).Single(b => b.Text == dialog.Title);
                var description = Elements<TextBlock>(dialog).Single(b => b.Text == message);
                var scroll = Elements<ScrollViewer>(dialog).Single();
                Check(buttons.Length == 3 && buttons.All(b => b.ActualWidth > 0 && b.ActualHeight > 0) && buttons[0].IsDefault,
                    "The three deletion actions or safe default are missing.");
                if (english && zoom >= 1.5) Check(rows > 1, "The high-zoom deletion actions did not flow to separate rows.");
                if (L.Language == "zh-CN" && zoom <= 1.1 && dialog.Width == 680)
                    Check(rows == 1, "The deletion actions should fit on one row at this width.");
                Check(heading.ActualHeight > heading.FontSize * 1.5 && description.ActualHeight >= description.LineHeight && scroll.ScrollableHeight == 0,
                    "The acceptance title did not wrap, or the explanation did not fit.");
                Save(dialog, folder, "records-layout-delete-long-title", keepOpen: true);
            }
            finally { dialog.Close(); }
            File.WriteAllText(Path.Combine(folder, "records-layout-verification.txt"),
                $"PASS ({L.Language}, {zoom:P0}): routed keyboard and native splitter drag; canceled drag; disk width; shrink clamp; restoration on widening and reopen; aligned sidebar rows; three equal-width tools with narrow wrapping and a transcript-only retranscribe action; 120+ pending task badge and accessible full count; full project tooltip; long title and explanation with three deletion actions.");
        }
        finally
        {
            ReadingScale.Interface.Factor = zoom;
            model.Settings.RecordsSidebarWidth = oldWidth;
            model.Settings.Save();
            model.Store.Delete(id);
            model.Store.DeleteGroup(project.Id);
        }
    }
}
