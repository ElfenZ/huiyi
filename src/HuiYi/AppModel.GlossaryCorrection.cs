namespace HuiYi.App;

public sealed partial class AppModel
{
    private SessionStore.GlossaryCorrectionContext CorrectionContext(Session s)
    {
        var template = TemplateFor(s);
        return new(new(template.Id, ProjectFor(s.Id)), Settings.GlossaryOn,
            System.Text.Json.JsonSerializer.Serialize(template, Json.Options));
    }

    internal bool GlossaryCorrectionBusy(string id) => AsrBusy || Notes.IsBusy || Cleanup.IsQueued(id);

    internal SessionStore.GlossaryCorrectionPreview? PreviewGlossaryCorrection(string id) =>
        Store.PreviewGlossaryCorrection(id, Glossary, CorrectionContext);

    internal SessionStore.TranscriptChange ApplyGlossaryCorrection(string id, SessionStore.GlossaryCorrectionPreview preview,
        IReadOnlyCollection<int> selected) => Sync.ChangeLocalGlossaryCorrection(() =>
            Store.ApplyGlossaryCorrection(preview, selected, Glossary, CorrectionContext, () => GlossaryCorrectionBusy(id)));

    internal SessionStore.TranscriptChange UndoGlossaryCorrection(string id) => Sync.ChangeLocalGlossaryCorrection(() =>
        Store.UndoGlossaryCorrection(id, () => GlossaryCorrectionBusy(id)));
}
