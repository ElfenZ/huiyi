using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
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
    internal static void CopyAsrSnapshotModels(string source)
    {
        foreach (var item in ModelStore.FilesFor(AsrModel.SenseVoice))
        {
            var input = Path.Combine(source, item.RelativePath);
            var target = Path.Combine(Paths.Models, item.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(input, target);
            File.Copy(input + ".ok", target + ".ok");
        }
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
        SyncCheck(model.IsAsrChoiceReady(local), "SenseVoice model files are not ready");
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
        settings.PreviewAsrProvider(AsrBackends.Soniox);
        var form = ((AsrModelLibrary)settings.AsrLibraryHost.Child).ExpandedForm!;
        settings.UpdateLayout();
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
        var library = (AsrModelLibrary)settings.AsrLibraryHost.Child;
        foreach (var id in new[] { AsrBackends.Deepgram, AsrBackends.Mistral })
        {
            SyncCheck(!model.IsAsrChoiceReady(AppSettings.RemoteAsrChoice(id)), "unsaved provider is selectable");
            library.ProviderHeader(id).BringIntoView();
        }
        Save(settings, folder, "settings-new-providers", keepOpen: true);
        Metric("new providers", settings, settings.Pages);
        foreach (var id in new[] { AsrBackends.Deepgram, AsrBackends.Mistral })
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
            foreach (var id in new[] { AsrBackends.Deepgram, AsrBackends.Mistral })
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
        model.StopListening(model.LiveSessionId!);
        if (model.Meeting != null) await model.Meeting.WaitPostProcessAsync();
        model.FeedFile = null;
        var frozen = model.CaptureMediaRecognitionRoute(local);
        SyncCheck(model.Recognizer is Recognizer rec && rec.Matches(frozen.LocalModel, frozen.LocalLanguage)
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
