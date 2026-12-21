using HuiYi.Speech;

namespace HuiYi.Tests;

/// The self-hosted service in the isolated settings: it is its own slot, it may run without a key,
/// and it survives a restart without disturbing the OpenAI-compatible provider beside it.
[Collection("AI key store")]
public sealed class QwenAlignerSettingsTests : IDisposable
{
    private readonly string oldRoaming = Paths.Roaming, oldLocal = Paths.Local;
    private readonly string fixture = Directory.CreateTempSubdirectory("huiyi-qwen-settings-").FullName;
    private string SettingsPath => Path.Combine(fixture, "settings.json");

    public QwenAlignerSettingsTests() => Paths.Local = Paths.Roaming = fixture;

    [Fact]
    public void ANewInstallShipsNoAddressAndNoKey()
    {
        var settings = AppSettings.Load();
        Assert.Equal("", settings.QwenAlignerAsrBaseUrl);
        Assert.Equal(QwenAlignerRecognizer.DefaultModel, settings.QwenAlignerAsrModel);
        Assert.Equal("auto", settings.QwenAlignerAsrLanguage);
        // Nothing was configured, so nothing claims to be ready.
        Assert.False(settings.HasWindowsAsrParameters(AsrBackends.QwenAligner));
    }

    [Fact]
    public void TheServiceIsItsOwnSlotBesideTheOpenAiCompatibleOne()
    {
        var settings = new AppSettings
        {
            QwenAlignerAsrBaseUrl = "http://192.168.1.20:8000/v1",
            QwenAlignerAsrModel = "Qwen3-ASR-1.7B",
            OpenAiAsrBaseUrl = "https://api.groq.com/openai/v1",
            OpenAiAsrModel = "whisper-large-v3-turbo",
        };
        Assert.True(settings.TrySave());
        var loaded = AppSettings.Load();
        Assert.Equal("http://192.168.1.20:8000/v1", loaded.QwenAlignerAsrBaseUrl);
        Assert.Equal("Qwen3-ASR-1.7B", loaded.QwenAlignerAsrModel);
        Assert.Equal("https://api.groq.com/openai/v1", loaded.OpenAiAsrBaseUrl);
        Assert.Equal("whisper-large-v3-turbo", loaded.OpenAiAsrModel);
        // Saving one never rewrites the other's address or model.
        Assert.Equal(RemoteAsrPresets.Groq, loaded.SelectedOpenAiPreset());
    }

    [Fact]
    public void ConfiguredParametersSurviveRestartWithTheLanguageAndModelTheUserChose()
    {
        var settings = new AppSettings
        {
            QwenAlignerAsrBaseUrl = "http://asr-box:9000/v1",
            QwenAlignerAsrModel = "Qwen3-ASR-0.6B",
            QwenAlignerAsrLanguage = "ja",
        };
        Assert.True(settings.TrySave());
        var loaded = AppSettings.Load();
        Assert.True(loaded.HasWindowsAsrParameters(AsrBackends.QwenAligner));
        Assert.Equal("http://asr-box:9000/v1", loaded.QwenAlignerAsrBaseUrl);
        Assert.Equal("Qwen3-ASR-0.6B", loaded.QwenAlignerAsrModel);
        Assert.Equal("ja", loaded.QwenAlignerAsrLanguage);
    }

    [Fact]
    public void TheDefaultModelAndAutoLanguageDoNotCountAsConfigurationByThemselves()
    {
        // Typing nothing but opening the form must not make the service look configured.
        var settings = new AppSettings
        {
            QwenAlignerAsrModel = QwenAlignerRecognizer.DefaultModel,
            QwenAlignerAsrLanguage = "auto",
        };
        Assert.False(settings.HasWindowsAsrParameters(AsrBackends.QwenAligner));
        settings.QwenAlignerAsrLanguage = "yue";
        Assert.True(settings.HasWindowsAsrParameters(AsrBackends.QwenAligner));
    }

    [Fact]
    public void AnOldSettingsFileWithoutTheNewFieldsStillLoadsAndKeepsItsOtherChoices()
    {
        File.WriteAllText(SettingsPath, """
            {"asrRealtimeChoice":"remote:soniox","sonioxAsrLanguage":"en","asrModel":"whisper-small"}
            """);
        var loaded = AppSettings.Load();
        // The new service reads as unset; the older choices are untouched.
        Assert.Equal("", loaded.QwenAlignerAsrBaseUrl);
        Assert.Equal(QwenAlignerRecognizer.DefaultModel, loaded.QwenAlignerAsrModel);
        Assert.Equal("auto", loaded.QwenAlignerAsrLanguage);
        Assert.Equal("remote:soniox", loaded.AsrRealtimeChoice);
        Assert.Equal("en", loaded.SonioxAsrLanguage);
        Assert.Equal("whisper-small", loaded.AsrModel);
        // Nothing switched on the user's behalf: no Soniox, no older self-hosted service.
        Assert.NotEqual(AsrBackends.QwenAligner, AsrBackends.Normalize(loaded.AsrBackend));
    }

    [Fact]
    public void ABackendIdItDoesNotKnowStaysLocal()
    {
        Assert.Equal(AsrBackends.Local, AsrBackends.Normalize("something-else"));
        Assert.Equal(AsrBackends.Local, AsrBackends.Normalize(null));
        Assert.Equal(AsrBackends.QwenAligner, AsrBackends.Normalize(AsrBackends.QwenAligner));
        Assert.Contains(AsrBackends.QwenAligner, AsrBackends.Remote);
    }

    [Fact]
    public void TheLanguageIsOfferedAsACodeAndCheckedAgainstWhatTheServiceTakes()
    {
        // The settings field keeps the app's own code; only the request turns it into a name.
        foreach (var code in new[] { "zh", "zh-CN", "yue", "en", "ja", "ko", "fr", "es", "de", "ru", "it", "pt" })
            Assert.True(QwenAlignerRecognizer.PromptName(code) != null, code);
        // "auto" and an empty field are not hints at all; an unsupported language is refused.
        foreach (var code in new[] { "auto", "" })
            Assert.Null(QwenAlignerRecognizer.PromptName(code));
        foreach (var code in new[] { "ar", "th", "vi", "he", "xx" })
            Assert.Null(QwenAlignerRecognizer.PromptName(code));
        // Either way the request still names Chinese, which is the model's own default.
        Assert.Equal("Chinese", new QwenAlignerRecognizer("http://127.0.0.1:1", "", "m", "auto").SentLanguage);
        Assert.Equal("Chinese", new QwenAlignerRecognizer("http://127.0.0.1:1", "", "m", "").SentLanguage);
    }

    public void Dispose()
    {
        Paths.Roaming = oldRoaming;
        Paths.Local = oldLocal;
        if (Directory.Exists(fixture)) Directory.Delete(fixture, recursive: true);
    }
}
