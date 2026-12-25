namespace HuiYi.Speech;

internal sealed record RealtimeStreamExit(CloudRequestException? Failure);
internal readonly record struct RealtimeDraft(string Text, string TranslationText, string? Language, long Revision);
internal sealed record RealtimeSentence(long Start, long End, Recognized Result, float[]? Samples = null)
{
    internal string? Failure { get; init; }
}

/// One uninterrupted socket clock for one capture channel. Never replay audio on a replacement.
internal interface IRealtimeStreamSession
{
    Task<RealtimeStreamExit> Completion { get; }
    void Feed(long start, float[] samples);
    void Close();
    void Abort();
    bool TryTakeSentence(out RealtimeSentence sentence);
    RealtimeDraft Draft();
}

/// Protocols with no word clock localize a final by matching it to the submitted audio turn.
internal interface IRealtimeCommitSession : IRealtimeStreamSession
{
    bool Commit(long start, float[] samples);
}
