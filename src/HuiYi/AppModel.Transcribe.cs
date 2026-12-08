using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    private readonly object transcribeGate = new();
    private int transcribing;
    // Only additional local models prevent a new meeting or speak-back. Reusing the same recognizer
    // does not add another set of model weights to memory.
    private bool separateTranscriber;

    internal bool CanDeleteAsrModel(AsrModel model) => !AsrBusy && model != ActiveAsrModel
        && model != Settings.ExplicitTranscribeModel();

    internal sealed record MediaRecognitionRoute(AsrModel LocalModel, string? LocalLanguage, CloudAsrRoute? Cloud);

    internal MediaRecognitionRoute CaptureMediaRecognitionRoute() => CaptureMediaRecognitionRoute(Settings);

    internal static MediaRecognitionRoute CaptureMediaRecognitionRoute(AppSettings settings)
    {
        var explicitModel = settings.ExplicitTranscribeModel();
        var liveModel = AsrModels.Parse(settings.AsrModel);
        var target = explicitModel ?? liveModel;
        var backend = AsrBackends.Normalize(settings.AsrBackend);
        return new(target, target == liveModel ? settings.AsrLanguage : null,
            explicitModel == null && backend != AsrBackends.Local ? CaptureCloudAsrRoute(settings, backend) : null);
    }

    internal async Task<Session> TranscribeMedia(MediaRecognitionRoute route, string path, IProgress<double> progress,
        CancellationToken token, string? saveAudioWavPath, SpeechVocabulary? meetingVocabulary = null)
    {
        var archived = meetingVocabulary != null;
        var reusable = !archived && route.Cloud == null && Recognizer is Recognizer local && local.Model == route.LocalModel ? local : null;
        var separate = route.Cloud == null && reusable == null;
        lock (transcribeGate)
        {
            if (applyingWindowsAsr || transcribing != 0 || separate && LiveAsrBusy)
                throw new InvalidOperationException(L.T("请在会议、同声传译和其他转录结束后重试。"));
            transcribing = 1;
            separateTranscriber = separate;
        }
        var vocabulary = meetingVocabulary ?? Vocabulary(GlossaryFor(null), route.Cloud != null ? route.Cloud.Language : route.LocalLanguage);
        StateChanged?.Invoke();
        try
        {
            if (!Models.IsVadReady || route.Cloud == null && !Models.IsAsrReady(route.LocalModel))
                throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                // Use the route the user confirmed, even if live settings changed during a download.
                using ISpeechRecognizer? owned = route.Cloud is { } cloud
                    ? LoadCloudRecognizer(cloud, archived || !cloud.AutoFallback ? null : LoadLocalAsrFallback(route.LocalModel, route.LocalLanguage), failed: hasFallback =>
                    {
                        if (hasFallback) LiveCloudFailed(true);
                        else throw new InvalidOperationException(L.T("云识别失败，请检查设置或网络。"));
                    })
                    : separate ? LoadLocal(route.LocalModel, route.LocalLanguage) : null;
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
        Ui(() => StateChanged?.Invoke());
    }

    private MeetingRedo.Plan? RedoMeeting(string id, Func<double, double, float[]> slice, IReadOnlyList<TranscriptLine> lines,
        Voiceprints prints, Recognizer? liveLocal, Action<int, int> step)
    {
        var vocabulary = Vocabulary(GlossaryFor(id));
        var target = Settings.ExplicitTranscribeModel();
        if (target == null || liveLocal?.Model == target)
            return MeetingRedo.Run(slice, lines, prints.Embed, liveLocal == null ? null : samples => liveLocal.Recognize(samples, CancellationToken.None, vocabulary), step);

        Recognizer? owned = null;
        bool acquired = false, unavailable = !Models.IsAsrReady(target.Value);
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
                try { owned = LoadLocal(target.Value, target == ActiveAsrModel ? Settings.AsrLanguage : null); }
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
