using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static async Task VerifyRecordsLayout(AppModel model, string folder)
    {
        var english = L.Language == "en";
        var zoom = ReadingScale.Interface.Factor;
        var oldWidth = model.Settings.RecordsSidebarWidth;
        var title = english
            ? "Regional Payments Platform Migration, Partner Integration, and Production Readiness Review for the December Rollout"
            : "华东区域支付平台迁移与合作伙伴接口联调专题会议：十二月正式上线前的风险复核与应急预案确认";
        var project = model.Store.CreateGroup(english
            ? "December Rollout · Regional Payments Migration, Partner Integration, Production Readiness, and Incident Response"
            : "十二月上线专项组 · 华东区域支付平台迁移、合作伙伴接口联调、生产就绪检查与故障应急预案");
        var speakerNames = english ? new[] { "Maya Chen", "Sam Lee", "Iris Lin", "Alex Wong" } : new[] { "陈可", "李晓", "林清", "王逸" };
        var id = model.Store.Import(new Session
        {
            Id = "snapshot-records-layout", Title = title, StartedAt = DateTime.UtcNow.AddMinutes(-2), EndedAt = DateTime.UtcNow.AddMinutes(-1),
            Lines = speakerNames.Select((_, i) => new TranscriptLine { Id = $"fixture-{i}", Src = title, Voice = i + 1 }).ToList(),
            VoiceNames = speakerNames.Select((name, i) => (name, voice: (i + 1).ToString())).ToDictionary(x => x.voice, x => x.name),
            Notes = new()
            {
                Summary = english ? "The team reviewed the rollout and confirmed the follow-up tasks." : "本场会议复核了十二月上线安排，并确认了后续待办。",
                Todos = Enumerable.Range(1, 120).Select(i => new NoteItem { Text = english ? $"Rollout follow-up {i}" : $"上线跟进事项 {i}" }).ToList(),
            },
        });
        model.Store.MoveToGroup(id, project.Id);
        var other = model.Store.All.First(s => s.Id != id && s.IncludeInTodoCenter != true && SpeakerLabels.VoiceNumbers(s).Count == 0).Id;
        var baseCount = TodoCenter.CountIncludedPending(model.Store);
        var templateLayout = "";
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
                void SelectMeeting(string meetingId)
                {
                    var row = main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(group => group.Children).Single(r => r.Id == meetingId);
                    main.PopulateTreeMenu(new ContextMenu(), row);
                    main.UpdateLayout();
                }
                SelectMeeting(id);
                var toggle = main.MeetingTodos;
                var peer = (CheckBoxAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(toggle);
                var togglePattern = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!;
                var preference = model.Settings.IncludeNewMeetingsInTodoCenter;
                var notes = model.Store.Get(id)!.Notes;
                // Leave an unsaved choice in the new-meeting switch. Editing a record must not overwrite it.
                var draft = !model.NextMeetingTodos;
                main.ListenTodos.IsChecked = draft;
                void CheckToggle(bool added)
                {
                    Check(toggle.IsVisible && (toggle.IsChecked == true) == added
                        && Equals(toggle.Content, L.T(added ? "已加入待办中心" : "加入待办中心"))
                        && peer.GetName() == (string)toggle.Content
                        && peer.GetHelpText() == L.T(added ? "再次点击只移出本场会议的待办，保留纪要。" : "只加入本场会议的待办，不改动纪要或新建会议的默认选择。")
                        && togglePattern.ToggleState == (added ? ToggleState.On : ToggleState.Off)
                        && toggle.Focusable && toggle.IsTabStop && toggle.FocusVisualStyle != null && ToolTipService.GetShowsToolTipOnKeyboardFocus(toggle) == true,
                        $"Todo participation lost its state label, toggle pattern, or keyboard help: visible={toggle.IsVisible} checked={toggle.IsChecked} expected={added} "
                        + $"content={toggle.Content} name={peer.GetName()} help={peer.GetHelpText()} state={togglePattern.ToggleState}.");
                }
                void Space()
                {
                    foreach (var keyEvent in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(toggle), 0, Key.Space)
                        { RoutedEvent = keyEvent };
                        toggle.RaiseEvent(args);
                        Check(args.Handled, $"Todo participation did not handle {keyEvent.Name} for Space.");
                    }
                }
                async Task CheckBadge(int pending)
                {
                    var expected = L.T("待办中心") + " · " + L.F("{0} 项待完成", pending);
                    bool CountShown() => AutomationProperties.GetName(main.TodoButton) == expected;
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    while (!CountShown() && started.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(40);
                    Check(CountShown() && (pending <= 99 || main.TodoBadgeText.Text == "99+"), "The sidebar did not reflect the changed pending count.");
                }
                var sessionFile = Path.Combine(model.Store.SessionFolder(id), "session.json");
                void CheckSaved(bool added)
                {
                    var saved = new SessionStore().Get(id);
                    Check(saved?.IncludeInTodoCenter == added
                        && model.Store.Get(id)!.IncludeInTodoCenter == added && ReferenceEquals(model.Store.Get(id)!.Notes, notes)
                        && model.Settings.IncludeNewMeetingsInTodoCenter == preference && AppSettings.Load().IncludeNewMeetingsInTodoCenter == preference
                        && main.ListenTodos.IsChecked == draft, "The meeting toggle was not saved independently of notes and new-meeting preferences.");
                }
                void SaveHeader(string name) => SaveElement(main.MeetingHeader, folder, name, main.Background,
                    ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX);
                var speakers = main.SpeakersButton;
                var speakersPeer = UIElementAutomationPeer.CreatePeerForElement(speakers);
                void CheckSpeakers(bool compact)
                {
                    var expected = L.F("发言人 · {0} 人", speakerNames.Length);
                    var labels = Descendants(speakers).OfType<TextBlock>().Select(text => text.Text);
                    double Right(FrameworkElement el) => el.TranslatePoint(new Point(el.ActualWidth, 0), main.MeetingHeader).X;
                    var buttonTop = speakers.TranslatePoint(new Point(), main.MeetingFacts).Y;
                    Check(speakers.IsVisible && labels.SequenceEqual([expected, "⌄"]) && speakersPeer.GetName() == expected
                        && speakers.Focusable && speakers.IsTabStop && speakers.FocusVisualStyle != null
                        && main.SpeakersCount.TextWrapping == TextWrapping.NoWrap,
                        "The speaker button must expose only the total and arrow, with a keyboard-accessible name.");
                    var titleActions = main.MeetingTitleActions;
                    Check(titleActions.Children.Cast<UIElement>().SequenceEqual(new UIElement[] { main.ResumeBtn, main.AskBtn, main.ExportBtn })
                        && Math.Abs(main.ExportBtn.TranslatePoint(new Point(), main.MeetingHeader).X - Right(main.AskBtn) - 8) < 1,
                        "Meeting title actions retained a shortcut or a gap between Ask AI and Export.");
                    Check(Math.Abs(Right(speakers) - Right(main.HeaderToolbar)) < 1 && Math.Abs(Right(speakers) - Right(main.NotesBtn)) < 1
                        && (compact || Math.Abs(Right(speakers) - Right(main.ExportBtn)) < 1)
                        && (buttonTop >= main.MeetingSummary.ActualHeight) == compact,
                        $"The speaker button lost its right aligned {(compact ? "separate row" : "metadata row")}.");
                }
                void CheckSpeakerManager(Action activate, bool capture = false)
                {
                    activate();
                    main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var manager = Application.Current.Windows.OfType<SpeakersWindow>().Single(window => window.Owner == main && window.IsVisible);
                    try
                    {
                        var names = Elements<TextBox>(manager).Select(box => box.Text).ToArray();
                        Check(manager.SessionId == id && speakerNames.All(names.Contains), "The speaker button did not open the named speakers for this meeting.");
                        if (capture) Save(manager, folder, "records-speakers-manager", keepOpen: true);
                    }
                    finally { manager.Close(); }
                }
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
                    // 翻译 and the libraries are always reachable under the list, and import sits with Todo Center.
                    Check(main.TranslateOn.IsVisible && main.VoiceLibraryButton.IsVisible && main.GlossaryButton.IsVisible
                        && main.TemplatesButton.IsVisible && main.SettingsButton.IsVisible, "A library or the translation switch is out of reach.");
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
                        if (!notes)
                        {
                            var retry = main.RecordingTranscriptButton;
                            Check(main.AudioReplayBar.IsAncestorOf(retry) && retry.IsVisible && retry.IsEnabled
                                && main.AudioSlider.ActualWidth >= 80 && main.AudioDeleteBtn.IsVisible,
                                $"Retranscribe playback layout: enabled={retry.IsEnabled}, slider={main.AudioSlider.ActualWidth:F0}.");
                        }
                        // Template and notes tools belong to the notes tab only.
                        Check(main.TemplateBox.IsVisible == notes && main.NotesBtn.IsVisible == notes, "A draft tool shows on the wrong tab.");
                        if (!notes) continue;
                        var tools = new FrameworkElement[] { main.SpeakerDisplayBox, main.TemplateBox, main.NotesBtn };
                        var toolbar = main.HeaderToolbar;
                        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), toolbar), element.RenderSize);
                        var (speaker, template, action) = (Bounds(tools[0]), Bounds(tools[1]), Bounds(tools[2]));
                        var tabs = Bounds(main.NotesTabs);
                        foreach (var picker in tools.OfType<ComboBox>())
                        {
                            var label = (string)((ComboBoxItem)picker.SelectedItem).Content;
                            var rendered = Descendants(picker).OfType<TextBlock>().Single(text => text.IsVisible && text.Text == label);
                            var labelRight = rendered.TranslatePoint(new Point(rendered.ActualWidth, 0), picker).X;
                            var fits = picker == main.TemplateBox
                                ? rendered.TextWrapping == TextWrapping.NoWrap && rendered.TextTrimming == TextTrimming.CharacterEllipsis
                                : rendered.TextWrapping == TextWrapping.Wrap;
                            Check(fits && labelRight <= picker.ActualWidth - picker.Padding.Right + 1,
                                $"The selected text in {picker.Name} was clipped at the arrow.");
                        }
                        var toolbarRange = new Rect(-1, -1, toolbar.ActualWidth + 2, toolbar.ActualHeight + 2);
                        var onTwoRows = action.Top >= Math.Max(speaker.Bottom, template.Bottom);
                        var standalone = tabs.Bottom < Math.Min(speaker.Top, template.Top);
                        var content = new TextBlock { Text = (string)main.NotesBtn.Content, FontSize = main.NotesBtn.FontSize,
                            FontFamily = main.NotesBtn.FontFamily, FontWeight = main.NotesBtn.FontWeight };
                        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        var labelWidth = content.DesiredSize.Width + main.NotesBtn.Padding.Left + main.NotesBtn.Padding.Right + 2;
                        Check(Math.Abs(tabs.Left) < 1 && Math.Abs(action.Right - toolbar.ActualWidth) < 1
                            && speaker.Width <= 184 && template.Width <= 210 && Math.Abs(action.Width - labelWidth) <= 2
                            && speaker.Right <= template.Left && (onTwoRows || template.Right <= action.Left)
                            && (standalone || tabs.Right <= speaker.Left)
                            && onTwoRows == (toolbar.ActualWidth < 550) && standalone == (toolbar.ActualWidth < 700)
                            && tools.All(tool => toolbarRange.Contains(Bounds(tool))),
                            $"The tool cluster lost right alignment, compact widths, or its narrow reflow: width {toolbar.ActualWidth:F1}; tabs {tabs}; speaker {speaker}; template {template}; action {action}; label {labelWidth:F1}.");
                        var facts = main.MeetingFacts;
                        var factElements = new FrameworkElement[] { main.MetaText, toggle, speakers };
                        var factBounds = factElements.Select(el => new Rect(el.TranslatePoint(new Point(), facts), el.RenderSize)).ToArray();
                        var factArea = new Rect(-1, -1, facts.ActualWidth + 2, facts.ActualHeight + 2);
                        var toggleText = Descendants(toggle).OfType<TextBlock>().Single();
                        Check(factElements.All(el => el.IsVisible) && factBounds.All(rect => factArea.Contains(rect))
                            && !factBounds[0].IntersectsWith(factBounds[1]) && !factBounds[1].IntersectsWith(factBounds[2])
                            && Math.Abs(factBounds[0].Top + factBounds[0].Height / 2 - factBounds[1].Top - factBounds[1].Height / 2) < 1
                            && factBounds[1].Left - factBounds[0].Right is >= 0 and <= 9
                            && toggleText.Text == (string)toggle.Content && toggleText.ActualHeight <= toggleText.FontSize * 1.6
                            && main.MeetingOrganization.IsVisible && Equals(main.MeetingGroup.ToolTip, project.Name)
                            && (!main.MeetingArchive.IsVisible || main.MeetingGroup.TranslatePoint(new Point(), main.MeetingOrganization).X
                                + main.MeetingGroup.ActualWidth <= main.MeetingArchive.TranslatePoint(new Point(), main.MeetingOrganization).X),
                            $"Metadata layout at {facts.ActualWidth:F0} DIP: {string.Join("; ", factBounds.Select((r, i) => $"{factElements[i].Name}={r}/{factElements[i].IsVisible}"))}; "
                            + $"toggle text {toggleText.ActualHeight:F1}/{toggleText.FontSize}; group {main.MeetingOrganization.IsVisible}/{Equals(main.MeetingGroup.ToolTip, project.Name)}.");
                        Check(!main.RecordingTranscriptButton.IsVisible, "Retranscribe showed on the notes tab.");
                    }
                }
                var committed = 0;
                void CountTodoWrites() => committed++;
                model.Store.TodoCenterChanged += CountTodoWrites;
                try
                {
                    CheckToggle(added: false);
                    Save(main, folder, "records-todo-not-included", keepOpen: true);
                    SaveHeader("records-todo-not-included-header");
                    togglePattern.Toggle();
                    CheckToggle(added: true);
                    Check(committed == 1, $"Native UI Automation toggle committed {committed} writes; expected one.");
                    CheckSaved(added: true);
                    await CheckBadge(baseCount + 120);
                    Save(main, folder, "records-todo-included", keepOpen: true);
                    SaveHeader("records-todo-included-header");
                    SelectMeeting(other);
                    CheckToggle(added: false);
                    Check(speakers.Visibility == Visibility.Collapsed, "A meeting without speakers showed a management button.");
                    SelectMeeting(id);
                    CheckToggle(added: true);
                    var warningSeen = false;
                    using (File.Open(sessionFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var dismiss = main.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                        {
                            var warning = Application.Current.Windows.OfType<Dialog>().SingleOrDefault(w => w.Owner == main && w.IsVisible);
                            if (warning == null) return;
                            warningSeen = warning.Title == L.T("未保存待办更改")
                                && Elements<TextBlock>(warning).Any(text => text.Text == L.T("请检查会议文件是否可写，然后重试。"));
                            warning.Close();
                        }));
                        togglePattern.Toggle();
                        dismiss.Abort();
                    }
                    Check(warningSeen && committed == 1, "Switching records or the refused UI Automation write changed committed state, or the localized warning was missing.");
                    CheckToggle(added: true);
                    CheckSaved(added: true);
                    await CheckBadge(baseCount + 120);
                    Space();
                    CheckToggle(added: false);
                    CheckSaved(added: false);
                    await CheckBadge(baseCount);
                    Space();
                    Check(committed == 3, $"Expected a single commit per successful UI Automation or Space toggle; got {committed} commits for three actions.");
                    CheckSaved(added: true);
                    await CheckBadge(baseCount + 120);
                }
                finally { model.Store.TodoCenterChanged -= CountTodoWrites; }
                Check(Width() == 290, $"Default sidebar width: {Width()}.");
                Arrow(Key.Right);
                Check(Width() == 302 && AppSettings.Load().RecordsSidebarWidth == 302, $"Keyboard sidebar width: {Width()}.");
                Drag(128);
                Check(Width() == 430 && AppSettings.Load().RecordsSidebarWidth == 430, $"Dragged sidebar width: {Width()}.");
                Drag(-50, canceled: true);
                Check(Width() == 430 && AppSettings.Load().RecordsSidebarWidth == 430, "Canceled resize lost the chosen width.");
                main.ListenProjectBox.SelectedValue = project.Id;
                Check(Equals(main.ListenProjectBox.ToolTip, $"{L.T("本次会议的项目")}\n{project.Name}")
                    && ReferenceEquals(main.ListenProjectBox.SelectionBoxItemTemplate, main.FindResource("ListenProjectText")),
                    "Project picker did not expose the full selection or apply the display template.");
                ReadingScale.Interface.Factor = zoom;
                main.Width = main.MinWidth;
                main.UpdateLayout();
                Check(Width() < 430 && main.ZoomContent.ColumnDefinitions[2].ActualWidth >= 419.9, $"Narrow window did not reserve detail room: {Width()}.");
                Arrow(Key.Right);
                Check(AppSettings.Load().RecordsSidebarWidth == 430, "Clamped sidebar width was written to disk.");
                Check(main.TodoBadgeText.Text == "99+" && main.TodoButton.IsVisible, "The synthetic pending count did not reach the sidebar.");
                var count = TodoCenter.CountIncludedPending(model.Store);
                Check(AutomationProperties.GetName(main.TodoButton).Contains(L.F("{0} 项待完成", count)), "The accessible pending count was lost.");
                Save(main, folder, "records-layout-narrow", keepOpen: true);
                SaveHeader("records-layout-narrow-header");
                CheckTools();
                CheckSpeakers(compact: true);
                SaveHeader("records-speakers-narrow-header");
                CheckSpeakerManager(() =>
                {
                    foreach (var keyEvent in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(speakers), 0, Key.Space)
                        { RoutedEvent = keyEvent };
                        speakers.RaiseEvent(args);
                        Check(args.Handled, $"Speaker button did not handle Space on {keyEvent.Name}.");
                    }
                });
                var picker = main.TemplateBox;
                var normalBody = main.NotesScroll.ViewportHeight;
                var templateName = string.Concat(Enumerable.Repeat(english ? "Payment rollout readiness and incident follow-up · " : "支付上线准备、合作方联调与故障应急复核 · ", 40))[..503];
                var longTemplate = new NoteTemplate { Id = "snapshot-records-long-template", Name = templateName };
                var originalTemplateId = model.Store.Get(id)!.TemplateId;
                model.MyTemplates.Add(longTemplate);
                try
                {
                    model.Store.SetTemplate(id, longTemplate.Id);
                    SelectMeeting(id);
                    CheckTools();
                    var field = Descendants(picker).OfType<TextBlock>().Single(text => text.Text == templateName);
                    var pickerPeer = UIElementAutomationPeer.CreatePeerForElement(picker);
                    var tip = (ToolTip)picker.ToolTip;
                    tip.PlacementTarget = picker;
                    Check(pickerPeer.GetName() == L.T("模板") + " · " + templateName
                        && ((TextBlock)((StackPanel)tip.Content).Children[0]).Text == templateName
                        && ToolTipService.GetShowsToolTipOnKeyboardFocus(picker) == true,
                        "The full template name is not available through UI Automation and the keyboard tooltip.");
                    var body = main.NotesScroll.ViewportHeight;
                    Check(field.ActualHeight < field.FontSize * 1.6 && body >= 120 && body >= normalBody - 1,
                        $"A {templateName.Length}-character selected template left only {body:F0} of {normalBody:F0} DIP for the notes.");
                    Save(main, folder, "records-long-template-narrow", keepOpen: true);
                    SaveHeader("records-long-template-narrow-header");
                    picker.IsDropDownOpen = true;
                    main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var selectedItem = (ComboBoxItem)picker.SelectedItem;
                    selectedItem.BringIntoView();
                    main.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var popup = (Popup)picker.Template.FindName("PART_Popup", picker);
                    var expanded = Descendants(selectedItem).OfType<TextBlock>().Single(text => text.Text == templateName);
                    Check(expanded.TextWrapping == TextWrapping.Wrap && expanded.TextTrimming == TextTrimming.None
                        && expanded.ActualHeight > expanded.FontSize * 3 && popup.IsOpen, "The popup lost the complete, wrapped template name.");
                    var factor = ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX;
                    SaveElement((FrameworkElement)popup.Child, folder, "records-long-template-dropdown", main.Background, factor);
                    templateLayout = $"\nTemplate: {templateName.Length} characters at {main.HeaderToolbar.ActualWidth:F0} DIP; closed field {picker.ActualHeight:F0} DIP, notes viewport {body:F0} DIP (normal template {normalBody:F0} DIP), full name in UIA, keyboard tooltip and wrapped popup.";
                }
                finally
                {
                    picker.IsDropDownOpen = false;
                    model.Store.SetTemplate(id, originalTemplateId);
                    model.MyTemplates.Remove(longTemplate);
                    SelectMeeting(id);
                }
                var allScope = Elements<RadioButton>(main).Single(tab => tab.GroupName == "archiveScope" && Equals(tab.Tag, "1"));
                allScope.IsChecked = true;
                model.Store.SetArchived(id, true);
                await CheckBadge(baseCount);
                Check(main.MeetingArchive.IsVisible && main.MeetingArchive.Text == L.T("已归档"), "The archive label was missing from the detail.");
                CheckToggle(added: true);
                CheckTools();
                Save(main, folder, "records-layout-narrow-archived", keepOpen: true);
                SaveHeader("records-layout-narrow-archived-header");
                model.Store.SetArchived(id, false);
                await CheckBadge(baseCount + 120);
                main.ActiveScope.IsChecked = true;
                main.ShowTab(notes: false);
                Save(main, folder, "records-layout-narrow-transcript", keepOpen: true);
                main.Width = Math.Max(main.MinWidth + 440, 1320 * Math.Max(1, zoom));
                main.UpdateLayout();
                CheckTools();
                CheckSpeakers(compact: false);
                Save(main, folder, "records-layout-wide", keepOpen: true);
                SaveHeader("records-speakers-wide-header");
                CheckSpeakerManager(((IInvokeProvider)speakersPeer.GetPattern(PatternInterface.Invoke)!).Invoke, capture: true);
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
                var savedZoom = AppSettings.Load().UiScale;
                var liveZoom = ReadingScale.Instance.Factor;
                ReadingScale.Interface.Factor = savedZoom;
                var settingsButton = Descendants(reopened).OfType<Button>().Single(button => AutomationProperties.GetName(button) == L.T("设置"));
                settingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var settings = Application.Current.Windows.OfType<SettingsWindow>().Single(window => window.IsVisible);
                try
                {
                    settings.Pages.SelectedItem = settings.GeneralPage;
                    Prepare(settings);
                    var editor = settings.InterfaceScaleEditor;
                    Check(editor.IsVisible && editor.Label == L.T("界面缩放") && Math.Abs(editor.Slider.Value / 100 - savedZoom) < 0.001,
                        "Settings › General did not expose the saved interface scale.");
                    var updatedZoom = savedZoom == 1.25 ? 1.15 : 1.25;
                    editor.Slider.Value = updatedZoom * 100;
                    // The slider commits on a dispatcher timer; wait for the saved value, not a fixed delay.
                    for (var i = 0; i < 30 && AppSettings.Load().UiScale != updatedZoom; i++) await Task.Delay(100);
                    reopened.UpdateLayout();
                    Check(AppSettings.Load().UiScale == updatedZoom && ReadingScale.Instance.Factor == liveZoom
                        && Math.Abs(((ScaleTransform)reopened.ZoomContent.LayoutTransform).ScaleX - updatedZoom) < 0.001,
                        "The settings slider failed to apply and save interface zoom independently of the live panel.");
                    Save(settings, folder, "records-settings-interface-scale", keepOpen: true);
                }
                finally
                {
                    settings.Close();
                    model.SetInterfaceScale(savedZoom);
                }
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
                $"PASS ({L.Language}, {zoom:P0}): real WPF IToggleProvider.Toggle() and routed Space commit once per successful change; fresh SessionStore reload; refused UI Automation write rolled back with warning and no commit; meeting switch, notes and new-meeting preference isolation; sidebar count and archive exclusion; narrow metadata and right-aligned tools; transcript-only retranscribe; sidebar and long-title deletion regression.\nScale: no Aa or extra spacing in title actions at either width; Settings › General shows the saved interface preference, applies a new zoom to the records window and persists it without changing live-panel scale.\nSpeakers: four named speakers, count and arrow only; aligned with Export and Regenerate Notes at wide width and right aligned on a separate row at minimum width; hidden for a meeting with no speakers. WPF Invoke and Space both opened the real management window with the four expected names.{templateLayout}");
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
