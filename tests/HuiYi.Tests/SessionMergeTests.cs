#if WINDOWS
using NAudio.Wave;
#endif
using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Tests;

[Collection("AI key store")]
public sealed class SessionMergeTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "huiyi-merge-" + Guid.NewGuid().ToString("N")[..8]);

    public SessionMergeTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    private Session CreateEndedSession(
        SessionStore store,
        DateTime startedAt,
        DateTime endedAt,
        string title,
        TranscriptLine[] lines,
        Dictionary<string, string>? voiceNames = null,
        Dictionary<string, float[]>? voiceVectors = null,
        string? userNotes = null)
    {
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.StartedAt = startedAt;
            x.Title = title;
            x.Renamed = true;
            x.Lines.AddRange(lines);
            x.VoiceNames = voiceNames;
            x.VoiceVectors = voiceVectors;
            x.UserNotes = userNotes;
        });
        store.End(endedAt);
        return store.Snapshot(s.Id)!;
    }

#if WINDOWS
    [Fact]
    public void WindowsMergeKeepsRealTimeForAudioTranscriptAndSnapshots()
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var ids = new List<string>();
        var timestamp = start.AddDays(-5);
        foreach (var (wall, tone) in new[] { (0, 220), (3, 440), (900, 660) })
        {
            var source = CreateEndedSession(store, start.AddSeconds(wall), start.AddSeconds(wall + 1), $"Part {wall}",
                [new TranscriptLine { Id = $"line-{wall}", T = 0.25, End = 0.75, Src = $"Part {wall}" }]);
            ids.Add(source.Id);
            var path = Path.Combine(store.SessionFolder(source.Id), "audio.wav");
            using (var writer = new Pcm16WavWriter(path))
                writer.Write(Enumerable.Range(0, 16_000)
                    .Select(i => 0.35f * MathF.Sin(2 * MathF.PI * tone * i / 16_000)).ToArray());
            // The last recording in meeting order is intentionally not the newest file.
            File.SetLastWriteTimeUtc(path, wall == 900 ? timestamp : timestamp.AddDays(1));
            store.AddSnapshot(source.Id, 0.5, [0x89, 0x50], ".png", "Marker");
        }
        Assert.All(store.ComputeMergePreview(ids).Sources, source => Assert.True(source.HasLocalAudio));
        var (merged, status) = store.MergeSessions(ids.AsEnumerable().Reverse().ToArray(), null,
            new WindowsAudioArchive.MeetingMerger());
        Assert.Equal(MergeAudioStatus.Included, status);
        Assert.True(merged.HasAudio);
        Assert.Equal(new[] { 0.25, 3.25, 900.25 }, merged.Lines.Select(line => line.T));
        Assert.Equal(new[] { 0.5, 3.5, 900.5 }, merged.Snapshots!.Select(snapshot => snapshot.T));
        Assert.Equal(start.AddSeconds(901), merged.EndedAt);
        Assert.All(ids, id =>
        {
            Assert.Null(store.Get(id));
            Assert.False(Directory.Exists(store.SessionFolder(id)));
        });
        var archived = AudioArchive.FindAudioFile(store.SessionFolder(merged.Id));
        Assert.NotNull(archived);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(archived));
        using var playback = new AudioFileReader(archived);
        Assert.InRange(playback.TotalTime.TotalSeconds, 900.88, 901.12);
        float[] ReadAt(double seconds)
        {
            playback.CurrentTime = TimeSpan.FromSeconds(seconds);
            var samples = new float[playback.WaveFormat.SampleRate / 4];
            Assert.Equal(samples.Length, playback.Read(samples, 0, samples.Length));
            return samples;
        }
        foreach (var silence in new[] { 2.0, 899.0 }) Assert.InRange(ReadAt(silence).Max(Math.Abs), 0, 0.015f);
        foreach (var (line, tone) in merged.Lines.Zip(new[] { 220, 440, 660 }))
        {
            var samples = ReadAt(line.T);
            Assert.True(samples.Max(Math.Abs) > 0.1f);
            var crossings = samples.Zip(samples.Skip(1)).Count(pair => pair.First <= 0 && pair.Second > 0);
            Assert.InRange(crossings * 4, tone - 12, tone + 12);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsMergeHandlesMissingAndCorruptRecordingsDifferently(bool corrupt)
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var first = CreateEndedSession(store, start, start.AddSeconds(1), "One", [new() { T = 0.2, Src = "One" }]);
        var later = start.AddMinutes(20);
        var second = CreateEndedSession(store, later, later.AddSeconds(1), "Two", [new() { T = 0.2, Src = "Two" }]);
        var good = Path.Combine(store.SessionFolder(first.Id), "audio.wav");
        using (var writer = new Pcm16WavWriter(good)) writer.Write(new float[16_000]);
        var bad = Path.Combine(store.SessionFolder(second.Id), "audio.wav");
        if (corrupt) File.WriteAllBytes(bad, new byte[128]);
        var ids = new[] { first.Id, second.Id };
        var merger = new WindowsAudioArchive.MeetingMerger();
        Assert.Equal(new[] { true, corrupt }, store.ComputeMergePreview(ids).Sources.Select(source => source.HasLocalAudio));
        if (corrupt)
        {
            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .ToDictionary(path => path, File.ReadAllBytes);
            var folders = Directory.GetDirectories(dir).Order().ToArray();
            Assert.Throws<IOException>(() => store.MergeSessions(ids, null, merger));
            Assert.All(ids, id => Assert.NotNull(store.Get(id)));
            Assert.Equal(folders, Directory.GetDirectories(dir).Order());
            foreach (var (path, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(path));
            return;
        }
        var (merged, status) = store.MergeSessions(ids, null, merger);
        Assert.Equal(MergeAudioStatus.Missing, status);
        Assert.False(merged.HasAudio);
        Assert.Equal(1200.2, merged.Lines[1].T);
        Assert.Empty(Directory.GetFiles(store.SessionFolder(merged.Id), "audio*"));
        Assert.All(ids, id => Assert.False(Directory.Exists(store.SessionFolder(id))));
    }

    [Fact]
    public void WindowsMergeKeepsPcmWithoutResamplingWhenAacIsUnavailable()
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var ids = Enumerable.Range(0, 2).Select(i =>
        {
            var source = CreateEndedSession(store, start.AddSeconds(i), start.AddSeconds(i + 2),
                $"Part {i}", [new() { T = 0.2, Src = $"Part {i}" }]);
            using var pcm = new Pcm16WavWriter(Path.Combine(store.SessionFolder(source.Id), "audio.wav"));
            pcm.Write(Enumerable.Repeat(0.25f, 32_000).ToArray());
            return source.Id;
        }).ToArray();
        var resampleCalls = 0;
        var merger = new WindowsAudioArchive.MeetingMerger((_, partialM4a) =>
        {
            File.WriteAllBytes(partialM4a, new byte[128]);
            throw new PlatformNotSupportedException("AAC encoder unavailable");
        }, (_, _) =>
        {
            resampleCalls++;
            throw new InvalidOperationException("Unexpected resampling");
        });
        var (merged, status) = store.MergeSessions(ids, null, merger);
        Assert.Equal(0, resampleCalls);
        Assert.Equal(MergeAudioStatus.Included, status);
        var wav = Path.Combine(store.SessionFolder(merged.Id), merged.SuggestedFileName(".wav"));
        Assert.Equal(new[] { wav }, Directory.GetFiles(store.SessionFolder(merged.Id), "*.wav"));
        using var playback = new WaveFileReader(wav);
        Assert.Equal(new WaveFormat(16_000, 16, 1), playback.WaveFormat);
        Assert.Equal(TimeSpan.FromSeconds(3), playback.TotalTime);
        var samples = playback.ToSampleProvider();
        var sample = new float[1];
        playback.CurrentTime = TimeSpan.FromSeconds(1.5);
        Assert.Equal(1, samples.Read(sample, 0, 1));
        Assert.Equal(0.5f, sample[0], precision: 3);
    }

#endif

    [Fact]
    public void MergeOmitsAudioWhenInterMeetingGapsTotalMoreThanTwoHours()
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var ids = new[] { 0, 70, 140 }.Select(minutes =>
        {
            var at = start.AddMinutes(minutes);
            var session = CreateEndedSession(store, at, at.AddSeconds(1), $"Part {minutes}",
                [new() { T = 0.25, Src = $"Part {minutes}" }]);
            using var pcm = new Pcm16WavWriter(Path.Combine(store.SessionFolder(session.Id), "audio.wav"));
            pcm.Write(new float[16_000]);
            return session.Id;
        }).ToArray();
        var preview = store.ComputeMergePreview(ids);
        Assert.All(preview.Sources, source => Assert.True(source.HasLocalAudio));
        Assert.True(preview.AudioGapLimitExceeded);
        var (merged, audio) = store.MergeSessions(ids, null, new UnexpectedAudioMerger());
        Assert.Equal(MergeAudioStatus.GapLimitExceeded, audio);
        Assert.False(merged.HasAudio);
        Assert.Null(AudioArchive.FindAudioFile(store.SessionFolder(merged.Id)));
        Assert.Equal(8400.25, merged.Lines[^1].T);
        Assert.Equal(start.AddMinutes(140).AddSeconds(1), merged.EndedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergeDoesNotDeleteSourcesWhenTheirTranscriptChangesDuringAudioStitching(bool changeFixOnly)
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var first = CreateEndedSession(store, start, start.AddSeconds(1), "First",
            [new() { Id = "a", Src = "Original", Fixes = [new() { From = "Old", To = "Original" }] }]);
        var second = CreateEndedSession(store, start.AddSeconds(1), start.AddSeconds(2), "Second",
            [new() { Id = "b", Src = "Other" }]);
        var ids = new[] { first.Id, second.Id };
        foreach (var id in ids)
        {
            using var pcm = new Pcm16WavWriter(Path.Combine(store.SessionFolder(id), "audio.wav"));
            pcm.Write(new float[16_000]);
        }
        var folders = Directory.GetDirectories(dir).Order().ToArray();
        var merger = new EditingAudioMerger(() =>
        {
            store.Mutate(first.Id, s =>
            {
                var line = s.Lines[0];
                if (changeFixOnly) line.Fixes![0].From = "Corrected mark";
                else line.Src = "Corrected source";
            });
            store.Flush();
        });

        Assert.Throws<InvalidOperationException>(() => store.MergeSessions(ids, null, merger));
        Assert.Equal(ids.Order(), store.All.Select(s => s.Id).Order());
        Assert.Equal(folders, Directory.GetDirectories(dir).Order());
        var persisted = Assert.Single(new SessionStore(dir).Get(first.Id)!.Lines);
        Assert.Equal(changeFixOnly ? "Original" : "Corrected source", persisted.Src);
        Assert.Equal(changeFixOnly ? "Corrected mark" : "Old", Assert.Single(persisted.Fixes!).From);
        Assert.All(ids, id => Assert.NotNull(AudioArchive.FindAudioFile(store.SessionFolder(id))));
    }

    private sealed class EditingAudioMerger(Action editSource) : IMeetingAudioMerger
    {
        public string Merge(IReadOnlyList<MeetingAudioPart> parts, double durationSeconds, string stagedBasePath)
        {
            editSource();
            var path = stagedBasePath + ".wav";
            File.Copy(parts[0].Path, path);
            return path;
        }
    }

    private sealed class UnexpectedAudioMerger : IMeetingAudioMerger
    {
        public string Merge(IReadOnlyList<MeetingAudioPart> parts, double durationSeconds, string stagedBasePath) =>
            throw new InvalidOperationException("A text-only merge must not stitch audio");
    }

    [Fact]
    public void MergeSessions_RebasesTimestamps_AlignsSpeakersWithoutCollision_AndPreservesSnapshotsAndNotes()
    {
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var group = store.CreateGroup("产品评审");

        // Fragment 1: voice 0 = 张三, voice 1 = unnamed speaker with voiceprint V_B
        var vecZhang = new[] { 1f, 0f, 0f, 0f };
        var vecB = new[] { 0f, 1f, 0f, 0f };
        var vecC = new[] { 0f, 0f, 1f, 0f };

        var s1 = CreateEndedSession(store, t0, t0.AddMinutes(5), "多色3D打印讨论",
        [
            new TranscriptLine { Id = "l1", T = 10, End = 14, Speaker = "them", Voice = 0, Src = "我们开始评审。" },
            new TranscriptLine { Id = "l2", T = 20, End = 25, Speaker = "them", Voice = 1, Src = "我补充一下结构方案。" },
            new TranscriptLine { Id = "l3", T = 30, End = 33, Speaker = "me", Src = "收到，我记一下。" },
        ],
        voiceNames: new() { ["0"] = "张三" },
        voiceVectors: new() { ["0"] = vecZhang, ["1"] = vecB },
        userNotes: "第一段重点：确认喷头方案");
        store.MoveToGroup(s1.Id, group.Id);
        store.AddSnapshot(s1.Id, 12, [0x89, 0x50, 0x4E, 0x47], ".png", "第一段截图");

        // Fragment 2 (10 min later):
        // - voice 0 is unnamed with vecC (DIFFERENT person from Fragment 1's voice 0!) -> must NOT merge with 张三
        // - voice 1 is named 张三 -> MUST unify with Fragment 1's 张三
        // - voice 2 is unnamed with vecB -> MUST unify by voiceprint with Fragment 1's voice 1
        var s2 = CreateEndedSession(store, t0.AddMinutes(10), t0.AddMinutes(15), "多色3D打印讨论（续）",
        [
            new TranscriptLine { Id = "l4", T = 5, End = 8, Speaker = "them", Voice = 0, Src = "我是新加入的测试同学。" },
            new TranscriptLine { Id = "l5", T = 15, End = 20, Speaker = "them", Voice = 1, Src = "好，刚才断电了我们继续。" },
            new TranscriptLine { Id = "l6", T = 25, End = 30, Speaker = "them", Voice = 2, Src = "结构部分已经发群里了。" },
        ],
        voiceNames: new() { ["1"] = "张三" },
        voiceVectors: new() { ["0"] = vecC, ["1"] = vecZhang, ["2"] = vecB },
        userNotes: "第二段重点：周五前给样件");
        store.AddSnapshot(s2.Id, 6, [0x89, 0x50, 0x4E, 0x47], ".png", "第二段截图");

        // Pass in reverse chronological order to verify automatic chronological sorting.
        var preview = store.ComputeMergePreview([s2.Id, s1.Id]);
        Assert.Equal(2, preview.Sources.Count);
        Assert.Equal(s1.Id, preview.Sources[0].Id);
        Assert.Equal(s2.Id, preview.Sources[1].Id);
        Assert.Equal(6, preview.TotalLines);
        Assert.Equal(3, preview.TotalSpeakers); // 张三 + vecB + vecC (no collision!)
        Assert.Equal(2, preview.MatchedSpeakerCount); // 张三 (by name) + vecB (by voiceprint)

        var merged = store.MergeSessions([s2.Id, s1.Id], "多色3D打印完整评审");

        // Old fragments deleted, merged session persisted and inherits group.
        Assert.Null(store.Get(s1.Id));
        Assert.Null(store.Get(s2.Id));
        Assert.NotNull(store.Get(merged.Id));
        Assert.Equal(group.Id, store.GroupOf(merged.Id));
        Assert.Equal("多色3D打印完整评审", merged.Title);
        Assert.Null(merged.Notes);
        Assert.Equal(6, merged.Lines.Count);

        // Wall-clock timestamps rebased (+600s for s2).
        Assert.Equal(10, merged.Lines[0].T);
        Assert.Equal(605, merged.Lines[3].T);
        Assert.Equal(615, merged.Lines[4].T);
        Assert.Equal(625, merged.Lines[5].T);

        // Speaker alignment verified:
        var vZhang = merged.Lines[0].Voice;
        var vB = merged.Lines[1].Voice;
        var vC = merged.Lines[3].Voice;
        Assert.NotNull(vZhang);
        Assert.NotNull(vB);
        Assert.NotNull(vC);
        Assert.NotEqual(vZhang, vB);
        Assert.NotEqual(vZhang, vC);
        Assert.NotEqual(vB, vC);
        Assert.Equal(vZhang, merged.Lines[4].Voice); // 张三 unified across fragments
        Assert.Equal(vB, merged.Lines[5].Voice);     // vecB unified by voiceprint
        Assert.Equal("me", merged.Lines[2].Speaker);
        Assert.Equal("张三", merged.VoiceNames![vZhang.Value.ToString()]);

        // User notes & snapshots merged and files copied.
        Assert.Contains("第一段重点", merged.UserNotes);
        Assert.Contains("第二段重点", merged.UserNotes);
        Assert.NotNull(merged.Snapshots);
        Assert.Equal(2, merged.Snapshots!.Count);
        Assert.Equal(12, merged.Snapshots[0].T);
        Assert.Equal(606, merged.Snapshots[1].T);
        foreach (var snap in merged.Snapshots)
            Assert.True(File.Exists(Path.Combine(store.SessionFolder(merged.Id), "snapshots", snap.FileName)));
    }

    [Fact]
    public void MergeSessions_UnnamedSpeakersWithoutVoiceprintsStaySeparate()
    {
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 8, 3, 0, 0, DateTimeKind.Utc);
        var s1 = CreateEndedSession(store, t0, t0.AddMinutes(2), "片段一",
            [new TranscriptLine { Id = "a1", T = 5, Speaker = "them", Voice = 0, Src = "你好" }]);
        var s2 = CreateEndedSession(store, t0.AddMinutes(3), t0.AddMinutes(5), "片段二",
            [new TranscriptLine { Id = "b1", T = 5, Speaker = "them", Voice = 0, Src = "大家好" }]);

        var merged = store.MergeSessions([s1.Id, s2.Id]);
        Assert.Equal(2, merged.Lines.Count);
        Assert.NotEqual(merged.Lines[0].Voice, merged.Lines[1].Voice);
    }

    [Fact]
    public void MergeSessions_RejectsSingleOrLiveSession()
    {
        var store = new SessionStore(dir);
        var live = store.Begin();
        store.Mutate(live.Id, s => s.Lines.Add(new TranscriptLine { Id = "x", T = 1, Src = "hello" }));
        Assert.Throws<ArgumentException>(() => store.MergeSessions([live.Id]));

        var t0 = new DateTime(2026, 12, 8, 4, 0, 0, DateTimeKind.Utc);
        var ended = store.Begin(); // Wait: live is already active, end it first then test live rejection
        store.End();
        var s1 = CreateEndedSession(store, t0, t0.AddMinutes(1), "已结束",
            [new TranscriptLine { Id = "e1", T = 1, Src = "done" }]);
        var live2 = store.Begin();
        Assert.Throws<InvalidOperationException>(() => store.MergeSessions([s1.Id, live2.Id]));
    }

    [Fact]
    public void TranscriptInsert_ParsesTemplatesAndInsertsChronologically()
    {
        var store = new SessionStore(dir);
        var t0 = new DateTime(2026, 12, 8, 5, 0, 0, DateTimeKind.Utc);
        var s = CreateEndedSession(store, t0, t0.AddMinutes(5), "测试会议",
        [
            new TranscriptLine { Id = "l1", T = 10, Speaker = "them", Voice = 0, Src = "开场" },
            new TranscriptLine { Id = "l2", T = 120, Speaker = "them", Voice = 0, Src = "总结" },
        ], voiceNames: new() { ["0"] = "张三" });

        var text = """
            [01:00] 张三: 断电期间我们确定了时间表
            李四：测试环境周五就绪
            我: 好的，链接是 https://example.com/plan
            """;
        var entries = TranscriptInsert.Parse(text, startT: 50, parseSpeakerPrefix: true);
        Assert.Equal(3, entries.Count);
        Assert.Equal(60, entries[0].T);
        Assert.Equal("张三", entries[0].NewSpeakerName);
        Assert.Equal(61, entries[1].T);
        Assert.Equal("李四", entries[1].NewSpeakerName);
        Assert.Equal("me", entries[2].Speaker);
        Assert.Contains("https://example.com/plan", entries[2].Src);

        var added = store.InsertLines(s.Id, entries);
        Assert.Equal(3, added);

        var updated = store.Snapshot(s.Id)!;
        Assert.Equal(5, updated.Lines.Count);
        // Inserted chronologically between T=10 and T=120
        Assert.Equal("开场", updated.Lines[0].Src);
        Assert.Equal("断电期间我们确定了时间表", updated.Lines[1].Src);
        Assert.Equal(0, updated.Lines[1].Voice); // Reused existing 张三 voice ID!
        Assert.Equal("测试环境周五就绪", updated.Lines[2].Src);
        Assert.Equal(1, updated.Lines[2].Voice); // Created new 李四 voice ID!
        Assert.Equal("me", updated.Lines[3].Speaker);
        Assert.Equal("总结", updated.Lines[4].Src);
    }

    [Fact]
    public void VoiceClustererSeed_PreservesExistingVoicesAndAvoidsCollision()
    {
        var clusterer = new VoiceClusterer();
        var v0 = new[] { 1f, 0f, 0f, 0f };
        var vNew = new[] { 0f, 0f, 1f, 0f };

        // Session had voice 0 (with vector) and voice 1 (without vector)
        clusterer.Seed(minSlots: 2, centroids: new Dictionary<int, float[]> { [0] = v0 });
        Assert.Equal(0, clusterer.Label(v0, 3.0));       // Matches existing voice 0!
        Assert.Equal(2, clusterer.Label(vNew, 3.0));     // New speaker gets slot 2, never colliding with slot 1!
    }

    private sealed class DummyAudioSource : IAudioSource
    {
        public event Action<float[]>? Samples { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class StubRecognizer : ISpeechRecognizer
    {
        public AsrModel Model => AsrModel.SenseVoice;
        public bool IsRemote => false;
        public SpeechCapabilities Capabilities => SpeechCapabilities.None;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
        public Recognized Recognize(float[] samples) => new("stub", "zh-CN");
        public void Dispose() { }
    }

    [Fact]
    public void SessionResume_ReopensEndedMeetingAndAppendsAfterExistingLines()
    {
        var store = new SessionStore(dir);
        var t0 = DateTime.UtcNow.AddMinutes(-10);
        var s = CreateEndedSession(store, t0, t0.AddMinutes(5), "中断会议",
        [
            new TranscriptLine { Id = "l1", T = 12, End = 16, Speaker = "them", Voice = 0, Src = "第一段内容" },
        ]);

        var settings = new AppSettings { SpeakerVoices = false, RedoSpeakers = false, KeepAudio = false, LiveNotes = false };
        var ai = new AiClient { Settings = () => settings };
        var listen = new ListenEngine(new StubRecognizer(), new ModelStore(dir));
        var ctrl = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), listen, () => ["zh-CN"]);

        ctrl.Start(new DummyAudioSource(), resumeSessionId: s.Id);
        Assert.Equal(s.Id, ctrl.SessionId);
        Assert.Equal(s.Id, store.LiveId);
        Assert.Null(store.Get(s.Id)!.EndedAt);

        ctrl.AddMine("继续补充一句", "zh-CN", null, "zh-CN");
        ctrl.Stop();

        var after = store.Snapshot(s.Id)!;
        Assert.NotNull(after.EndedAt);
        Assert.Equal(2, after.Lines.Count);
        Assert.True(after.Lines[1].T > after.Lines[0].T);
        Assert.Equal("继续补充一句", after.Lines[1].Src);
    }

    [Fact]
    public async Task BackgroundRemoteAsrRefinement_UpdatesLocalLineTextAndClearsStaleTranslation()
    {
        var store = new SessionStore(dir);
        var settings = new AppSettings
        {
            UseRemoteAsr = false,
            RefineWithRemoteAsr = true,
            TranslationOn = false,
            SpeakerVoices = false,
            RedoSpeakers = false,
            KeepAudio = false,
            LiveNotes = false,
        };
        var ai = new AiClient { Settings = () => settings };
        var listen = new ListenEngine(new StubRecognizer(), new ModelStore(dir));
        var ctrl = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), listen, () => ["zh-CN"]);

        var refinedDone = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctrl.RefineLine = (_, _, _) => Task.FromResult<Recognized?>(new Recognized("使用阿里云百炼部署模型。", "zh-CN"));
        ctrl.LineChanged += lineId =>
        {
            if (ctrl.SessionId is { } sid && store.Get(sid)?.Lines.FirstOrDefault(l => l.Id == lineId)?.Src == "使用阿里云百炼部署模型。")
                refinedDone.TrySetResult(lineId);
        };

        ctrl.Start(new DummyAudioSource());
        var sid = ctrl.SessionId!;

        // Invoke OnFinal via ListenEngine's Final event reflection or direct internal test hook.
        var samples = new float[8000];
        samples[0] = 0.2f;
        var onFinal = typeof(MeetingController).GetMethod("OnFinal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        onFinal.Invoke(ctrl, [new HeardSegment("使用阿里运百练部属模型。", "zh-CN", 1.0, 2.5, false, samples)]);

        var updatedLineId = await refinedDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var line = store.Snapshot(sid)!.Lines.Single(l => l.Id == updatedLineId);
        Assert.Equal("使用阿里云百炼部署模型。", line.Src);

        ctrl.Stop();
    }

#if WINDOWS
    [Fact]
    public void WindowsMergeKeepingSourcesLeavesRecordingsAndStillFailsSoftly()
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var ids = new List<string>();
        foreach (var wall in new[] { 0, 30 })
        {
            var source = CreateEndedSession(store, start.AddSeconds(wall), start.AddSeconds(wall + 1), $"Part {wall}",
                [new TranscriptLine { Id = $"keep-{wall}", T = 0.25, Src = $"Part {wall}" }]);
            ids.Add(source.Id);
            using var writer = new Pcm16WavWriter(Path.Combine(store.SessionFolder(source.Id), "audio.wav"));
            writer.Write(new float[16_000]);
        }
        var kept = store.MergeSessionsKeepingSources(ids, "Kept", new WindowsAudioArchive.MeetingMerger());
        Assert.Equal(MergeAudioStatus.Included, kept.Audio);
        Assert.All(ids, id => Assert.True(File.Exists(Path.Combine(store.SessionFolder(id), "audio.wav"))));
        Assert.NotNull(AudioArchive.FindAudioFile(store.SessionFolder(kept.Session.Id)));

        File.WriteAllBytes(Path.Combine(store.SessionFolder(ids[1]), "audio.wav"), new byte[128]);
        var failed = store.MergeSessionsKeepingSources(ids, "Bad", new WindowsAudioArchive.MeetingMerger());
        Assert.Equal(MergeAudioStatus.Failed, failed.Audio);
        Assert.All(ids, id => Assert.NotNull(store.Get(id)));
        Assert.Throws<IOException>(() => store.MergeSessions(ids, "Aborted", new WindowsAudioArchive.MeetingMerger()));
        Assert.All(ids, id => Assert.NotNull(store.Get(id)));
    }
#endif

    [Fact]
    public async Task Refinement_IsQueuedOnlyForTheAuthorizedCapture_AndRetainsItsDispatcher()
    {
        var store = new SessionStore(dir);
        var settings = new AppSettings { RefineWithRemoteAsr = true, SpeakerVoices = false, RedoSpeakers = false,
            KeepAudio = false, LiveNotes = false, TranslationOn = false };
        var ai = new AiClient { Settings = () => settings };
        var listen = new ListenEngine(new StubRecognizer(), new ModelStore(dir));
        var controller = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store), listen, () => ["zh-CN"]);
        var onFinal = typeof(MeetingController).GetMethod("OnFinal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var pending = typeof(MeetingController).GetField("refinePending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        void Hear(int n) => onFinal.Invoke(controller, [new HeardSegment($"测试第 {n} 段。", "zh-CN", n * 5, n * 5 + 1, false, new float[8000])]);

        controller.Start(new DummyAudioSource());
        Hear(1);
        Assert.Equal(0, pending.GetValue(controller));
        controller.Stop();

        var twoRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allDispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        controller.Start(new DummyAudioSource(), refinement: async (_, _) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 2) twoRunning.SetResult();
            if (call == 3) allDispatched.SetResult();
            await release.Task;
            return null;
        });
        try
        {
            Hear(2);
            Hear(3);
            await twoRunning.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Hear(4);
            Assert.Equal(3, pending.GetValue(controller));
            settings.RefineWithRemoteAsr = false;
            settings.AsrTranscribeChoice = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);
            release.SetResult();
            await allDispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, calls);
        }
        finally
        {
            release.TrySetResult();
            controller.Stop();
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class MemoryKeyStore : IKeyStore
    {
        public Dictionary<string, string> Store { get; } = new(StringComparer.Ordinal);
        public string? Read(string providerId) => Store.GetValueOrDefault(providerId);
        public bool Save(string providerId, string key) { Store[providerId] = key; return true; }
        public void Remove(string providerId) => Store.Remove(providerId);
    }

    [Fact]
    public async Task MergedSession_GenerateNotes_RecoversFromCachedInvalidKeyAndReportsFailures()
    {
        var origBackend = AIKey.Backend;
        var keys = new MemoryKeyStore();
        AIKey.Backend = keys;
        try
        {
            var store = new SessionStore(dir);
            var t0 = new DateTime(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
            var s1 = CreateEndedSession(store, t0, t0.AddMinutes(3), "片段一",
                [new TranscriptLine { Id = "m1", T = 10, Speaker = "them", Voice = 0, Src = "先讨论第一部分方案。" }]);
            var s2 = CreateEndedSession(store, t0.AddMinutes(5), t0.AddMinutes(8), "片段二",
                [new TranscriptLine { Id = "m2", T = 5, Speaker = "them", Voice = 0, Src = "断电恢复后确定周五发布。" }]);
            var merged = store.MergeSessions([s1.Id, s2.Id], "完整评审");

            var provider = new AiProvider { Id = "p-merge-test", Preset = "custom", Name = "TestAI", BaseUrl = "https://example.invalid/v1", Model = "test-model" };
            keys.Save(provider.Id, "sk-test");
            var callCount = 0;
            using var http = new HttpClient(new StubHttpHandler((_, _) =>
            {
                var n = Interlocked.Increment(ref callCount);
                if (n == 1)
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
                var replyJson = """
                {
                  "choices": [{
                    "finish_reason": "stop",
                    "message": {
                      "content": "{\"title\":\"完整评审\",\"summary\":\"两段会议合并后确定周五发布。\",\"topics\":[{\"start\":10,\"title\":\"发布确认\",\"summary\":\"确定周五发布\",\"points\":[{\"text\":\"周五发布\",\"evidence\":[\"L2\"]}],\"evidence\":[\"L1\",\"L2\"]}],\"conclusions\":[],\"todos\":[],\"terms\":[]}"
                    }
                  }]
                }
                """;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(replyJson, System.Text.Encoding.UTF8, "application/json"),
                });
            }));

            var ai = new AiClient(http) { Provider = () => provider };
            ai.Refresh();
            var notes = new NotesEngine(ai, store);

            // First call gets 401 -> caches KeyState.Invalid and records LastFailedId / LastError.
            notes.Generate(merged.Id);
            await notes.WaitIdleAsync();
            Assert.Equal(AiClient.KeyState.Invalid, ai.State);
            Assert.Equal(NotesEngine.State.InvalidKey, notes.Status);
            Assert.Equal(merged.Id, notes.LastFailedId);
            Assert.False(string.IsNullOrWhiteSpace(notes.LastError));

            // Second manual click after recharging balance must reset KeyState.Invalid, retry, and succeed.
            notes.Generate(merged.Id);
            await notes.WaitIdleAsync();
            Assert.Equal(NotesEngine.State.Idle, notes.Status);
            Assert.Null(notes.LastFailedId);
            Assert.Null(notes.LastError);
            var after = store.Snapshot(merged.Id)!;
            Assert.NotNull(after.Notes);
            Assert.Contains("周五发布", after.Notes!.Summary);
        }
        finally
        {
            AIKey.Backend = origBackend;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowsMergeReportsMissingAudioWithoutAttemptingToStitch(bool keepSources)
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var first = CreateEndedSession(store, start, start.AddSeconds(1), "One", [new() { T = 0.2, Src = "One" }]);
        var later = start.AddMinutes(20);
        var second = CreateEndedSession(store, later, later.AddSeconds(1), "Two", [new() { T = 0.2, Src = "Two" }]);
        var good = Path.Combine(store.SessionFolder(first.Id), "audio.wav");
        using (var writer = new Pcm16WavWriter(good)) writer.Write(new float[16_000]);
        var ids = new[] { first.Id, second.Id };
        Assert.Equal(new[] { true, false }, store.ComputeMergePreview(ids).Sources.Select(source => source.HasLocalAudio));

        var (merged, status) = store.MergeSessions(ids, null, new UnexpectedAudioMerger(), keepSources);
        Assert.Equal(MergeAudioStatus.Missing, status);
        Assert.False(merged.HasAudio);
        Assert.Equal(1200.2, merged.Lines[1].T);
        Assert.Empty(Directory.GetFiles(store.SessionFolder(merged.Id), "audio*"));
        Assert.All(ids, id => Assert.Equal(keepSources, Directory.Exists(store.SessionFolder(id))));
        Assert.Equal(keepSources, File.Exists(good));
    }

#if WINDOWS
    [Theory]
    [InlineData(false, 128)]
    [InlineData(false, 32)]
    [InlineData(true, 128)]
    public void WindowsMergeWithDamagedAudioLeavesOriginalFoldersUnchanged(bool keepSources, int corruptBytes)
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var first = CreateEndedSession(store, start, start.AddSeconds(1), "One", [new() { T = 0.2, Src = "One" }]);
        var later = start.AddMinutes(20);
        var second = CreateEndedSession(store, later, later.AddSeconds(1), "Two", [new() { T = 0.2, Src = "Two" }]);
        var good = Path.Combine(store.SessionFolder(first.Id), "audio.wav");
        using (var writer = new Pcm16WavWriter(good)) writer.Write(new float[16_000]);
        File.WriteAllBytes(Path.Combine(store.SessionFolder(second.Id), "audio.wav"), new byte[corruptBytes]);
        var ids = new[] { first.Id, second.Id };
        Assert.All(store.ComputeMergePreview(ids).Sources, source => Assert.True(source.HasLocalAudio));
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        var folders = Directory.GetDirectories(dir).Order().ToArray();

        Assert.Throws<IOException>(() => store.MergeSessions(ids, null, new WindowsAudioArchive.MeetingMerger(), keepSources));
        Assert.All(ids, id => Assert.NotNull(store.Get(id)));
        Assert.Equal(folders, Directory.GetDirectories(dir).Order());
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order());
        foreach (var (path, bytes) in files) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void WindowsMergeKeepsSourcesAndPcmWithoutResamplingWhenAacIsUnavailable()
    {
        var store = new SessionStore(dir);
        var start = new DateTime(2026, 12, 8, 2, 0, 0, DateTimeKind.Utc);
        var ids = Enumerable.Range(0, 2).Select(i =>
        {
            var source = CreateEndedSession(store, start.AddSeconds(i), start.AddSeconds(i + 2),
                $"Part {i}", [new() { T = 0.2, Src = $"Part {i}" }]);
            using var pcm = new Pcm16WavWriter(Path.Combine(store.SessionFolder(source.Id), "audio.wav"));
            pcm.Write(Enumerable.Repeat(0.25f, i == 0 ? 32_000 : 36_000).ToArray());
            return source.Id;
        }).ToArray();
        var resampleCalls = 0;
        var merger = new WindowsAudioArchive.MeetingMerger((_, partialM4a) =>
        {
            File.WriteAllBytes(partialM4a, new byte[128]);
            throw new PlatformNotSupportedException("AAC encoder unavailable");
        }, (_, _) =>
        {
            resampleCalls++;
            throw new InvalidOperationException("Unexpected resampling");
        });
        var originalAudio = ids.Select(id => Path.Combine(store.SessionFolder(id), "audio.wav"))
            .ToDictionary(path => path, File.ReadAllBytes);

        var (merged, status) = store.MergeSessions(ids, null, merger, keepSources: true);
        Assert.All(ids, id => Assert.NotNull(store.Get(id)));
        foreach (var (path, bytes) in originalAudio) Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(0, resampleCalls);
        Assert.Equal(MergeAudioStatus.Included, status);
        var wav = Path.Combine(store.SessionFolder(merged.Id), merged.SuggestedFileName(".wav"));
        Assert.Equal(new[] { wav }, AudioArchive.FindAudioFiles(store.SessionFolder(merged.Id)));
        using var playback = new WaveFileReader(wav);
        Assert.Equal(new WaveFormat(16_000, 16, 1), playback.WaveFormat);
        Assert.Equal(start.AddSeconds(3), merged.EndedAt);
        Assert.Equal(TimeSpan.FromSeconds(3.25), playback.TotalTime);
        var samples = playback.ToSampleProvider();
        var sample = new float[1];
        playback.CurrentTime = TimeSpan.FromSeconds(1.5);
        Assert.Equal(1, samples.Read(sample, 0, 1));
        Assert.Equal(0.5f, sample[0], precision: 3);
        playback.CurrentTime = TimeSpan.FromSeconds(3.125);
        Assert.Equal(1, samples.Read(sample, 0, 1));
        Assert.Equal(0.25f, sample[0], precision: 3);
    }
#endif
}
