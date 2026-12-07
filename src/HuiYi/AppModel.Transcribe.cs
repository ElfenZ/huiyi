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

    internal async Task<Session> TranscribeMedia(string path, IProgress<double> progress, CancellationToken token, string? saveAudioWavPath)
    {
        var explicitModel = Settings.ExplicitTranscribeModel();
        var target = Settings.LocalTranscribeModel();
        bool cloud = explicitModel == null && ActiveAsrBackend != AsrBackends.Local;
        var reusable = cloud ? Recognizer : Recognizer is Recognizer local && local.Model == target ? local : null;
        var separate = !cloud && reusable == null;
        lock (transcribeGate)
        {
            if (transcribing != 0 || separate && LiveAsrBusy)
                throw new InvalidOperationException(L.T("请在会议、同声传译和其他转录结束后重试。"));
            transcribing = 1;
            separateTranscriber = separate;
        }
        StateChanged?.Invoke();
        try
        {
            if (cloud && reusable == null)
            {
                if (!await EnsureEngines()) throw new InvalidOperationException(L.T("请先完成识别模型下载"));
                reusable = Recognizer!;
            }
            if (!cloud && (!Models.IsAsrReady(target) || !Models.IsVadReady))
                throw new InvalidOperationException(L.T("请先完成识别模型下载"));
            var language = target == ActiveAsrModel ? Settings.AsrLanguage : null;
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                using var owned = separate ? LoadLocal(target, language) : null;
                return await WindowsMediaImport.Recognize(path, reusable ?? owned!, Models,
                    Settings.SpeakerVoices && Models.IsSpeakerReady, progress, token, saveAudioWavPath);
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

    private MeetingRedo.Plan? RedoMeeting(Func<double, double, float[]> slice, IReadOnlyList<TranscriptLine> lines,
        Voiceprints prints, Recognizer? liveLocal, Action<int, int> step)
    {
        var target = Settings.ExplicitTranscribeModel();
        if (target == null || liveLocal?.Model == target)
            return MeetingRedo.Run(slice, lines, prints.Embed, liveLocal == null ? null : liveLocal.Recognize, step);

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
                    if (transcribing != 0 || LiveAsrBusy)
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
            return owned!.Recognize(samples);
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
