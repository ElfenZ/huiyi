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

    [Theory]
    [InlineData(AsrModel.Qwen3Asr06B)]
    [InlineData(AsrModel.Qwen3Asr17B)] // Installed 1.7B still uses this decoder for file work.
    public void QwenHasNeitherRepeatedDecodingNorWordTimestamps(AsrModel model)
    {
        var capabilities = Recognizer.CapabilitiesFor(model);
        Assert.Equal(SpeechCapabilities.None, capabilities);
        using var engine = new ListenEngine(new Stub(capabilities), new ModelStore(), partialEvery: TimeSpan.FromMilliseconds(600));
        Assert.Equal(TimeSpan.Zero, engine.PartialEvery);
    }

    [Fact]
    public void QwenDoesNotExposeTextAfterAlternateEndToken() =>
        Assert.Equal("会议开始。", Qwen3AsrRecognizer.TrimEndToken(" 会议开始。<|endoftext|>我没有说的话"));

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
