using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    private readonly object transcribeGate = new();
    private int transcribing;
    private readonly Dictionary<AsrModel, int> reservedImportModels = new();

    /// Prevents deletion of weights selected for an import before decoding starts.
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

    /// Checks whether a selected or loaded route still needs this model.
    internal bool CanDeleteAsrModel(AsrModel model)
    {
        lock (transcribeGate) return !reservedImportModels.ContainsKey(model) && loading is not { IsCompleted: false }
        && loadingRealtimeChoice == null && Volatile.Read(ref transcribing) == 0 && Meeting?.IsRedoing != true
        && model != loadedLocalModel && model != AppSettings.AsrChoiceLocalModel(RealtimeChoice)
        && model != AppSettings.AsrChoiceLocalModel(TranscribeChoice);
    }

    /// Captures the local or remote decoder chosen for file recognition.
    internal sealed record MediaRecognitionRoute(AsrModel LocalModel, string? LocalLanguage, CloudAsrRoute? Cloud)
    {
        /// Glossary context captured at confirmation time.
        internal SpeechVocabulary? Vocabulary { get; init; }
        /// Ready local model available to a confirmed cloud import.
        internal AsrModel? ImportFallbackModel { get; init; }
    }

    /// Freezes validated model selection and glossary for the requested media task.
    internal MediaRecognitionRoute CaptureMediaRecognitionRoute(string? choice = null, string? sessionId = null, bool localOnly = false)
    {
        var route = CaptureMediaRecognitionRoute(Settings, choice);
        if (localOnly) route = route with { Cloud = null };
        return route with
        {
            ImportFallbackModel = sessionId == null && route.Cloud is { AutoFallback: true } ? FindLocalAsrFallback(route.LocalModel) : null,
            Vocabulary = Vocabulary(GlossaryTemplate(sessionId), route.Cloud?.Language ?? route.LocalLanguage, freeze: true),
        };
    }

    /// Freezes validated model selection and glossary for the requested media task.
    internal static MediaRecognitionRoute CaptureMediaRecognitionRoute(AppSettings settings, string? choice = null)
    {
        choice = choice == null ? settings.TranscribeAsrChoice() : settings.ResolveAsrChoice(choice);
        var baseline = AsrModels.Parse(settings.AsrModel);
        var target = AppSettings.AsrChoiceLocalModel(choice) ?? baseline;
        var backend = AppSettings.AsrChoiceRemoteBackend(choice);
        CloudAsrRoute? cloud = null;
        if (choice == AppSettings.ExistingRemoteAsrChoice)
        {
            var legacy = settings.RemoteAsr.Clone();
            var key = AIKey.Read(RemoteAsrSettings.KeyId);
            cloud = new(AppSettings.ExistingRemoteAsrChoice, legacy.Language, legacy.Model)
            {
                Legacy = legacy, ConfirmedKey = () => key, AutoFallback = legacy.FallbackToLocal,
            };
        }
        else if (backend != null)
            cloud = CaptureCloudAsrRoute(settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice));
        return new(target, target == baseline ? settings.AsrLanguage : null, cloud);
    }

    /// Captures the user-approved destination and vocabulary for this meeting only.
    internal Func<float[], CancellationToken, Task<Recognized?>>? CaptureMeetingRefinement(string? effectiveRealtime,
        string? sessionId, Func<string, bool> confirm,
        Func<CloudAsrRoute, float[], CancellationToken, SpeechVocabulary?, Recognized>? recognize = null)
    {
        if (!Settings.RefineWithRemoteAsr || AppSettings.AsrChoiceLocalModel(effectiveRealtime) == null) return null;
        if (AppSettings.AsrChoiceRemoteBackend(TranscribeChoice) == null)
        {
            // The original provider configuration remains usable without converting or copying its key.
            var config = Settings.RemoteAsr.Clone();
            if (!config.IsConfigured()) return null;
            var key = AIKey.Read(RemoteAsrSettings.KeyId);
            var destination = RemoteAsrRecognizer.ResolveEndpoint(config.BaseUrl, config.Protocol);
            var model = string.IsNullOrWhiteSpace(config.Model) ? config.Protocol : config.Model;
            if (!confirm(L.F("本场会议每段本机识别完成的语音及服务支持的热词将发送至 {0}。模型：{1}。取消则仅使用本机实时识别。",
                destination, model))) return null;
            var vocabulary = Vocabulary(GlossaryTemplate(sessionId), config.Language, freeze: true);
            return (samples, token) => RemoteAsrRecognizer.TranscribeOnceAsync(config, samples,
                text => { var (fixedText, fixes) = vocabulary.Fix(text); return (fixedText, fixes); }, keyReader: () => key, ct: token);
        }
        var route = CaptureMediaRecognitionRoute(sessionId: sessionId);
        if (route.Cloud is not { CredentialDestination: not null } cloud
            || !cloud.AllowsAnonymous && string.IsNullOrWhiteSpace(cloud.ConfirmedKey?.Invoke())
            || cloud.Backend == AsrBackends.OpenAi && string.IsNullOrWhiteSpace(cloud.Model)) return null;
        if (!confirm(L.F("本场会议每段本机识别完成的语音及服务支持的热词将发送至 {0}。模型：{1}。取消则仅使用本机实时识别。",
            cloud.Destination, cloud.ModelLabel))) return null;

        return (samples, token) => Task.FromResult<Recognized?>(recognize == null
            ? RecognizeForRefinement(cloud, samples, token, route.Vocabulary)
            : recognize(cloud, samples, token, route.Vocabulary));
    }

    private Recognized RecognizeForRefinement(CloudAsrRoute cloud, float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        using var recognizer = LoadCloudRecognizer(cloud);
        return recognizer.Recognize(samples, token, vocabulary);
    }

    /// Runs file recognition using the captured route, reusing an idle matching model where possible.
    internal async Task<Session> TranscribeMedia(MediaRecognitionRoute route, string path, IProgress<double> progress,
        CancellationToken token, string? saveAudioWavPath, bool archived = false)
    {
        var fallbackTarget = archived ? null : route.ImportFallbackModel;
        Recognizer? reusable;
        bool separate;
        lock (transcribeGate)
        {
            reusable = !archived && route.Cloud == null && Recognizer is Recognizer local && local.Matches(route.LocalModel, route.LocalLanguage) ? local : null;
            separate = (route.Cloud == null && reusable == null) || fallbackTarget != null;
            if (loading != null || transcribing != 0 || separate && LiveAsrBusy)
                throw new InvalidOperationException(L.T("请在会议、同声传译和其他转录结束后重试。"));
            transcribing = 1;
            separateTranscriber = separate;
        }
        var vocabulary = route.Vocabulary!;
        StateChanged?.Invoke();
        try
        {
            if (!Models.IsVadReady || route.Cloud == null && !Models.IsAsrReady(route.LocalModel))
                throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                // Use the route the user confirmed, even if live settings changed during a download.
                Recognizer? LoadFallback() => fallbackTarget is { } fallback
                    ? LoadLocal(fallback, fallback == route.LocalModel ? route.LocalLanguage : null) : null;
                ISpeechRecognizer? decoder = null;
                if (route.Cloud is { Legacy: { } legacy } old)
                {
                    decoder = new RemoteAsrRecognizer(legacy, LoadFallback, onRemoteFailure: Say, keyReader: old.ConfirmedKey)
                    {
                        Fix = vocabulary.Fix,
                    };
                }
                else if (route.Cloud is { } cloud)
                {
                    decoder = LoadCloudRecognizer(cloud, LoadFallback(), failed: hasFallback =>
                    {
                        if (hasFallback) LiveCloudFailed(true);
                        else throw new InvalidOperationException(L.T("云识别失败，请检查设置或网络。"));
                    });
                }
                else if (separate) decoder = LoadLocal(route.LocalModel, route.LocalLanguage);
                using var owned = decoder;
                return await WindowsMediaImport.Recognize(path, reusable ?? owned!, Models,
                    Settings.SpeakerVoices && Models.IsSpeakerReady, progress, token, saveAudioWavPath, () => vocabulary);
            }, token);
        }
        finally { EndTranscribing(); }
    }

    private void EndTranscribing()
    {
        lock (transcribeGate)
        {
            separateTranscriber = false;
            transcribing = 0;
        }
        Ui(() => { StateChanged?.Invoke(); RefreshRealtimeWhenIdle(); });
    }


}
