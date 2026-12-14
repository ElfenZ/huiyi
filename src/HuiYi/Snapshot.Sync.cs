using HuiYi.Audio;
using HuiYi.Localization;
using HuiYi.Speech;
using NAudio.Wave;
using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HuiYi.App;

public static partial class Snapshot
{
    internal static async Task VerifySync(AppModel model, string folder, string? vadModel, string? syntheticVoice)
    {
        Directory.CreateDirectory(folder);
        if (vadModel == null || syntheticVoice == null) throw new ArgumentException("Supply --vad-model and --synthetic-voice");
        Directory.CreateDirectory(Paths.Models);
        File.Copy(vadModel, model.Models.Vad);
        File.WriteAllText(model.Models.Vad + ".ok", "isolated preinstalled model fixture");
        await VerifyAsrRollback(model, folder);
        await VerifySetupTrial(model, folder);
        await VerifyPauseRecording(model, folder, syntheticVoice);
        await VerifyTodoCenterCompletion(model, folder);
    }

    private static async Task VerifyTodoCenterCompletion(AppModel model, string folder)
    {
        var now = DateTime.UtcNow;
        var id = model.Store.Import(new Session
        {
            Id = "snapshot-batch-completion", Title = "批量完成验收", StartedAt = now.AddMinutes(-2), EndedAt = now,
            IncludeInTodoCenter = true, Lines = [new() { Src = "Synthetic fixture" }],
            Notes = new() { Todos = [new() { Text = "Fixture first" }, new() { Text = "Fixture second" }, new() { Text = "Keep pending" }] },
        });
        model.Store.Flush();
        var window = new TodoCenterWindow(model, _ => { });
        Prepare(window);
        try
        {
            window.Query.Text = "Fixture";
            Click(window.BeginBatch);
            Click(window.SelectAll);
            SyncCheck(window.IsBatch && window.Rows.Items.Count == 2 && window.CompleteBatch.IsEnabled,
                "Todo Center did not select the filtered pending items.");
            Save(window, folder, "todo-center-batch-selected", keepOpen: true);
            void Respond(string label) => DriveModal<Dialog>(window.CompleteBatch, dialog =>
                Click(Elements<Button>(dialog).Single(button => Equals(button.Content, L.T(label)))));
            Respond("取消");
            SyncCheck(window.IsBatch && window.Rows.Items.Count == 2, "Cancellation changed the selected items.");
            Respond("标为完成");
            for (var attempt = 0; window.IsBatch && attempt < 100; attempt++) await Task.Delay(20);
            SyncCheck(!window.IsBatch && window.Rows.Items.Count == 0, "Batch completion did not refresh the pending view.");
            var persisted = TodoCenter.Collect(new SessionStore(), includeArchived: false, includedOnly: true)
                .Where(todo => todo.SessionId == id).ToArray();
            SyncCheck(persisted.Length == 3 && persisted.Count(todo => todo.Done) == 2
                && persisted.Single(todo => !todo.Done).Text == "Keep pending", "Batch completion did not preserve the unselected item.");
            window.DoneFilter.IsChecked = true;
            SyncCheck(window.Rows.Items.Count == 2, "Completed items did not appear in the completed filter.");
            Save(window, folder, "todo-center-batch-completed", keepOpen: true);
            File.WriteAllText(Path.Combine(folder, "todo-center-batch.txt"), "PASS: selected two filtered items, cancellation kept them pending, confirmation persisted both and left the unselected item pending.");
        }
        finally { window.Close(); }
    }

    private static void SyncCheck(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task VerifyAsrRollback(AppModel model, string folder)
    {
        const string oldKey = "isolated-fixture-old";
        const string newKey = "isolated-fixture-new";
        var old = new AppModel.CloudAsrRoute(AsrBackends.OpenAi, "en", "old-model", "http://127.0.0.1:19571/v1")
            { ConfirmedKey = () => oldKey, AutoFallback = false, Timeout = TimeSpan.FromSeconds(10) };
        var next = old with { Address = "http://127.0.0.1:19571/other", Model = "next-model", ConfirmedKey = () => newKey };
        SyncCheck(await model.ApplyWindowsAsr(old, oldKey, default), "could not establish old ASR settings");
        var engine = model.Recognizer;
        var meeting = model.Meeting;
        SyncCheck(engine != null && meeting != null, "old ASR engines were not installed");
        var file = Path.Combine(Paths.Roaming, "settings.json");
        var settingsBefore = File.ReadAllText(file);
        var oldBinding = model.Settings.WindowsAsrCredentials![AsrBackends.OpenAi];
        var keysBefore = Directory.GetFiles(Path.Combine(Paths.Roaming, "keys")).OrderBy(p => p).ToArray();
        async Task Unchanged(string stage)
        {
            SyncCheck(await model.EnsureEngines() && ReferenceEquals(engine, model.Recognizer) && ReferenceEquals(meeting, model.Meeting), stage + ": old engine replaced");
            SyncCheck(File.ReadAllText(file) == settingsBefore && model.Settings.OpenAiAsrModel == old.Model
                && model.Settings.OpenAiAsrBaseUrl == old.Address, stage + ": settings changed");
            SyncCheck(model.Settings.WindowsAsrCredentials![AsrBackends.OpenAi] == oldBinding
                && AppModel.ReadBoundKey(model.Settings, old) == oldKey && AppModel.ReadBoundKey(model.Settings, next) == null,
                stage + ": old binding changed or leaked to the candidate endpoint");
            SyncCheck(keysBefore.SequenceEqual(Directory.GetFiles(Path.Combine(Paths.Roaming, "keys")).OrderBy(p => p)), stage + ": candidate key not cleaned up");
        }
        var badFactory = next with { Backend = "fixture-fault-at-recognizer-factory" };
        SyncCheck(!await model.ApplyWindowsAsr(badFactory, newKey, default), "candidate factory failure returned success");
        await Unchanged("candidate factory fault");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            SyncCheck(!await model.ApplyWindowsAsr(next, newKey, default), "locked settings replacement returned success");
        await Unchanged("locked settings file");
        var finalEvents = 0;
        void ThrowingObserver()
        {
            if (model.Settings.OpenAiAsrModel == next.Model)
            {
                finalEvents++;
                throw new InvalidOperationException("fixture listener failure after commit");
            }
        }
        model.StateChanged += ThrowingObserver;
        try
        {
            SyncCheck(await model.ApplyWindowsAsr(next, newKey, default), "post-commit UI listener fault returned failure");
            SyncCheck(finalEvents == 1 && !ReferenceEquals(engine, model.Recognizer)
                && AppSettings.Load().OpenAiAsrModel == next.Model && AppModel.ReadBoundKey(model.Settings, next) == newKey,
                "post-commit listener fault prevented consistent publication");
        }
        finally { model.StateChanged -= ThrowingObserver; }
        var currentEngine = model.Recognizer;
        var currentChoice = model.RealtimeChoice;
        var groq = new AppModel.CloudAsrRoute(AsrBackends.OpenAi, "en", "fixture-groq", RemoteAsrPresets.Find(RemoteAsrPresets.Groq).DefaultBaseUrl)
            { PresetId = RemoteAsrPresets.Groq, Timeout = TimeSpan.FromSeconds(25) };
        SyncCheck(model.TrySaveAsrProvider(groq, "isolated-fixture-groq"), "could not save an inactive preset");
        SyncCheck(ReferenceEquals(currentEngine, model.Recognizer) && model.RealtimeChoice == currentChoice
            && model.Settings.SelectedOpenAiPreset() == RemoteAsrPresets.Custom, "saving an inactive preset altered realtime");
        SyncCheck(AppModel.ReadBoundKey(model.Settings, groq) == "isolated-fixture-groq"
            && AppModel.ReadBoundKey(model.Settings, next) == newKey
            && AppModel.ReadBoundKey(model.Settings, groq with { Address = next.Address }) == null, "preset bindings overlapped");
        var oldTranscribe = model.Settings.AsrTranscribeChoice;
        try
        {
            model.Settings.AsrTranscribeChoice = AppSettings.LocalAsrChoice(AsrModel.WhisperSmall);
            SyncCheck(!model.CanDeleteAsrModel(AsrModel.WhisperSmall) && !model.DeleteAsrModel(AsrModel.WhisperSmall),
                "the transcription default did not prevent deletion");
            var route = model.CaptureMediaRecognitionRoute();
            SyncCheck(route.Cloud == null && route.LocalModel == AsrModel.WhisperSmall, "transcription did not resolve independently of realtime");
        }
        finally { model.Settings.AsrTranscribeChoice = oldTranscribe; }
        File.WriteAllText(Path.Combine(folder, "asr-rollback.txt"),
            "Recognizer factory exception => false; real Windows sharing violation replacing settings.json => false. " +
            "Both preserved settings bytes, old recognizer and meeting identity, DPAPI binding and key; candidate key cleaned up. " +
            "Throwing StateChanged listener after disk commit => true; new settings, recognizer and binding still published. Inactive preset save preserves realtime; preset bindings and transcription deletion protection passed.");
    }

    private static async Task VerifySetupTrial(AppModel model, string folder)
    {
        SyncCheck(model.Models.IsVadReady && !model.Models.IsReady(model.ActiveAsrModel), "test must have VAD only");
        var remoteWizard = new SetupWindow(model, preview: true);
        remoteWizard.ShowStep(1);
        Save(remoteWizard, folder, "setup-remote-trial-vad-only", keepOpen: true);
        try
        {
            SyncCheck(remoteWizard.TryBtn.IsEnabled, "applied remote trial was disabled before StateChanged");
            model.SetTranslation(!model.Settings.TranslationOn);
            SyncCheck(remoteWizard.TryBtn.IsEnabled, "applied remote trial was disabled by StateChanged");
            remoteWizard.PreviewAsrProvider(model.Settings.SelectedOpenAiPreset());
            var edit = remoteWizard.ExpandedAsrForm!.ModelEditor;
            edit.Text = "unsaved-model";
            model.SetTranslation(!model.Settings.TranslationOn);
            SyncCheck(!remoteWizard.TryBtn.IsEnabled, "same-provider model draft could start the trial");
            remoteWizard.PreviewAsrProvider(RemoteAsrPresets.DeepSeek);
            model.SetTranslation(!model.Settings.TranslationOn);
            SyncCheck(!remoteWizard.TryBtn.IsEnabled, "unapplied remote draft could start the trial");
        }
        finally { remoteWizard.Close(); }
        SyncCheck(await model.ApplyWindowsAsr(null, null, default), "could not switch back to local ASR");
        var localWizard = new SetupWindow(model, preview: true);
        localWizard.ShowStep(1);
        Save(localWizard, folder, "setup-local-trial-model-missing", keepOpen: true);
        try
        {
            model.SetTranslation(!model.Settings.TranslationOn);
            SyncCheck(!localWizard.TryBtn.IsEnabled, "missing local model allowed the trial");
        }
        finally { localWizard.Close(); }
        File.WriteAllText(Path.Combine(folder, "setup-trial.txt"), "VAD only: applied remote trial remains enabled after StateChanged; same-provider model draft, changed-provider draft and missing local ASR remain disabled. No trial or request started.");
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in LogicalDescendants(child)) yield return descendant;
        }
    }

    private sealed class SyncFixtureSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        internal void Push(float[] samples)
        {
            for (var i = 0; i < samples.Length; i += 512)
                Samples?.Invoke(samples[i..Math.Min(i + 512, samples.Length)]);
        }
    }

    private sealed class SyncFixtureRecognizer : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.Metered;
        public ConcurrentQueue<float[]> Inputs { get; } = new();
        internal int Phase;
        public Recognized Recognize(float[] samples)
        {
            Inputs.Enqueue(samples);
            return new(Volatile.Read(ref Phase) == 0 ? "Before pause" : "after resume", "en");
        }
        public void Dispose() { }
    }

    private static async Task VerifyPauseRecording(AppModel model, string folder, string syntheticVoice)
    {
        const int rate = Recognizer.SampleRate;
        using var voice = new RecordingReader(syntheticVoice);
        var before = voice.Slice(0, 2.5);
        var after = before.Select(v => v * .55f).ToArray();
        var pauseMarker = Enumerable.Repeat(.62f, rate * 3).ToArray();
        using var recognizer = new SyncFixtureRecognizer();
        using var listen = new ListenEngine(recognizer, model.Models);
        var finals = new ConcurrentQueue<HeardSegment>();
        listen.Final += finals.Enqueue;
        var settings = model.Settings;
        settings.KeepAudio = true;
        settings.TranslationOn = false;
        settings.SpeakerVoices = false;
        settings.RedoSpeakers = false;
        var meeting = new MeetingController(settings, model.Store, model.Translator, model.Notes, listen, () => ["en"]);
        var raw = Path.Combine(folder, "pause-recorded.wav");
        string? archive = null;
        meeting.ArchiveAudio = (id, paths) =>
        {
            File.Copy(paths[0]!, raw, overwrite: true);
            archive = WindowsAudioArchive.CompressToLocalArchive(model.Store.SessionFolder(id), paths);
            return archive;
        };
        var source = new SyncFixtureSource();
        meeting.Start(source);
        var session = meeting.SessionId!;
        async Task Until(Func<bool> predicate, string failure)
        {
            for (int i = 0; i < 200 && !predicate(); i++) await Task.Delay(20);
            SyncCheck(predicate(), failure);
        }
        try
        {
            source.Push(before);
            await Until(() => listen.FedSeconds >= before.Length / (double)rate, "first voice never reached Silero VAD");
            meeting.SetPaused(true);
            var beforePause = listen.FedSeconds;
            source.Push(pauseMarker);
            await Until(() => model.Store.Get(session)!.Lines.Count >= 1, "Silero did not finalize pre-pause voice");
            SyncCheck(meeting.IsPaused && meeting.SessionId == session && listen.FedSeconds == beforePause, "pause admitted samples or changed the meeting");
            using (var endSignal = new ManualResetEventSlim())
            {
                var pending = Dialog.EndMeeting(() => endSignal.Set());
                Save(pending, folder, "pause-confirm-still-recording", keepOpen: true);
                PressDialogButton(pending, L.T("继续记录"));
                SyncCheck(!endSignal.IsSet && meeting.SessionId == session && meeting.IsPaused, "keep recording stopped or resumed the paused meeting");
            }
            Volatile.Write(ref recognizer.Phase, 1);
            meeting.SetPaused(false);
            source.Push(after);
            var tail = new float[rate];
            source.Push(tail);
            await Until(() => model.Store.Get(session)!.Lines.Count >= 2, "resumed voice was not stored as a separate transcript line");
            SyncCheck(!meeting.IsPaused && meeting.SessionId == session && archive == null, "resume changed the meeting or prematurely archived it");
            var confirmed = false;
            var run = meeting.ListeningRun!;
            var confirm = Dialog.EndMeeting(() => confirmed = meeting.TryStop(run));
            Save(confirm, folder, "pause-confirm-end", keepOpen: true);
            SyncCheck(meeting.SessionId == session && !confirmed, "opening confirmation stopped the meeting");
            PressDialogButton(confirm, L.T("结束会议"));
            SyncCheck(confirmed && !meeting.IsListening && !meeting.IsPaused, "confirmation did not stop the same meeting");
            await meeting.WaitPostProcessAsync().WaitAsync(TimeSpan.FromSeconds(8));
            SyncCheck(archive != null && File.Exists(archive) && model.Store.Get(session)!.HasAudio, "confirmed meeting has no local archive");
            File.Copy(archive!, Path.Combine(folder, "pause-archive" + Path.GetExtension(archive)), overwrite: true);
            using var wave = new RecordingReader(raw);
            var expected = before.Concat(after).Concat(tail).ToArray();
            var got = wave.Slice(0, wave.Seconds);
            SyncCheck(got.Length == expected.Length && got.Zip(expected).All(p => Math.Abs(p.First - p.Second) < .0002f), "WAV contains paused audio or the resumed timeline is shifted");
            var calls = recognizer.Inputs.ToArray();
            var lines = model.Store.Get(session)!.Lines.ToArray();
            SyncCheck(lines.Length == 2 && calls.Length == 2 && calls.All(c => c.All(v => v != .62f)), "recognizer did not receive exactly the two unpaused utterances");
            SyncCheck(lines[0].Src == "Before pause" && lines[1].Src == "after resume", "transcript did not keep the pause boundary");
            using var replay = new AudioFileReader(archive!);
            SyncCheck(Math.Abs(replay.TotalTime.TotalSeconds - wave.Seconds) < .15, "archive duration differs from the WAV timeline");
            var segments = finals.ToArray();
            SyncCheck(segments.Length == 2, "unexpected final segment count");
            var marks = new List<string>();
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var segment = segments[i];
                SyncCheck(Math.Abs(line.T - segment.Start) <= .00501 && Math.Abs(line.End!.Value - segment.End) <= .00501,
                    $"stored marks exceed centisecond rounding: {line.T:R}-{line.End:R} vs {segment.Start:R}-{segment.End:R}");
                var offset = (int)Math.Round(segment.Start * rate);
                var end = (int)Math.Round(segment.End * rate);
                var wavSlice = got.AsSpan(offset, end - offset).ToArray();
                SyncCheck(wavSlice.Length == calls[i].Length && wavSlice.Zip(calls[i]).All(p => Math.Abs(p.First - p.Second) < .0002f),
                    $"exact mark {i}: {segment.Start:R}-{segment.End:R}s; WAV {wavSlice.Length}, ASR {calls[i].Length} samples");
                replay.CurrentTime = TimeSpan.FromSeconds(line.T);
                var slice = new float[replay.WaveFormat.SampleRate * replay.WaveFormat.Channels / 2];
                var received = replay.Read(slice, 0, slice.Length);
                SyncCheck(received > 0 && slice.Take(received).Any(v => Math.Abs(v) > .015f), "archive could not replay speech at the transcript mark");
                marks.Add($"{line.T:F3}-{line.End:F3}s / {calls[i].Length} samples");
            }
            File.WriteAllText(Path.Combine(folder, "pause-recording.txt"),
                $"Real Silero VAD; {pauseMarker.Length} paused samples excluded from both recognition and WAV. " +
                $"Same meeting until click on real confirm button. WAV {got.Length} samples ({wave.Seconds:F3}s); " +
                $"{Path.GetExtension(archive)} replay {replay.TotalTime.TotalSeconds:F3}s. Marks: {string.Join(", ", marks)}. " +
                "Recognition used a deterministic clip sink, not a remote service.");
        }
        finally { if (meeting.IsListening) meeting.Stop(); }
    }

    private static void PressDialogButton(DependencyObject owner, string label)
    {
        Button? Find(DependencyObject root)
        {
            if (root is Button b && Equals(b.Content, label)) return b;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (Find(VisualTreeHelper.GetChild(root, i)) is { } button) return button;
            return null;
        }
        (Find(owner) ?? throw new InvalidOperationException($"Missing dialog button: {label}"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
