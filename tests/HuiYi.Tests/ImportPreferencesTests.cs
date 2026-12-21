using System.Text.Json;

namespace HuiYi.Tests;

[CollectionDefinition("Import settings path", DisableParallelization = true)]
public sealed class ImportSettingsPathCollection { }

/// 导入音视频: the group the meeting joins, and the two choices each successful import remembers.
[Collection("Import settings path")]
public sealed class ImportPreferencesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-import-prefs-" + Guid.NewGuid().ToString("N"));
    private readonly string originalRoaming;

    public ImportPreferencesTests()
    {
        originalRoaming = Paths.Roaming;
        Directory.CreateDirectory(root);
    }

    [Fact]
    public void ArchiveEchoIsOnByDefaultAndCanBeTurnedOffPersistently()
    {
        Paths.Roaming = Path.Combine(root, "roaming");
        Directory.CreateDirectory(Paths.Roaming);
        File.WriteAllText(Path.Combine(Paths.Roaming, "settings.json"), "{\"keepAudio\":true}");
        var settings = AppSettings.Load();
        Assert.True(settings.ReduceArchiveEcho);
        settings.ReduceArchiveEcho = false;
        Assert.True(settings.TrySave());
        var loaded = AppSettings.Load();
        Assert.False(loaded.ReduceArchiveEcho);
        Assert.True(loaded.KeepAudio);
    }

    [Fact]
    public void AnOlderSettingsFileStartsWithTheImportDefaults()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{\"includeNewMeetingsInTodoCenter\":true}", Json.Options)!;
        Assert.False(settings.ImportIncludeInTodoCenter);
        Assert.True(settings.ImportKeepAudio);
        Assert.Equal(new AppSettings.ImportChoices(false, true), AppSettings.ImportChoices.Default);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RememberedImportChoicesSurviveARestartAndLeaveTheLiveMeetingPreferenceAlone(bool todo, bool audio)
    {
        Paths.Roaming = Path.Combine(root, "roaming");
        var settings = new AppSettings
        {
            IncludeNewMeetingsInTodoCenter = !todo,
            ImportIncludeInTodoCenter = !todo,
            ImportKeepAudio = !audio,
        };
        Assert.True(settings.TryRememberImportChoices(new AppSettings.ImportChoices(todo, audio)));
        var loaded = AppSettings.Load();
        Assert.Equal(todo, loaded.ImportIncludeInTodoCenter);
        Assert.Equal(audio, loaded.ImportKeepAudio);
        Assert.Equal(!todo, loaded.IncludeNewMeetingsInTodoCenter);
    }

    [Fact]
    public void AFailedPreferenceWriteKeepsTheValuesARestartWillShow()
    {
        var roaming = Paths.Roaming = Path.Combine(root, "roaming");
        var settings = new AppSettings();
        Assert.True(settings.TryRememberImportChoices(new AppSettings.ImportChoices(true, false)));
        // A file where the data folder should be: creating the folder and the temporary file both fail.
        var blocked = Path.Combine(root, "blocked");
        File.WriteAllText(blocked, "not a folder");
        Paths.Roaming = blocked;
        Assert.False(settings.TryRememberImportChoices(AppSettings.ImportChoices.Default));
        Assert.True(settings.ImportIncludeInTodoCenter);
        Assert.False(settings.ImportKeepAudio);
        Paths.Roaming = roaming;
        var loaded = AppSettings.Load();
        Assert.Equal(settings.ImportIncludeInTodoCenter, loaded.ImportIncludeInTodoCenter);
        Assert.Equal(settings.ImportKeepAudio, loaded.ImportKeepAudio);
    }

    [Fact]
    public void AnImportedMeetingJoinsTheChosenGroupAndKeepsItsTodoChoice()
    {
        var folder = Path.Combine(root, "sessions");
        var store = new SessionStore(folder);
        var group = store.CreateGroup("客户周会");
        var start = DateTime.UtcNow;
        var id = store.Import(new Session
        {
            Title = "Imported clip", StartedAt = start, EndedAt = start.AddMinutes(5), IncludeInTodoCenter = true,
            Lines = [new() { Id = "line", T = 0, End = 3, Src = "Hello" }],
        }, group.Id);
        Assert.Equal(group.Id, store.GroupOf(id));
        Assert.True(store.Get(id)!.IncludeInTodoCenter);
        // The group is part of the same save as the meeting, so a reload still finds it there.
        var reloaded = new SessionStore(folder);
        Assert.Equal(group.Id, reloaded.GroupOf(id));
        Assert.True(reloaded.Get(id)!.IncludeInTodoCenter);
    }

    [Fact]
    public void AnInFlightImportKeepsItsProjectAndSavesArchivedWhenTheGroupCloses()
    {
        var folder = Path.Combine(root, "sessions");
        var store = new SessionStore(folder);
        var group = store.CreateGroup("客户周会");
        var target = store.BeginMediaImport(group.Id);
        store.SetGroupArchived(group.Id, true);
        Assert.Throws<GroupArchivedException>(() => store.BeginMediaImport(group.Id));
        var start = DateTime.UtcNow;
        var (id, archived) = target.Save(new Session
        {
            Title = "Completed import", StartedAt = start, EndedAt = start.AddMinutes(1), IncludeInTodoCenter = true,
            Lines = [new() { Id = "line", Src = "Already transcribed" }],
        });
        Assert.True(archived);
        var reloaded = new SessionStore(folder);
        Assert.Equal(group.Id, reloaded.GroupOf(id));
        Assert.True(reloaded.IsArchived(id));
        Assert.Equal("Already transcribed", Assert.Single(Assert.Single(reloaded.All).Lines).Src);
    }

    [Fact]
    public void AnImportIntoAGroupDeletedMeanwhileSavesNothing()
    {
        var folder = Path.Combine(root, "sessions");
        var store = new SessionStore(folder);
        var group = store.CreateGroup("临时项目");
        store.DeleteGroup(group.Id);
        var start = DateTime.UtcNow;
        Assert.Throws<ImportGroupMissingException>(() => store.Import(new Session
        {
            Title = "Imported clip", StartedAt = start, EndedAt = start.AddMinutes(1),
            Lines = [new() { Id = "line", T = 0, End = 1, Src = "Hello" }],
        }, group.Id));
        Assert.Empty(store.All);
        Assert.Empty(Directory.GetDirectories(folder));
    }

    [Fact]
    public void AFailedGroupWriteNeverPublishesAnUngroupedImport()
    {
        var folder = Path.Combine(root, "sessions");
        var store = new SessionStore(folder);
        var group = store.CreateGroup("客户周会");
        var blocker = Path.Combine(folder, "organization.json.tmp");
        Directory.CreateDirectory(blocker);
        var start = DateTime.UtcNow;
        var error = Record.Exception(() => store.Import(new Session
        {
            Title = "Imported clip", StartedAt = start, EndedAt = start.AddMinutes(1),
            Lines = [new() { Id = "line", T = 0, End = 1, Src = "Hello" }],
        }, group.Id));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Empty(store.All);
        Assert.Empty(new SessionStore(folder).All);
        Directory.Delete(blocker);
        Assert.Empty(Directory.GetDirectories(folder));
    }

    public void Dispose()
    {
        Paths.Roaming = originalRoaming;
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
