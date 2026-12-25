using HuiYi.Speech;
using HuiYi.Localization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace HuiYi.App;

/// Developer switch --snapshot <folder>: renders every window to PNG off screen, then quits. For
/// checking the UI without taking over the desktop (and the capture-proof panels render too).
public static partial class Snapshot
{
    public static async Task Run(AppModel model, string folder, bool demo, string? asrModelSource = null)
    {
        Directory.CreateDirectory(folder);
        if (demo && Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_GLOSSARY_CORRECTION") == "1")
        {
            await VerifyGlossaryCorrection(model, folder);
            return;
        }
        // A 0.6B-only fixture is staged at the end, so the normal missing-model snapshots stay intact.
        string? qwenSetupSource = null;
        if (asrModelSource != null)
        {
            var fixture = new ModelStore(asrModelSource);
            if (demo && !fixture.IsReady(AsrModel.SenseVoice) && fixture.IsReady(AsrModel.Qwen3Asr06B))
                qwenSetupSource = asrModelSource;
            else CopyAsrSnapshotModels(asrModelSource);
        }
        // With --demo, render only the glossary windows and the review flow, for a machine without the
        // audio, the local model or a desktop to drive the recording checks with.
        if (demo && Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_GLOSSARY_ONLY") == "1")
        {
            var meeting = model.Store.All.FirstOrDefault(s => s.Lines.Count > 0);
            if (meeting != null)
            {
                var notes = Sample();
                notes.Terms.Single(t => t.Name == "网关").Heard = ["网罐"];
                model.Store.SetNotes(meeting.Id, notes);
            }
            var group = model.Store.CreateGroup("支付演示", meeting?.Id);
            SaveGlossaryWindows(model, folder, meeting == null ? null : model.Store.Get(meeting.Id), group);
            if (meeting != null)
            {
                var card = new MainWindow(model) { Width = 900 };
                Prepare(card);
                VerifyGlossaryCard(model, card, meeting.Id, folder);
                VerifyGlossaryRecovery(model, card, group.Id, folder);
                VerifyKnownGlossaryEdits(model, card, folder);
                card.Close();
            }
            return;
        }
        // Show what the app looks like set up: translation on, past the first-run wizard.
        model.Settings.TranslationOn = true;
        model.Settings.OnboardingDone = true;
        // Zoom the desktop UI without affecting either of the two live overlays.
        if (double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_INTERFACE_SCALE"), out var zoom)) model.SetInterfaceScale(zoom);
        if (double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_READING_SCALE"), out var reading)) model.SetLivePanelReadingScale(reading);
        if (double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_SUBTITLE_SIZE"), out var subtitleSize)) model.Settings.SubtitleFontSize = subtitleSize;
        if (demo)
        {
            var releaseView = new MainWindow(model);
            Prepare(releaseView);
            releaseView.ShowCleanedTab();
            releaseView.UpdateLayout();
            var firstParagraph = model.Store.All.Single(s => s.Cleaned != null).Cleaned!.Paragraphs[0].Text;
            SyncCheck(releaseView.CleanedPane.IsVisible && !releaseView.NotesScroll.IsVisible && !releaseView.LinesScroll.IsVisible
                && Descendants(releaseView.CleanedHost).OfType<SelectableText>().Any(t => t.Text == firstParagraph),
                "The v0.8.0 clean transcript did not have its own visible view.");
            Save(releaseView, folder, "main-cleaned");
            Save(StickyNotesWindow.ForSnapshot(preview: false), folder, "sticky-notes-edit");
            Save(StickyNotesWindow.ForSnapshot(preview: true), folder, "sticky-notes-preview");
            VerifyConfigurableNotes(model, folder);
            await VerifySonioxFileViews(model, folder);
            await VerifyMeetingMergeUi(model, folder);
            await VerifyNotesStayWithMeeting(model, folder);
            VerifyMeetingMultiSelection(model, folder);
            VerifyVoiceRename(Path.Combine(folder, "voice-rename-acceptance"));
            VerifyVoiceHistory(Path.Combine(folder, "voice-history-acceptance"));
            VerifyMeetingVoice(Path.Combine(folder, "meeting-voice-acceptance"));
            VerifyAsrBinding(folder);
            await VerifyFfmpegConsent(folder);
        }
        var latest = model.Store.All.FirstOrDefault(s => s.Lines.Count > 0);
        if (latest != null && latest.Notes == null) model.Store.SetNotes(latest.Id, Sample());
        // The glossary at work: a line it corrected (underlined), and a term the AI found misheard.
        if (latest != null)
            model.Store.Mutate(latest.Id, s =>
            {
                if (s.Lines.FirstOrDefault(l => l.Src.Contains("压测")) is { } line) line.Fixes = [new LineFix { From = "鸭测", To = "压测" }];
                if (s.Notes is { } n)
                {
                    n.Terms.RemoveAll(t => t.Name == "压测");
                    n.Terms.Insert(0, new NoteTerm { Name = "压测", Note = "压力测试", Heard = ["鸭测"] });
                }
            });

        var glossaryProject = demo && latest != null ? model.Store.CreateGroup("支付演示", latest.Id) : null;
        Save(new SetupWindow(model, preview: true), folder, "setup");
        if (demo)
        {
            var remoteSetup = new SetupWindow(model, preview: true);
            remoteSetup.PreviewAsrProvider(RemoteAsrPresets.DeepSeek);
            Save(remoteSetup, folder, "setup-remote-asr");
        }
        Save(Dialog.EndMeeting(), folder, "dialog-end-meeting");
        if (demo) VerifyDeskInteractions(model, folder);
        if (demo) await VerifyRecordsLayout(model, folder);
        Save(VoiceRenameWindow.MergeConfirmationForSnapshot(), folder, "voice-merge-confirmation");
        if (demo)
        {
            var example = new Session
            {
                VoiceNames = new() { ["1"] = "Daniel" },
                Lines = Enumerable.Range(0, 18).Select(i => new TranscriptLine
                {
                    Voice = i < 12 ? 1 : i < 16 ? 2 : i == 16 ? 3 : 4,
                    Src = "演示句子", T = i * 10, End = i * 10 + 7,
                }).ToList(),
            };
            var speakers = SpeakerMergeWindow.Choices(example, SpeakerDisplayMode.Name);
            Save(new SpeakerMergeWindow(speakers.Single(s => s.Voice == 4), speakers.Where(s => s.Voice != 4), live: false),
                folder, "transcript-speaker-merge");
        }
        SaveMergeRecordingConfirmation(model, folder);
        var main = new MainWindow(model);
        if (demo && ReadingScale.Interface.Factor >= 1.5) main.Width = main.MinWidth;
        Save(main, folder, "main-notes", keepOpen: true);
        if (demo) SaveElement(main.ListenOptions, folder, "main-asr-picker", main.Background,
            ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX);
        SaveElement((FrameworkElement)main.NotesHost.Content, folder, "main-notes-terms", Brushes.White);
        main.ShowTab(notes: false);
        Save(main, folder, "main-lines", keepOpen: true);
        if (latest != null)
        {
            SaveExportMenu(main, folder, "export-menu");
            if (demo)
            {
                var zoomFactor = ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX;
                SaveDropDown(main.SpeakerDisplayBox, folder, "dropdown-record-speakers", zoomFactor);
                SaveDropDown(main.TemplateBox, folder, "dropdown-record-templates", zoomFactor);
                main.SpeakerDisplayBox.SelectedIndex = 3;
                Save(main, folder, "record-speakers-anonymous", keepOpen: true);
                var defaultSpeakerDisplay = model.Settings.SpeakerDisplay;
                model.Settings.SpeakerDisplay = SpeakerDisplayMode.NumberOnly;
                main.SpeakerDisplayBox.SelectedIndex = 0;
                Save(main, folder, "record-speakers-default-anonymous", keepOpen: true);
                SaveDropDown(main.SpeakerDisplayBox, folder, "dropdown-record-speakers-default-anonymous", zoomFactor);
                model.Settings.SpeakerDisplay = defaultSpeakerDisplay;

                SyncCheck(!main.AudioReplayBar.IsVisible && !main.RecordingTranscriptButton.IsVisible && main.AudioFileMissing.IsVisible,
                    "The meeting without audio did not show just the missing recording note.");
                Save(main, folder, "record-audio-missing", keepOpen: true);

                // Use an actual local WAV in the generated meeting, never a user's recording.
                var file = Path.Combine(model.Store.SessionFolder(latest.Id), "audio.wav");
                using (var wav = new HuiYi.Audio.Pcm16WavWriter(file)) wav.Write(new float[16000]);
                SaveExportMenu(main, folder, "export-menu-recording");
                await VerifyRecordingExport(model, main, latest.Id, file, folder);
                // Opening a playback view can hold the WAV; render it after the export checks move the file.
                var recorded = new MainWindow(model) { Width = main.Width };
                recorded.ShowTab(notes: false);
                SyncCheck(recorded.AudioReplayBar.Visibility == Visibility.Visible && recorded.AudioFileMissing.Visibility == Visibility.Collapsed,
                    "The meeting with audio did not show the playback bar or incorrectly showed the missing recording note.");
                Save(recorded, folder, "record-audio-available");
                if (model.IsAsrChoiceReady(model.TranscribeChoice, AsrScene.Transcribe))
                    await VerifyRecordingTranscript(model, main, latest.Id, folder);
                else
                {
                    Save(main.OpenRecordingTranscript(latest.Id, show: false)!, folder, "retranscribe-model-missing");
                    File.WriteAllText(Path.Combine(folder, "retranscribe-verification.txt"),
                        "Visual preview only: pass --asr-model-source with a deployed SenseVoice model to verify the submission and rollback paths.");
                }
                Save(Dialog.MeetingDeletion(L.F("删除「{0}」？", latest.DisplayTitle),
                    L.F("逐字稿和纪要会被删除。这场会议有 {0} 个本地录音文件，可以先另存，或连同会议一起删除。", 1), hasRecording: true),
                    folder, "dialog-delete-recording");
            }
        }
        if (demo) VerifyKnownGlossaryEdits(model, main, folder);
        SaveMultiSelection(model, main, folder);
        main.Close();
        Save(TermFixWindow.ForSnapshot("网管", 2), folder, "term-fix");
        Save(LineEditWindow.ForSnapshot("发言人 1", "14:05", "超时的问题定位到了，是网关的配置不对。", "We found the timeout: the gateway was misconfigured."), folder, "line-edit");
        if (latest != null) Save(new SpeakersWindow(model, latest.Id), folder, "speakers");
        if (demo) VerifyVoiceGuess(model, folder);
        if (latest != null) Save(new AskMeetingWindow(model, latest.Id), folder, "ask-meeting");
        if (latest != null) Save(new ScratchpadWindow(latest, _ => { }), folder, "scratchpad");
        var todos = new TodoCenterWindow(model, _ => { });
        if (ReadingScale.Interface.Factor >= 1.5) todos.Width = todos.MinWidth;
        Save(todos, folder, "todos");
        Save(new GroupNameWindow(model.Store), folder, "group-new");
        var importWindow = new MediaImportWindow(model);
        Save(importWindow, folder, "media-import");
        if (demo)
        {
            VerifyMediaImportSetup(model, folder);
            // Without a ready model the commit path cannot reserve its weights: say so instead of guessing.
            var fixture = Path.Combine(folder, "import-fixture.wav");
            if (model.IsAsrChoiceReady(model.ImportAsrChoice, AsrScene.Transcribe))
            {
                using (var wav = new HuiYi.Audio.Pcm16WavWriter(fixture)) wav.Write(new float[16000]);
                await VerifyImportCommit(model, folder, fixture);
            }
            else
                File.WriteAllText(Path.Combine(folder, "import-commit-verification.txt"),
                    "Skipped: no ready transcription model in this snapshot. Pass --asr-model-source to run the commit path.");
        }
        Save(new DeliveImportWindow(model), folder, "delive-import");
        // The AI page needs a service to show (snapshots work on a copy of the settings too).
        if (model.Settings.Providers.Count == 0)
        {
            model.Settings.Providers.Add(ProviderPreset.Find("ucloud").Create());
            model.Settings.Providers.Add(ProviderPreset.Find("deepseek").Create());
        }
        var settings = new SettingsWindow(model);
        var settingsWidth = settings.Width;
        if (demo) settings.Width = settings.MinWidth;
        Save(settings, folder, "settings", keepOpen: true);
        foreach (var (name, settingsPage) in new[] { ("meeting", settings.MeetingPage), ("asr", settings.AsrPage), ("subtitles", settings.SubtitlePage) })
        {
            settings.Pages.SelectedItem = settingsPage;
            Save(settings, folder, "settings-page-" + name, keepOpen: true);
        }
        settings.Pages.SelectedItem = settings.AsrPage;
        var settingsZoom = ((ScaleTransform)settings.Pages.LayoutTransform).ScaleX;
        settings.AsrScenesHost.BringIntoView();
        settings.UpdateLayout();
        Save(settings, folder, "settings-asr-scenes", keepOpen: true);
        if (demo)
        {
            VerifyUnavailableAsrChoices(model, settings, folder);
            var oldChoice = model.Settings.AsrRealtimeChoice;
            if (model.TrySaveAsrProvider(new(AsrBackends.Soniox, "en", SonioxRecognizer.DefaultModel), "isolated-snapshot-soniox"))
            {
                model.Settings.AsrRealtimeChoice = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
                var soniox = new SettingsWindow(model) { Width = settings.Width };
                Save(soniox, folder, "settings-soniox-continuous", keepOpen: true);
                soniox.AsrScenesHost.BringIntoView();
                Save(soniox, folder, "settings-soniox-continuous");
                model.Settings.AsrRealtimeChoice = oldChoice;
            }
        }
        settings.PreviewAsrProvider(AsrBackends.Soniox);
        Save(settings, folder, "settings-soniox", keepOpen: true);
        settings.Width = settingsWidth;
        settings.PreviewAsrProvider(RemoteAsrPresets.OpenAi);
        Save(settings, folder, "settings-openai-asr", keepOpen: true);
        settings.PreviewAsrProvider(AsrBackends.QwenAligner);
        Save(settings, folder, "settings-qwen-aligner-asr", keepOpen: true);
        settings.PreviewAsrProvider(null);
        settings.Pages.SelectedItem = settings.DataPage;
        Save(settings, folder, "settings-sync", keepOpen: true);
        settings.Pages.SelectedItem = settings.GeneralPage;
        Save(settings, folder, "settings-general", keepOpen: true);
        if (demo && ReadingScale.Interface.Factor == AppSettings.MaximumReadingScale)
        {
            settings.InterfaceScaleEditor.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Save(settings, folder, "settings-general-reset-zoom", keepOpen: true);
            model.SetInterfaceScale(AppSettings.MaximumReadingScale);
        }
        settings.Pages.SelectedItem = settings.AiPage;
        Save(settings, folder, "settings-ai", keepOpen: true);
        SaveDropDown(settings.PresetBox, folder, "dropdown-platforms");
        SaveDropDown(settings.ModelBox, folder, "dropdown-models");
        if (demo)
        {
            settings.Pages.SelectedItem = settings.SubtitlePage;
            settings.UpdateLayout();
            var translationBox = settings.MachineBox;
            ((FrameworkElement)((FrameworkElement)translationBox.Parent).Parent).BringIntoView();
            var picked = translationBox.Items.OfType<ComboBoxItem>().Last();
            var source = (string)picked.Tag;
            var translationProviderId = MachineTranslators.AiSourceServiceId(source)!;
            translationBox.SelectedItem = picked;
            Save(settings, folder, "settings-translation-ai", keepOpen: true);
            SaveDropDown(translationBox, folder, "dropdown-translation-ai", settingsZoom);
            SyncCheck(model.Settings.SelectedTranslationProvider()?.Id == translationProviderId && AppSettings.Load().MachineTranslator == source,
                "Selecting an AI translation source did not apply and persist the service");
            settings.Pages.SelectedItem = settings.AiPage;
            settings.ActiveBox.SelectedItem = settings.ActiveBox.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, translationProviderId));
            DriveModal<Dialog>(settings.DeleteBtn, dialog => Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T("删除")))));
            settings.Pages.SelectedItem = settings.SubtitlePage;
            SyncCheck(model.Settings.MachineTranslator == MachineTranslators.Auto && AppSettings.Load().MachineTranslator == MachineTranslators.Auto
                && Equals((translationBox.SelectedItem as ComboBoxItem)?.Tag, MachineTranslators.Auto) && settings.MachineFallbackHint.Visibility == Visibility.Visible,
                "Deleting the selected service did not reset the translation source or show feedback");
            settings.MachineFallbackHint.BringIntoView();
            Save(settings, folder, "settings-translation-fallback", keepOpen: true);
        settings.Capturable.BringIntoView();
        settings.UpdateLayout();
        Save(settings, folder, "settings-display", keepOpen: true);
            settings.Pages.SelectedItem = settings.MeetingPage;
            settings.UpdateLayout();
            settings.SpeakerDisplayBox.BringIntoView();
            var speakerDisplay = settings.SpeakerDisplayBox.SelectedIndex;
            settings.SpeakerDisplayBox.SelectedIndex = 2;
            Save(settings, folder, "settings-speaker-display", keepOpen: true);
            SaveDropDown(settings.SpeakerDisplayBox, folder, "dropdown-settings-speakers", settingsZoom);
            settings.SpeakerDisplayBox.SelectedIndex = speakerDisplay;
        }
        settings.Pages.SelectedItem = settings.SubtitlePage;
        settings.UpdateLayout();
        settings.CloneVoiceOn.BringIntoView();
        Save(settings, folder, "settings-speak", keepOpen: true);
        settings.CloneVoiceOn.IsChecked = true;
        settings.UpdateLayout();
        settings.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (settings.CloneVoicePanel.Parent is FrameworkElement { Parent: FrameworkElement voiceCard })
            SaveElement(voiceCard, folder, "settings-speak-clone", Theme.Ground);
        settings.CloneVoiceOn.IsChecked = false;
        settings.Close();
        var setup = new SetupWindow(model, preview: true);
        setup.ShowStep(3);
        Save(setup, folder, "setup-speak");

        // The template center: a built-in template, then one of the user's being edited.
        var templates = new TemplateWindow(model, "weekly");
        if (ReadingScale.Interface.Factor >= 1.5) templates.Width = templates.MinWidth;
        Save(templates, folder, "templates", keepOpen: true);
        templates.CopyForSnapshot();
        Save(templates, folder, "templates-mine");

        // The glossary, with the demo meeting's words (a temp copy of the settings folder).
        SaveGlossaryWindows(model, folder, latest, glossaryProject);

        // Notes in a work template, with owners, deadlines and risks.
        // The open meeting's own notes when they use sections (the --demo one does), else a sample.
        var weekly = latest?.Notes is { Sections.Count: > 0 } own ? own
            : NotesPrompt.Parse(WeeklySample, [0, 65, 300, 420, 610, 900], 0, NoteTemplates.Find("weekly", []))!;
        var notesStart = latest?.Notes is { Sections.Count: > 0 } ? latest.StartedAt.ToLocalTime() : DateTime.Today.AddHours(14);
        // Laid out on its own, not in a window: a window can't be taller than the screen.
        var sheet = new System.Windows.Controls.Border
        {
            Width = 760, Padding = new Thickness(24), Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF6, 0xFA)),
            Child = NotesRenderer.Build(weekly, notesStart, DesktopType.Body, cards: true),
        };
        sheet.Measure(new Size(760, double.PositiveInfinity));
        sheet.Arrange(new Rect(sheet.DesiredSize));
        sheet.UpdateLayout();
        SaveElement(sheet, folder, "notes-weekly", sheet.Background);
        // The same notes as the live panel draws them (dark, narrow): owners and deadlines under each to-do.
        var night = new System.Windows.Controls.Border
        {
            Width = 380, Padding = new Thickness(14), Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1E, 0x2B)),
            Child = NotesRenderer.Build(weekly, notesStart),
        };
        night.Measure(new Size(380, double.PositiveInfinity));
        night.Arrange(new Rect(night.DesiredSize));
        night.UpdateLayout();
        SaveElement(night, folder, "panel-notes-full", night.Background);

        var panel = new NotesWindow(model);
        if (latest != null)
        {
            panel.Preview(latest.Id, notesTab: false);
            Save(panel, folder, "panel-lines", keepOpen: true);
            panel.Preview(latest.Id, notesTab: true);
            Save(panel, folder, "panel-notes", keepOpen: true);
            // The microphone closed from the panel: a red crossed-out mic.
            model.SetMic(false);
            Save(panel, folder, "panel-mic-off", keepOpen: true);
            model.SetMic(true);
            // Ended, hidden from captures: the longest header (已结束 · 正在整理纪要, 对方看不到, 开始新会议).
            panel.OnStopped();
            panel.PreviewShared();
            Save(panel, folder, "panel-ended-shared", keepOpen: true);
            panel.Width = panel.MinWidth;
            panel.PreviewShared();
            Save(panel, folder, "panel-ended-shared-narrow");
        }
        Save(SpeakerNameWindow.ForSnapshot(2, "Daniel"), folder, "speaker-name");
        // The tray menu's look: its items in a window (a real context menu needs the tray to open).
        var items = new System.Windows.Controls.StackPanel();
        foreach (var (text, on, enabled) in new[] { ("开始新会议", false, true), ("打开实时面板", false, true), ("翻译字幕", true, true), ("-", false, true),
                     ("会议记录", false, true), ("纪要模板", false, true), ("设置", false, true), ("-", false, true), ("退出会译", false, true) })
            items.Children.Add(text == "-" ? new System.Windows.Controls.Separator()
                : new System.Windows.Controls.MenuItem { Header = text, IsChecked = on, IsEnabled = enabled });
        var menuHost = new Window
        {
            SizeToContent = SizeToContent.WidthAndHeight, Background = Theme.PopupBg,
            Content = new System.Windows.Controls.Border { Padding = new Thickness(4), Width = 160, Child = items },
        };
        Save(menuHost, folder, "tray-menu");
        var ready = new NotesWindow(model);
        ready.ShowStandby(lastMeetingId: null, offscreen: true);
        Save(ready, folder, "panel-ready");
        Save(UpdateWindow.ForSnapshot(model, App.Updates, "0.1.5",
            ["单击托盘图标打开实时面板，选好分组和模型后可一键开始新会议", "在实时面板里点发言人的名字就能改名，纪要跟着变",
             "新的删除按钮和确认弹窗", "发现新版本时先问你，点「立即更新」才下载"]), folder, "update");
        Save(Dialog.MeetingDeletion(L.F("删除「{0}」？", "11月4日 支付项目周会"),
            L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), hasRecording: false), folder, "dialog-delete");

        var subs = new SubtitleWindow(model);
        subs.Width = 900;
        Prepare(subs);
        // Snapshots work on a copy of the settings: show the translation whatever the user chose.
        model.Settings.TranslationOn = true;
        subs.Show(new MeetingController.Subtitle("超时的问题定位到了，是网关的配置不对。",
            "We found the timeout: the gateway was misconfigured.", false));
        Save(subs, folder, "subtitle", keepOpen: true);
        model.SetMic(false);
        Save(subs, folder, "subtitle-mic-off", keepOpen: true);
        model.SetMic(true);
        // A long stream, as in a monologue: each box keeps its two lines and shows the end.
        subs.Show(new MeetingController.Subtitle(
            "那篇文章对我启发特别大。这一切之所以能够发生，就是因为我不知道为什么我在。去年到今年，我个人完成了某种神奇的改变。我不知道为什么发生了什么，可能就是一个时间到这一步了。对，量变完成了质变了。我从一个",
            "That article was incredibly inspiring to me. It can happen precisely because I don't know why I'm here. From last year to this year, I personally underwent some kind of magical change.",
            true));
        Save(subs, folder, "subtitle-long");
        if (qwenSetupSource != null) VerifySetupAfterQwenDownload(model, folder, qwenSetupSource);
        await Task.Delay(100);
    }

    private static void SaveDropDown(System.Windows.Controls.ComboBox box, string folder, string name, double zoom = 1)
    {
        // The live ComboBox opens its own WPF popup; that surface is not part of the window image.
        box.IsDropDownOpen = true;
        box.UpdateLayout();
        box.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (box.Template.FindName("PART_Popup", box) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement list })
            SaveElement(list, folder, name, (Brush)Application.Current.FindResource("Ground"), zoom);
        box.IsDropDownOpen = false;
    }

    private static void SaveExportMenu(MainWindow main, string folder, string name)
    {
        // Render the real menu and its template without moving keyboard focus to a screen popup.
        var menu = main.BuildExportMenu();
        var zoom = ((ScaleTransform)menu.LayoutTransform).ScaleX;
        menu.LayoutTransform = Transform.Identity;
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        SaveElement(menu, folder, name, main.Background, zoom);
    }

    private static async Task VerifyRecordingExport(AppModel model, MainWindow main, string id, string source, string folder)
    {
        var button = main.ExportBtn;
        var menu = button.ContextMenu;
        var openArgs = typeof(ContextMenuEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(object), typeof(bool)], null)!;
        MenuItem? Entry(string key) => menu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, L.T(key)));
        const string saveLabel = "另存录音…";
        const string missing = "本地录音已不存在。";
        static void Check(bool condition, string failure)
        {
            if (!condition) throw new InvalidOperationException(failure);
        }
        void Prepare(bool left)
        {
            if (left)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                Check(menu.IsOpen, "Left click did not open Export.");
                menu.IsOpen = false;
            }
            else
            {
                // Raise the actual opening event without a global mouse click or a system popup.
                var args = (ContextMenuEventArgs)openArgs.Invoke([button, true]);
                button.RaiseEvent(args);
                Check(!args.Handled, "Right-click menu opening was suppressed.");
            }
        }

        var bytes = File.ReadAllBytes(source);
        var recording = AudioArchive.Identify(model.Store.SessionFolder(id))!;
        var saved = source + ".fixture";
        var destination = Path.Combine(folder, "export-verification.wav");
        var toasts = new List<string>();
        var picks = 0;
        void OnToast(string message) => toasts.Add(message);
        model.Toast += OnToast;
        try
        {
            Prepare(left: true);
            Check(Entry("打开录音文件") != null && Entry("在文件夹中显示") != null && Entry(saveLabel) != null,
                "Left opening did not show the recording group.");
            var stale = Entry(saveLabel)!;
            File.Move(source, saved);
            stale.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, stale));
            Check(toasts.SequenceEqual([L.T(missing)]), "Missing archive did not yield the recording notice.");

            Prepare(left: false);
            Check(Entry(saveLabel) == null && Entry("打开录音文件") == null, "Right opening kept stale recording actions.");
            File.Move(saved, source);
            Prepare(left: false);
            Check(Entry(saveLabel) != null, "Right opening missed a newly available recording.");
            File.Move(source, saved);
            Prepare(left: true);
            Check(Entry(saveLabel) == null, "Left opening kept stale recording actions.");
            File.Move(saved, source);

            await main.SaveRecording(id, recording, picker =>
            {
                picks++;
                Check(picker.OverwritePrompt && picker.AddExtension && picker.DefaultExt == "wav"
                    && Path.GetExtension(picker.FileName) == ".wav", "The native picker did not preserve the archive type or confirm overwrite.");
                picker.FileName = destination;
                return false;
            });
            Check(picks == 1 && !File.Exists(destination) && File.ReadAllBytes(source).SequenceEqual(bytes)
                && toasts.Count == 1, "Cancelling the chooser changed files or showed a failure.");

            await main.SaveRecording(id, recording, picker =>
            {
                picker.FileName = destination;
                File.Move(source, saved);
                return true;
            });
            Check(toasts.SequenceEqual([L.T(missing), L.T(missing)]) && !File.Exists(destination),
                "Removing the archive during selection did not stop export.");
            File.Move(saved, source);
            await main.SaveRecording(id, recording, picker => { picker.FileName = destination; return true; });
            Check(File.ReadAllBytes(destination).SequenceEqual(bytes) && File.ReadAllBytes(source).SequenceEqual(bytes),
                "Ordinary export did not preserve the WAV bytes.");
            File.WriteAllText(Path.Combine(folder, "recording-export-verification.txt"),
                "PASS: alternating left/right opening refreshed recording actions; missing before and during save, cancelled chooser, and WAV byte-for-byte copy passed. Native dialog not displayed.");
        }
        finally
        {
            if (File.Exists(saved)) File.Move(saved, source);
            File.Delete(destination);
            model.Toast -= OnToast;
        }
    }

    private static void VerifyLibraryCandidates(AppModel model, string folder)
    {
        var window = new GlossaryCandidatesWindow(model);
        Save(window, folder, "glossary-candidates", keepOpen: true);
        var picks = window.BatchRows.Where(row => !row.Done && row.Pick.IsEnabled).ToList();
        SyncCheck(picks.Count > 0, "The demo notes did not offer glossary candidates.");
        foreach (var row in picks) row.Pick.IsChecked = true;
        Click(Elements<Button>(window).Single(b => Equals(b.Content, L.T("忽略所选"))));
        var empty = Elements<TextBlock>(window).Single(t => t.Text == L.T("没有新的候选词"));
        SyncCheck(empty.Visibility == Visibility.Visible && window.BatchRows.Count == 0 &&
            !Elements<Button>(window).Single(b => Equals(b.Content, L.F("加入所选（{0}）", 0))).IsEnabled,
            "Ignoring the remaining candidates did not show the empty state or disable adding.");
        Save(window, folder, "glossary-candidates-empty");
    }

    private static string ImportReviewFixture(AppModel model, string? project, params NoteTerm[] terms)
    {
        var start = DateTime.UtcNow.AddDays(-2);
        return model.Store.Import(new Session
        {
            Title = "术语整理样例", StartedAt = start, EndedAt = start.AddMinutes(1),
            Lines = [new() { Id = "fixture", Src = "样例误听" }],
            Notes = new() { Summary = "离屏验收样例", Terms = [.. terms] },
        }, project);
    }

    private static List<TermReviewItem> ReviewFixture(AppModel model, string id) =>
        model.GlossaryReview.Collect([model.Store.Get(id)!], s => model.GlossaryFor(s.Id), model.Glossary,
            new HashSet<string>(), includeKnown: true);

    private static void VerifyGlossaryReview(AppModel model, string project, string folder)
    {
        var id = ImportReviewFixture(model, project,
            new() { Name = "Fixture original", Heard = ["discarded alias"] },
            new() { Name = "Fixture global" }, new() { Name = "Fixture unselected" });
        var fixture = ReviewFixture(model, id);
        var cancelled = new GlossaryCandidatesWindow(model, fixture);
        Prepare(cancelled);
        Elements<System.Windows.Controls.TextBox>(cancelled).First().Text = "Fixture cancelled";
        Elements<System.Windows.Controls.Button>(cancelled).First(b => Equals(b.Content, L.T("取消")))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (model.Glossary.TermsIn(project).Any(t => t.Text == "Fixture cancelled")) throw new InvalidOperationException("Review cancellation wrote a term.");

        var batch = new GlossaryCandidatesWindow(model, fixture);
        Prepare(batch);
        // The row with a misheard spelling starts ticked; a plain word waits for the user (a single row
        // would start ticked, which is why this batch has three).
        var first = batch.BatchRows.First(row => row.Item.Candidate.Name == "Fixture original");
        SyncCheck(first.Pick.IsChecked == true, "The row with a new misheard spelling was not offered already ticked.");
        first.Text.Text = "Fixture edited";
        first.Heard.Clear();
        var second = batch.BatchRows.First(row => row.Item.Candidate.Name == "Fixture global");
        second.Pick.IsChecked = true;
        second.Scope.SelectedValue = "";
        var before = model.Glossary.Terms.Count + model.Glossary.TermsIn(project).Count;
        Click(Elements<System.Windows.Controls.Button>(batch).First(b => Equals(b.Content, L.F("加入所选（{0}）", 2))));
        var after = model.Glossary.Terms.Count + model.Glossary.TermsIn(project).Count;
        if (batch.SavedCount != 2 || model.GlossaryReview.Linked(first.Item.Candidate.Sources[0], model.Glossary) is not { Term.Text: "Fixture edited", Term.Misheard.Count: 0 } ||
            !model.Glossary.Terms.Any(t => t.Text == "Fixture global") || model.Glossary.TermsIn(project).Any(t => t.Text == "Fixture unselected") || after != before + 2)
            throw new InvalidOperationException("Review submission did not respect edited fields, scope or selection.");
        Save(batch, folder, "glossary-review-saved");
    }

    private static void VerifyGlossaryRecovery(AppModel model, MainWindow main, string project, string folder)
    {
        Button Submit(GlossaryCandidatesWindow window) => Elements<Button>(window).Single(b => Equals(b.Content, L.F("加入所选（{0}）", 1)));
        var id = ImportReviewFixture(model, project, new NoteTerm { Name = "发布入口", Heard = ["发布入口错字"] });
        var item = ReviewFixture(model, id).Single();
        var window = new GlossaryCandidatesWindow(model, [item], meetingId: id);
        Prepare(window);
        window.BatchRows.Single().Text.Text = "发布网关";
        var block = Path.Combine(Paths.Roaming, "glossary-review.json.tmp");
        Directory.CreateDirectory(block);
        try
        {
            Click(Submit(window));
            SyncCheck(window.BatchRows.Single().SavedLink != null && window.SavedCount == 0, "Missing partial save feedback.");
        }
        finally { Directory.Delete(block); }
        var stored = model.Glossary.TermsIn(project).Single(t => t.Text == "发布网关");
        window.BatchRows.Single().Pick.IsChecked = true;
        Click(Submit(window));
        SyncCheck(model.GlossaryReview.Linked(item.Candidate.Sources.Single(), model.Glossary)?.Term.Id == stored.Id &&
            model.Glossary.TermsIn(project).Count(t => t.Text == stored.Text) == 1 && ReviewFixture(model, id).Single().Status == TermReviewStatus.Known,
            "Association retry did not persist against the saved ID.");

        model.Store.SetNotes(id, new() { Summary = "样例", Terms = [new() { Name = "发布入口", Heard = ["发布入口错字", "发布关"] }] });
        var append = new GlossaryCandidatesWindow(model, ReviewFixture(model, id), meetingId: id);
        Prepare(append);
        void Confirm(GlossaryCandidatesWindow sheet, bool accept, string? screenshot = null) => DriveModal<Dialog>(Submit(sheet), dialog =>
        {
            SyncCheck(dialog.Title == L.T("补充误听写法？"), "Scope confirmation is missing.");
            if (screenshot != null) SaveElement((FrameworkElement)dialog.Content, folder, screenshot, Brushes.White);
            Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T(accept ? "确认保存" : "取消"))));
        });
        Confirm(append, false);
        SyncCheck(model.Glossary.Original(project, stored.Id)!.Misheard.SequenceEqual(stored.Misheard), "Cancel changed the glossary.");
        Confirm(append, true);
        SyncCheck(model.Glossary.Original(project, stored.Id)!.Misheard.Contains("发布关"), "A renamed association could not be supplemented.");

        var global = new GlossaryTerm { Text = "发布平台", Note = "原说明", ExactOnly = true };
        SyncCheck(model.Glossary.SaveIn(null, global) == GlossaryWriteResult.Saved, "Could not seed the global entry.");
        var globalId = ImportReviewFixture(model, project, new NoteTerm { Name = global.Text, Heard = ["发布台台"] });
        var pendingCard = main.LearnButton(globalId, model.Store.Get(globalId)!.Notes!.Terms.Single()) as Button;
        SyncCheck(Equals(pendingCard?.Content, L.F("{0} · 补充误听…", L.T("全局词库"))), "Card showed the wrong target library.");
        var appendGlobal = new GlossaryCandidatesWindow(model, ReviewFixture(model, globalId), meetingId: globalId);
        Prepare(appendGlobal);
        Confirm(appendGlobal, true, "glossary-global-append-confirm");
        SyncCheck(model.Glossary.Original(null, global.Id) is { Note: "原说明", ExactOnly: true } saved && saved.Misheard.Contains("发布台台") &&
            model.Glossary.TermsIn(project).All(t => t.Text != global.Text), "Global append wrote the wrong library or lost fields.");

        var similarWord = new GlossaryTerm { Text = "CI/CD" };
        model.Glossary.SaveIn(null, similarWord);
        var similarId = ImportReviewFixture(model, project, new NoteTerm { Name = "CICD" });
        var compare = new GlossaryCandidatesWindow(model, ReviewFixture(model, similarId));
        Prepare(compare);
        SyncCheck(compare.BatchRows.Single().Pick.IsChecked != true, "Similar row started selected.");
        Click(Elements<Button>(compare).Single(b => Equals(b.Content, L.T("只关联"))));
        compare.Close();
        model.Store.SetNotes(similarId, new() { Summary = "样例", Terms = [new() { Name = "CICD", Heard = ["CICeeD"] }] });
        SyncCheck(ReviewFixture(model, similarId).Single().Status == TermReviewStatus.NewMisheard &&
            model.Glossary.Original(null, similarWord.Id)!.Misheard.Count == 0, "Link-only changed the library or hid a later difference.");

        var freshId = ImportReviewFixture(model, project, new NoteTerm { Name = "录制测试", Heard = ["录治测试"] });
        var concurrent = new GlossaryCandidatesWindow(model, ReviewFixture(model, freshId));
        Prepare(concurrent);
        model.Glossary.SaveIn(project, new() { Text = "录制测试", Misheard = ["录治测试"] });
        Click(Submit(concurrent));
        SyncCheck(concurrent.BatchRows.Single().Done && Elements<Button>(concurrent).Any(b => Equals(b.Content, L.T("编辑词条…"))),
            "A concurrently covered row was not rebuilt as an editable known entry.");
        Save(concurrent, folder, "glossary-review-concurrent");

        var fixId = ImportReviewFixture(model, project);
        model.Glossary.SaveIn(project, new() { Text = "样例正确", Misheard = ["样例误听"] });
        var count = model.Glossary.TermsIn(project).Count;
        var edit = new Button();
        edit.Click += (_, _) => main.FixWord(fixId, "样例误听");
        DriveModal<TermFixWindow>(edit, dialog =>
        {
            Elements<TextBox>(dialog).Single().Text = "样例正确";
            Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T("加入词库"))));
        });
        SyncCheck(model.Store.Get(fixId)!.Lines.Single().Src == "样例正确" && model.Glossary.TermsIn(project).Count == count,
            "Known transcript correction did not apply to the meeting without adding another entry.");
        var anchor = new NoteTerm { Name = "锚点服务", Heard = ["锚点服物"] };
        var anchorId = ImportReviewFixture(model, project, anchor);
        void SaveGlobally(GlossaryCandidatesWindow sheet)
        {
            var row = sheet.BatchRows.Single();
            SyncCheck(row.Scope.IsEnabled && Equals(row.Scope.SelectedValue, project), "New word must default to the meeting's project.");
            row.Scope.SelectedValue = "";
            Click(Submit(sheet));
            SyncCheck(sheet.SavedCount == 1, "New word could not be saved to the global glossary.");
        }
        DriveModal<GlossaryCandidatesWindow>((Button)main.LearnButton(anchorId, anchor)!, SaveGlobally);
        SyncCheck(ReviewFixture(model, anchorId).Single().Status == TermReviewStatus.Known &&
            model.Glossary.Terms.Single(t => t.Text == anchor.Name).Misheard.SequenceEqual(anchor.Heard), "Global save repeated the term in the same meeting.");

        var start = DateTime.UtcNow.AddDays(-2);
        var manualId = model.Store.Import(new Session { StartedAt = start, EndedAt = start.AddMinutes(1),
            Lines = [new() { Id = "manual-fixture", Src = "灯塔服物" }] }, project);
        var manual = new Button();
        manual.Click += (_, _) => main.FixWord(manualId, "灯塔服物");
        System.Windows.Threading.DispatcherOperation? manualSave = null;
        Exception? manualError = null;
        DriveModal<TermFixWindow>(manual, dialog =>
        {
            Elements<TextBox>(dialog).Single().Text = "灯塔服务";
            // FixWord opens the sheet after the first modal returns to its caller.
            manualSave = dialog.Dispatcher.InvokeAsync(() =>
            {
                var sheet = Application.Current.Windows.OfType<GlossaryCandidatesWindow>().LastOrDefault(w => w.IsVisible);
                try { SaveGlobally(sheet ?? throw new InvalidOperationException("Missing transcript review sheet.")); }
                catch (Exception e) { manualError = e; }
                finally { if (sheet?.IsVisible == true) sheet.Close(); }
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T("加入词库"))));
        });
        if (manualSave?.Status == System.Windows.Threading.DispatcherOperationStatus.Pending) manualSave.Abort();
        if (manualError != null) throw manualError;
        SyncCheck(model.Glossary.Terms.Single(t => t.Text == "灯塔服务").Misheard.Contains("灯塔服物") &&
            model.Store.Get(manualId)!.Lines.Single().Src == "灯塔服务", "Transcript correction did not save globally and apply the approved change.");
        var archived = model.Store.CreateGroup("Alpha archive fixture");
        model.Store.SetGroupArchived(archived.Id, true);
        var editor = new GlossaryWindow(model, initialProject: archived.Id);
        Prepare(editor);
        var scopeItems = editor.TermScopeBox.Items.Cast<ComboBoxItem>().ToList();
        SyncCheck(scopeItems.Select(i => (string)i.Tag).SequenceEqual(new[] { "" }.Concat(SessionGroupOrder.ByName(model.Store.Groups).Select(g => g.Id))) &&
            Equals(editor.TermScopeBox.SelectedValue, archived.Id) &&
            ((string)scopeItems.Single(i => Equals(i.Tag, archived.Id)).Content).EndsWith(L.T("已归档")),
            "Archived projects must keep their sorted position, label and selection in glossary management.");
        editor.Close();
        File.WriteAllText(Path.Combine(folder, "glossary-review-verification.txt"),
            "PASS: actual button paths for single-meeting and transcript global saves, append confirmation and cancel, global target, partial save and retry, link-only and new difference, stale row refresh, known transcript correction, and sorted archived glossary scopes.");
    }

    private static void VerifyGlossaryPromotion(AppModel model, string project, string folder)
    {
        var word = new GlossaryTerm { Text = "支付网关", Misheard = ["支付网管"] };
        if (model.Glossary.SaveIn(project, word) != GlossaryWriteResult.Saved) throw new InvalidOperationException("Could not seed project term.");
        var editor = new GlossaryWindow(model, initialProject: project, termId: word.Id);
        Prepare(editor);
        void Respond(bool confirm)
        {
            DriveModal<Dialog>(editor.PromoteBtn, dialog =>
            {
                if (dialog.Title != L.T("提升为全局词条？")) throw new InvalidOperationException("Missing promotion confirmation.");
                if (!confirm) SaveElement((FrameworkElement)dialog.Content, folder, "glossary-promote-confirm", Brushes.White);
                Click(Elements<System.Windows.Controls.Button>(dialog).Single(b => Equals(b.Content, L.T(confirm ? "确认提升" : "取消"))));
            });
        }
        Respond(false);
        if (!model.Glossary.TermsIn(project).Any(t => t.Id == word.Id) || model.Glossary.Terms.Any(t => t.Id == word.Id))
            throw new InvalidOperationException("Rejected promotion changed the glossary.");
        Respond(true);
        var promoted = model.Glossary.Terms.Single(t => t.Text == word.Text && t.Enabled);
        SyncCheck(model.Glossary.TermsIn(project).All(t => t.Id != word.Id) && promoted.Id != word.Id &&
            Equals(editor.ScopeBox.SelectedValue, project), "Promotion must move the word without leaving the original library.");
        editor.Close();
        VerifyGlossaryEditing(model, project, folder);
    }

    private static void VerifyKnownGlossaryEdits(AppModel model, MainWindow main, string folder)
    {
        var word = new GlossaryTerm { Text = "Known fixture" };
        if (model.Glossary.SaveIn(null, word) != GlossaryWriteResult.Saved) throw new InvalidOperationException("Could not seed known term.");
        var note = new NoteTerm { Name = word.Text };
        var cardId = ImportReviewFixture(model, null, note);
        var cardSource = GlossaryReview.Source(cardId, null, word.Text);
        var card = (System.Windows.Controls.Button)main.LearnButton(cardSource.Session, note)!;
        DriveModal<GlossaryWindow>(card, editor =>
        {
            editor.TextBox.Text = "Discard this rename";
            Click(editor.CancelEditBtn);
        });
        if (model.GlossaryReview.Linked(cardSource, model.Glossary) != null || !model.Glossary.Terms.Any(t => t.Text == word.Text))
            throw new InvalidOperationException("Cancel saved the candidate association or word.");
        // The glossary may persist successfully even when the review sidecar cannot be replaced.
        var reviewTemp = Path.Combine(Paths.Roaming, "glossary-review.json.tmp");
        Directory.CreateDirectory(reviewTemp);
        try
        {
            DriveModal<GlossaryWindow>(card, editor =>
            {
                editor.TextBox.Text = "Saved without association";
                Click(editor.SaveBtn);
                if (editor.SavedText.Text != L.F("已写入{0}，候选状态未保存；可重试。", L.T("全局词库")))
                    throw new InvalidOperationException("The editor hid the review write error.");
                if (model.GlossaryReview.Linked(cardSource, model.Glossary) != null ||
                    !model.Glossary.Terms.Any(t => t.Text == "Saved without association"))
                    throw new InvalidOperationException("Review failure did not leave only the successfully saved term.");
                Directory.Delete(reviewTemp);
                Click(editor.SaveBtn);
            });
        }
        finally { if (Directory.Exists(reviewTemp)) Directory.Delete(reviewTemp); }
        var linkedCard = (Button)main.LearnButton(cardId, note)!;
        DriveModal<GlossaryWindow>(linkedCard, editor =>
        {
            editor.TextBox.Text = "Card renamed";
            Click(editor.SaveBtn);
        });
        if (model.GlossaryReview.Linked(cardSource, model.Glossary) is not { Term.Text: "Card renamed" })
            throw new InvalidOperationException("The notes card lost the renamed word.");

        var sessions = new[] { ImportReviewFixture(model, null, new NoteTerm { Name = "Card renamed" }),
            ImportReviewFixture(model, null, new NoteTerm { Name = "Card renamed" }) }.Select(id => model.Store.Get(id)!).ToArray();
        var candidates = model.GlossaryReview.Collect(sessions, s => model.GlossaryFor(s.Id), model.Glossary, new HashSet<string>(), includeKnown: true);
        var review = new GlossaryCandidatesWindow(model, candidates);
        Prepare(review);
        var edit = Elements<System.Windows.Controls.Button>(review).Single(b => Equals(b.Content, L.T("编辑词条…")));
        DriveModal<GlossaryWindow>(edit, editor =>
        {
            editor.TextBox.Text = "Batch renamed";
            Click(editor.SaveBtn);
            Save(editor, folder, "glossary-review-edit-known", keepOpen: true);
        });
        if (candidates.Single().Candidate.Sources.Any(source => model.GlossaryReview.Linked(source, model.Glossary) is not { Term.Text: "Batch renamed" }) ||
            model.GlossaryReview.Linked(cardSource, model.Glossary) is not { Term.Text: "Batch renamed" } ||
            model.GlossaryReview.Collect(sessions, s => model.GlossaryFor(s.Id), model.Glossary, new HashSet<string>()).Count != 0)
            throw new InvalidOperationException("A renamed known batch entry reappeared or lost an association.");
        review.Close();
    }

    /// The glossary windows and the review flow, as the demo folder needs them: separated so a snapshot
    /// of just these can run without the recording and notes acceptance blocks, which need audio and a
    /// model on the machine.
    /// The card's own review entry: what a meeting with a pending difference offers before it is opened.
    private static void VerifyGlossaryCard(AppModel model, MainWindow main, string id, string folder)
    {
        if (model.Store.Get(id)?.Notes is not { } notes)
        {
            File.WriteAllText(Path.Combine(folder, "glossary-card-verification.txt"), "SKIP: the demo meeting has no notes to add a term to.");
            return;
        }
        var term = new NoteTerm { Name = "蓝湖", Note = "设计协作工具", Heard = ["蓝胡"] };
        if (notes.Terms.All(t => !Glossary.SameText(t.Name, term.Name))) notes.Terms.Add(term);
        var pending = main.LearnButton(id, term) as Button;
        SyncCheck(pending != null && Equals(pending.Content, L.T("编辑后加入…")),
            "A word the glossary lacks did not offer the review sheet from its card.");
        // Once the entry exists with every spelling shown, the card opens it instead of offering a duplicate.
        model.Glossary.SaveIn(null, new() { Text = term.Name, Misheard = ["蓝胡"] });
        var linked = main.LearnButton(id, term) as Button;
        var entryLabel = L.F("{0} · 编辑词条…", GlossaryScopeUi.ScopeName(model.Store, null));
        SyncCheck(linked != null && Equals(linked.Content, entryLabel),
            "A word the glossary already has did not open its entry from the card.");
        // A spelling it lacks is an append, and the label says so.
        var grown = new NoteTerm { Name = term.Name, Heard = ["蓝胡", "蓝湖河"] };
        var append = main.LearnButton(id, grown) as Button;
        SyncCheck(append != null && append.Content is string appendLabel && appendLabel.Contains("补充误听", StringComparison.Ordinal),
            "A new misheard spelling on a known word did not offer to append it.");
        File.WriteAllText(Path.Combine(folder, "glossary-card-verification.txt"),
            "PASS: card offers review for a new word, the entry for a known one, and an append for a new misheard spelling.");
    }

    private static void SaveGlossaryWindows(AppModel model, string folder, Session? latest, SessionGroup? glossaryProject)
    {
        model.Glossary.Import("Priya\t普丽雅|普利亚\t\t支付组，负责接口联调\n网关\t网管\tgateway\t支付请求的入口服务\t支付项目\n"
                              + "回归测试\t\tregression test\t\n压测\t鸭测\tload test\t压力测试\nKubernetes\t酷伯奈提斯\t\t\t支付项目\n");
        model.Glossary.SetTemplates("支付项目", ["weekly", "requirements"]);
        var glossary = new GlossaryWindow(model);
        if (ReadingScale.Interface.Factor >= 1.5) glossary.Width = glossary.MinWidth;
        glossary.TryBox.Text = "我周五前改好网管配置，跟普丽雅确认后跑一轮鸭测。";
        Save(glossary, folder, "glossary");
        Save(GroupScopeWindow.ForSnapshot("支付项目", model.Templates, model.Glossary.TemplatesOf("支付项目")), folder, "glossary-scope");
        if (glossaryProject == null || latest == null) return;
        model.Glossary.SaveIn(glossaryProject.Id, new() { Text = "项目网关", Misheard = ["网管"] });
        // One term of each kind the sheet draws: a new word, an entry missing a spelling, an alias to
        // compare, and one already there (folded).
        model.Store.Mutate(latest.Id, s =>
        {
            if (s.Notes is not { } notes) return;
            foreach (var term in new[]
                     {
                         new NoteTerm { Name = "云效", Note = "研发协作平台", Heard = ["云校"] },
                         new NoteTerm { Name = "网关", Heard = ["网罐"] },
                         new NoteTerm { Name = "普丽雅", Heard = ["普丽娅"] },
                         new NoteTerm { Name = "压测", Heard = ["鸭测"] },
                     })
                if (notes.Terms.All(t => !Glossary.SameText(t.Name, term.Name))) notes.Terms.Add(term);
        });
        var scoped = new GlossaryWindow(model, initialProject: glossaryProject.Id);
        scoped.TryBox.Text = "今天更新网管配置。";
        Save(scoped, folder, "glossary-project");
        var candidates = model.GlossaryReview.Collect([latest], s => model.GlossaryFor(s.Id), model.Glossary,
            new HashSet<string>(), includeKnown: true);
        var review = new GlossaryCandidatesWindow(model, candidates);
        // The sheet is taller than the screen: a second shot scrolls to the look-alike row, which is the
        // one part the first shot cannot show.
        Save(review, folder, "glossary-review", keepOpen: true);
        if (Elements<ScrollViewer>(review).FirstOrDefault() is { } scroller)
        {
            scroller.ScrollToEnd();
            review.UpdateLayout();
            Save(review, folder, "glossary-review-bottom");
        }
        review.Close();
        VerifyLibraryCandidates(model, folder);
        VerifyGlossaryReview(model, glossaryProject.Id, folder);
        VerifyGlossaryPromotion(model, glossaryProject.Id, folder);
    }

    private static void Click(System.Windows.Controls.Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

    private static void DriveModal<T>(System.Windows.Controls.Button entry, Action<T> drive) where T : Window
    {
        Exception? error = null;
        var action = entry.Dispatcher.InvokeAsync(() =>
        {
            var window = Application.Current.Windows.OfType<T>().Last(w => w.IsVisible);
            try { drive(window); }
            catch (Exception e) { error = e; }
            finally { if (window.IsVisible) window.Close(); }
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Click(entry);
        if (action.Status == System.Windows.Threading.DispatcherOperationStatus.Pending)
        {
            action.Abort();
            throw new InvalidOperationException($"The entry did not open {typeof(T).Name}.");
        }
        if (error != null) throw new InvalidOperationException($"Could not exercise {typeof(T).Name}.", error);
    }

    private static IEnumerable<T> Elements<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in Elements<T>(child)) yield return descendant;
    }

    private static void VerifyAsrBinding(string folder)
    {
        var settings = new AppSettings { AsrTranscribeChoice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi),
            OpenAiAsrBaseUrl = "https://FIXTURE.invalid/v1/", OpenAiAsrModel = "fixture-model" };
        var newKeyId = "fixture-new-openai";
        const string original = "synthetic-old-key", replacement = "synthetic-new-key";
        if (!AIKey.Save(OpenAiSpeechRecognizer.KeyId, original) || !AIKey.Save(newKeyId, replacement))
            throw new InvalidOperationException("Isolated DPAPI fixture setup failed");
        try
        {
            var confirmed = AppModel.CaptureMediaRecognitionRoute(settings).Cloud!;
            if (confirmed.Destination != "OpenAI 兼容 (https://fixture.invalid/v1/audio/transcriptions)"
                && !confirmed.Destination.EndsWith("(https://fixture.invalid/v1/audio/transcriptions)"))
                throw new InvalidOperationException("Legacy endpoint normalization failed");
            if (confirmed.ConfirmedKey?.Invoke() != original)
                throw new InvalidOperationException("Legacy credential not read for the unchanged route");
            var changed = confirmed with { Address = "https://fixture.invalid/v2" };
            if (AppModel.ReadBoundKey(settings, changed) != null)
                throw new InvalidOperationException("Same-host path change inherited the legacy key");
            settings.OpenAiAsrBaseUrl = changed.Address;
            settings.WindowsAsrCredentials = new() { [AsrBackends.OpenAi] = new(newKeyId, changed.CredentialDestination!) };
            if (AppModel.ReadBoundKey(settings, confirmed) != null || AppModel.ReadBoundKey(settings, changed) != replacement
                || confirmed.ConfirmedKey?.Invoke() != original)
                throw new InvalidOperationException("Changed destination mutated the confirmed request or its key");
            File.WriteAllText(Path.Combine(folder, "asr-binding-verification.txt"),
                "Isolated synthetic DPAPI: legacy route, canonical endpoint, same-host path change, and confirmed key snapshot passed.");
        }
        finally
        {
            AIKey.Remove(OpenAiSpeechRecognizer.KeyId);
            AIKey.Remove(newKeyId);
        }
    }

    private static async Task VerifyRecordingTranscript(AppModel model, MainWindow main, string id, string folder)
    {
        var language = L.Language;
        var transcribeChoice = model.Settings.AsrTranscribeChoice;
        var baseUrl = model.Settings.OpenAiAsrBaseUrl;
        var asrModel = model.Settings.OpenAiAsrModel;
        var sync = model.Settings.Sync.Enabled;
        var previous = model.Store.Snapshot(id)!;
        var group = model.Store.GroupOf(id);
        void Check(bool condition, string failure) { if (!condition) throw new InvalidOperationException(failure); }
        try
        {
            L.SetLanguage("zh-CN");
            main.ShowTab(notes: true);
            Check(!main.RecordingTranscriptButton.IsVisible, "entry shown on the notes tab");
            main.ShowTab(notes: false);
            Check(main.AudioReplayBar.IsAncestorOf(main.RecordingTranscriptButton) && main.RecordingTranscriptButton.IsVisible
                && main.RecordingTranscriptButton.IsEnabled, "entry unavailable in the transcript playback bar");
            var archived = AudioArchive.Identify(model.Store.SessionFolder(id))!;
            var missing = model.Store.Import(new Session { Id = "snapshot-no-audio", Title = "演示：没有录音", StartedAt = DateTime.UtcNow.AddHours(-2), EndedAt = DateTime.UtcNow.AddHours(-1), Lines = [new() { Id = "fixture", Src = "演示用逐字稿" }] });
            Save(main.OpenRecordingTranscript(missing, show: false)!, folder, "retranscribe-missing-zh");
            model.Store.Delete(missing);
            model.Glossary.SaveIn(group, new() { Text = "目标项目词", Misheard = ["错听词"] });
            model.Glossary.SaveIn(null, new() { Text = "全局补充词", Misheard = ["错听词"] });
            var other = model.Store.CreateGroup("并发项目演示");
            model.Glossary.SaveIn(other.Id, new() { Text = "其他项目词" });
            var local = main.OpenRecordingTranscript(id, show: false)!;
            model.Glossary.SaveIn(group, new() { Text = "开窗后新增词" });
            Save(local, folder, "retranscribe-local-zh", keepOpen: true);
            var sample = new Session { Lines = [new() { Id = "demo-retranscribed", T = 0.2, Src = "今天先确认网关配置，再跑一轮压测。" }] };
            var cancellation = local.Run(false, recognize: async (_, _, _, token, _) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return sample;
            });
            local.Cancel();
            await cancellation;
            Check(local.Change(false, () => true) == null, "a canceled run yielded an adoptable draft");
            await local.Run(false, recognize: (route, path, p, token, vocabulary) =>
            {
                Check(route.Cloud == null && path == archived.Path, "local route did not use archived recording");
                Check(vocabulary.Fix("错听词").Text == "目标项目词" && vocabulary.Hotwords.Contains("全局补充词")
                    && !vocabulary.Hotwords.Contains("其他项目词") && vocabulary.Hotwords.Contains("开窗后新增词"), "submission vocabulary was not current and scoped");
                p.Report(0.6);
                return Task.FromResult(sample);
            });
            Check(model.Store.Get(id)!.Lines[0].Id == previous.Lines[0].Id, "preview changed original");
            Check(local.Change(false, () => false) == null, "apply refusal was not respected");
            Save(local, folder, "retranscribe-preview-zh", keepOpen: true);
            Check(local.StartButton.IsVisible && local.StartButton.IsEnabled
                && Equals(local.StartButton.Content, L.T("重新转录")) && local.ModelPicker.IsEnabled,
                "a preview disabled the next recognition run or its model picker");
            var localChoice = local.ModelPicker.Choice!;
            var remoteChoice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
            model.Settings.OpenAiAsrBaseUrl = "http://127.0.0.1:19571/v1";
            model.Settings.OpenAiAsrModel = "isolated-asr";
            local.ModelPicker.Refresh(model, localChoice, AsrScene.Transcribe);
            local.ModelPicker.SelectedValue = remoteChoice;
            Check(local.ModelPicker.Choice == remoteChoice && local.ModelPicker.Choice != localChoice, "the model did not change with a draft open");
            var second = new Session { Lines = [new() { Id = "demo-retranscribed-again", T = 0.4, Src = "换模型后的第二份预览。" }] };
            await local.Run(false, confirmation: _ => true, recognize: (route, _, _, _, _) =>
            {
                Check(route.Cloud?.Model == "isolated-asr" && !local.StartButton.IsEnabled && !local.ModelPicker.IsEnabled,
                    "the repeated run ignored the new model or left its controls enabled during recognition");
                return Task.FromResult(second);
            });
            Check(model.Store.Get(id)!.Lines[0].Id == previous.Lines[0].Id, "the repeated preview changed the original");
            Save(local, folder, "retranscribe-second-preview-zh", keepOpen: true);
            Check(local.Change(false, () => true) == SessionStore.TranscriptChange.Success, "cannot apply the second preview");
            Check(model.Store.Get(id)!.Lines[0].Id == "demo-retranscribed-again" && model.Store.GroupOf(id) == group,
                "apply changed the project or kept the first draft instead of the replacement");
            var restore = main.OpenRecordingTranscript(id, show: false)!;
            Check(restore.Change(true, () => true) == SessionStore.TranscriptChange.Success, "cannot restore previous transcript");
            Check(model.Store.Get(id)!.Lines[0].Id == previous.Lines[0].Id, "restore missed original transcript");

            L.SetLanguage("en");
            model.Settings.AsrTranscribeChoice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi);
            model.Settings.OpenAiAsrBaseUrl = "http://127.0.0.1:19571/v1";
            model.Settings.OpenAiAsrModel = "isolated-asr";
            var cloud = main.OpenRecordingTranscript(id, show: false)!;
            cloud.Width = 520;
            Save(cloud, folder, "retranscribe-cloud-en-narrow", keepOpen: true);
            var requests = 0;
            await cloud.Run(false, confirmation: message =>
            {
                Check(message.Contains("127.0.0.1:19571/v1/audio/transcriptions") && message.Contains("isolated-asr") && message.Contains("vocabulary hints"), "incomplete consent");
                return false;
            }, recognize: (_, _, _, _, _) => { requests++; return Task.FromResult(sample); });
            Check(requests == 0, "cloud refusal invoked recognition");
            await cloud.Run(false, confirmation: _ =>
            {
                model.Settings.OpenAiAsrBaseUrl = "http://127.0.0.1:19572/v1";
                model.Glossary.SaveIn(group, new() { Text = "确认后新增词" });
                return true;
            }, recognize: (route, _, _, _, vocabulary) =>
            {
                Check(route.Cloud!.Destination.Contains("19571") && !vocabulary.Hotwords.Contains("确认后新增词"),
                    "destination or vocabulary changed after consent");
                return Task.FromException<Session>(new IOException("fixture failure"));
            });
            Check(model.Store.Get(id)!.Lines[0].Id == previous.Lines[0].Id, "cloud failure changed original");
            Save(cloud, folder, "retranscribe-cloud-failed-en-narrow", keepOpen: true);
            await cloud.Run(true, recognize: (route, _, _, _, _) =>
            {
                Check(route.Cloud == null, "explicit local retry used cloud");
                return Task.FromResult(sample);
            });
            model.Settings.Sync.Enabled = true;
            cloud.Refresh();
            Save(cloud, folder, "retranscribe-sync-en-narrow", keepOpen: true);
            Check(cloud.Change(false, () => true) == SessionStore.TranscriptChange.SyncEnabled, "sync did not block apply");
            cloud.Close();
            model.Settings.Sync.Enabled = false;
            var host = new Window { Width = 100, Height = 100 };
            Prepare(host);
            var owned = main.OpenRecordingTranscript(id, show: false)!;
            owned.Owner = host;
            Prepare(owned);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = false;
            var closing = owned.Run(false, confirmation: _ => true, recognize: async (_, _, progress, token, _) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { cancelled = true; progress.Report(0.9); throw; }
                return sample;
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            host.Close();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            Check(cancelled && owned.Change(false, () => true) == null, "owner close did not cancel the active request");
            File.WriteAllText(Path.Combine(folder, "retranscribe-verification.txt"), "Synthetic archive: entry, no recording, cancellation, preview with model switching and replacement, apply refusal, adopt, restore, fixed cloud destination, cloud refusal/failure, local retry and sync blocking passed.");
        }
        finally
        {
            model.Settings.Sync.Enabled = sync;
            model.Settings.AsrTranscribeChoice = transcribeChoice;
            model.Settings.OpenAiAsrBaseUrl = baseUrl;
            model.Settings.OpenAiAsrModel = asrModel;
            L.SetLanguage(language);
        }
    }

    /// The meeting list with two meetings Ctrl-selected (the batch actions' highlight).
    private static void SaveMultiSelection(AppModel model, MainWindow main, string folder)
    {
        var rows = main.SessionList.Items.OfType<SessionGroupNode>().SelectMany(g => g.Children)
            .Where(r => r.Id != model.Store.LiveId).Take(2).ToList();
        if (rows.Count == 2)
        {
            main.ApplyMeetingSelection(rows[0], System.Windows.Input.ModifierKeys.Control);
            main.ApplyMeetingSelection(rows[1], System.Windows.Input.ModifierKeys.Control);
        }
        Save(main, folder, "records-multiselect");
    }

    private static void SaveMergeRecordingConfirmation(AppModel model, string folder)
    {
        var ids = model.Store.All.Where(s => s.EndedAt != null && s.Lines.Count > 0)
            .Take(2).Select(s => s.Id).ToArray();
        if (ids.Length < 2) return;
        var preview = model.Store.ComputeMergePreview(ids);
        var sources = preview.Sources.Select(s => s with { HasLocalAudio = true }).ToArray();
        var withAudio = preview with { Sources = sources, AudioGapLimitExceeded = false };
        Save(new MergeSessionsWindow(withAudio, false), folder, "merge-confirmation-with-audio");
        sources = sources.Select((s, i) => s with { HasLocalAudio = i == 0 }).ToArray();
        Save(new MergeSessionsWindow(withAudio with { Sources = sources }, false), folder, "merge-confirmation-without-audio");
        Save(new MergeSessionsWindow(withAudio with { AudioGapLimitExceeded = true }, false), folder,
            "merge-confirmation-gap-limit");
    }

    private static void Prepare(Window w)
    {
        w.ShowActivated = false;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -30000;
        w.Top = -30000;
        if (!w.IsVisible) w.Show();
        w.UpdateLayout();
    }

    private static void Save(Window w, string folder, string name, bool keepOpen = false, bool showWindowOpacity = false)
    {
        Prepare(w);
        w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        // A transparent window shows on the desktop: give it a neutral backdrop.
        var back = w.AllowsTransparency ? new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x80)) : w.Background;
        SaveElement((FrameworkElement)w.Content, folder, name, back, opacity: showWindowOpacity ? w.Opacity : 1);
        if (!keepOpen) w.Close();
    }

    private static void SaveElement(FrameworkElement root, string folder, string name, Brush back, double zoom = 1, double opacity = 1)
    {
        var width = (int)Math.Ceiling(root.ActualWidth * zoom);
        var height = (int)Math.Ceiling(root.ActualHeight * zoom);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(back, null, new Rect(0, 0, width + 40, height + 40));
            dc.PushOpacity(opacity);
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(20, 20, width, height));
            dc.Pop();
        }
        // HUIYI_SNAPSHOT_SCALE=2: sharp captures for a 1080p film or a retina README.
        var scale = double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_SCALE"), out var s) && s > 0 ? s : 1;
        var bmp = new RenderTargetBitmap((int)Math.Ceiling((width + 40) * scale), (int)Math.Ceiling((height + 40) * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var f = File.Create(Path.Combine(folder, name + ".png"))) enc.Save(f);
    }

    private const string WeeklySample = """
        {"title": "支付项目周会", "summary": "支付网关改造按计划推进，登录模块回归通过；超时问题定位到网关配置，需在周五前修复。上线日期维持 11月10日（周一）。",
         "topics": [
           {"start": 0, "title": "本周进展", "summary": "各模块进度回顾。", "points": [{"text": "登录模块回归测试全部通过", "evidence": ["L1"]}, {"text": "支付接口联调完成 80%", "evidence": ["L2"]}]},
           {"start": 420, "title": "超时问题", "summary": "定位到网关配置。", "points": [{"text": "网关超时阈值配置过低", "evidence": ["L4"]}, {"text": "改完后需要压测一轮", "evidence": ["L5"]}]}],
         "progress": [{"text": "登录模块回归测试全部通过", "evidence": ["L1"]}, {"text": "支付接口联调完成 80%", "evidence": ["L2"]}],
         "next": [{"text": "完成支付接口联调", "evidence": ["L3"]}, {"text": "准备上线检查清单", "evidence": ["L5"]}],
         "risks": [{"text": "测试环境不稳定，可能拖慢压测", "owner": "发言人2", "evidence": ["L4"]}],
         "conclusions": [{"text": "上线日期维持 11月10日（周一）", "evidence": ["L6"]}],
         "todos": [{"text": "修改网关超时配置", "owner": "发言人2", "due": "11月6日（周五）", "evidence": ["L4"]},
                   {"text": "组织一轮压测并出报告", "owner": "你", "due": "11月9日（周日）", "evidence": ["L5"]},
                   {"text": "同步市场部发布说明", "owner": "发言人1", "evidence": ["L6"]}]}
        """;

    /// Notes for the snapshot meeting, so the notes views have something to show.
    private static MeetingNotes Sample() => new()
    {
        Title = "新版本上线计划",
        Summary = "确认登录模块已修复、支付超时问题定位到网关配置；上线时间定在下周一，发布说明需市场部共同审阅。",
        Topics =
        [
            new NoteTopic { Start = 0, Title = "测试进度", Summary = "回顾各模块的修复情况。", Points = ["登录模块已修复并完成回归", "支付模块超时问题已定位"] },
            new NoteTopic { Start = 33, Title = "上线安排", Summary = "确定时间与分工。", Points = ["周三前改完网关配置", "周四再测一轮", "下周一上线"] },
        ],
        Conclusions = [new NoteItem { Text = "上线时间定在下周一", Support = 2 }],
        Todos =
        [
            new NoteItem { Text = "联系市场部审阅发布说明", Owner = "发言人 1", Support = 1 },
            new NoteItem { Text = "整理测试报告发到群里", Owner = "发言人 2", Support = 1 },
        ],
        Terms = [new NoteTerm { Name = "网关", Note = "支付请求的入口服务" }],
        Covered = 16,
        UpdatedAt = DateTime.UtcNow,
        Final = true,
    };
}
