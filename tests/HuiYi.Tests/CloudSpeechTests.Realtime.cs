using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using HuiYi.Audio;
using HuiYi.Speech;
using static HuiYi.Tests.TimedSegmentConsumerTests;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    [Fact]
    public async Task SonioxModelEndpointsStaySeparateAndBothPausedSourcesFlushTheirOwnTail()
    {
        using var listener = ListenRealtime(out var endpoint);
        using var local = new Local();
        var root = Directory.CreateTempSubdirectory("huiyi-endpoint-test-");
        var profile = new RealtimeAsrProfile(RealtimeAsrProtocol.Soniox, endpoint.AbsoluteUri, "fixture-unlisted-soniox-model",
            "en", Mode: RealtimeAsrMode.ContinuousModel);
        var credential = profile.CreateCredentialBinding()!;
        Assert.True(AIKey.Save(credential.KeyId, "fixture"));
        var settings = new AppSettings { SpeakerVoices = false };
        var choice = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        Assert.True(settings.SetRealtimeAsrProfile(choice, profile with { Credential = credential }));
        var store = new SessionStore(root.FullName);
        var ai = new AiClient();
        using var engine = new ListenEngine(local, new ModelStore(root.FullName)); // The model endpoint path does not load local VAD.
        var controller = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), engine, () => ["en"]);
        var finals = new ConcurrentQueue<HeardSegment>();
        var drafts = new ConcurrentQueue<string>();
        engine.Final += finals.Enqueue;
        engine.Partial += (draft, _) => drafts.Enqueue(draft);
        var pc = new StreamSource();
        var mic = new StreamSource();
        try
        {
            Assert.True(controller.TryStart(new BothEnds(pc, mic), null, null, null, null, realtimeChoice: choice));
            var meetingId = controller.SessionId!;
            pc.Push(new float[2 * StreamRate]);
            using var pcWire = await LiveWire.Accept(listener);
            Assert.True(pcWire.Start.GetProperty("enable_endpoint_detection").GetBoolean());
            Assert.Equal(profile.Model, pcWire.Start.GetProperty("model").GetString());
            Assert.Equal(4 * StreamRate, await pcWire.ReadAudio());
            mic.Push(new float[2 * StreamRate]);
            using var micWire = await LiveWire.Accept(listener);
            Assert.Equal(4 * StreamRate, await micWire.ReadAudio());

            await pcWire.Marker(2000, "first phrase", 250); // Final words and an unsolicited <fin> do not end a speech turn.
            await Until(() => drafts.Contains("first phrase"));
            Assert.Empty(finals);
            await Send(pcWire.Socket, """{"tokens":[{"text":"<end>","is_final":true}]}""");
            await Until(() => finals.Count == 1);
            await Send(pcWire.Socket, """
                {"tokens":[{"text":"second phrase","start_ms":350,"end_ms":550,"is_final":true,"language":"en"},
                {"text":"<end>","is_final":true}]}
                """);
            await Until(() => finals.Count == 2);
            Assert.Equal(new[] { "first phrase", "second phrase" }, store.LinesOf(meetingId).Select(line => line.Src));
            Assert.All(finals, line => { Assert.True(line.KeepSeparate); Assert.NotEmpty(line.Samples!); });

            controller.SetPaused(true);
            pc.Push(new float[StreamRate]); // Neither channel's paused callbacks may advance the meeting clock.
            mic.Push(new float[StreamRate]);
            await Task.WhenAll(pcWire.Finish("PC tail", 1000), micWire.Finish("mic tail", 1000));
            await Until(() => finals.Count == 4);
            Assert.Equal(new[] { (0, "PC tail"), (1, "mic tail") }, finals.Skip(2).OrderBy(line => line.Channel).Select(line => (line.Channel, line.Text)));
            controller.SetPaused(false);
            pc.Push(new float[StreamRate]);
            using var resumed = await LiveWire.Accept(listener);
            Assert.Equal(2 * StreamRate, await resumed.ReadAudio());
            controller.Stop();
            await resumed.Finish("new run tail", 400);
            await controller.WaitPostProcessAsync().WaitAsync(StreamTestLimit);
            Assert.Equal(5, finals.Count);
            Assert.Equal(2.4, finals.Last().Start, precision: 2);
            Assert.True(finals.Last().StartsAfterPause);
            Assert.Single(store.LinesOf(meetingId).Where(line => line.Src == "new run tail"));
            Assert.Equal(0, local.Count);
        }
        finally
        {
            controller.Stop();
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            await controller.WaitPostProcessAsync().WaitAsync(StreamTestLimit);
            AIKey.Remove(credential.KeyId);
            root.Delete(true);
        }
    }

    [VadFact]
    public async Task ConfiguredSonioxKeepsLocalSegmentationAndContinuousLocalWordAlignmentDistinct()
    {
        foreach (var mode in new[] { RealtimeAsrMode.LocalSegmentation, RealtimeAsrMode.ContinuousLocal })
        {
            using var listener = ListenRealtime(out var endpoint);
            using var local = new Local();
            using var engine = new ListenEngine(local, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")));
            var profile = new RealtimeAsrProfile(RealtimeAsrProtocol.Soniox, endpoint.AbsoluteUri, "fixture-soniox-local", "en", Mode: mode);
            var credential = profile.CreateCredentialBinding()!;
            Assert.True(AIKey.Save(credential.KeyId, "fixture"));
            var source = new StreamSource();
            var finals = new ConcurrentQueue<HeardSegment>();
            engine.Final += finals.Enqueue;
            try
            {
                engine.Start(source, null, realtimeProfile: profile with { Credential = credential });
                source.Speech();
                using var wire = await LiveWire.Accept(listener);
                Assert.Equal(profile.Model, wire.Start.GetProperty("model").GetString());
                Assert.False(wire.Start.TryGetProperty("enable_endpoint_detection", out _));
                if (mode == RealtimeAsrMode.ContinuousLocal)
                {
                    Assert.Equal("finalize", await wire.Control());
                    await wire.Marker(wire.ReceivedMs, "assigned by the local clock", 800);
                    await Until(() => finals.Count == 1);
                    engine.Stop();
                    await wire.Finish();
                }
                else
                {
                    Assert.Equal("", await wire.Control());
                    await wire.SegmentedResult("assigned to the clip");
                    await Until(() => finals.Count == 1);
                    engine.Stop();
                }
                Assert.Equal(mode == RealtimeAsrMode.ContinuousLocal, engine.UsesContinuousStream);
                Assert.Equal(0, local.Count);
            }
            finally
            {
                engine.Stop();
                await engine.StopCompletion.WaitAsync(StreamTestLimit);
                AIKey.Remove(credential.KeyId);
            }
        }
    }

    [VadFact]
    public async Task CustomSonioxBorrowsOnlyTheAuthorizedLocalDecoderAndDoesNotRetryAnUploadedSpan()
    {
        using var original = Listen(out var originalEndpoint);
        using var configured = ListenRealtime(out var streamEndpoint);
        var fallback = new Local();
        using var primary = Soniox(originalEndpoint, fallback);
        using var engine = StreamEngine(primary);
        var profile = new RealtimeAsrProfile(RealtimeAsrProtocol.Soniox, streamEndpoint.AbsoluteUri, "fixture-custom-soniox", "en",
            Mode: RealtimeAsrMode.ContinuousLocal);
        var credential = profile.CreateCredentialBinding()!;
        Assert.True(AIKey.Save(credential.KeyId, "fixture"));
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        var source = new StreamSource();
        try
        {
            var originalRequest = original.GetContextAsync();
            engine.Start(source, null, realtimeProfile: profile with { Credential = credential });
            using var live = await LiveWire.Accept(configured);
            var repeatedUpload = configured.GetContextAsync();
            source.Speech();
            Assert.Equal("finalize", await live.Control());
            Assert.True(live.AudioBytes > 0);
            await Send(live.Socket, """{"error_code":401,"error_type":"unauthenticated"}""");
            await Until(() => finals.Count == 1);
            Assert.Equal("local", Assert.Single(finals).Text);
            Assert.Equal(1, fallback.Count);
            engine.Stop();
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            Assert.False(originalRequest.IsCompleted);
            Assert.False(repeatedUpload.IsCompleted);
            Assert.Equal(0, fallback.DisposeCount);
        }
        finally
        {
            engine.Stop();
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            AIKey.Remove(credential.KeyId);
        }
    }

    [Fact]
    public async Task OpenAiGaSends24kPcmAndMatchesEarlyAndOutOfOrderCompletions()
    {
        using var listener = ListenRealtime(out var endpoint);
        var destination = new UriBuilder(endpoint) { Query = "intent=transcription" }.Uri;
        const int origin = 5 * StreamRate;
        var session = new OpenAiRealtimeSession(destination, "fixture", "fixture-unlisted-openai-model", "en-US", origin);
        try
        {
            using var wire = await OpenAiWire.Accept(listener, "fixture-unlisted-openai-model", "en");
            var first = new float[StreamRate];
            session.Feed(origin, first);
            Assert.True(session.Commit(origin, first));
            Assert.Equal(48000, await wire.ReadCommit());
            await wire.Ack("turn-one");
            await wire.Transcript("turn-one", "partial only", type: "delta");
            await Until(() => session.Draft().Text == "partial only");
            Assert.False(session.TryTakeSentence(out _));

            var next = new float[StreamRate / 2];
            session.Feed(origin + first.Length, next);
            Assert.True(session.Commit(origin + first.Length, next));
            Assert.Equal(24000, await wire.ReadCommit());
            await wire.Transcript("turn-two", "second final"); // Also valid before its committed event.
            await wire.Ack("turn-two");
            await wire.Transcript("turn-two", "duplicate must not replace final");
            await wire.Transcript("turn-one", "first final");
            session.Close();
            Assert.Null((await session.Completion.WaitAsync(StreamTestLimit)).Failure);
            Assert.True(session.TryTakeSentence(out var one));
            Assert.True(session.TryTakeSentence(out var two));
            Assert.False(session.TryTakeSentence(out _));
            Assert.Equal(("first final", (long)origin, (long)(origin + StreamRate)), (one.Result.Text, one.Start, one.End));
            Assert.Equal(("second final", first.Length, next.Length), (two.Result.Text, (int)(two.Start - origin), two.Samples!.Length));
        }
        finally { session.Abort(); await session.Completion.WaitAsync(StreamTestLimit); }
    }

    [VadFact]
    public async Task OpenAiRealtimeEngineCommitsOnLocalVadAndWaitsForDelayedPauseAndStopTails()
    {
        using var listener = ListenRealtime(out var endpoint);
        using var local = new Local();
        using var engine = new ListenEngine(local, new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS")));
        var profile = new RealtimeAsrProfile(RealtimeAsrProtocol.OpenAiRealtime, endpoint.AbsoluteUri, "fixture-live-model",
            "en", Mode: RealtimeAsrMode.ContinuousLocal);
        var credential = profile.CreateCredentialBinding()!;
        Assert.True(AIKey.Save(credential.KeyId, "fixture"));
        var root = Directory.CreateTempSubdirectory("huiyi-openai-tail-");
        var store = new SessionStore(root.FullName);
        var settings = new AppSettings { SpeakerVoices = false };
        var choice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        Assert.True(settings.SetRealtimeAsrProfile(choice, profile with { Credential = credential }));
        var ai = new AiClient();
        var meeting = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), engine, () => ["en"]);
        var finals = new ConcurrentQueue<HeardSegment>();
        engine.Final += finals.Enqueue;
        var source = new StreamSource();
        try
        {
            Assert.True(meeting.TryStart(source, null, null, null, null, realtimeChoice: choice));
            var id = meeting.SessionId!;
            source.Speech();
            using var wire = await OpenAiWire.Accept(listener, "fixture-live-model", "en");
            Assert.InRange(await wire.ReadCommit(), 24000 * 2 * 2, 24000 * 4 * 2);
            await wire.Ack("speech-turn");
            await wire.Transcript("speech-turn", "local boundary");
            await Until(() => finals.Count == 1);

            source.Speech(silence: false);
            meeting.SetPaused(true);
            Assert.True(await wire.ReadCommit() > 0);
            await wire.Ack("pause-turn");
            await Task.Delay(TimeSpan.FromSeconds(3));
            await wire.Transcript("pause-turn", "confirmed pause tail");
            await Until(() => finals.Count == 2);

            meeting.SetPaused(false);
            source.Speech(silence: false);
            using var resumed = await OpenAiWire.Accept(listener, "fixture-live-model", "en");
            meeting.Stop();
            Assert.True(await resumed.ReadCommit() > 0);
            await resumed.Ack("stop-turn");
            await Task.Delay(TimeSpan.FromSeconds(3));
            await resumed.Transcript("stop-turn", "confirmed stop tail");
            await meeting.WaitPostProcessAsync().WaitAsync(StreamTestLimit);
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            var expected = new[] { "local boundary", "confirmed pause tail", "confirmed stop tail" };
            Assert.Equal(expected, finals.Select(f => f.Text));
            Assert.Equal(expected, store.Snapshot(id)!.Lines.Select(line => line.Src));
            Assert.True(finals.Last().StartsAfterPause);
            Assert.Equal(0, local.Count);
        }
        finally
        {
            meeting.Stop();
            await meeting.WaitPostProcessAsync().WaitAsync(StreamTestLimit);
            await engine.StopCompletion.WaitAsync(StreamTestLimit);
            AIKey.Remove(credential.KeyId);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task OpenAiDisconnectReportsMissingFirstItemAndKeepsTheLaterConfirmedItemExactlyOnce()
    {
        using var listener = ListenRealtime(out var endpoint);
        var destination = new UriBuilder(endpoint) { Query = "intent=transcription" }.Uri;
        var session = new OpenAiRealtimeSession(destination, "fixture", "fixture-live-model", "en", 0);
        try
        {
            using (var wire = await OpenAiWire.Accept(listener, "fixture-live-model", "en"))
            {
                var audio = new float[StreamRate];
                session.Feed(0, audio);
                Assert.True(session.Commit(0, audio));
                Assert.Equal(48000, await wire.ReadCommit());
                await wire.Ack("lost");
                await wire.Transcript("lost", "not confirmed", type: "delta");
                await Until(() => session.Draft().Text == "not confirmed");
                session.Feed(StreamRate, audio);
                Assert.True(session.Commit(StreamRate, audio));
                Assert.Equal(48000, await wire.ReadCommit());
                await wire.Ack("confirmed");
                await wire.Transcript("confirmed", "retained final");
                await wire.Transcript("confirmed", "ignored duplicate");
                Assert.False(session.TryTakeSentence(out _));
                await wire.Disconnect();
            }
            Assert.Equal("closed_before_transcription", (await session.Completion.WaitAsync(StreamTestLimit)).Failure?.Kind);
            Assert.True(session.TryTakeSentence(out var missing));
            Assert.Equal(("item_unconfirmed", 0L, (long)StreamRate, ""), (missing.Failure, missing.Start, missing.End, missing.Result.Text));
            Assert.True(session.TryTakeSentence(out var saved));
            Assert.Null(saved.Failure);
            Assert.Equal(("retained final", (long)StreamRate, 2L * StreamRate), (saved.Result.Text, saved.Start, saved.End));
            Assert.False(session.TryTakeSentence(out _));
        }
        finally { session.Abort(); await session.Completion.WaitAsync(StreamTestLimit); }
    }

    private static HttpListener ListenRealtime(out Uri endpoint)
    {
        var listener = Listen(out var address);
        endpoint = new UriBuilder(address) { Scheme = "ws" }.Uri;
        return listener;
    }

    private sealed class OpenAiWire(WebSocket socket) : IDisposable
    {
        internal static async Task<OpenAiWire> Accept(HttpListener listener, string model, string language)
        {
            var request = await listener.GetContextAsync().WaitAsync(StreamTestLimit);
            Assert.Equal("Bearer fixture", request.Request.Headers["Authorization"]);
            Assert.Equal("transcription", request.Request.QueryString["intent"]);
            var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
            using var update = JsonDocument.Parse(await ReadMessage(socket, WebSocketMessageType.Text));
            Assert.Equal("session.update", update.RootElement.GetProperty("type").GetString());
            var session = update.RootElement.GetProperty("session");
            Assert.Equal("transcription", session.GetProperty("type").GetString());
            var input = session.GetProperty("audio").GetProperty("input");
            Assert.Equal(JsonValueKind.Null, input.GetProperty("turn_detection").ValueKind);
            Assert.Equal("audio/pcm", input.GetProperty("format").GetProperty("type").GetString());
            Assert.Equal(24000, input.GetProperty("format").GetProperty("rate").GetInt32());
            Assert.Equal(model, input.GetProperty("transcription").GetProperty("model").GetString());
            Assert.Equal(language, input.GetProperty("transcription").GetProperty("language").GetString());
            await Send(socket, """{"type":"session.updated"}""");
            return new(socket);
        }

        internal async Task<int> ReadCommit()
        {
            var bytes = 0;
            while (true)
            {
                using var frame = JsonDocument.Parse(await ReadMessage(socket, WebSocketMessageType.Text));
                var type = frame.RootElement.GetProperty("type").GetString();
                if (type == "input_audio_buffer.commit") return bytes;
                Assert.Equal("input_audio_buffer.append", type);
                bytes += frame.RootElement.GetProperty("audio").GetBytesFromBase64().Length;
            }
        }

        internal ValueTask Ack(string id) => Send(socket, $$"""{"type":"input_audio_buffer.committed","item_id":"{{id}}"}""");
        internal ValueTask Transcript(string id, string text, string type = "completed") => Send(socket,
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["type"] = "conversation.item.input_audio_transcription." + type,
                ["item_id"] = id,
                [type == "delta" ? "delta" : "transcript"] = text,
            }));
        internal async Task Disconnect()
        {
            using var timeout = new CancellationTokenSource(StreamTestLimit);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "fixture disconnect", timeout.Token);
        }

        public void Dispose() => socket.Dispose();
    }
}
