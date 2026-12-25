using HuiYi.Audio;
using Xunit;

namespace HuiYi.Tests;

public sealed class AudioArchiveTests
{
    [Theory]
    [InlineData("  项目<周>:会/\\|?*\". ..\t  ", ".m4a", "项目周会")]
    [InlineData("\u0001\t . . ", ".wav", "未命名会议")]
    [InlineData("CON", ".opus", "CON")]
    [InlineData("AUX.report", ".wav", "_AUX.report")]
    public void RecordingNameUsesLocalStartAndKeepsArchiveExtension(string title, string extension, string clean)
    {
        var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
        Assert.Equal($"{clean}_2026-01-02{extension}",
            RecordingBackup.SuggestedFileName(local.ToUniversalTime(), title, "audio" + extension));
    }

    [Fact]
    public void RecordingNameTruncatesWithoutSplittingUnicodeCharacters()
    {
        var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
        var title = new string('会', 74) + "🎙️会议";
        var file = RecordingBackup.SuggestedFileName(local, title, "audio.wav");
        Assert.Equal($"{new string('会', 74)}_2026-01-02.wav", file);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(MeetingFileName.Numbered(file, 2)) <= 255);
    }

    [Theory]
    [InlineData(".m4a")]
    [InlineData(".wav")]
    [InlineData(".opus")]
    public void SaveOneArchiveCopiesBytesWithoutTouchingTheMeeting(string extension)
    {
        var dir = Directory.CreateTempSubdirectory("HuiYi-export-test-");
        try
        {
            var folder = dir.CreateSubdirectory("meeting").FullName;
            var source = Path.Combine(folder, "audio" + extension);
            var other = Path.Combine(folder, "session.json");
            var bytes = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
            File.WriteAllBytes(source, bytes);
            File.WriteAllText(other, "synthetic meeting marker");
            var archive = AudioArchive.FindAudioFile(folder)!;
            var destination = Path.Combine(dir.FullName, RecordingBackup.SuggestedFileName(DateTime.Now, "合成会议", archive));
            File.WriteAllBytes(destination, [42]);
            var written = File.GetLastWriteTimeUtc(source);

            Assert.Throws<IOException>(() => RecordingBackup.SaveCopies(folder, [(archive, source)]));
            RecordingBackup.SaveCopies(folder, [(archive, destination)]);

            Assert.Equal(bytes, File.ReadAllBytes(destination));
            Assert.Equal(bytes, File.ReadAllBytes(source));
            Assert.Equal(written, File.GetLastWriteTimeUtc(source));
            Assert.Equal("synthetic meeting marker", File.ReadAllText(other));
            Assert.Equal(new[] { destination }, Directory.GetFiles(dir.FullName));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void MeetingRecordingBackupSavesEveryArchiveOutsideTheMeetingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"会译 另存-{Guid.NewGuid():N}");
        var store = new SessionStore(Path.Combine(dir, "meetings"));
        var meeting = store.Begin();
        store.Mutate(meeting.Id, s => s.Lines.Add(new TranscriptLine { Id = "l1", Speaker = "them", Src = "录音另存测试" }));
        store.End();
        var folder = store.SessionFolder(meeting.Id);
        var nested = Path.Combine(folder, "nested");
        Directory.CreateDirectory(nested);
        try
        {
            var wav = Path.Combine(folder, "audio.wav");
            using (var writer = new Pcm16WavWriter(wav)) writer.Write(new float[16000]);
            var m4a = Path.Combine(folder, "audio.m4a");
            File.WriteAllBytes(m4a, Enumerable.Range(0, 128).Select(i => (byte)i).ToArray());
            Assert.Equal(new[] { m4a, wav }, AudioArchive.FindAudioFiles(folder));

            var savedWav = Path.Combine(dir, "saved.wav");
            var savedM4a = Path.Combine(dir, "saved.m4a");
            Assert.False(RecordingBackup.DestinationsAreOutside(folder, [Path.Combine(nested, "bad.wav")]));
            Assert.False(RecordingBackup.DestinationsAreOutside(folder, [savedWav, savedWav.ToUpperInvariant()]));
            Assert.Throws<IOException>(() => RecordingBackup.SaveCopies(folder, [(wav, Path.Combine(nested, "bad.wav"))]));
            Assert.Throws<FileNotFoundException>(() => RecordingBackup.SaveCopies(folder, [(Path.Combine(folder, "missing.wav"), savedWav)]));
            Assert.True(File.Exists(wav));
            Assert.True(File.Exists(m4a));
            Assert.False(File.Exists(savedWav));
            RecordingBackup.SaveCopies(folder, [(m4a, savedM4a), (wav, savedWav)]);
            var wavBytes = File.ReadAllBytes(wav);
            var m4aBytes = File.ReadAllBytes(m4a);
            store.Delete(meeting.Id);
            Assert.False(Directory.Exists(folder));
            Assert.Equal(wavBytes, File.ReadAllBytes(savedWav));
            Assert.Equal(m4aBytes, File.ReadAllBytes(savedM4a));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void RecordingNameDropsWindowsInvalidCharactersOnEveryPlatform()
    {
        var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
        var name = RecordingBackup.SuggestedFileName(local, "a<b>c:d\"e/f\\g|h?i*j\u001fk", "audio.m4a");
        Assert.Equal("abcdefghijk_2026-01-02.m4a", name);
    }

#if !WINDOWS
    /// A Mac (or Linux) folder reached through a symbolic link is still the meeting folder: a copy
    /// saved "beside" it through the link would be deleted with the meeting.
    [Fact]
    public void DestinationThroughALinkIntoTheMeetingFolderIsRefused()
    {
        var dir = Directory.CreateTempSubdirectory("HuiYi-link-test-");
        try
        {
            var folder = dir.CreateSubdirectory("meeting").FullName;
            var link = Path.Combine(dir.FullName, "shortcut");
            Directory.CreateSymbolicLink(link, folder);
            var source = Path.Combine(folder, "audio.m4a");
            File.WriteAllBytes(source, Enumerable.Range(0, 128).Select(i => (byte)i).ToArray());

            Assert.False(RecordingBackup.DestinationsAreOutside(folder, [Path.Combine(link, "copy.m4a")]));
            Assert.Throws<IOException>(() => RecordingBackup.SaveCopies(folder, [(source, Path.Combine(link, "copy.m4a"))]));
            Assert.False(File.Exists(Path.Combine(folder, "copy.m4a")));
            Assert.True(RecordingBackup.DestinationsAreOutside(folder, [Path.Combine(dir.FullName, "copy.m4a")]));
            Assert.Equal(RecordingBackup.FollowLinks(folder), RecordingBackup.FollowLinks(link));
        }
        finally { dir.Delete(recursive: true); }
    }
#endif

    [Fact]
    public void FindAudioFile_PrefersM4aAndFallsBackToWav()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"会译 录音-{Guid.NewGuid():N}");
        Assert.Null(AudioArchive.FindAudioFile(dir));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "unrelated.wav"), new byte[100]);
            var m4a = Path.Combine(dir, "audio.m4a");
            var wav = Path.Combine(dir, "audio.wav");
            File.WriteAllBytes(m4a, new byte[44]);
            Assert.Equal(Path.Combine(dir, "unrelated.wav"), AudioArchive.FindAudioFile(dir));

            using (var writer = new Pcm16WavWriter(wav, 16000)) writer.Write(new float[128]);
            Assert.Equal(wav, AudioArchive.FindAudioFile(dir));
            // The resolver checks size and preference; decoding is handled by the player.
            File.WriteAllBytes(m4a, new byte[100]);
            Assert.Equal(m4a, AudioArchive.FindAudioFile(dir));
            File.Delete(m4a);
            File.Delete(wav);
            Assert.Equal(Path.Combine(dir, "unrelated.wav"), AudioArchive.FindAudioFile(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void UniqueNamedArchiveIgnoresTemporaryAndSourceAudioAndCanBeReopenedAndDeleted()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var ignored in new[] { "audio.tmp.wav", "audio.tmp", "audio.delive-tmp.m4a", "source-audio-1.wav", "transcript-backup.opus" })
                File.WriteAllBytes(Path.Combine(dir.FullName, ignored), new byte[200]);
            var file = Path.Combine(dir.FullName, "2026-12-07 项目周会.wav");
            using (var writer = new Pcm16WavWriter(file)) writer.Write(new float[16000]);
            Assert.Equal(file, AudioArchive.FindAudioFile(dir.FullName));
            var identity = Assert.IsType<AudioArchive.Identity>(AudioArchive.Identify(dir.FullName));
            using (var clip = AudioArchive.OpenMatching(dir.FullName, identity)) Assert.NotNull(clip);
#if WINDOWS
            using (var playback = new NAudio.Wave.AudioFileReader(identity.Path)) Assert.Equal(1, playback.TotalTime.TotalSeconds);
#endif
            var other = Path.Combine(dir.FullName, "competing.wav");
            File.Copy(file, other);
            Assert.Null(AudioArchive.FindAudioFile(dir.FullName));
            File.Delete(other);
            Assert.True(AudioArchive.DeleteAudioFiles(dir.FullName));
            Assert.Null(AudioArchive.Identify(dir.FullName));
            Assert.Equal(5, dir.GetFiles().Length);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void MixWavsToMonoPcm16_CombinesTwoChannels_AndPruneExpiredDeletesOldAudio()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"huiyi-audio-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var wavA = Path.Combine(dir, "a.wav");
            var wavB = Path.Combine(dir, "b.wav");
            var mixed = Path.Combine(dir, "mixed.wav");

            using (var w0 = new Pcm16WavWriter(wavA, 16000)) w0.Write(Enumerable.Repeat(0.4f, 1600).ToArray());
            using (var w1 = new Pcm16WavWriter(wavB, 16000)) w1.Write(Enumerable.Repeat(0.4f, 1600).ToArray());

            Assert.True(AudioArchive.MixWavsToMonoPcm16([wavA, wavB], mixed));
            Assert.True(File.Exists(mixed));
            Assert.Equal(44 + 1600 * 2, new FileInfo(mixed).Length);

            // Verify PruneExpired removes aged audio files and resets HasAudio.
            var store = new SessionStore(Path.Combine(dir, "store"));
            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Speaker = "them", Src = "测试回听" }));
            store.End();

            var sessionAudio = Path.Combine(store.SessionFolder(s.Id), "2026-12-07 会议.wav");
            File.Copy(mixed, sessionAudio, overwrite: true);
            store.SetHasAudio(s.Id, true);
            Assert.Equal(sessionAudio, AudioArchive.FindAudioFile(store.SessionFolder(s.Id)));

            File.SetLastWriteTimeUtc(sessionAudio, DateTime.UtcNow.AddDays(-40));
            var pruned = AudioArchive.PruneExpired(store, retentionDays: 30);
            Assert.Equal(1, pruned);
            Assert.Null(AudioArchive.FindAudioFile(store.SessionFolder(s.Id)));
            Assert.False(store.Snapshot(s.Id)!.HasAudio);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void NewRecordingFollowsGeneratedAndExplicitTitlesWithoutRenamingLegacyRecordings()
    {
        var root = Directory.CreateTempSubdirectory("HuiYi-named-recording-");
        try
        {
            var store = new SessionStore(root.FullName);
            var session = store.Begin();
            store.Mutate(session.Id, s => s.Lines.Add(new TranscriptLine { Id = "1", Src = "测试" }));
            store.End();
            var folder = store.SessionFolder(session.Id);
            var localDate = session.StartedAt.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var legacy = Path.Combine(folder, "audio.opus");
            File.WriteAllBytes(legacy, [.. Enumerable.Repeat((byte)43, 100)]);
            var expected = session.SuggestedFileName(".wav");

            var archive = store.ArchiveRecording(session.Id, [], (staging, _) =>
            {
                var wav = Path.Combine(staging, "audio.wav");
                using var writer = new Pcm16WavWriter(wav);
                writer.Write(new float[128]);
                return wav;
            });
            Assert.Equal(expected, Path.GetFileName(archive));
            store.SetHasAudio(session.Id, true);

            store.SetNotes(session.Id, new MeetingNotes { Title = "评审", Final = true });
            var generated = Path.Combine(folder, $"评审_{localDate}.wav");
            Assert.False(File.Exists(archive));
            Assert.True(File.Exists(generated));

            var occupied = Path.Combine(folder, $"评审 1月2日_{localDate}.wav");
            File.WriteAllText(occupied, "Keep me");
            store.Rename(session.Id, "评审 1月2日");
            var renamed = Path.Combine(folder, $"评审 1月2日_{localDate} (2).wav");
            Assert.False(File.Exists(generated));
            Assert.Equal("Keep me", File.ReadAllText(occupied));
            Assert.Equal(new[] { legacy, renamed }, AudioArchive.FindAudioFiles(folder));

            // Retention uses each recording's age, not the playback order.
            File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow.AddDays(-40));
            Assert.Equal(1, AudioArchive.PruneExpired(store, 30));
            Assert.False(File.Exists(legacy));
            Assert.True(store.Snapshot(session.Id)!.HasAudio);
            Assert.Equal(renamed, AudioArchive.FindAudioFile(folder));
        }
        finally { root.Delete(recursive: true); }
    }
}
