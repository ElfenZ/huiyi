namespace HuiYi.Speech;

/// Importing or transcribing needs the speech models, and they are not downloaded yet. The message is English, for the
/// command-line tool; the apps' windows catch this type and say it in the user's language.
public sealed class ModelsNotReadyException() : InvalidOperationException("speech models are not downloaded yet");
