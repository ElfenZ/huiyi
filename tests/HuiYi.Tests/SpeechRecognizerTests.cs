using HuiYi.Speech;

namespace HuiYi.Tests;

public sealed class SpeechRecognizerTests
{
    [Theory]
    [InlineData(AsrModel.SenseVoice)]
    [InlineData(AsrModel.WhisperBase)]
    [InlineData(AsrModel.WhisperSmall)]
    public void LocalCapabilitiesKeepPreviousCutAndDraftBehavior(AsrModel model)
    {
        var capabilities = Recognizer.CapabilitiesFor(model);
        Assert.Equal(!AsrModels.IsWhisper(model), capabilities.HasFlag(SpeechCapabilities.WordTimestamps));
        Assert.True(capabilities.HasFlag(SpeechCapabilities.RepeatedDecoding));
        Assert.False(capabilities.HasFlag(SpeechCapabilities.Metered));
        using var engine = new ListenEngine(new Stub(capabilities), new ModelStore());
        Assert.Equal(TimeSpan.FromMilliseconds(600), engine.PartialEvery);
    }

    [Fact]
    public void MeteredRecognizerWithoutRepeatedDecodingNeverShowsDraftsEvenWithTimestamps()
    {
        using var engine = new ListenEngine(new Stub(SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps),
            new ModelStore(), partialEvery: TimeSpan.FromMilliseconds(600));
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
    }

    private sealed class Stub(SpeechCapabilities capabilities) : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => capabilities;
        public Recognized Recognize(float[] samples) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
