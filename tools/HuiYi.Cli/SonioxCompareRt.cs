using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HuiYi.Speech;

internal sealed record CompareClip(CompareSpan Span, float[] Samples);
internal sealed record CompareRow(int Index, double StartMs, double EndMs, string Text, string? TextAtRelease,
    double? LatencyMs, string Status, string? Release = null, double? FirstFinalMs = null, int LateTokens = 0);
internal sealed record CompareArm(string Name, CompareRow[] Rows, double SentSeconds, double? ConnectionSeconds,
    int Requests, int FailedRequests, int? UnassignedTokens, double EstimatedUsd, object Diagnostics);

internal static class SonioxCompareRt
{
    private const int Rate = Recognizer.SampleRate;
    private const double BytesPerSecond = Rate * 2d;
    private const int ReleaseTimeoutMs = 8000;
    private static readonly HttpMessageInvoker Connection = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private static readonly JsonSerializerOptions ContextJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] WithContext(byte[] start, IEnumerable<string> history)
    {
        var root = JsonNode.Parse(start)!.AsObject();
        var context = root["context"]?.AsObject() ?? new JsonObject();
        string text = "";
        foreach (var previous in history.Reverse())
        {
            var proposed = text.Length == 0 ? previous : previous + "\n" + text;
            context["text"] = proposed;
            // Budget structural/escape bytes too. Keep all baseline terms identical; discard older text first.
            if (Encoding.UTF8.GetByteCount(context.ToJsonString(ContextJson)) > 7800) break;
            text = proposed;
        }
        if (text.Length == 0) return start;
        context["text"] = text;
        if (root["context"] == null) root["context"] = context;
        return Encoding.UTF8.GetBytes(root.ToJsonString(ContextJson));
    }

    public static async Task<CompareArm> Segmented(string name, string key, byte[] config, CompareClip[] clips,
        bool withHistory, CompareBudget budget, CancellationToken token)
    {
        var rows = new CompareRow[clips.Length];
        var calls = new List<(int Index, Exchange Result)>();
        var history = new Queue<string>();
        using var gate = new SemaphoreSlim(withHistory ? 1 : 2);
        async Task Segment(int i)
        {
            await gate.WaitAsync(token);
            try
            {
                var clip = clips[i];
                var audio = new byte[clip.Samples.Length * 2];
                for (var j = 0; j < clip.Samples.Length; j++)
                    BinaryPrimitives.WriteInt16LittleEndian(audio.AsSpan(j * 2, 2),
                        (short)(Math.Clamp(clip.Samples[j], -1f, 1f) * short.MaxValue));
                var frame = withHistory ? WithContext(config, history) : config;
                var run = await Attempt(name, i, key, frame, audio, false, [], budget, token);
                lock (calls) calls.AddRange(run.Select(result => (i, result)));
                var last = run[^1];
                var text = Text(last.Frames.SelectMany(x => x.Value.Tokens ?? []).Where(t => t.Spoken));
                if (withHistory && last.Error == null && text.Length > 0)
                {
                    history.Enqueue(text);
                    if (history.Count > 5) history.Dequeue();
                }
                var first = last.Frames.FirstOrDefault(f => (f.Value.Tokens ?? []).Any(t => t.Spoken));
                rows[i] = new(i, clip.Span.StartMs, clip.Span.EndMs, text, text,
                    last.Error == null && text.Length != 0 ? last.FinishedMs : null,
                    last.Error ?? (text.Length == 0 ? "empty" : "ok"), FirstFinalMs: first?.WallMs);
            }
            finally { gate.Release(); }
        }
        if (withHistory)
        {
            for (var i = 0; i < clips.Length; i++) await Segment(i);
        }
        else await Task.WhenAll(Enumerable.Range(0, clips.Length).Select(Segment));
        return new(name, rows, calls.Sum(c => c.Result.BytesSent) / BytesPerSecond,
            calls.Sum(c => c.Result.ConnectionMs) / 1000, calls.Count, calls.Count(c => c.Result.Error != null), null,
            budget.Estimate(name), new
            {
                Attempts = calls.OrderBy(x => x.Index).ThenBy(x => x.Result.Attempt).Select(x => new
                {
                    x.Index, x.Result.Attempt, x.Result.Error, x.Result.BytesSent, x.Result.ConnectionMs,
                }),
                Wire = Describe(calls.Select(c => c.Result)),
            });
    }

    public static async Task<CompareArm> Continuous(string name, string key, byte[] config, CompareClip[] clips,
        byte[] pcm, bool manual, CompareBudget budget, CancellationToken token)
    {
        var spans = clips.Select(c => c.Span).ToArray();
        var plan = manual ? spans.Select((s, i) => new FinalizeAt(i, (int)Math.Round(Math.Min(s.EndMs + 200,
            i + 1 < spans.Length ? spans[i + 1].StartMs : pcm.Length / BytesPerSecond * 1000) * Rate / 1000) * 2)).ToArray() : [];
        var calls = await Attempt(name, null, key, config, pcm, true, plan, budget, token);
        var last = calls[^1];
        List<(CompareToken Token, double At)>[] tokens = spans.Select(_ => new List<(CompareToken, double)>()).ToArray();
        var release = new (double WallMs, string Reason)?[spans.Length];
        var unassigned = 0;
        var crossed = 0;
        var ack = 0;
        double Relative(double requestMs) => requestMs - (last.AudioStartMs ?? 0);
        foreach (var frame in last.Frames)
        {
            var when = Relative(frame.WallMs);
            foreach (var t in frame.Value.Tokens ?? [])
            {
                if (t is { IsFinal: true, Text: "<fin>" } && ack < last.Finalizes.Count)
                {
                    var f = last.Finalizes[ack++];
                    release[f.Index] ??= (when, "finalize");
                }
                if (!t.Spoken) continue;
                var owner = SonioxCompareMetrics.Owner(spans, t.StartMs);
                if (owner < 0) unassigned++; else tokens[owner].Add((t, when));
            }
            if (frame.Value.FinalAudioMs is int watermark)
            {
                while (crossed < spans.Length && watermark >= spans[crossed].EndMs)
                {
                    release[crossed] ??= (when, "watermark");
                    crossed++;
                }
            }
        }
        var rows = spans.Select((span, i) =>
        {
            var timedOut = release[i] is not { } r || r.WallMs > span.EndMs + ReleaseTimeoutMs;
            var failedBeforeDeadline = last.Error != null && (last.AudioStartMs == null ||
                Relative(last.ElapsedMs) < span.EndMs + ReleaseTimeoutMs);
            var endOfWait = timedOut ? Math.Min(span.EndMs + ReleaseTimeoutMs, Relative(last.ElapsedMs))
                : release[i]!.Value.WallMs;
            var latency = timedOut ? (double?)null : Math.Max(0, endOfWait - span.EndMs);
            var available = tokens[i].Where(t => t.At <= endOfWait).ToArray();
            var text = Text(available.Select(t => t.Token));
            return new CompareRow(i, span.StartMs, span.EndMs, Text(tokens[i].Select(t => t.Token)), text,
                latency, timedOut ? failedBeforeDeadline ? "failed" : "timeout" : text.Length == 0 ? "empty" : "ok",
                timedOut ? null : release[i]!.Value.Reason,
                tokens[i].Count == 0 ? null : Math.Max(0, tokens[i][0].At - span.EndMs), tokens[i].Count - available.Length);
        }).ToArray();
        return new(name, rows, calls.Sum(c => c.BytesSent) / BytesPerSecond, calls.Sum(c => c.ConnectionMs) / 1000,
            calls.Length, calls.Count(c => c.Error != null), unassigned, budget.Estimate(name), new
            {
                Attempts = calls.Select(x => new { x.Attempt, x.Error, x.BytesSent, x.ConnectionMs, x.AudioStartMs, x.ElapsedMs }),
                Wire = Describe(calls),
                last.MaximumSendLagMs,
                Finalizes = last.Finalizes.Select(f => new { f.Index, AudioMs = f.Offset / BytesPerSecond * 1000,
                    ExtraMs = f.Offset / BytesPerSecond * 1000 - spans[f.Index].EndMs }),
                FinalizeAcks = ack,
            });
    }

    private static string Text(IEnumerable<CompareToken> tokens) => string.Concat(tokens.Select(t => t.Text)).Trim();

    private static object Describe(IEnumerable<Exchange> calls)
    {
        var frames = calls.SelectMany(x => x.Frames).Select(x => x.Value).ToArray();
        var responses = frames.Where(f => f.Type != "pong" && f.ErrorCode == null).ToArray();
        var spoken = responses.SelectMany(f => f.Tokens ?? []).Where(t => t.Spoken).ToArray();
        return new
        {
            Responses = responses.Length,
            FinalWatermarkPresent = responses.Count(f => f.FinalAudioMs.HasValue),
            TotalWatermarkPresent = responses.Count(f => f.TotalAudioMs.HasValue),
            LastFinalAudioMs = responses.LastOrDefault(f => f.FinalAudioMs.HasValue)?.FinalAudioMs,
            LastTotalAudioMs = responses.LastOrDefault(f => f.TotalAudioMs.HasValue)?.TotalAudioMs,
            FinalTokens = spoken.Length,
            StartMsPresent = spoken.Count(t => t.StartMs.HasValue),
            EndMsPresent = spoken.Count(t => t.EndMs.HasValue),
            DurationMsPresent = spoken.Count(t => t.DurationMs.HasValue),
            Pings = calls.Sum(c => c.Pings),
            Pongs = frames.Count(f => f.Type == "pong"),
        };
    }

    private sealed record FinalizeAt(int Index, int Offset);
    private sealed record FrameAt(double WallMs, CompareFrame Value);
    private sealed class Exchange(int attempt)
    {
        public int Attempt { get; } = attempt;
        public bool StartedAudio;
        public int BytesSent, Pings;
        public double ConnectionMs, ElapsedMs, MaximumSendLagMs;
        public double? AudioStartMs, FinishedMs;
        public string? Error;
        public List<FrameAt> Frames { get; } = [];
        public List<FinalizeAt> Finalizes { get; } = [];
    }

    private static async Task<Exchange[]> Attempt(string arm, int? clip, string key, byte[] config, byte[] audio,
        bool paced, FinalizeAt[] plan, CompareBudget budget, CancellationToken token)
    {
        var result = await Run(1);
        if (result.Error is not ("transport" or "timeout" or "HTTP 429" or "Soniox 429") || result.StartedAudio)
            return [result];
        await Task.Delay(2000, token);
        return [result, await Run(2)];

        async Task<Exchange> Run(int attempt)
        {
            var id = budget.Begin(arm, clip, attempt, "rt", audio.Length / BytesPerSecond);
            var result = await Transact(attempt, key, config, audio, paced, plan, token);
            budget.End(id, result.BytesSent / BytesPerSecond, result.BytesSent / BytesPerSecond, result.Error ?? "ok");
            return result;
        }
    }

    private static async Task<Exchange> Transact(int attempt, string key, byte[] config, byte[] audio, bool paced,
        FinalizeAt[] plan, CancellationToken token)
    {
        var result = new Exchange(attempt);
        var clock = Stopwatch.StartNew();
        double? connected = null;
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", $"Bearer {key}");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        try
        {
            await socket.ConnectAsync(SonioxRecognizer.Endpoint, Connection, ct);
            connected = clock.Elapsed.TotalMilliseconds;
            limit.CancelAfter(TimeSpan.FromSeconds(paced ? audio.Length / BytesPerSecond + 15 : 20));
            await socket.SendAsync(config.AsMemory(), WebSocketMessageType.Text, true, ct);
            var read = Read();
            var send = Send();
            try
            {
                var first = await Task.WhenAny(send, read);
                await first;
                await Task.WhenAll(read, send);
            }
            catch
            {
                socket.Abort();
                try { await Task.WhenAll(read, send); } catch { /* Preserve the service error, if received. */ }
                throw;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { result.Error ??= "timeout"; }
        catch (WebSocketException) when (!token.IsCancellationRequested)
        { result.Error ??= (int)socket.HttpStatusCode >= 300 ? $"HTTP {(int)socket.HttpStatusCode}" : "transport"; }
        catch (IOException) when (!token.IsCancellationRequested) { result.Error ??= "transport"; }
        catch (JsonException) { result.Error ??= "invalid wire JSON"; }
        finally
        {
            result.ElapsedMs = clock.Elapsed.TotalMilliseconds;
            if (connected is double start) result.ConnectionMs = result.ElapsedMs - start;
            socket.Abort();
        }
        token.ThrowIfCancellationRequested();
        return result;

        async Task Send()
        {
            result.AudioStartMs = clock.Elapsed.TotalMilliseconds;
            var nextPing = result.AudioStartMs.Value + 5000;
            var position = 0;
            var nextFinalize = 0;
            while (position < audio.Length)
            {
                await FinalizeDue();
                var count = Math.Min(paced ? 3200 : 32000, audio.Length - position);
                if (nextFinalize < plan.Length) count = Math.Min(count, plan[nextFinalize].Offset - position);
                var due = result.AudioStartMs.Value + (position + count) / BytesPerSecond * 1000;
                if (paced)
                {
                    var delay = due - clock.Elapsed.TotalMilliseconds;
                    if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), ct);
                    if (clock.Elapsed.TotalMilliseconds >= nextPing)
                    {
                        await socket.SendAsync(SonioxCompareWire.Ping(++result.Pings).AsMemory(), WebSocketMessageType.Text, true, ct);
                        nextPing += 5000;
                    }
                    result.MaximumSendLagMs = Math.Max(result.MaximumSendLagMs, clock.Elapsed.TotalMilliseconds - due);
                }
                result.StartedAudio = true;
                await socket.SendAsync(audio.AsMemory(position, count), WebSocketMessageType.Binary, true, ct);
                position += count;
                result.BytesSent = position;
            }
            await FinalizeDue();
            await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));

            async Task FinalizeDue()
            {
                while (nextFinalize < plan.Length && plan[nextFinalize].Offset <= position)
                {
                    result.Finalizes.Add(plan[nextFinalize++]);
                    await socket.SendAsync(SonioxCompareWire.Finalize, WebSocketMessageType.Text, true, ct);
                }
            }
        }

        async Task Read()
        {
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                data.SetLength(0);
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    if (part.MessageType != WebSocketMessageType.Text || data.Length + part.Count > 1 << 20)
                        throw new IOException("Unexpected Soniox frame.");
                    data.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                var when = clock.Elapsed.TotalMilliseconds;
                var frame = JsonSerializer.Deserialize<CompareFrame>(data.GetBuffer().AsSpan(0, (int)data.Length))
                    ?? throw new JsonException();
                result.Frames.Add(new(when, frame));
                if (frame.ErrorCode is int error)
                {
                    result.Error = $"Soniox {error}";
                    throw new IOException("Soniox rejected the stream.");
                }
                if (!frame.Finished) continue;
                result.FinishedMs = when;
                return;
            }
        }
    }
}
