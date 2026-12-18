using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using HuiYi.Speech;

internal static class SonioxCompareAsync
{
    private sealed record FileToken(string? Text, int? StartMs, int? EndMs, string? TranslationStatus);
    private static readonly MethodInfo Recognize = typeof(SonioxAsyncClient)
        .GetMethod("RecognizeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static async Task<CompareArm> Run(string key, string wav, double seconds, string? language,
        SpeechVocabulary? vocabulary, CompareClip[] clips, CompareBudget budget, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var spans = clips.Select(c => c.Span).ToArray();
        var upload = new UploadMeter(seconds, budget, new FileInfo(wav).Length);
        using var http = new HttpClient(upload) { Timeout = Timeout.InfiniteTimeSpan };
        IReadOnlyList<FileToken> tokens = [];
        string? error = null;
        double? latency = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(12));
        try
        {
            // Use the same actual paid job and remote cleanup path as soniox-file. Its raw timed result
            // is internal; the public import surface reshapes the tokens into a different segmentation.
            var client = new SonioxAsyncClient(key, http);
            var operation = (Task)Recognize.Invoke(client, [new Func<Stream>(() => upload.Open(wav)), new FileInfo(wav).Length,
                seconds, language, vocabulary, null, limit.Token])!;
            await operation;
            latency = upload.TranscriptMs;
            var raw = (IEnumerable)operation.GetType().GetProperty("Result")!.GetValue(operation)!;
            tokens = raw.Cast<object>().Select(t => new FileToken(Field<string>(t, "Text"), Field<int?>(t, "StartMs"),
                Field<int?>(t, "EndMs"), Field<string>(t, "TranslationStatus"))).Where(t =>
                t.Text is not (null or "" or "<fin>" or "<end>") && t.TranslationStatus != "translation").ToArray();
        }
        catch (SonioxFileException e) { error = $"{e.Failure}" + (e.Status is int s ? $" (HTTP {s})" : ""); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { error = "timeout"; }
        var text = spans.Select(_ => new System.Text.StringBuilder()).ToArray();
        var unassigned = 0;
        foreach (var t in tokens)
        {
            var i = SonioxCompareMetrics.Owner(spans, t.StartMs);
            if (i < 0) unassigned++; else text[i].Append(t.Text);
        }
        var rows = spans.Select((span, i) =>
        {
            var value = text[i].ToString().Trim();
            return new CompareRow(i, span.StartMs, span.EndMs, value, value, value.Length > 0 ? latency : null,
                error == null ? value.Length > 0 ? "ok" : "empty" : error == "timeout" ? "timeout" : "failed");
        }).ToArray();
        return new("Async", rows, upload.TotalPcmSeconds, null, upload.UploadAttempts, upload.UploadFailures + (error != null && upload.UploadFailures == 0 ? 1 : 0),
            unassigned, budget.Estimate("Async"), new
            {
                Error = error,
                TotalWallMs = clock.Elapsed.TotalMilliseconds,
                upload.TranscriptMs,
                upload.Requests,
                FullTranscript = string.Concat(tokens.Select(t => t.Text)).Trim(),
                FinalTokens = tokens.Count,
                StartMsPresent = tokens.Count(t => t.StartMs.HasValue),
                EndMsPresent = tokens.Count(t => t.EndMs.HasValue),
            });

        static T? Field<T>(object value, string name) => (T?)value.GetType().GetProperty(name)!.GetValue(value);
    }

    private sealed class UploadMeter(double seconds, CompareBudget budget, long waveLength)
        : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        private CountedStream? stream;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        public int UploadAttempts;
        public int UploadFailures;
        public double TotalPcmSeconds;
        public double? TranscriptMs;
        public List<(string Request, int? Status, double Milliseconds)> Requests { get; } = [];
        public Stream Open(string wav) => stream = new CountedStream(File.OpenRead(wav));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            var upload = request.Method == HttpMethod.Post && path == "/v1/files";
            var submit = request.Method == HttpMethod.Post && path == "/v1/transcriptions";
            var transcript = request.Method == HttpMethod.Get && path.EndsWith("/transcript", StringComparison.Ordinal);
            var id = upload ? budget.Begin("Async", null, ++UploadAttempts, "upload-only", seconds)
                : submit ? budget.Begin("Async", null, 1, "async", seconds) : (int?)null;
            int? status = null;
            var started = clock.Elapsed.TotalMilliseconds;
            try
            {
                var response = await base.SendAsync(request, token);
                status = (int)response.StatusCode;
                return response;
            }
            finally
            {
                // A file upload alone does not create a paid transcription. An ambiguous paid
                // create is conservatively charged in the estimate and is never retried by Core.
                var ok = status is >= 200 and < 300;
                if (upload)
                {
                    var pcm = Math.Max(0, (stream?.ReadBytes ?? 0) - (waveLength - seconds * 32000d)) / 32000d;
                    TotalPcmSeconds += pcm;
                    if (!ok) UploadFailures++;
                    budget.End(id!.Value, pcm, 0, status?.ToString() ?? "transport");
                }
                if (submit) budget.End(id!.Value, 0, ok || status is null or 408 or >= 500 ? seconds : 0, status?.ToString() ?? "transport");
                Requests.Add((upload ? "upload" : submit ? "create" : transcript ? "transcript" : request.Method.Method, status,
                    clock.Elapsed.TotalMilliseconds - started));
                if (transcript && ok) TranscriptMs = clock.Elapsed.TotalMilliseconds;
            }
        }
    }

    private sealed class CountedStream(Stream inner) : Stream
    {
        public long ReadBytes { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int Read(byte[] buffer, int offset, int count)
        { var n = inner.Read(buffer, offset, count); ReadBytes += n; return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { var n = await inner.ReadAsync(buffer, token); ReadBytes += n; return n; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}

internal sealed class CompareBudget(string path) : IDisposable
{
    public const double Limit = 0.30;
    private readonly StreamWriter log = new(new FileStream(path, FileMode.CreateNew)) { AutoFlush = true };
    private readonly List<Charge> costs = [];
    private sealed record Charge(string Arm, int? Clip, int Attempt, string Kind, double Reservation)
    {
        public double? Actual { get; set; }
    }

    public static double Price(string kind, double seconds) => seconds / 3600d * (kind switch
    { "rt" => 0.12, "async" => 0.10, _ => 0 });

    public int Begin(string arm, int? clip, int attempt, string kind, double seconds)
    {
        lock (costs)
        {
            var used = Total;
            var pending = costs.Sum(c => c.Actual.HasValue ? 0 : c.Reservation);
            var reserve = Price(kind, seconds);
            if (used + pending + reserve > Limit) throw new CompareSetupException("The estimated upload budget is exhausted.");
            if (costs.Count == 0) log.WriteLine("utc\tevent\tarm\tsegment_zero_based\tattempt\tkind\taudio_seconds\tcharge_estimate_usd\tsettled_estimate_usd\tother_in_flight_usd\tresult");
            costs.Add(new(arm, clip, attempt, kind, reserve));
            Log("before", costs[^1], seconds, reserve, used, pending, "");
            return costs.Count - 1;
        }
    }

    public void End(int id, double sent, double billingSeconds, string result)
    {
        lock (costs)
        {
            var entry = costs[id];
            entry.Actual = Price(entry.Kind, billingSeconds);
            Log("after", entry, sent, entry.Actual.Value, Total, costs.Sum(c => c.Actual.HasValue ? 0 : c.Reservation), result);
        }
    }

    public double Estimate(string arm) { lock (costs) return costs.Where(c => c.Arm == arm).Sum(c => c.Actual ?? 0); }
    public double Total { get { lock (costs) return costs.Sum(c => c.Actual ?? 0); } }

    private void Log(string phase, Charge c, double seconds, double charge, double total, double pending, string outcome) =>
        log.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow:O}\t{phase}\t{c.Arm}\t{c.Clip}\t{c.Attempt}\t{c.Kind}\t{seconds:F5}\t{charge:F8}\t{total:F8}\t{pending:F8}\t{outcome}"));

    public void Dispose() => log.Dispose();
}
