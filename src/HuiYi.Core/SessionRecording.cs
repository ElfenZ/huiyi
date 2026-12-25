namespace HuiYi;

public sealed partial class SessionStore
{
    private readonly object audioSaveGate = new();
    private readonly object recordingFileGate = new();
    private readonly HashSet<Task> audioSaves = [];
    private readonly HashSet<string> redoTracks = [];
    private bool discardingRedoTracks;

    internal enum RecordingTitleStage { New, WaitingForArchive, Running, Retry }
    internal sealed class RecordingTitleMove(string title)
    {
        internal string Title { get; } = title;
        internal RecordingTitleStage Stage { get; set; }
    }

    /// The Windows details window runs the move between unloading and reopening its player.
    /// Its dispatcher may queue the action; recording workers must not block waiting for it.
    public Action<string, Action>? WithRecordingReleased { get; set; }

    public void RetryRecordingTitle(string id) => QueueRecordingTitleMove(id, RecordingTitleStage.Retry);

    private void QueueRecordingTitleMove(string id, RecordingTitleStage stage)
    {
        Session owner;
        RecordingTitleMove change;
        lock (gate)
        {
            if (Get(id) is not { UsesNotesTitle: true, PendingRecordingTitle: { } pending } session || pending.Stage != stage)
                return;
            owner = session;
            change = pending;
            change.Stage = RecordingTitleStage.Running;
        }

        bool Finish(AudioArchive.TitleMove result)
        {
            lock (gate)
            {
                if (owner.PendingRecordingTitle != change) return false;
                if (result == AudioArchive.TitleMove.NoArchive && stage == RecordingTitleStage.New)
                {
                    change.Stage = RecordingTitleStage.WaitingForArchive;
                    // SetHasAudio may already have arrived while this move was running.
                    return owner.HasAudio;
                }
                if (result == AudioArchive.TitleMove.Busy && stage != RecordingTitleStage.Retry)
                    change.Stage = RecordingTitleStage.Retry;
                else
                    owner.PendingRecordingTitle = null;
                return false;
            }
        }

        void Move()
        {
            bool published;
            lock (recordingFileGate)
            {
                DateTime startedAt;
                lock (gate)
                {
                    if (Get(id) != owner || owner.PendingRecordingTitle != change || !owner.UsesNotesTitle) return;
                    startedAt = owner.StartedAt;
                }
                published = Finish(AudioArchive.TryApplyTitle(Folder(id), startedAt, change.Title));
            }
            if (published) QueueRecordingTitleMove(id, RecordingTitleStage.WaitingForArchive);
        }

        try
        {
            if (WithRecordingReleased is { } coordinate) coordinate(id, Move);
            else Move();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Finish(AudioArchive.TitleMove.Finished);
            AudioArchive.LogTitleMoveFailure(e);
        }
    }

    internal Task TrackRecordingSave(Func<Task> save) => TrackRecordingSave(Task.Run(save));

    internal Task TrackRecordingSave(Task task)
    {
        lock (audioSaveGate) audioSaves.Add(task);
        _ = task.ContinueWith(_ => { lock (audioSaveGate) audioSaves.Remove(task); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// Includes completed meetings whose listener has already been replaced. Does not wait for speaker correction.
    public Task WaitRecordingSavesAsync() => WaitRecordingSavesAsync(CancellationToken.None);

    /// Cancels the wait, not the saves themselves.
    public async Task WaitRecordingSavesAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] active;
            lock (audioSaveGate) active = [.. audioSaves];
            if (active.Length == 0) return;
            try { await Task.WhenAll(active).WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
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

    /// Alias kept for callers using PR #73's name.
    public string? ArchiveRecording(string id, string?[] tracks, Func<string, string?[], string?> encode) =>
        WriteRecordingArchive(id, tracks, encode, ArchivePublication.Titled);

    /// Stage the archive outside the meeting folder, then publish only for a still-existing meeting.
    public string? WriteRecordingArchive(string id, string?[] tracks, Func<string, string?[], string?> create) =>
        WriteRecordingArchive(id, tracks, create, ArchivePublication.Primary);

    /// Android normally replaces a lone fixed-name WAV. Preserve all recordings once a titled archive exists.
    public string? WriteAndroidWavArchive(string id, string?[] tracks) =>
        WriteRecordingArchive(id, tracks, MixPlaybackWav, ArchivePublication.AndroidWav);

    private enum ArchivePublication { Primary, Titled, AndroidWav, FallbackWav }

    private string? WriteRecordingArchive(string id, string?[] tracks, Func<string, string?[], string?> create, ArchivePublication publication)
    {
        var source = tracks.FirstOrDefault(p => p != null);
        if (source == null && publication != ArchivePublication.Titled) return null;
        var stagingRoot = source != null && Path.GetDirectoryName(source) is { Length: > 0 } parent ? parent : root;
        var staging = Path.Combine(stagingRoot, $"archive-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(staging);
            var produced = create(staging, tracks);
            if (string.IsNullOrEmpty(produced) || !AudioArchive.IsFixedName(Path.GetFileName(produced)) ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(produced)), Path.GetFullPath(staging), StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(produced) || new FileInfo(produced).Length <= 44) return null;
            lock (recordingFileGate)
            lock (gate)
            {
                var folder = Folder(id);
                if (!sessions.Any(s => s.Id == id) || !Directory.Exists(folder)) return null;
                var entries = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var archives = entries.OfType<string>().Where(name => AudioArchive.IsArchiveName(name)
                    && File.Exists(Path.Combine(folder, name))).ToArray();
                if (publication == ArchivePublication.Primary && archives.Length != 0) return null;
                if (publication == ArchivePublication.Titled && Get(id) is { } session)
                {
                    var titled = AudioArchive.AvailableTitledFile(folder, session.StartedAt, session.DisplayTitle, Path.GetExtension(produced));
                    File.Move(produced, titled);
                    return titled;
                }
                var overwrite = publication == ArchivePublication.AndroidWav && archives is [var previous]
                    && string.Equals(previous, "audio.wav", StringComparison.OrdinalIgnoreCase);
                var name = Path.GetFileName(produced);
                if (publication != ArchivePublication.Primary && !overwrite)
                {
                    for (var n = 2; entries.Contains(name); n++) name = AudioArchive.ContinuationWavName(n);
                }
                var output = Path.Combine(folder, name);
                File.Move(produced, output, overwrite);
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

    internal string? KeepFallbackRecording(string id, string?[] tracks) =>
        WriteRecordingArchive(id, tracks, MixPlaybackWav, ArchivePublication.FallbackWav);

    private static string? MixPlaybackWav(string folder, string?[] tracks)
    {
        var wav = Path.Combine(folder, "audio.wav");
        return AudioArchive.MixWavsToMonoPcm16(tracks, wav) ? wav : null;
    }
    // Only rename a single recording that matches the previous suggestion. Legacy fixed names,
    // custom filenames and ambiguous sets of recordings keep their current names.
    private void RenameRecording(Session session, string previousTitle)
    {
        if (session.DisplayTitle == previousTitle) return;
        try
        {
            var folder = Folder(session.Id);
            var paths = AudioArchive.FindAudioFiles(folder).Where(path => MeetingFileName.MatchesSuggestion(
                Path.GetFileName(path), MeetingFileName.Create(session.StartedAt, previousTitle, Path.GetExtension(path))))
                .Take(2).ToArray();
            if (paths is not [var path]) return;
            var suggested = session.SuggestedFileName(Path.GetExtension(path));
            if (MeetingFileName.MatchesSuggestion(Path.GetFileName(path), suggested)) return;
            File.Move(path, AudioArchive.AvailableTitledFile(folder, suggested));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A player or another program may hold the file open. Keep it playable at its old path.
            Log.Debug($"audio: recording rename skipped ({e.GetType().Name})");
        }
    }
}
