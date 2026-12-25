using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class SonioxAsyncTests
{
    private const string Key = "fake-soniox-test-key";
    private const string FilePath = "/v1/files";
    private const string Jobs = "/v1/transcriptions";
    private const string Job = Jobs + "/job-id";
    private const string Result = Job + "/transcript";
    private const string RemoteFile = FilePath + "/file-id";
    private const string Words = """
        {"tokens":[
          {"text":"欢迎", "start_ms":100, "end_ms":300, "speaker":"1", "language":"zh"},
          {"text":" A", "start_ms":300, "end_ms":600, "speaker":"1", "language":"en"},
          {"text":"PI", "start_ms":300, "end_ms":600, "speaker":"1", "language":"en"},
          {"text":"。", "start_ms":600, "end_ms":600},
          {"text":" Next", "start_ms":700, "end_ms":900, "speaker":"1", "language":"en"},
          {"text":" speaker", "start_ms":900, "end_ms":1100, "speaker":"1", "language":"en"},
          {"text":"!"},
          {"text":"translated words", "start_ms":0, "end_ms":900, "translation_status":"translation"},
          {"text":"好了。", "start_ms":1125, "end_ms":1450, "speaker":"2", "language":"zh"},
          {"text":"<fin>"}
        ]}
        """;

    [Fact]
    public async Task WholeFileUsesOneJobAndSharedTimedLayoutAndKeepsDecodedCopy()
    {
        var polls = 0;
        var stages = new List<SonioxFileStage>();
        var copy = Path.Combine(Path.GetTempPath(), $"soniox-test-{Guid.NewGuid():N}.wav");
        var vocabulary = new SpeechVocabulary([new() { Text = "API" }], text => (text, []), "ja");
        using var handler = new Fake(async (request, cancellationToken) =>
        {
            Assert.Equal("https://api.soniox.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal(new AuthenticationHeaderValue("Bearer", Key), request.Headers.Authorization);
            if (request.RequestUri.AbsolutePath == FilePath)
            {
                // The optional copy is prepared before the first network request, without VAD.
                Assert.Equal(44 + 2 * 2 * Recognizer.SampleRate, new FileInfo(copy).Length);
                var part = Assert.Single(Assert.IsType<MultipartFormDataContent>(request.Content));
                Assert.Equal("file", part.Headers.ContentDisposition!.Name!.Trim('"'));
                Assert.Equal("audio.wav", part.Headers.ContentDisposition.FileName!.Trim('"'));
                Assert.Equal("RIFF", Encoding.ASCII.GetString((await part.ReadAsByteArrayAsync())[..4]));
            }
            if (request.RequestUri.AbsolutePath == Jobs)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var root = body.RootElement;
                Assert.Equal("stt-async-v6", root.GetProperty("model").GetString());
                Assert.Equal("file-id", root.GetProperty("file_id").GetString());
                Assert.True(root.GetProperty("enable_speaker_diarization").GetBoolean());
                Assert.Equal(new[] { "zh", "en" }, root.GetProperty("language_hints").EnumerateArray().Select(e => e.GetString()));
                Assert.Equal("API", root.GetProperty("context").GetProperty("terms")[0].GetString());
                Assert.False(root.TryGetProperty("translation", out _));
                Assert.False(root.GetProperty("context").TryGetProperty("translation_terms", out _));
            }
            return request.RequestUri.AbsolutePath == Job && request.Method == HttpMethod.Get && polls++ == 0
                ? Reply("""{"status":"processing"}""") : Standard(request, Words);
        });
        using var http = new HttpClient(handler);
        try
        {
            var session = await SonioxFileTranscription.RunAsync("fixture.mp4", new Extractor(), Client(http), "zh-CN,en,auto,zh",
                vocabulary, new OnProgress(stages.Add), CancellationToken.None, prepareArchive: wav => File.Copy(wav, copy));
            Assert.Equal(2, (session.EndedAt!.Value - session.StartedAt).TotalSeconds);
            Assert.False(session.HasAudio); // Only the store, after writing an archive, makes audio available.
            Assert.Collection(session.Lines,
                l => { Assert.Equal("欢迎 API。", l.Src); Assert.Equal(0.1, l.T); Assert.Equal(0.6, l.End); Assert.Equal(1, l.Voice); Assert.Equal("them", l.Speaker); },
                l => { Assert.Equal("Next speaker!", l.Src); Assert.Equal("en", l.SrcLang); Assert.Equal(0.7, l.T); Assert.Equal(1, l.Voice); },
                l => { Assert.Equal("好了。", l.Src); Assert.Equal(1.125, l.T); Assert.Equal(1.45, l.End); Assert.Equal(2, l.Voice); Assert.NotEqual("en", l.SrcLang); });
            Assert.Equal(new[] { SonioxFileStage.Preparing, SonioxFileStage.Uploading, SonioxFileStage.Queued, SonioxFileStage.Processing, SonioxFileStage.Organizing }, stages);
            Assert.Equal(new[] { "POST " + FilePath, "POST " + Jobs, "GET " + Job, "GET " + Job, "GET " + Result, "DELETE " + Job, "DELETE " + RemoteFile }, handler.Requests);
        }
        finally { File.Delete(copy); }
    }

    [Fact]
    public async Task PollRetries429And5xxAndTimeoutForTheSameId()
    {
        var attempts = 0;
        var delays = new List<double>();
        using var handler = new Fake((request, _) =>
        {
            if (request.Method != HttpMethod.Get || request.RequestUri!.AbsolutePath != Job)
                return Task.FromResult(Standard(request));
            var response = attempts++ switch
            {
                0 => Reply(Key, HttpStatusCode.TooManyRequests),
                1 => Reply(Key, HttpStatusCode.BadGateway),
                2 => throw new TaskCanceledException(Key),
                _ => Reply("""{"status":"completed"}"""),
            };
            if (attempts == 1) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var client = new SonioxAsyncClient(Key, http, (delay, token) => { delays.Add(delay.TotalSeconds); return Task.CompletedTask; });
        await client.RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None);
        Assert.Equal(new double[] { 3, 7, 4, 8 }, delays);
        Assert.Equal(1, handler.Requests.Count(r => r == "POST " + Jobs));
        AssertCleanup(handler);
    }

    [Theory]
    [InlineData("upload-401", SonioxFileFailure.Unauthorized)]
    [InlineData("upload-timeout", SonioxFileFailure.Network)]
    [InlineData("create-429", SonioxFileFailure.Throttled)]
    [InlineData("create-503", SonioxFileFailure.CreateUncertain)]
    [InlineData("create-timeout", SonioxFileFailure.CreateUncertain)]
    [InlineData("job-error", SonioxFileFailure.Service)]
    [InlineData("empty", SonioxFileFailure.NoText)]
    public async Task ErrorsHaveDistinctOutcomesNeverResubmitAndCleanKnownResources(string failure, SonioxFileFailure expected)
    {
        const string privateText = "fixture-private-transcript";
        var log = new List<string>();
        using var handler = new Fake((request, _) => Task.FromResult((failure, request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("upload-401", "POST", FilePath) => Reply(Key, HttpStatusCode.Unauthorized),
            ("upload-timeout", "POST", FilePath) => throw new TaskCanceledException(Key),
            ("create-429", "POST", Jobs) => Reply(Key, HttpStatusCode.TooManyRequests),
            ("create-503", "POST", Jobs) => Reply(Key, HttpStatusCode.ServiceUnavailable),
            ("create-timeout", "POST", Jobs) => throw new TimeoutException(Key),
            ("job-error", "GET", Job) => Reply($$"""{"status":"error","error_message":"{{Key}} {{privateText}}"}"""),
            ("job-error", "DELETE", Job) => Reply(Key + privateText, HttpStatusCode.BadGateway),
            _ => Standard(request),
        }));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<SonioxFileException>(() => SonioxFileTranscription.RunAsync("fixture.wav", new Extractor(), Client(http, log.Add),
            null, null, null, CancellationToken.None));
        Assert.Equal(expected, error.Failure);
        Assert.DoesNotContain(Key, error.ToString());
        Assert.DoesNotContain(privateText, error.ToString());
        if (failure == "job-error")
        {
            Assert.Contains("soniox async: cleanup failed (transcription, status=502)", log);
            Assert.DoesNotContain(log, line => line.Contains(Key) || line.Contains(privateText));
        }
        if (failure.StartsWith("upload", StringComparison.Ordinal))
            Assert.Equal(Enumerable.Repeat("POST " + FilePath, failure == "upload-timeout" ? 2 : 1), handler.Requests);
        else
        {
            Assert.Single(handler.Requests.Where(r => r == "POST " + Jobs));
            if (failure.StartsWith("create", StringComparison.Ordinal))
                Assert.Equal(new[] { "POST " + FilePath, "POST " + Jobs, "DELETE " + RemoteFile }, handler.Requests);
            else AssertCleanup(handler);
        }
    }

    [Fact]
    public async Task CancelDuringPollStillDeletesJobThenFileUsingFreshToken()
    {
        using var stop = new CancellationTokenSource();
        using var handler = new Fake(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == Job)
            {
                stop.Cancel();
                await Task.Delay(Timeout.Infinite, token);
            }
            Assert.False(token.IsCancellationRequested);
            return Standard(request);
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http).RecognizeAsync(Audio, 1, 1, null, null, null, stop.Token));
        AssertCleanup(handler);
    }

    [Fact]
    public async Task OverFiveHoursNeverUploads()
    {
        using var handler = new Fake((_, _) => throw new InvalidOperationException("Must not send"));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<SonioxFileException>(() => SonioxFileTranscription.RunAsync("long.mp4",
            new Extractor(SonioxAsyncClient.MaximumSeconds + 0.001), Client(http), null, null, null, CancellationToken.None));
        Assert.Equal(SonioxFileFailure.DurationLimit, error.Failure);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GroupedArchiveCountsEmptySeparatelyWithoutRetryingIt()
    {
        using var archive = new ArchiveTranscription("fixture", 1);
        archive.AddSegment(0, [0]);
        archive.AddSegment(Recognizer.SampleRate, [1]);
        archive.AddSegment(2 * Recognizer.SampleRate, [2]);
        ArchiveTranscriptProgress? latest = null;
        await archive.RunAsync((samples, _, _) => samples[0] switch
        {
            0 => Task.FromResult(new Recognized("words", "en")),
            1 => Task.FromResult(new Recognized("", "")),
            _ => throw new CloudRequestException("test", retryable: false),
        }, false, new ArchiveProgress(p => latest = p), CancellationToken.None);
        Assert.Equal(1, latest!.WithTranscript);
        Assert.Equal(1, latest.Empty);
        Assert.Equal(1, latest.Failed);
        await archive.RunAsync((samples, _, _) =>
        {
            Assert.Equal(2, samples[0]);
            return Task.FromResult(new Recognized("more words", "en"));
        }, true, null, CancellationToken.None);
        Assert.Equal(1, archive.EmptyCount);
        Assert.Equal(2, archive.WithTranscriptCount);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(400)]
    [InlineData(402)]
    [InlineData(413)]
    public async Task PermanentUploadErrorsAreNotRetriedOrRedirected(int status)
    {
        Assert.False(SonioxAsyncClient.SharedHttpFollowsRedirects);
        using var handler = new Fake((request, _) =>
        {
            var response = Reply(Key, (HttpStatusCode)status);
            response.Headers.Location = new Uri("https://example.invalid/");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var ex = await Assert.ThrowsAsync<SonioxFileException>(() => Client(http).RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None));
        Assert.Equal(SonioxFileFailure.Refused, ex.Failure);
        Assert.Equal(status, ex.Status);
        Assert.DoesNotContain(Key, ex.ToString());
        Assert.Equal(new[] { "POST " + FilePath }, handler.Requests);
    }

    [Fact]
    public async Task UploadTimeoutScalesAndTransportRetryReopensTheWave()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), SonioxAsyncClient.UploadTimeout(40_000_000));
        Assert.Equal(TimeSpan.FromMinutes(20), SonioxAsyncClient.UploadTimeout(300_000_000));
        var attempts = 0;
        using var handler = new Fake(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == FilePath)
            {
                var part = Assert.Single(Assert.IsType<MultipartFormDataContent>(request.Content));
                Assert.Equal(new byte[] { 1, 2 }, await part.ReadAsByteArrayAsync(token));
                if (++attempts == 1) throw new IOException(Key);
            }
            return Standard(request);
        });
        using var http = new HttpClient(handler);
        await Client(http).RecognizeAsync(() => new MemoryStream([1, 2]), 2, 1, null, null, null, CancellationToken.None);
        Assert.Equal(2, attempts);
        Assert.Single(handler.Requests.Where(r => r == "POST " + Jobs));
        AssertCleanup(handler);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelDuringUploadOrCreateDoesNotResubmit(bool duringCreate)
    {
        using var stop = new CancellationTokenSource();
        using var handler = new Fake(async (request, token) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == (duringCreate ? Jobs : FilePath))
            {
                stop.Cancel();
                if (!duringCreate) await Task.Delay(Timeout.Infinite, token);
                Assert.False(token.IsCancellationRequested); // Allow the in-flight create to supply its cleanup ID.
            }
            return Standard(request);
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http).RecognizeAsync(Audio, 1, 1, null, null, null, stop.Token));
        Assert.Equal(duringCreate
            ? new[] { "POST " + FilePath, "POST " + Jobs, "DELETE " + Job, "DELETE " + RemoteFile }
            : new[] { "POST " + FilePath }, handler.Requests);
    }

    [Fact]
    public async Task SuccessfulJobSurvivesCleanupFailureAndRetriesTranscriptReads()
    {
        var resultReads = 0;
        var log = new List<string>();
        using var handler = new Fake((request, _) => Task.FromResult((request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", Result) when ++resultReads == 1 => throw new IOException(Key),
            ("DELETE", Job) => Reply(Key, HttpStatusCode.BadGateway),
            _ => Standard(request, Words),
        }));
        using var http = new HttpClient(handler);
        var words = await Client(http, log.Add).RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None);
        Assert.NotEmpty(words);
        Assert.Equal(2, resultReads);
        Assert.Equal("soniox async: cleanup failed (transcription, status=502)", Assert.Single(log));
        AssertCleanup(handler);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FiveConsecutive500ResponsesStopPollingOrFetchingTranscript(bool transcript)
    {
        var failing = transcript ? Result : Job;
        using var handler = new Fake((request, _) => Task.FromResult(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == failing
            ? Reply(Key, HttpStatusCode.InternalServerError) : Standard(request)));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<SonioxFileException>(() => Client(http).RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None));
        Assert.Equal(500, error.Status);
        Assert.Equal(5, handler.Requests.Count(r => r == "GET " + failing));
        Assert.Single(handler.Requests.Where(r => r == "POST " + Jobs));
        AssertCleanup(handler);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedRetryBudgetAndPaidJobDeadlineAreDistinct(bool totalDeadline)
    {
        var clock = new ManualClock();
        var elapsed = new List<SonioxFileProgress>();
        var delays = new List<TimeSpan>();
        using var handler = new Fake((request, _) => Task.FromResult(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == Job
            ? totalDeadline ? Reply("""{"status":"processing"}""") : throw new IOException(Key) : Standard(request)));
        using var http = new HttpClient(handler);
        var client = new SonioxAsyncClient(Key, http, (delay, _) =>
        {
            delays.Add(delay);
            clock.Ticks += totalDeadline ? TimeSpan.FromHours(1).Ticks : delay.Ticks;
            return Task.CompletedTask;
        }, clock);
        var error = await Assert.ThrowsAsync<SonioxFileException>(() => client.RecognizeAsync(Audio, 1, 1, null, null,
            new OnFileProgress(elapsed.Add), CancellationToken.None));
        Assert.Equal(totalDeadline ? SonioxFileFailure.JobTimeout : SonioxFileFailure.Network, error.Failure);
        Assert.Contains(elapsed, report => report.Elapsed > TimeSpan.Zero);
        Assert.Equal(totalDeadline, error.RemoteCleanupCompleted);
        if (!totalDeadline)
        {
            Assert.True(delays.Count > 10);
            Assert.All(delays, delay => Assert.InRange(delay.TotalSeconds, 2, 30));
            Assert.InRange(delays.Skip(1).Sum(delay => delay.TotalSeconds), 570, 600);
        }
        AssertCleanup(handler);
    }

    [Fact]
    public async Task PaidTranscriptRecoversAfterMany503sAndASeparatePollingStreak()
    {
        var polls = 0;
        var reads = 0;
        var clock = new ManualClock();
        using var handler = new Fake((request, _) => Task.FromResult((request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", Job) when ++polls <= 15 => Reply(Key, HttpStatusCode.ServiceUnavailable),
            ("GET", Result) when ++reads <= 15 => Reply(Key, HttpStatusCode.ServiceUnavailable),
            _ => Standard(request, Words),
        }));
        using var http = new HttpClient(handler);
        var client = new SonioxAsyncClient(Key, http, (delay, _) =>
        {
            clock.Ticks += delay.Ticks;
            return Task.CompletedTask;
        }, clock);
        Assert.NotEmpty(await client.RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None));
        Assert.Equal(16, polls);
        Assert.Equal(16, reads);
        Assert.True(clock.Ticks > TimeSpan.FromMinutes(10).Ticks);
        AssertCleanup(handler);
    }

    [Fact]
    public async Task LongServiceCooldownAndSlowRequestDoNotSpendRetryBackoffBudget()
    {
        var clock = new ManualClock();
        var attempts = 0;
        var waits = new List<TimeSpan>();
        using var handler = new Fake((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == Job)
            {
                if (++attempts == 1)
                {
                    var throttle = Reply(Key, HttpStatusCode.TooManyRequests);
                    throttle.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(11));
                    return Task.FromResult(throttle);
                }
                if (attempts <= 14)
                {
                    clock.Ticks += TimeSpan.FromMinutes(1).Ticks;
                    throw new TimeoutException(Key);
                }
            }
            return Task.FromResult(Standard(request, Words));
        });
        using var http = new HttpClient(handler);
        var client = new SonioxAsyncClient(Key, http, (delay, _) =>
        {
            waits.Add(delay);
            clock.Ticks += delay.Ticks;
            return Task.CompletedTask;
        }, clock);
        Assert.NotEmpty(await client.RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None));
        Assert.Equal(TimeSpan.FromMinutes(11), waits[1]);
        Assert.Equal(15, attempts);
        AssertCleanup(handler);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(409)]
    public async Task MissingJobHasAnExplicitFailure(int status)
    {
        using var handler = new Fake((request, _) => Task.FromResult(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == Result
            ? Reply(Key, (HttpStatusCode)status) : Standard(request)));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<SonioxFileException>(() => Client(http).RecognizeAsync(Audio, 1, 1, null, null, null, CancellationToken.None));
        Assert.Equal(SonioxFileFailure.JobMissing, error.Failure);
        Assert.Equal(status, error.Status);
        AssertCleanup(handler);
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private sealed class OnFileProgress(Action<SonioxFileProgress> report) : IProgress<SonioxFileProgress>
    { public void Report(SonioxFileProgress value) => report(value); }

    private static MemoryStream Audio() => new([0]);

    private static SonioxAsyncClient Client(HttpClient http, Action<string>? log = null) => new(Key, http, (_, ct) =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }, log: log);

    private static void AssertCleanup(Fake handler) => Assert.Equal(new[] { "DELETE " + Job, "DELETE " + RemoteFile }, handler.Requests.TakeLast(2));

    private static HttpResponseMessage Standard(HttpRequestMessage request, string result = """{"tokens":[]}""") =>
        (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("POST", FilePath) => Reply("""{"id":"file-id"}"""),
            ("POST", Jobs) => Reply("""{"id":"job-id","status":"queued"}"""),
            ("GET", Job) => Reply("""{"status":"completed"}"""),
            ("GET", Result) => Reply(result),
            ("DELETE", Job or RemoteFile) => new(HttpStatusCode.NoContent),
            _ => throw new InvalidOperationException("Unexpected fake request"),
        };

    private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return send(request, token);
        }
    }

    private sealed class OnProgress(Action<SonioxFileStage> report) : IProgress<SonioxFileProgress>
    { public void Report(SonioxFileProgress value) => report(value.Stage); }

    private sealed class ArchiveProgress(Action<ArchiveTranscriptProgress> report) : IProgress<ArchiveTranscriptProgress>
    { public void Report(ArchiveTranscriptProgress value) => report(value); }

    private sealed class Extractor(double seconds = 2) : IMediaAudioExtractor
    {
        public Task<MediaAudioInput> OpenAsync(string path, IProgress<double>? progress, CancellationToken token) =>
            Task.FromResult(new MediaAudioInput(new Source(), seconds));
    }

    private sealed class Source : IFiniteAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action? Finished;
        public event Action<string>? Failed { add { } remove { } }
        public void Start()
        {
            Samples?.Invoke(new float[2 * Recognizer.SampleRate]);
            Finished?.Invoke();
        }
        public void Stop() { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelDuringPollStillAttemptsBothDeletesUsingFreshToken(bool jobIsStillProcessing)
    {
        using var stop = new CancellationTokenSource();
        using var handler = new Fake(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == Job)
            {
                stop.Cancel();
                await Task.Delay(Timeout.Infinite, token);
            }
            Assert.False(token.IsCancellationRequested);
            return jobIsStillProcessing && request.Method == HttpMethod.Delete && request.RequestUri!.AbsolutePath == Job
                ? Reply("", HttpStatusCode.Conflict) : Standard(request);
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http, _ => { }).RecognizeAsync(Audio, 1, 1, null, null, null, stop.Token));
        AssertCleanup(handler);
    }

    [Fact]
    public async Task DecliningConsentDoesNotDecodeOrContactSoniox()
    {
        using var handler = new Fake((_, _) => throw new InvalidOperationException("Must not send"));
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SonioxFileTranscription.RunAsync("fixture",
            (_, _) => throw new InvalidOperationException("Must not decode"), Client(http), () => false,
            null, null, null, CancellationToken.None));
        Assert.Empty(handler.Requests);
    }
}
