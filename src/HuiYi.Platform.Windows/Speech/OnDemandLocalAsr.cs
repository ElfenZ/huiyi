using HuiYi.Localization;

namespace HuiYi.Speech;

/// Keeps Windows engine and UI state alive independently of the native weights.
internal sealed class OnDemandLocalAsr(AsrModel model, string? language, Func<ISpeechRecognizer> load,
    TimeProvider? time = null, Func<Action, bool>? tryWhenIdle = null) : IDeferredSpeechFallback
{
    private static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    private readonly object gate = new();
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private ISpeechRecognizer? decoder;
    private ITimer? timer;
    private long lastDecode;
    private long? failedAt;
    private bool disposed;

    internal AsrModel Model => model;
    internal bool Matches(AsrModel target, string? hint) => Model == target &&
        (AsrModels.IsQwen(Model) || StringComparer.OrdinalIgnoreCase.Equals(
            Recognizer.NormalizeLanguage(language), Recognizer.NormalizeLanguage(hint)));

    internal static AsrModel? FindAvailable(AsrModel preferred, Func<AsrModel, bool> ready) =>
        AsrModels.All.Select(m => m.Model).Where(m => !AsrModels.IsQwen(m)).Prepend(preferred).Distinct()
            .Where(ready).Select(m => (AsrModel?)m).FirstOrDefault();

    public SpeechCapabilities Capabilities => Recognizer.CapabilitiesFor(Model);
    public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None, null);
    public Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples, token, null);
    public Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        TryRecognize(samples, token, vocabulary) ?? throw new InvalidOperationException(L.T("识别模型加载失败"));

    public Recognized? TryRecognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
    {
        token.ThrowIfCancellationRequested();
        if (samples.Length < Recognizer.SampleRate / 10 || !samples.Any(v => Math.Abs(v) > 1e-5f)) return new("", "");
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (disposed) return new("", "");
            if (decoder == null)
            {
                if (failedAt is { } failed && clock.GetElapsedTime(failed) < RetryAfter) return null;
                try { decoder = load(); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    failedAt = clock.GetTimestamp();
                    Log.Debug($"asr: local fallback load failed ({AsrModels.IdOf(Model)}, {e.GetType().Name})");
                    return null;
                }
                failedAt = null;
                timer ??= clock.CreateTimer(_ => CheckIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            try
            {
                token.ThrowIfCancellationRequested();
                return decoder.Recognize(samples, token, vocabulary);
            }
            finally
            {
                lastDecode = clock.GetTimestamp();
                timer!.Change(IdleFor, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void CheckIdle()
    {
        if (tryWhenIdle == null) ReleaseIfIdle();
        else if (!tryWhenIdle(ReleaseIfIdle))
        {
            // An active meeting can have long silences. Recheck later without interrupting it.
            lock (gate)
                if (decoder != null) timer!.Change(IdleFor, Timeout.InfiniteTimeSpan);
        }
    }

    private void ReleaseIfIdle()
    {
        lock (gate)
        {
            if (decoder == null) return;
            // A callback queued before another decode must honor that decode's new deadline.
            var remaining = IdleFor - clock.GetElapsedTime(lastDecode);
            if (remaining > TimeSpan.Zero) timer!.Change(remaining, Timeout.InfiniteTimeSpan);
            else
            {
                ReleaseDecoder();
                Log.Debug($"asr: local {AsrModels.IdOf(Model)} released after idle timeout");
            }
        }
    }

    private void ReleaseDecoder()
    {
        var old = decoder;
        decoder = null;
        try { old?.Dispose(); }
        catch (Exception e) { Log.Debug($"asr: local {AsrModels.IdOf(Model)} release failed ({e.GetType().Name})"); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer?.Dispose();
            ReleaseDecoder();
        }
    }
}

/// An overlapping playback check prefers the local decoder and does not trigger cloud failover.
internal sealed class WindowsEchoAsr(CloudSpeechRecognizer cloud, OnDemandLocalAsr? local) : ISpeechRecognizer
{
    public SpeechCapabilities Capabilities => SpeechCapabilities.None;
    public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None, null);
    public Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples, token, null);
    public Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        local?.TryRecognize(samples, token, vocabulary) ?? cloud.RecognizeRemoteOnly(samples, token, vocabulary);

    // The live engine owns both decoders and can share the local one with failure fallback.
    public void Dispose() { }
}
