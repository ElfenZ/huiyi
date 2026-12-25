namespace HuiYi.Sync;

public sealed partial class SyncEngine
{
    public bool BlocksGlossaryCorrection => getSettings().Enabled || syncGate.CurrentCount == 0;

    internal static bool HoldsGlossaryCorrection(Session s) => s.LocalTranscript is { } state
        && (state.Correction != null || state.GlossaryCorrectionDrafts)
        && ((state.NotesStale && s.Notes is { IsEmpty: false } notes && (state.Correction != null || notes.SyncTranscriptSource == null))
            || (state.CleanedStale && s.Cleaned is { Paragraphs.Count: > 0 } clean && (state.Correction != null || clean.SyncTranscriptSource == null)));

    public SessionStore.TranscriptChange ChangeLocalGlossaryCorrection(Func<SessionStore.TranscriptChange> change)
    {
        if (!syncGate.Wait(0)) return SessionStore.TranscriptChange.SyncEnabled;
        try { return getSettings().Enabled ? SessionStore.TranscriptChange.SyncEnabled : change(); }
        finally { syncGate.Release(); }
    }
}
