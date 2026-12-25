using System.Reflection;
using HuiYi.Audio;
using HuiYi.Speech;
using Xunit;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class MeetingPauseTests
{
    private sealed class PushAudioSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Push(float[] chunk) => Samples?.Invoke(chunk);
        public void Fail(string msg) => Failed?.Invoke(msg);
    }

    private sealed class SilentRecognizer : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.None;
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }

    [Theory]
    [InlineData(0, 9215, 9215)]
    [InlineData(8704, 9215, 511)]
    [InlineData(9215, 9215, 0)]
    [InlineData(0, 9216, 9216)]
    public void ListenEngine_PauseFlushKeepsOnlyUncommittedRealSamples(int consumed, int fed, int count)
    {
        // Also check a resumed interval, where VAD starts at zero but the audio clock does not.
        const int intervalStart = 9215;
        var padded = Enumerable.Range(0, 9216).Select(i => (float)i).ToArray();
        var (start, samples) = ListenEngine.TrimPauseFlush(padded, intervalStart, intervalStart + consumed, intervalStart + fed);

        Assert.Equal(intervalStart + consumed, start);
        Assert.Equal(padded.AsSpan(consumed, count).ToArray(), samples);
        Assert.Equal(intervalStart + fed, start + samples.Length);
    }

    [Fact]
    public void MeetingController_PauseBoundaryRejectsLateDraftButKeepsFinalAndStartsNewLine()
    {
        var root = Path.Combine(Path.GetTempPath(), $"huiyi-pause-test-{Guid.NewGuid():N}");
        var previousLocal = Paths.Local;
        var models = new ModelStore();
        Paths.Local = root;
        try
        {
            var store = new SessionStore(root);
            var ai = new AiClient();
            using var listen = new ListenEngine(new SilentRecognizer(), models);
            var controller = new MeetingController(new AppSettings(), store, new TranslationService(ai),
                new NotesEngine(ai, store), listen, () => ["zh-CN"]);
            MeetingController.Subtitle? shown = null;
            controller.SubtitleChanged += value => shown = value;
            controller.Start(new PushAudioSource());
            try
            {
                var id = controller.SessionId!;
                var onPartial = typeof(MeetingController).GetMethod("OnPartial", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var onFinal = typeof(MeetingController).GetMethod("OnFinal", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var before = listen.InputEpoch;
                controller.SetPaused(true);
                onPartial.Invoke(controller, ["late draft", "en", before, null, null]);
                Assert.Empty(shown!.Partial);

                controller.SetPaused(false);
                var after = listen.InputEpoch;
                onPartial.Invoke(controller, ["resumed draft", "en", after, null, null]);
                onPartial.Invoke(controller, ["late draft", "en", before, null, null]);
                Assert.Equal("resumed draft", shown!.Partial);

                onFinal.Invoke(controller, [new HeardSegment("before pause", "en", 0, 1, false) { InputEpoch = before, ListeningRun = controller.ListeningRun }]);
                Assert.Equal("before pause", Assert.Single(store.Get(id)!.Lines).Src);
                Assert.Equal("resumed draft", shown!.Partial);

                // With zero audio-clock gap these short segments would otherwise join.
                onFinal.Invoke(controller, [new HeardSegment("after resume", "en", 1, 2, false)
                    { StartsAfterPause = true, InputEpoch = after, ListeningRun = controller.ListeningRun }]);
                Assert.Equal(new[] { "before pause", "after resume" }, store.Get(id)!.Lines.Select(line => line.Src));
            }
            finally { controller.Stop(); }
        }
        finally
        {
            Paths.Local = previousLocal;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SnapshotTranslationCanRevertAndPendingRetriesEndOnPauseOrStop()
    {
        var root = Directory.CreateTempSubdirectory("huiyi-draft-retry-");
        var store = new SessionStore(root.FullName);
        var ai = new AiClient();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var settings = new AppSettings { TranslationOn = true, Target = "zh-CN", SpeakerVoices = false, KeepAudio = false };
        var translator = new TranslationService(ai)
        {
            Catalog = [new("fixture", "Fixture", (lang, _) => lang, (text, _, _, _) =>
            {
                sent.Enqueue(text);
                return Task.FromResult($"[{text}]");
            })],
        };
        using var listen = new ListenEngine(new SilentRecognizer(), new ModelStore());
        var meeting = new MeetingController(settings, store, translator, new NotesEngine(ai, store), listen, () => ["zh-CN"]);
        var visible = System.Threading.Channels.Channel.CreateUnbounded<MeetingController.Subtitle>();
        meeting.SubtitleChanged += frame => visible.Writer.TryWrite(frame);
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var onPartial = typeof(MeetingController).GetMethod("OnPartial", privateInstance)!;
        var lastDraftAt = typeof(MeetingController).GetField("lastDraftAt", privateInstance)!;
        var retry = typeof(MeetingController).GetField("snapshotRetry", privateInstance)!;
        void Snapshot(string text) => onPartial.Invoke(meeting, [text, "en", listen.InputEpoch, 0, text]);
        async Task WaitForTranslation(string text)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((await visible.Reader.ReadAsync(timeout.Token)).PartialTranslation != $"[{text}]") { }
        }
        CancellationToken PendingRetry(string text)
        {
            lastDraftAt.SetValue(meeting, DateTime.Now.AddSeconds(2));
            Snapshot(text);
            return Assert.IsType<CancellationTokenSource>(retry.GetValue(meeting)).Token;
        }

        meeting.Start(new PushAudioSource());
        try
        {
            Snapshot("Original draft");
            await WaitForTranslation("Original draft");
            var pending = PendingRetry("Changed draft");
            lastDraftAt.SetValue(meeting, DateTime.MinValue);
            Snapshot("Original draft");
            await WaitForTranslation("Original draft");
            Assert.Equal(new[] { "Original draft", "Original draft" }, sent);

            meeting.SetPaused(true);
            Assert.True(pending.IsCancellationRequested);
            Assert.Null(retry.GetValue(meeting));
            meeting.SetPaused(false);
            pending = PendingRetry("After resume");
            meeting.Stop();
            Assert.True(pending.IsCancellationRequested);
            Assert.Null(retry.GetValue(meeting));
            Assert.Equal(2, sent.Count);
        }
        finally
        {
            meeting.Stop();
            await listen.StopCompletion;
            await meeting.WaitPostProcessAsync();
            root.Delete(true);
        }
    }

    [Fact]
    public void MeetingController_PauseFreezesElapsedAndResumesCleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"huiyi-pause-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var models = new ModelStore();
        var prevRoaming = Paths.Roaming;
        var prevLocal = Paths.Local;
        Paths.Roaming = Paths.Local = tempRoot;
        try
        {
            var settings = new AppSettings();
            var store = new SessionStore();
            var ai = new AiClient();
            var translator = new TranslationService(ai);
            var notes = new NotesEngine(ai, store);
            using var recognizer = new SilentRecognizer();
            using var listen = new ListenEngine(recognizer, models);
            var controller = new MeetingController(settings, store, translator, notes, listen, () => ["zh-CN"]);

            var stateChanges = 0;
            controller.StateChanged += () => stateChanges++;

            var src = new PushAudioSource();
            controller.Start(src);
            Assert.True(controller.IsListening);
            Assert.False(controller.IsPaused);

            Thread.Sleep(120);
            controller.SetPaused(true);
            Assert.True(controller.IsPaused);
            Assert.True(listen.IsPaused);
            var pausedElapsed = controller.ElapsedSeconds;
            Assert.True(pausedElapsed > 0.05);

            // ElapsedSeconds must remain frozen while paused, and pushed samples must not advance FedSeconds.
            var fedBefore = listen.FedSeconds;
            src.Push(new float[1600]);
            Thread.Sleep(220);
            Assert.Equal(pausedElapsed, controller.ElapsedSeconds, precision: 3);
            Assert.Equal(fedBefore, listen.FedSeconds, precision: 3);

            // Resume should continue from pausedElapsed without counting the 220 ms pause interval.
            controller.SetPaused(false);
            Assert.False(controller.IsPaused);
            Assert.False(listen.IsPaused);
            Thread.Sleep(80);
            var resumedElapsed = controller.ElapsedSeconds;
            Assert.True(resumedElapsed >= pausedElapsed + 0.04);
            Assert.True(resumedElapsed < pausedElapsed + 0.25);

            // Stopping while paused must reset pause state cleanly without hanging.
            controller.SetPaused(true);
            Assert.True(controller.IsPaused);
            controller.Stop();
            Assert.False(controller.IsListening);
            Assert.False(controller.IsPaused);
            Assert.False(listen.IsPaused);
            Assert.True(stateChanges >= 4);
        }
        finally
        {
            Paths.Roaming = prevRoaming;
            Paths.Local = prevLocal;
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
