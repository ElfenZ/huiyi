using System.Buffers.Binary;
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

    public OpenAiSpeechRecognizer(string baseUrl, string key, string model, string? language = null,
        ISpeechRecognizer? fallback = null, Action<bool>? failed = null)
        : this(baseUrl, key, model, language, fallback, failed, null) { }

    internal OpenAiSpeechRecognizer(string baseUrl, string key, string model, string? language,
        ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout)
        : base("openai-compatible", fallback, failed, timeout)
    {
        if (TryBaseUrl(baseUrl, out var normalized)) endpoint = new(normalized + "/audio/transcriptions");
        this.key = key;
        this.model = model;
        this.language = LanguageHint(language);
    }

    public override SpeechCapabilities Capabilities => SpeechCapabilities.Metered;

    public static bool TryBaseUrl(string? value, out string normalized)
    {
        normalized = "";
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        normalized = uri.AbsoluteUri.TrimEnd('/');
        return !normalized.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase);
    }

    protected override async Task<Recognized> RequestAsync(float[] samples, CancellationToken token)
    {
        if (endpoint == null || string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(key))
            throw new CloudRequestException("missing_configuration", retryable: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var form = new MultipartFormDataContent();
        request.Content = form;
        var wav = new ByteArrayContent(Wave(samples));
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
        var text = ReadString(root, "text")?.Trim() ?? throw new CloudRequestException("invalid_response");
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

    private static byte[] Wave(float[] samples)
    {
        const int header = 44;
        const int rate = Recognizer.SampleRate;
        var dataLength = checked(samples.Length * 2);
        var wav = new byte[checked(header + dataLength)];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1); // PCM.
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1); // Mono.
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), dataLength);
        CloudSpeechAudio.WritePcm16(samples, wav.AsSpan(header));
        return wav;
    }
}
