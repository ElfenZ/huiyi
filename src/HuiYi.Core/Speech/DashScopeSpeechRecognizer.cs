using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Speech;

public sealed class DashScopeSpeechRecognizer : CloudSpeechRecognizer
{
    /// Stable platform key-store identifier for this provider.
    public const string KeyId = "asr-dashscope";
    /// Region identifier for Beijing workspaces.
    public const string Beijing = "cn-beijing";
    /// Region identifier for Singapore workspaces.
    public const string Singapore = "ap-southeast-1";
    /// Default model sent to the provider.
    public const string DefaultModel = "qwen-audio-3.1-asr-flash";
    private const string Path = "/api/v1/services/aigc/multimodal-generation/generation";
    private const string WavePrefix = "data:audio/wav;base64,";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly Uri? endpoint;
    private readonly string key;
    private readonly string? language;
    private readonly Func<IEnumerable<string>>? terms;

    /// Creates an adapter for the configured service and optional local fallback.
    public DashScopeSpeechRecognizer(string workspace, string region, string key, string? language = null,
        Func<IEnumerable<string>>? terms = null, ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null)
        : this(WorkspaceEndpoint(workspace, region), key, language, terms, fallback, failed, timeout) { }

    /// Creates an adapter for the configured service and optional local fallback.
    internal DashScopeSpeechRecognizer(Uri? endpoint, string key, string? language, Func<IEnumerable<string>>? terms,
        ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout)
        : base("dashscope", fallback, failed, timeout)
    {
        this.endpoint = endpoint;
        this.key = key;
        this.language = LanguageHint(language);
        this.terms = terms;
    }

    /// Reports whether recognition is billed and returns token timings.
    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps;

    /// Validates the workspace before building its official hostname.
    public static bool ValidWorkspace(string value) => value.Length is > 0 and <= 63
        && char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1])
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// Resolves the official endpoint for a supported workspace and region.
    public static Uri? WorkspaceEndpoint(string workspace, string region) => ValidWorkspace(workspace) && region is Beijing or Singapore
        ? new($"https://{workspace}.{region}.maas.aliyuncs.com{Path}") : null;

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? glossary)
    {
        if (endpoint == null || string.IsNullOrWhiteSpace(key))
            throw new CloudRequestException("missing_configuration", retryable: false);
        if (samples.Length > Recognizer.SampleRate * 5 * 60)
            throw new CloudRequestException("audio_too_long", retryable: false);

        var wave = WavePrefix + Convert.ToBase64String(CloudSpeechAudio.Wave(samples));
        var audio = new { type = "input_audio", input_audio = new { data = wave } };
        var input = new { messages = new[] { new { role = "user", content = new[] { audio } } } };
        var options = new Dictionary<string, object> { ["format"] = "wav", ["sample_rate"] = "16000" };
        if (language != null) options["language_hints"] = new[] { language };
        // Inline vocabulary tracks the current meeting without creating a cloud-side list.
        var vocabulary = (glossary?.Hotwords ?? terms?.Invoke())?.Select(t => t.Trim()).Where(ValidTerm)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToDictionary(t => t, _ => 4);
        if (vocabulary is { Count: > 0 }) options["vocabulary"] = vocabulary;
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        message.Headers.Add("X-DashScope-SSE", "disable");
        message.Content = JsonContent.Create(new { model = DefaultModel, input, parameters = options });
        using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            // HTTP 429 covers both temporary rate limits and exhausted credits.
            var code = status == 429 ? await ErrorCodeAsync(response, token).ConfigureAwait(false) : null;
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status) && !QuotaExhausted(code));
        }
        var envelope = await response.Content.ReadFromJsonAsync<Response>(cancellationToken: token).ConfigureAwait(false);
        if (envelope?.Code is { Length: > 0 } error)
            throw new CloudRequestException("service_error", status,
                error is "Throttling.RateQuota" or "InternalError" or "ServiceUnavailable");
        var result = envelope?.Output;
        var text = result?.Text?.Trim() ?? throw new CloudRequestException("invalid_response");
        var lang = RecognizedLanguage(language, text);
        // output.text covers the whole clip; output.sentence only describes the current sentence.
        var words = result?.Sentence is { Ended: true } s && s.Text?.Trim() == text ? s.Words : null;
        return words is { Length: > 0 } && words.All(w => w.Fixed && !string.IsNullOrEmpty(w.Text) && w.Begin is >= 0)
            ? new(text, lang, words.Select(w => w.Text + w.Punctuation).ToArray(), words.Select(w => w.Begin!.Value / 1000f).ToArray())
            : new(text, lang);
    }

    private static bool ValidTerm(string text) => text.Length > 0 && (text.All(char.IsAscii)
        ? text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 7
        : text.EnumerateRunes().Count() <= 15);

    private static bool QuotaExhausted(string? code) => code is "Throttling.AllocationQuota" or "insufficient_quota";

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken token)
    {
        try { return (await response.Content.ReadFromJsonAsync<Response>(cancellationToken: token).ConfigureAwait(false))?.Code; }
        catch (JsonException) { return null; }
    }

    private sealed record Response(
        [property: JsonPropertyName("output")] Transcript? Output,
        [property: JsonPropertyName("code")] string? Code);
    private sealed record Transcript([property: JsonPropertyName("text")] string? Text, Sentence? Sentence);
    private sealed record Sentence(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("sentence_end")] bool Ended,
        [property: JsonPropertyName("words")] Word[]? Words);
    private sealed record Word(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("punctuation")] string? Punctuation,
        [property: JsonPropertyName("begin_time")] int? Begin,
        [property: JsonPropertyName("fixed")] bool Fixed);
}
