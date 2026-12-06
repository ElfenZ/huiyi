using System.Text.Json;
using HuiYi.Speech;

namespace HuiYi.Tests;

public class AsrTranscribeSettingsTests
{
    [Fact]
    public void OldSettingsFollowTheLiveModel()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"asrModel":"whisper-small"}""", Json.Options)!;
        Assert.Equal(AppSettings.FollowLiveAsr, settings.AsrTranscribeModel);
        Assert.Null(settings.ExplicitTranscribeModel());
        Assert.Equal(AsrModel.WhisperSmall, settings.LocalTranscribeModel());
        settings.AsrModel = "sensevoice";
        Assert.Equal(AsrModel.SenseVoice, settings.LocalTranscribeModel());
    }

    [Fact]
    public void ExplicitLocalModelSurvivesRoundTripAndCloudBackendChanges()
    {
        var settings = new AppSettings { AsrModel = "sensevoice", AsrTranscribeModel = "qwen3-asr-1.7b" };
        var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, Json.Options), Json.Options)!;
        restored.AsrBackend = AsrBackends.Soniox;
        Assert.Equal(AsrModel.Qwen3Asr17B, restored.ExplicitTranscribeModel());
        Assert.Equal(AsrModel.Qwen3Asr17B, restored.LocalTranscribeModel());
        Assert.Equal("sensevoice", restored.AsrModel);
    }
}
