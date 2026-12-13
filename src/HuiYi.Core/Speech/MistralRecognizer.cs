using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace HuiYi.Speech;

/// Creates an adapter for the configured service and optional local fallback.
public sealed class MistralSpeechRecognizer(string key, string model, string? language = null,
    ISpeechRecognizer? fallback = null, Action<bool>? failed = null, TimeSpan? timeout = null, HttpClient? http = null)
    : CloudSpeechRecognizer(AsrBackends.Mistral, fallback, failed, timeout)
{
    /// Default model sent to the provider.
    public const string DefaultModel = "voxtral-mini-transcribe-3";
    /// Official audio recognition endpoint.
    public static readonly Uri Endpoint = new("https://api.mistral.ai/v1/audio/transcriptions");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });

    /// Reports whether recognition is billed and returns token timings.
    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered;

    private static bool IsVoxtral3(string model) => model is DefaultModel or "voxtral-mini-transcribe-3-0" or
        "voxtral-mini-transcribe-latest" or "voxtral-small-transcribe-3" or "voxtral-small-transcribe-3-0";

    private static bool SupportsContextBias(string model) => IsVoxtral3(model) || model == "voxtral-mini-2602";

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model))
            throw new CloudRequestException("missing_configuration", retryable: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new("Bearer", key);
        var form = new MultipartFormDataContent();
        request.Content = form;
        var audio = new ByteArrayContent(CloudSpeechAudio.Wave(samples));
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "speech.wav");
        form.Add(new StringContent(model), "model");
        var hint = LanguageHint(language);
        if (hint != null) form.Add(new StringContent(hint), "language");
        else if (IsVoxtral3(model)) form.Add(new StringContent("true"), "return_language");
        if (vocabulary != null && SupportsContextBias(model))
            foreach (var term in vocabulary.Hotwords.Select(t => t.Trim()).Where(t => t.Length is > 0 and <= 50)
                         .Distinct(StringComparer.OrdinalIgnoreCase).Take(25))
                form.Add(new StringContent(term), "context_bias");
        using var response = await (http ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            throw new CloudRequestException("http_error", status, CloudRequestException.TransientStatus(status));
        }
        var body = await response.Content.ReadFromJsonAsync<Reply>(cancellationToken: token).ConfigureAwait(false);
        var text = body?.Text?.Trim() ?? throw new CloudRequestException("invalid_response");
        return new(text, RecognizedLanguage(body.Language ?? hint, text));
    }

    private sealed record Reply(string? Text, string? Language);
}
