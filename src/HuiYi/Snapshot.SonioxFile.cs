using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using HuiYi.Audio;
using HuiYi.Localization;
using HuiYi.Speech;
using NAudio.Wave;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static async Task VerifySonioxFileViews(AppModel model, string folder)
    {
        var settings = model.Settings;
        var choices = (settings.AsrTranscribeChoice, settings.ImportKeepAudio, settings.ImportIncludeInTodoCenter);
        var factory = model.CreateSonioxFileClient;
        var key = "snapshot-fixture-only";
        var wav = Path.Combine(folder, "soniox-demo-clip.wav");
        using (var writer = new Pcm16WavWriter(wav))
            writer.Write(Enumerable.Range(0, 48_000).Select(i => 0.2f * MathF.Sin(i * 0.19f)).ToArray());
        var handler = new SonioxSnapshotHandler();
        using var http = new HttpClient(handler);
        string? id = null;
        try
        {
            // --snapshot --demo already replaced both data roots before AppModel and AIKey were initialized.
            SyncCheck(AIKey.Save(SonioxRecognizer.KeyId, key), "Cannot stage an isolated Soniox key");
            model.CreateSonioxFileClient = bound =>
            {
                SyncCheck(bound == key, "The file route did not use the Soniox AIKey binding");
                return new SonioxAsyncClient(bound, http);
            };
            settings.AsrTranscribeChoice = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
            var import = new MediaImportWindow(model);
            import.KeepAudioSwitch.IsChecked = true;
            import.ChooseFile(wav);
            SyncCheck(import.ModelPicker.Choice == settings.AsrTranscribeChoice && import.StartButton.IsEnabled,
                "Configured Soniox could not be selected for import");
            Save(import, folder, "media-import-soniox", keepOpen: true);
            Save(Dialog.ForSnapshot(L.T("发送音频进行云识别？"), SonioxFileUi.Confirm(), L.T("发送并识别"), false), folder, "soniox-file-consent");
            await import.Run(wav, false, confirmation: message =>
            {
                SyncCheck(message == SonioxFileUi.Confirm(), "Import did not request whole-file consent");
                return false;
            });
            SyncCheck(handler.Uploads == 0, "Refusing whole-file consent still uploaded audio");
            var imported = import.Run(wav, false, confirmation: _ => true);
            try
            {
                await handler.UploadReached.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Save(import, folder, "media-import-soniox-uploading", keepOpen: true);
                handler.ReleaseUpload.TrySetResult();
                await handler.PollReached.Task.WaitAsync(TimeSpan.FromSeconds(12));
                Save(import, folder, "media-import-soniox-processing", keepOpen: true);
            }
            finally
            {
                handler.ReleaseUpload.TrySetResult();
                handler.ReleasePoll.TrySetResult();
                await imported;
            }
            id = import.ImportedId ?? throw new InvalidOperationException("The full-file import did not save a meeting");
            var recordingFolder = model.Store.SessionFolder(id);
            var recording = AudioArchive.Identify(recordingFolder);
            var original = model.Store.PreviewTranscript(id);
            SyncCheck(original != null && original.Meeting.HasAudio && recording != null && original.Meeting.Lines.Count == 2,
                "The full-file import did not save both the transcript and playable audio");
            using (var replay = new MediaFoundationReader(recording!.Path))
            {
                foreach (var line in original!.Meeting.Lines)
                {
                    SyncCheck(line.T >= 0 && line.End > line.T && line.End <= replay.TotalTime.TotalSeconds,
                        "A Soniox line does not land in the archived audio");
                    replay.CurrentTime = TimeSpan.FromSeconds(line.T);
                    SyncCheck(replay.Read(new byte[replay.WaveFormat.BlockAlign], 0, replay.WaveFormat.BlockAlign) > 0,
                        "The archived audio could not be read at a line's timestamp");
                }
            }

            var retranscribe = new RecordingTranscriptWindow(model, original!);
            Save(retranscribe, folder, "retranscribe-soniox", keepOpen: true);
            handler.Empty = true;
            await retranscribe.Run(false, confirmation: message => message == SonioxFileUi.Confirm());
            Save(retranscribe, folder, "retranscribe-soniox-empty", keepOpen: true);
            SyncCheck(retranscribe.Change(false, () => true) == null, "An empty job produced an adoptable transcript");
            handler.Empty = false;
            await retranscribe.Run(false, confirmation: message => message == SonioxFileUi.Confirm());
            Save(retranscribe, folder, "retranscribe-soniox-preview", keepOpen: true);
            var previousLine = original!.Meeting.Lines[0].Id;
            SyncCheck(model.Store.Get(id)!.Lines[0].Id == previousLine, "The whole-file preview edited the original");
            SyncCheck(retranscribe.Change(false, () => true) == SessionStore.TranscriptChange.Success
                && model.Store.Get(id)!.Lines[0].Id != previousLine, "The whole-file preview could not be adopted");
            var restore = new RecordingTranscriptWindow(model, model.Store.PreviewTranscript(id)!);
            SyncCheck(restore.Change(true, () => true) == SessionStore.TranscriptChange.Success
                && model.Store.Get(id)!.Lines[0].Id == previousLine && AudioArchive.Identify(recordingFolder) == recording,
                "Restoring the transcript did not keep the same recording and original lines");
            SyncCheck(handler.Uploads == 3 && handler.JobsDeleted == 3 && handler.FilesDeleted == 3,
                "Each whole-file submission must clean up the job and file");
            File.WriteAllText(Path.Combine(folder, "soniox-file-verification.txt"),
                $"Fixture HTTP only. VAD ready: {model.Models.IsVadReady}. Confirm/refuse, archive and timed replay, empty result, preview, adopt, restore, and remote cleanup verified.");
        }
        finally
        {
            if (id != null) model.Store.Delete(id);
            model.CreateSonioxFileClient = factory;
            (settings.AsrTranscribeChoice, settings.ImportKeepAudio, settings.ImportIncludeInTodoCenter) = choices;
            AIKey.Remove(SonioxRecognizer.KeyId);
            File.Delete(wav);
        }
    }

    private sealed class SonioxSnapshotHandler : HttpMessageHandler
    {
        public TaskCompletionSource UploadReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseUpload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PollReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleasePoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int polls;
        public int Uploads { get; private set; }
        public int FilesDeleted { get; private set; }
        public int JobsDeleted { get; private set; }
        public bool Empty { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete)
            {
                if (path == "/v1/transcriptions/demo-job") JobsDeleted++;
                else if (path == "/v1/files/demo-file") FilesDeleted++;
                else throw new InvalidOperationException("Unexpected Soniox cleanup request");
                return new(HttpStatusCode.NoContent);
            }
            if (path == "/v1/files")
            {
                if (++Uploads == 1)
                {
                    UploadReached.SetResult();
                    await ReleaseUpload.Task.WaitAsync(token);
                }
                return Json("""{"id":"demo-file"}""");
            }
            if (path == "/v1/transcriptions") return Uploads == 1
                ? Json("""{"id":"demo-job","status":"queued"}""") : Json("""{"id":"demo-job","status":"completed"}""");
            if (path == "/v1/transcriptions/demo-job")
            {
                if (++polls == 1) return Json("""{"status":"processing"}""");
                PollReached.TrySetResult();
                await ReleasePoll.Task.WaitAsync(token);
                return Json("""{"status":"completed"}""");
            }
            if (path == "/v1/transcriptions/demo-job/transcript") return Json(Empty ? """{"tokens":[]}""" : """
                {"tokens":[{"text":"欢迎参加 API 联调。","start_ms":200,"end_ms":1200,"speaker":"1","language":"zh"},
                {"text":"今天先检查网关。","start_ms":1350,"end_ms":2200,"speaker":"2","language":"zh"}]}
                """);
            throw new InvalidOperationException("Unexpected Soniox request");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
