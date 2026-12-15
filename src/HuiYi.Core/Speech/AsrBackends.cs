namespace HuiYi.Speech;

public static class AsrBackends
{
    public const string DeepSeek = "deepseek";
    public const string Local = "local";
    public const string Soniox = "soniox";
    public const string OpenAi = "openai-compatible";

    public const string ElevenLabs = "elevenlabs";

    public const string Volc = "volc";

    public const string DashScope = "dashscope";

    public const string Deepgram = "deepgram";
    public const string Mistral = "mistral";
    /// A self-hosted Qwen3-ASR server that returns the whole transcript with timed segments in one
    /// request. Separate from the OpenAI-compatible slot: its endpoint, language hints and response
    /// shape are its own, and both can be configured at the same time.
    public const string QwenAligner = "qwen-aligner";

    public static IReadOnlyList<string> Remote { get; } = Array.AsReadOnly(new[] { DeepSeek, Soniox, OpenAi, ElevenLabs, Volc, DashScope, Deepgram, Mistral, QwenAligner });

    public static string Normalize(string? value) => value is DeepSeek or Soniox or OpenAi or ElevenLabs or Volc or DashScope or Deepgram or Mistral or QwenAligner ? value : Local;
}
