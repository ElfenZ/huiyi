using HuiYi.Localization;
using HuiYi.Speech;
using System.IO;
using System.Windows;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static async Task VerifyMeetingMergeUi(AppModel model, string folder)
    {
        var sessions = model.Store.All.Where(s => s.EndedAt != null && s.Lines.Count > 0).Take(2).ToArray();
        var settings = model.Settings;
        var local = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
        var cloud = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var saved = (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice, settings.WindowsOpenAiSlots, settings.RefineWithRemoteAsr);
        const string initial = "http://127.0.0.1:19571/v1";
        const string changed = "http://127.0.0.1:19572/v1";
        settings.AsrRealtimeChoice = local;
        settings.AsrTranscribeChoice = cloud;
        settings.WindowsOpenAiSlots = new() { [RemoteAsrPresets.Custom] = new(initial, "snapshot-model", "auto") };
        settings.RefineWithRemoteAsr = true;
        try
        {
            var approvals = 0;
            var dispatched = 0;
            Recognized Dispatch(AppModel.CloudAsrRoute route, float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
            {
                SyncCheck(route.CredentialDestination == initial + "/audio/transcriptions" && route.Model == "snapshot-model", "Refinement route was not frozen");
                dispatched++;
                return new("Refined", "en");
            }
            SyncCheck(model.CaptureMeetingRefinement(local, sessions[0].Id, null, message =>
            {
                approvals++;
                SyncCheck(message.Contains(initial) && message.Contains("snapshot-model"), "Refinement confirmation omitted the destination/model");
                return false;
            }, Dispatch) == null && approvals == 1 && dispatched == 0, "Refused refinement produced an uploader");
            SyncCheck(model.CaptureMeetingRefinement(cloud, null, null, _ => throw new InvalidOperationException()) == null,
                "Remote live recognition incorrectly enabled refinement");
            var confirmed = model.CaptureMeetingRefinement(local, null, null, _ =>
            {
                settings.WindowsOpenAiSlots[RemoteAsrPresets.Custom] = new(changed, "different-model", "en");
                return true;
            }, Dispatch);
            SyncCheck(confirmed != null, "Accepted refinement did not produce an uploader");
            settings.AsrTranscribeChoice = local;
            settings.RefineWithRemoteAsr = false;
            SyncCheck((await confirmed!([0.1f], CancellationToken.None))?.Text == "Refined" && dispatched == 1,
                "Queued refinement did not keep its original authorization after settings changed");
            settings.RefineWithRemoteAsr = true;
            settings.AsrTranscribeChoice = cloud;
            settings.WindowsOpenAiSlots[RemoteAsrPresets.Custom] = new(initial, "snapshot-model", "auto");

            var window = new SettingsWindow(model);
            window.Width = window.MinWidth;
            Prepare(window);
            window.AsrScenesHost.BringIntoView();
            Save(window, folder, "merge-settings-refinement", keepOpen: true);
            window.AsrLibraryHost.BringIntoView(new Rect(0, 0, window.AsrLibraryHost.ActualWidth, 165));
            Save(window, folder, "merge-settings-model-library");

            var main = new MainWindow(model);
            if (ReadingScale.Interface.Factor >= 1.5) main.Width = main.MinWidth;
            Prepare(main);
            main.ShowTab(notes: false);
            Save(main, folder, "merge-records-resume-and-insert", keepOpen: true);
            main.MergeModeBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Save(main, folder, "merge-records-selection", keepOpen: true);
            var zoom = ((System.Windows.Media.ScaleTransform)main.ZoomContent.LayoutTransform).ScaleX;
            SaveElement(main.SidebarTools, folder, "merge-sidebar-listen", main.Background, zoom);
            main.Close();

            var mergeIds = sessions.Select(s => s.Id).ToArray();
            var mergePreview = model.Store.ComputeMergePreview(mergeIds);
            Save(new MergeSessionsWindow(mergePreview), folder, "merge-confirmation");
            foreach (var source in mergePreview.Sources.Where(src => !src.HasLocalAudio))
            {
                using var wav = new HuiYi.Audio.Pcm16WavWriter(Path.Combine(model.Store.SessionFolder(source.Id), "audio.wav"));
                wav.Write(new float[16_000]);
            }
            Save(new MergeSessionsWindow(model.Store.ComputeMergePreview(mergeIds)), folder, "merge-confirmation-audio");
            foreach (var source in mergePreview.Sources.Where(src => !src.HasLocalAudio))
                File.Delete(Path.Combine(model.Store.SessionFolder(source.Id), "audio.wav"));
            Save(new InsertLinesWindow(sessions[0], settings.SpeakerDisplay), folder, "merge-insert-dialog");
            File.WriteAllText(Path.Combine(folder, "merge-refinement-verification.txt"), "Refusal, local-live eligibility and immutable authorized destination/model passed; no network transport was used.");
        }
        finally
        {
            (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice, settings.WindowsOpenAiSlots, settings.RefineWithRemoteAsr) = saved;
        }
    }
}
