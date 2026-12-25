using HuiYi.Localization;
using HuiYi.Speech;
using System.IO;

namespace HuiYi.App;

public sealed partial class AppModel
{
    private readonly object transcribeGate = new();
    private int transcribing;
    private readonly Dictionary<AsrModel, int> reservedImportModels = new();

    internal IDisposable? ReserveImportWeights(MediaRecognitionRoute route)
    {
        AsrModel? target = route.Cloud == null ? route.LocalModel : route.ImportFallbackModel;
        if (target is not { } model) return null;
        lock (transcribeGate)
        {
            if (!Models.IsAsrReady(model)) throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            reservedImportModels[model] = reservedImportModels.GetValueOrDefault(model) + 1;
            return new ImportWeights(this, model);
        }
    }

    private sealed class ImportWeights(AppModel owner, AsrModel model) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.transcribeGate)
                if (--owner.reservedImportModels[model] == 0) owner.reservedImportModels.Remove(model);
        }
    }
    // Only additional local models prevent a new meeting or speak-back. Reusing the same recognizer
    // does not add another set of model weights to memory.
    private bool separateTranscriber;

    internal bool CanDeleteAsrModel(AsrModel model)
    {
        // The retired local 1.7B is kept visible for deletion even if an old choice still names it;
        // active use is already guarded below.
        var selectedInScene = AsrModelPolicy.IsOffered(model) &&
            (model == AppSettings.AsrChoiceLocalModel(RealtimeChoice) || model == AppSettings.AsrChoiceLocalModel(TranscribeChoice));
        lock (transcribeGate) return !reservedImportModels.ContainsKey(model) && !applyingWindowsAsr && loading is not { IsCompleted: false }
        && loadingRealtimeChoice == null && Volatile.Read(ref transcribing) == 0 && Meeting?.IsRedoing != true
        && asrEngines?.HoldsModel(model) != true && !selectedInScene;
    }

    internal sealed record MediaRecognitionRoute(AsrModel LocalModel, string? LocalLanguage, CloudAsrRoute? Cloud)
    {
        internal bool IsSonioxFile => Cloud?.Backend == AsrBackends.Soniox;
        internal SpeechVocabulary? Vocabulary { get; init; }
        internal AsrModel? ImportFallbackModel { get; init; }
    }

    internal MediaRecognitionRoute CaptureMediaRecognitionRoute(string? choice = null, string? sessionId = null, bool localOnly = false, string? project = null)
    {
        var route = CaptureMediaRecognitionRoute(Settings, choice);
        if (localOnly) route = route with { Cloud = null };
        return route with
        {
            ImportFallbackModel = !route.IsSonioxFile && sessionId == null && route.Cloud is { AutoFallback: true } ? FindLocalAsrFallback(route.LocalModel) : null,
            Vocabulary = Vocabulary(sessionId == null && project != null
                ? new(TemplateFor(null).Id, project) : GlossaryFor(sessionId), route.Cloud == null ? route.LocalLanguage : route.Cloud.Language, freeze: true),
        };
    }

    /// Freezes the selected decoder and credential for the duration of an import.
    internal static MediaRecognitionRoute CaptureMediaRecognitionRoute(AppSettings settings, string? choice = null)
    {
        var baseline = AsrModels.Parse(settings.AsrModel);
        if (choice == LegacyImportAsrChoice)
        {
            var key = AIKey.Read(RemoteAsrSettings.KeyId);
            return new(baseline, settings.AsrLanguage, DescribeLegacyImportAsr(settings.RemoteAsr.Clone()) with { ConfirmedKey = () => key });
        }
        choice = choice == null ? settings.TranscribeAsrChoice() : settings.ResolveAsrChoice(choice);
        var target = AppSettings.AsrChoiceLocalModel(choice) ?? baseline;
        var backend = AppSettings.AsrChoiceRemoteBackend(choice);
        return new(target, target == baseline ? settings.AsrLanguage : null,
            backend == null ? null : CaptureCloudAsrRoute(settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice)));
    }

    internal static CloudAsrRoute DescribeLegacyImportAsr(RemoteAsrSettings legacy) =>
        new(LegacyImportAsrChoice, legacy.Language, string.IsNullOrWhiteSpace(legacy.Model) ? legacy.Protocol : legacy.Model)
        {
            Legacy = legacy, AutoFallback = legacy.FallbackToLocal,
        };

    /// One rule everywhere: a service that needs no key is usable too (the self-hosted aligner), and a
    /// built-in service counts by the model it actually runs, not by an empty model box.
    private static bool CanRefineWith(CloudAsrRoute route, string? key) => route.CredentialDestination != null
        && (route.AllowsAnonymous || !string.IsNullOrWhiteSpace(key)) && route.ModelLabel.Length > 0;

    internal Func<float[], CancellationToken, Task<Recognized?>>? CaptureMeetingRefinement(string? effectiveRealtime,
        string? sessionId, string? project, Func<string, bool>? confirm,
        Func<CloudAsrRoute, float[], CancellationToken, SpeechVocabulary?, Recognized>? recognize = null)
    {
        if (confirm == null || !Settings.RefineWithRemoteAsr || AppSettings.AsrChoiceLocalModel(effectiveRealtime) == null
            || AppSettings.AsrChoiceRemoteBackend(TranscribeChoice) == null) return null;
        var route = CaptureMediaRecognitionRoute(sessionId: sessionId, project: project);
        if (route.Cloud is not { } cloud || !CanRefineWith(cloud, cloud.ConfirmedKey?.Invoke())) return null;
        if (!confirm(L.F("本场会议每段本机识别完成的语音及服务支持的热词将发送至 {0}。模型：{1}。取消则仅使用本机实时识别。",
            cloud.Destination, cloud.ModelLabel))) return null;

        return (samples, token) => Task.FromResult<Recognized?>(recognize == null
            ? RecognizeForRefinement(cloud, samples, token, route.Vocabulary)
            : recognize(cloud, samples, token, route.Vocabulary));
    }

    private Recognized RecognizeForRefinement(CloudAsrRoute cloud, float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        using var recognizer = LoadCloudRecognizer(cloud);
        // A timed-segment answer comes back uncorrected (its layout corrects each line). Refinement
        // takes the whole text as one piece, so it applies the glossary itself — once, never twice.
        return SpeechGlossary.CorrectWholeText(recognizer.Recognize(samples, token, vocabulary), vocabulary, recognizer);
    }

    /// Transcribes the confirmed route while keeping live recognition and model ownership separate.
    /// `audioCopyFailed` reports that the optional local audio copy could not be kept; the transcript
    /// itself is unaffected.
    internal async Task<Session> TranscribeMedia(MediaRecognitionRoute route, string path, IProgress<double> progress,
        CancellationToken token, string? saveAudioWavPath, bool archived = false, IMediaAudioExtractor? extractor = null,
        Action? audioCopyFailed = null, IProgress<SonioxFileProgress>? fileProgress = null, string? sonioxArchiveFolder = null)
    {
        var fallbackTarget = archived || route.IsSonioxFile ? null : route.ImportFallbackModel;
        OnDemandLocalAsr? reusable;
        bool separate;
        lock (transcribeGate)
        {
            reusable = null;
            if (!archived && route.Cloud == null && Recognizer is OnDemandLocalAsr local &&
                local.Matches(route.LocalModel, route.LocalLanguage)) reusable = local;
            separate = (route.Cloud == null && reusable == null) || fallbackTarget != null;
            if (shuttingDown || applyingWindowsAsr || loading != null || transcribing != 0 || separate && LiveAsrBusy)
                throw new InvalidOperationException(L.T("请在会议、同声传译和其他转录结束后重试。"));
            transcribing = 1;
            separateTranscriber = separate;
        }
        var vocabulary = route.Vocabulary!;
        try
        {
            StateChanged?.Invoke();
            if (!route.IsSonioxFile && (!Models.IsVadReady || route.Cloud == null && !Models.IsAsrReady(route.LocalModel)))
                throw new InvalidOperationException((route.Cloud == null
                    ? RetiredAsrHintMessage(AppSettings.LocalAsrChoice(route.LocalModel), AsrScene.Transcribe) : null)
                    ?? L.T("请先完成识别模型下载"));
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                if (route.IsSonioxFile)
                    return await TranscribeSonioxFile(route, path, extractor, fileProgress, token, sonioxArchiveFolder, audioCopyFailed);
                // Use the route the user confirmed, even if live settings changed during a download.
                Recognizer? LoadFallback() => fallbackTarget is { } fallback
                    ? LoadLocal(fallback, fallback == route.LocalModel ? route.LocalLanguage : null) : null;
                ISpeechRecognizer? decoder = null;
                if (route.Cloud is { Legacy: { } legacy } previous)
                {
                    decoder = new RemoteAsrRecognizer(legacy, LoadFallback, onRemoteFailure: Say, keyReader: previous.ConfirmedKey)
                    {
                        Fix = vocabulary.Fix,
                    };
                }
                else if (route.Cloud is { } cloud)
                {
                    var deferredFallback = fallbackTarget is { } model
                        ? DeferLocal(model, model == route.LocalModel ? route.LocalLanguage : null) : null;
                    decoder = LoadCloudRecognizer(cloud, deferredFallback, failed: hasFallback =>
                    {
                        if (hasFallback) LiveCloudFailed(true);
                        else throw new InvalidOperationException(L.T("云识别失败，请检查设置或网络。"));
                    });
                }
                else if (separate) decoder = LoadLocal(route.LocalModel, route.LocalLanguage);
                using var owned = decoder;
                return await WindowsMediaImport.Recognize(path, reusable ?? owned!, Models,
                    Settings.SpeakerVoices && Models.IsSpeakerReady, progress, token, saveAudioWavPath, () => vocabulary, extractor,
                    audioCopyFailed);
            }, token);
        }
        finally { EndTranscribing(); }
    }

    internal async Task<(ArchiveTranscription? Work, Session Draft)> TranscribeArchiveCloud(
        MediaRecognitionRoute route, string path, ArchiveTranscription? retry,
        IProgress<double> preparing, IProgress<ArchiveTranscriptProgress> progress, CancellationToken token,
        IProgress<SonioxFileProgress>? fileProgress = null)
    {
        if (route.IsSonioxFile)
            return (null, await TranscribeMedia(route, path, preparing, token, null, archived: true, fileProgress: fileProgress));
        lock (transcribeGate)
        {
            if (shuttingDown || applyingWindowsAsr || loading != null || transcribing != 0)
                throw new InvalidOperationException(L.T("请在会议、同声传译和其他转录结束后重试。"));
            transcribing = 1;
        }
        var distinguishVoices = retry == null && Settings.SpeakerVoices && Models.IsSpeakerReady;
        try
        {
            StateChanged?.Invoke();
            if (retry == null && !Models.IsVadReady)
                throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            return await Task.Run(async () =>
            {
                using var decoder = LoadCloudRecognizer(route.Cloud!);
                var work = retry;
                try
                {
                    if (work == null)
                    {
                        using var media = await new WindowsMediaAudioExtractor().OpenAsync(path, null, token).ConfigureAwait(false);
                        work = await MediaImport.PrepareArchive(Path.GetFileNameWithoutExtension(path), media.DurationSeconds,
                            media.Source, decoder, Models, ArchiveAsrConcurrency(), preparing, token).ConfigureAwait(false);
                    }
                    var draft = await work.RunAsync(decoder, route.Vocabulary, Models, distinguishVoices,
                        retryFailed: retry != null, progress, token).ConfigureAwait(false);
                    return (work, draft);
                }
                catch
                {
                    if (retry == null) work?.Dispose();
                    throw;
                }
            }, token);
        }
        finally { EndTranscribing(); }
    }

    private Task<Session> TranscribeSonioxFile(MediaRecognitionRoute route, string path, IMediaAudioExtractor? extractor,
        IProgress<SonioxFileProgress>? progress, CancellationToken token, string? archiveFolder, Action? copyFailed)
    {
        Action<string>? prepareArchive = null;
        if (archiveFolder != null) prepareArchive = wav => PrepareSonioxArchive(archiveFolder, wav, token, copyFailed);
        var speakerModels = Settings.SpeakerVoices && Models.IsSpeakerReady ? Models : null;
        var cloud = route.Cloud!;
        return SonioxFileTranscription.RunAsync(path, extractor ?? new WindowsMediaAudioExtractor(padForVad: false),
            CreateSonioxFileClient(cloud.ConfirmedKey?.Invoke() ?? ""), cloud.Language, route.Vocabulary,
            progress, token, prepareArchive, speakerModels, Voices);
    }

    private static void PrepareSonioxArchive(string folder, string wav, CancellationToken token, Action? copyFailed)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (WindowsAudioArchive.CompressToLocalArchive(folder, [wav], reduceEcho: false, shutdown: token) != null) return;
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        { Log.Debug($"import: Soniox local archive preparation failed ({e.GetType().Name})"); }
        copyFailed?.Invoke();
    }

    // Production uses the bound AIKey and the real endpoint; isolated acceptance snapshots supply a handler.
    internal Func<string, SonioxAsyncClient> CreateSonioxFileClient { get; set; } = key => new(key);

    private void EndTranscribing()
    {
        lock (transcribeGate)
        {
            separateTranscriber = false;
            transcribing = 0;
        }
        Ui(() => { StateChanged?.Invoke(); RefreshRealtimeWhenIdle(); });
    }

    private MeetingRedo.Plan? RedoMeeting(string id, Func<double, double, float[]> slice, IReadOnlyList<TranscriptLine> lines,
        Voiceprints prints, OnDemandLocalAsr? primaryLocal, OnDemandLocalAsr? echoLocal, Action<int, int> step)
    {
        var vocabulary = Vocabulary(GlossaryFor(id));
        var reusable = primaryLocal ?? echoLocal;
        var target = Settings.LocalRedoModel(reusable?.Model);
        if (reusable is { } local && local.Model == target)
            return MeetingRedo.Run(slice, lines, prints.Embed,
                samples => local.TryRecognize(samples, CancellationToken.None, vocabulary) ?? new("", ""), step);
        // Automatic cleanup is not a file-model selection. A saved 1.7B choice must not load it here.
        if (!AsrModelPolicy.IsOffered(target) || !Models.IsAsrReady(target))
            return MeetingRedo.Run(slice, lines, prints.Embed, recognize: null, step);

        Recognizer? owned = null;
        bool acquired = false, unavailable = false;
        Recognized Decode(float[] samples)
        {
            // Voice grouping can finish without ASR. Wait to load the second model until a clip
            // actually needs checking; if live capture already started, keep the original text.
            if (unavailable) return new("", "");
            if (!acquired)
            {
                lock (transcribeGate)
                {
                    if (applyingWindowsAsr || transcribing != 0 || LiveAsrBusy)
                    {
                        unavailable = true;
                        return new("", "");
                    }
                    transcribing = 1;
                    separateTranscriber = acquired = true;
                }
                try { owned = LoadLocal(target, target == AsrModels.Parse(Settings.AsrModel) ? Settings.AsrLanguage : null); }
                catch (Exception e)
                {
                    unavailable = true;
                    Log.Debug($"redo: transcription model load failed ({e.GetType().Name})");
                    EndTranscribing();
                    acquired = false;
                    return new("", "");
                }
            }
            return owned!.Recognize(samples, CancellationToken.None, vocabulary);
        }

        try
        {
            return MeetingRedo.Run(slice, lines, prints.Embed, Decode, step);
        }
        finally
        {
            owned?.Dispose();
            if (acquired) EndTranscribing();
        }
    }
}
