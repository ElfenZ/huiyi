using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using HuiYi.Audio;

namespace HuiYi.Speech;

/// OpenAI Realtime Transcription (GA): mono 24 kHz PCM16, manual commits, item-scoped output.
internal sealed class OpenAiRealtimeSession : IRealtimeCommitSession
{
    private const int Rate = Recognizer.SampleRate;
    private const int MinTurnSamples = Rate / 10;
    private const int MaxQueuedSamples = 20 * Rate;
    private const int MaxTurns = 64;
    private const int MaxText = 16384;
    internal static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(8);
    private static readonly HttpMessageInvoker Connection = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private static readonly byte[] CommitFrame = """{"type":"input_audio_buffer.commit"}"""u8.ToArray();

    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken stop;
    private readonly Channel<Write> outgoing = Channel.CreateUnbounded<Write>(new() { SingleReader = true });
    private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<Turn> pending = new();
    private readonly Queue<RealtimeSentence> completed = new();
    private readonly Dictionary<string, Turn> active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Item> early = new(StringComparer.Ordinal);
    private readonly HashSet<string> retired = new(StringComparer.Ordinal);
    private readonly Queue<string> retiredOrder = new();
    private readonly long origin;
    private long fed, committedThrough, revision;
    private int queuedSamples;
    private bool closing, writerDone, ended, droppedAudio;
    private Turn? waitingForId;
    private readonly string? language;

    private sealed record Write(float[]? Audio, Turn? Turn);
    private sealed class Turn(long from, float[] samples)
    {
        public readonly long From = from;
        public readonly float[] Samples = samples;
        public readonly TaskCompletionSource<bool> Acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Id;
        public Item? Item;
        public long SentAt;
    }
    private sealed class Item
    {
        public string Draft = "";
        public string? Final;
        public bool Failed;
    }

    internal OpenAiRealtimeSession(Uri destination, string key, string model, string? language, long start)
    {
        this.language = CloudSpeechRecognizer.LanguageHint(language);
        origin = fed = committedThrough = start;
        stop = lifetime.Token;
        Completion = Task.Run(() => Run(destination, key, model));
    }

    public Task<RealtimeStreamExit> Completion { get; }

    public void Feed(long start, float[] samples)
    {
        if (samples.Length == 0) return;
        lock (gate)
        {
            if (closing || ended || stop.IsCancellationRequested) return;
            if (start != fed || samples.Length > MaxQueuedSamples - queuedSamples)
            {
                droppedAudio = true;
                _ = lifetime.CancelAsync();
                return;
            }
            fed += samples.Length;
            queuedSamples += samples.Length;
            outgoing.Writer.TryWrite(new(samples, null));
        }
    }

    public bool Commit(long start, float[] samples)
    {
        lock (gate)
        {
            if (closing || ended || stop.IsCancellationRequested || fed - committedThrough < MinTurnSamples) return false;
            if (pending.Count >= MaxTurns)
            {
                droppedAudio = true;
                _ = lifetime.CancelAsync();
                return false;
            }
            // The buffer may begin before the VAD span or after a reconnect. Never timestamp a
            // completion with audio that could not have belonged to its commit on this socket.
            var from = Math.Max(start, Math.Max(origin, committedThrough));
            var to = Math.Min(fed, start + samples.Length);
            if (to <= from) return false;
            var piece = from == start && to == start + samples.Length ? samples : samples[(int)(from - start)..(int)(to - start)];
            var turn = new Turn(from, piece);
            committedThrough = fed;
            pending.Enqueue(turn);
            outgoing.Writer.TryWrite(new(null, turn));
            return true;
        }
    }

    public bool TryTakeSentence(out RealtimeSentence sentence)
    {
        lock (gate)
        {
            if (!ended && pending.TryPeek(out var first) && first.SentAt != 0 && Stopwatch.GetElapsedTime(first.SentAt) >= ReplyWait)
                _ = lifetime.CancelAsync();
            return completed.TryDequeue(out sentence!);
        }
    }

    public RealtimeDraft Draft()
    {
        lock (gate)
        {
            if (closing || ended) return new("", "", null, revision);
            var item = pending.TryPeek(out var first) ? first.Item : null;
            // Some models send a draft for the current live turn before our local VAD commits it.
            // Its ID is provisional until the commit acknowledgement binds it to an audio span.
            if (item == null && early.Count == 1) item = early.Values.First();
            if (item is not { Draft.Length: > 0, Final: null, Failed: false }) return new("", "", null, revision);
            return new(item.Draft, item.Draft, CloudSpeechRecognizer.RecognizedLanguage(language, item.Draft), revision);
        }
    }

    public void Close()
    {
        lock (gate)
        {
            if (ended || closing) return;
            closing = true;
            lifetime.CancelAfter(ReplyWait);
            outgoing.Writer.TryComplete();
        }
    }

    public void Abort()
    {
        lock (gate)
            if (!ended) _ = lifetime.CancelAsync();
    }

    private async Task<RealtimeStreamExit> Run(Uri destination, string key, string model)
    {
        using var socket = new ClientWebSocket();
        Task? reading = null, writing = null;
        CloudRequestException? failure = null;
        try
        {
            socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
            socket.Options.CollectHttpResponseDetails = true;
            using (var opening = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                opening.CancelAfter(TimeSpan.FromSeconds(5));
                try { await socket.ConnectAsync(destination, Connection, opening.Token).ConfigureAwait(false); }
                catch (WebSocketException) when ((int)socket.HttpStatusCode is >= 300 and <= 599)
                {
                    var status = (int)socket.HttpStatusCode;
                    throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
                }
            }
            reading = Read(socket);
            writing = Send(socket, model);
            var first = await Task.WhenAny(reading, writing).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            var last = await Task.WhenAny(reading, drained.Task.WaitAsync(stop)).ConfigureAwait(false);
            await last.ConfigureAwait(false);
        }
        catch (CloudRequestException e) { failure = e; }
        catch (ArgumentException) { failure = new("invalid_realtime_configuration", retryable: false); }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or WebSocketException or OperationCanceledException or TimeoutException)
        {
            lock (gate)
                failure = new(droppedAudio ? "audio_queue_gap" : closing ? "tail_timeout" : e is JsonException ? "invalid_response" : "stream_interrupted");
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            socket.Abort();
            if (reading != null && writing != null)
                try { await Task.WhenAll(reading, writing).ConfigureAwait(false); }
                catch { /* Both socket tasks are observed; preserve the first failure. */ }
            lock (gate)
            {
                ended = true;
                outgoing.Writer.TryComplete();
                while (outgoing.Reader.TryRead(out _)) { }
                // A missing early item must not erase a later one the provider already confirmed.
                // All reads are now finished, so we can release the remaining turns in commit order.
                FinishInCommitOrder(connectionEnded: true);
                active.Clear();
                early.Clear();
                lifetime.Dispose();
            }
        }
        return new(failure);
    }

    private async Task Send(ClientWebSocket socket, string model)
    {
        var transcription = new Dictionary<string, string> { ["model"] = model };
        if (language != null) transcription["language"] = language;
        await WriteJson(socket, new
        {
            type = "session.update",
            session = new
            {
                type = "transcription",
                audio = new { input = new { format = new { type = "audio/pcm", rate = 24000 }, transcription, turn_detection = (object?)null } },
            },
        }).ConfigureAwait(false);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), stop).ConfigureAwait(false);
        var resampler = new Resampler(Rate, 24000);
        await foreach (var write in outgoing.Reader.ReadAllAsync(stop).ConfigureAwait(false))
        {
            if (write.Audio is { } audio)
            {
                var resampled = resampler.Process(audio);
                if (resampled.Length > 0)
                {
                    var pcm = new byte[resampled.Length * 2];
                    CloudSpeechAudio.WritePcm16(resampled, pcm);
                    await WriteJson(socket, new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(pcm) }).ConfigureAwait(false);
                }
                lock (gate) queuedSamples -= audio.Length;
            }
            else if (write.Turn is { } turn)
            {
                lock (gate)
                {
                    waitingForId = turn;
                    turn.SentAt = Stopwatch.GetTimestamp();
                }
                await socket.SendAsync(CommitFrame.AsMemory(), WebSocketMessageType.Text, true, stop).ConfigureAwait(false);
                // Keep one unacknowledged commit so each item ID has an unambiguous local span,
                // without blocking later appends on the transcription completion of this item.
                await turn.Acknowledged.Task.WaitAsync(ReplyWait, stop).ConfigureAwait(false);
            }
        }
        lock (gate)
        {
            writerDone = true;
            if (pending.Count == 0) drained.TrySetResult(true);
        }
    }

    private ValueTask WriteJson<T>(ClientWebSocket socket, T value) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, stop);

    private async Task Read(ClientWebSocket socket)
    {
        var bytes = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(bytes.AsMemory(), stop).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close)
                {
                    if (drained.Task.IsCompletedSuccessfully) return;
                    throw new CloudRequestException("closed_before_transcription");
                }
                if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 1024 * 1024)
                    throw new CloudRequestException("invalid_frame", retryable: false);
                message.Write(bytes, 0, frame.Count);
            } while (!frame.EndOfMessage);
            using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            var reply = document.RootElement;
            var type = Field(reply, "type");
            if (type == "error")
            {
                var code = reply.TryGetProperty("error", out var error) ? Field(error, "code") : null;
                throw code switch
                {
                    "server_error" => new CloudRequestException("server_error"),
                    "session_expired" => new CloudRequestException("session_expired"),
                    "rate_limit_exceeded" => new CloudRequestException("rate_limit_exceeded", retryable: true, quota: CloudQuotaFailure.Throttled),
                    _ => new CloudRequestException("realtime_request_rejected", retryable: false),
                };
            }
            if (type == "session.updated") { ready.TrySetResult(true); continue; }
            if (type is not ("input_audio_buffer.committed" or "conversation.item.input_audio_transcription.delta" or
                "conversation.item.input_audio_transcription.completed" or "conversation.item.input_audio_transcription.failed")) continue;
            var id = Field(reply, "item_id");
            if (string.IsNullOrEmpty(id)) throw new CloudRequestException("missing_item_id", retryable: false);
            lock (gate)
            {
                if (retired.Contains(id)) continue;
                if (type == "input_audio_buffer.committed")
                {
                    if (active.ContainsKey(id)) continue;
                    var turn = waitingForId ?? throw new CloudRequestException("unexpected_commit", retryable: false);
                    waitingForId = null;
                    turn.Id = id;
                    turn.Item = early.Remove(id, out var saved) ? saved : new();
                    active.Add(id, turn);
                    turn.Acknowledged.TrySetResult(true);
                }
                else
                {
                    Item item;
                    if (active.TryGetValue(id, out var turn)) item = turn.Item!;
                    else if (!early.TryGetValue(id, out item!))
                    {
                        if (early.Count >= MaxTurns) throw new CloudRequestException("unmatched_items", retryable: false);
                        early.Add(id, item = new());
                    }
                    if (item.Final == null && !item.Failed)
                    {
                        if (type.EndsWith(".delta", StringComparison.Ordinal))
                        {
                            item.Draft += Field(reply, "delta") ?? "";
                            if (item.Draft.Length > MaxText) item.Draft = item.Draft[^MaxText..];
                        }
                        else if (type.EndsWith(".completed", StringComparison.Ordinal))
                            item.Final = Field(reply, "transcript") ?? throw new CloudRequestException("missing_transcript", retryable: false);
                        else item.Failed = true;
                    }
                }
                revision++;
                FinishInCommitOrder();
            }
        }
    }

    private void FinishInCommitOrder(bool connectionEnded = false)
    {
        while (pending.TryPeek(out var turn))
        {
            var item = turn.Item;
            if (!connectionEnded && item is not ({ Final: not null } or { Failed: true })) break;
            if (!connectionEnded && completed.Count >= MaxTurns) throw new CloudRequestException("sentence_backlog");
            pending.Dequeue();
            if (turn.Id is { } id)
            {
                active.Remove(id);
                retired.Add(id);
                retiredOrder.Enqueue(id);
                if (retiredOrder.Count > MaxTurns * 4) retired.Remove(retiredOrder.Dequeue());
            }
            var text = item?.Final ?? "";
            completed.Enqueue(new(turn.From, turn.From + turn.Samples.Length,
                new(text, CloudSpeechRecognizer.RecognizedLanguage(language, text)), turn.Samples)
                { Failure = item?.Failed == true ? "item_failed" : item?.Final == null ? "item_unconfirmed" : null });
        }
        if (writerDone && pending.Count == 0) drained.TrySetResult(true);
    }

    private static string? Field(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
