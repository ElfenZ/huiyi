using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi.Mac;

/// The steps of importing media, for whoever shows progress (the import window's status line).
public enum ImportStage
{
    PreparingModels,
    Downloading,
    Recognizing,
    SavingAudio,
}

public sealed partial class MacAppModel
{
    /// Imports a media file (or, with `remote`, a video link) as a new meeting and returns its id. `stage` is called inline,
    /// on the caller's context, as each step starts; `progress` goes from 0 to 1 while recognizing. The temporary files are
    /// removed whatever happens. Errors may mention private file paths, so callers log only the exception type.
    public async Task<string> ImportMedia(string input, bool remote, bool keepAudio, Action<ImportStage>? stage,
        IProgress<double> progress, CancellationToken ct)
    {
        string? directory = null;
        var tempWav = keepAudio ? System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"HuiYi-import-audio-{Guid.NewGuid():N}.wav") : null;
        try
        {
            stage?.Invoke(ImportStage.PreparingModels);
            if (!await EnsureEngines()) throw new ModelsNotReadyException();
            ct.ThrowIfCancellationRequested();
            var path = input;
            string? title = null;
            if (remote)
            {
                stage?.Invoke(ImportStage.Downloading);
                directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HuiYi-import-" + Guid.NewGuid().ToString("N"));
                var downloaded = await MacVideoDownload.Download(input, directory, ct);
                path = downloaded.Path;
                title = downloaded.Title;
            }
            stage?.Invoke(ImportStage.Recognizing);
            var session = await Task.Run(() => MacMediaImport.Recognize(path, Recognizer!, Models,
                Settings.SpeakerVoices, progress, ct, tempWav), ct);
            if (title != null) session.Title = title;
            session.TemplateId = Settings.DefaultTemplateId;
            ct.ThrowIfCancellationRequested();
            var id = await Task.Run(() => Store.Import(session));
            Log.Debug($"import: {session.Lines.Count} lines");
            if (tempWav != null && File.Exists(tempWav))
            {
                stage?.Invoke(ImportStage.SavingAudio);
                await ArchiveImportedAudio(id, tempWav);
            }
            return id;
        }
        finally
        {
            try { if (tempWav != null && File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            if (directory != null) { try { Directory.Delete(directory, true); } catch { } }
        }
    }

    /// Keeps the imported audio with the meeting. A failure never blocks the already imported meeting; private paths stay
    /// out of the log.
    private async Task ArchiveImportedAudio(string id, string wav)
    {
        try
        {
            var folder = Store.SessionFolder(id);
            var archived = await Task.Run(() => MacAudioArchive.CompressToLocalArchive(folder, [wav]));
            if (!string.IsNullOrEmpty(archived)) Store.SetHasAudio(id, true);
        }
        catch (Exception e)
        {
            Log.Debug($"import: audio archive skipped ({e.GetType().Name})");
        }
    }

    /// Recognizes a file into a meeting that is not saved anywhere. `progress` goes from 0 to 1.
    public async Task<Session> TranscribeFile(string file, IProgress<double> progress, CancellationToken ct)
    {
        if (!await EnsureEngines()) throw new ModelsNotReadyException();
        ct.ThrowIfCancellationRequested();
        var session = await Task.Run(() => MacMediaImport.Recognize(file, Recognizer!, Models,
            Settings.SpeakerVoices, progress, ct, null), ct);
        session.TemplateId = Settings.DefaultTemplateId;
        return session;
    }
}
