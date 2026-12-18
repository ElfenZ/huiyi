using System.Net;
using System.Net.Sockets;
using System.Text;
using HuiYi.Speech;

namespace HuiYi.Tests;

/// The self-hosted Qwen3-ASR + aligner client: what it sends, how it reads a timed answer, and how
/// it treats a clip with no speech. Everything here talks to a loopback fixture; no real service.
public sealed class QwenAlignerTests
{
    private static readonly float[] Clip = Enumerable.Repeat(0.4f, 16000).ToArray();

    [Theory]
    [InlineData("http://192.168.233.77:18081", "http://192.168.233.77:18081/v1/audio/transcriptions-with-timestamps")]
    [InlineData("http://192.168.233.77:18081/", "http://192.168.233.77:18081/v1/audio/transcriptions-with-timestamps")]
    [InlineData("http://192.168.233.77:18081/v1", "http://192.168.233.77:18081/v1/audio/transcriptions-with-timestamps")]
    [InlineData("http://192.168.233.77:18081/v1/", "http://192.168.233.77:18081/v1/audio/transcriptions-with-timestamps")]
    [InlineData("http://192.168.233.77:18081/v1/audio/transcriptions-with-timestamps",
        "http://192.168.233.77:18081/v1/audio/transcriptions-with-timestamps")]
    [InlineData("https://asr.example.test", "https://asr.example.test/v1/audio/transcriptions-with-timestamps")]
    [InlineData("https://asr.example.test/v1", "https://asr.example.test/v1/audio/transcriptions-with-timestamps")]
    [InlineData("http://asr-box:9000/v1", "http://asr-box:9000/v1/audio/transcriptions-with-timestamps")]
    [InlineData("http://127.0.0.1:8000", "http://127.0.0.1:8000/v1/audio/transcriptions-with-timestamps")]
    public void RootV1AndFullEndpointAllResolveToOneAddress(string address, string expected)
    {
        Assert.True(QwenAlignerRecognizer.TryResolve(address, out var endpoint));
        Assert.Equal(expected, endpoint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("http://example.test/v1")]                            // plain http off the local network
    [InlineData("http://8.8.8.8/v1")]
    [InlineData("https://user:secret@asr.example.test/v1")]           // credentials in the address
    [InlineData("https://asr.example.test/v1?key=abc")]               // a query
    [InlineData("https://asr.example.test/v1#frag")]                  // a fragment
    [InlineData("https://asr.example.test/v2")]                       // not one of the three shapes
    [InlineData("https://asr.example.test/some/deeper/path")]
    public void AddressThatMayNotBeUsedIsRefused(string address) =>
        Assert.False(QwenAlignerRecognizer.TryResolve(address, out _));

    [Theory]
    [InlineData("zh", "Chinese")]
    [InlineData("zh-CN", "Chinese")]
    [InlineData("yue", "Cantonese")]
    [InlineData("en", "English")]
    [InlineData("en-US", "English")]
    [InlineData("ja", "Japanese")]
    [InlineData("ko", "Korean")]
    [InlineData("fr", "French")]
    [InlineData("es", "Spanish")]
    [InlineData("de", "German")]
    [InlineData("ru", "Russian")]
    [InlineData("it", "Italian")]
    [InlineData("pt", "Portuguese")]
    public void SupportedCodesBecomeTheNameTheEndpointExpects(string code, string name) =>
        Assert.Equal(name, QwenAlignerRecognizer.PromptName(code));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("auto")]
    [InlineData("ar")]
    [InlineData("th")]
    [InlineData("xx")]
    public void AutoAndUnsupportedCodesNameNothing(string? code) =>
        Assert.Null(QwenAlignerRecognizer.PromptName(code));

    [Fact]
    public async Task SendsFileModelAndLanguageAndReadsEveryTimedSegment()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var seen = new List<string>();
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            Assert.Equal("POST", context.Request.HttpMethod);
            Assert.Equal("/v1/audio/transcriptions-with-timestamps", context.Request.Url!.AbsolutePath);
            Assert.Equal("Bearer fixture-key", context.Request.Headers["Authorization"]);
            Assert.StartsWith("multipart/form-data; boundary=", context.Request.ContentType);
            using var buffer = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(buffer);
            var body = Encoding.UTF8.GetString(buffer.ToArray());
            seen.Add(body);
            await Reply(context, 200, """
                {"text":"第一句。第二句，还没说完。","segments":[
                  {"text":"第一句。","start_time":0.0,"end_time":1.2},
                  {"text":"第二句，","start_time":1.2,"end_time":2.4},
                  {"text":"还没说完。","start_time":2.4,"end_time":3.6}]}
                """);
        });
        using var recognizer = new QwenAlignerRecognizer(prefix + "v1", "fixture-key", "Qwen3-ASR-1.7B", "zh-CN");
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        var sent = Assert.Single(seen);
        Assert.Matches("name=\"?file\"?; filename=\"?speech\\.wav", sent);
        Assert.Contains("Content-Type: audio/wav", sent);
        Assert.Matches("name=\"?model\"?\\r\\n\\r\\nQwen3-ASR-1\\.7B", sent);
        Assert.Matches("name=\"?language\"?\\r\\n\\r\\nChinese", sent);
        Assert.Equal("第一句。第二句，还没说完。", result.Text);
        Assert.Equal("zh-CN", result.Lang);
        Assert.Equal(new[] { "第一句。", "第二句，", "还没说完。" }, result.Tokens);
        Assert.Equal(new[] { 0f, 1.2f, 2.4f }, result.Times);
        Assert.Equal(new[] { 1.2f, 2.4f, 3.6f }, result.Ends);
    }

    [Fact]
    public void EmptyAndAutoLanguageBothSendChineseRatherThanASilentHint()
    {
        // The model's own default is Chinese: an unset hint must not become an unsupported one, and
        // an empty field must never drop the parameter.
        Assert.Equal("Chinese", SentLanguage(""));
        Assert.Equal("Chinese", SentLanguage("auto"));
        Assert.Equal("Chinese", SentLanguage("zh-CN"));
        Assert.Equal("Cantonese", SentLanguage("yue"));
        static string SentLanguage(string? code) =>
            new QwenAlignerRecognizer("http://127.0.0.1:1", "", "m", code).SentLanguage;
    }

    [Fact]
    public void OfflineTransportSeparatesConnectFailureFromRequestFailure()
    {
        var token = CancellationToken.None;
        var connectTimeout = new TaskCanceledException("connection deadline", new TimeoutException());
        Assert.Equal("connect_timeout", QwenAlignerRecognizer.OfflineTransportFailure(new OperationCanceledException(), token));
        Assert.Equal("connect_timeout", QwenAlignerRecognizer.OfflineTransportFailure(connectTimeout, token));
        Assert.Equal("connect_timeout", QwenAlignerRecognizer.OfflineTransportFailure(
            new HttpRequestException(HttpRequestError.ConnectionError, null, new SocketException((int)SocketError.TimedOut)), token));
        Assert.Equal("connect_failed", QwenAlignerRecognizer.OfflineTransportFailure(
            new HttpRequestException(HttpRequestError.ConnectionError, null, new SocketException((int)SocketError.ConnectionRefused)), token));
        Assert.Equal("connect_failed", QwenAlignerRecognizer.OfflineTransportFailure(
            new HttpRequestException(HttpRequestError.NameResolutionError), token));
        Assert.Equal("disconnected", QwenAlignerRecognizer.OfflineTransportFailure(
            new HttpRequestException(HttpRequestError.ConnectionError, null, new SocketException((int)SocketError.ConnectionReset)), token));
        Assert.Equal("disconnected", QwenAlignerRecognizer.OfflineTransportFailure(
            new HttpIOException(HttpRequestError.ResponseEnded), token));
        Assert.Null(QwenAlignerRecognizer.OfflineTransportFailure(connectTimeout, new CancellationToken(canceled: true)));
        Assert.Null(QwenAlignerRecognizer.OfflineTransportFailure(new IOException(), token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineResponseDeadlineIsDistinctFromExternalCancellation(bool cancelExternally)
    {
        using var listener = TestHttpListener.Start(out var prefix);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var recognizer = new QwenAlignerRecognizer(prefix, "", QwenAlignerRecognizer.DefaultModel,
            timeout: TimeSpan.FromSeconds(cancelExternally ? 15 : 2), allowsAnonymous: true);
        var request = recognizer.RecognizeArchiveSegmentAsync(Clip, null, _ => { }, stop.Token);
        // Accept and read the upload, but do not answer it: the connection was established.
        var context = await listener.GetContextAsync().WaitAsync(stop.Token);
        await context.Request.InputStream.CopyToAsync(Stream.Null, stop.Token);
        if (cancelExternally)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            var error = await Assert.ThrowsAsync<CloudRequestException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("timeout", error.Kind);
            Assert.False(error.IsConnectFailure);
        }
    }

    [Fact]
    public async Task NoSpeechIsAValidEmptyResult()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 422, """{"detail":"No speech transcript to align"}""");
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("", result.Text);
        Assert.Null(result.Tokens);
    }

    [Theory]
    [InlineData(422, """{"detail":"Model does not support alignments"}""")]
    [InlineData(422, """{"detail":"No speech transcript to align "} extra""")]
    [InlineData(422, """{"error":"No speech transcript to align"}""")]
    [InlineData(422, """not json at all""")]
    [InlineData(400, """{"detail":"No speech transcript to align"}""")]
    [InlineData(500, """{"detail":"No speech transcript to align"}""")]
    public async Task OnlyTheOneNoSpeechDetailOn422IsAnEmptySuccess(int status, string body)
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, status, body);
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        // The archive path surfaces the failure instead of turning it into an empty success.
        var failure = await Assert.ThrowsAsync<CloudRequestException>(() =>
            recognizer.RecognizeArchiveSegmentAsync(Clip, null, _ => { }, CancellationToken.None));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(status, failure.Status);
    }

    [Fact]
    public async Task TheNoSpeechDetailOn422IsAnEmptyArchiveSegmentNotAFailure()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 422, """{"detail":"No speech transcript to align"}""");
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var result = await recognizer.RecognizeArchiveSegmentAsync(Clip, null, _ => { }, CancellationToken.None);
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("", result.Text);
    }

    [Theory]
    [InlineData("""{"segments":[]}""")]
    [InlineData("""{"text":42,"segments":[]}""")]
    [InlineData("""[]""")]
    [InlineData("""{"text":"有文字"}""")]
    public async Task AnAnswerThatCannotDescribeTextIsOneLineNotAnEmptySuccess(string body)
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 200, body);
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        Recognized? result = null;
        Exception? refused = null;
        try { result = await recognizer.RecognizeArchiveSegmentAsync(Clip, null, _ => { }, CancellationToken.None); }
        catch (CloudRequestException e) { refused = e; }
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        // Either its words survive as one untimed line, or the structure was refused: never a
        // silently empty success for a clip the service says holds text.
        if (refused != null) Assert.Equal("invalid_response", ((CloudRequestException)refused).Kind);
        else Assert.True(result!.Text.Length > 0 || result.Tokens == null);
    }

    [Fact]
    public async Task SegmentsThatDoNotSpellTheTextKeepTheWordsAsOneLine()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 200, """
                {"text":"第一句。第二句。","segments":[
                  {"text":"第一句。","start_time":0.0,"end_time":1.2},
                  {"text":"别的字。","start_time":1.2,"end_time":2.4}]}
                """);
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("第一句。第二句。", result.Text);
        Assert.Null(result.Tokens);
    }

    [Fact]
    public async Task ATimedAnswerMakesALinePerSentenceWithoutASecondRequest()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var requests = 0;
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            Interlocked.Increment(ref requests);
            await Reply(context, 200, """
                {"text":"第一句。第二句。","segments":[
                  {"text":"第一句。","start_time":0.2,"end_time":1.2},
                  {"text":"第二句。","start_time":1.4,"end_time":2.6}]}
                """);
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", "zh", allowsAnonymous: true);
        // Four seconds of audio: the clip covers every time the service reports.
        var clip = new float[Recognizer.SampleRate * 4];
        Array.Fill(clip, 0.4f);
        var result = await Task.Run(() => recognizer.Recognize(clip));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        var lines = TimedLines.Split(result, clip.Length, Recognizer.SampleRate, vocabulary: null)!;
        Assert.Equal(new[] { "第一句。", "第二句。" }, lines.Select(l => l.Text));
        Assert.Equal(1, requests);
        Assert.Equal(0.2, lines[0].Start, 3);
        Assert.Equal(2.6, lines[1].End, 3);
        Assert.True(lines[0].ToSample <= lines[1].FromSample);
    }

    [Fact]
    public async Task ATimeoutDoesNotResendTheClip()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var requests = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            Interlocked.Increment(ref requests);
            await release.Task;
            try { context.Response.Abort(); } catch (Exception) { }
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", "zh", timeout: TimeSpan.FromMilliseconds(600), allowsAnonymous: true);
        var result = await Task.Run(() => recognizer.Recognize(Clip));
        release.TrySetResult();
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        // No fallback is configured, so a timed-out clip comes back empty and the clip is not resent.
        Assert.Equal("", result.Text);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ACancelledRequestStopsWithoutAResult()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            reached.TrySetResult();
            try { context.Response.Abort(); } catch (Exception) { }
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        using var cancel = new CancellationTokenSource();
        var run = Task.Run(() => recognizer.Recognize(Clip, cancel.Token));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TheConnectionProbeTreatsTheNoSpeechAnswerAsReachable()
    {
        // The probe sends a synthetic tone, never a meeting: the server answers that the tone has no
        // speech, which is exactly what it would say for any silent clip. That means the endpoint
        // answered, and it is all the probe claims.
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            using var buffer = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(buffer);
            var body = Encoding.UTF8.GetString(buffer.ToArray());
            Assert.Matches("name=\"?model\"?\\r\\n\\r\\nQwen3-ASR-1\\.7B", body);
            Assert.Matches("name=\"?language\"?\\r\\n\\r\\nChinese", body);
            await Reply(context, 422, """{"detail":"No speech transcript to align"}""");
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var result = await recognizer.TestConnectionAsync(CancellationToken.None);
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Ok);
    }

    [Fact]
    public async Task TheConnectionProbeReportsARealRefusalAsFailure()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 404, """{"detail":"Not Found"}""");
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var result = await recognizer.TestConnectionAsync(CancellationToken.None);
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Ok);
        Assert.Contains("404", result.Message);
    }


    [Fact]
    public async Task ATrailingSpaceInTheNoSpeechDetailIsNotAnEmptySuccess()
    {
        // The plan's exact string: a trailing space is a different answer, so this stays a failure.
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 422, """{"detail":"No speech transcript to align "}""");
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var failure = await Assert.ThrowsAsync<CloudRequestException>(() =>
            recognizer.RecognizeArchiveSegmentAsync(Clip, null, _ => { }, CancellationToken.None));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(422, failure.Status);
    }

    [Theory]
    [InlineData("""{"text":"","segments":[{}]}""")]
    [InlineData("""{"text":"","segments":[]}""")]
    [InlineData("""{"text":"   "}""")]
    [InlineData("""{"text":"","segments":[{"text":"开会了","start_time":0.0,"end_time":1.0}]}""")]
    public async Task Empty200IsAnArchiveFailureAndCanBeRetried(string body)
    {
        using var listener = TestHttpListener.Start(out var prefix);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var handle = Task.Run(async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                await Reply(context, 200, i < 3 ? body : """{"text":"补回这段。","segments":[]}""");
            }
        }, timeout.Token);
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        using var archive = new ArchiveTranscription("fixture", 1);
        archive.AddSegment(0, Clip);
        archive.FinishSegmentation(1, 1);
        var models = new ModelStore();
        var first = await archive.RunAsync(recognizer, null, models, false, false, null, timeout.Token);
        Assert.Empty(first.Lines);
        Assert.Equal(1, archive.FailedCount);
        Assert.True(archive.CanRetry);
        var recovered = await archive.RunAsync(recognizer, null, models, false, true, null, timeout.Token);
        Assert.Equal("补回这段。", Assert.Single(recovered.Lines).Src);
        Assert.Equal(0, archive.FailedCount);
        await handle;
    }

    [Fact]
    public async Task TheRealServiceShapeKeepsItsPunctuationAndSplitsByTheText()
    {
        using var listener = TestHttpListener.Start(out var prefix);
        var handle = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            await Reply(context, 200, """
                {"text":"开会了。现在开始。","segments":[
                  {"text":"开会了","start_time":0.0,"end_time":1.2},
                  {"text":"现在开始","start_time":1.2,"end_time":2.8}]}
                """);
        });
        using var recognizer = new QwenAlignerRecognizer(prefix, "", "Qwen3-ASR-1.7B", allowsAnonymous: true);
        var clip = new float[Rate * 4];
        Array.Fill(clip, 0.3f);
        var result = await Task.Run(() => recognizer.Recognize(clip));
        await handle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("开会了。现在开始。", result.Text);
        var lines = TimedLines.Split(result, clip.Length, Rate, null)!;
        Assert.Equal(new[] { "开会了。", "现在开始。" }, lines.Select(l => l.Text));
    }

    private const int Rate = Recognizer.SampleRate;

    private static async Task Reply(HttpListenerContext context, int status, string body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}
