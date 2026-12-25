using System.Security.Cryptography;
using System.Text.Json;

namespace HuiYi;

public sealed partial class SessionStore
{
    /// Local-only edit generation, backup, and the original transcript hash used on the first divergent sync.
    internal sealed record TranscriptState(Guid Revision, Guid? Backup, bool NotesStale,
        Dictionary<int, string>? NotesNames = null, string? OriginalTranscriptHash = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool CleanedStale = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] CorrectionUndo? Correction = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool GlossaryCorrectionDrafts = false,
        string? UndoneGlossaryTranscriptHash = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DraftCorrectionUndo? DraftUndo = null)
    {
        internal bool HasSyncTranscriptProtection => OriginalTranscriptHash != null || UndoneGlossaryTranscriptHash != null;
    }
    private sealed record TranscriptData(List<TranscriptLine> Lines, Dictionary<string, string>? Names,
        Dictionary<string, VoiceGuess>? Guesses, Dictionary<string, float[]>? Vectors);

    /// Snapshot and revision shown before the user swaps or restores the transcript.
    public sealed class TranscriptPreview
    {
        /// Original meeting object, used to reject application after replacement or deletion.
        internal Session Owner { get; }
        /// Edit generation visible when the preview was captured.
        internal Guid Revision { get; }
        /// Original serialized transcript bundle used for backup and conflict checks.
        internal string Original { get; }
        /// Detached meeting snapshot for preview rendering.
        public Session Meeting { get; }
        /// Snapshot and revision shown before the user swaps or restores the transcript.
        internal TranscriptPreview(Session owner, Guid revision, string original, Session meeting) =>
            (Owner, Revision, Original, Meeting) = (owner, revision, original, meeting);
    }

    /// Outcome of adopting or restoring the transcript; failures leave the displayed meeting unchanged.
    public enum TranscriptChange { Success, Conflict, SyncEnabled, NoRecording, Empty, NoBackup, SaveFailed }

    private static TranscriptData TranscriptOf(Session s) => new(s.Lines, s.VoiceNames, s.VoiceGuesses, s.VoiceVectors);
    private static string TranscriptJson(Session s) => JsonSerializer.Serialize(TranscriptOf(s), Json.Options);
    private static void PutTranscript(Session s, TranscriptData data) =>
        (s.Lines, s.VoiceNames, s.VoiceGuesses, s.VoiceVectors) = (data.Lines, data.Names, data.Guesses, data.Vectors);

    /// Captures the transcript and revision of a completed meeting for an editable preview.
    public TranscriptPreview? PreviewTranscript(string id)
    {
        lock (gate)
        {
            if (Get(id) is not { EndedAt: not null } s || LiveId == id) return null;
            return new(s, s.LocalTranscript?.Revision ?? Guid.Empty, TranscriptJson(s), Snapshot(id)!);
        }
    }

    // Hash the words and their speaker assignments, not decorations such as stars or meeting notes.
    private static string TranscriptHash(Session session)
    {
        var lines = session.Lines.Select(line => new
        {
            line.Id, line.Src, line.Dst, line.T, line.End, line.Speaker, line.Voice,
        });
        var names = session.VoiceNames?.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray() ?? [];
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { lines, names }, Json.Options)));
    }

    /// Selects only the transcript bundle. Stars and generated drafts are reconciled separately.
    internal static Session? ProtectedSyncTranscript(Session current, Session remote)
    {
        if (current.LocalTranscript is not { HasSyncTranscriptProtection: true } state) return null;
        var remoteHash = TranscriptHash(remote);
        // An actual remote edit still wins, even when its transcript has fewer lines.
        return state.OriginalTranscriptHash == remoteHash || state.UndoneGlossaryTranscriptHash == remoteHash ? current : remote;
    }

    internal static void CopySyncTranscript(Session destination, Session source) =>
        PutTranscript(destination, JsonSerializer.Deserialize<TranscriptData>(TranscriptJson(source), Json.Options)!);

    private static string? TranslationBoundDraftSource(Session session) =>
        session.Notes?.SyncTranscriptSource != null || session.Cleaned?.SyncTranscriptSource != null
            ? TranscriptHash(session) : null;

    private static void RebindDraftsAfterTranslationEdit(Session session, string? previousSource)
    {
        if (previousSource == null) return;
        var notesFit = session.Notes?.SyncTranscriptSource == previousSource;
        var cleanedFits = session.Cleaned?.SyncTranscriptSource == previousSource;
        if (!notesFit && !cleanedFits) return;
        var newSource = TranscriptHash(session);
        if (notesFit)
        {
            session.Notes = session.Notes!.ShallowCopy();
            session.Notes.SyncTranscriptSource = newSource;
        }
        if (cleanedFits)
        {
            session.Cleaned = session.Cleaned!.ShallowCopy();
            session.Cleaned.SyncTranscriptSource = newSource;
        }
    }

    private static bool SameSourceExceptTranslation(Session first, Session second) => SameTranscriptDraft(first, second)
        && first.Lines.Zip(second.Lines).All(pair => pair.First.End == pair.Second.End)
        && (first.VoiceNames ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .SequenceEqual((second.VoiceNames ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal));

    internal static bool CleanedFitsSource(Session session)
    {
        if (session.Cleaned is not { Paragraphs.Count: > 0 } cleaned || session.LocalTranscript?.CleanedStale == true) return false;
        if (cleaned.SyncTranscriptSource is { } source) return source == TranscriptHash(session);
        if (!cleaned.Paragraphs.Any(paragraph => paragraph.SourceLines != null)) return true;
        var byId = session.Lines.ToLookup(line => line.Id, StringComparer.Ordinal);
        return cleaned.Paragraphs.All(paragraph => HasMatchingParagraphSource(paragraph, byId));
    }

    /// Applies local stale-draft state to a detached merged or downloaded session.
    internal static void ReconcileSyncDrafts(Session destination, Session? current, Session notesSource, Session cleanedSource,
        Session? protectedTranscript = null)
    {
        var state = current?.LocalTranscript;
        var notes = destination.Notes;
        var cleaned = destination.Cleaned;
        destination.NotesTextStale = notesSource.NotesTextStale;
        if (state == null && protectedTranscript == null && notes?.SyncTranscriptSource == null && cleaned?.SyncTranscriptSource == null)
            return;

        var transcriptHash = TranscriptHash(destination);
        var currentHash = current == null ? null : TranscriptHash(current);
        var transcriptChanged = currentHash != null && currentHash != transcriptHash;
        string HashFor(Session source) => ReferenceEquals(source, current) ? currentHash! : TranscriptHash(source);

        // The historical wire fingerprint includes translations, but neither generated draft uses
        // them. Rebind a known-good source when only a hand-edited translation was merged.
        if (destination.DraftReview != null)
        {
            bool CanRebind(Session source, string? proof) => SameSourceExceptTranslation(destination, source)
                && source.Lines.Zip(destination.Lines).Any(pair => pair.First.Dst != pair.Second.Dst)
                && (proof == null || proof == HashFor(source));
            if (notes is { IsEmpty: false } && !notesSource.NotesAreStale
                && CanRebind(notesSource, notes.SyncTranscriptSource)) notes.SyncTranscriptSource = transcriptHash;
            if (cleaned is { Paragraphs.Count: > 0 } && cleanedSource.LocalTranscript?.CleanedStale != true
                && CanRebind(cleanedSource, cleaned.SyncTranscriptSource)) cleaned.SyncTranscriptSource = transcriptHash;
        }

        // When retaining a newer draft beside different words, carry the draft's source identity on
        // the draft itself. The other device can recognize it as old without receiving local edit state.
        if (protectedTranscript != null)
        {
            if (notes is { IsEmpty: false, SyncTranscriptSource: null } && !notesSource.NotesAreStale)
            {
                var sourceHash = HashFor(notesSource);
                if (sourceHash != transcriptHash) notes.SyncTranscriptSource = sourceHash;
            }
            if (cleaned is { Paragraphs.Count: > 0, SyncTranscriptSource: null } && cleanedSource.LocalTranscript?.CleanedStale != true)
            {
                var sourceHash = HashFor(cleanedSource);
                if (sourceHash != transcriptHash) cleaned.SyncTranscriptSource = sourceHash;
            }
        }

        var staleNotes = notes is { IsEmpty: false } && destination.NotesTextStale != true && (notes.SyncTranscriptSource is { } notesHash
            ? notesHash != transcriptHash
            : notesSource.LocalTranscript?.NotesStale == true || state?.NotesStale == true && !transcriptChanged
                && JsonSerializer.Serialize(notes, Json.Options) == JsonSerializer.Serialize(current!.Notes, Json.Options));
        var staleCleaned = cleaned is { Paragraphs.Count: > 0 } && (cleaned.SyncTranscriptSource is { } cleanedHash
            ? cleanedHash != transcriptHash
            : cleanedSource.LocalTranscript?.CleanedStale == true || state != null && (state.CleanedStale || transcriptChanged)
                && current?.Cleaned is { } prior && cleaned.UpdatedAt == prior.UpdatedAt && cleaned.Paragraphs.Count == prior.Paragraphs.Count
                && cleaned.Paragraphs.Zip(prior.Paragraphs).All(pair => pair.First.Text == pair.Second.Text && pair.First.Lines.SequenceEqual(pair.Second.Lines)));
        if (state == null && !staleNotes && !staleCleaned) return;

        Dictionary<int, string>? notesNames = null;
        if (staleNotes)
        {
            if (notes!.SyncTranscriptSource is not { } sourceHash)
                notesNames = notesSource.LocalTranscript?.NotesNames ?? state?.NotesNames;
            else if (sourceHash == HashFor(notesSource)) notesNames = SpeakerLabels.Names(notesSource);
            else if (sourceHash == currentHash) notesNames = SpeakerLabels.Names(current!);
            else if (current?.Notes?.SyncTranscriptSource == sourceHash) notesNames = state?.NotesNames;
        }

        state ??= new(Guid.NewGuid(), null, false);
        var keptProtection = protectedTranscript != null && ReferenceEquals(protectedTranscript, current);
        destination.LocalTranscript = state with
        {
            OriginalTranscriptHash = keptProtection ? state.OriginalTranscriptHash : null,
            UndoneGlossaryTranscriptHash = keptProtection ? state.UndoneGlossaryTranscriptHash : null,
            Revision = transcriptChanged ? Guid.NewGuid() : state.Revision,
            Correction = transcriptChanged ? null : state.Correction,
            DraftUndo = destination.DraftReview?.Revision != state.DraftUndo?.Revision
                || transcriptChanged && !SameSourceExceptTranslation(destination, current!) ? null : state.DraftUndo,
            GlossaryCorrectionDrafts = !transcriptChanged && state.GlossaryCorrectionDrafts
                || staleNotes && notes?.SyncTranscriptSource != null || staleCleaned && cleaned?.SyncTranscriptSource != null,
            NotesStale = staleNotes,
            NotesNames = notesNames,
            CleanedStale = staleCleaned,
        };
    }

    /// Checks whether the preview still corresponds to the stored transcript.
    public bool IsCurrentTranscript(TranscriptPreview expected)
    {
        lock (gate) return MatchTranscript(expected) != null;
    }

    private Session? MatchTranscript(TranscriptPreview expected) =>
        Get(expected.Owner.Id) is { EndedAt: not null } s && LiveId != s.Id && ReferenceEquals(s, expected.Owner)
            && (s.LocalTranscript?.Revision ?? Guid.Empty) == expected.Revision && TranscriptJson(s) == expected.Original ? s : null;

    /// Reports whether an original transcript backup is available.
    public bool CanRestoreTranscript(string id) { lock (gate) return Get(id)?.LocalTranscript?.Backup != null; }
    /// Reports whether the saved notes need refreshing, including after an ordinary sentence edit.
    public bool NotesNeedRefresh(string id)
    {
        lock (gate) return Get(id) is { Notes: { IsEmpty: false }, NotesAreStale: true };
    }

    /// Reports whether the current notes use a historical transcript's speaker mapping.
    public bool NotesUseOldTranscript(string id)
    {
        lock (gate) return Get(id) is { Notes: { IsEmpty: false }, LocalTranscript.NotesStale: true };
    }

    /// Applies or restores a transcript and publishes its backup only after the disk swap succeeds.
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
            var revision = s.DraftReview == null ? Guid.NewGuid() : AdvanceDraftReview(next, s);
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
                    next.LocalTranscript = new(revision, revision, s.Notes is { IsEmpty: false }, notesNames, TranscriptHash(s), s.Cleaned != null);
                }
                else
                {
                    if (old?.Backup is not { } backup) return TranscriptChange.NoBackup;
                    var data = JsonSerializer.Deserialize<TranscriptData>(File.ReadAllText(BackupPath(id, backup)), Json.Options)
                        ?? throw new JsonException();
                    PutTranscript(next, data);
                    next.LocalTranscript = new(revision, null, s.Notes is { IsEmpty: false }, notesNames, TranscriptHash(s), s.Cleaned != null);
                }
                next.NotesTextStale = null;
                WriteDurable(Path.Combine(Folder(id), "session.json"), LocalSessionJson(next));
                PutTranscript(s, TranscriptOf(next));
                s.NotesTextStale = next.NotesTextStale;
                s.LocalTranscript = next.LocalTranscript;
                s.DraftReview = next.DraftReview;
                dirty.Remove(id);
                if (old?.Backup is { } previous) TryDeleteBackup(id, previous);
                QueueGroupExport(s, MeetingDraft.Transcript, expected.Meeting.GroupExportDestination);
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

    /// Saves notes only if they were generated for the same transcript revision.
    public bool TrySetGeneratedNotes(Session expected, MeetingNotes notes)
    {
        if (!TrySetGeneratedNotes(expected, notes, null, out var publish)) return false;
        publish?.Invoke();
        return true;
    }

    internal bool TrySetGeneratedNotes(Session expected, MeetingNotes notes, Func<Session, bool>? inputStillSelected, out Action? publish)
    {
        publish = null;
        bool todoChanged;
        lock (gate)
        {
            if (Get(expected.Id) is not { } s || !CurrentNotesInput(s, expected)
                || s.EndedAt != expected.EndedAt || pendingTranscriptEndings.ContainsKey(s.Id)) return false;
            // Old callers without generated input metadata did not bind highlights or late
            // speaker guesses. Every engine result, final or live, binds the full prompt input.
            var bindsPrompt = inputStillSelected != null || notes.InputLineStamps != null || notes.Final;
            if (bindsPrompt ? !SameNotesDraft(s, expected, allowAppend: !notes.Final) || inputStillSelected?.Invoke(s) == false
                : !SameTranscriptDraft(s, expected, allowAppend: true)) return false;
            var previousTitle = s.DisplayTitle;
            var firstTitle = s.UsesNotesTitle && string.IsNullOrWhiteSpace(s.Notes?.Title)
                && !string.IsNullOrWhiteSpace(notes.Title) ? notes.Title : null;
            EnsureTodoIds(notes);
            var next = s.ShallowCopy();
            var migrated = CarryTodoChecks(next, notes);
            next.Notes = WithCompletionEdits(notes, next.TodoCompletionEdits, requireCarriedCompletion: notes.InputLineStamps != null);
            next.NotesTextStale = null;
            if (s.DraftReview != null && next.Notes is { IsEmpty: false } written) written.SyncTranscriptSource = TranscriptHash(s);
            if (!notes.IsEmpty && s.LocalTranscript is { } revision)
                next.LocalTranscript = revision with { NotesStale = false, NotesNames = null };
            // A final draft cannot replace the visible notes or trigger export until its version is on disk.
            if (notes.Final) WriteSessionLocked(s.Id, next, durable: true);
            s.Notes = next.Notes;
            s.NotesTextStale = next.NotesTextStale;
            s.LocalTranscript = next.LocalTranscript;
            s.TodoCompletionEdits = next.TodoCompletionEdits;
            foreach (var key in migrated)
                EditsFor(s.Id).Completion[key] = Interlocked.Increment(ref meetingEditVersion);
            if (firstTitle != null) s.PendingRecordingTitle ??= new(firstTitle);
            if (notes.Final && s.EndedAt != null && s.UsesNotesTitle) RenameRecording(s, previousTitle);
            todoChanged = s.IncludeInTodoCenter == true;
            if (notes.Final && !notes.IsEmpty) QueueGroupExport(s, MeetingDraft.Notes, expected.GroupExportDestination);
            if (!notes.Final) dirty.Add(s.Id);
        }
        publish = () =>
        {
            if (!notes.Final) ScheduleSave();
            QueueRecordingTitleMove(expected.Id, RecordingTitleStage.New);
            if (todoChanged) TodoCenterChanged?.Invoke();
            Changed?.Invoke();
        };
        return true;
    }

    /// Checks whether a snapshot was built from the current transcript generation.
    public bool IsCurrentNotesInput(Session expected)
    {
        lock (gate) return Get(expected.Id) is { } current && CurrentNotesInput(current, expected);
    }

    internal bool IsCurrentFinalNotesInput(Session expected, Func<Session, bool> inputStillSelected)
    {
        lock (gate) return Get(expected.Id) is { } current && CurrentNotesInput(current, expected)
            && current.EndedAt == expected.EndedAt && !pendingTranscriptEndings.ContainsKey(expected.Id)
            && SameNotesDraft(current, expected) && inputStillSelected(current);
    }

    private static bool CurrentNotesInput(Session s, Session expected) => s.StartedAt == expected.StartedAt
        && s.LocalTranscript?.Revision == expected.LocalTranscript?.Revision;

    private static bool SameNotesDraft(Session current, Session expected, bool allowAppend = false) =>
        SameTranscriptDraft(current, expected, allowAppend)
        && current.TemplateId == expected.TemplateId && current.SpeakerDisplay == expected.SpeakerDisplay
        && current.UserNotes == expected.UserNotes
        && (current.Snapshots ?? []).Select(x => (x.T, x.Caption)).SequenceEqual((expected.Snapshots ?? []).Select(x => (x.T, x.Caption)))
        && SameSpeakerLabels(current, expected, allowAppend)
        && current.Lines.Zip(expected.Lines).All(pair => pair.First.Starred == pair.Second.Starred);

    private static bool SameSpeakerLabels(Session current, Session expected, bool allowAppend)
    {
        // A live append can introduce a new speaker; only compare names as used on the captured prefix.
        var prefix = allowAppend && current.Lines.Count > expected.Lines.Count
            ? new Session { Lines = current.Lines.Take(expected.Lines.Count).ToList(), VoiceNames = current.VoiceNames, VoiceGuesses = current.VoiceGuesses }
            : current;
        return SpeakerLabels.Names(prefix).OrderBy(pair => pair.Key).SequenceEqual(SpeakerLabels.Names(expected).OrderBy(pair => pair.Key));
    }

    private static bool SameTranscriptDraft(Session current, Session expected, bool allowAppend = false) =>
        (allowAppend ? current.Lines.Count >= expected.Lines.Count : current.Lines.Count == expected.Lines.Count)
        && current.Lines.Zip(expected.Lines).All(pair => pair.First.Id == pair.Second.Id && pair.First.Src == pair.Second.Src
            && pair.First.T == pair.Second.T && pair.First.Voice == pair.Second.Voice && pair.First.Speaker == pair.Second.Speaker);

    /// Saves a generated clean draft only if it still matches the transcript used to generate it.
    public bool TrySetGeneratedCleanup(Session expected, CleanTranscript cleaned)
    {
        if (!TrySetGeneratedCleanup(expected, cleaned, null, out var publish)) return false;
        publish?.Invoke();
        return true;
    }

    internal bool TrySetGeneratedCleanup(Session expected, CleanTranscript cleaned,
        Func<Session, bool>? inputStillSelected, out Action? publish)
    {
        publish = null;
        lock (gate)
        {
            if (Get(expected.Id) is not { } s || !CurrentNotesInput(s, expected) || s.EndedAt != expected.EndedAt
                || pendingTranscriptEndings.ContainsKey(s.Id) || !SameTranscriptDraft(s, expected)
                || !ReferenceEquals(s.Cleaned, expected.Cleaned) || s.DraftReview?.Revision != expected.DraftReview?.Revision
                || inputStillSelected?.Invoke(s) == false || !KeepReviewedParagraphs(s.Cleaned, cleaned, s.Lines)) return false;
            var next = s.ShallowCopy();
            next.Cleaned = cleaned;
            if (s.DraftReview != null || cleaned.Paragraphs.Any(paragraph => paragraph.SourceLines != null))
                cleaned.SyncTranscriptSource = TranscriptHash(s);
            if (next.LocalTranscript is { } revision) next.LocalTranscript = revision with { CleanedStale = false };
            WriteSessionLocked(s.Id, next, durable: true);
            s.Cleaned = cleaned;
            s.LocalTranscript = next.LocalTranscript;
            QueueGroupExport(s, MeetingDraft.Cleaned, expected.GroupExportDestination);
        }
        publish = () => Changed?.Invoke();
        return true;
    }

    private static bool KeepReviewedParagraphs(CleanTranscript? previous, CleanTranscript generated, IReadOnlyList<TranscriptLine> lines)
    {
        if (previous?.Paragraphs.Any(paragraph => paragraph.Reviewed == true) != true) return true;
        var byId = lines.ToLookup(line => line.Id, StringComparer.Ordinal);
        foreach (var paragraph in previous.Paragraphs.Where(paragraph => paragraph.Reviewed == true))
        {
            if (paragraph.SourceLines is not { Count: > 0 } sources
                || !sources.Select(source => source.Id).SequenceEqual(paragraph.Lines, StringComparer.Ordinal)
                || !sources.All(source => byId[source.Id].Count() == 1 && byId[source.Id].First().Src == source.CurrentText)) return false;
            var index = generated.Paragraphs.FindIndex(candidate => candidate.Lines.SequenceEqual(paragraph.Lines, StringComparer.Ordinal));
            if (index < 0) return false;
            generated.Paragraphs[index] = paragraph;
        }
        return true;
    }

    /// Apply the redone lines only to the ended run they were built for, and invalidate dependent drafts.
    internal bool ApplyPostMeetingRedo(TranscriptEnding ending, Session expected, Action<Session> replaceLines)
    {
        Action? notify;
        lock (gate)
        {
            if (!ReferenceEquals(pendingTranscriptEndings.GetValueOrDefault(ending.Owner.Id), ending)
                || ending.Owner.HasExplicitVoiceMerge || !IsSameEnding(ending) || !CurrentNotesInput(ending.Owner, expected) || !SameTranscriptDraft(ending.Owner, expected)) return false;
            notify = MutateDeferred(ending.Owner.Id, s =>
            {
                var state = s.LocalTranscript;
                var notesNames = state?.NotesStale == true ? state.NotesNames : SpeakerLabels.Names(s);
                var revision = s.DraftReview == null ? Guid.NewGuid() : AdvanceDraftReview(s, s);
                replaceLines(s);
                s.NotesTextStale = null;
                s.LocalTranscript = new(revision, state?.Backup, s.Notes is { IsEmpty: false }, notesNames,
                    state?.OriginalTranscriptHash, s.Cleaned != null);
            });
        }
        notify?.Invoke();
        return true;
    }

    /// Discards guesses collected against an earlier transcript revision.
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
