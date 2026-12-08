using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public static partial class Snapshot
{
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
        var custom = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi);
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
            Save(settings, folder, "settings-actual-2-local-remote", keepOpen: true);
            Metric("settings widened", settings, settings.Pages);
            form.BringIntoView(new Rect(0, 0, form.ActualWidth, Math.Min(form.ActualHeight, 220)));
            Save(settings, folder, "settings-actual-2-expanded", keepOpen: true);
            form.SaveButton.BringIntoView();
            Save(settings, folder, "settings-actual-2-actions", keepOpen: true);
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
    }
}
