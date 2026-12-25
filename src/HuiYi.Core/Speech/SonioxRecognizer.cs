using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Speech;

public sealed class SonioxRecognizer : CloudSpeechRecognizer
{
    public const string DefaultModel = "stt-rt-v6";
    public const string KeyId = "asr-soniox";
    private static readonly HttpMessageInvoker Connection = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    public static readonly Uri Endpoint = new("wss://stt-rt.soniox.com/transcribe-websocket");
    private readonly Uri endpoint;
    private readonly string key;
    private readonly string model;
    private readonly string[]? languageHints;
    private readonly Func<SonioxContext?>? context;

    public SonioxRecognizer(string key, string model, string? language = null, Func<SonioxContext?>? context = null,
        ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null)
        : this(Endpoint, key, model, language, context, fallback, failed, timeout) { }

    internal SonioxRecognizer(Uri endpoint, string key, string model, string? language, Func<SonioxContext?>? context,
        ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout, bool ownsFallback = true)
        : base("soniox", fallback, failed, timeout, ownsFallback)
    {
        this.endpoint = endpoint;
        this.key = key;
        this.model = model;
        var hints = (language ?? "").Split(',').Select(LanguageHint).OfType<string>().Distinct().ToArray();
        languageHints = hints.Length == 0 ? null : hints;
        this.context = context;
    }

    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps;

    internal bool MatchesRealtime(RealtimeAsrProfile profile, string confirmedKey) =>
        profile.Destination == endpoint.AbsoluteUri && confirmedKey == key && profile.Model == model &&
        (profile.Language ?? "").Split(',').Select(LanguageHint).OfType<string>().Distinct().SequenceEqual(languageHints ?? []);

    protected override Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? glossary) =>
        Transact(samples, token, glossary, null);

    private protected override Task<Recognized> RequestArchiveAsync(float[] samples, CancellationToken token,
        SpeechVocabulary? vocabulary, Action<string> stage) => Transact(samples, token, vocabulary, stage);

    private async Task<Recognized> Transact(float[] samples, CancellationToken token, SpeechVocabulary? glossary,
        Action<string>? stage)
    {
        stage?.Invoke("connect");
        using var socket = CreateSocket(stage != null);
        await Connect(socket, stage != null, token).ConfigureAwait(false);
        var config = StartFrame(glossary);
        stage?.Invoke("send");
        var reading = ReadFinal(socket, archive: stage != null, token);
        var sending = SendAudio(socket, config, samples, token);
        try
        {
            // A successful sender still needs the finished response. A failed side must not wait
            // for the other side to time out; the socket supports one concurrent read and write.
            var first = await Task.WhenAny(sending, reading).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await sending.ConfigureAwait(false);
            stage?.Invoke("wait_finished");
            return await reading.ConfigureAwait(false);
        }
        catch
        {
            var rejected = reading.Exception?.InnerException as CloudRequestException;
            socket.Abort();
            try { await Task.WhenAll(sending, reading).ConfigureAwait(false); }
            catch { /* Observe both tasks; report the initial fault or already-received service error. */ }
            if (rejected != null) throw rejected;
            throw;
        }
    }

    private ClientWebSocket CreateSocket(bool collectHttpStatus)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model))
            throw new CloudRequestException("missing_configuration", retryable: false);
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {key}");
        socket.Options.CollectHttpResponseDetails = collectHttpStatus;
        return socket;
    }

    private async Task Connect(ClientWebSocket socket, bool collectHttpStatus, CancellationToken token)
    {
        try { await socket.ConnectAsync(endpoint, Connection, token).ConfigureAwait(false); }
        catch (WebSocketException) when (collectHttpStatus && (int)socket.HttpStatusCode is >= 300 and <= 599)
        {
            var status = (int)socket.HttpStatusCode;
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
        }
    }

    internal async Task<ClientWebSocket> OpenStream(Func<SpeechVocabulary>? vocabulary,
        Func<IReadOnlyList<string>>? recent, CancellationToken token, bool modelEndpointing = false)
    {
        var socket = CreateSocket(collectHttpStatus: true);
        socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        try
        {
            byte[] start;
            try
            {
                var glossary = vocabulary?.Invoke();
                var seed = SonioxContext.ForStream(glossary, glossary == null ? context?.Invoke() : null, recent?.Invoke() ?? []);
                start = JsonSerializer.SerializeToUtf8Bytes(new StartMessage(model, languageHints, seed)
                    { EnableEndpointDetection = modelEndpointing ? true : null }, SonioxContext.StreamJson);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new CloudRequestException(e.GetType().Name, retryable: false);
            }
            await Connect(socket, collectHttpStatus: true, token).ConfigureAwait(false);
            await socket.SendAsync(start.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task SendAudio(ClientWebSocket socket, byte[] config, float[] samples, CancellationToken token)
    {
        await socket.SendAsync(config.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        const int chunk = Recognizer.SampleRate;
        var pcm = new byte[chunk * 2];
        for (var offset = 0; offset < samples.Length; offset += chunk)
        {
            var count = Math.Min(chunk, samples.Length - offset);
            CloudSpeechAudio.WritePcm16(samples.AsSpan(offset, count), pcm);
            await socket.SendAsync(pcm.AsMemory(0, count * 2), WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
        }
        // An empty binary message counts as audio. Only the empty text message finishes the stream.
        await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
    }

    /// The first frame of a transcription, exactly as it goes on the wire: the model, the language
    /// hints and the context built from this decode's own vocabulary. Its own method so a test can
    /// read the real bytes a request would send, rather than a reconstruction of them.
    internal byte[] StartFrame(SpeechVocabulary? glossary) =>
        JsonSerializer.SerializeToUtf8Bytes(new StartMessage(model, languageHints,
            glossary == null ? context?.Invoke() : SonioxContext.Build(glossary.HotwordTerms, glossary.TranslationTarget)));

    private static async Task<Recognized> ReadFinal(ClientWebSocket socket, bool archive, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        var text = new StringBuilder();
        var words = new List<string>();
        var times = new List<float>();
        var languages = new Dictionary<string, int>(StringComparer.Ordinal);
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) throw new CloudRequestException("closed_before_finished");
                if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > 1024 * 1024)
                    throw new CloudRequestException("invalid_frame");
                message.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);

            var response = JsonSerializer.Deserialize<Response>(message.GetBuffer().AsSpan(0, (int)message.Length))
                ?? throw new CloudRequestException("invalid_response");
            if (response.ErrorCode is { } status)
            {
                throw ServiceError(response.ErrorType, status, classifyQuota: archive);
            }
            foreach (var word in response.Tokens ?? [])
            {
                if (!word.IsFinal || word.Text is null or "<end>" or "<fin>" || word.TranslationStatus == "translation") continue;
                text.Append(word.Text);
                words.Add(word.Text);
                if (word.StartMs is { } start) times.Add(start / 1000f);
                if (word.Language is { } lang) languages[lang] = languages.GetValueOrDefault(lang) + word.Text.Count(char.IsLetter);
            }
            if (!response.Finished) continue;
            var value = text.ToString().Trim();
            var langCode = languages.OrderByDescending(pair => pair.Value).FirstOrDefault().Key;
            var timed = words.Count > 0 && words.Count == times.Count;
            return new(value, RecognizedLanguage(langCode, value), timed ? [.. words] : null, timed ? [.. times] : null);
        }
    }

    internal static CloudRequestException ServiceError(string? type, int status, bool classifyQuota)
    {
        var kind = ErrorKind(type);
        return (classifyQuota, kind) switch
        {
            (true, "insufficient_balance") => new CloudRequestException(kind, status, false, CloudQuotaFailure.Exhausted),
            (true, "rate_limit_exceeded" or "max_concurrent_connections_reached" or "max_concurrent_requests_reached") =>
                new CloudRequestException(kind, status, true, CloudQuotaFailure.Throttled),
            _ => new CloudRequestException(kind, status, CloudRequestException.TransientStatus(status)),
        };
    }

    private static string ErrorKind(string? value) => value switch
    {
        "invalid_request" or "model_not_available" or "unauthenticated" or "permission_denied" or "insufficient_balance"
            or "rate_limit_exceeded" or "max_concurrent_connections_reached" or "max_concurrent_requests_reached"
            or "service_unavailable" or "internal_error" => value,
        _ => "service_error",
    };

    private sealed record StartMessage(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("language_hints"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? LanguageHints,
        [property: JsonPropertyName("context"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SonioxContext? Context)
    {
        [JsonPropertyName("audio_format")] public string AudioFormat => "pcm_s16le";
        [JsonPropertyName("sample_rate")] public int SampleRate => Recognizer.SampleRate;
        [JsonPropertyName("num_channels")] public int Channels => 1;
        [JsonPropertyName("enable_language_identification")] public bool IdentifyLanguage => true;
        [JsonPropertyName("enable_endpoint_detection"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? EnableEndpointDetection { get; init; }
    }

    private sealed record Response(
        [property: JsonPropertyName("tokens")] Token[]? Tokens,
        [property: JsonPropertyName("finished")] bool Finished,
        [property: JsonPropertyName("error_code")] int? ErrorCode,
        [property: JsonPropertyName("error_type")] string? ErrorType);

    private sealed record Token(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("is_final")] bool IsFinal,
        [property: JsonPropertyName("start_ms")] int? StartMs,
        [property: JsonPropertyName("language")] string? Language,
        [property: JsonPropertyName("translation_status")] string? TranslationStatus);
}
