using System.IO;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

/// The steps of importing or transcribing media, for whoever shows progress (the import window's status line).
public enum ImportStage
{
    PreparingModels,
    Downloading,
    Recognizing,
    SavingAudio,
}

public sealed partial class AppModel
{
    /// Imports a media file (or, with `remote`, a video link) as a new meeting and returns its id. `stage` is called inline,
    /// on the caller's context, as each step starts; `progress` goes from 0 to 1 while recognizing. The temporary files are
    /// removed whatever happens. A supplied `save` publishes the recognized meeting instead of the default ungrouped import.
    /// Errors may mention private file paths, so callers log only the exception type.
    public async Task<string> ImportMedia(string input, bool remote, bool keepAudio, Action<ImportStage>? stage,
        IProgress<double> progress, CancellationToken ct, Func<long, CancellationToken, Task<bool>>? ffmpegConsent = null,
        IProgress<FfmpegImportStage>? ffmpegStages = null, Func<bool>? sonioxConsent = null,
        IProgress<SonioxFileProgress>? sonioxProgress = null, Func<Session, string>? save = null)
    {
        var route = CaptureMediaRecognitionRoute();
        if (route.IsSonioxFile && sonioxConsent?.Invoke() != true)
            throw new OperationCanceledException(L.T("已取消导入"));
        using var weights = ReserveImportWeights(route);
        string? directory = null;
        var audioWork = keepAudio ? Path.Combine(Path.GetTempPath(), $"HuiYi-import-audio-{Guid.NewGuid():N}") : null;
        var tempWav = route.IsSonioxFile || audioWork == null ? null : audioWork + ".wav";
        var sonioxArchive = route.IsSonioxFile && audioWork != null ? audioWork + ".archive" : null;
        string? title = null;
        async Task<string> ResolveInput()
        {
            if (!remote) return input;
            stage?.Invoke(ImportStage.Downloading);
            directory = Path.Combine(Path.GetTempPath(), "HuiYi-import-" + Guid.NewGuid().ToString("N"));
            var downloaded = await VideoDownload.Download(input, directory, ct);
            title = downloaded.Title;
            return downloaded.Path;
        }

        try
        {
            var templateId = Settings.DefaultTemplateId;
            stage?.Invoke(ImportStage.PreparingModels);
            var path = await ResolveInput();
            stage?.Invoke(ImportStage.Recognizing);
            var extraction = ffmpegStages == null ? null : new Progress<MediaExtractionStage>(step =>
                ffmpegStages.Report((FfmpegImportStage)step));
            var extractor = new WindowsMediaAudioExtractor(remote ? null : ffmpegConsent, extraction, padForVad: !route.IsSonioxFile);
            var session = await TranscribeMedia(route, path, progress, ct, tempWav, extractor: extractor,
                fileProgress: sonioxProgress, sonioxArchiveFolder: sonioxArchive);
            if (title != null) session.Title = title;
            session.TemplateId = templateId;
            ct.ThrowIfCancellationRequested();
            var id = await Task.Run(() => save == null ? Store.Import(session) : save(session));
            var archive = sonioxArchive == null ? tempWav : AudioArchive.FindAudioFile(sonioxArchive);
            if (archive != null && File.Exists(archive))
            {
                stage?.Invoke(ImportStage.SavingAudio);
                await ArchiveImportedAudio(id, archive, sonioxArchive != null);
            }
            return id;
        }
        finally
        {
            try { if (tempWav != null && File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            if (sonioxArchive != null) { try { Directory.Delete(sonioxArchive, true); } catch { } }
            if (directory != null) { try { Directory.Delete(directory, true); } catch { } }
        }
    }

    /// Keeps the imported audio with the meeting. A failure never blocks the already imported meeting; private paths stay
    /// out of the log.
    private async Task ArchiveImportedAudio(string id, string input, bool preEncoded)
    {
        try
        {
            var archived = await Task.Run(() => Store.ArchiveRecording(id, [input], (folder, tracks) =>
            {
                if (!preEncoded) return WindowsAudioArchive.CompressToLocalArchive(folder, tracks);
                var path = Path.Combine(folder, Path.GetFileName(input));
                File.Copy(input, path);
                return path;
            }));
            if (!string.IsNullOrEmpty(archived))
                Store.SetHasAudio(id, true);
            else
                Log.Debug("import: audio archive skipped (empty)");
        }
        catch (Exception ex)
        {
            Log.Debug($"import: audio archive skipped ({ex.GetType().Name})");
        }
    }

    /// Recognizes a file into a meeting that is not saved anywhere. `progress` goes from 0 to 1.
    public async Task<Session> TranscribeFile(string file, IProgress<double> progress, CancellationToken ct)
    {
        var route = CaptureMediaRecognitionRoute();
        if (route.IsSonioxFile) throw new InvalidOperationException(SonioxFileUi.Confirm());
        using var weights = ReserveImportWeights(route);
        var session = await TranscribeMedia(route, file, progress, ct, null);
        session.TemplateId = Settings.DefaultTemplateId;
        return session;
    }
}
