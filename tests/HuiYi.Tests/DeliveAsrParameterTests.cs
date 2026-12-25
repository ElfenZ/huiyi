using System.Text.Json;
using HuiYi.Speech;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class DeliveAsrParameterTests
{
    [Fact]
    public async Task ImportKeepsExistingFieldsAndNeverPersistsOrLogsDeliveSecrets()
    {
        var scratch = Directory.CreateTempSubdirectory("delive-asr-").FullName;
        var oldLocal = Paths.Local;
        var oldRoaming = Paths.Roaming;
        try
        {
            Paths.Local = Paths.Roaming = scratch;
            var backup = Path.Combine(scratch, "delive.json");
            await File.WriteAllTextAsync(backup, """
                {"sessions":[],"settings":{"apiKey":"DO_NOT_COPY_TOP","currentVendor":"deepgram","providerConfigs":{
                "soniox":{"model":"stt-async-v5","languageHints":["zh","en"],"apiKey":"DO_NOT_COPY_SONIOX"},
                "volc":{"appKey":"DO_NOT_COPY_APP","accessKey":"DO_NOT_COPY_ACCESS","languageHints":["ja-JP"]},
                "elevenlabs":{"model":"scribe_v2_realtime"},"mistral":{"model":"voxtral-mini-latest","languageHints":["fr"]},
                "deepgram":{"model":"nova-3","languageHints":["multi"]},"gladia":{"apiKey":"DO_NOT_COPY_OTHER"},
                "groq":{"model":"whisper-large-v3","languageHints":["en"]},
                "local_openai":{"baseUrl":"http://127.0.0.1:11434","model":"whisper"}}}}
                """);
            var entries = await DeliveImport.ReadAsrParameters(backup);
            Assert.DoesNotContain("DO_NOT_COPY", JsonSerializer.Serialize(entries, Json.Options));
            var combined = await DeliveImport.Run(backup, scratch, null, null);
            Assert.Equal(entries, combined.AsrParameters);
            var settings = new AppSettings
            {
                AsrRealtimeChoice = "local:sensevoice", AsrTranscribeChoice = "local:whisper-base",
                MistralAsrLanguage = "ja", WindowsOpenAiPreset = RemoteAsrPresets.SiliconFlow,
                WindowsOpenAiSlots = new() { [RemoteAsrPresets.Groq] = new("https://api.groq.com/openai/v1", "whisper-large-v3-turbo", "auto") }
            };
            var next = settings.CopyForAsrEdit();
            var result = DeliveImport.MergeAsrParameters(next, entries);
            Assert.True(result.Changed);
            Assert.Equal(new[] { "groq", "mistral" }, result.Conflicts);
            Assert.Equal(new[] { "gladia" }, result.Unsupported);
            Assert.Equal("zh,en", next.SonioxAsrLanguage);
            Assert.Equal(SonioxRecognizer.DefaultModel, next.SonioxAsrModel);
            Assert.Equal("scribe_v2", next.ElevenLabsAsrModel);
            Assert.Equal("ja", next.VolcAsrLanguage);
            Assert.Equal("nova-3", next.DeepgramAsrModel);
            Assert.Equal("multi", next.DeepgramAsrLanguage);
            Assert.Equal("voxtral-mini-latest", next.MistralAsrModel);
            Assert.Equal("ja", next.MistralAsrLanguage);
            Assert.Equal("whisper-large-v3-turbo", next.WindowsOpenAiSlots![RemoteAsrPresets.Groq].Model);
            Assert.Equal("http://127.0.0.1:11434/v1", next.WindowsOpenAiSlots[RemoteAsrPresets.Custom].Address);
            Assert.Equal("whisper", next.WindowsOpenAiSlots[RemoteAsrPresets.Custom].Model);
            Assert.Null(next.WindowsOpenAiSlots[RemoteAsrPresets.Custom].Credential);
            Assert.Null(next.WindowsAsrCredentials);
            Assert.Equal(settings.RealtimeAsrChoice(), next.RealtimeAsrChoice());
            Assert.Equal(settings.TranscribeAsrChoice(), next.TranscribeAsrChoice());
            Assert.Equal(settings.SelectedOpenAiPreset(), next.SelectedOpenAiPreset());
            Assert.Single(settings.WindowsOpenAiSlots!);
            Assert.False(DeliveImport.MergeAsrParameters(next, entries).Changed);
            Assert.True(next.TrySave());
            Assert.DoesNotContain("DO_NOT_COPY", await File.ReadAllTextAsync(Path.Combine(scratch, "settings.json")));
            var log = Path.Combine(scratch, "debug.log");
            if (File.Exists(log)) Assert.DoesNotContain("DO_NOT_COPY", await File.ReadAllTextAsync(log));
            Assert.False(Directory.Exists(Path.Combine(scratch, "keys")));
        }
        finally
        {
            Paths.Local = oldLocal;
            Paths.Roaming = oldRoaming;
            Directory.Delete(scratch, recursive: true);
        }
    }
}
