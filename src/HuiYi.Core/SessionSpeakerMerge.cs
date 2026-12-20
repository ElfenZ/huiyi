using System.Text.Json;

namespace HuiYi;

public sealed partial class SessionStore
{
    private SpeakerMergeUndo? speakerMergeUndo;

    private sealed record SpeakerMergeUndo(Session Meeting, int From, TranscriptLine[] Moved,
        (TranscriptLine Line, string Speaker, int? Voice)[] Assignments,
        Dictionary<string, string>? NamesBefore, Dictionary<string, string>? NamesAfter,
        Dictionary<string, VoiceGuess>? GuessesBefore, Dictionary<string, VoiceGuess>? GuessesAfter,
        MeetingNotes? NotesBefore, MeetingNotes? NotesAfter, string? RewrittenNotes);

    /// Uses the normal meeting mutation path and retains only the most recent explicit merge in memory.
    public bool MergeArchivedVoices(string id, int from, int into) => MutateIfChanged(id, s =>
    {
        if (LiveId == id || from == into || !s.Lines.Any(l => IsVoice(l, into))) return false;
        var moved = s.Lines.Where(l => IsVoice(l, from)).ToArray();
        if (moved.Length == 0) return false;

        var names = CloneMergeMap(s.VoiceNames);
        var guesses = CloneMergeMap(s.VoiceGuesses);
        var notes = s.Notes;
        SpeakerLabels.MergeVoice(s, from, into);
        s.HasExplicitVoiceMerge = true;
        // Todo completion edits notes in place. Capture the rewritten content if undo would replace it.
        var rewrittenNotes = ReferenceEquals(notes, s.Notes) ? null : JsonSerializer.Serialize(s.Notes, Json.Options);
        speakerMergeUndo = new(s, from, moved,
            s.Lines.Select(l => (l, l.Speaker, l.Voice)).ToArray(), names, CloneMergeMap(s.VoiceNames),
            guesses, CloneMergeMap(s.VoiceGuesses), notes, s.Notes, rewrittenNotes);
        return true;
    });

    internal bool MergeLiveVoices(string id, int from, int into) => MutateIfChanged(id, s =>
    {
        if (LiveId != id || from == into || !s.Lines.Any(l => IsVoice(l, from)) ||
            !s.Lines.Any(l => IsVoice(l, into))) return false;
        SpeakerLabels.MergeVoice(s, from, into);
        s.HasExplicitVoiceMerge = true;
        return true;
    });

    public bool CanUndoVoiceMerge(string id)
    {
        lock (gate) return VoiceMergeToUndo(id) != null;
    }

    public bool UndoVoiceMerge(string id) => MutateIfChanged(id, s =>
    {
        if (VoiceMergeToUndo(id) is not { } undo) return false;
        foreach (var line in undo.Moved) line.Voice = undo.From;
        s.VoiceNames = undo.NamesBefore;
        s.VoiceGuesses = undo.GuessesBefore;
        s.Notes = undo.NotesBefore;
        speakerMergeUndo = null;
        return true;
    });

    // Avoid undoing a later speaker edit or overwriting a new set of notes. Text, stars and titles
    // are not restored; they can be edited independently without losing those changes on undo.
    private SpeakerMergeUndo? VoiceMergeToUndo(string id)
    {
        if (speakerMergeUndo is not { } undo || undo.Meeting.Id != id || LiveId == id || !sessions.Contains(undo.Meeting)) return null;
        var s = undo.Meeting;
        if (s.Lines.Count != undo.Assignments.Length ||
            !s.Lines.Zip(undo.Assignments).All(x => ReferenceEquals(x.First, x.Second.Line) &&
                x.First.Speaker == x.Second.Speaker && x.First.Voice == x.Second.Voice) ||
            !SameMergeMap(s.VoiceNames, undo.NamesAfter) || !SameMergeMap(s.VoiceGuesses, undo.GuessesAfter) ||
            !ReferenceEquals(s.Notes, undo.NotesAfter) ||
            (undo.RewrittenNotes is { } rewritten && rewritten != JsonSerializer.Serialize(s.Notes, Json.Options))) return null;
        return undo;
    }

    private static bool IsVoice(TranscriptLine line, int voice) => line.Speaker == "them" && line.Voice == voice;
    private static Dictionary<string, T>? CloneMergeMap<T>(Dictionary<string, T>? value) => value == null ? null : new(value, value.Comparer);
    private static bool SameMergeMap<T>(Dictionary<string, T>? left, Dictionary<string, T>? right) =>
        left == null || right == null ? left == right : left.Count == right.Count &&
        left.All(x => right.TryGetValue(x.Key, out var value) && EqualityComparer<T>.Default.Equals(x.Value, value));
}
