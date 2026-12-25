namespace HuiYi.Speech;

[Flags]
public enum SpeechCapabilities
{
    None = 0,
    WordTimestamps = 1,
    RepeatedDecoding = 2,
    Metered = 4,
    /// One decode returns every piece with its own start and end, so a clip is laid out as several
    /// lines from that single answer. Never implies another request: no live draft and no re-decode
    /// per cut.
    TimedSegments = 8,
    /// A whole-clip decoder that is meant to be handed long windows (tens of seconds, cut at the
    /// longest pauses) rather than short utterances when a file is imported or re-transcribed.
    /// Live meetings keep the short utterance window so the subtitles keep flowing.
    LongWindows = 16,
}

/// Decodes a 16 kHz mono clip. Implementations may be shared by multiple worker threads.
public interface ISpeechRecognizer : IDisposable
{
    AsrModel Model => AsrModel.SenseVoice;
    bool IsRemote => Capabilities.HasFlag(SpeechCapabilities.Metered);
    SpeechCapabilities Capabilities => SpeechCapabilities.RepeatedDecoding |
        (AsrModels.IsWhisper(Model) ? SpeechCapabilities.None : SpeechCapabilities.WordTimestamps);
    Recognized Recognize(float[] samples);
    Recognized Recognize(float[] samples, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Recognize(samples);
    }
    Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) => Recognize(samples, token);
}

// Null means the local fallback could not be loaded; an empty recognition is still a valid result.
internal interface IDeferredSpeechFallback : ISpeechRecognizer
{
    Recognized? TryRecognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary);
}

/// Vocabulary for this decode, independent of which other tasks share the model.
public sealed record SpeechVocabulary(IReadOnlyList<GlossaryTerm> Terms,
    Func<string, (string Text, IReadOnlyList<TermFix> Fixes)> Fix, string? TranslationTarget = null)
{
    /// The terms a decoder is offered as something to listen for. Usually `Terms` itself; when the
    /// meeting has a group of its own it is `Glossary.HotwordTerms`, which starts with the group's
    /// words and then alternates the two lists, so a service stopping at its own limit takes from
    /// both. Never affects `Fix` or `Terms`: corrections keep the order they have always had.
    public IReadOnlyList<GlossaryTerm> HotwordTerms { get; init; } = Terms;

    public IEnumerable<string> Hotwords => HotwordTerms.Select(t => t.Text);
}

/// The glossary correction for a consumer that takes one recognition as one piece of text.
public static class SpeechGlossary
{
    /// Corrects `result.Text` for a whole-clip consumer (speak-back, the after-meeting refinement),
    /// which never lays a timed answer out line by line. A timed-segment decoder's answer arrives
    /// uncorrected by design — the layout corrects each line — so these two apply the correction
    /// themselves. Any other decoder was already corrected when it decoded, and is returned as it is:
    /// running the glossary twice could replace a word the first pass had just written.
    public static Recognized CorrectWholeText(Recognized result, SpeechVocabulary? vocabulary, ISpeechRecognizer recognizer)
    {
        if (!recognizer.Capabilities.HasFlag(SpeechCapabilities.TimedSegments)) return result;
        if ((vocabulary?.Fix) is not { } fix || result.Text.Length == 0) return result;
        try
        {
            var (text, fixes) = fix(result.Text);
            return result with { Text = text, Fixes = fixes.Count == 0 ? null : fixes };
        }
        catch (Exception e)
        {
            Log.Debug($"glossary: whole-text fix failed ({e.GetType().Name})");
            return result;
        }
    }
}
