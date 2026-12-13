using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Speech;

/// Creates an adapter for the configured service and optional local fallback.
public sealed class DeepgramSpeechRecognizer(string key, string model, string? language = null,
    ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null, HttpClient? http = null)
    : CloudSpeechRecognizer(AsrBackends.Deepgram, fallback, failed, timeout)
{
    /// Default model sent to the provider.
    public const string DefaultModel = "nova-3";
    /// Official audio recognition endpoint.
    public static readonly Uri Endpoint = new("https://api.deepgram.com/v1/listen");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

    /// Reports whether recognition is billed and returns token timings.
    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps;

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model))
            throw new CloudRequestException("missing_configuration", retryable: false);
        var hint = LanguageHint(language) == null && language != "multi" ? null : language;
        var query = new List<string> { $"model={Uri.EscapeDataString(model)}", "smart_format=true" };
        query.Add(hint == null ? "detect_language=true" : $"language={Uri.EscapeDataString(hint)}");
        var parameter = model.StartsWith("nova-3", StringComparison.Ordinal) ? "keyterm"
            : model.StartsWith("nova-2", StringComparison.Ordinal) || model.StartsWith("nova-1", StringComparison.Ordinal)
                || model is "nova" or "enhanced" or "base" ? "keywords" : null;
        if (parameter != null && vocabulary != null)
        {
            var terms = vocabulary.Hotwords.Select(t => t.Trim()).Where(t => t.Length is > 0 and <= 50 && !t.Contains(':'))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(25).ToArray();
            if (terms.Length > 0)
            {
                query.Add("redact_usage=true");
                query.AddRange(terms.Select(t => $"{parameter}={Uri.EscapeDataString(t)}"));
            }
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, new UriBuilder(Endpoint) { Query = string.Join('&', query) }.Uri);
        request.Headers.Authorization = new("Token", key);
        request.Content = new ByteArrayContent(CloudSpeechAudio.Wave(samples));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var response = await (http ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
        }
        var body = await response.Content.ReadFromJsonAsync<Reply>(cancellationToken: token).ConfigureAwait(false);
        var channel = body?.Results?.Channels?.FirstOrDefault();
        var alternative = channel?.Alternatives?.FirstOrDefault();
        var text = alternative?.Text?.Trim() ?? throw new CloudRequestException("invalid_response");
        var detected = channel?.Language ?? alternative.Words?.FirstOrDefault()?.Language;
        var lang = RecognizedLanguage(detected ?? (hint == "multi" ? null : hint), text);
        var words = alternative.Words ?? [];
        return words.Length > 0 && words.All(w => !string.IsNullOrEmpty(w.WordText) && w.Start is >= 0 and < float.PositiveInfinity)
            ? new(text, lang, words.Select(w => w.Punctuated ?? w.WordText!).ToArray(), words.Select(w => w.Start!.Value).ToArray())
            : new(text, lang);
    }

    private sealed record Reply(Results? Results);
    private sealed record Results(Channel[]? Channels);
    private sealed record Channel(Alternative[]? Alternatives, [property: JsonPropertyName("detected_language")] string? Language);
    private sealed record Alternative([property: JsonPropertyName("transcript")] string? Text, Word[]? Words);
    private sealed record Word([property: JsonPropertyName("word")] string? WordText,
        [property: JsonPropertyName("punctuated_word")] string? Punctuated, float? Start, string? Language);
}
