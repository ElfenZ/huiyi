using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HuiYi.Audio;
using HuiYi.Speech;
using static HuiYi.Tests.TimedSegmentConsumerTests;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    private const int StreamRate = Recognizer.SampleRate;
    private static readonly TimeSpan StreamTestLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StreamReplyBudget = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task StreamUsesConfiguredWireAndClocksAndKeepsIdleSocketAlive()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var hints = new SpeechVocabulary([new() { Text = "会译" }], text => (text, []), "en");
        const long origin = 3 * StreamRate;
        var stream = new SonioxStreamClient(recognizer, origin, () => hints, () => ["旧行", "最近一句"]);
        try
        {
            using var wire = await LiveWire.Accept(listener);
            var cfg = wire.Start;
            Assert.Equal("stt-rt-v6", cfg.GetProperty("model").GetString());
            Assert.Equal("pcm_s16le", cfg.GetProperty("audio_format").GetString());
            Assert.Equal(StreamRate, cfg.GetProperty("sample_rate").GetInt32());
            Assert.Equal(1, cfg.GetProperty("num_channels").GetInt32());
            Assert.Equal("en", cfg.GetProperty("language_hints")[0].GetString());
            Assert.True(cfg.GetProperty("enable_language_identification").GetBoolean());
            foreach (var key in new[] { "api_key", "enable_endpoint_detection", "enable_speaker_diarization", "translation", "enable_reconnect" })
                Assert.False(cfg.TryGetProperty(key, out _));
            var context = cfg.GetProperty("context");
            Assert.Equal("会译", context.GetProperty("terms")[0].GetString());
            Assert.Equal("旧行\n最近一句", context.GetProperty("text").GetString());
            Assert.False(context.TryGetProperty("translation_terms", out _));
            Assert.Equal("ping", await wire.Control());
            Assert.Equal(1, wire.LastControl.GetProperty("id").GetInt32());
            Assert.Equal(0, wire.AudioBytes); // No samples are invented for a silent capture device.
            await Send(wire.Socket, """{"type":"pong","id":1}""");

            stream.Feed(origin, new float[2 * StreamRate]);
            var first = Task.Run(() => stream.ReadSegment(new(origin + 1600, origin + StreamRate,
                NextStart: origin + 1600 * 16), StreamReplyBudget, default));
            Assert.Equal("finalize", await wire.Control());
            Assert.Equal(4 * StreamRate, wire.AudioBytes);
            await Send(wire.Socket, """
                {"final_audio_proc_ms":2000,"total_audio_proc_ms":2000,"tokens":[
                  {"text":"lead ","is_final":true,"start_ms":50,"end_ms":150,"language":"en"},
                  {"text":"before","is_final":true,"start_ms":500,"end_ms":650,"language":"en"},
                  {"text":" gap","is_final":true,"start_ms":1100,"end_ms":1150,"language":"en"},
                  {"text":"near ","is_final":true,"start_ms":1400,"end_ms":1450,"language":"en"},
                  {"text":"next","is_final":true,"start_ms":1700,"end_ms":1800,"language":"en"},
                  {"text":"trailing","is_final":true,"start_ms":2300,"end_ms":2350,"language":"en"},
                  {"text":"draft","is_final":false,"start_ms":600,"end_ms":630}]}
                """);
            Assert.False(first.IsCompleted); // Watermarks and final words alone are not a finalize acknowledgement.
            await wire.Marker(2000);
            var recognized = (await first).Result!;
            Assert.Equal("lead before gap", recognized.Text);
            Assert.Equal("en", recognized.Lang);
            Assert.Equal(new[] { -.05f, .4f, 1f }, recognized.Times);

            var second = stream.ReadSegment(new(origin + 1600 * 16, origin + 1900 * 16,
                PreviousEnd: origin + StreamRate), StreamReplyBudget, default);
            Assert.Equal("near next", second.Result?.Text); // Same <fin>, with the nearer side of the gap.
            Assert.Equal(1, stream.UnassignedTokens);
            stream.Close();
            await wire.Finish();
            Assert.Null((await stream.Completion.WaitAsync(StreamTestLimit)).Failure);
        }
        finally { stream.Abort(); await stream.Completion.WaitAsync(StreamTestLimit); }
    }

    [Fact]
    public async Task CloseWordsShareRateLimitedFenceAndFinAloneConfirmsEvenAnEmptyAnswer()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var stream = new SonioxStreamClient(recognizer, 0, null, null);
        try
        {
            using var wire = await LiveWire.Accept(listener);
            var normalBudget = TimeSpan.FromMilliseconds(850);
            stream.Feed(0, new float[16000]);
            var empty = Task.Run(() => stream.ReadSegment(new(0, 16000, NextStart: 16000), normalBudget, default));
            Assert.Equal("finalize", await wire.Control());
            var spacing = Stopwatch.StartNew();
            await wire.Marker(999); // One frame's rounding cannot invalidate a matching <fin>.
            Assert.Equal("", (await empty).Result?.Text);

            stream.Feed(16000, new float[4000]);
            var first = Task.Run(() => stream.ReadSegment(new(16000, 20000, 16000, 21600), normalBudget, default));
            // This next utterance is captured while the first waits for the one-second send slot.
            await Task.Delay(120);
            stream.Feed(20000, new float[7200]);
            Assert.Equal("finalize", await wire.Control());
            Assert.InRange(spacing.Elapsed, TimeSpan.FromMilliseconds(950), StreamTestLimit);
            await Send(wire.Socket, """
                {"final_audio_proc_ms":1500,"total_audio_proc_ms":1500,"tokens":[
                 {"text":"first","is_final":true,"start_ms":1100,"end_ms":1190},
                 {"text":"second","is_final":true,"start_ms":1400,"end_ms":1470},
                 {"text":"<fin>","is_final":true}]}
                """);
            Assert.Equal("first", (await first).Result?.Text);
            var second = stream.ReadSegment(new(21600, 27200, 20000), normalBudget, default);
            Assert.Equal("second", second.Result?.Text);
            stream.Close();
            await wire.Finish(); // The only remaining command is the terminal finalize, followed by EOF.
            Assert.Null((await stream.Completion.WaitAsync(StreamTestLimit)).Failure);
        }
        finally { stream.Abort(); await stream.Completion.WaitAsync(StreamTestLimit); }
    }

    [Fact]
    public async Task MissingMarkerDoesNotRetireNextSegmentsTokensWhenItReusesTheFence()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var stream = new SonioxStreamClient(recognizer, 0, null, null);
        try
        {
            using var wire = await LiveWire.Accept(listener);
            stream.Feed(0, new float[32000]);
            var a = Task.Run(() => stream.ReadSegment(new(0, 12000, NextStart: 16000), TimeSpan.FromMilliseconds(350), default));
            Assert.Equal("finalize", await wire.Control());
            await Send(wire.Socket, """{"final_audio_proc_ms":2000,"total_audio_proc_ms":2000,"tokens":[]}""");
            Assert.True((await a).TimedOut); // With no <fin>, the advanced watermark does not suffice.
            stream.DiscardThrough(12000);
            var b = Task.Run(() => stream.ReadSegment(new(16000, 28000, 12000), StreamReplyBudget, default));
            await wire.Marker(2000, "both streams through here", 1200);
            Assert.Equal("both streams through here", (await b).Result?.Text);
            stream.Close();
            await wire.Finish(); // No additional live finalize was needed for B.
            await stream.Completion.WaitAsync(StreamTestLimit);
        }
        finally { stream.Abort(); await stream.Completion.WaitAsync(StreamTestLimit); }
    }

    [Fact]
    public async Task StrayMarkerWithLaggingWatermarkCannotConfirmALaterEmptyAnswer()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var stream = new SonioxStreamClient(recognizer, 0, null, null);
        try
        {
            using var wire = await LiveWire.Accept(listener);
            stream.Feed(0, new float[16000]);
            var a = Task.Run(() => stream.ReadSegment(new(0, 16000, NextStart: 16000), StreamReplyBudget, default));
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(1000, "first", 200);
            Assert.Equal("first", (await a).Result?.Text);
            stream.Feed(16000, new float[16000]);
            var b = Task.Run(() => stream.ReadSegment(new(16000, 32000, 16000), StreamReplyBudget, default));
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(1000); // Extra marker referring to the earlier fence.
            await wire.Marker(1749); // One millisecond below this fence's 250 ms allowance.
            await wire.Marker(1750, "second", 1200);
            Assert.Equal("second", (await b).Result?.Text);
            stream.Close();
            await wire.Finish();
            await stream.Completion.WaitAsync(StreamTestLimit);
        }
        finally { stream.Abort(); await stream.Completion.WaitAsync(StreamTestLimit); }
    }

    [Fact]
    public async Task TerminalReplySettlesAnUnansweredLiveFenceAndKeepsBothUnassignedShortPhrases()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var session = new SonioxStreamClient(recognizer, 0, null, null);
        try
        {
            using var wire = await LiveWire.Accept(listener);
            session.Feed(0, new float[2 * StreamRate]);
            var owned = Task.Run(() => session.ReadSegment(new(12800, 24000), StreamReplyBudget, default));
            Assert.Equal("finalize", await wire.Control()); // The worker was already waiting on the live fence.
            session.Close();
            Assert.Equal("finalize", await wire.Control());
            Assert.Equal("", await wire.Control());
            await Send(wire.Socket, """
                {"finished":true,"final_audio_proc_ms":2000,"tokens":[
                  {"text":"short before","is_final":true,"start_ms":250,"end_ms":300},
                  {"text":"local VAD span","is_final":true,"start_ms":900,"end_ms":1200},
                  {"text":"short after","is_final":true,"start_ms":1900,"end_ms":1950}]}
                """);
            Assert.Equal("local VAD span", (await owned).Result?.Text);
            Assert.Null((await session.Completion.WaitAsync(StreamTestLimit)).Failure);
            Assert.True(session.TryTakeRemainingTail(2 * StreamRate, out var unassigned));
            Assert.Equal(new[] { "short before", "short after" }, unassigned.Select(line => line.Result.Text));
            Assert.True(session.TryTakeRemainingTail(2 * StreamRate, out var taken));
            Assert.Empty(taken);
        }
        finally { session.Abort(); await session.Completion.WaitAsync(StreamTestLimit); }
    }

    [Fact]
    public async Task SilenceOnTheWireTriggersKeepaliveTimeoutAndUntimedFinalExitsImmediately()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var halfOpen = new SonioxStreamClient(recognizer, 0, null, null, keepAlive: TimeSpan.FromMilliseconds(100));
        using (var wire = await LiveWire.Accept(listener))
        {
            Assert.Equal("ping", await wire.Control());
            Assert.Equal("ping", await wire.Control());
            Assert.Equal("keepalive_timeout", (await halfOpen.Completion.WaitAsync(StreamTestLimit)).Failure?.Kind);
        }
        var untimed = new SonioxStreamClient(recognizer, 0, null, null);
        using var next = await LiveWire.Accept(listener);
        await Send(next.Socket, """{"tokens":[{"text":"invalid clock","is_final":true}]}""");
        var exit = await untimed.Completion.WaitAsync(StreamTestLimit);
        Assert.Equal("untimed_token", exit.Failure?.Kind);
        Assert.False(exit.Failure!.Retryable);
        Assert.Equal(1, untimed.UnassignedTokens);
    }

    [Fact]
    public void StreamContextKeepsBoundedUtf8WithRoomForRecentLines()
    {
        var vocabulary = new SpeechVocabulary(Enumerable.Range(0, 400).Select(i => new GlossaryTerm
        {
            Text = $"工单{i}：{new string('字', 20)}"
        }).ToArray(), text => (text, []), "zh-CN");
        var recent = Enumerable.Range(0, 7).Select(i => $"第{i}行" + new string('文', 120)).ToArray();
        var context = SonioxContext.ForStream(vocabulary, null, recent)!;
        Assert.NotEmpty(context.Terms);
        Assert.Contains("第6行", context.Text);
        Assert.DoesNotContain("第1行", context.Text);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(context, SonioxContext.StreamJson).Length, 1, 7800);
    }

    [VadFact]
    public async Task ContinuousFinalKeepsVocabularyFixAndDisabledSettingUsesOriginalClipWire()
    {
        Assert.False(new AppSettings().SonioxContinuousStream);
        Assert.False(JsonSerializer.Deserialize<AppSettings>("{}")!.SonioxContinuousStream);
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        var source = new StreamSource();
        var glossary = new SpeechVocabulary([new() { Text = "会译" }], value =>
            (value.Replace("会议", "会译"), [new TermFix("会议", "会译", 0)]), "zh-CN");
        engine.Start(source, () => glossary, recording: null, continuousSoniox: true);
        Task<HttpListenerContext> nextConnection;
        using (var wire = await LiveWire.Accept(listener))
        {
            source.Speech();
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(wire.ReceivedMs, "会议", 800, language: "zh");
            await Until(() => finals.Count == 1);
            var corrected = Assert.Single(finals);
            Assert.Equal("会译", corrected.Text);
            var fix = Assert.Single(corrected.Fixes!);
            Assert.Equal(("会议", "会译"), (fix.From, fix.To));
            Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
            nextConnection = listener.GetContextAsync();
            source.Speech();
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(wire.ReceivedMs); // A confirmed empty segment must not open a second connection.
            engine.Stop();
            await wire.Finish();
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            Assert.False(nextConnection.IsCompleted);
            Assert.Single(finals);
        }

        var partials = new ConcurrentQueue<string>();
        engine.Partial += (text, _) => partials.Enqueue(text);
        var next = new StreamSource();
        engine.Start(next, () => glossary);
        Assert.False(engine.UsesSonioxContinuousStream);
        Assert.False(nextConnection.IsCompleted);
        next.Speech();
        var request = await nextConnection.WaitAsync(StreamTestLimit);
        using var clip = await LiveWire.Accept(request);
        Assert.Equal("", await clip.Control()); // Same empty-text finish on one connection per VAD segment; no manual finalize.
        Assert.Equal("会译", clip.Start.GetProperty("context").GetProperty("terms")[0].GetString());
        await SendDraft(clip, "逐段路径不显示这段草稿");
        await clip.SegmentedResult("会议");
        await Until(() => finals.Count == 2);
        Assert.Empty(partials);
        Assert.Equal("会译", finals.Last().Text);
        Assert.Single(finals.Last().Fixes!);
        engine.Stop();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task ThreeConsecutiveUnacknowledgedSegmentsRetireOnlyTheContinuousPath()
    {
        using var listener = Listen(out var endpoint);
        using var fallback = new Local();
        using var recognizer = Soniox(endpoint, fallback);
        var cooldown = TimeSpan.FromSeconds(5);
        using var engine = new ListenEngine(recognizer, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")))
            { SonioxCooldown = cooldown };
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        var source = new StreamSource();
        engine.Start(source, null, recording: null, continuousSoniox: true);
        using var live = await LiveWire.Accept(listener);
        var incoming = listener.GetContextAsync();
        for (var i = 0; i < 3; i++)
        {
            source.Speech();
            Assert.Equal("finalize", await live.Control(answerPing: true));
            if (i > 0) await live.Marker(live.ReceivedMs - 4000); // Late marker belongs to the previous request.
            var count = i + 1;
            await Until(() => finals.Count == count);
            Assert.False(incoming.IsCompleted); // The original socket already received these samples.
        }
        Assert.Equal(3, fallback.Count);
        Assert.All(finals, line => Assert.Equal("local", line.Text));
        var terminal = live.Finish();
        // Place the entire new VAD window, including its lookback, outside the old socket's clock.
        source.Silence(60);
        source.Speech(); // Brand-new audio captured while no continuous socket was accepting it.
        using (var clip = await LiveWire.Accept(await incoming.WaitAsync(StreamTestLimit)))
        {
            Assert.Equal("", await clip.Control());
            Assert.InRange(clip.ReceivedMs, 1000, 3000);
            await Send(clip.Socket, """{"error_code":401,"error_type":"unauthenticated"}""");
        }
        await Until(() => finals.Count == 4);
        Assert.Equal(4, fallback.Count);
        Assert.Equal("local", finals.Last().Text);
        await terminal;
        engine.SetPaused(true);
        var opening = listener.GetContextAsync();
        await Task.Delay(cooldown + TimeSpan.FromMilliseconds(200)); // Cooldown ends while paused, without connecting.
        Assert.False(opening.IsCompleted);
        engine.SetPaused(false);
        using var recovered = await LiveWire.Accept(await opening.WaitAsync(StreamTestLimit));
        source.Silence(60);
        source.Speech();
        Assert.Equal("finalize", await recovered.Control());
        await recovered.Marker(recovered.ReceivedMs, "after cooldown", 1400);
        await Until(() => finals.Count == 5);
        Assert.Equal("after cooldown", finals.Last().Text);
        engine.Stop();
        await recovered.Finish();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task ConcurrentLimitAtUpgradeRetiresTheStreamAndKeepsTheOriginalDecoder()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var notices = new ConcurrentQueue<string>();
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Failed += notices.Enqueue;
        engine.Final += finals.Enqueue;
        var source = new StreamSource();
        engine.Start(source, null, recording: null, continuousSoniox: true);
        var rejected = await listener.GetContextAsync().WaitAsync(StreamTestLimit);
        rejected.Response.StatusCode = 429;
        rejected.Response.Close();
        await Until(() => notices.Count == 1);
        source.Speech();
        using var clip = await LiveWire.Accept(listener);
        Assert.Equal("", await clip.Control());
        await clip.SegmentedResult("from clip");
        await Until(() => finals.Count == 1);
        Assert.Equal("from clip", Assert.Single(finals).Text);
        Assert.Single(notices);
        engine.Stop();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task LostMicrophoneDoesNotReconnectWhenItsCooldownExpiresUntilAudioReturns()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = new ListenEngine(recognizer, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")))
            { SonioxCooldown = TimeSpan.FromMilliseconds(500) };
        var notices = new ConcurrentQueue<string>();
        engine.Failed += notices.Enqueue;
        var mic = new StreamSource();
        // The pc source is a file fixture and therefore has no continuous socket.
        engine.Start(new BothEnds(new StreamSource(canWait: true), mic), null, recording: null, continuousSoniox: true);
        var rejection = await listener.GetContextAsync().WaitAsync(StreamTestLimit);
        rejection.Response.StatusCode = 429;
        rejection.Response.Close();
        await Until(() => notices.Count == 1);
        mic.Fail();
        var recovery = listener.GetContextAsync();
        await Task.Delay(850);
        Assert.False(recovery.IsCompleted);
        mic.Silence(1);
        using var live = await LiveWire.Accept(await recovery.WaitAsync(StreamTestLimit));
        engine.Stop();
        await live.Finish();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
        Assert.Equal(320, live.AudioBytes);
    }

    [VadFact]
    public async Task RepeatedUnassignedTokensCloseTheStreamAfterFiveSegments()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        var source = new StreamSource();
        engine.Start(source, null, recording: null, continuousSoniox: true);
        using var live = await LiveWire.Accept(listener);
        for (var i = 0; i < 6; i++)
        {
            source.Speech();
            Assert.Equal("finalize", await live.Control(answerPing: true));
            if (i != 0) await Send(live.Socket, """{"tokens":[{"text":"late","is_final":true,"start_ms":800,"end_ms":900}]}""");
            await live.Marker(live.ReceivedMs, "speech", i * 4000 + 800);
            var expected = i + 1;
            await Until(() => finals.Count >= expected);
        }
        await live.Finish();
        Assert.Equal(6, finals.Count);
        engine.Stop();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task DisconnectedSpanReportsTheGapWithoutResendingAndReplacementUsesItsOwnSampleOrigin()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var source = new StreamSource();
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        var partials = new ConcurrentQueue<string>();
        var notices = new ConcurrentQueue<string>();
        engine.Partial += (text, _) => partials.Enqueue(text);
        engine.Failed += notices.Enqueue;
        engine.Start(source, null, recording: null, continuousSoniox: true, recentTranscript: () => finals.Select(f => f.Text).ToArray());
        using (var dead = await LiveWire.Accept(listener))
        {
            source.Speech(silence: false);
            await SendDraft(dead, "断线前的草稿");
            await PumpDraft(() => partials.LastOrDefault() == "断线前的草稿", source);
            source.Silence(200);
            Assert.Equal("finalize", await dead.Control());
            dead.Socket.Abort();
        }
        await Until(() => notices.Count == 1 && partials.LastOrDefault() == "");
        Assert.Contains(HuiYi.Localization.L.T("这段音频可能未转写。"), Assert.Single(notices));
        Assert.Equal(new[] { "断线前的草稿", "" }, partials);
        Assert.Empty(finals);
        // The next connection must be the replacement stream, never a clip retry of the missing span.
        using (var replacement = await LiveWire.Accept(listener))
        {
            Assert.False(replacement.Start.TryGetProperty("context", out _));
            source.Silence(60); // Keep Silero's speech lookback wholly inside the replacement interval.
            source.Speech();
            Assert.Equal("finalize", await replacement.Control());
            Assert.InRange(replacement.ReceivedMs, 2500, 4600); // No audio from the dead socket was replayed.
            await replacement.Marker(replacement.ReceivedMs, "new stream", 1400);
            await Until(() => finals.Count == 1);
            Assert.Equal("new stream", Assert.Single(finals).Text);
            Assert.True(finals.Last().Start >= 4);
            engine.Stop();
            await replacement.Finish();
        }
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task MeetingPauseKeepsShortConfirmedTailWithoutResendingAndResumeReseeds()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var root = Directory.CreateTempSubdirectory("huiyi-soniox-live-");
        try
        {
            var store = new SessionStore(root.FullName);
            var ai = new AiClient();
            var settings = new AppSettings { SonioxContinuousStream = true, TranslationOn = false, SpeakerVoices = false, KeepAudio = false };
            var term = "first term";
            var controller = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), engine, () => ["en"])
            {
                SpeechVocabularyFor = (_, _) => new([new() { Text = term }], text => (text, []), "en"),
            };
            var finals = new ConcurrentQueue<HeardSegment>();
            engine.Final += finals.Enqueue;
            var source = new StreamSource();
            var meetingEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            controller.MeetingEnded += _ => meetingEnded.TrySetResult();
            controller.Start(source);
            var id = controller.SessionId!;
            try
            {
                using var live = await LiveWire.Accept(listener);
                Assert.Equal("first term", live.Start.GetProperty("context").GetProperty("terms")[0].GetString());
                source.Speech();
                Assert.Equal("finalize", await live.Control());
                await live.Marker(live.ReceivedMs, "first complete.", 800);
                await Until(() => finals.Count == 1);
                source.Push(Enumerable.Repeat(.25f, StreamRate / 10).ToArray()); // Shorter than Silero's minimum utterance.
                var next = listener.GetContextAsync();
                controller.SetPaused(true);
                Assert.Equal("finalize", await live.Control());
                Assert.Equal("", await live.Control());
                Assert.Equal(4100, live.ReceivedMs);
                await Send(live.Socket, """
                    {"finished":true,"final_audio_proc_ms":4100,"tokens":[
                    {"text":"first complete.","is_final":true,"start_ms":800,"end_ms":850},
                    {"text":"pause tail.","is_final":true,"start_ms":4010,"end_ms":4060},
                    {"text":"<fin>","is_final":true}]}
                    """);
                source.Speech(); // Capture callbacks that arrive while paused do not advance the clock.
                await Until(() => finals.Count == 2);
                Assert.False(next.IsCompleted);
                Assert.Equal("pause tail.", finals.Last().Text);
                Assert.Equal(4.01, finals.Last().Start, precision: 2);
                Assert.NotEmpty(finals.Last().Samples!);
                term = "new glossary term";
                controller.SetPaused(false);
                using var resumed = await LiveWire.Accept(await next.WaitAsync(StreamTestLimit));
                var seed = resumed.Start.GetProperty("context");
                Assert.Equal("new glossary term", seed.GetProperty("terms")[0].GetString());
                Assert.Equal("first complete.\npause tail.", seed.GetProperty("text").GetString());
                source.Speech();
                Assert.Equal("finalize", await resumed.Control());
                await resumed.Marker(resumed.ReceivedMs, "resumed speech.", 800);
                source.Speech(silence: false);
                controller.Stop();
                Assert.Equal("finalize", await resumed.Control());
                Assert.Equal("", await resumed.Control());
                // The healthy server can need >0.5 s after EOF. A live fence just went out, but
                // rate limiting must not consume the terminal response budget.
                await Task.Delay(850);
                await resumed.Marker(resumed.ReceivedMs, "done.", 4800, finished: true);
                await meetingEnded.Task.WaitAsync(StreamTestLimit);
                await engine.StopCompletion.WaitAsync(StreamTestLimit);
                Assert.Equal(new[] { "first complete.", "pause tail.", "resumed speech.", "done." }, store.Snapshot(id)!.Lines.Select(line => line.Src));
                Assert.Equal(4, finals.Count);
                var afterPause = finals.ElementAt(2);
                Assert.True(afterPause.StartsAfterPause);
                Assert.InRange(afterPause.Start, 4.1, 4.7);
                Assert.True(afterPause.InputEpoch > finals.First().InputEpoch);
            }
            finally { controller.Stop(); await engine.StopCompletion.WaitAsync(StreamTestLimit); await controller.WaitPostProcessAsync(); }
        }
        finally { root.Delete(true); }
    }

    [VadFact]
    public async Task UnconfirmedStopTailNeverResendsAndResumedMeetingEndIsVisibleToShutdown()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint, timeout: TimeSpan.FromSeconds(30));
        using var engine = StreamEngine(recognizer);
        var root = Directory.CreateTempSubdirectory("huiyi-soniox-stop-");
        try
        {
            var store = new SessionStore(root.FullName);
            var prior = store.Begin();
            store.Mutate(prior.Id, s => s.Lines.Add(new() { Src = "Before resuming", Speaker = "them" }));
            store.End();
            var ai = new AiClient();
            var settings = new AppSettings { SonioxContinuousStream = true, TranslationOn = false, SpeakerVoices = false, KeepAudio = false };
            var meeting = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), engine, () => ["en"]);
            var source = new StreamSource();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = new ConcurrentQueue<string>();
            meeting.MeetingEnded += _ => stopped.TrySetResult();
            meeting.Error += errors.Enqueue;
            meeting.Start(source, resumeSessionId: prior.Id); // A resumed meeting has no recording sink.
            using var live = await LiveWire.Accept(listener);
            source.Speech(silence: false);
            var watch = Stopwatch.StartNew();
            var nextConnection = listener.GetContextAsync();
            meeting.Stop();
            var persisted = store.WaitRecordingSavesAsync();
            Assert.False(persisted.IsCompleted);
            Assert.Equal("finalize", await live.Control());
            Assert.Equal("", await live.Control());
            // Leave the server unresponsive after EOF. Already submitted audio must never open a new clip.
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(nextConnection.IsCompleted);
            Assert.Contains(HuiYi.Localization.L.T("这段音频可能未转写。"), Assert.Single(errors));
            await persisted.WaitAsync(StreamTestLimit);
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(4));
            Assert.False(meeting.IsListening || meeting.IsStopping);
            store.Flush();
            var ended = new SessionStore(root.FullName).Snapshot(prior.Id)!;
            Assert.NotNull(ended.EndedAt);
            Assert.Equal("Before resuming", Assert.Single(ended.Lines).Src);
            meeting.Start(new StreamSource());
            using var next = await LiveWire.Accept(await nextConnection.WaitAsync(StreamTestLimit));
            meeting.Stop();
            await next.Finish();
            await store.WaitRecordingSavesAsync().WaitAsync(StreamTestLimit);
        }
        finally { root.Delete(true); }
    }

    [VadFact]
    public async Task FileModeRemainsSegmentedEvenWhenTheSettingIsOn()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var source = new StreamSource(canWait: true);
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        engine.Start(source, null, recording: null, continuousSoniox: true);
        Assert.False(engine.UsesSonioxContinuousStream);
        var next = listener.GetContextAsync();
        Assert.False(next.IsCompleted);
        source.Speech();
        using var clip = await LiveWire.Accept(await next.WaitAsync(StreamTestLimit));
        Assert.Equal("", await clip.Control());
        await clip.SegmentedResult("from file");
        await Until(() => finals.Count == 1);
        Assert.Equal("from file", Assert.Single(finals).Text);
        engine.Stop();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task RetryBackoffSurvivesFailedUpgradesAndIdleVadRollsTheConnection()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = new ListenEngine(recognizer, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")))
            { SonioxRollAge = TimeSpan.FromSeconds(1) };
        var source = new StreamSource();
        engine.Start(source, null, recording: null, continuousSoniox: true);
        var attempts = Stopwatch.StartNew();
        for (var i = 0; i < 2; i++)
        {
            var failure = await listener.GetContextAsync().WaitAsync(StreamTestLimit);
            failure.Response.StatusCode = 503;
            failure.Response.Close();
        }
        using var live = await LiveWire.Accept(listener);
        Assert.True(attempts.Elapsed >= TimeSpan.FromSeconds(2));
        await live.Finish(); // Simulated 299 minutes reached while VAD is idle.
        using var rolled = await LiveWire.Accept(listener);
        engine.Stop();
        await rolled.Finish();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task TwoChannelsUseIndependentStreamsAndBoundedStopAllowsNextStart()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var echo = new Local();
        using var engine = StreamEngine(recognizer, echo);
        var signals = new ConcurrentQueue<HeardSegment>();
        engine.Final += signals.Enqueue;
        var pc = new StreamSource();
        var mic = new StreamSource();
        // The two connections can finish their handshakes in either order.
        engine.Start(new BothEnds(pc, mic), null, recording: null, continuousSoniox: true);
        using var a = await LiveWire.Accept(listener);
        using var b = await LiveWire.Accept(listener);
        var ca = a.Control();
        var cb = b.Control();
        pc.Speech();
        var pcWire = await Task.WhenAny(ca, cb).WaitAsync(StreamTestLimit) == ca ? a : b;
        var micWire = pcWire == a ? b : a;
        Assert.Equal("finalize", await (pcWire == a ? ca : cb));
        var fedWhileWaiting = engine.FedSeconds;
        pc.Push(Enumerable.Repeat(.25f, 160).ToArray());
        // The PC VAD is still inside Finish, but the independent capture writer sends new PCM.
        byte[] pcm;
        do { pcm = await ReadMessage(pcWire.Socket, WebSocketMessageType.Binary); }
        while (BinaryPrimitives.ReadInt16LittleEndian(pcm) != 8191);
        Assert.Equal(fedWhileWaiting, engine.FedSeconds);
        mic.Speech();
        Assert.Equal("finalize", await (pcWire == a ? cb : ca));
        await micWire.Marker(micWire.ReceivedMs, "microphone", 800);
        await pcWire.Marker(pcWire.ReceivedMs, "computer", 800);
        await Until(() => signals.Count == 2);
        Assert.Equal(new[] { (0, "computer"), (1, "microphone") }, signals.OrderBy(line => line.Channel).Select(line => (line.Channel, line.Text)));

        var watch = Stopwatch.StartNew();
        engine.Stop();
        foreach (var wire in new[] { a, b })
        {
            Assert.Equal("finalize", await wire.Control());
            Assert.Equal("", await wire.Control());
            // The server never acknowledges EOF: the client must abort on its own deadline.
        }
        await engine.StopCompletion.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        engine.Start(new StreamSource(), null, recording: null, continuousSoniox: true);
        using var next = await LiveWire.Accept(listener);
        engine.Stop();
        await next.Finish();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    private static ListenEngine StreamEngine(SonioxRecognizer recognizer, ISpeechRecognizer? echo = null) =>
        new(recognizer, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")), echoRecognizer: echo);

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < StreamTestLimit) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class StreamSource(bool canWait = false) : IAudioSource
    {
        public bool CanWait => canWait;
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        internal void Fail() => Failed?.Invoke("fixture input unavailable");
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        internal void Push(float[] samples) => Samples?.Invoke(samples);

        internal void Speech(bool silence = true)
        {
            var noise = new Random(7);
            for (var k = 0; k < 200; k++)
            {
                var chunk = new float[160];
                for (var j = 0; j < chunk.Length; j++)
                {
                    var t = (160 * k + j) / (double)StreamRate;
                    var envelope = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 4 * t);
                    chunk[j] = (float)(0.3 * envelope * (Math.Sin(2 * Math.PI * 130 * t)
                        + 0.5 * Math.Sin(2 * Math.PI * 260 * t) + 0.3 * Math.Sin(2 * Math.PI * 390 * t))
                        + (noise.NextDouble() - 0.5) * 0.02);
                }
                Samples?.Invoke(chunk);
            }
            if (silence) Silence(200);
        }

        internal void Silence(int blocks)
        {
            for (var i = 0; i < blocks; i++) Samples?.Invoke(new float[160]);
        }
    }

    private sealed class LiveWire(WebSocket socket, JsonElement start) : IDisposable
    {
        internal WebSocket Socket => socket;
        internal JsonElement Start => start;
        internal JsonElement LastControl { get; private set; }
        internal int AudioBytes { get; private set; }
        internal int ReceivedMs => AudioBytes * 1000 / (2 * StreamRate);

        internal static async Task<LiveWire> Accept(HttpListener listener) =>
            await Accept(await listener.GetContextAsync().WaitAsync(StreamTestLimit));

        internal static async Task<LiveWire> Accept(HttpListenerContext request)
        {
            Assert.Equal("Bearer fixture", request.Request.Headers["Authorization"]);
            var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
            using var config = JsonDocument.Parse(await ReadMessage(socket, WebSocketMessageType.Text));
            return new(socket, config.RootElement.Clone());
        }

        internal async Task<int> ReadAudio()
        {
            var amount = (await ReadMessage(Socket, WebSocketMessageType.Binary)).Length;
            AudioBytes += amount;
            return amount;
        }

        internal async Task<string> Control(bool answerPing = false)
        {
            using var time = new CancellationTokenSource(StreamTestLimit);
            var bytes = new byte[4096];
            using var message = new MemoryStream();
            while (true)
            {
                var frame = await socket.ReceiveAsync(bytes.AsMemory(), time.Token);
                if (frame.MessageType == WebSocketMessageType.Binary) { AudioBytes += frame.Count; continue; }
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                message.Write(bytes, 0, frame.Count);
                if (!frame.EndOfMessage) continue;
                if (message.Length == 0) return "";
                using var document = JsonDocument.Parse(message.ToArray());
                LastControl = document.RootElement.Clone();
                var type = LastControl.GetProperty("type").GetString()!;
                if (!answerPing || type != "ping") return type;
                await Send(socket, $$"""{"type":"pong","id":{{LastControl.GetProperty("id").GetInt32()}}}""");
                message.SetLength(0);
            }
        }

        internal ValueTask Marker(int ms, string? text = null, int startMs = 0, string language = "en", bool finished = false)
        {
            var tokens = text == null ? "" : $$"""{"text":{{JsonSerializer.Serialize(text)}},"is_final":true,"start_ms":{{startMs}},"end_ms":{{startMs + 50}},"language":"{{language}}"},""";
            return Send(socket, $$"""{"final_audio_proc_ms":{{ms}},"total_audio_proc_ms":{{ms}},"finished":{{(finished ? "true" : "false")}},"tokens":[{{tokens}}{"text":"<fin>","is_final":true}]}""");
        }

        internal async Task Finish(string? text = null, int startMs = 0)
        {
            Assert.Equal("finalize", await Control(answerPing: true));
            Assert.Equal("", await Control(answerPing: true));
            await Marker(ReceivedMs, text, startMs, finished: true);
        }

        internal ValueTask SegmentedResult(string text) => Send(socket,
            $$"""{"tokens":[{"text":{{JsonSerializer.Serialize(text)}},"is_final":true,"start_ms":800,"language":"en"}],"finished":true}""");

        public void Dispose() => socket.Dispose();
    }
}
