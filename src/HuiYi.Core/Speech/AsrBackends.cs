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

    public static IReadOnlyList<string> Remote { get; } = Array.AsReadOnly(new[] { DeepSeek, Soniox, OpenAi, ElevenLabs, Volc, DashScope });

    public static string Normalize(string? value) => value is DeepSeek or Soniox or OpenAi or ElevenLabs or Volc or DashScope ? value : Local;
}
