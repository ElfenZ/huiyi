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
}
