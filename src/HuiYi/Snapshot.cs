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
    public static async Task Run(AppModel model, string folder, bool demo)
    {
        Directory.CreateDirectory(folder);
        // Show what the app looks like set up: translation on, past the first-run wizard.
        model.Settings.TranslationOn = true;
        model.Settings.OnboardingDone = true;
        // Zoom the desktop UI without affecting either of the two live overlays.
        if (double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_INTERFACE_SCALE"), out var zoom)) model.SetInterfaceScale(zoom);
        if (double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_READING_SCALE"), out var reading)) model.SetLivePanelReadingScale(reading);
        if (double.TryParse(Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_SUBTITLE_SIZE"), out var subtitleSize)) model.Settings.SubtitleFontSize = subtitleSize;
        if (demo)
        {
            await VerifyMeetingMergeUi(model, folder);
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
        if (demo) VerifyRecordsLayout(model, folder);
        Save(VoiceRenameWindow.MergeConfirmationForSnapshot(), folder, "voice-merge-confirmation");
        SaveMergeRecordingConfirmation(model, folder);
        Save(new SetupWindow(model), folder, "setup");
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
                if (model.IsAsrChoiceReady(model.TranscribeChoice))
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
        var settingsZoom = ((ScaleTransform)settings.Pages.LayoutTransform).ScaleX;
        settings.AsrScenesHost.BringIntoView();
        settings.UpdateLayout();
        Save(settings, folder, "settings-asr-scenes", keepOpen: true);
        if (demo) VerifyUnavailableAsrChoices(model, settings, folder);
        settings.PreviewAsrProvider(AsrBackends.Soniox);
        Save(settings, folder, "settings-soniox", keepOpen: true);
        settings.Width = settingsWidth;
        settings.PreviewAsrProvider(RemoteAsrPresets.OpenAi);
        Save(settings, folder, "settings-openai-asr", keepOpen: true);
        settings.PreviewAsrProvider(null);
        settings.Pages.SelectedIndex = 4;
        Save(settings, folder, "settings-sync", keepOpen: true);
        settings.Pages.SelectedIndex = 5;
        Save(settings, folder, "settings-general", keepOpen: true);
        if (demo && ReadingScale.Interface.Factor == AppSettings.MaximumReadingScale)
        {
            settings.InterfaceScaleEditor.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Save(settings, folder, "settings-general-reset-zoom", keepOpen: true);
            model.SetInterfaceScale(AppSettings.MaximumReadingScale);
        }
        settings.Pages.SelectedIndex = 1;
        Save(settings, folder, "settings-ai", keepOpen: true);
        SaveDropDown(settings.PresetBox, folder, "dropdown-platforms");
        SaveDropDown(settings.ModelBox, folder, "dropdown-models");
        if (demo)
        {
            settings.Pages.SelectedIndex = 0;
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
            settings.Pages.SelectedIndex = 1;
            settings.ActiveBox.SelectedItem = settings.ActiveBox.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, translationProviderId));
            DriveModal<Dialog>(settings.DeleteBtn, dialog => Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T("删除")))));
            settings.Pages.SelectedIndex = 0;
            SyncCheck(model.Settings.MachineTranslator == MachineTranslators.Auto && AppSettings.Load().MachineTranslator == MachineTranslators.Auto
                && Equals((translationBox.SelectedItem as ComboBoxItem)?.Tag, MachineTranslators.Auto) && settings.MachineFallbackHint.Visibility == Visibility.Visible,
                "Deleting the selected service did not reset the translation source or show feedback");
            settings.MachineFallbackHint.BringIntoView();
            Save(settings, folder, "settings-translation-fallback", keepOpen: true);
        settings.Capturable.BringIntoView();
        settings.UpdateLayout();
        Save(settings, folder, "settings-display", keepOpen: true);
            settings.SpeakerDisplayBox.BringIntoView();
            var speakerDisplay = settings.SpeakerDisplayBox.SelectedIndex;
            settings.SpeakerDisplayBox.SelectedIndex = 2;
            Save(settings, folder, "settings-speaker-display", keepOpen: true);
            SaveDropDown(settings.SpeakerDisplayBox, folder, "dropdown-settings-speakers", settingsZoom);
            settings.SpeakerDisplayBox.SelectedIndex = speakerDisplay;
        }
        settings.Pages.SelectedIndex = 2;
        Save(settings, folder, "settings-speak", keepOpen: true);
        settings.CloneVoiceOn.IsChecked = true;
        settings.UpdateLayout();
        settings.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (settings.CloneVoicePanel.Parent is FrameworkElement { Parent: FrameworkElement voiceCard })
            SaveElement(voiceCard, folder, "settings-speak-clone", new SolidColorBrush(Color.FromRgb(0xF5, 0xF6, 0xFA)));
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
        model.Glossary.Import("Priya\t普丽雅|普利亚\t\t支付组，负责接口联调\n网关\t网管\tgateway\t支付请求的入口服务\t支付项目\n"
                              + "回归测试\t\tregression test\t\n压测\t鸭测\tload test\t压力测试\nKubernetes\t酷伯奈提斯\t\t\t支付项目\n");
        model.Glossary.SetTemplates("支付项目", ["weekly", "requirements"]);
        var glossary = new GlossaryWindow(model);
        if (ReadingScale.Interface.Factor >= 1.5) glossary.Width = glossary.MinWidth;
        glossary.TryBox.Text = "我周五前改好网管配置，跟普丽雅确认后跑一轮鸭测。";
        Save(glossary, folder, "glossary");
        Save(GroupScopeWindow.ForSnapshot("支付项目", model.Templates, model.Glossary.TemplatesOf("支付项目")), folder, "glossary-scope");
        if (glossaryProject != null && latest != null)
        {
            model.Glossary.SaveIn(glossaryProject.Id, new() { Text = "项目网关", Misheard = ["网管"] });
            var scoped = new GlossaryWindow(model, initialProject: glossaryProject.Id);
            scoped.TryBox.Text = "今天更新网管配置。";
            Save(scoped, folder, "glossary-project");
            var candidates = model.GlossaryReview.Collect([latest], s => model.GlossaryFor(s.Id), model.Glossary,
                new HashSet<string>(), includeKnown: true);
            Save(new GlossaryCandidatesWindow(model, candidates), folder, "glossary-review");
            VerifyLibraryCandidates(model, folder);
            VerifyGlossaryReview(model, glossaryProject.Id, folder);
            VerifyGlossaryPromotion(model, glossaryProject.Id, folder);
        }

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
        foreach (var (text, on, enabled) in new[] { ("开始收听", false, true), ("打开实时面板", false, false), ("翻译字幕", true, true), ("-", false, true),
                     ("会议记录", false, true), ("纪要模板", false, true), ("设置", false, true), ("-", false, true), ("退出会译", false, true) })
            items.Children.Add(text == "-" ? new System.Windows.Controls.Separator()
                : new System.Windows.Controls.MenuItem { Header = text, IsChecked = on, IsEnabled = enabled });
        var menuHost = new Window
        {
            SizeToContent = SizeToContent.WidthAndHeight, Background = Brushes.White,
            Content = new System.Windows.Controls.Border { Padding = new Thickness(4), Width = 160, Child = items },
        };
        Save(menuHost, folder, "tray-menu");
        var ready = new NotesWindow(model);
        Prepare(ready);
        ready.ShowReady();
        Save(ready, folder, "panel-ready");
        Save(UpdateWindow.ForSnapshot(model, App.Updates, "0.1.5",
            ["单击托盘图标先打开面板，点「开始会议」才开始录制", "在实时面板里点发言人的名字就能改名，纪要跟着变",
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
        await Task.Delay(100);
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

    private static void SaveRecordingActions(AppModel model, Session session, string folder)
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
        var saved = source + ".fixture";
        var destination = Path.Combine(folder, "export-verification.wav");
        var toasts = new List<string>();
        var picks = 0;
        void OnToast(string message) => toasts.Add(message);
        model.Toast += OnToast;
        try
        {
            var main = new MainWindow(model);
            var menu = new System.Windows.Controls.ContextMenu();
            main.AddRecordingExport(menu, session.Id);
            var items = new System.Windows.Controls.StackPanel();
            while (menu.Items.Count > 0)
            {
                picks++;
                Check(picker.OverwritePrompt && picker.AddExtension && picker.DefaultExt == "wav"
                    && Path.GetExtension(picker.FileName) == ".wav", "The native picker did not preserve the archive type or confirm overwrite.");
                picker.FileName = destination;
                return false;
            });
            Check(picks == 1 && !File.Exists(destination) && File.ReadAllBytes(source).SequenceEqual(bytes)
                && toasts.Count == 1, "Cancelling the chooser changed files or showed a failure.");

            await main.SaveRecording(id, source, picker =>
            {
                picker.FileName = destination;
                File.Move(source, saved);
                return true;
            });
            Check(toasts.SequenceEqual([L.T(missing), L.T(missing)]) && !File.Exists(destination),
                "Removing the archive during selection did not stop export.");
            File.Move(saved, source);
            await main.SaveRecording(id, source, picker => { picker.FileName = destination; return true; });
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
        var picks = Elements<CheckBox>(window).Where(box => box.IsEnabled).ToArray();
        SyncCheck(picks.Length > 0, "The demo notes did not offer glossary candidates.");
        foreach (var pick in picks) pick.IsChecked = true;
        Click(Elements<Button>(window).Single(b => Equals(b.Content, L.T("忽略所选"))));
        var empty = Elements<TextBlock>(window).Single(t => t.Text == L.T("没有新的候选词"));
        SyncCheck(empty.Visibility == Visibility.Visible && !Elements<CheckBox>(window).Any() &&
            !Elements<Button>(window).Single(b => Equals(b.Content, L.F("加入所选（{0}）", 0))).IsEnabled,
            "Ignoring the remaining candidates did not show the empty state or disable adding.");
        Save(window, folder, "glossary-candidates-empty");
    }

    private static void VerifyGlossaryReview(AppModel model, string project, string folder)
    {
        var fixture = new[]
        {
            new TermReviewCandidate("Fixture original", "", ["discarded alias"], project, [GlossaryReview.Source("fixture", project, "Fixture original")]),
            new TermReviewCandidate("Fixture global", "", [], project, [GlossaryReview.Source("fixture", project, "Fixture global")]),
            new TermReviewCandidate("Fixture unselected", "", [], project, [GlossaryReview.Source("fixture", project, "Fixture unselected")]),
        };
        var cancelled = new GlossaryCandidatesWindow(model, fixture);
        Prepare(cancelled);
        Elements<System.Windows.Controls.TextBox>(cancelled).First().Text = "Fixture cancelled";
        Elements<System.Windows.Controls.Button>(cancelled).First(b => Equals(b.Content, L.T("取消")))
            .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (model.Glossary.TermsIn(project).Any(t => t.Text == "Fixture cancelled")) throw new InvalidOperationException("Review cancellation wrote a term.");

        var batch = new GlossaryCandidatesWindow(model, fixture);
        Prepare(batch);
        var inputs = Elements<System.Windows.Controls.TextBox>(batch).ToArray();
        inputs[0].Text = "Fixture edited";
        inputs[1].Clear();
        var picks = Elements<System.Windows.Controls.CheckBox>(batch).ToArray();
        picks[1].IsChecked = true;
        Elements<System.Windows.Controls.ComboBox>(batch).ElementAt(1).SelectedValue = "";
        var submit = Elements<System.Windows.Controls.Button>(batch).First(b => Equals(b.Content, L.F("加入所选（{0}）", 2)));
        submit.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (batch.SavedCount != 2 || model.GlossaryReview.Linked(fixture[0].Sources[0], model.Glossary) is not { Term.Text: "Fixture edited", Term.Misheard.Count: 0 } ||
            !model.Glossary.Terms.Any(t => t.Text == "Fixture global") || model.Glossary.TermsIn(project).Any(t => t.Text == "Fixture unselected"))
            throw new InvalidOperationException("Review submission did not respect edited fields, scope or selection.");
        Save(batch, folder, "glossary-review-saved");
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
        if (model.Glossary.TermsIn(project).Any(t => t.Id == word.Id) || !model.Glossary.Terms.Any(t => t.Id == word.Id && t.Enabled))
            throw new InvalidOperationException("Confirmed promotion did not move the enabled word.");
        var other = model.Store.CreateGroup("验收项目");
        editor.TermScopeBox.SelectedValue = project;
        Save(editor, folder, "glossary-move-scope", keepOpen: true);
        SaveDropDown(editor.TermScopeBox, folder, "glossary-move-scope-options");
        DriveModal<Dialog>(editor.SaveBtn, dialog => Click(Elements<Button>(dialog).Single(b => Equals(b.Content, L.T("移动")))));
        SyncCheck(Equals(editor.ScopeBox.SelectedValue, project) && editor.TextBox.Text == word.Text
            && model.Glossary.TermsIn(project).Any(t => t.Id == word.Id) && model.Glossary.Terms.All(t => t.Id != word.Id),
            "Moving a global term did not select it in the destination project");
        editor.TermScopeBox.SelectedValue = other.Id;
        Click(editor.SaveBtn);
        SyncCheck(Equals(editor.ScopeBox.SelectedValue, other.Id) && editor.TextBox.Text == word.Text
            && model.Glossary.TermsIn(other.Id).Any(t => t.Id == word.Id) && model.Glossary.TermsIn(project).All(t => t.Id != word.Id),
            "Moving a term between projects did not select the saved term");
        Save(editor, folder, "glossary-move-saved");
    }

    private static void VerifyKnownGlossaryEdits(AppModel model, MainWindow main, string folder)
    {
        var word = new GlossaryTerm { Text = "Known fixture" };
        if (model.Glossary.SaveIn(null, word) != GlossaryWriteResult.Saved) throw new InvalidOperationException("Could not seed known term.");
        var note = new NoteTerm { Name = word.Text };
        var cardSource = GlossaryReview.Source("card-fixture", null, word.Text);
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
            });
            if (model.GlossaryReview.Linked(cardSource, model.Glossary) != null ||
                !model.Glossary.Terms.Any(t => t.Text == "Saved without association"))
                throw new InvalidOperationException("Review failure did not leave only the successfully saved term.");
        }
        finally { Directory.Delete(reviewTemp); }
        DriveModal<GlossaryWindow>(card, editor =>
        {
            editor.TextBox.Text = "Card renamed";
            Click(editor.SaveBtn);
        });
        if (model.GlossaryReview.Linked(cardSource, model.Glossary) is not { Term.Text: "Card renamed" })
            throw new InvalidOperationException("The notes card lost the renamed word.");

        var sessions = new[] { "batch fixture A", "batch fixture B" }.Select(id => new Session
        {
            Id = id, Notes = new MeetingNotes { Terms = [new() { Name = "Card renamed" }] },
        }).ToArray();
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
        if (candidates.Single().Sources.Any(source => model.GlossaryReview.Linked(source, model.Glossary) is not { Term.Text: "Batch renamed" }) ||
            model.GlossaryReview.Linked(cardSource, model.Glossary) is not { Term.Text: "Batch renamed" } ||
            model.GlossaryReview.Collect(sessions, s => model.GlossaryFor(s.Id), model.Glossary, new HashSet<string>()).Count != 0)
            throw new InvalidOperationException("A renamed known batch entry reappeared or lost an association.");
        review.Close();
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
            local.ModelPicker.Refresh(model, localChoice);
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

    private static void SaveTranslationSource(AppModel model, SettingsWindow window, string folder)
    {
        var box = window.MachineBox;
        var selected = box.Items.OfType<System.Windows.Controls.ComboBoxItem>().Last();
        var source = (string)selected.Tag;
        var provider = MachineTranslators.AiSourceServiceId(source);
        box.SelectedItem = selected;
        box.BringIntoView();
        Save(window, folder, "settings-translation-source", keepOpen: true);
        box.IsDropDownOpen = true;
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (box.Template.FindName("PART_Popup", box) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement list })
            SaveElement(list, folder, "dropdown-translation-source", Brushes.White);
        box.IsDropDownOpen = false;

        window.Pages.SelectedIndex = 1;
        window.ActiveBox.SelectedItem = window.ActiveBox.Items.OfType<System.Windows.Controls.ComboBoxItem>().Single(item => Equals(item.Tag, provider));
        window.Dispatcher.BeginInvoke(() =>
        {
            var dialog = Application.Current.Windows.OfType<Dialog>().Single(w => w.Owner == window);
            var button = LogicalChildren(dialog).OfType<System.Windows.Controls.Button>().Single(b => Equals(b.Content, HuiYi.Localization.L.T("删除")));
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent, button));
        });
        window.DeleteBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent, window.DeleteBtn));
        window.Pages.SelectedIndex = 0;
        window.MachineFallbackHint.BringIntoView();
        Save(window, folder, "settings-translation-fallback", keepOpen: true);
    }

    private static IEnumerable<DependencyObject> LogicalChildren(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in LogicalChildren(child)) yield return descendant;
        }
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
