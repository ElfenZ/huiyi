using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HuiYi.Speech;

/// A self-hosted Qwen3-ASR + forced-aligner server ("qwen-aligner"): one multipart request per clip
/// returns the transcript together with every piece timed, so a clip is laid out as several lines
/// from that single answer. Deliberately apart from the OpenAI-compatible slot: its own address,
/// model, language hint, timeout and key, and both may be configured at once.
///
/// The address may be the service root, its `/v1`, or the whole endpoint; all three resolve to
/// `/v1/audio/transcriptions-with-timestamps`, and anything else is refused rather than guessed at.
/// The key is bound to the resolved endpoint, because the host is the user's own.
public sealed class QwenAlignerRecognizer : CloudSpeechRecognizer
{
    public const string DefaultModel = "Qwen3-ASR-1.7B";
    public const string EndpointPath = "/v1/audio/transcriptions-with-timestamps";
    /// What the server says, and nothing else, when the clip holds no speech: a valid empty result.
    public const string NoSpeechDetail = "No speech transcript to align";
    /// The languages the endpoint takes by name. Unlike Whisper, the codes are the app's own
    /// ("zh-CN", "yue"…); a hint outside this list is refused in the settings rather than sent.
    public static readonly string[] SupportedLanguages = ["zh", "yue", "en", "ja", "ko", "fr", "es", "de", "ru", "it", "pt"];

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    // Offline work can probe several clips at once; a missing network route need not consume
    // the full upload/recognition budget. Keep the live client's connection behavior unchanged.
    private static readonly HttpClient OfflineClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3),
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClient OfflineLanClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3), UseProxy = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Uri? endpoint;
    private readonly string key;
    private readonly string model;
    private readonly string language;
    private readonly bool allowsAnonymous;

    public QwenAlignerRecognizer(string baseUrl, string key, string model, string? language = null,
        ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null,
        bool allowsAnonymous = false)
        : base(AsrBackends.QwenAligner, fallback, failed, timeout)
    {
        if (TryResolve(baseUrl, out var resolved)) endpoint = new Uri(resolved);
        this.key = key;
        this.allowsAnonymous = allowsAnonymous;
        this.model = model?.Trim() ?? "";
        this.language = PromptName(language) ?? PromptName("zh")!;
    }

    /// What this recognizer puts in `language`: the model's own default when the user set nothing.
    internal string SentLanguage => language;
    internal string? ServiceAddress => endpoint == null ? null : CloudEndpoint.Root(endpoint);

    /// One request returns the whole clip with its pieces timed; there is no live draft, and nothing
    /// is resent per cut. `Metered`: a second request would cost a second call. The service takes
    /// one request at a time and at most a minute of audio per request, so a file pass hands it
    /// long windows cut at the longest pauses.
    public override SpeechCapabilities Capabilities =>
        SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps | SpeechCapabilities.TimedSegments |
        SpeechCapabilities.LongWindows;

    /// The service answers 429 while another request is being transcribed: one clip at a time.
    internal override int MaxConcurrentRequests => 1;


    /// Root, `/v1` and the full endpoint all resolve to the one endpoint. False for an address that
    /// may not be used at all (insecure, credentials in it, a query, a fragment) or for a path that
    /// is neither of the three.
    public static bool TryResolve(string? baseUrl, out string endpoint)
    {
        endpoint = "";
        if (!CloudEndpoint.TryParse(baseUrl, out var uri)) return false;
        var path = uri.AbsolutePath.TrimEnd('/');
        var root = CloudEndpoint.Root(uri);
        // Only the three shapes the plan allows: the service root, exactly /v1, or the whole endpoint.
        // A mistyped path ("/typo/v1", "/v1/asr") is refused rather than guessed at.
        if (path.Length == 0)
            endpoint = root + EndpointPath;
        else if (path.Equals("/v1", StringComparison.OrdinalIgnoreCase))
            endpoint = root + "/v1" + EndpointPath["/v1".Length..];
        else if (path.Equals(EndpointPath, StringComparison.OrdinalIgnoreCase))
            endpoint = root + path;
        else return false;
        return true;
    }

    /// Whether a language code can be used with the service: "auto" and an empty field mean "let it
    /// detect" and are always fine; any other code must be one the endpoint takes by name.
    public static bool ValidLanguage(string? code) =>
        Recognizer.NormalizeLanguage(code) is null || PromptName(code) != null;

    /// The code the services use ("zh-CN", "yue", "en"…) as the name the endpoint expects. Null when
    /// the code names nothing the endpoint knows.
    public static string? PromptName(string? code)
    {
        var clean = Recognizer.NormalizeLanguage(code);
        if (clean == null) return null;
        var baseCode = clean.Split('-')[0].ToLowerInvariant();
        if (clean.Equals("yue", StringComparison.OrdinalIgnoreCase)) baseCode = "yue";
        return Array.Find(SupportedLanguages, l => l == baseCode) switch
        {
            null => null,
            "zh" => "Chinese",
            "yue" => "Cantonese",
            "en" => "English",
            "ja" => "Japanese",
            "ko" => "Korean",
            "fr" => "French",
            "es" => "Spanish",
            "de" => "German",
            "ru" => "Russian",
            "it" => "Italian",
            _ => "Portuguese",
        };
    }

    protected override Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        RequestAsync(Client, samples, token);

    private protected override async Task<Recognized> RequestArchiveAsync(float[] samples, CancellationToken token,
        SpeechVocabulary? vocabulary, Action<string> stage)
    {
        stage("request");
        try { return await OfflineRequest(samples, token, vocabulary).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException { StatusCode: null } or IOException)
        {
            // OfflineRequest already classified transport failures. Keep other I/O failures
            // retryable, without letting the archive's generic transport handler label them offline.
            throw new CloudRequestException("request_failed");
        }
    }

    internal Recognized RecognizeImport(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        RecognizeOffline(samples, token, vocabulary, ServiceAddress, OfflineRequest);

    private HttpClient OfflineHttpClient => endpoint != null && CloudEndpoint.IsLocalNetwork(endpoint)
        ? OfflineLanClient : OfflineClient;

    private async Task<Recognized> OfflineRequest(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        try { return await RequestAsync(OfflineHttpClient, samples, token).ConfigureAwait(false); }
        catch (Exception e) when (OfflineTransportFailure(e, token) is { } kind)
        {
            throw new CloudRequestException(kind);
        }
    }

    internal static string? OfflineTransportFailure(Exception error, CancellationToken token)
    {
        // The caller owns the request deadline and cancellation. With HttpClient.Timeout disabled,
        // cancellation from the handler alone means its separate connect timer expired.
        if (token.IsCancellationRequested) return null;
        if (error is OperationCanceledException) return "connect_timeout";
        if (error is HttpRequestException { StatusCode: null } request)
        {
            if (request.InnerException is OperationCanceledException) return "connect_timeout";
            if (request.HttpRequestError == HttpRequestError.NameResolutionError) return "connect_failed";
            if (request.HttpRequestError == HttpRequestError.ConnectionError)
                return (request.InnerException as SocketException)?.SocketErrorCode switch
                {
                    SocketError.TimedOut => "connect_timeout",
                    SocketError.ConnectionRefused => "connect_failed",
                    _ => "disconnected",
                };
            if (request.HttpRequestError == HttpRequestError.ResponseEnded) return "disconnected";
        }
        // A response-body read can surface EOF or a socket reset directly, outside SendAsync.
        return error is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } or
            IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } }
            ? "disconnected" : null;
    }

    private async Task<Recognized> RequestAsync(HttpClient client, float[] samples, CancellationToken token)
    {
        if (endpoint == null || model.Length == 0 || !allowsAnonymous && string.IsNullOrWhiteSpace(key))
            throw new CloudRequestException("missing_configuration", retryable: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var form = new MultipartFormDataContent();
        request.Content = form;
        var wav = new ByteArrayContent(CloudSpeechAudio.Wave(samples));
        wav.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(wav, "file", "speech.wav");
        form.Add(new StringContent(model, Encoding.UTF8), "model");
        form.Add(new StringContent(language, Encoding.UTF8), "language");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (status == (int)HttpStatusCode.UnprocessableEntity && await IsNoSpeechAsync(response, token).ConfigureAwait(false))
                return new("", "");
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
        }
        using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
        return Read(json.RootElement);
    }

    /// A 422 is an empty success only when the server says exactly that the clip had no speech. The
    /// comparison is exact: a trailing space, extra text or a differently shaped body is a real
    /// failure, never a silently empty segment.
    private static async Task<bool> IsNoSpeechAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String
                && detail.GetString() == NoSpeechDetail;
        }
        catch (Exception e) when (e is JsonException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private static Recognized Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new CloudRequestException("invalid_response");
        if (!root.TryGetProperty("text", out var textElement) || textElement.ValueKind != JsonValueKind.String)
            throw new CloudRequestException("invalid_response");
        var text = textElement.GetString() ?? "";
        // Only the exact no-speech 422 is an empty success.
        if (!HeardText.Clean(text).Any(char.IsLetterOrDigit)) throw new CloudRequestException("invalid_response");
        var lang = Languages.FromRecognizer(null, text, multilingual: true);
        var segments = root.TryGetProperty("segments", out var list) && list.ValueKind == JsonValueKind.Array
            ? list : (JsonElement?)null;
        if (segments is not { } array) return OneLine(text, lang);

        var pieces = new List<(string Text, float Start, float End)>();
        foreach (var segment in array.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object
                || !segment.TryGetProperty("text", out var piece) || piece.ValueKind != JsonValueKind.String
                || !segment.TryGetProperty("start_time", out var start) || start.ValueKind != JsonValueKind.Number
                || !segment.TryGetProperty("end_time", out var end) || end.ValueKind != JsonValueKind.Number
                || !start.TryGetSingle(out var from) || !end.TryGetSingle(out var to)) return OneLine(text, lang);
            var value = piece.GetString() ?? "";
            if (value.Length == 0) continue;
            // A time the clip cannot hold is one line for this clip, never a pinched one.
            if (!float.IsFinite(from) || !float.IsFinite(to) || from < 0 || to < from) return OneLine(text, lang);
            pieces.Add((value, from, to));
        }
        if (pieces.Count == 0) return OneLine(text, lang);
        // The segments must spell the text in order; when they cannot, keep the words and the clip
        // as one line rather than cutting them at the wrong place.
        if (!Describes(text, string.Concat(pieces.Select(p => p.Text)))) return OneLine(text, lang);
        return new(text, lang, [.. pieces.Select(p => p.Text)], [.. pieces.Select(p => p.Start)])
        {
            Ends = [.. pieces.Select(p => p.End)],
            Raw = text,
        };
    }

    /// Whether the segments' text is this text: the same letters and digits in the same order, so a
    /// segment boundary never falls inside a word the text spells differently.
    private static bool Describes(string text, string segments)
    {
        static string Only(string value) => new([.. value.Where(char.IsLetterOrDigit)]);
        return Only(text) == Only(segments);
    }

    private static Recognized OneLine(string text, string lang) => new(text, lang) { Raw = text };
}
