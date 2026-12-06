namespace HuiYi.Speech;

public static class AsrBackends
{
    public const string Local = "local";
    public const string Soniox = "soniox";
    public const string OpenAi = "openai-compatible";

    public static string Normalize(string? value) => value is Soniox or OpenAi ? value : Local;
}
