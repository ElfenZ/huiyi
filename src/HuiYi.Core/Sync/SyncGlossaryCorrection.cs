namespace HuiYi.Sync;

public sealed partial class SyncEngine
{
    public bool BlocksGlossaryCorrection => getSettings().Enabled || syncGate.CurrentCount == 0;

    internal static bool HoldsGlossaryCorrection(Session s)
    {
        if (s.LocalTranscript is not { } state) return false;
        var pending = state.Correction?.Revision == state.Revision;
        return (pending || state.GlossaryCorrectionDrafts)
            && ((state.NotesStale && s.Notes is { IsEmpty: false } notes && (pending || notes.SyncTranscriptSource == null))
                || (state.CleanedStale && s.Cleaned is { Paragraphs.Count: > 0 } clean && (pending || clean.SyncTranscriptSource == null)));
    }

    public SessionStore.TranscriptChange ChangeLocalGlossaryCorrection(Func<SessionStore.TranscriptChange> change)
    {
        if (!syncGate.Wait(0)) return SessionStore.TranscriptChange.SyncEnabled;
        try { return getSettings().Enabled ? SessionStore.TranscriptChange.SyncEnabled : change(); }
        finally { syncGate.Release(); }
    }
}
