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
    public void WhisperModelsIncludeSharedModelsAndChinaMirrors()
    {
        foreach (var (model, prefix, files) in new[]
        {
            (AsrModel.WhisperBase, "whisper-base/", ModelStore.WhisperBaseFiles),
            (AsrModel.WhisperSmall, "whisper-small/", ModelStore.WhisperSmallFiles),
        })
        {
            var all = ModelStore.FilesFor(model);
            Assert.Equal(3, files.Length);
            Assert.All(files, f => Assert.StartsWith(prefix, f.RelativePath));
            Assert.Contains(all, f => f.RelativePath == "silero_vad.onnx");
            Assert.DoesNotContain(all, f => f.RelativePath.StartsWith("sense-voice/"));
            foreach (var file in files)
            {
                Assert.Equal(64, file.Sha256.Length);
                var cnFirst = ModelStore.OrderUrls(file.Urls, preferChinaMirror: true);
                Assert.True(ModelStore.IsChinaMirrorUrl(cnFirst[0]));
            }
        }
    }

    [Theory]
    [InlineData(AsrModel.Qwen3Asr06B, "qwen3-asr-0.6b", 987_015_347)]
    [InlineData(AsrModel.Qwen3Asr17B, "qwen3-asr-1.7b", 2_404_222_421L)]
    public void QwenModelsResolveToSeparatePinnedBundles(AsrModel model, string id, long bytes)
    {
        Assert.Equal(model, AsrModels.Parse(id));
        Assert.Equal(id, AsrModels.IdOf(model));
        Assert.Equal(bytes, AsrModels.InfoOf(model).EngineBytes);
        var files = ModelStore.AsrFilesOf(model);
        Assert.Equal(bytes, files.Sum(f => f.Size));
        Assert.Equal(new[] { "conv_frontend.onnx", "encoder.int8.onnx", "decoder.int8.onnx",
            "tokenizer/merges.txt", "tokenizer/tokenizer_config.json", "tokenizer/vocab.json" },
            files.Select(f => { Assert.StartsWith(id + "/", f.RelativePath); return f.RelativePath[(id.Length + 1)..]; }));
        Assert.All(files, f =>
        {
            Assert.Matches("^[0-9a-f]{64}$", f.Sha256);
            Assert.True(f.Matches(f.Size, f.Sha256));
            Assert.False(f.Matches(f.Size + 1, f.Sha256));
            Assert.Equal(new Uri(f.Urls[0]).AbsolutePath, new Uri(f.Urls[1]).AbsolutePath);
            Assert.True(ModelStore.IsChinaMirrorUrl(ModelStore.OrderUrls(f.Urls, true)[0]));
        });
        Assert.Equal(files.Count + 2, ModelStore.FilesFor(model).Count);
    }

    [Fact]
    public void RetiredQwen17BStaysInTheSharedCatalogWithItsPinnedFilesAndId()
    {
        Assert.Contains(AsrModels.All, m => m.Model == AsrModel.Qwen3Asr17B);
        Assert.Equal(AsrModel.Qwen3Asr17B, AsrModels.Parse("qwen3-asr-1.7b"));
        Assert.Equal("qwen3-asr-1.7b", AsrModels.IdOf(AsrModel.Qwen3Asr17B));
        Assert.Equal("Qwen3-ASR 1.7B", AsrModels.InfoOf(AsrModel.Qwen3Asr17B).NameKey);
        Assert.Equal(6, ModelStore.AsrFilesOf(AsrModel.Qwen3Asr17B).Count);
        Assert.Equal(AsrModel.Qwen3Asr17B, AppSettings.AsrChoiceLocalModel("local:qwen3-asr-1.7b"));
        Assert.False(AsrModelPolicy.IsOffered(AsrModel.Qwen3Asr17B));
        Assert.True(AsrModelPolicy.IsOffered(AsrModel.Qwen3Asr06B));
    }

#if WINDOWS
    [Fact]
    public async Task WindowsRefusesToDownloadRetiredQwen17BBeforeAnyRequest()
    {
        var how = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ModelStore(Path.Combine(Path.GetTempPath(), "huiyi-never-used-" + Guid.NewGuid().ToString("N")))
                .Download(AsrModel.Qwen3Asr17B, null, CancellationToken.None));
        Assert.Contains("Qwen3-ASR 1.7B", how.Message);
    }
#endif

    [Fact]
    public void RetiredLocal17BHintRecommends06BWhileRemoteModelsAreUntouched()
    {
        var local17 = AppSettings.LocalAsrChoice(AsrModel.Qwen3Asr17B);
        Assert.Equal(RetiredModelHint.UseInstalled06B, AsrModelPolicy.HintFor(local17, AsrScene.Realtime, true, true));
        Assert.Equal(RetiredModelHint.Download06B, AsrModelPolicy.HintFor(local17, AsrScene.Realtime, true, false));
        Assert.Equal(RetiredModelHint.UseInstalled06B, AsrModelPolicy.HintFor(local17, AsrScene.Transcribe, false, true));
        Assert.Equal(RetiredModelHint.Download06B, AsrModelPolicy.HintFor(local17, AsrScene.Transcribe, false, false));
        Assert.Equal(RetiredModelHint.None, AsrModelPolicy.HintFor(local17, AsrScene.Transcribe, true, false));
        Assert.Equal(RetiredModelHint.None, AsrModelPolicy.HintFor(local17, AsrScene.Transcribe, true, true));

        // A company service running a model named Qwen3-ASR-1.7B is remote and never filtered.
        const string company = "remote:openai-compatible:custom";
        const string aligner = "remote:qwen-aligner";
        Assert.False(AsrModelPolicy.IsRetiredLocalChoice(company));
        Assert.False(AsrModelPolicy.IsRetiredLocalChoice(aligner));
        Assert.Equal(RetiredModelHint.None, AsrModelPolicy.HintFor(company, AsrScene.Realtime, false, false));
        var candidates = AsrModelPolicy.CandidateChoices(AsrScene.Realtime, _ => false, includeLegacy: true).ToArray();
        Assert.Contains(company, candidates);
        Assert.Contains(aligner, candidates);
        Assert.DoesNotContain(local17, candidates);
        Assert.DoesNotContain(candidates, c => AsrModelPolicy.IsRetiredLocalChoice(c));

        // The hint recommends the 0.6B (installed or to download) and disappears for a usable file scene.
        var missing = AsrModelPolicy.HintMessage(local17, AsrScene.Transcribe, installed17B: false, installed06B: true);
        Assert.NotNull(missing);
        Assert.Contains("Qwen3-ASR 0.6B", missing);
        Assert.Contains("Qwen3-ASR 0.6B", AsrModelPolicy.HintMessage(local17, AsrScene.Transcribe, installed17B: false, installed06B: false)!);
        Assert.Contains("Qwen3-ASR 0.6B", AsrModelPolicy.HintMessage(local17, AsrScene.Realtime, installed17B: true, installed06B: false)!);
        Assert.Null(AsrModelPolicy.HintMessage(local17, AsrScene.Transcribe, installed17B: true, installed06B: false));
        Assert.Null(AsrModelPolicy.HintMessage(company, AsrScene.Transcribe, false, false));
    }

    [Fact]
    public void Local17BIsSelectableOnlyForFilesAndOnlyWhenInstalled()
    {
        static bool AllReady(AsrModel _) => true;
        static bool NoneReady(AsrModel _) => false;
        Assert.False(AsrModelPolicy.IsLocalReady(AsrModel.Qwen3Asr17B, AsrScene.Realtime, AllReady, AllReady));
        Assert.True(AsrModelPolicy.IsLocalReady(AsrModel.Qwen3Asr17B, AsrScene.Transcribe, NoneReady, AllReady));
        Assert.False(AsrModelPolicy.IsLocalReady(AsrModel.Qwen3Asr17B, AsrScene.Transcribe, AllReady, NoneReady));
        Assert.True(AsrModelPolicy.IsLocalReady(AsrModel.Qwen3Asr06B, AsrScene.Realtime, AllReady, NoneReady));
        Assert.True(AsrModelPolicy.IsLocalReady(AsrModel.Qwen3Asr06B, AsrScene.Transcribe, AllReady, NoneReady));
        Assert.DoesNotContain(AsrModel.Qwen3Asr17B, AsrModelPolicy.LocalChoices(AsrScene.Realtime, AllReady));
        Assert.Contains(AsrModel.Qwen3Asr17B, AsrModelPolicy.LocalChoices(AsrScene.Transcribe, AllReady));
        Assert.Contains("local:qwen3-asr-1.7b", AsrModelPolicy.CandidateChoices(AsrScene.Transcribe, AllReady, includeLegacy: true));
        Assert.DoesNotContain(AsrModel.Qwen3Asr17B, AsrModelPolicy.LocalChoices(AsrScene.Transcribe, NoneReady));
    }

    [Fact]
    public void FallbackChoicesExcludeRetired17BEvenWhenPreferredAndAdmitInstalled06B()
    {
        bool Ready(AsrModel m) => m is AsrModel.Qwen3Asr06B or AsrModel.Qwen3Asr17B;
        Assert.Equal(AsrModel.Qwen3Asr06B, AsrModelPolicy.FindFallback(AsrModel.Qwen3Asr17B, Ready));
        Assert.Equal(AsrModel.Qwen3Asr06B, AsrModelPolicy.FindFallback(AsrModel.Qwen3Asr06B, Ready));
        Assert.Null(AsrModelPolicy.FindFallback(AsrModel.Qwen3Asr17B, m => m == AsrModel.Qwen3Asr17B));
        Assert.Equal(AsrModel.Qwen3Asr06B, AsrModelPolicy.FindFallback(AsrModel.WhisperSmall, Ready));
    }

    [Fact]
    public void DeleteAsrRemovesOnlyTargetEngineFilesAndKeepsSharedModels()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "huiyi-model-del-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ModelStore(tmp);
            Directory.CreateDirectory(Path.GetDirectoryName(store.WhisperBaseEncoder)!);
            Directory.CreateDirectory(Path.GetDirectoryName(store.Vad)!);
            File.WriteAllText(store.WhisperBaseEncoder, "enc");
            File.WriteAllText(store.WhisperBaseEncoder + ".ok", "hash");
            File.WriteAllText(store.Vad, "vad");
            File.WriteAllText(store.Vad + ".ok", "hash");

            store.DeleteAsr(AsrModel.WhisperBase);

            Assert.False(File.Exists(store.WhisperBaseEncoder));
            Assert.False(File.Exists(store.WhisperBaseEncoder + ".ok"));
            Assert.True(File.Exists(store.Vad));
            Assert.True(File.Exists(store.Vad + ".ok"));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Theory]
    [InlineData(null, "Привет, как дела?", true, "ru")]
    [InlineData("de", "Alles hat ein Ende.", true, "de")]
    [InlineData("en", "Hello everyone", true, "en")]
    [InlineData(null, "مرحبا بالعالم", true, "ar")]
    [InlineData(null, "สวัสดีครับ", true, "th")]
    [InlineData(null, "Bonjour, ça va très bien!", true, "auto")]
    [InlineData(null, "Alles hat ein Ende, nur die Wurst hat zwei.", true, "auto")]
    [InlineData(null, "Hello everyone", false, "en")]
    public void MultilingualLanguageDetectionHandlesSmallLanguages(string? tag, string text, bool multilingual, string expected) =>
        Assert.Equal(expected, Languages.FromRecognizer(tag, text, multilingual));

    [Theory]
    [InlineData("auto", "")]
    [InlineData("zh-CN", "zh")]
    [InlineData("zh-TW", "zh")]
    [InlineData("ru", "ru")]
    [InlineData("de", "de")]
    public void WhisperLanguageCodeNormalizesRegionalTags(string input, string expected) =>
        Assert.Equal(expected, Recognizer.WhisperLanguageCode(input));

    [Fact]
    public void LooksTranslatedChecksRussianScript()
    {
        Assert.True(TranslationService.LooksTranslated("Hello world", "Привет мир", "ru"));
        Assert.False(TranslationService.LooksTranslated("Hello world", "Hello there", "ru"));
    }
}
