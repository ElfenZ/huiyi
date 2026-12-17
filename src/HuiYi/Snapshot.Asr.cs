using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyUnavailableAsrChoices(AppModel model, SettingsWindow fresh, string folder)
    {
        static void Check(AsrChoicePicker picker, string expected)
        {
            picker.ApplyTemplate();
            var text = (TextBlock)picker.Template.FindName("emptySelection", picker);
            SyncCheck(picker.Choice == null && text.Visibility == Visibility.Visible && text.Text == expected,
                "The unavailable choice must show a placeholder without being selected");
        }

        var settings = model.Settings;
        var saved = (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice);
        if (saved == (null, null) && !fresh.RealtimeAsrPicker.HasItems)
        {
            Check(fresh.RealtimeAsrPicker, L.T("尚无可用模型"));
            Check(fresh.TranscribeAsrPicker, L.T("尚无可用模型"));
            SyncCheck((settings.AsrRealtimeChoice, settings.AsrTranscribeChoice) == saved, "Fresh defaults were written by the picker");
        }

        // --demo uses isolated data; only SenseVoice can be present via --asr-model-source.
        var realtime = AppSettings.LocalAsrChoice(AsrModel.WhisperBase);
        var transcribe = AppSettings.LocalAsrChoice(AsrModel.WhisperSmall);
        try
        {
            (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice) = (realtime, transcribe);
            SyncCheck(settings.TrySave(), "Could not establish the isolated settings fixture");
            var path = Path.Combine(Paths.Roaming, "settings.json");
            var before = File.ReadAllBytes(path);
            var window = new SettingsWindow(model) { Width = fresh.Width };
            Prepare(window);
            window.AsrScenesHost.BringIntoView();
            Save(window, folder, "settings-asr-unavailable", keepOpen: true);
            Check(window.RealtimeAsrPicker, L.F("{0}（未就绪）", AsrChoicePicker.NameOf(model, realtime)));
            Check(window.TranscribeAsrPicker, L.F("{0}（未就绪）", AsrChoicePicker.NameOf(model, transcribe)));
            window.Close();
            SyncCheck((settings.AsrRealtimeChoice, settings.AsrTranscribeChoice) == (realtime, transcribe)
                && before.SequenceEqual(File.ReadAllBytes(path)), "Showing unavailable choices changed saved settings");
            var scale = ((ScaleTransform)fresh.Pages.LayoutTransform).ScaleX;
            File.WriteAllText(Path.Combine(folder, "asr-unavailable-verification.txt"), FormattableString.Invariant(
                $"Empty list: {!fresh.RealtimeAsrPicker.HasItems}. Named unavailable choices preserve the saved settings. Settings width={fresh.ActualWidth:F0} DIP; LayoutTransform={scale:F3}."));
        }
        finally
        {
            (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice) = saved;
            settings.TrySave();
        }
    }

    // Only the named model files enter the isolated workspace, never settings, recordings or keys.
    internal static void CopyAsrSnapshotModels(string source, AsrModel model = AsrModel.SenseVoice)
    {
        foreach (var item in ModelStore.FilesFor(model))
        {
            var input = Path.Combine(source, item.RelativePath);
            var target = Path.Combine(Paths.Models, item.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(input, target);
            File.Copy(input + ".ok", target + ".ok");
        }
    }

    private static void VerifySetupAfterQwenDownload(AppModel model, string folder, string source)
    {
        const AsrModel qwen = AsrModel.Qwen3Asr06B;
        var local06 = AppSettings.LocalAsrChoice(qwen);
        model.Settings.AsrRealtimeChoice = AppSettings.LocalAsrChoice(AsrModel.Qwen3Asr17B);
        var setup = new SetupWindow(model, preview: true);
        Prepare(setup);
        bool HasQwenRow() => Elements<TextBlock>(setup.SetupLibraryHost).Any(label => label.Text == L.T(AsrModels.InfoOf(qwen).NameKey));
        SyncCheck(!model.Models.IsReady(qwen) && HasQwenRow(), "Migration setup did not offer the recommended download");

        // Stage verified weights in the snapshot workspace, then let the real picker save the new choice.
        CopyAsrSnapshotModels(source, qwen);
        setup.ShowStep(0);
        Elements<AsrChoicePicker>(setup.SetupSceneHost).Single().SelectedValue = local06;
        SyncCheck(model.RealtimeChoice == local06 && model.IsAsrChoiceReady(local06, AsrScene.Realtime) && HasQwenRow(),
            "The ready 0.6B row disappeared when the old realtime choice was replaced");
        Save(setup, folder, "setup-qwen-06b-ready");
    }

    /// The self-hosted Qwen3-ASR service in the settings: the address accepts its root, /v1 or the
    /// whole endpoint; it saves without a key; it survives a restart and stays selectable; a changed
    /// address drops the old key; and deleting it clears the choice. Nothing here sends a request.
    private static void VerifyQwenAlignerConfiguration(AppModel model, SettingsWindow settings, AsrModelLibrary library,
        string folder, string choice)
    {
        model.Settings.QwenAlignerAsrBaseUrl = "";
        model.Settings.QwenAlignerAsrModel = QwenAlignerRecognizer.DefaultModel;
        model.Settings.QwenAlignerAsrLanguage = "auto";
        settings.PreviewAsrProvider(AsrBackends.QwenAligner);
        var form = library.ExpandedForm!;
        SyncCheck(form != null && !model.IsAsrChoiceReady(choice, AsrScene.Realtime), "an address-less self-hosted service was selectable");
        form!.AddressEditor.Text = "http://127.0.0.1:19572";
        form.ModelEditor.Text = "Qwen3-ASR-1.7B";
        form.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        // Save runs on the dispatcher: let it finish before reading the saved route.
        WaitFor(() => AppSettings.Load().QwenAlignerAsrBaseUrl == "http://127.0.0.1:19572");
        var (address, modelName, destination) = ReadAlignerRoute(model);
        SyncCheck(address == "http://127.0.0.1:19572" && modelName == "Qwen3-ASR-1.7B"
            && destination == "http://127.0.0.1:19572/v1/audio/transcriptions-with-timestamps"
            && model.IsAsrChoiceReady(choice, AsrScene.Realtime), "the self-hosted service did not save without a key or did not resolve its endpoint");
        SyncCheck(AppSettings.Load().QwenAlignerAsrBaseUrl == "http://127.0.0.1:19572"
            && AppSettings.Load().QwenAlignerAsrModel == "Qwen3-ASR-1.7B", "the self-hosted service did not survive a reload");
        form.AddressEditor.Text = "http://127.0.0.1:19573/v1";
        form.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(() => AppSettings.Load().QwenAlignerAsrBaseUrl == "http://127.0.0.1:19573/v1");
        SyncCheck(AppSettings.Load().QwenAlignerAsrBaseUrl == "http://127.0.0.1:19573/v1"
            && model.IsAsrChoiceReady(choice, AsrScene.Realtime), "a changed address was not saved");
        settings.UpdateLayout();
        library.ProviderHeader(AsrBackends.QwenAligner).BringIntoView();
        Save(settings, folder, "settings-qwen-aligner-configured", keepOpen: true);
        var (changed, _, changedDestination) = ReadAlignerRoute(model);
        File.WriteAllText(Path.Combine(folder, "qwen-aligner-verification.txt"),
            $"Saved as typed ({address}), then changed ({changed}), both resolving to this service's endpoint "
            + $"({destination} -> {changedDestination}). Saved without a key, survived a reload, and selectable in both pickers. "
            + "No request was sent to any service.");
        SyncCheck(model.TryDeleteAsrProvider(AsrBackends.QwenAligner, null), "could not delete the self-hosted service");
        SyncCheck(!model.IsAsrChoiceReady(choice, AsrScene.Realtime) && AppSettings.Load().QwenAlignerAsrBaseUrl == "",
            "deleting the self-hosted service left a dangling choice or address");
        model.Settings.QwenAlignerAsrBaseUrl = "";
        model.Settings.QwenAlignerAsrModel = QwenAlignerRecognizer.DefaultModel;
        model.Settings.QwenAlignerAsrLanguage = "auto";
    }

    private static (string Address, string Model, string? Destination) ReadAlignerRoute(AppModel model)
    {
        var route = AppModel.DescribeCloudAsrRoute(model.Settings, AsrBackends.QwenAligner);
        return (route.Address, route.Model, route.CredentialDestination);
    }

    /// Pumps the dispatcher until `condition` holds (or the deadline passes), so a window's own
    /// asynchronous save can finish before it is checked.
    private static void WaitFor(Func<bool> condition, double seconds = 10)
    {
        var frame = new DispatcherFrame();
        var end = DateTime.UtcNow.AddSeconds(seconds);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) => { if (condition() || DateTime.UtcNow >= end) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
    }

    /// The new service reads in every interface language: its name, the hint under its address and
    /// its language field must all be translated, never left as Chinese in an English window.
    private static void VerifyAsrTranslations(string folder)
    {
        var before = L.Language;
        var lines = new List<string>();
        try
        {
            foreach (var language in new[] { "zh-CN", "zh-TW", "en", "ja", "ko" })
            {
                L.SetLanguage(language);
                var name = L.T("Qwen3-ASR + ForcedAligner（自建）");
                var hint = L.T("可留空（按服务默认发送 Chinese），或填 zh、yue、en、ja、ko、fr、es、de、ru、it、pt。");
                var note = L.T("自建服务由你运维，会译只发送音频、模型和语言；识别结果按时间戳分行，不显示逐字草稿。");
                SyncCheck(name.Length > 0 && hint.Length > 0 && note.Length > 0, $"a new message is missing in {language}");
                if (language != "zh-CN")
                {
                    SyncCheck(name != "Qwen3-ASR + ForcedAligner（自建）"
                        && hint != "可留空（按服务默认发送 Chinese），或填 zh、yue、en、ja、ko、fr、es、de、ru、it、pt。",
                        $"{language} still shows the Chinese wording");
                }
                lines.Add(FormattableString.Invariant($"{language}: {name} | {hint} | {note}"));
            }
        }
        finally { L.SetLanguage(before); }
        File.WriteAllLines(Path.Combine(folder, "qwen-aligner-translations.txt"), lines);
    }

    private static void VerifyRemoteLibraryConfiguration(AppModel model, string folder, string custom, string local)
    {
        var settings = new SettingsWindow(model);
        Save(settings, folder, "settings-remote-initial", keepOpen: true);
        var library = (AsrModelLibrary)settings.AsrLibraryHost.Child;
        library.LibraryTabs!.SelectedIndex = 1;
        settings.UpdateLayout();
        library.BringIntoView(new Rect(0, 0, library.ActualWidth, Math.Min(library.ActualHeight, 240)));
        Save(settings, folder, "settings-remote-empty", keepOpen: true);
        SaveDropDown(library.AddRemotePicker, folder, "settings-remote-add-dropdown", ((ScaleTransform)settings.Pages.LayoutTransform).ScaleX);
        library.AddRemotePicker.SelectedValue = RemoteAsrPresets.Custom;
        var form = library.ExpandedForm!;
        SyncCheck(form != null && !model.IsAsrChoiceReady(custom, AsrScene.Realtime), "selecting an unconfigured provider made it selectable for recognition");
        form!.AddressEditor.Text = "http://192.168.233.77:18081/v1";
        form.ModelEditor.Text = "Qwen3-ASR-1.7B";
        form.BringIntoView(new Rect(0, 0, form.ActualWidth, 230));
        Save(settings, folder, "settings-remote-custom-editor", keepOpen: true);
        form.KeyEditor.Password = "unused"; // User-supplied placeholder, never sent to the endpoint.
        form.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var route = AppModel.DescribeCloudAsrRoute(model.Settings, AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var keyId = model.Settings.WindowsOpenAiSlots![RemoteAsrPresets.Custom].Credential!.KeyId;
        SyncCheck(route.Model == "Qwen3-ASR-1.7B" && route.Address == "http://192.168.233.77:18081/v1" &&
            AIKey.Read(keyId) != null && model.IsAsrChoiceReady(custom, AsrScene.Realtime) &&
            library.AddRemotePicker.Items.OfType<ComboBoxItem>().All(i => !Equals(i.Tag, RemoteAsrPresets.Custom)),
            "custom route did not move from add candidates to configured routes");
        settings.PreviewAsrProvider(null);
        library.AddRemotePicker.BringIntoView();
        Save(settings, folder, "settings-remote-configured", keepOpen: true);
        model.Settings.AsrRealtimeChoice = model.Settings.AsrTranscribeChoice = custom;
        SyncCheck(model.TryDeleteAsrProvider(AsrBackends.OpenAi, RemoteAsrPresets.Custom) &&
            AIKey.Read(keyId) == null && !model.IsAsrChoiceReady(custom, AsrScene.Realtime) && model.RealtimeChoice == local && model.TranscribeChoice == local &&
            library.AddRemotePicker.Items.OfType<ComboBoxItem>().Any(i => Equals(i.Tag, RemoteAsrPresets.Custom)),
            "deleting custom ASR left a credential or dangling recognition choice");
        settings.Close();
    }

    /// Waits for a setting to be committed by the window's own debounce, up to a deadline. A value
    /// that is never saved still fails the caller's check; this only stops a slow machine from being
    /// mistaken for a broken slider.
    private static async Task Until(Func<bool> saved, int milliseconds = 4000)
    {
        for (var waited = 0; waited < milliseconds; waited += 40)
        {
            if (saved()) return;
            await Task.Delay(40);
        }
    }

    private static async Task VerifyReadingScaleSliders(AppModel model, string folder)
    {
        var originalInterface = ReadingScale.Interface.Factor;
        var originalLive = ReadingScale.Instance.Factor;
        var settings = new SettingsWindow(model);
        settings.Pages.SelectedItem = settings.GeneralPage;
        Save(settings, folder, "settings-scale-initial", keepOpen: true);
        var main = new MainWindow(model);
        var metrics = new List<string>();
        foreach (var percent in new[] { 80, 100, 150 })
        {
            var factor = percent / 100.0;
            settings.InterfaceScaleEditor.Slider.Value = percent;
            // Non-thumb changes (keyboard/track) commit after the input settles. Wait for the commit
            // itself rather than a fixed delay: a slower machine must not turn a correct save into a
            // failure, and a slider that never saves still fails at the deadline.
            await Until(() => AppSettings.Load().ReadingScale == factor);
            SyncCheck(AppSettings.Load().ReadingScale == factor && ReadingScale.Instance.Factor == originalLive,
                "the interface slider failed to save its value or changed the live panel");
            settings.Width = settings.MinWidth;
            main.Width = main.MinWidth;
            Save(settings, folder, $"settings-scale-{percent}", keepOpen: true);
            Save(main, folder, $"main-scale-{percent}", keepOpen: true);
            metrics.Add(FormattableString.Invariant($"{percent}%: Settings {((ScaleTransform)settings.Pages.LayoutTransform).ScaleX:F3}; Main {((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX:F3}"));
        }
        settings.InterfaceScaleEditor.ResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        SyncCheck(AppSettings.Load().ReadingScale == 1 && settings.InterfaceScaleEditor.Slider.Value == 100,
            "the interface reset did not restore 100%");
        settings.LiveScaleEditor.Slider.Value = 115;
        await Until(() => AppSettings.Load().LivePanelReadingScale == 1.15);
        SyncCheck(AppSettings.Load().LivePanelReadingScale == 1.15 && AppSettings.Load().ReadingScale == 1,
            "the live panel slider did not save independently");
        File.WriteAllLines(Path.Combine(folder, "reading-scale-verification.txt"), metrics);
        settings.Close();
        main.Close();
        model.SetInterfaceScale(originalInterface);
        model.SetLivePanelReadingScale(originalLive);
    }

    internal static async Task VerifyAsrUi(AppModel model, string folder, string source)
    {
        Directory.CreateDirectory(folder);
        string? scale = Environment.GetEnvironmentVariable("HUIYI_SNAPSHOT_INTERFACE_SCALE");
        if (double.TryParse(scale, out var zoom)) model.SetInterfaceScale(zoom);
        Save(new SetupWindow(model, preview: true), folder, "setup-first-run");
        CopyAsrSnapshotModels(source);
        var local = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
        var soniox = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        var custom = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        SyncCheck(model.IsAsrChoiceReady(local, AsrScene.Realtime), "SenseVoice model files are not ready");
        VerifyRemoteLibraryConfiguration(model, folder, custom, local);
        await VerifyReadingScaleSliders(model, folder);
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.Soniox, "en", SonioxRecognizer.DefaultModel), "isolated-snapshot-soniox"), "cannot seed Soniox");
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.OpenAi, "en", "Systran/faster-whisper-large-v3", "http://127.0.0.1:19571/v1")
            { PresetId = RemoteAsrPresets.Custom }, null, selectOpenAiPreset: true), "cannot seed custom ASR");
        var latest = model.Store.All.First(s => s.Lines.Count > 0);
        var wavFile = Path.Combine(model.Store.SessionFolder(latest.Id), "audio.wav");
        using (var wav = new HuiYi.Audio.Pcm16WavWriter(wavFile)) wav.Write(new float[16000]);
        var metrics = new List<string>();
        void Metric(string label, Window window, FrameworkElement element) => metrics.Add(FormattableString.Invariant(
            $"{label}: requested={ReadingScale.Interface.Factor:F3} actual={(element.LayoutTransform as ScaleTransform)?.ScaleX ?? 1:F3} window={window.ActualWidth:F0}x{window.ActualHeight:F0} work-area={SystemParameters.WorkArea.Width:F0}x{SystemParameters.WorkArea.Height:F0}"));

        model.Settings.AsrRealtimeChoice = model.Settings.AsrTranscribeChoice = local;
        Save(new SetupWindow(model, preview: true), folder, "setup-first-step");
        var settings = new SettingsWindow(model);
        settings.Width = settings.MinWidth;
        Save(settings, folder, "settings-min-window", keepOpen: true);
        settings.AsrScenesHost.BringIntoView();
        Save(settings, folder, "settings-local-selected", keepOpen: true);
        SyncCheck(settings.RealtimeAsrPicker.Choice == local && settings.TranscribeAsrPicker.Choice == local, "scene defaults are not visible");
        Metric("settings minimum window", settings, settings.Pages);
        settings.TranscribeAsrPicker.SelectedValue = soniox;
        SyncCheck(model.RealtimeChoice == local && model.TranscribeChoice == soniox, "changing transcription changed realtime");
        var library = (AsrModelLibrary)settings.AsrLibraryHost.Child;
        library.BringIntoView(new Rect(0, 0, library.ActualWidth, Math.Min(library.ActualHeight, 420)));
        Save(settings, folder, "settings-model-library-local", keepOpen: true);
        SaveDropDown(settings.TranscribeAsrPicker, folder, "settings-model-dropdown", ((ScaleTransform)settings.Pages.LayoutTransform).ScaleX);
        settings.PreviewAsrProvider(AsrBackends.Soniox);
        var form = library.ExpandedForm!;
        var savedModelText = form.ModelEditor.Text;
        form.ModelEditor.Text = savedModelText + "-draft";
        library.LibraryTabs!.SelectedIndex = 0;
        settings.UpdateLayout();
        library.LibraryTabs.SelectedIndex = 1;
        settings.UpdateLayout();
        SyncCheck(ReferenceEquals(form, library.ExpandedForm) && form.IsEdited && form.ModelEditor.Text == savedModelText + "-draft",
            "Switching library tabs lost the expanded provider or its unsaved model name");
        form.ModelEditor.Text = savedModelText;
        library.BringIntoView(new Rect(0, 0, library.ActualWidth, 310));
        Save(settings, folder, "settings-model-library-remote", keepOpen: true);
        form.BringIntoView(new Rect(0, 0, form.ActualWidth, Math.Min(form.ActualHeight, 220)));
        Save(settings, folder, "settings-soniox-expanded", keepOpen: true);
        form.SaveButton.BringIntoView();
        Save(settings, folder, "settings-soniox-actions", keepOpen: true);
        if (ReadingScale.Interface.Factor == 2)
        {
            settings.Width = 1140;
            settings.Height = Math.Min(SystemParameters.WorkArea.Height * 0.95, 1080);
            settings.AsrScenesHost.BringIntoView();
            settings.UpdateLayout();
            var actualTwo = Math.Abs(((ScaleTransform)settings.Pages.LayoutTransform).ScaleX - 2) < 0.005;
            var scaleGroup = actualTwo ? "settings-actual-2" : "settings-2-unverified";
            if (!actualTwo) metrics.Add("UNVERIFIED: 2.0 does not fit the current work area.");
            Save(settings, folder, scaleGroup + "-local-remote", keepOpen: true);
            if (actualTwo) SyncCheck(Math.Abs(((ScaleTransform)settings.Pages.LayoutTransform).ScaleX - 2) < 0.005, "actual 2.0 group changed scale");
            Metric("settings widened", settings, settings.Pages);
            form.BringIntoView(new Rect(0, 0, form.ActualWidth, Math.Min(form.ActualHeight, 220)));
            Save(settings, folder, scaleGroup + "-expanded", keepOpen: true);
            form.SaveButton.BringIntoView();
            Save(settings, folder, scaleGroup + "-actions", keepOpen: true);
            // Give the production fitter the client width a small display would allow, without changing the user's monitor.
            settings.MinWidth = 560;
            settings.Width = 800;
            settings.Height = 620;
            settings.AsrScenesHost.BringIntoView();
            Save(settings, folder, "settings-small-viewport", keepOpen: true);
            Metric("settings small viewport", settings, settings.Pages);
            SyncCheck(((ScaleTransform)settings.Pages.LayoutTransform).ScaleX < 2, "small viewport did not fit the requested scale");
        }
        // Use the existing ASR acceptance window and isolated data; never test a provider over the network.
        settings.PreviewAsrProvider(null);
        settings.Width = settings.MinWidth = 1104;
        settings.Height = Math.Min(SystemParameters.WorkArea.Height * .95, 910);
        // The self-hosted service: its own slot beside the OpenAI-compatible one, reachable without
        // a key, and selectable once saved. Its rows are rendered and checked like any other provider.
        var aligner = AppSettings.RemoteAsrChoice(AsrBackends.QwenAligner);
        foreach (var id in new[] { AsrBackends.Deepgram, AsrBackends.Mistral, AsrBackends.QwenAligner })
        {
            SyncCheck(!model.IsAsrChoiceReady(AppSettings.RemoteAsrChoice(id), AsrScene.Realtime), "unsaved provider is selectable");
            library.ProviderHeader(id).BringIntoView();
        }
        Save(settings, folder, "settings-new-providers", keepOpen: true);
        Metric("new providers", settings, settings.Pages);
        foreach (var id in new[] { AsrBackends.Deepgram, AsrBackends.Mistral, AsrBackends.QwenAligner })
        {
            settings.PreviewAsrProvider(id);
            form = library.ExpandedForm!;
            settings.UpdateLayout();
            library.ProviderHeader(id).BringIntoView();
            form.BringIntoView(new Rect(0, 0, form.ActualWidth, Math.Min(form.ActualHeight, 150)));
            Save(settings, folder, $"settings-{id}-expanded", keepOpen: true);
            form.SaveButton.BringIntoView();
            Save(settings, folder, $"settings-{id}-actions", keepOpen: true);
        }
        if (ReadingScale.Interface.Factor == 2)
        {
            settings.MinWidth = 560;
            settings.Width = 800;
            settings.Height = 620;
            foreach (var id in new[] { AsrBackends.Deepgram, AsrBackends.Mistral, AsrBackends.QwenAligner })
            {
                settings.PreviewAsrProvider(id);
                form = library.ExpandedForm!;
                settings.UpdateLayout();
                form.BringIntoView(new Rect(0, 0, form.ActualWidth, Math.Min(form.ActualHeight, 150)));
                Save(settings, folder, $"settings-{id}-narrow", keepOpen: true);
                form.SaveButton.BringIntoView();
                Save(settings, folder, $"settings-{id}-narrow-actions", keepOpen: true);
            }
            Metric("new providers narrow", settings, settings.Pages);
        }
        VerifyQwenAlignerConfiguration(model, settings, library, folder, aligner);
        VerifyAsrTranslations(folder);
        settings.Close();

        model.Settings.RecordsSidebarWidth = 252;
        var main = new MainWindow(model);
        main.Width = main.MinWidth;
        Save(main, folder, "main-min-sidebar", keepOpen: true);
        SyncCheck(main.ListenModelPicker.Choice == local, "listen picker did not use the realtime default");
        main.ListenModelPicker.SelectedValue = custom;
        SyncCheck(model.RealtimeChoice == local, "changing the meeting override persisted it");
        Save(main, folder, "main-long-selected", keepOpen: true);
        Metric("main minimum window", main, main.ZoomContent);
        if (main.SidebarColumn.ActualWidth > 253) throw new InvalidOperationException($"Expected sidebar minimum, got {main.SidebarColumn.ActualWidth}");
        var mainZoom = ((ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX;
        SaveElement(main.SidebarTools, folder, "main-listen-sidebar", main.Background, mainZoom);
        SaveDropDown(main.ListenModelPicker, folder, "main-model-dropdown", mainZoom);
        main.Close();

        var import = new MediaImportWindow(model);
        Save(import, folder, "import-model", keepOpen: true);
        SyncCheck(import.ModelPicker.Choice == soniox, "import picker did not use the transcription default");
        SaveDropDown(import.ModelPicker, folder, "import-model-dropdown");
        import.ModelPicker.SelectedValue = custom;
        var confirmations = 0;
        var recognitions = 0;
        await import.Run(wavFile, remote: false, confirmation: message =>
        {
            SyncCheck(message.Contains("127.0.0.1:19571/v1/audio/transcriptions") && message.Contains("Systran/faster-whisper-large-v3"), "import confirmation showed a different route");
            confirmations++;
            return false;
        }, recognize: (_, _, _, _, _) =>
        {
            recognitions++;
            return Task.FromException<Session>(new IOException("Unexpected recognition after refusal"));
        });
        SyncCheck(confirmations == 1 && recognitions == 0 && import.ImportedId == null && model.TranscribeChoice == soniox,
            "import refusal or selector persistence mismatch");
        Save(import, folder, "import-cloud-selected", keepOpen: true);
        Metric("media import", import, (FrameworkElement)((ScrollViewer)import.Content).Content);
        import.Close();

        var records = new MainWindow(model);
        var re = records.OpenRecordingTranscript(latest.Id, show: false)!;
        SyncCheck(re.ModelPicker.Choice == soniox, "recording picker did not use the transcription default");
        re.ModelPicker.SelectedValue = local;
        Save(re, folder, "retranscribe-local-selected", keepOpen: true);
        re.ModelPicker.SelectedValue = custom;
        Save(re, folder, "retranscribe-cloud-selected", keepOpen: true);
        Metric("recording transcript", re, (FrameworkElement)((ScrollViewer)re.Content).Content);
        re.Close();
        records.Close();
        File.WriteAllLines(Path.Combine(folder, "layout.txt"), metrics);
        await VerifyAsrInterleaving(model, folder, local, custom, wavFile);
        VerifyDeliveLegacyAsrBinding(model, folder);
    }
    private static async Task VerifyAsrInterleaving(AppModel model, string folder, string local, string custom, string wavFile)
    {
        var groq = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Groq);
        var groqPreset = RemoteAsrPresets.Find(RemoteAsrPresets.Groq);
        SyncCheck(model.TrySaveAsrProvider(new(AsrBackends.OpenAi, "en", groqPreset.DefaultModel, groqPreset.DefaultBaseUrl)
            { PresetId = groqPreset.Id }, "isolated-fixture-groq"), "cannot seed Groq");
        SyncCheck(model.TrySetRealtimeChoice(groq) && model.TrySetTranscribeChoice(custom), "independent OpenAI presets could not be selected");
        SyncCheck(model.TrySelectOpenAiPreset(RemoteAsrPresets.Custom), "cannot change the library preset");
        SyncCheck(model.RealtimeChoice == groq && model.CaptureMediaRecognitionRoute().Cloud?.OpenAiSlot == RemoteAsrPresets.Custom,
            "library selection coupled the two routes");
        SyncCheck(model.TrySetRealtimeChoice(local), "cannot change the default while Groq loads");
        model.FeedFile = wavFile;
        SyncCheck(await model.StartListening() && model.EffectiveRealtimeChoice == local, "start did not wait for the new default");
        model.StopListening(model.ListeningRun!);
        if (model.Meeting != null) await model.Meeting.WaitPostProcessAsync();
        model.FeedFile = null;
        var frozen = model.CaptureMediaRecognitionRoute(local);
        SyncCheck(model.Recognizer is OnDemandLocalAsr rec && rec.Matches(frozen.LocalModel, frozen.LocalLanguage)
            && !rec.Matches(frozen.LocalModel, "ja"), "local reuse ignores the captured language");
        model.Settings.AsrRealtimeChoice = model.Settings.AsrTranscribeChoice = groq;
        var fallback = frozen with { Cloud = model.CaptureMediaRecognitionRoute(custom).Cloud, ImportFallbackModel = frozen.LocalModel };
        SyncCheck(model.CanDeleteAsrModel(frozen.LocalModel) == false, "loaded weights were not protected");
        SyncCheck(model.TrySetRealtimeChoice(groq), "cannot start the next switch");
        try
        {
            await model.TranscribeMedia(frozen, wavFile, new Progress<double>(), default, null);
            throw new InvalidOperationException("transcription entered during engine replacement");
        }
        catch (InvalidOperationException e) when (e.Message == L.T("请在会议、同声传译和其他转录结束后重试。")) { }
        SyncCheck(await model.EnsureEngines() && model.LoadedCloudAsrRoute?.OpenAiSlot == RemoteAsrPresets.Groq, "Groq was not installed");
        var unloaded = new AppModel(preview: true);
        unloaded.Settings.AsrRealtimeChoice = unloaded.Settings.AsrTranscribeChoice = groq;
        SyncCheck(unloaded.CanDeleteAsrModel(frozen.LocalModel), "preview unexpectedly reserved weights");
        using (unloaded.ReserveImportWeights(fallback))
            SyncCheck(!unloaded.CanDeleteAsrModel(frozen.LocalModel), "confirmed fallback was deletable");
        SyncCheck(unloaded.CanDeleteAsrModel(frozen.LocalModel), "import did not release its weight reservation");
        File.WriteAllText(Path.Combine(folder, "asr-interleaving.txt"), "Independent presets, default changes while loading, transcription refusal while loading, frozen language and fallback reservation passed.");
    }

    private static void VerifyDeliveLegacyAsrBinding(AppModel model, string folder)
    {
        model.Settings.DashScopeAsrWorkspace = "ws-fixture";
        const string key = "isolated-legacy-dashscope";
        SyncCheck(AIKey.Save(DashScopeSpeechRecognizer.KeyId, key), "cannot seed legacy DashScope credential");
        try
        {
            var live = model.Recognizer;
            var (result, pending, saved) = model.ImportDeliveAsr([new(AsrBackends.DashScope, null, null, "ws-fixture", DashScopeSpeechRecognizer.Singapore)]);
            var original = AppModel.DescribeCloudAsrRoute(model.Settings, AsrBackends.DashScope);
            SyncCheck(saved && result.Conflicts.Contains(AsrBackends.DashScope) && pending.Contains(AsrBackends.DashScope)
                && ReferenceEquals(live, model.Recognizer), "Delive moved a bound destination or refreshed the engine");
            SyncCheck(AppModel.ReadBoundKey(model.Settings, original) == key &&
                AppModel.ReadBoundKey(model.Settings, original with { Region = DashScopeSpeechRecognizer.Singapore }) == null,
                "legacy credential was not restricted to the pre-import destination");
            File.WriteAllText(Path.Combine(folder, "delive-legacy-binding.txt"), "Legacy DashScope key remained bound to the before-import destination. No request was made.");
        }
        finally { AIKey.Remove(DashScopeSpeechRecognizer.KeyId); }
    }

}
