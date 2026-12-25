namespace HuiYi;

[Flags]
public enum SessionSearchScope
{
    None = 0,
    Title = 1,
    Notes = 2,
    Cleaned = 4,
    Transcript = 8,
    All = Title | Notes | Cleaned | Transcript,
}

public sealed record SessionSearchHit(string SessionId, SessionSearchScope Matches);

/// Searches displayed content, including legacy notes and custom template sections.
public static class SessionSearch
{
    public static bool Matches(Session session, string query) => string.IsNullOrWhiteSpace(query)
        || Find(session, query.Trim(), SessionSearchScope.All, CancellationToken.None) != SessionSearchScope.None;

    internal static SessionSearchScope Find(Session session, string query, SessionSearchScope scope, CancellationToken token)
    {
        bool Contains(string? text)
        {
            token.ThrowIfCancellationRequested();
            return text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        }

        var found = SessionSearchScope.None;
        if ((scope & SessionSearchScope.Title) != 0 && Contains(session.DisplayTitle)) found |= SessionSearchScope.Title;
        if ((scope & SessionSearchScope.Transcript) != 0 && session.Lines.Any(l => Contains(l.Src) || Contains(l.Dst)))
            found |= SessionSearchScope.Transcript;
        if ((scope & SessionSearchScope.Cleaned) != 0 && session.Cleaned?.Paragraphs.Any(p => Contains(p.Text)) == true)
            found |= SessionSearchScope.Cleaned;
        if ((scope & SessionSearchScope.Notes) == 0 || session.Notes is not { } written) return found;

        var notes = SpeakerLabels.FormatNotes(written, SpeakerLabels.NamesForNotes(session),
            SpeakerLabels.DisplayModeOf(session, SpeakerDisplayMode.Name));
        if (Contains(notes.Title) || Contains(notes.Summary)
            || notes.Topics.Any(t => Contains(t.Title) || Contains(t.Summary) || t.Points.Any(Contains)
                || (t.Fishbone is { } f && (Contains(f.Question) || f.Branches.Any(b => Contains(b.Label) || Contains(b.Detail)))))
            || notes.AllParts().Any(p => Contains(p.Title) || p.Items.Any(i => Contains(i.Text) || Contains(i.Owner) || Contains(i.Due)))
            || notes.Terms.Any(t => Contains(t.Name) || Contains(t.Note) || t.Heard.Any(Contains)))
            found |= SessionSearchScope.Notes;
        return found;
    }
}

public sealed partial class SessionStore
{
    /// Searches on a worker. archived=null includes both views; the live meeting is always active.
    /// A blank query has no hits; the caller can restore its unfiltered view without a search.
    public Task<IReadOnlyList<SessionSearchHit>> SearchLibraryAsync(string query, SessionSearchScope scope,
        bool? archived, CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<SessionSearchHit>>(() =>
    {
        var needle = query.Trim();
        if (needle.Length == 0 || scope == SessionSearchScope.None) return [];
        Session[] meetings;
        lock (gate)
            meetings = sessions.Where(s => archived == null || archived == (s.Id != LiveId
                && organization.Sessions.GetValueOrDefault(s.Id)?.Archived == true)).ToArray();

        var hits = new List<SessionSearchHit>();
        foreach (var meeting in meetings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Session input;
            lock (gate)
            {
                // Capture only what the selected scope reads and release the lock before matching.
                // Notes and cleaned drafts are published by replacement; lines are also updated in place.
                var readNotes = (scope & SessionSearchScope.Notes) != 0 && meeting.Notes != null;
                var readLines = (scope & SessionSearchScope.Transcript) != 0;
                input = new Session
                {
                    Id = meeting.Id, Title = meeting.Title, Renamed = meeting.Renamed, Notes = meeting.Notes,
                    Cleaned = (scope & SessionSearchScope.Cleaned) != 0 ? meeting.Cleaned : null,
                    SpeakerDisplay = meeting.SpeakerDisplay, LocalTranscript = readNotes ? meeting.LocalTranscript : null,
                    VoiceNames = readNotes && meeting.VoiceNames != null ? new(meeting.VoiceNames) : null,
                    VoiceGuesses = readNotes && meeting.VoiceGuesses != null ? new(meeting.VoiceGuesses) : null,
                };
                if (readNotes || readLines)
                    foreach (var line in meeting.Lines)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        input.Lines.Add(new TranscriptLine
                        {
                            Id = line.Id, Src = readLines ? line.Src : "", Dst = readLines ? line.Dst : null,
                            Speaker = line.Speaker, Voice = line.Voice,
                        });
                    }
            }
            var found = SessionSearch.Find(input, needle, scope, cancellationToken);
            if (found != SessionSearchScope.None) hits.Add(new(meeting.Id, found));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return hits.AsReadOnly();
    }, cancellationToken);
}
