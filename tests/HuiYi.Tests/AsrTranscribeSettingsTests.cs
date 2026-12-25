using System.Text.Json;
using HuiYi.Speech;

namespace HuiYi.Tests;

[Collection("AI key store")]
public class AsrTranscribeSettingsTests : IDisposable
{
    private readonly string oldRoaming = Paths.Roaming, oldLocal = Paths.Local;
    private readonly string fixture = Directory.CreateTempSubdirectory("huiyi-asr-settings-").FullName;
    private string FilePath => Path.Combine(fixture, "settings.json");

    public AsrTranscribeSettingsTests() => Paths.Local = Paths.Roaming = fixture;

    [Fact]
    public void ExistingProviderParametersSurviveMigrationWithoutPopulatingUnrelatedServices()
    {
        File.WriteAllText(FilePath, """
            {"sonioxAsrLanguage":"en","windowsAsrTimeoutSeconds":15,
             "openAiAsrBaseUrl":"http://localhost:18081/v1","openAiAsrModel":"Qwen3-ASR-1.7B"}
            """);
        var settings = AppSettings.Load();
        Assert.True(settings.HasWindowsAsrParameters(AsrBackends.Soniox));
        Assert.True(settings.HasWindowsAsrParameters(AsrBackends.OpenAi, RemoteAsrPresets.Custom));
        Assert.False(settings.HasWindowsAsrParameters(AsrBackends.ElevenLabs));
        Assert.False(settings.HasWindowsAsrParameters(AsrBackends.OpenAi, RemoteAsrPresets.Groq));
        Assert.Equal("Qwen3-ASR-1.7B", AppSettings.Load().WindowsOpenAiSlots![RemoteAsrPresets.Custom].Model);
    }

    [Theory]
    [InlineData(true, "remote:soniox", null, null, 0, true)]
    [InlineData(false, "remote:openai-compatible:bailian", null, null, 10, false)]
    [InlineData(false, "remote:openai-compatible:bailian", 45, null, 45, true)]
    [InlineData(false, "remote:openai-compatible:bailian", 45, 0, 0, true)]
    public void UpstreamCloudLiveSettingsDoNotEnableCloudFileUploads(bool soniox, string live,
        int? windowsTimeout, int? providerTimeout, int expectedTimeout, bool expectedFallback)
    {
        var saved = new AppSettings
        {
            AsrModel = "whisper-small", UseSonioxAsr = soniox, UseRemoteAsr = !soniox,
            RemoteAsr = new()
            {
                Provider = RemoteAsrPresets.Bailian, Protocol = RemoteAsrProtocols.Bailian,
                BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1", Model = "qwen3-asr-flash",
                TimeoutSeconds = 10, FallbackToLocal = false,
            },
            WindowsAsrTimeoutSeconds = windowsTimeout ?? 0,
            WindowsAsrTimeouts = providerTimeout == null ? null : new() { [AsrBackends.OpenAi] = providerTimeout.Value },
        };
        var root = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(saved, Json.Options))!.AsObject();
        root.Remove("asrBackend");
        if (windowsTimeout == null)
        {
            root.Remove("windowsAsrTimeoutSeconds");
            root.Remove("windowsAsrFallback");
        }
        File.WriteAllText(FilePath, root.ToJsonString());
        var settings = AppSettings.Load();
        Assert.Equal(live, settings.RealtimeAsrChoice());
        Assert.Equal("local:whisper-small", settings.TranscribeAsrChoice());
        if (!soniox)
        {
            var slot = settings.WindowsOpenAiSlots![RemoteAsrPresets.Bailian];
            Assert.Equal(RemoteAsrSettings.KeyId, slot.Credential!.KeyId);
            Assert.Equal("https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions", slot.Credential.Destination);
        }
        var backend = soniox ? AsrBackends.Soniox : AsrBackends.OpenAi;
        Assert.Equal(expectedTimeout, settings.AsrTimeout(backend));
        Assert.Equal(windowsTimeout ?? 0, settings.AsrTimeout(AsrBackends.Deepgram));
        Assert.Equal(expectedFallback, settings.WindowsAsrFallback);
        var reloaded = AppSettings.Load();
        Assert.Equal(expectedTimeout, reloaded.AsrTimeout(backend));
        Assert.Equal(expectedFallback, reloaded.WindowsAsrFallback);
        Assert.Equal("local:whisper-small", reloaded.TranscribeAsrChoice());
    }

    [Fact]
    public void IncompleteLegacyOpenAiParametersRemainEditableAfterMigration()
    {
        File.WriteAllText(FilePath, """{"openAiAsrModel":"previous-model"}""");
        var settings = AppSettings.Load();
        Assert.True(settings.HasWindowsAsrParameters(AsrBackends.OpenAi, RemoteAsrPresets.Custom));
        var slot = settings.WindowsOpenAiSlots![RemoteAsrPresets.Custom];
        Assert.Equal("previous-model", slot.Model);
        Assert.Null(slot.Credential);
    }

    [Theory]
    [InlineData("local", "follow", "local:whisper-small", "local:whisper-small")]
    [InlineData("local", "sensevoice", "local:whisper-small", "local:sensevoice")]
    [InlineData("soniox", "follow", "remote:soniox", "remote:soniox")]
    [InlineData("soniox", "sensevoice", "remote:soniox", "local:sensevoice")]
    [InlineData("soniox", null, "remote:soniox", "remote:soniox")]
    [InlineData("unknown", "unknown", "local:whisper-small", "local:whisper-small")]
    [InlineData(null, null, "local:whisper-small", "local:whisper-small")]
    public void MigratesLegacyChoicesOnce(string? backend, string? transcribe, string realtime, string transcription)
    {
        WriteOld(backend, transcribe);
        var first = AppSettings.Load();
        Assert.Equal(realtime, first.AsrRealtimeChoice);
        Assert.Equal(transcription, first.AsrTranscribeChoice);
        Assert.Equal("whisper-small", first.AsrModel);
        Assert.Equal("ja", first.AsrLanguage);
        var bytes = File.ReadAllText(FilePath);
        Assert.Equal(transcription, AppSettings.Load().AsrTranscribeChoice);
        Assert.Equal(bytes, File.ReadAllText(FilePath));
    }

    [Fact]
    public void PreservesExistingChoiceAndMigratesOnlyMissingOne()
    {
        File.WriteAllText(FilePath, """{"asrRealtimeChoice":"remote:volc","asrBackend":"local","asrModel":"whisper-small"}""");
        var first = AppSettings.Load();
        Assert.Equal("remote:volc", first.AsrRealtimeChoice);
        Assert.Equal("remote:volc", first.AsrTranscribeChoice);
        Assert.Equal("volc", first.AsrBackend);
        File.WriteAllText(FilePath, """{"asrTranscribeChoice":"local:sensevoice","asrBackend":"soniox"}""");
        var second = AppSettings.Load();
        Assert.Equal("remote:soniox", second.AsrRealtimeChoice);
        Assert.Equal("local:sensevoice", second.AsrTranscribeChoice);
    }

    [Fact]
    public void FailedWritebackReturnsMigratedValuesAndRetriesOnNextRead()
    {
        WriteOld("soniox", "follow");
        using (File.Open(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal("remote:soniox", AppSettings.Load().AsrTranscribeChoice);
            Assert.DoesNotContain("asrTranscribeChoice", File.ReadAllText(FilePath));
        }
        Assert.Equal("remote:soniox", AppSettings.Load().AsrTranscribeChoice);
        Assert.Contains("asrTranscribeChoice", File.ReadAllText(FilePath));
    }

    [Fact]
    public void LegacyOpenAiSlotAndTimeoutDoNotChangeAndroidOrCliBehavior()
    {
        File.WriteAllText(FilePath, """
            {"asrBackend":"openai-compatible","asrModel":"whisper-small","useRemoteAsr":true,
             "remoteAsr":{"provider":"deepseek","model":"android-model"},
             "openAiAsrBaseUrl":"https://api.groq.com/openai/v1","openAiAsrModel":"groq-model",
             "windowsAsrCredentials":{"openai-compatible":{"keyId":"synthetic-id","destination":"https://api.groq.com/openai/v1/audio/transcriptions"}},
             "windowsAsrTimeoutSeconds":33}
            """);
        var settings = AppSettings.Load();
        Assert.Equal(RemoteAsrPresets.Groq, settings.SelectedOpenAiPreset());
        var slot = Assert.Single(settings.WindowsOpenAiSlots!).Value;
        Assert.Equal("groq-model", slot.Model);
        Assert.Equal("synthetic-id", slot.Credential!.KeyId);
        Assert.All(AsrBackends.Remote, id => Assert.Equal(33, settings.AsrTimeout(id)));
        Assert.True(settings.UseRemoteAsr);
        Assert.Equal("android-model", settings.RemoteAsr.Model);
        Assert.Equal("whisper-small", settings.AsrModel);
        Assert.Equal(AsrModel.WhisperSmall, settings.LocalTranscribeModel());
        settings.AsrTranscribeChoice = "local:sensevoice";
        Assert.Equal(AsrModel.SenseVoice, settings.LocalTranscribeModel());
    }

    [Theory]
    [InlineData("remote:soniox", null, AsrModel.WhisperSmall)]
    [InlineData("remote:soniox", AsrModel.WhisperBase, AsrModel.WhisperBase)]
    [InlineData("local:sensevoice", AsrModel.WhisperBase, AsrModel.SenseVoice)]
    public void AutomaticRedoAlwaysResolvesALocalModel(string choice, AsrModel? currentLocal, AsrModel expected)
    {
        var settings = new AppSettings { AsrTranscribeChoice = choice, AsrModel = "whisper-small" };
        Assert.Equal(expected, settings.LocalRedoModel(currentLocal));
    }

    [Fact]
    public void ReadOnlyMigrationPinsPresetWithoutChangingFile()
    {
        const string old = """{"asrRealtimeChoice":"remote:openai-compatible","asrTranscribeChoice":"unknown","openAiAsrBaseUrl":"https://api.groq.com/openai/v1"}""";
        File.WriteAllText(FilePath, old);
        var cli = AppSettings.Load(writeMigration: false);
        Assert.Equal("remote:openai-compatible:groq", cli.RealtimeAsrChoice());
        Assert.Equal("local:sensevoice", cli.TranscribeAsrChoice());
        Assert.Equal(old, File.ReadAllText(FilePath));
        var desktop = AppSettings.Load();
        desktop.WindowsOpenAiPreset = RemoteAsrPresets.Custom;
        Assert.Equal("remote:openai-compatible:groq", desktop.RealtimeAsrChoice());
        Assert.Equal("unknown", desktop.AsrTranscribeChoice);
    }

    [Fact]
    public void DeliveCannotMoveAnUnboundLegacyDashScopeDestination()
    {
        var settings = new AppSettings { DashScopeAsrWorkspace = "ws-fixture" };
        var result = DeliveImport.MergeAsrParameters(settings, [new(AsrBackends.DashScope, null, null, "ws-fixture", DashScopeSpeechRecognizer.Singapore)]);
        Assert.Contains(AsrBackends.DashScope, result.Conflicts);
        Assert.Equal(DashScopeSpeechRecognizer.Beijing, settings.DashScopeAsrRegion);
        Assert.Equal(new AppSettings.AsrCredentialBinding(DashScopeSpeechRecognizer.KeyId,
            DashScopeSpeechRecognizer.WorkspaceEndpoint("ws-fixture", DashScopeSpeechRecognizer.Beijing)!.AbsoluteUri),
            settings.WindowsAsrCredentials![AsrBackends.DashScope]);
    }

    [Fact]
    public void ImportedWorkspaceDoesNotBindLegacyKeyOnRestart()
    {
        var settings = new AppSettings();
        DeliveImport.MergeAsrParameters(settings, [new(AsrBackends.DashScope, null, null, "ws-new", DashScopeSpeechRecognizer.Singapore)]);
        Assert.True(settings.TrySave());
        var loaded = AppSettings.Load();
        Assert.Equal("ws-new", loaded.DashScopeAsrWorkspace);
        Assert.Equal("", loaded.WindowsAsrCredentials![AsrBackends.DashScope].Destination);
    }

    [Fact]
    public void LegacyDanglingTranscribeModelDoesNotOverrideAnExistingSceneChoice()
    {
        // The real user configuration: transcription is explicitly SenseVoice while the old
        // single-scene field still names the removed local 1.7B. Reading it must ignore the
        // dangling field, keep the scene choice, and never touch cloud settings.
        File.WriteAllText(FilePath, """
            {"asrModel":"sensevoice","asrTranscribeChoice":"local:sensevoice","asrTranscribeModel":"qwen3-asr-1.7b"}
            """);
        var settings = AppSettings.Load();
        Assert.Equal("local:sensevoice", settings.TranscribeAsrChoice());
        Assert.Equal(AsrModel.SenseVoice, settings.LocalTranscribeModel());
        Assert.Equal("sensevoice", settings.AsrModel);
        Assert.Equal("local:sensevoice", settings.RealtimeAsrChoice());
        Assert.Equal(AsrBackends.Local, AsrBackends.Normalize(settings.AsrBackend));
        Assert.False(AsrModelPolicy.IsRetiredLocalChoice(settings.TranscribeAsrChoice()));
    }

    [Fact]
    public void OldLocal17BTranscribeModelStillParsesAndIsReportedAsUnavailableWithoutChangingCloudChoices()
    {
        File.WriteAllText(FilePath, """
            {"asrModel":"sensevoice","asrTranscribeModel":"qwen3-asr-1.7b"}
            """);
        var settings = AppSettings.Load();
        Assert.Equal(AsrModel.Qwen3Asr17B, settings.ExplicitTranscribeModel());
        Assert.Equal("local:qwen3-asr-1.7b", settings.TranscribeAsrChoice());
        Assert.Equal(AsrModel.Qwen3Asr17B, settings.LocalTranscribeModel());
        Assert.Equal("local:sensevoice", settings.RealtimeAsrChoice());
        Assert.Equal(RetiredModelHint.Download06B,
            AsrModelPolicy.HintFor(settings.TranscribeAsrChoice(), AsrScene.Transcribe, installed17B: false, installed06B: false));
        Assert.Equal(RetiredModelHint.UseInstalled06B,
            AsrModelPolicy.HintFor(settings.TranscribeAsrChoice(), AsrScene.Transcribe, installed17B: false, installed06B: true));
        // Migration pins the old transcription model as the explicit choice; it does not switch to cloud.
        var migrated = File.ReadAllText(FilePath);
        Assert.Contains("\"asrTranscribeChoice\":\"local:qwen3-asr-1.7b\"", migrated);
        Assert.DoesNotContain("remote:", migrated);
    }

    [Fact]
    public void OldLocal17BBaselineIsParsedButUnavailableForRealtime()
    {
        File.WriteAllText(FilePath, """{"asrModel":"qwen3-asr-1.7b"}""");
        var settings = AppSettings.Load();
        Assert.Equal(AsrModel.Qwen3Asr17B, AsrModels.Parse(settings.AsrModel));
        Assert.Equal("local:qwen3-asr-1.7b", settings.RealtimeAsrChoice());
        Assert.Equal(RetiredModelHint.Download06B,
            AsrModelPolicy.HintFor(settings.RealtimeAsrChoice(), AsrScene.Realtime, installed17B: false, installed06B: false));
        Assert.False(AsrModelPolicy.IsLocalReady(AsrModel.Qwen3Asr17B, AsrScene.Realtime, _ => true, _ => true));
    }

    [Fact]
    public void CompanyRemoteModelsNamed17BAreNeverFilteredAsTheRetiredLocalModel()
    {
        // A company service configured with a model named Qwen3-ASR-1.7B is remote and never filtered.
        var settings = new AppSettings { AsrRealtimeChoice = "remote:openai-compatible:custom", AsrTranscribeChoice = "remote:qwen-aligner",
            OpenAiAsrModel = "Qwen3-ASR-1.7B", QwenAlignerAsrModel = "Qwen3-ASR-1.7B" };
        Assert.Equal("remote:openai-compatible:custom", settings.RealtimeAsrChoice());
        Assert.Equal("remote:qwen-aligner", settings.TranscribeAsrChoice());
        Assert.False(AsrModelPolicy.IsRetiredLocalChoice(settings.RealtimeAsrChoice()));
        Assert.False(AsrModelPolicy.IsRetiredLocalChoice(settings.TranscribeAsrChoice()));
        Assert.Contains("remote:openai-compatible:custom", AsrModelPolicy.CandidateChoices(AsrScene.Realtime, _ => false, includeLegacy: true));
        Assert.Contains("remote:qwen-aligner", AsrModelPolicy.CandidateChoices(AsrScene.Transcribe, _ => false, includeLegacy: true));
    }

    private void WriteOld(string? backend, string? transcribe)
    {
        var values = new Dictionary<string, string> { ["asrModel"] = "whisper-small", ["asrLanguage"] = "ja" };
        if (backend != null) values["asrBackend"] = backend;
        if (transcribe != null) values["asrTranscribeModel"] = transcribe;
        File.WriteAllText(FilePath, JsonSerializer.Serialize(values));
    }

    public void Dispose()
    {
        Paths.Roaming = oldRoaming;
        Paths.Local = oldLocal;
        Directory.Delete(fixture, recursive: true);
    }
}
