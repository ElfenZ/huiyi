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

    [Theory]
    [InlineData("{\"trayClickStarts\":true}", TrayClickAction.QuickStart)]
    [InlineData("{\"trayClickStarts\":false}", TrayClickAction.RealtimePanel)]
    [InlineData("{\"trayClickStarts\":true,\"trayAction\":\"MeetingRecords\"}", TrayClickAction.MeetingRecords)]
    [InlineData("{\"trayAction\":\"MeetingRecords\",\"trayClickStarts\":true}", TrayClickAction.MeetingRecords)]
    public void TrayActionMigratesOldValuesAndRetainsTheExplicitChoice(string json, TrayClickAction expected)
    {
        File.WriteAllText(FilePath, json);
        var loaded = AppSettings.Load();
        Assert.Equal(expected, loaded.TrayAction);
        Assert.True(loaded.TrySave());
        Assert.Equal(expected, AppSettings.Load().TrayAction);
    }

    [Fact]
    public void OnlySuccessfulPreferenceSaveChangesNewMeetingSnapshotAndTranslationIsIndependent()
    {
        File.WriteAllText(FilePath, """{"includeNewMeetingsInTodoCenter":true,"translationOn":false}""");
        var settings = AppSettings.Load();
        Assert.True(settings.IncludeNewMeetingsInTodoCenter);
        Assert.Null(settings.LastNewMeeting);
        var last = new AppSettings.NewMeetingChoices("fixture-project", "local:whisper-small", false);
        Assert.True(settings.TryRememberNewMeeting(last));
        settings.TranslationOn = true;
        Assert.True(settings.TrySave());
        var reloaded = AppSettings.Load();
        Assert.Equal(last, reloaded.LastNewMeeting);
        Assert.True(reloaded.TranslationOn);
        Assert.False(reloaded.IncludeNewMeetingsInTodoCenter);

        Paths.Roaming = FilePath; // Disallow the atomic write without touching the saved settings.
        try
        {
            Assert.False(reloaded.TryRememberNewMeeting(last with { Project = "failed", IncludeInTodoCenter = true }));
            Assert.Equal(last, reloaded.LastNewMeeting);
            Assert.False(reloaded.IncludeNewMeetingsInTodoCenter);
        }
        finally { Paths.Roaming = fixture; }
        Assert.Equal(last, AppSettings.Load().LastNewMeeting);
    }

    [Fact]
    public void ModesAreIsolatedByConfigurationProtocolDestinationAndModel()
    {
        File.WriteAllText(FilePath, """{"sonioxContinuousStream":true,"sonioxAsrModel":"legacy-model"}""");
        var settings = AppSettings.Load();
        var legacy = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        Assert.Equal(RealtimeAsrMode.ContinuousLocal, settings.GetRealtimeAsrProfile(legacy).Mode);
        settings.SonioxAsrModel = "new-soniox-model";
        Assert.Equal(RealtimeAsrMode.LocalSegmentation, settings.GetRealtimeAsrProfile(legacy).Mode);

        var choice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var anotherSlot = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Groq);
        var first = new RealtimeAsrProfile(RealtimeAsrProtocol.Soniox, "wss://one.example.test/stream", "model-A",
            Mode: RealtimeAsrMode.ContinuousModel);
        var anotherModel = first with { Model = "model-B", Mode = RealtimeAsrMode.ContinuousLocal };
        var anotherAddress = first with { Address = "wss://two.example.test/stream", Mode = RealtimeAsrMode.LocalSegmentation };
        var draft = settings.CopyForAsrEdit();
        Assert.True(draft.SetRealtimeAsrProfile(choice, first));
        Assert.True(draft.SetRealtimeAsrProfile(choice, anotherModel));
        Assert.True(draft.SetRealtimeAsrProfile(choice, anotherAddress));
        Assert.True(draft.SetRealtimeAsrProfile(anotherSlot, first with { Mode = RealtimeAsrMode.ContinuousLocal }));
        Assert.Equal(RealtimeAsrProtocol.FileOrLocal, settings.GetRealtimeAsrProfile(choice).Protocol);
        Assert.True(draft.TrySave());

        var saved = AppSettings.Load();
        Assert.Equal(anotherAddress, saved.GetRealtimeAsrProfile(choice));
        Assert.Equal(first.Mode, saved.GetRealtimeAsrMode(choice, first));
        Assert.Equal(anotherModel.Mode, saved.GetRealtimeAsrMode(choice, anotherModel));
        Assert.Equal(anotherAddress.Mode, saved.GetRealtimeAsrMode(choice, anotherAddress));
        Assert.Equal(RealtimeAsrMode.ContinuousLocal, saved.GetRealtimeAsrMode(anotherSlot, first));
        var openAi = first with { Protocol = RealtimeAsrProtocol.OpenAiRealtime };
        Assert.Equal(new[] { RealtimeAsrMode.ContinuousLocal }, openAi.SupportedModes);
        Assert.False(saved.SetRealtimeAsrProfile(choice, openAi));
        Assert.False(saved.SetRealtimeAsrProfile("local:sensevoice", first));
        Assert.Equal(RealtimeAsrMode.LocalSegmentation, saved.GetRealtimeAsrProfile("local:sensevoice").Mode);
    }

    [Fact]
    public void CredentialBindsToTheExactDestinationAndLegacySonioxReference()
    {
        var settings = new AppSettings();
        var soniox = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        var official = SonioxRecognizer.Endpoint.AbsoluteUri;
        var binding = new AppSettings.AsrCredentialBinding("asr-soniox-" + Guid.NewGuid().ToString("N"), official);
        var otherReference = binding with { KeyId = "asr-soniox-" + Guid.NewGuid().ToString("N") };
        settings.WindowsAsrCredentials = new() { [AsrBackends.Soniox] = binding };
        const string testKey = "synthetic-transcription-credential";
        Assert.True(AIKey.Save(binding.KeyId, testKey));
        Assert.True(AIKey.Save(otherReference.KeyId, testKey));
        var loaded = settings.GetRealtimeAsrProfile(soniox);
        Assert.True(loaded.IsReady());
        Assert.False((loaded with { Address = "wss://other.example.test/transcribe" }).IsReady());
        Assert.False((loaded with { Credential = otherReference }).IsReady());
        Assert.False(settings.SetRealtimeAsrProfile(soniox, loaded with { Credential = otherReference }));
        Assert.False((loaded with { Protocol = RealtimeAsrProtocol.OpenAiRealtime, Mode = RealtimeAsrMode.ContinuousLocal }).IsReady());

        var choice = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        settings.WindowsOpenAiSlots = new() { [RemoteAsrPresets.Custom] = new("https://files.example.test", "file-model", "en", otherReference) };
        var realtime = new RealtimeAsrProfile(RealtimeAsrProtocol.OpenAiRealtime, "wss://stream.example.test/v1/realtime", "unlisted-model",
            Mode: RealtimeAsrMode.ContinuousLocal);
        Assert.False(realtime.IsReady());
        var fresh = realtime.CreateCredentialBinding()!;
        Assert.True(AIKey.Save(fresh.KeyId, testKey));
        Assert.True(settings.SetRealtimeAsrProfile(choice, realtime with { Credential = fresh }));
        Assert.True(settings.TrySave());
        var saved = AppSettings.Load();
        Assert.True(saved.GetRealtimeAsrProfile(choice).IsReady());
        Assert.False((saved.GetRealtimeAsrProfile(choice) with { Address = "wss://stream.example.test/another" }).IsReady());
        Assert.Equal("file-model", saved.WindowsOpenAiSlots![RemoteAsrPresets.Custom].Model);
        Assert.DoesNotContain(testKey, File.ReadAllText(FilePath));
    }

    [Fact]
    public void LegacySonioxAsyncModelKeepsTheWindowsRealtimeDefaultAndItsMigratedMode()
    {
        File.WriteAllText(FilePath, """{"sonioxContinuousStream":true,"sonioxAsrModel":"stt-async-old"}""");
        var choice = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        var profile = AppSettings.Load().GetRealtimeAsrProfile(choice);
        Assert.Equal(SonioxRecognizer.DefaultModel, profile.Model);
        Assert.Equal(RealtimeAsrMode.ContinuousLocal, profile.Mode);
        Assert.Equal(profile, AppSettings.Load().GetRealtimeAsrProfile(choice));
    }

    [Fact]
    public void RemovingRealtimeProfileClearsEveryModeForThatOptionWithoutDeletingSharedKeys()
    {
        var first = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Custom);
        var second = AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, RemoteAsrPresets.Groq);
        var settings = new AppSettings { SonioxContinuousStream = true };
        var config = new RealtimeAsrProfile(RealtimeAsrProtocol.Soniox, "wss://stream.example.test/asr", "one",
            Mode: RealtimeAsrMode.ContinuousModel);
        config = config with { Credential = config.CreateCredentialBinding() };
        Assert.True(settings.SetRealtimeAsrProfile(first, config));
        Assert.True(settings.SetRealtimeAsrProfile(first, config with { Model = "two", Mode = RealtimeAsrMode.ContinuousLocal }));
        Assert.True(settings.SetRealtimeAsrProfile(second, config));
        var copy = settings.CopyForAsrEdit();

        Assert.Null(copy.RemoveRealtimeAsrProfile(first)); // The second live option still holds that key.
        Assert.Equal(RealtimeAsrProtocol.FileOrLocal, copy.GetRealtimeAsrProfile(first).Protocol);
        Assert.Equal(RealtimeAsrMode.LocalSegmentation, copy.GetRealtimeAsrMode(first, config));
        Assert.Equal(RealtimeAsrMode.LocalSegmentation, copy.GetRealtimeAsrMode(first, config with { Model = "two" }));
        Assert.Equal(RealtimeAsrMode.ContinuousModel, copy.GetRealtimeAsrMode(second, config));
        Assert.Equal(RealtimeAsrMode.ContinuousLocal, settings.GetRealtimeAsrProfile(first).Mode);
        Assert.Equal(config.Credential!.KeyId, copy.RemoveRealtimeAsrProfile(second));

        var legacy = AppSettings.RemoteAsrChoice(AsrBackends.Soniox);
        Assert.Null(copy.RemoveRealtimeAsrProfile(legacy)); // Legacy service key belongs to the default provider.
        Assert.True(copy.TrySave());
        Assert.Equal(RealtimeAsrMode.LocalSegmentation, AppSettings.Load().GetRealtimeAsrProfile(legacy).Mode);
    }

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
