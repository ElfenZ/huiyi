using System.Text.Json;
using System.Text.Json.Serialization;

internal static class SonioxCompareWire
{
    // Application-level JSON messages. RFC 6455 ping frames do not reset the transcription idle timer.
    public static byte[] Ping(int id) => JsonSerializer.SerializeToUtf8Bytes(new { type = "ping", id });
    public static ReadOnlyMemory<byte> Finalize { get; } = """{"type":"finalize"}"""u8.ToArray();
}

internal sealed record CompareToken(
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("start_ms")] int? StartMs,
    [property: JsonPropertyName("end_ms")] int? EndMs,
    [property: JsonPropertyName("duration_ms")] int? DurationMs,
    [property: JsonPropertyName("is_final")] bool IsFinal,
    [property: JsonPropertyName("translation_status")] string? TranslationStatus)
{
    [JsonIgnore] public bool Spoken => IsFinal && Text is not (null or "" or "<end>" or "<fin>")
        && TranslationStatus != "translation";
    [JsonIgnore] public int? End => EndMs ?? (StartMs is { } start && DurationMs is { } duration ? start + duration : null);
}

internal sealed record CompareFrame(
    [property: JsonPropertyName("tokens")] CompareToken[]? Tokens,
    [property: JsonPropertyName("final_audio_proc_ms")] int? FinalAudioMs,
    [property: JsonPropertyName("total_audio_proc_ms")] int? TotalAudioMs,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("id")] int? Id,
    [property: JsonPropertyName("finished")] bool Finished,
    [property: JsonPropertyName("error_code")] int? ErrorCode);
