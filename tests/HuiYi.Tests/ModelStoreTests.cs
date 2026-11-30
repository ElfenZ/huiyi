using HuiYi.Speech;

namespace HuiYi.Tests;

public class ModelStoreTests
{
    [Fact]
    public void OrderUrlsPutsChinaMirrorFirstWhenEnabledAndOfficialFirstWhenDisabled()
    {
        foreach (var file in ModelStore.Files)
        {
            var cnFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: true);
            Assert.Equal(file.Urls.Length, cnFirst.Length);
            Assert.True(ModelStore.IsChinaMirrorUrl(cnFirst[0]), $"Expected China mirror first for {file.RelativePath}, got {cnFirst[0]}");
            Assert.False(ModelStore.IsChinaMirrorUrl(cnFirst[^1]), $"Expected official fallback last for {file.RelativePath}, got {cnFirst[^1]}");

            var officialFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: false);
            Assert.Equal(file.Urls.Length, officialFirst.Length);
            Assert.False(ModelStore.IsChinaMirrorUrl(officialFirst[0]), $"Expected official host first for {file.RelativePath}, got {officialFirst[0]}");
            Assert.True(ModelStore.IsChinaMirrorUrl(officialFirst[^1]), $"Expected China mirror fallback last for {file.RelativePath}, got {officialFirst[^1]}");
        }
    }

    [Fact]
    public void WhisperSmallFilesIncludeSharedModelsAndChinaMirrors()
    {
        var files = ModelStore.FilesFor(AsrModel.WhisperSmall);
        Assert.Contains(files, f => f.RelativePath == "whisper-small/small-encoder.int8.onnx");
        Assert.Contains(files, f => f.RelativePath == "whisper-small/small-decoder.int8.onnx");
        Assert.Contains(files, f => f.RelativePath == "whisper-small/small-tokens.txt");
        Assert.Contains(files, f => f.RelativePath == "silero_vad.onnx");
        Assert.DoesNotContain(files, f => f.RelativePath.StartsWith("sense-voice/"));
        foreach (var file in ModelStore.WhisperSmallFiles)
        {
            Assert.Equal(64, file.Sha256.Length);
            var cnFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: true);
            Assert.True(ModelStore.IsChinaMirrorUrl(cnFirst[0]));
        }
    }

    [Theory]
    [InlineData(null, "Привет, как дела?", true, "ru")]
    [InlineData("de", "Alles hat ein Ende.", true, "de")]
    [InlineData(null, "مرحبا بالعالم", true, "ar")]
    [InlineData(null, "สวัสดีครับ", true, "th")]
    [InlineData(null, "Bonjour, ça va très bien!", true, "auto")]
    [InlineData(null, "Hello everyone", true, "en")]
    public void MultilingualLanguageDetectionHandlesSmallLanguages(string? tag, string text, bool multilingual, string expected) =>
        Assert.Equal(expected, Languages.FromRecognizer(tag, text, multilingual));
}
