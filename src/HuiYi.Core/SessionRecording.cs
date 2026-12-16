namespace HuiYi;

public sealed partial class SessionStore
{
    private readonly object audioSaveGate = new();
    private readonly HashSet<Task> audioSaves = [];
    private readonly HashSet<string> redoTracks = [];
    private bool discardingRedoTracks;

    internal Task TrackRecordingSave(Func<Task> save) => TrackRecordingSave(Task.Run(save));

    internal Task TrackRecordingSave(Task task)
    {
        lock (audioSaveGate) audioSaves.Add(task);
        _ = task.ContinueWith(_ => { lock (audioSaveGate) audioSaves.Remove(task); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// Includes completed meetings whose listener has already been replaced. Does not wait for speaker correction.
    public async Task WaitRecordingSavesAsync()
    {
        while (true)
        {
            Task[] active;
            lock (audioSaveGate) active = [.. audioSaves];
            if (active.Length == 0) return;
            try { await Task.WhenAll(active).ConfigureAwait(false); }
            catch (Exception e) { Log.Debug($"audio: saving failed ({e.GetType().Name})"); }
        }
    }

    internal bool RetainRedoTracks(string?[] tracks)
    {
        lock (audioSaveGate)
        {
            if (discardingRedoTracks) return false;
            foreach (var path in tracks) if (path != null) redoTracks.Add(path);
            return true;
        }
    }

    internal void DeleteRecordingTracks(string?[] tracks)
    {
        foreach (var path in tracks)
        {
            if (path == null) continue;
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Log.Debug($"audio: temporary track cleanup failed ({e.GetType().Name})"); }
            lock (audioSaveGate) redoTracks.Remove(path);
        }
    }

    /// At exit, remove temporary sources without waiting for the correction using them.
    public void DiscardRedoTracks()
    {
        string[] paths;
        lock (audioSaveGate)
        {
            discardingRedoTracks = true;
            paths = [.. redoTracks];
        }
        DeleteRecordingTracks(paths);
    }

    /// Stage the single archive outside the meeting folder, then publish only for a still-existing meeting.
    public string? WriteRecordingArchive(string id, string?[] tracks, Func<string, string?[], string?> create)
    {
        var source = tracks.FirstOrDefault(p => p != null);
        if (source == null) return null;
        var staging = Path.Combine(Path.GetDirectoryName(source)!, $"archive-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(staging);
            var produced = create(staging, tracks);
            if (string.IsNullOrEmpty(produced) || !AudioArchive.IsFixedName(Path.GetFileName(produced)) ||
                !File.Exists(produced) || new FileInfo(produced).Length <= 44) return null;
            lock (gate)
            {
                if (!sessions.Any(s => s.Id == id) || !Directory.Exists(Folder(id))) return null;
                var output = Path.Combine(Folder(id), Path.GetFileName(produced));
                File.Move(produced, output, overwrite: false);
                return output;
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Log.Debug($"audio: archive staging cleanup failed ({e.GetType().Name})"); }
        }
    }

    // The confirmation covers the files observed before opening the dialog. Publication and
    // revalidation share the store lock, so a new or replaced archive is never silently deleted.
    public AudioArchive.Identity[] ReviewRecordingDeletion(string id)
    {
        lock (gate) return RecordingIdentities(id);
    }

    public bool DeleteReviewedRecording(string id, IReadOnlyList<AudioArchive.Identity> reviewed)
    {
        Action? notify;
        lock (gate)
        {
            if (!sessions.Any(s => s.Id == id) || !RecordingIdentities(id).SequenceEqual(reviewed)) return false;
            foreach (var file in reviewed)
            {
                try { File.Delete(file.Path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Log.Debug($"audio: reviewed deletion failed ({e.GetType().Name})"); }
            }
            var hasAudio = AudioArchive.FindAudioFile(Folder(id)) != null;
            notify = MutateDeferred(id, session => session.HasAudio = hasAudio);
        }
        notify?.Invoke();
        return true;
    }

    private AudioArchive.Identity[] RecordingIdentities(string id) => AudioArchive.FindAudioFiles(Folder(id))
        .Select(path => new FileInfo(path)).Where(file => file.Exists)
        .Select(file => new AudioArchive.Identity(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc))
        .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();

    internal string? KeepFallbackRecording(string id, string?[] tracks) => WriteRecordingArchive(id, tracks, (dir, inputs) =>
    {
        var wav = Path.Combine(dir, "audio.wav");
        return AudioArchive.MixWavsToMonoPcm16(inputs, wav) ? wav : null;
    });
}
