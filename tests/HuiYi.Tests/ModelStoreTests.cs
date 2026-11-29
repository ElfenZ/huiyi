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
}
