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
    /// Reports the model identifier used by existing callers.
    AsrModel Model { get; }
    /// Reports whether audio is decoded by a network service.
    bool IsRemote { get; }
    /// Default glossary correction for calls without task-scoped vocabulary.
    Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
    /// Reports whether recognition is billed and returns token timings.
    SpeechCapabilities Capabilities => IsRemote ? SpeechCapabilities.Metered : SpeechCapabilities.None;
    /// Decodes the supplied 16 kHz PCM clip.
    Recognized Recognize(float[] samples);
    /// Decodes the supplied 16 kHz PCM clip.
    Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples);
    /// Decodes the supplied 16 kHz PCM clip.
    Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) => Recognize(samples, token);
}

/// Vocabulary for this decode, independent of which other tasks share the model.
public sealed record SpeechVocabulary(IReadOnlyList<GlossaryTerm> Terms,
    Func<string, (string Text, IReadOnlyList<TermFix> Fixes)> Fix, string? TranslationTarget = null)
{
    /// Returns source terms for provider word hints.
    public IEnumerable<string> Hotwords => Terms.Select(t => t.Text);
}
