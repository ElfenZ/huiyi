using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Speech;

public sealed class ElevenLabsRecognizer : CloudSpeechRecognizer
{
    /// Stable platform key-store identifier for this provider.
    public const string KeyId = "asr-elevenlabs";
    /// Default model sent to the provider.
    public const string DefaultModel = "scribe_v3";
    /// Official audio recognition endpoint.
    public static readonly Uri Endpoint = new("https://api.elevenlabs.io/v1/speech-to-text");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly Dictionary<string, string> LanguageCodes = CultureInfo.GetCultures(CultureTypes.NeutralCultures)
        .Where(c => c.TwoLetterISOLanguageName.Length == 2)
        .GroupBy(c => c.ThreeLetterISOLanguageName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().TwoLetterISOLanguageName, StringComparer.OrdinalIgnoreCase);
    private readonly Uri endpoint;
    private readonly string key;
    private readonly string model;
    private readonly string? language;
    private readonly Func<IEnumerable<string>>? terms;

    /// Creates an adapter for the configured service and optional local fallback.
    public ElevenLabsRecognizer(string key, string model, string? language = null, Func<IEnumerable<string>>? terms = null,
        ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null)
        : this(Endpoint, key, model, language, terms, fallback, failed, timeout) { }

    /// Creates an adapter for the configured service and optional local fallback.
    internal ElevenLabsRecognizer(Uri endpoint, string key, string model, string? language, Func<IEnumerable<string>>? terms,
        ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout)
        : base("elevenlabs", fallback, failed, timeout)
    {
        this.endpoint = endpoint;
        this.key = key;
        this.model = model;
        this.language = LanguageHint(language);
        this.terms = terms;
    }

    /// Reports whether recognition is billed and returns token timings.
    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps;

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? glossary)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model))
            throw new CloudRequestException("missing_configuration", retryable: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("xi-api-key", key);
        using var form = new MultipartFormDataContent();
        request.Content = form;
        var pcm = new byte[checked(samples.Length * 2)];
        CloudSpeechAudio.WritePcm16(samples, pcm);
        var audio = new ByteArrayContent(pcm);
        audio.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(audio, "file", "speech.pcm");
        form.Add(new StringContent("pcm_s16le_16"), "file_format");
        form.Add(new StringContent(model), "model_id");
        form.Add(new StringContent("false"), "tag_audio_events");
        form.Add(new StringContent("word"), "timestamps_granularity");
        if (language != null) form.Add(new StringContent(language), "language_code");
        // More than 100 terms trigger a 20-second billable minimum for each VAD clip.
        if ((glossary?.Hotwords ?? terms?.Invoke()) is { } hotwords && model is "scribe_v3" or "scribe_v2" or "scribe_v2_medical")
            foreach (var term in hotwords.Select(t => t.Trim()).Where(ValidTerm).Distinct(StringComparer.OrdinalIgnoreCase).Take(100))
                form.Add(new StringContent(term), "keyterms");
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
        }
        var result = await response.Content.ReadFromJsonAsync<Transcript>(cancellationToken: token).ConfigureAwait(false);
        var text = result?.Text?.Trim() ?? throw new CloudRequestException("invalid_response");
        var lang = RecognizedLanguage(TranslationLanguage(result?.Language) ?? TranslationLanguage(language), text);
        var words = (result?.Words ?? []).Where(w => w.Type == "word").ToArray();
        return words.Length > 0 && words.All(w => !string.IsNullOrEmpty(w.Text) && w.Start is >= 0 and < float.PositiveInfinity)
            ? new(text, lang, words.Select(w => w.Text!).ToArray(), words.Select(w => w.Start!.Value).ToArray())
            : new(text, lang);
    }

    private static string? TranslationLanguage(string? value) => value switch
    {
        "cmn" => "zh",
        "yue" => "zh-TW",
        { Length: 3 } => LanguageCodes.GetValueOrDefault(value),
        _ => value,
    };

    private static bool ValidTerm(string text) => text.Length is > 0 and <= 50
        && text.IndexOfAny(['<', '>', '{', '}', '[', ']', '\\']) < 0
        && text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length <= 5;

    private sealed record Transcript(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("language_code")] string? Language,
        [property: JsonPropertyName("words")] Word[]? Words);

    private sealed record Word(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("start")] float? Start);
}
