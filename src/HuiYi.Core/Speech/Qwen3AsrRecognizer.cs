using HuiYi.Localization;
using SherpaOnnx;
using System.Runtime.InteropServices;
using System.Text;

namespace HuiYi.Speech;

/// Autoregressive offline ASR. It emits text, but does not align words to audio.
internal sealed class Qwen3AsrRecognizer : ISpeechRecognizer
{
    internal const SpeechCapabilities SupportedCapabilities = SpeechCapabilities.None;
    private readonly OfflineRecognizer recognizer;
    private readonly object gate = new();
    private readonly string? language;
    private bool disposed;

    public SpeechCapabilities Capabilities => SupportedCapabilities;
    public Func<IEnumerable<string>>? Hotwords { get; set; }

    public Qwen3AsrRecognizer(ModelStore models, AsrModel model, int threads, string? language)
    {
        if (!models.IsAsrReady(model)) throw new InvalidOperationException(L.T("请先完成识别模型下载"));
        this.language = language;
        var id = AsrModels.IdOf(model);
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = Recognizer.SampleRate;
        config.FeatConfig.FeatureDim = 128;
        config.ModelConfig.Qwen3Asr.ConvFrontend = models.PathOf($"{id}/conv_frontend.onnx");
        config.ModelConfig.Qwen3Asr.Encoder = models.PathOf($"{id}/encoder.int8.onnx");
        config.ModelConfig.Qwen3Asr.Decoder = models.PathOf($"{id}/decoder.int8.onnx");
        config.ModelConfig.Qwen3Asr.Tokenizer = models.PathOf($"{id}/tokenizer");
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        config.DecodingMethod = "greedy_search";
        recognizer = new OfflineRecognizer(config);
    }

    public Recognized Recognize(float[] samples) => Recognize(samples, null);

    public Recognized Recognize(float[] samples, IEnumerable<string>? hotwords)
    {
        if (samples.Length < Recognizer.SampleRate / 10 || !samples.Any(v => Math.Abs(v) > 1e-5f)) return new("", "");
        lock (gate)
        {
            if (disposed) return new("", "");
            using var stream = recognizer.CreateStream();
            if (stream.Handle == IntPtr.Zero) throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            if ((hotwords ?? Hotwords?.Invoke()) is { } terms && HotwordCsv(terms) is { Length: > 0 } words)
                SetOptionUtf8(new HandleRef(stream, stream.Handle), "hotwords", words);
            if (LanguageName(language) is { } name) stream.SetOption("language", name);
            stream.AcceptWaveform(Recognizer.SampleRate, samples);
            recognizer.Decode(stream);
            // sherpa-onnx 2.0.1 can return the alternate EOS token followed by invented text (#4294).
            var text = TrimEndToken(stream.Result.Text);
            return new(text, Languages.FromRecognizer(LanguageName(language) == null ? null : language, text, multilingual: true));
        }
    }

    internal static string TrimEndToken(string text)
    {
        var eos = text.IndexOf("<|endoftext|>", StringComparison.Ordinal);
        return (eos < 0 ? text : text[..eos]).Trim();
    }

    // Prompt, audio and output share only 512 tokens. Restrict hints rather than crowd out audio.
    internal static string HotwordCsv(IEnumerable<string> terms)
    {
        var budget = 48;
        var chosen = new List<string>();
        foreach (var word in terms.Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (word.Length == 0 || word.Contains(',') || word.Contains('<') || word.Any(char.IsControl)) continue;
            var bytes = Encoding.UTF8.GetByteCount(word) + 1;
            if (bytes > budget) continue;
            chosen.Add(word);
            budget -= bytes;
        }
        return string.Join(',', chosen);
    }

    private static string? LanguageName(string? code) => Recognizer.WhisperLanguageCode(code) switch
    {
        "zh" => "Chinese", "yue" => "Cantonese", "en" => "English", "ja" => "Japanese", "ko" => "Korean",
        "ar" => "Arabic", "de" => "German", "fr" => "French", "es" => "Spanish", "pt" => "Portuguese",
        "id" => "Indonesian", "it" => "Italian", "ru" => "Russian", "th" => "Thai", "vi" => "Vietnamese",
        "hi" => "Hindi", "tr" => "Turkish", "pl" => "Polish", "nl" => "Dutch", "sv" => "Swedish",
        "fil" => "Filipino", "ms" => "Malay", "fa" => "Persian", "el" => "Greek", "hu" => "Hungarian",
        "mk" => "Macedonian", "fi" => "Finnish", "uk" => "Ukrainian", "ro" => "Romanian", "cs" => "Czech",
        "da" => "Danish", _ => null,
    };

    // The managed 2.0.1 binding uses LPStr (the Windows ANSI code page); the native API expects UTF-8.
    [DllImport("sherpa-onnx-c-api", EntryPoint = "SherpaOnnxOfflineStreamSetOption", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SetOptionUtf8(HandleRef handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            recognizer.Dispose();
        }
    }
}
