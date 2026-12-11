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
    AsrModel Model { get; }
    bool IsRemote { get; }
    Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
    SpeechCapabilities Capabilities => IsRemote ? SpeechCapabilities.Metered : SpeechCapabilities.None;
    Recognized Recognize(float[] samples);
    Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples);
    Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) => Recognize(samples, token);
}

/// Vocabulary for this decode, independent of which other tasks share the model.
public sealed record SpeechVocabulary(IReadOnlyList<GlossaryTerm> Terms,
    Func<string, (string Text, IReadOnlyList<TermFix> Fixes)> Fix, string? TranslationTarget = null)
{
    public IEnumerable<string> Hotwords => Terms.Select(t => t.Text);
}
