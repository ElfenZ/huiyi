using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using HuiYi.Audio;
using HuiYi.Speech;
using static HuiYi.Tests.TimedSegmentConsumerTests;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    [VadFact]
    public async Task MeetingSonioxDraftsAreThrottledSnapshotsAndLeaveOneFinalLine()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var clock = new DraftClock();
        using var engine = new ListenEngine(recognizer, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")))
            { SonioxDraftClock = clock };
        var root = Directory.CreateTempSubdirectory("huiyi-soniox-draft-");
        var store = new SessionStore(root.FullName);
        var ai = new AiClient();
        var settings = new AppSettings { SonioxContinuousStream = true, TranslationOn = true, Target = "en", SpeakerVoices = false, KeepAudio = false };
        const string firstTail = "现在开会讨论预算";
        var glossary = new Glossary(Path.Combine(root.FullName, "test-glossary.json"));
        glossary.Save(new() { Text = "预算", Misheard = ["预蒜"], ExactOnly = true });
        var firstTailEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = DraftTranslator(ai, async text =>
        {
            if (text == firstTail)
            {
                firstTailEntered.TrySetResult();
                await releaseFirstTail.Task.WaitAsync(StreamTestLimit);
            }
            return $"[{text}]";
        });
        var meeting = new MeetingController(settings, store, translator, new NotesEngine(ai, store), engine, () => ["en"])
        {
            SpeechVocabularyFor = (_, _) => new(glossary.ActiveTerms(null), glossary.FixWithDetails),
        };
        var frames = new ConcurrentQueue<MeetingController.Subtitle>();
        var events = new ConcurrentQueue<(string Text, string Language)>();
        meeting.SubtitleChanged += frames.Enqueue;
        engine.Partial += (text, lang) => events.Enqueue((text, lang));
        var source = new StreamSource();
        meeting.Start(source);
        var id = meeting.SessionId!;
        try
        {
            using var wire = await LiveWire.Accept(listener);
            source.Speech(silence: false);
            // Stitch finds its last match and would keep the now-invalid first occurrence.
            const string prefix = "现在开会确认时间。";
            const string first = prefix + firstTail;
            const string corrected = "现在开会讨论日期";
            const string revisedTail = prefix + corrected;
            Assert.NotEqual(corrected, HeardText.Stitch(first, corrected));
            Assert.Equal(-1, StableDraft.After(prefix, corrected));
            await SendDraft(wire, prefix + "现在开会讨论预蒜");
            await PumpDraft(() => frames.LastOrDefault()?.Partial == first, source, clock: clock);
            await firstTailEntered.Task.WaitAsync(StreamTestLimit);
            Assert.Empty(store.Snapshot(id)!.Lines);

            for (var i = 0; i < 8; i++)
            {
                await SendDraft(wire, $"中间草稿{i}");
                source.Silence(1);
                await Task.Delay(10);
            }
            Assert.Equal((first, "zh-CN"), Assert.Single(events));
            await SendDraft(wire, revisedTail);
            await PumpDraft(() => frames.LastOrDefault()?.Partial == revisedTail, source, clock: clock);
            Assert.Equal(new[] { first, revisedTail }, events.Select(e => e.Text));
            releaseFirstTail.TrySetResult();
            // The reply's old tail is stale, but the confirmed prefix must still be published.
            await Until(() => frames.Any(f => f.Partial == revisedTail && f.PartialTranslation == $"[{prefix}]"));
            await Until(() => frames.LastOrDefault()?.PartialTranslation == $"[{prefix}] [{corrected}]");

            const string nextTail = prefix + "现在讨论其他事项";
            await SendDraft(wire, nextTail);
            await PumpDraft(() => frames.LastOrDefault()?.Partial == nextTail, source, clock: clock);
            Assert.Equal($"[{prefix}]", frames.First(f => f.Partial == nextTail).PartialTranslation);
            await SendDraft(wire, corrected);
            await PumpDraft(() => frames.LastOrDefault()?.Partial == corrected, source, clock: clock);
            // The rewritten prefix cannot stick; retry doesn't depend on a further ASR event.
            await Until(() => frames.LastOrDefault()?.PartialTranslation == $"[{corrected}]");
            Assert.Empty(store.Snapshot(id)!.Lines);

            // Freeze one clause, then push its text out of the display window while a long
            // uninterrupted second clause grows. The translation's source must stay anchored.
            const string frozen = corrected + "。";
            var growing = new string('甲', 130);
            await SendDraft(wire, frozen + growing);
            await PumpDraft(() => frames.LastOrDefault()?.Partial == growing[^120..], source, clock: clock);
            await Until(() => frames.LastOrDefault()?.PartialTranslation == $"[{frozen}] [{growing}]");
            var growthStart = frames.Count;
            foreach (var ch in "乙丙丁")
            {
                growing += new string(ch, 40);
                await SendDraft(wire, frozen + growing);
                await PumpDraft(() => frames.LastOrDefault()?.Partial == growing[^120..], source, clock: clock);
            }
            await Until(() => frames.LastOrDefault()?.PartialTranslation == $"[{frozen}] [{growing}]");
            Assert.All(frames.Skip(growthStart), f => Assert.StartsWith($"[{frozen}]", f.PartialTranslation));

            var full = frozen + growing;
            source.Silence(200);
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(wire.ReceivedMs, full, 800, "zh");
            await Until(() => frames.LastOrDefault() is { Live: false, Partial: "" } f && f.Source.Contains(full));
            var line = Assert.Single(store.Snapshot(id)!.Lines);
            Assert.Equal(full, line.Src);
            Assert.Equal(1, frames.Last().Source.Split(full, StringSplitOptions.None).Length - 1);
            Assert.Equal($"[{frozen}] [{growing}]", meeting.Shown(line.Id));
            await Until(() => store.Snapshot(id)?.Lines.Single().Dst == $"[{full}]");

            meeting.Stop();
            await wire.Finish();
        }
        finally
        {
            releaseFirstTail.TrySetResult();
            meeting.Stop();
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            await meeting.WaitPostProcessAsync();
            root.Delete(true);
        }
    }

    [VadFact]
    public async Task ClippedSonioxDraftDoesNotSupplyTheFinalSubtitleTranslation()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var engine = StreamEngine(recognizer);
        var root = Directory.CreateTempSubdirectory("huiyi-soniox-clipped-");
        var store = new SessionStore(root.FullName);
        var ai = new AiClient();
        var settings = new AppSettings { SonioxContinuousStream = true, TranslationOn = true, Target = "zh-CN", SpeakerVoices = false, KeepAudio = false };
        var translated = new ConcurrentQueue<string>();
        var translator = DraftTranslator(ai, text =>
        {
            translated.Enqueue(text);
            return Task.FromResult($"[{text}]");
        });
        var meeting = new MeetingController(settings, store, translator, new NotesEngine(ai, store), engine, () => ["zh-CN"]);
        var frames = new ConcurrentQueue<MeetingController.Subtitle>();
        meeting.SubtitleChanged += frames.Enqueue;
        var source = new StreamSource();
        meeting.Start(source);
        var id = meeting.SessionId!;
        try
        {
            using var wire = await LiveWire.Accept(listener);
            source.Speech(silence: false);
            var tail = new string('b', 600);
            var full = new string('a', 600) + ", " + tail;
            Assert.Equal(tail, StableDraft.RestLoosely(tail, full));
            await SendDraft(wire, full, "en");
            await PumpDraft(() => frames.LastOrDefault()?.Partial == tail[^120..], source);
            await Until(() => frames.LastOrDefault()?.PartialTranslation == $"[{tail}]");
            source.Silence(200);
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(wire.ReceivedMs, full, 800);
            await Until(() => store.Snapshot(id)?.Lines.SingleOrDefault()?.Dst == $"[{full}]");
            var line = Assert.Single(store.Snapshot(id)!.Lines);
            await Until(() => frames.Any(f => f.LineId == line.Id && f.Translation == $"[{full}]" && !f.Live));
            Assert.Null(meeting.Shown(line.Id)); // No stand-in; the subtitle shows the line's own translation.
            Assert.Equal(new[] { tail, full }, translated);
            meeting.Stop();
            await wire.Finish();
        }
        finally
        {
            meeting.Stop();
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            await meeting.WaitPostProcessAsync();
            root.Delete(true);
        }
    }

    [VadFact]
    public async Task SonioxHidesUnchangedDraftOnlyAfterQuietAndDoesNotRetireItsTokens()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var clock = new DraftClock();
        using var engine = new ListenEngine(recognizer, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")))
            { SonioxDraftClock = clock };
        var events = new ConcurrentQueue<string>();
        engine.Partial += (text, _) => events.Enqueue(text);
        var source = new StreamSource();
        engine.Start(source, null, recording: null, continuousSoniox: true);
        using var wire = await LiveWire.Accept(listener);
        const string partial = "current speech";
        source.Speech(silence: false);
        await Until(() => engine.FedSeconds >= 2);
        await SendDraft(wire, partial, "en");
        await PumpDraft(() => events.LastOrDefault() == partial, source, clock: clock);
        clock.Advance(TimeSpan.FromSeconds(7));
        source.Speech(silence: false);
        await Until(() => engine.FedSeconds >= 4);
        Assert.Equal(partial, Assert.Single(events));

        // Move past this VAD utterance, then send a final token while there is only physical silence.
        source.Silence(200);
        Assert.Equal("finalize", await wire.Control());
        await wire.Marker(wire.ReceivedMs);
        await Until(() => events.LastOrDefault() == "");
        await Send(wire.Socket, """{"tokens":[{"text":"quiet recognition","is_final":true,"start_ms":6500,"language":"en"}]}""");
        await PumpDraft(() => events.LastOrDefault() == "quiet recognition", source, clock: clock);
        clock.Advance(TimeSpan.FromSeconds(7));
        await PumpDraft(() => events.LastOrDefault() == "", source);
        await PumpDraft(() => false, source, TimeSpan.FromMilliseconds(100), clock);
        Assert.Equal(new[] { partial, "", "quiet recognition", "" }, events);

        // Hiding is display-only: a later VAD span can still claim the same buffered final token.
        var final = new TaskCompletionSource<HeardSegment>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Final += line => final.TrySetResult(line);
        source.Speech();
        Assert.Equal("finalize", await wire.Control(answerPing: true));
        await wire.Marker(wire.ReceivedMs);
        Assert.Equal("quiet recognition", (await final.Task.WaitAsync(StreamTestLimit)).Text);
        engine.Stop();
        await wire.Finish();
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    [VadFact]
    public async Task SonioxDraftKeepsPcLineAndDoesNotHandOffToItsMicrophoneEcho()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        using var echo = new Local();
        using var engine = StreamEngine(recognizer, echo);
        var events = new ConcurrentQueue<string>();
        engine.Partial += (text, _) => events.Enqueue(text);
        var pc = new StreamSource();
        var mic = new StreamSource();
        engine.Start(new BothEnds(pc, mic), null, recording: null, continuousSoniox: true);
        using var a = await LiveWire.Accept(listener);
        using var b = await LiveWire.Accept(listener);
        var audioA = ReadMessage(a.Socket, WebSocketMessageType.Binary);
        var audioB = ReadMessage(b.Socket, WebSocketMessageType.Binary);
        pc.Silence(1);
        var pcWire = await Task.WhenAny(audioA, audioB).WaitAsync(StreamTestLimit) == audioA ? a : b;
        var micWire = pcWire == a ? b : a;
        mic.Silence(1);
        await Task.WhenAll(audioA, audioB).WaitAsync(StreamTestLimit);

        const string computer = "现在确认会议时间和地点";
        const string microphone = "我有一个不同的问题";
        await SendDraft(pcWire, computer);
        await PumpDraft(() => events.LastOrDefault() == computer, pc);
        await SendDraft(micWire, computer);
        // Process the microphone's reply before relinquishing the PC line.
        await PumpDraft(() => false, mic, TimeSpan.FromMilliseconds(400));
        Assert.Equal(computer, Assert.Single(events));
        await Send(pcWire.Socket, """{"tokens":[]}""");
        await PumpDraft(() => events.LastOrDefault() == "", pc);
        Assert.Equal(new[] { computer, "" }, events);

        await SendDraft(micWire, microphone);
        await PumpDraft(() => events.LastOrDefault() == microphone, mic);
        await SendDraft(pcWire, "电脑收到另一句话");
        await PumpDraft(() => false, pc, TimeSpan.FromMilliseconds(400));
        Assert.Equal(microphone, events.Last());
        engine.Stop();
        await Task.WhenAll(a.Finish(), b.Finish());
        await engine.StopCompletion.WaitAsync(StreamTestLimit);
    }

    private static ValueTask SendDraft(LiveWire wire, string text, string language = "zh") => Send(wire.Socket,
        $$"""{"tokens":[{"text":{{JsonSerializer.Serialize(text)}},"is_final":false,"language":"{{language}}"}]}""");

    private static TranslationService DraftTranslator(AiClient ai, Func<string, Task<string>> translate) => new(ai)
    {
        Catalog = [new("fixture", "Fixture", (lang, _) => lang, (text, _, _, _) => translate(text))],
    };

    private sealed class DraftClock : TimeProvider
    {
        private long time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref time);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref time, elapsed.Ticks);
    }

    private static async Task PumpDraft(Func<bool> ready, StreamSource source, TimeSpan? duration = null, DraftClock? clock = null)
    {
        var wait = Stopwatch.StartNew();
        while (!ready() && wait.Elapsed < (duration ?? StreamTestLimit))
        {
            clock?.Advance(TimeSpan.FromMilliseconds(250));
            source.Silence(1);
            await Task.Delay(30);
        }
        if (duration == null) Assert.True(ready());
    }

    [Fact]
    public async Task StreamDraftUsesLatestTokensAndDropsRetiredWords()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint);
        var stream = new SonioxStreamClient(recognizer, 3 * StreamRate, null, null);
        try
        {
            using var wire = await LiveWire.Accept(listener);
            Assert.Equal("", stream.Draft().Text);
            var draft = await Reply("""
                {"tokens":[{"text":" 今天","is_final":true,"start_ms":100,"language":"zh"},
                 {"text":"开会","is_final":false,"start_ms":300,"language":"zh"},
                 {"text":"translation","is_final":false,"translation_status":"translation","language":"en"},
                 {"text":"<end>","is_final":false},{"text":"<fin>","is_final":false}]}
                """);
            Assert.Equal("今天开会", draft.Text);
            Assert.Equal("zh-CN", draft.Language);
            await Send(wire.Socket, """{"type":"pong","id":1,"total_audio_proc_ms":500}""");
            await Until(() => stream.Watermarks.Total == 500);
            Assert.Equal(draft, stream.Draft());

            const string corrected = """{"tokens":[{"text":"改期  ","is_final":false,"language":"zh"}]}""";
            draft = await Reply(corrected);
            Assert.Equal("今天改期", draft.Text);
            var repeated = await Reply(corrected);
            Assert.True(repeated.Revision > draft.Revision);
            Assert.Equal(draft.Text, repeated.Text);
            Assert.Same(repeated.Text, stream.Draft().Text);

            var start = stream.StartSample;
            stream.Feed(start, new float[StreamRate]);
            var line = Task.Run(() => stream.ReadSegment(new(start, start + StreamRate), StreamReplyBudget, default));
            Assert.Equal("finalize", await wire.Control());
            await wire.Marker(1000, "改期", 300, "zh");
            Assert.Equal("今天改期", (await line).Result?.Text);
            Assert.Equal("", stream.Draft().Text);

            draft = await Reply("""
                {"tokens":[{"text":"迟到终稿","is_final":true,"start_ms":300},
                 {"text":"迟到草稿","is_final":false,"start_ms":400}]}
                """);
            Assert.Equal("", draft.Text);
            Assert.Null(draft.Language);

            draft = await Reply("""{"tokens":[{"text":"English draft","is_final":false,"language":"en","start_ms":1500}]}""");
            Assert.Equal("en", draft.Language);

            draft = await Reply($$"""{"tokens":[{"text":"别显示😀{{new string('字', 119)}}    ","is_final":false,"start_ms":1500}]}""");
            Assert.Equal(new string('字', 119), draft.Text);
            Assert.StartsWith("别显示😀", draft.TranslationText);

            var overlongClause = new string('a', 610);
            draft = await Reply($$"""{"tokens":[{"text":"{{overlongClause}}"}]}""");
            Assert.Equal(overlongClause[..600], draft.TranslationText);
            var stillSameClause = await Reply($$"""{"tokens":[{"text":"{{overlongClause}} trailing words"}]}""");
            Assert.Equal(draft.TranslationText, stillSameClause.TranslationText);
            draft = await Reply($$"""{"tokens":[{"text":"{{overlongClause}}. Next clause starts"}]}""");
            Assert.Equal("Next clause starts", draft.TranslationText);
            Assert.Equal("", (await Reply("""{"tokens":[]}""")).Text);

            async Task<SonioxStreamClient.DraftSnapshot> Reply(string json)
            {
                var before = stream.Draft().Revision;
                await Send(wire.Socket, json);
                await Until(() => stream.Draft().Revision > before);
                return stream.Draft();
            }
        }
        finally { stream.Abort(); await stream.Completion.WaitAsync(StreamTestLimit); }
    }
}
