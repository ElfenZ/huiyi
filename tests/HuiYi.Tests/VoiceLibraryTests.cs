using Xunit;

namespace HuiYi.Tests;

public sealed class VoiceLibraryTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"huiyi-voice-{Guid.NewGuid():N}.json");

    [Fact]
    public void RenameDetectsDuplicateAndMergePersistsTargetWithCombinedSamples()
    {
        var path = TempPath();
        try
        {
            var library = new VoiceLibrary(path);
            var from = library.Enroll("源", [1, 0])!;
            var target = library.Enroll("目标", [0, 1])!;
            library.Enroll("目标", [0, 1]);
            Assert.Equal(VoiceRenameResult.DuplicateName, library.RenameWithResult(from.Id, " 目标 ", out var duplicate));
            Assert.Equal(target.Id, duplicate);
            Assert.Equal(2, library.Count);
            Assert.True(library.Merge(from.Id, target.Id));
            var merged = Assert.Single(new VoiceLibrary(path).Profiles);
            Assert.Equal(target.Id, merged.Id);
            Assert.Equal("目标", merged.Name);
            Assert.Equal(3, merged.Samples);
            Assert.Equal(1f / MathF.Sqrt(5), merged.Embedding[0], 5);
            Assert.Equal(2f / MathF.Sqrt(5), merged.Embedding[1], 5);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Enroll_And_Match_ReturnsEnrolledSpeaker_AndPersistsAcrossReload()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var aliceVec = new float[] { 1f, 0f, 0f, 0f };
            var bobVec = new float[] { 0f, 1f, 0f, 0f };

            Assert.NotNull(lib.Enroll("Alice", aliceVec));
            Assert.NotNull(lib.Enroll("Bob", bobVec));
            Assert.Equal(2, lib.Count);
            Assert.True(lib.HasName("alice"));

            // Reload from disk and verify match accuracy and ambiguity rejection.
            var reloaded = new VoiceLibrary(path);
            Assert.Equal(2, reloaded.Count);

            var nearAlice = new float[] { 0.96f, 0.1f, 0.05f, 0f };
            var hit = reloaded.Match(nearAlice);
            Assert.NotNull(hit);
            Assert.Equal("Alice", hit!.Name);

            // Ambiguous midpoint between Alice and Bob must not falsely match.
            var ambiguous = new float[] { 0.71f, 0.70f, 0f, 0f };
            Assert.Null(reloaded.Match(ambiguous));

            // Orthogonal unknown voice must not match.
            var stranger = new float[] { 0f, 0f, 1f, 0f };
            Assert.Null(reloaded.Match(stranger));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Enroll_SameName_MergesRunningAverage_AndIncrementsSamples()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var p1 = lib.Enroll("张三", [1f, 0f, 0f]);
            var p2 = lib.Enroll("张三", [0.8f, 0.6f, 0f]);

            Assert.NotNull(p1);
            Assert.NotNull(p2);
            Assert.Equal(1, lib.Count);
            Assert.Equal(2, p2!.Samples);

            // Merged centroid should be normalized (unit length ~1.0).
            var normSq = p2.Embedding.Sum(x => (double)x * x);
            Assert.InRange(normSq, 0.999, 1.001);

            Assert.True(lib.Remove(p2.Id));
            Assert.Equal(0, lib.Count);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Rename_KeepsIdentityAndLearnedVoice_AndSyncUsesNewLabel()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            lib.Enroll("Alice", [1f, 0f, 0f]);
            var before = lib.Enroll("Alice", [0.8f, 0.6f, 0f])!;
            before.UpdatedAt = DateTime.UtcNow.AddDays(-1);
            lib.ApplySynced([before]);
            var changes = 0;
            lib.Changed += () => changes++;

            Assert.Equal(VoiceRenameResult.Saved, lib.RenameWithResult(before.Id, " Alice "));
            Assert.Equal(0, changes);
            Assert.Equal(VoiceRenameResult.Saved, lib.RenameWithResult(before.Id, " ALICE "));
            Assert.Equal(1, changes);
            var originalUtterance = new float[] { 1f, 0f, 0f };
            var hit = Assert.IsType<VoiceProfile>(lib.Match(originalUtterance));
            Assert.Equal("ALICE", hit.Name);
            Assert.Equal(before.Id, hit.Id);
            Assert.Equal(before.Samples, hit.Samples);
            Assert.Equal(before.Embedding, hit.Embedding);
            Assert.True(hit.UpdatedAt > before.UpdatedAt);

            var reloaded = Assert.IsType<VoiceProfile>(new VoiceLibrary(path).Match(originalUtterance));
            Assert.Equal(hit.Name, reloaded.Name);
            Assert.Equal(hit.Id, reloaded.Id);
            Assert.Equal(hit.Samples, reloaded.Samples);
            Assert.Equal(hit.Embedding, reloaded.Embedding);

            var merged = HuiYi.Sync.SyncEngine.MergeVoices(new() { Profiles = lib.ExportSnapshot() },
                new() { Profiles = [before] }, true, false);
            Assert.Equal("ALICE", Assert.Single(merged.Profiles).Name);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rename_RejectsBlankAndOtherProfilesName_WithoutWriting()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var alice = lib.Enroll("Alice", [1f, 0f])!;
            var bob = lib.Enroll("Bob", [0f, 1f])!;
            var original = File.ReadAllText(path);
            var changes = 0;
            lib.Changed += () => changes++;

            Assert.Equal(VoiceRenameResult.EmptyName, lib.RenameWithResult(alice.Id, " \t "));
            Assert.Equal(VoiceRenameResult.DuplicateName, lib.RenameWithResult(alice.Id, " bOB "));
            Assert.Equal(VoiceRenameResult.NotFound, lib.RenameWithResult("missing", "Carol"));
            Assert.Equal(0, changes);
            Assert.Equal(original, File.ReadAllText(path));
            Assert.Equal(alice.Id, lib.Match([1f, 0f])?.Id);
            Assert.Equal(bob.Id, lib.Match([0f, 1f])?.Id);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Rename_WhenSavingFails_KeepsOldNameAndDoesNotNotify()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var original = lib.Enroll("Alice", [1f, 0f])!;
            var changes = 0;
            lib.Changed += () => changes++;
            // A directory occupying the temp path makes saving fail without touching the current file.
            Directory.CreateDirectory(path + ".tmp");
            Assert.Equal(VoiceRenameResult.SaveFailed, lib.RenameWithResult(original.Id, "Annie"));
            Assert.Equal(0, changes);
            var hit = Assert.IsType<VoiceProfile>(lib.Match([1f, 0f]));
            Assert.Equal(original.Name, hit.Name);
            Assert.Equal(original.UpdatedAt, hit.UpdatedAt);
            Assert.Equal(original.Name, Assert.Single(new VoiceLibrary(path).Profiles).Name);
        }
        finally
        {
            if (Directory.Exists(path + ".tmp")) Directory.Delete(path + ".tmp");
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(3, 4, true, true)]
    [InlineData(90, 60, true, true)]
    [InlineData(3, 4, true, false)]
    [InlineData(3, 4, false, true)]
    public void Merge_WeightsBothCentroidsAndKeepsTargetIdentity(int a, int b, bool sourceCentered, bool targetCentered)
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var from = new VoiceProfile { Id = "from", Name = "Alice", Samples = a, Embedding = [1f, 0f],
                Centered = sourceCentered ? [0f, 1f] : null, CenteredSamples = sourceCentered ? a - 1 : null };
            var into = new VoiceProfile { Id = "into", Name = "Bob", Samples = b, Embedding = [0f, 1f],
                Centered = targetCentered ? [1f, 0f] : null, CenteredSamples = targetCentered ? b - 1 : null };
            lib.ApplySynced([from, into]);
            var changes = 0;
            lib.Changed += () => changes++;

            Assert.True(lib.Merge(from.Id, into.Id));
            Assert.False(lib.Merge(from.Id, into.Id));
            Assert.Equal(1, changes);
            Assert.Equal(1, lib.Count);
            var saved = Assert.Single(new VoiceLibrary(path).Profiles);
            Assert.Equal(into.Id, saved.Id);
            Assert.Equal(into.Name, saved.Name);
            Assert.Equal(Math.Min(a + b, 100), saved.Samples);
            Assert.Equal(VoiceLibrary.Normalize([Math.Min(a, 10), Math.Min(b, 10)]), saved.Embedding);
            if (sourceCentered && targetCentered)
            {
                Assert.Equal(Math.Min(a + b - 2, 100), saved.CenteredSamples);
                Assert.Equal(VoiceLibrary.Normalize([Math.Min(b - 1, 10), Math.Min(a - 1, 10)]), saved.Centered);
            }
            else
            {
                var profile = sourceCentered ? from : into;
                Assert.Equal(profile.CenteredSamples, saved.CenteredSamples);
                Assert.Equal(profile.Centered, saved.Centered);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Merge_WhenSavingFails_KeepsBothProfilesAndDoesNotNotify()
    {
        var path = TempPath();
        try
        {
            var lib = new VoiceLibrary(path);
            var from = lib.Enroll("Alice", [1f, 0f], [0f, 1f])!;
            var into = lib.Enroll("Bob", [0f, 1f])!;
            var before = File.ReadAllText(path);
            var changes = 0;
            lib.Changed += () => changes++;
            Directory.CreateDirectory(path + ".tmp");

            Assert.False(lib.Merge(from.Id, into.Id));
            Assert.Equal(0, changes);
            Assert.Equal(2, lib.Count);
            Assert.Equal(from.Id, lib.Match([1f, 0f])?.Id);
            Assert.Equal(into.Id, lib.Match([0f, 1f])?.Id);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            if (Directory.Exists(path + ".tmp")) Directory.Delete(path + ".tmp");
            File.Delete(path);
        }
    }

    [Fact]
    public void SessionStore_PersistsVoiceVectors()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"huiyi-store-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "1", T = 1, Speaker = "them", Src = "Hello", Voice = 0 }));
            store.SetVoiceVector(s.Id, 0, [3f, 4f, 0f]);
            store.End();

            var reloaded = new SessionStore(dir);
            var loaded = reloaded.Snapshot(s.Id);
            Assert.NotNull(loaded?.VoiceVectors);
            Assert.True(loaded!.VoiceVectors!.TryGetValue("0", out var vec));
            Assert.Equal(3, vec!.Length);
            Assert.InRange(vec[0], 0.59f, 0.61f);
            Assert.InRange(vec[1], 0.79f, 0.81f);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SyncMergeVoices_MergesTwoDevices_AndRespectsTombstones()
    {
        var path = TempPath();
        try
        {
            var t1 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var t2 = t1.AddMinutes(5);
            var local = new HuiYi.Sync.SyncVoicesPayload
            {
                Profiles =
                [
                    new VoiceProfile { Id = "v1", Name = "Alice", Embedding = [1f, 0f], Samples = 1, UpdatedAt = t1 },
                    new VoiceProfile { Id = "v2", Name = "Bob", Embedding = [0f, 1f], Samples = 2, UpdatedAt = t2 },
                ],
                DeletedIds = new Dictionary<string, DateTime>(StringComparer.Ordinal) { ["v3"] = t2 },
            };
            var remote = new HuiYi.Sync.SyncVoicesPayload
            {
                Profiles =
                [
                    new VoiceProfile { Id = "v1", Name = "Alice", Embedding = [0.9f, 0.1f], Samples = 3, UpdatedAt = t2 },
                    new VoiceProfile { Id = "v3", Name = "DeletedUser", Embedding = [1f, 0f], Samples = 1, UpdatedAt = t1 },
                    new VoiceProfile { Id = "v4", Name = "Carol", Embedding = [0.5f, 0.5f], Samples = 1, UpdatedAt = t2 },
                ],
            };

            var merged = HuiYi.Sync.SyncEngine.MergeVoices(local, remote, true, true);
            Assert.Equal(3, merged.Profiles.Count);
            Assert.DoesNotContain(merged.Profiles, p => p.Id == "v3");
            Assert.Equal(3, merged.Profiles.Single(p => p.Id == "v1").Samples);
            Assert.Contains(merged.Profiles, p => p.Name == "Bob");
            Assert.Contains(merged.Profiles, p => p.Name == "Carol");

            var lib = new VoiceLibrary(path);
            lib.ApplySynced(merged.Profiles);
            Assert.Equal(3, lib.Count);
            Assert.Equal(3, lib.ExportSnapshot().Count);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
