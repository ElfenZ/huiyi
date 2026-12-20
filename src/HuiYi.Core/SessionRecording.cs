namespace HuiYi;

public sealed partial class SessionStore
{
    /// Encode with the platform's existing filenames, then publish under the meeting's current title.
    /// Staging keeps incomplete files out of playback and avoids overwriting older recordings.
    public string? ArchiveRecording(string id, string?[] tracks, Func<string, string?[], string?> encode)
    {
        var staging = Path.Combine(root, $".recording-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var encoded = encode(staging, tracks);
            if (encoded == null) return null;
            lock (gate)
            {
                var folder = Folder(id);
                if (Get(id) is not { } session || !Directory.Exists(folder)) return null;
                var target = AudioArchive.AvailableTitledFile(folder, session.SuggestedFileName(Path.GetExtension(encoded)));
                File.Move(encoded, target);
                return target;
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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
