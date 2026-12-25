using System.Net.Http.Headers;
using System.Text.Json;

namespace HuiYi.Speech;

public sealed class OpenAiSpeechRecognizer : CloudSpeechRecognizer
{
    public const string KeyId = "asr-openai-compatible";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly Uri? endpoint;
    private readonly string key;
    private readonly string model;
    private readonly string? language;
    private readonly bool allowsAnonymous;
    private readonly bool bailian;

    public OpenAiSpeechRecognizer(string baseUrl, string key, string model, string? language = null,
        ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null, bool allowsAnonymous = false,
        string? protocol = null)

        : base("openai-compatible", fallback, failed, timeout)
    {
        bailian = protocol == RemoteAsrProtocols.Bailian;
        if (ResolveEndpoint(baseUrl, protocol) is { } destination) endpoint = new(destination);
        this.key = key;
        this.allowsAnonymous = allowsAnonymous;
        this.model = model;
        this.language = LanguageHint(language);
    }

    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered;

    public static string? ResolveEndpoint(string? baseUrl, string? protocol)
    {
        if (!TryBaseUrl(baseUrl, out var normalized)) return null;
        return protocol == RemoteAsrProtocols.Bailian
            ? RemoteAsrRecognizer.ResolveEndpoint(normalized, protocol)
            : normalized + "/audio/transcriptions";
    }

    public static bool TryBaseUrl(string? value, out string normalized)
    {
        normalized = "";
        if (!CloudEndpoint.TryParse(value, out var uri)) return false;
        normalized = uri.AbsoluteUri.TrimEnd('/');
        return !normalized.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase);
    }

    /// Plain http is fine only where traffic never leaves the user's own network: loopback, private LAN
    /// (RFC 1918, link-local, IPv6 ULA) and bare/.local hostnames. Self-hosted ASR on a LAN box is the common case.
    private static bool IsLocalNetwork(Uri uri) => CloudEndpoint.IsLocalNetwork(uri);

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? glossary)
    {
        if (endpoint == null || string.IsNullOrWhiteSpace(model) || !allowsAnonymous && string.IsNullOrWhiteSpace(key))
            throw new CloudRequestException("missing_configuration", retryable: false);
        if (bailian)
        {
            try
            {
                var (recognized, detectedLanguage) = await RemoteAsrRecognizer.SendBailianChatAsync(Client, endpoint.AbsoluteUri, model,
                    language, key, CloudSpeechAudio.Wave(samples), Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                var cleaned = RemoteAsrRecognizer.CleanRemoteText(recognized);
                return new(cleaned, RecognizedLanguage(detectedLanguage ?? language, cleaned));
            }
            catch (HttpRequestException e) when (e.StatusCode is { } status)
            {
                throw new CloudRequestException("http_error", (int)status, CloudRequestException.TransientStatus((int)status));
            }
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var form = new MultipartFormDataContent();
        request.Content = form;
        var wav = new ByteArrayContent(CloudSpeechAudio.Wave(samples));
        wav.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(wav, "file", "speech.wav");
        form.Add(new StringContent(model), "model");
        if (language != null) form.Add(new StringContent(language), "language");
        // JSON works for compatible endpoints and models that do not offer verbose_json.
        form.Add(new StringContent("json"), "response_format");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
        }
        using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
        var root = json.RootElement;
        var text = ReadString(root, "text") is { } raw ? RemoteAsrRecognizer.CleanRemoteText(raw) : throw new CloudRequestException("invalid_response");
        var code = ReadString(root, "language");
        if (LanguageHint(code) == null && root.TryGetProperty("languages", out var languages) && languages.ValueKind == JsonValueKind.Array)
            code = languages.EnumerateArray().Select(l => ReadString(l, "code")).FirstOrDefault(c => LanguageHint(c) != null);
        var lang = RecognizedLanguage(LanguageHint(code) != null ? code : language, text);
        var words = new List<string>();
        var starts = new List<float>();
        if (root.TryGetProperty("words", out var timestamps) && timestamps.ValueKind == JsonValueKind.Array)
        {
            foreach (var word in timestamps.EnumerateArray())
            {
                if (ReadString(word, "word") is not { Length: > 0 } value || !word.TryGetProperty("start", out var start)
                    || start.ValueKind != JsonValueKind.Number || !start.TryGetSingle(out var seconds)) return new(text, lang);
                words.Add(value);
                starts.Add(seconds);
            }
        }
        return words.Count == 0 ? new(text, lang) : new(text, lang, [.. words], [.. starts]);
    }

    private static string? ReadString(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
