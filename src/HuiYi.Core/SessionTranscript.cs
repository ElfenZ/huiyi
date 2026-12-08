using System.Text.Json;

namespace HuiYi;

public sealed partial class SessionStore
{
    // Stored only by the local store; sync and ordinary exports serialize Session without this metadata.
    internal sealed record TranscriptState(Guid Revision, Guid? Backup, bool NotesStale, Dictionary<int, string>? NotesNames = null);
    private sealed record TranscriptData(List<TranscriptLine> Lines, Dictionary<string, string>? Names,
        Dictionary<string, VoiceGuess>? Guesses, Dictionary<string, float[]>? Vectors);

    public sealed class TranscriptPreview
    {
        internal Session Owner { get; }
        internal Guid Revision { get; }
        internal string Original { get; }
        public Session Meeting { get; }
        internal TranscriptPreview(Session owner, Guid revision, string original, Session meeting) =>
            (Owner, Revision, Original, Meeting) = (owner, revision, original, meeting);
    }

    public enum TranscriptChange { Success, Conflict, SyncEnabled, NoRecording, Empty, NoBackup, SaveFailed }

    private static TranscriptData TranscriptOf(Session s) => new(s.Lines, s.VoiceNames, s.VoiceGuesses, s.VoiceVectors);
    private static string TranscriptJson(Session s) => JsonSerializer.Serialize(TranscriptOf(s), Json.Options);
    private static void PutTranscript(Session s, TranscriptData data) =>
        (s.Lines, s.VoiceNames, s.VoiceGuesses, s.VoiceVectors) = (data.Lines, data.Names, data.Guesses, data.Vectors);

    public TranscriptPreview? PreviewTranscript(string id)
    {
        lock (gate)
        {
            if (Get(id) is not { EndedAt: not null } s || LiveId == id) return null;
            return new(s, s.LocalTranscript?.Revision ?? Guid.Empty, TranscriptJson(s), Snapshot(id)!);
        }
    }

    internal static bool SameTranscript(Session a, Session b) => a.Lines.Count == b.Lines.Count && a.Lines.Zip(b.Lines)
        .All(pair => pair.First.Id == pair.Second.Id && pair.First.Src == pair.Second.Src
            && pair.First.T == pair.Second.T && pair.First.End == pair.Second.End
            && pair.First.Speaker == pair.Second.Speaker && pair.First.Voice == pair.Second.Voice);

    internal static void PreserveLocalTranscript(Session destination, Session current)
    {
        if (!SameTranscript(destination, current))
        {
            PutTranscript(destination, TranscriptOf(current));
            destination.Notes = current.Notes;
        }
        else if (current.LocalTranscript?.NotesStale == true)
            destination.Notes = current.Notes;
        destination.LocalTranscript = current.LocalTranscript;
    }

    public bool IsCurrentTranscript(TranscriptPreview expected)
    {
        lock (gate) return MatchTranscript(expected) != null;
    }

    private Session? MatchTranscript(TranscriptPreview expected) =>
        Get(expected.Owner.Id) is { EndedAt: not null } s && LiveId != s.Id && ReferenceEquals(s, expected.Owner)
            && (s.LocalTranscript?.Revision ?? Guid.Empty) == expected.Revision && TranscriptJson(s) == expected.Original ? s : null;

    public bool CanRestoreTranscript(string id) { lock (gate) return Get(id)?.LocalTranscript?.Backup != null; }
    public bool NotesUseOldTranscript(string id) { lock (gate) return Get(id) is { Notes: { IsEmpty: false }, LocalTranscript.NotesStale: true }; }

    public TranscriptChange ChangeTranscript(TranscriptPreview expected, Session? replacement,
        Func<bool> syncBlocked, AudioArchive.Identity? archive = null)
    {
        TranscriptChange result;
        lock (gate)
        {
            if (syncBlocked()) return TranscriptChange.SyncEnabled;
            if (MatchTranscript(expected) is not { } s) return TranscriptChange.Conflict;
            var id = s.Id;
            var old = s.LocalTranscript;
            var notesNames = old?.NotesStale == true ? old.NotesNames : SpeakerLabels.Names(s);
            var next = Snapshot(id)!;
            var revision = Guid.NewGuid();
            try
            {
                using var audio = replacement != null && archive != null ? AudioArchive.OpenMatching(Folder(id), archive) : null;
                if (replacement != null)
                {
                    if (audio == null) return TranscriptChange.NoRecording;
                    if (!replacement.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Src))) return TranscriptChange.Empty;
                    var fresh = JsonSerializer.Deserialize<TranscriptData>(TranscriptJson(replacement), Json.Options)!;
                    fresh.Lines.RemoveAll(l => string.IsNullOrWhiteSpace(l.Src));
                    PutTranscript(next, fresh);
                    WriteDurable(BackupPath(id, revision), expected.Original);
                    next.LocalTranscript = new(revision, revision, s.Notes is { IsEmpty: false }, notesNames);
                }
                else
                {
                    if (old?.Backup is not { } backup) return TranscriptChange.NoBackup;
                    var data = JsonSerializer.Deserialize<TranscriptData>(File.ReadAllText(BackupPath(id, backup)), Json.Options)
                        ?? throw new JsonException();
                    PutTranscript(next, data);
                    next.LocalTranscript = new(revision, null, s.Notes is { IsEmpty: false }, notesNames);
                }
                WriteDurable(Path.Combine(Folder(id), "session.json"), LocalSessionJson(next));
                PutTranscript(s, TranscriptOf(next));
                s.LocalTranscript = next.LocalTranscript;
                dirty.Remove(id);
                if (old?.Backup is { } previous) TryDeleteBackup(id, previous);
                result = TranscriptChange.Success;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                if (replacement != null) TryDeleteBackup(id, revision);
                Log.Debug($"store: transcript change failed ({e.GetType().Name})");
                result = TranscriptChange.SaveFailed;
            }
        }
        if (result == TranscriptChange.Success) Changed?.Invoke();
        return result;
    }

    private string BackupPath(string id, Guid revision) => Path.Combine(Folder(id), $"transcript-backup-{revision:N}.json");
    private void TryDeleteBackup(string id, Guid revision)
    {
        try { File.Delete(BackupPath(id, revision)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Debug("store: previous transcript backup could not be removed"); }
    }

    private static string LocalSessionJson(Session s)
    {
        var json = JsonSerializer.Serialize(s, Json.Options);
        return s.LocalTranscript == null ? json : json[..^1] + ",\"huiYiLocalTranscript\":"
            + JsonSerializer.Serialize(s.LocalTranscript, Json.Options) + "}";
    }

    private static void ReadTranscriptState(Session s, string json)
    {
        if (!json.Contains("\"huiYiLocalTranscript\"", StringComparison.Ordinal)) return;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("huiYiLocalTranscript", out var value))
            s.LocalTranscript = value.Deserialize<TranscriptState>(Json.Options);
    }

    private static void WriteDurable(string path, string json)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using var writer = new StreamWriter(file, leaveOpen: true);
            writer.Write(json);
            writer.Flush();
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public bool TrySetGeneratedNotes(Session expected, MeetingNotes notes)
    {
        lock (gate)
        {
            if (Get(expected.Id) is not { } s || !CurrentNotesInput(s, expected)) return false;
            s.Notes = notes;
            if (!notes.IsEmpty && s.LocalTranscript is { } revision)
                s.LocalTranscript = revision with { NotesStale = false, NotesNames = null };
            dirty.Add(s.Id);
        }
        ScheduleSave();
        Changed?.Invoke();
        return true;
    }

    public void WithCurrentNotesInput(Session expected, Action action)
    {
        lock (gate)
            if (Get(expected.Id) is { } s && CurrentNotesInput(s, expected)) action();
    }

    private static bool CurrentNotesInput(Session s, Session expected) => s.StartedAt == expected.StartedAt
        && s.LocalTranscript?.Revision == expected.LocalTranscript?.Revision;

    public bool TrySetSpeakerGuesses(Session expected, Dictionary<int, VoiceGuess> found, Dictionary<int, string> refuted)
    {
        lock (gate)
        {
            if (Get(expected.Id) is not { } current || !CurrentNotesInput(current, expected)) return false;
            current.VoiceGuesses ??= new();
            foreach (var (voice, name) in refuted)
                if (current.VoiceGuesses.TryGetValue(voice.ToString(), out var guess) && guess.Name == name)
                    current.VoiceGuesses.Remove(voice.ToString());
            foreach (var (voice, guess) in found) SpeakerNameGuess.Put(current, voice, guess);
            dirty.Add(current.Id);
        }
        ScheduleSave();
        Changed?.Invoke();
        return true;
    }
}
