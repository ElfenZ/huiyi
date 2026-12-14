namespace HuiYi.Speech;

[Flags]
public enum SpeechCapabilities
{
    None = 0,
    WordTimestamps = 1,
    RepeatedDecoding = 2,
    Metered = 4,
}

/// Decodes a 16 kHz mono clip. Implementations may be shared by multiple worker threads.
public interface ISpeechRecognizer : IDisposable
{
    SpeechCapabilities Capabilities { get; }
    Recognized Recognize(float[] samples);
    Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples);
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
    public IEnumerable<string> Hotwords => Terms.Select(t => t.Text);
}
