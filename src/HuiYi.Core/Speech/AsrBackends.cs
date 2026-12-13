namespace HuiYi.Speech;

public static class AsrBackends
{
    /// Settings identifier for the DeepSeek backend.
    public const string DeepSeek = "deepseek";
    /// Settings identifier for the Local backend.
    public const string Local = "local";
    /// Settings identifier for the Soniox backend.
    public const string Soniox = "soniox";
    /// Settings identifier for the OpenAi backend.
    public const string OpenAi = "openai-compatible";

    /// Settings identifier for the ElevenLabs backend.
    public const string ElevenLabs = "elevenlabs";

    /// Settings identifier for the Volc backend.
    public const string Volc = "volc";

    /// Settings identifier for the DashScope backend.
    public const string DashScope = "dashscope";

    /// Settings identifier for the Deepgram backend.
    public const string Deepgram = "deepgram";
    /// Settings identifier for the Mistral backend.
    public const string Mistral = "mistral";

    /// Lists the available paid recognition backends.
    public static IReadOnlyList<string> Remote { get; } =
        Array.AsReadOnly(new[] { DeepSeek, Soniox, OpenAi, ElevenLabs, Volc, DashScope, Deepgram, Mistral });

    /// Keeps known route identifiers and falls back to local recognition.
    public static string Normalize(string? value) =>
        value != null && Remote.Contains(value) ? value : Local;
}
