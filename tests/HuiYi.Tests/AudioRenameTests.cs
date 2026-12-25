using Xunit;

namespace HuiYi.Tests;

public sealed class AudioRenameTests
{
    [Fact]
    public void RenamesWithoutChangingBytesIsIdempotentAndCanRollBack()
    {
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            var dir = parent.CreateSubdirectory("data").FullName;
            var store = new SessionStore(Path.Combine(dir, "Sessions"));
            var meeting = store.Begin();
            var local = new DateTime(2026, 12, 7, 0, 30, 0, DateTimeKind.Local);
            store.Mutate(meeting.Id, s =>
            {
                s.Title = "  Team<?>/ Review.  ";
                s.StartedAt = local.ToUniversalTime();
                s.Lines.Add(new() { Id = "line", T = 0, Speaker = "them", Src = "test" });
            });
            store.End();
            var folder = store.SessionFolder(meeting.Id);
            var original = Path.Combine(folder, "audio.m4a");
            var contents = Enumerable.Range(1, 200).Select(i => (byte)i).ToArray();
            File.WriteAllBytes(original, contents);
            Directory.CreateDirectory(Path.Combine(folder, "Team Review_2026-12-07.m4a"));
            var sessionJson = File.ReadAllText(Path.Combine(folder, "session.json"));
            var plan = AudioRename.Scan(dir);
            var entry = Assert.Single(plan.Entries);
            Assert.Equal("Team Review_2026-12-07 (2).m4a", entry.To);
            Assert.True(File.Exists(original));
            Assert.Single(parent.GetFileSystemInfos());
            var map = AudioRename.WritePlan(plan);
            Assert.Equal(parent.FullName, Path.GetDirectoryName(map));
            Assert.Equal(1, AudioRename.Move(plan, dir));
            Assert.Equal(contents, File.ReadAllBytes(AudioArchive.FindAudioFile(folder)!));
            Assert.Null(AudioArchive.OpenMatching(folder, new(original, entry.Length, new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc), default)));
            Assert.Empty(AudioRename.Scan(dir).Entries);
            Assert.Equal(1, AudioRename.Move(AudioRename.ReadPlan(map), dir, rollback: true));
            Assert.Equal(0, AudioRename.Move(AudioRename.ReadPlan(map), dir, rollback: true));
            Assert.Equal(contents, File.ReadAllBytes(original));
            Assert.Equal(sessionJson, File.ReadAllText(Path.Combine(folder, "session.json")));
        }
        finally { parent.Delete(recursive: true); }
    }

    [Fact]
    public void TitledNameLimitsLengthWithoutSplittingSurrogates()
    {
        var local = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Local);
        var prefix = new string('会', 74);
        var name = Path.GetFileName(AudioArchive.AvailableTitledFile(Path.GetTempPath(), local, prefix + "🎤", ".opus"));
        Assert.Equal($"{prefix}_2026-12-07.opus", name);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(MeetingFileName.Numbered(name, 2)) <= 255);
    }
}
