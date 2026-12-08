using System.Reflection;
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

            // Seed the real store and controller without opening a capture device or loading VAD.
            string Begin()
            {
                var session = store.Begin();
                store.Mutate(session.Id, s => s.Lines.Add(new TranscriptLine { Src = "合成测试记录", SrcLang = "zh" }));
                typeof(MeetingController).GetProperty(nameof(MeetingController.SessionId))!.SetValue(controller, session.Id);
                typeof(MeetingController).GetField("lastStartedSessionId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(controller, session.Id);
                typeof(MeetingController).GetField("partial", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(controller, "");
                return session.Id;
            }

            var first = Begin();
            partial.Invoke(controller, ["旧场原文", "zh"]);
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
            var delayedTimer = Task.Run(() => tick.Invoke(controller, [watch, first]));
            string next;
            try
            {
                Assert.True(timerEntered.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(controller.TryStop(first));
                var firstClear = frames[^1];
                Assert.True(firstClear.Ended);
                Assert.Equal(first, firstClear.SessionId);
                Assert.True(controller.AcceptsSubtitle(firstClear));
                next = Begin();
                partial.Invoke(controller, ["新场原文", "zh"]);
                var nextFrame = frames[^1];
                Assert.Equal(next, nextFrame.SessionId);
                Assert.True(controller.AcceptsSubtitle(nextFrame));
                Assert.False(controller.AcceptsSubtitle(firstFrame));
                Assert.False(controller.AcceptsSubtitle(firstClear));
                Assert.False(controller.TryStop(first));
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
            Assert.True(controller.TryStop(next));
            Assert.True(controller.AcceptsSubtitle(frames[^1]));
            Assert.Equal(next, frames[^1].SessionId);
            Assert.False(controller.TryStop(next));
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

    private sealed class UnusedRecognizer : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => default;
        public Recognized Recognize(float[] samples) => throw new InvalidOperationException("No audio should be recognized in this test.");
        public void Dispose() { }
    }
}
