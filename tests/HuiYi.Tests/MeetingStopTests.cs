using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class MeetingStopTests
{
    [Fact]
    public async Task DelayedAutomaticAndManualStopsCannotEndTheNextMeeting()
    {
        var originalRoaming = Paths.Roaming;
        var originalLocal = Paths.Local;
        var root = Directory.CreateTempSubdirectory("huiyi-meeting-stop-").FullName;
        Paths.Roaming = Path.Combine(root, "roaming");
        Paths.Local = Path.Combine(root, "local");
        try
        {
            var settings = new AppSettings { SilenceEnd = MeetingEndWatch.Silence.End, SilenceMinutes = 1 };
            var store = new SessionStore();
            var ai = new AiClient();
            var notes = new NotesEngine(ai, store);
            using var listen = new ListenEngine(new UnusedRecognizer(), new ModelStore());
            var controller = new MeetingController(settings, store, new TranslationService(ai), notes, listen, () => ["zh-CN"]);
            var ended = new List<string>();
            controller.MeetingEnded += ended.Add;
            var frames = new List<MeetingController.Subtitle>();
            controller.SubtitleChanged += frames.Add;
            var partial = typeof(MeetingController).GetMethod("OnPartial", BindingFlags.Instance | BindingFlags.NonPublic)!;

            string Begin()
            {
                controller.Start(new SilentSource());
                var id = controller.SessionId!;
                store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Src = "合成测试记录", SrcLang = "zh" }));
                return id;
            }

            var first = Begin();
            var firstRun = controller.ListeningRun!;
            partial.Invoke(controller, ["旧场原文", "zh", listen.InputEpoch, null, null]);
            var firstFrame = Assert.Single(frames);
            Assert.Equal(first, firstFrame.SessionId);
            Assert.True(controller.AcceptsSubtitle(firstFrame));
            var watch = new MeetingEndWatch(new(), DateTime.Now.AddMinutes(-2));
            typeof(MeetingController).GetField("endWatch", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(controller, watch);
            using var timerEntered = new ManualResetEventSlim();
            using var resumeTimer = new ManualResetEventSlim();
            controller.ActiveMeetingApps = () =>
            {
                timerEntered.Set();
                Assert.True(resumeTimer.Wait(TimeSpan.FromSeconds(5)));
                return new();
            };
            var tick = typeof(MeetingController).GetMethod("TickEnd", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var delayedTimer = Task.Run(() => tick.Invoke(controller, [watch, first, firstRun]));
            string next;
            try
            {
                Assert.True(timerEntered.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(controller.TryStop(firstRun));
                var firstClear = frames[^1];
                Assert.True(firstClear.Ended);
                Assert.Equal(first, firstClear.SessionId);
                Assert.True(controller.AcceptsSubtitle(firstClear));
                await listen.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));
                next = Begin();
                partial.Invoke(controller, ["新场原文", "zh", listen.InputEpoch, null, null]);
                var nextFrame = frames[^1];
                Assert.Equal(next, nextFrame.SessionId);
                Assert.True(controller.AcceptsSubtitle(nextFrame));
                Assert.False(controller.AcceptsSubtitle(firstFrame));
                Assert.False(controller.AcceptsSubtitle(firstClear));
                Assert.False(controller.TryStop(firstRun));
            }
            finally
            {
                resumeTimer.Set();
                await delayedTimer;
            }

            Assert.Equal(next, controller.SessionId);
            Assert.Equal([first], ended);
            Assert.NotNull(store.Get(first)?.EndedAt);
            Assert.Null(store.Get(next)?.EndedAt);
            var nextRun = controller.ListeningRun!;
            Assert.True(controller.TryStop(nextRun));
            Assert.True(controller.AcceptsSubtitle(frames[^1]));
            Assert.Equal(next, frames[^1].SessionId);
            Assert.False(controller.TryStop(nextRun));
            Assert.Equal([first, next], ended);
            store.Flush();
        }
        finally
        {
            Paths.Roaming = originalRoaming;
            Paths.Local = originalLocal;
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpeakerRedoDeterminesTheExportedTranscriptAndRequestsFinalNotesOnce(bool redoFails)
    {
        var root = Directory.CreateTempSubdirectory("huiyi-stop-redo-export-");
        var store = new SessionStore(root.CreateSubdirectory("sessions").FullName);
        var group = store.CreateGroup("Test project");
        var exports = root.CreateSubdirectory("exports").FullName;
        store.SetGroupExportBinding(group.Id, new(exports, MeetingDraft.Transcript | MeetingDraft.Notes));
        var provider = new AiProvider { Id = Guid.NewGuid().ToString("N"), Preset = "custom", BaseUrl = "https://example.test/v1", Model = "test" };
        Assert.True(AIKey.Save(provider.Id, "synthetic-test-key"));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var handler = new NotesResponse();
        using var http = AiClient.CreateDefaultHttpClient(handler);
        var ai = new AiClient(http) { Provider = () => provider };
        var notes = new NotesEngine(ai, store) { Language = () => "English" };
        using var listen = new ListenEngine(new UnusedRecognizer(), new ModelStore(root.CreateSubdirectory("models").FullName));
        var settings = new AppSettings { KeepAudio = true, RedoSpeakers = true, SpeakerVoices = true, TranslationOn = false };
        var controller = new MeetingController(settings, store, new TranslationService(ai), notes, listen, () => ["en"])
        {
            RecordingSinkFactory = id => new FinishedTestTrack(Path.Combine(root.FullName, id + ".wav")),
            ArchiveAudio = (id, tracks) =>
            {
                // The capture is silent. Let shutdown return the recognizer before the real redo gate checks it.
                if (!SpinWait.SpinUntil(() => listen.Completion.IsCompletedSuccessfully, TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return store.WriteRecordingArchive(id, tracks, (stage, source) =>
                {
                    var archive = Path.Combine(stage, "audio.wav");
                    File.Copy(source[0]!, archive);
                    return archive;
                });
            },
            Redo = (_, _, _) =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                if (redoFails) throw new IOException("Simulated redo failure");
                return new MeetingRedo.Plan(new()
                {
                    ["first"] = [new(0, 1, "Effective draft starts here.", "en", 0), new(1, 2, "Second split.", "en", 0)],
                }, 0, 1);
            },
        };
        try
        {
            controller.Start(new SilentSource(), group.Id);
            var id = controller.SessionId!;
            store.Mutate(id, s =>
            {
                s.Title = "Redo verification";
                s.Lines = Enumerable.Range(0, 4).Select(i => new TranscriptLine
                {
                    Id = i == 0 ? "first" : i.ToString(), Src = i == 0 ? "Captured draft starts here." : $"Captured line {i}.",
                    T = i * 2, End = i * 2 + 2, SrcLang = "en", Voice = 0,
                }).ToList();
            });
            controller.Stop();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(store.IsTranscriptEndingPending(id));
            await notes.Update(id, final: true).WaitAsync(TimeSpan.FromSeconds(5)); // Manual Generate during the redo.
            Assert.Empty(handler.Prompts);
            Assert.Empty(Directory.GetFiles(exports, "*.md", SearchOption.AllDirectories));
            Assert.Equal("Captured draft starts here.", new SessionStore(Path.Combine(root.FullName, "sessions")).Get(id)!.Lines[0].Src);
            release.Set();
            await controller.WaitPostProcessAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await notes.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await store.WaitGroupExportsAsync();
            var effective = redoFails ? "Captured draft starts here." : "Effective draft starts here.";
            var prompt = Assert.Single(handler.Prompts);
            Assert.Contains(effective, prompt);
            Assert.Contains(effective, File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(exports, "Transcript"), "*.md"))));
            Assert.Contains("Summary from the effective transcript", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(exports, "Notes"), "*.md"))));
            Assert.Equal(effective, new SessionStore(Path.Combine(root.FullName, "sessions")).Get(id)!.Lines[0].Src);
        }
        finally
        {
            release.Set();
            controller.Stop();
            await controller.WaitPostProcessAsync();
            await notes.WaitIdleAsync();
            AIKey.Remove(provider.Id);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DelayedLineRefinementFinishesBeforeTranscriptExportWithoutHoldingUpStop()
    {
        var root = Directory.CreateTempSubdirectory("huiyi-stop-refine-export-");
        var sessions = root.CreateSubdirectory("sessions").FullName;
        var store = new SessionStore(sessions);
        var group = store.CreateGroup("Test project");
        var exports = root.CreateSubdirectory("exports").FullName;
        store.SetGroupExportBinding(group.Id, new(exports, MeetingDraft.Transcript));
        using var listen = new ListenEngine(new UnusedRecognizer(), new ModelStore(root.CreateSubdirectory("models").FullName));
        var ai = new AiClient();
        var notes = new NotesEngine(ai, store);
        var controller = new MeetingController(new AppSettings { TranslationOn = false }, store, new TranslationService(ai), notes, listen, () => ["en"]);
        var response = new TaskCompletionSource<Recognized?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            controller.Start(new SilentSource(), project: group.Id, refinement: (_, _) => response.Task);
            var id = controller.SessionId!;
            var final = typeof(MeetingController).GetMethod("OnFinal", BindingFlags.Instance | BindingFlags.NonPublic)!;
            final.Invoke(controller, [new HeardSegment("Preliminary words", "en", 0, 1, false, Samples: new float[16000])]);
            controller.Stop();
            Assert.True(store.IsTranscriptEndingPending(id));
            Assert.Equal("Preliminary words", Assert.Single(new SessionStore(sessions).Get(id)!.Lines).Src);
            Assert.Empty(Directory.GetFiles(exports));
            response.SetResult(new Recognized("Refined words", "en"));
            await controller.WaitPostProcessAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await notes.WaitIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await store.WaitGroupExportsAsync();
            Assert.False(store.IsTranscriptEndingPending(id));
            Assert.Equal("Refined words", Assert.Single(new SessionStore(sessions).Get(id)!.Lines).Src);
            var markdown = File.ReadAllText(Assert.Single(Directory.GetFiles(exports, "*.md")));
            Assert.Contains("Refined words", markdown);
            Assert.DoesNotContain("Preliminary words", markdown);
        }
        finally
        {
            response.TrySetResult(null);
            controller.Stop();
            await controller.WaitPostProcessAsync();
            await notes.WaitIdleAsync();
            root.Delete(recursive: true);
        }
    }

    private sealed class FinishedTestTrack : MeetingController.IRecordingSink
    {
        public string?[] Paths { get; }
        public FinishedTestTrack(string path)
        {
            Paths = [path, null];
            using var wav = new Pcm16WavWriter(path);
            wav.Write(new float[16000 * 8]);
        }
        public void Write(int channel, float[] samples) { }
        public void Dispose() { }
    }

    private sealed class NotesResponse : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Prompts { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Prompts.Enqueue(JsonNode.Parse(body)!["messages"]![0]!["content"]!.GetValue<string>());
            const string notes = "{\"summary\":\"Summary from the effective transcript\",\"topics\":[]}";
            var response = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = notes }, finish_reason = "stop" } } });
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }

    private sealed class UnusedRecognizer : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => default;
        public Recognized Recognize(float[] samples) => throw new InvalidOperationException("No audio should be recognized in this test.");
        public void Dispose() { }
    }

    private sealed class SilentSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public void Push(float[] samples) => Samples?.Invoke(samples);
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedConfirmationOnlyStopsItsOwnListeningRun(bool resumeSameMeeting)
    {
        var root = Path.Combine(Path.GetTempPath(), "huiyi-stop-" + Guid.NewGuid());
        var previousLocal = Paths.Local;
        Paths.Local = root;
        try
        {
            var store = new SessionStore(Path.Combine(root, "sessions"));
            var ai = new AiClient();
            using var listen = new ListenEngine(new UnusedRecognizer(), new ModelStore(Path.Combine(root, "models")));
            var meeting = new MeetingController(new AppSettings(), store, new TranslationService(ai),
                new NotesEngine(ai, store), listen, () => ["zh-CN"]);

            meeting.Start(new SilentSource());
            var firstRun = Assert.IsAssignableFrom<object>(meeting.ListeningRun);
            var firstId = Assert.IsType<string>(meeting.SessionId);
            store.Mutate(firstId, s => s.Lines.Add(new TranscriptLine { Id = "synthetic", Src = "合成测试文本。" }));
            meeting.Stop();
            Assert.False(meeting.TryStop(firstRun));
            await listen.StopCompletion.WaitAsync(TimeSpan.FromSeconds(5));

            meeting.Start(new SilentSource(), resumeSessionId: resumeSameMeeting ? firstId : null);
            try
            {
                var currentId = Assert.IsType<string>(meeting.SessionId);
                Assert.Equal(resumeSameMeeting, currentId == firstId);
                var currentRun = Assert.IsAssignableFrom<object>(meeting.ListeningRun);
                var states = 0;
                meeting.StateChanged += () => states++;
                Assert.False(meeting.TryStop(firstRun));
                Assert.Equal(currentId, meeting.SessionId);
                Assert.Equal(0, states);

                Assert.True(meeting.TryStop(currentRun));
                Assert.False(meeting.IsListening);
                Assert.Equal(1, states);
            }
            finally { meeting.Stop(); }
        }
        finally
        {
            Paths.Local = previousLocal;
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ShutdownWaitsForQueuedRecordingArchive()
    {
        var root = Directory.CreateTempSubdirectory("huiyi-archive-stop-").FullName;
        var previousLocal = Paths.Local;
        Paths.Local = root;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var save = new ManualResetEventSlim();
        Task? waitForArchive = null;
        try
        {
            var store = new SessionStore(Path.Combine(root, "sessions"));
            var ai = new AiClient();
            using var listen = new ListenEngine(new UnusedRecognizer(), new ModelStore(Path.Combine(root, "models")));
            var meeting = new MeetingController(new AppSettings { KeepAudio = true }, store, new TranslationService(ai),
                new NotesEngine(ai, store), listen, () => ["zh-CN"])
            {
                ArchiveAudio = (id, paths) =>
                {
                    started.SetResult();
                    save.Wait(TimeSpan.FromSeconds(20));
                    var archive = Path.Combine(store.SessionFolder(id), "audio.wav");
                    File.Copy(paths[0]!, archive);
                    return archive;
                },
            };

            var source = new SilentSource();
            meeting.Start(source);
            var sessionId = Assert.IsType<string>(meeting.SessionId);
            store.Mutate(sessionId, s => s.Lines.Add(new TranscriptLine { Id = "synthetic", Src = "合成测试文本。" }));
            source.Push([0.1f, 0.2f]);
            meeting.Stop();

            // Replacing the controller does not lose the already queued archive.
            waitForArchive = Task.Run(store.WaitRecordingArchives);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<TimeoutException>(() => waitForArchive.WaitAsync(TimeSpan.FromMilliseconds(100)));
            save.Set();
            await waitForArchive.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(store.Get(sessionId)?.HasAudio);
            await meeting.WaitPostProcessAsync();
        }
        finally
        {
            save.Set();
            if (waitForArchive != null) await waitForArchive.WaitAsync(TimeSpan.FromSeconds(10));
            Paths.Local = previousLocal;
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticSpeakerReviewDoesNotOverwriteAnExplicitMerge(bool mergeLive)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var root = Directory.CreateTempSubdirectory("huiyi-merge-review-").FullName;
        var previousLocal = Paths.Local;
        Paths.Local = root;
        try
        {
            var store = new SessionStore(Path.Combine(root, "sessions"));
            var ai = new AiClient();
            using var listen = new ListenEngine(new UnusedRecognizer(), new ModelStore(Path.Combine(root, "models")));
            var meeting = new MeetingController(new AppSettings(), store, new TranslationService(ai),
                new NotesEngine(ai, store), listen, () => ["zh-CN"]);
            meeting.Redo = (_, _, _) =>
            {
                started.Set();
                if (!release.Wait(TimeSpan.FromSeconds(15))) return null;
                return new(new() { ["0"] = [new(0, 1, "测试逐字稿。", "zh-CN", 20)] }, 1, 0);
            };
            var source = new SilentSource();
            meeting.Start(source);
            var id = meeting.SessionId!;
            try
            {
                store.Mutate(id, s => s.Lines = Enumerable.Range(0, 4).Select(i => new TranscriptLine
                {
                    Id = i.ToString(), Src = "测试逐字稿。", Voice = i == 0 ? 20 : 10,
                }).ToList());
                source.Push(new float[Recognizer.SampleRate]);
                if (mergeLive)
                {
                    Assert.True(meeting.MergeLiveVoices(id, 20, 10));
                    Assert.False(store.CanUndoVoiceMerge(id));
                }
                meeting.Stop();
                if (!mergeLive)
                {
                    Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
                    Assert.True(store.MergeArchivedVoices(id, 20, 10));
                }
            }
            finally
            {
                release.Set();
                meeting.Stop();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await meeting.WaitPostProcessAsync(timeout.Token);
            }
            Assert.Equal(!mergeLive, started.IsSet);
            Assert.Equal(!mergeLive, store.CanUndoVoiceMerge(id));
            Assert.All(store.Snapshot(id)!.Lines, line => Assert.Equal(10, line.Voice));
        }
        finally
        {
            Paths.Local = previousLocal;
            Directory.Delete(root, true);
        }
    }
}
