using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Speech;

public sealed class VolcSpeechRecognizer : CloudSpeechRecognizer
{
    /// Stable platform key-store identifier for this provider.
    public const string KeyId = "asr-volc";
    private const string Resource = "volc.bigasr.auc_turbo";
    /// Official audio recognition endpoint.
    public static readonly Uri Endpoint = new("https://openspeech.bytedance.com/api/v3/auc/bigmodel/recognize/flash");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly Dictionary<string, string> LanguagesByHint = new(StringComparer.Ordinal)
    {
        ["zh"] = "zh-CN", ["en"] = "en-US", ["ja"] = "ja-JP", ["id"] = "id-ID", ["es"] = "es-MX",
        ["pt"] = "pt-BR", ["de"] = "de-DE", ["fr"] = "fr-FR", ["ko"] = "ko-KR", ["fil"] = "fil-PH",
        ["ms"] = "ms-MY", ["th"] = "th-TH", ["ar"] = "ar-SA", ["it"] = "it-IT", ["bn"] = "bn-BD",
        ["el"] = "el-GR", ["nl"] = "nl-NL", ["ru"] = "ru-RU", ["tr"] = "tr-TR", ["vi"] = "vi-VN",
        ["pl"] = "pl-PL", ["ro"] = "ro-RO", ["ne"] = "ne-NP", ["uk"] = "uk-UA", ["yue"] = "yue-CN",
    };
    private readonly Uri endpoint;
    private readonly string credential;
    private readonly string? language;
    private readonly Func<IEnumerable<string>>? terms;

    /// Creates an adapter for the configured service and optional local fallback.
    public VolcSpeechRecognizer(string credential, string? language = null, Func<IEnumerable<string>>? terms = null,
        ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null)
        : this(Endpoint, credential, language, terms, fallback, failed, timeout) { }

    /// Creates an adapter for the configured service and optional local fallback.
    internal VolcSpeechRecognizer(Uri endpoint, string credential, string? language, Func<IEnumerable<string>>? terms,
        ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout)
        : base("volc", fallback, failed, timeout)
    {
        this.endpoint = endpoint;
        this.credential = credential;
        this.language = LanguageHint(language);
        this.terms = terms;
    }

    /// Reports whether recognition is billed and returns token timings.
    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps;

    /// Checks if this service can accept the requested language hint.
    public static bool SupportsLanguage(string hint) => hint is "" or "auto" || LanguagesByHint.ContainsKey(hint);

    // One DPAPI entry keeps the legacy pair together; new console keys use no separator.
    /// Checks the expected credential format without sending it.
    public static bool ValidCredential(string value) => TryCredential(value, out _, out _);

    private static bool TryCredential(string value, out string? appId, out string key)
    {
        var separator = value.IndexOf(':');
        appId = separator < 0 ? null : value[..separator];
        key = value[(separator + 1)..];
        return key.Length > 0 && key.All(c => char.IsAscii(c) && !char.IsWhiteSpace(c) && !char.IsControl(c) && c != ':')
            && (appId == null || appId.Length > 0 && appId.All(char.IsAsciiDigit));
    }

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? glossary)
    {
        if (!TryCredential(credential, out var appId, out var key) || language != null && !SupportsLanguage(language))
            throw new CloudRequestException("invalid_configuration", retryable: false);
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (appId == null) message.Headers.Add("X-Api-Key", key);
        else
        {
            message.Headers.Add("X-Api-App-Key", appId);
            message.Headers.Add("X-Api-Access-Key", key);
        }
        message.Headers.Add("X-Api-Resource-Id", Resource);
        message.Headers.Add("X-Api-Request-Id", Guid.NewGuid().ToString());
        message.Headers.Add("X-Api-Sequence", "-1");

        var audio = new Dictionary<string, object>
        {
            ["data"] = CloudSpeechAudio.Wave(samples), ["format"] = "wav", ["codec"] = "raw",
            ["rate"] = Recognizer.SampleRate, ["bits"] = 16, ["channel"] = 1,
        };
        if (language != null) audio["language"] = LanguagesByHint[language];
        var request = new Dictionary<string, object> { ["model_name"] = "bigmodel", ["show_utterances"] = true };
        // The default mixed Chinese/English mode works with hotwords, unlike enable_auto_lang.
        var hotwords = (glossary?.Hotwords ?? terms?.Invoke())?.Select(t => t.Trim()).Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5000).Select(t => new { word = t }).ToArray();
        if (hotwords is { Length: > 0 }) request["corpus"] = new { context = JsonSerializer.Serialize(new { hotwords }) };
        message.Content = JsonContent.Create(new { user = new { uid = "huiyi" }, audio, request });
        using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var httpStatus = (int)response.StatusCode;
            throw new CloudRequestException("http_error", httpStatus, CloudRequestException.TransientStatus(httpStatus));
        }
        if (!response.Headers.TryGetValues("X-Api-Status-Code", out var values)
            || !int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var status))
            throw new CloudRequestException("invalid_response");
        if (status == 20000003) return new("", "");
        if (status != 20000000) throw new CloudRequestException("service_error", status, status is >= 55000000 and < 56000000);
        var envelope = await response.Content.ReadFromJsonAsync<Response>(cancellationToken: token).ConfigureAwait(false);
        var result = envelope?.Result;
        var text = result?.Text?.Trim() ?? throw new CloudRequestException("invalid_response");
        var lang = language == null ? Languages.FromRecognizer(null, text) : RecognizedLanguage(language, text);
        var words = (result?.Utterances ?? []).SelectMany(u => u.Words ?? []).ToArray();
        return words.Length > 0 && words.All(w => !string.IsNullOrEmpty(w.Text) && w.Start is >= 0)
            ? new(text, lang, words.Select(w => w.Text!).ToArray(), words.Select(w => w.Start!.Value / 1000f).ToArray())
            : new(text, lang);
    }

    private sealed record Response([property: JsonPropertyName("result")] Transcript? Result);
    private sealed record Transcript(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("utterances")] Utterance[]? Utterances);
    private sealed record Utterance([property: JsonPropertyName("words")] Word[]? Words);
    private sealed record Word(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("start_time")] int? Start);
}
