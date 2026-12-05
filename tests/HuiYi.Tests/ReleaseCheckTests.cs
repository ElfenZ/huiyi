using HuiYi;

namespace HuiYi.Tests;

public class ReleaseCheckTests
{
    [Theory]
    [InlineData("v0.5.0", "0.4.0", true)]
    [InlineData("0.4.1", "0.4.0", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("v0.4.0", "0.4.0", false)]
    [InlineData("0.4", "0.4.0", false)]
    [InlineData("0.3.9", "0.4.0", false)]
    [InlineData("invalid", "0.4.0", false)]
    [InlineData("v0.5.0", "", false)]
    public void IsNewerComparesNormalizedVersions(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, ReleaseCheck.IsNewer(candidate, current));
    }

    [Fact]
    public void PickAndroidApkMatchesDeviceAbiWithoutMixingArchitectures()
    {
        var assets = new[]
        {
            new ReleaseAsset("HuiYi-Setup.exe", "https://example.com/setup.exe", 50_000_000),
            new ReleaseAsset("HuiYi-Android-arm64.apk", "https://example.com/arm64.apk", 24_000_000),
            new ReleaseAsset("HuiYi-Android-x64.apk", "https://example.com/x64.apk", 25_000_000),
        };

        var armHit = ReleaseCheck.PickAndroidApk(assets, ["arm64-v8a", "armeabi-v7a"]);
        Assert.NotNull(armHit);
        Assert.Equal("HuiYi-Android-arm64.apk", armHit.Name);

        var x64Hit = ReleaseCheck.PickAndroidApk(assets, ["x86_64", "x86"]);
        Assert.NotNull(x64Hit);
        Assert.Equal("HuiYi-Android-x64.apk", x64Hit.Name);

        // Phone with arm64 must never receive an x64-only APK.
        var x64Only = new[] { assets[0], assets[2] };
        Assert.Null(ReleaseCheck.PickAndroidApk(x64Only, ["arm64-v8a"]));
    }

    [Fact]
    public void ParseLatestReleaseExtractsNotesAndMatchingApk()
    {
        const string json = """
        {
          "tag_name": "v0.5.0",
          "html_url": "https://github.com/LingyiChen-AI/huiyi/releases/tag/v0.5.0",
          "draft": false,
          "prerelease": false,
          "body": "## 新功能\n\n- **新增安卓端**会议记录与纪要 [查看](https://example.com)\n- 支持应用内版本检查\n\n## 下载\n\n- **HuiYi-Setup.exe**：Windows 安装包\n\n---\n\n## 完整改动\n- internal commit",
          "assets": [
            { "name": "HuiYi-Setup.exe", "browser_download_url": "https://example.com/HuiYi-Setup.exe", "size": 50000000 },
            { "name": "HuiYi-Android-arm64.apk", "browser_download_url": "https://example.com/HuiYi-Android-arm64.apk", "size": 24000000 },
            { "name": "HuiYi-Android-x64.apk", "browser_download_url": "https://example.com/HuiYi-Android-x64.apk", "size": 25000000 }
          ]
        }
        """;

        var info = ReleaseCheck.ParseLatestRelease(json, "0.4.0", ["arm64-v8a"]);
        Assert.NotNull(info);
        Assert.Equal("0.5.0", info.Version);
        Assert.Equal("v0.5.0", info.Tag);
        Assert.Equal("HuiYi-Android-arm64.apk", info.ApkAsset?.Name);
        Assert.Equal(["新增安卓端会议记录与纪要", "支持应用内版本检查"], info.Notes);

        // Same version returns null (already up to date).
        Assert.Null(ReleaseCheck.ParseLatestRelease(json, "0.5.0", ["arm64-v8a"]));
    }

    [Fact]
    public void ParseLatestReleaseIgnoresDraftAndPrerelease()
    {
        const string draftJson = """{ "tag_name": "v9.0.0", "draft": true, "prerelease": false }""";
        const string preJson = """{ "tag_name": "v9.0.0", "draft": false, "prerelease": true }""";

        Assert.Null(ReleaseCheck.ParseLatestRelease(draftJson, "0.4.0", ["arm64-v8a"]));
        Assert.Null(ReleaseCheck.ParseLatestRelease(preJson, "0.4.0", ["arm64-v8a"]));
    }

    [Fact]
    public void ParseNotesBulletsStripsInlineCodeBackticks()
    {
        var bullets = ReleaseCheck.ParseNotesBullets("- **支持**按 `Enter` 发送，范围 `35% ~ 100%`。");
        Assert.Equal(["支持按 Enter 发送，范围 35% ~ 100%。"], bullets);
    }
}
