using HuiYi.Audio;
using NAudio.Wave;

namespace HuiYi.Tests;

public sealed class DeliveImportTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("huiyi-delive-").FullName;

    [Fact]
    public async Task MappingAndResumptionPreserveLocalEditsAndCompletedAudio()
    {
        var input = WriteBackup("""
            {"sessions":[
              {"id":"alpha","title":"Example","createdAt":1780000000123,"duration":9000,
               "sourceMeta":{"captureMode":"microphone"}, "translatedTranscript":{"targetLanguage":"zh-CN"},
               "speakers":[{"id":"speaker-a","label":"A","displayName":"Alice"}],
               "segments":[{"text":"Original","translatedText":"译文","startMs":2500,"endMs":4600,"speakerId":"speaker-a","language":"en"}],
               "postProcess":{"status":"success","summary":"Summary","actionItems":["Action"],"chapters":[{"title":"Topic","startMs":2000}]}},
              {"id":"bravo","createdAt":1780000000000,"transcript":"Unsegmented","translatedTranscript":{"text":"译文"}},
              {"id":"charlie","createdAt":1780000000000,"transcript":"Only temporary audio"},
              {"id":"../wrong","createdAt":1780000000000},
              {"id":"wrong-date","createdAt":"not a date"},
              {"id":"missing-date"},
              {"id":"ALPHA","createdAt":1780000000000}
            ]}
            """);
        var media = Path.Combine(root, "media");
        AddFile(Path.Combine(media, "alpha", "delive custom.wav"));
        AddFile(Path.Combine(media, "bravo", "source-audio.webm"));
        AddFile(Path.Combine(media, "charlie", "source-audio.tmp"));
        var store = new SessionStore(Path.Combine(root, "store"));
        var encodes = 0;
        TimeSpan Encode(string source, string target, CancellationToken _)
        {
            Assert.Equal(ThreadPriority.BelowNormal, Thread.CurrentThread.Priority);
            encodes++;
            if (Path.GetExtension(source) == ".webm") throw new NotSupportedException();
            Assert.Equal("delive custom.wav", Path.GetFileName(source));
            File.WriteAllBytes(target, new byte[256]);
            return TimeSpan.FromSeconds(9);
        }

        var dry = await DeliveImport.Run(input, media, null, Encode);
        Assert.Equal(7, dry.Total);
        Assert.Equal(3, dry.Valid);
        Assert.Equal(2, dry.WithMedia);
        Assert.Equal(0, encodes);
        Assert.Empty(store.All);

        var mapped = await DeliveImport.Run(input, media, store, null);
        Assert.Equal(3, mapped.Imported);
        Assert.False(store.Get("delive-alpha")!.HasAudio);
        var imported = await DeliveImport.Run(input, media, store, Encode);
        Assert.Equal(3, imported.Existing);
        Assert.Equal(1, imported.Encoded);
        Assert.Contains(imported.Issues, x => x is { SourceId: "bravo", Kind: "audio-NotSupportedException" });
        Assert.Contains(imported.Issues, x => x is { SourceId: "charlie", Kind: "missing-audio" });
        Assert.Equal(4, imported.Issues.Count(x => x.Kind == "invalid-record"));

        store = new SessionStore(Path.Combine(root, "store"));
        var session = store.Get("delive-alpha")!;
        Assert.Equal("Example", session.Title);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1780000000000).UtcDateTime, session.StartedAt);
        Assert.Equal(9, session.Duration.TotalSeconds);
        Assert.True(session.HasAudio);
        var line = Assert.Single(session.Lines);
        Assert.Equal(("Original", "译文", "me", "en", "zh-CN"), (line.Src, line.Dst, line.Speaker, line.SrcLang, line.DstLang));
        Assert.Equal((2.5, 4.6), (line.T, line.End));
        Assert.Equal("Alice", session.VoiceNames![line.Voice!.Value.ToString()]);
        Assert.Equal("Summary", session.Notes!.Summary);
        Assert.Equal("Action", Assert.Single(session.Notes.Todos).Text);
        Assert.Equal(2, Assert.Single(session.Notes.Topics).Start);
        var fallback = Assert.Single(store.Get("delive-bravo")!.Lines);
        Assert.Equal(("Unsegmented", "译文", 0), (fallback.Src, fallback.Dst, fallback.T));
        store.Mutate(session.Id, s => s.Title = "Edited after import");

        var resumed = await DeliveImport.Run(input, media, store, Encode);
        Assert.Equal(1, resumed.ExistingAudio);
        Assert.Equal(3, encodes);
        Assert.Equal("Edited after import", store.Get(session.Id)!.Title);
        Assert.Equal("audio.m4a", Path.GetFileName(AudioArchive.FindAudioFile(store.SessionFolder(session.Id))));
    }

    [Fact]
    public async Task RealWindowsEncoderMakesSeekableM4a()
    {
        var input = WriteBackup("""{"sessions":[{"id":"wav","createdAt":1780000000000,"transcript":"A clip"}]}""");
        var media = Path.Combine(root, "media");
        var folder = Directory.CreateDirectory(Path.Combine(media, "wav"));
        var random = new Random(7);
        using (var writer = new Pcm16WavWriter(Path.Combine(folder.FullName, "source-audio.wav"), 16000))
            writer.Write(Enumerable.Range(0, 64_000).Select(_ => (float)random.NextDouble() - 0.5f).ToArray());
        var store = new SessionStore(Path.Combine(root, "store"));
        var result = await DeliveImport.Run(input, media, store, WindowsAudioArchive.ImportToM4a);
        Assert.Empty(result.Issues);
        Assert.Equal(1, result.Encoded);
        var path = AudioArchive.FindAudioFile(store.SessionFolder("delive-wav"));
        using var reader = new AudioFileReader(path!);
        Assert.InRange(reader.TotalTime.TotalSeconds, 3.9, 4.3);
        reader.CurrentTime = TimeSpan.FromSeconds(2);
        Assert.InRange(reader.CurrentTime.TotalSeconds, 1.9, 2.1);
        Assert.InRange(result.AudioBytes / result.AudioDuration.TotalSeconds, 5_500, 7_000);
    }

    private string WriteBackup(string json)
    {
        var path = Path.Combine(root, "input.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static void AddFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1]);
    }

    public void Dispose() => Directory.Delete(root, true);
}
