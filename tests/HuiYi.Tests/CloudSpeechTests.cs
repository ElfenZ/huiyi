using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed partial class CloudSpeechTests
{
    private static readonly float[] Clip = Enumerable.Repeat(0.5f, 1600).ToArray();

    [Fact]
    public async Task SonioxSendsBearerContextAndPcmThenReadsOnlyFinalTokens()
    {
        using var listener = Listen(out var endpoint);
        var clientRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recording = Task.Run(async () =>
        {
            var request = await listener.GetContextAsync();
            Assert.Equal("Bearer fixture", request.Request.Headers["Authorization"]);
            using var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
            using var start = JsonDocument.Parse(await ReadMessage(socket, WebSocketMessageType.Text));
            var root = start.RootElement;
            Assert.False(root.TryGetProperty("api_key", out _));
            Assert.Equal("stt-rt-v6", root.GetProperty("model").GetString());
            Assert.Equal("pcm_s16le", root.GetProperty("audio_format").GetString());
            Assert.Equal(16000, root.GetProperty("sample_rate").GetInt32());
            Assert.Equal(1, root.GetProperty("num_channels").GetInt32());
            Assert.True(root.GetProperty("enable_language_identification").GetBoolean());
            Assert.Equal("en", root.GetProperty("language_hints")[0].GetString());
            var context = root.GetProperty("context");
            Assert.Equal("HuiYi", context.GetProperty("terms")[0].GetString());
            Assert.Equal(1, context.GetProperty("terms").GetArrayLength());
            Assert.Equal("HuiYi", context.GetProperty("translation_terms")[0].GetProperty("source").GetString());
            Assert.Equal("会译", context.GetProperty("translation_terms")[0].GetProperty("target").GetString());
            var pcm = await ReadMessage(socket, WebSocketMessageType.Binary);
            Assert.Equal(3200, pcm.Length);
            Assert.Equal(16383, BinaryPrimitives.ReadInt16LittleEndian(pcm));
            Assert.Empty(await ReadMessage(socket, WebSocketMessageType.Text));
            await Send(socket, """{"tokens":[{"text":"draft","is_final":false},{"text":"HuiYi","is_final":true,"start_ms":100,"language":"en"}]}""");
            await Send(socket, """{"tokens":[{"text":" works.","is_final":true,"start_ms":600,"language":"en"},{"text":"<fin>","is_final":true}],"finished":true}""");
            await clientRead.Task.WaitAsync(TimeSpan.FromSeconds(4));
        });
        using var recognizer = Soniox(endpoint, context: () => SonioxContext.Build([new() { Text = "Unrelated" }], "zh-CN"));
        var vocabulary = new SpeechVocabulary([new() { Text = "HuiYi", Translations = new() { ["zh-cn"] = "会译" } }],
            text => (text, []), "zh-CN");
        var result = await Task.Run(() => recognizer.Recognize(Clip, CancellationToken.None, vocabulary));
        clientRead.SetResult();
        await recording.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("HuiYi works.", result.Text);
        Assert.Equal("en", result.Lang);
        Assert.Equal(new[] { 0.1f, 0.6f }, result.Times);
        using var engine = new ListenEngine(recognizer, new ModelStore());
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
    }

    [Fact]
    public void LegacyPaidDecoderRemainsAvailableForEchoAndTurnSplits()
    {
        using var remote = new RemoteAsrRecognizer(new RemoteAsrSettings());
        using var free = new Local();
        using var legacy = new ListenEngine(remote, new ModelStore());
        using var windows = new ListenEngine(remote, new ModelStore(), echoRecognizer: free);
        Assert.Same(remote, legacy.EchoRecognizer);
        Assert.Same(free, windows.EchoRecognizer);
        Assert.True(legacy.CanSplitTurns);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(503, 2)]
    public async Task SonioxUsesErrorFrameStatusAndFallsBackOncePerFailedClip(int status, int requests)
    {
        using var listener = Listen(out var endpoint);
        var handled = Task.Run(async () =>
        {
            for (var i = 0; i < requests * 2; i++)
            {
                var request = await listener.GetContextAsync();
                using var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
                await Drain(socket);
                await Send(socket, $$"""{"error_code":{{status}},"error_type":"{{(status == 401 ? "unauthenticated" : "service_unavailable")}}","error_message":"do not surface this","tokens":[]}""");
            }
        });
        var fallback = new Local();
        var notices = new List<bool>();
        using var recognizer = Soniox(endpoint, fallback, notices.Add);
        Assert.Equal("local", recognizer.Recognize(Clip).Text);
        Assert.Equal("local", recognizer.Recognize(Clip).Text);
        await handled.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, fallback.Count);
        Assert.Equal(new[] { true }, notices);
    }

    [Fact]
    public async Task SonioxTimesOutWithoutResendingOrReturningPartialText()
    {
        using var listener = Listen(out var endpoint);
        var first = listener.GetContextAsync();
        using var recognizer = Soniox(endpoint, new Local(), timeout: TimeSpan.FromSeconds(1));
        var result = Task.Run(() => recognizer.Recognize(Clip));
        var request = await first.WaitAsync(TimeSpan.FromSeconds(3));
        using var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
        await Drain(socket);
        await Send(socket, """{"tokens":[{"text":"not finished","is_final":true}]}""");
        Assert.Equal("local", (await result.WaitAsync(TimeSpan.FromSeconds(3))).Text);
        Assert.False(listener.GetContextAsync().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ArchiveSonioxDistinguishesRejectedUpgradeFromDisconnect()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint, timeout: TimeSpan.FromSeconds(3));
        var stages = new List<string>();
        var transcription = recognizer.RecognizeArchiveSegmentAsync(Clip, null, stages.Add, CancellationToken.None);
        var request = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(3));
        request.Response.StatusCode = 429;
        request.Response.Close();
        var failure = await Assert.ThrowsAsync<CloudRequestException>(() => transcription);
        Assert.True(failure.RateLimited);
        Assert.Equal(429, failure.Status);
        Assert.Equal(new[] { "connect" }, stages);
    }

    [Fact]
    public async Task ArchiveSonioxTimesOutWithoutTreatingPartialTextAsSuccess()
    {
        using var listener = Listen(out var endpoint);
        using var recognizer = Soniox(endpoint, timeout: TimeSpan.FromSeconds(1));
        var stages = new List<string>();
        var transcription = recognizer.RecognizeArchiveSegmentAsync(Clip, null, stages.Add, CancellationToken.None);
        var request = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(3));
        using var socket = (await request.AcceptWebSocketAsync(null)).WebSocket;
        await Drain(socket);
        await Send(socket, """{"tokens":[{"text":"not finished","is_final":true}]}""");
        var failure = await Assert.ThrowsAsync<CloudRequestException>(() => transcription.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("timeout", failure.Kind);
        Assert.True(failure.Retryable);
        Assert.Equal(new[] { "connect", "send", "wait_finished" }, stages);
    }

    [Fact]
    public async Task DefaultDeadlineAllowsProcessingBeyondTheFormerFourSeconds()
    {
        using var recognizer = new SlowCloudRecognizer();
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        Assert.Equal("completed", result.Text);
        Assert.InRange(CloudSpeechRecognizer.DefaultTimeoutSeconds,
            CloudSpeechRecognizer.MinimumTimeoutSeconds, CloudSpeechRecognizer.MaximumTimeoutSeconds);
    }

    private sealed class SlowCloudRecognizer() : CloudSpeechRecognizer("fixture", null, null, null)
    {
        public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered;
        protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token,
            SpeechVocabulary? vocabulary)
        {
            await Task.Delay(TimeSpan.FromSeconds(4.25), token);
            return new("completed", "en");
        }
    }

    [Fact]
    public void SonioxContextUsesEnabledTermsForTheCurrentTemplateBeforeSpendingBudgetOnTranslations()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var glossary = new Glossary(Path.Combine(directory, "terms.json"));
            glossary.Save(new() { Text = "all", Translations = new() { ["ja"] = "共通", ["en"] = "common" } });
            glossary.Save(new() { Text = "inside", Group = "project" });
            glossary.Save(new() { Text = "disabled", Enabled = false });
            glossary.Save(new() { Text = new string('中', 3000) });
            glossary.SetTemplates("project", ["template"]);
            var selected = SonioxContext.Build(glossary, "template", "ja-JP")!;
            Assert.Equal(new[] { "all", "inside" }, selected.Terms);
            Assert.Equal(new SonioxTranslationTerm("all", "共通"), Assert.Single(selected.TranslationTerms!));
            Assert.Equal(new[] { "all" }, SonioxContext.Build(glossary, "other", null)!.Terms);
            var limited = SonioxContext.Build(glossary.ActiveTerms("template"), "ja", 20)!;
            Assert.Equal(new[] { "all", "inside" }, limited.Terms);
            Assert.Null(limited.TranslationTerms);
        }
        finally { Directory.Delete(directory, true); }
    }

    private static SonioxRecognizer Soniox(Uri endpoint, ISpeechRecognizer? fallback = null, Action<bool>? failed = null,
        Func<SonioxContext?>? context = null, TimeSpan? timeout = null) => new(new UriBuilder(endpoint) { Scheme = "ws" }.Uri,
        "fixture", SonioxRecognizer.DefaultModel, "en-US", context, fallback, failed, timeout);

    private static HttpListener Listen(out Uri endpoint)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add(endpoint.AbsoluteUri);
        listener.Start();
        return listener;
    }

    private static async Task<byte[]> ReadMessage(WebSocket socket, WebSocketMessageType type)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
            Assert.Equal(type, result.MessageType);
            output.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return output.ToArray();
        }
    }

    private static ValueTask Send(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task Drain(WebSocket socket)
    {
        await ReadMessage(socket, WebSocketMessageType.Text);
        await ReadMessage(socket, WebSocketMessageType.Binary);
        await ReadMessage(socket, WebSocketMessageType.Text);
    }

    private sealed class Local : ISpeechRecognizer
    {
        public int Count { get; private set; }
        public int DisposeCount { get; private set; }
        public SpeechCapabilities Capabilities => SpeechCapabilities.WordTimestamps | SpeechCapabilities.RepeatedDecoding;
        public Recognized Recognize(float[] samples) { Count++; return new("local", "en"); }
        public void Dispose() => DisposeCount++;
    }
}
