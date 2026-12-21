using HuiYi.Speech;

namespace HuiYi.Tests;

/// The one place that decides whether a decoder of the new kind exists: its capability bits, its
/// address, and how a timed answer is laid out. A decoder that answers with nothing to align must
/// never be mistaken for an empty success.
public sealed class TimedSegmentCapabilityTests
{
    [Fact]
    public void TheTimedSegmentBitDoesNotBringALiveDraftOrASecondDecode()
    {
        // Read from ListenEngine's own rules: drafting and re-decoding are driven by RepeatedDecoding,
        // which a timed-segment decoder does not carry.
        using var engine = new ListenEngine(new Timed(), new ModelStore());
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
        Assert.True(engine.SplitsTimedLines);
        Assert.False(engine.CanSplitTurns);
    }

    [Fact]
    public void AnOtherDecoderKeepsItsExistingDraftingAndSplitting()
    {
        using var ordinary = new ListenEngine(new Ordinary(), new ModelStore());
        Assert.False(ordinary.SplitsTimedLines);
        Assert.Equal(TimeSpan.Zero, ordinary.PartialEvery);

        using var local = new ListenEngine(new Repeated(), new ModelStore());
        Assert.True(local.CanSplitTurns);
        Assert.True(local.PartialEvery > TimeSpan.Zero);
        Assert.False(local.SplitsTimedLines);
    }

    [Fact]
    public void TheRecognizerAdvertisesMeteredTimedSegmentsAndWordTimes()
    {
        using var recognizer = new QwenAlignerRecognizer("http://127.0.0.1:1", "", "m");
        var capabilities = recognizer.Capabilities;
        Assert.True(capabilities.HasFlag(SpeechCapabilities.Metered));
        Assert.True(capabilities.HasFlag(SpeechCapabilities.WordTimestamps));
        Assert.True(capabilities.HasFlag(SpeechCapabilities.TimedSegments));
        Assert.False(capabilities.HasFlag(SpeechCapabilities.RepeatedDecoding));
    }

    private sealed class Timed : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities =>
            SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps | SpeechCapabilities.TimedSegments;
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }

    private sealed class Ordinary : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.Metered;
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }

    private sealed class Repeated : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.WordTimestamps | SpeechCapabilities.RepeatedDecoding;
        public Recognized Recognize(float[] samples) => new("", "");
        public void Dispose() { }
    }
}
