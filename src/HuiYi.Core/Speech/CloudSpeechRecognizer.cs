using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace HuiYi.Speech;

/// A paid whole-clip decoder. Owns the optional local fallback; does not use it for successful empty results.
public abstract class CloudSpeechRecognizer : ISpeechRecognizer
{
    /// Shortest configurable cloud request budget; input clips can take up to 12 seconds.
    public const int MinimumTimeoutSeconds = 15;
    /// Default budget for upload and processing in the remote service.
    public const int DefaultTimeoutSeconds = 30;
    /// Upper limit offered by the cloud settings.
    public const int MaximumTimeoutSeconds = 60;

    private readonly string service;
    private readonly TimeSpan timeout;
    private readonly ISpeechRecognizer? fallback;
    private readonly bool ownsFallback;
    private readonly Action<bool>? failed;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken stopping;
    private int warned;
    private int disposed;

    protected CloudSpeechRecognizer(string service, ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout, bool ownsFallback = true)
    {
        this.service = service;
        this.fallback = fallback;
        this.ownsFallback = ownsFallback;
        this.failed = failed;
        this.timeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        stopping = lifetime.Token;
    }

    public AsrModel Model => fallback?.Model ?? AsrModel.SenseVoice;
    public bool IsRemote => true;
    public abstract SpeechCapabilities Capabilities { get; }
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }

    public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None);

    public Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples, token, null);

    /// Decodes a clip within its request budget, using the scoped vocabulary and optional local fallback.
    public Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        Recognize(samples, token, vocabulary, allowFallback: true);

    internal Recognized RecognizeRemoteOnly(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        Recognize(samples, token, vocabulary, allowFallback: false);

    private protected Recognized RecognizeOffline(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary,
        string? address, Func<float[], CancellationToken, SpeechVocabulary?, Task<Recognized>> request) =>
        Recognize(samples, token, vocabulary, allowFallback: true, request, address);

    private Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary, bool allowFallback,
        Func<float[], CancellationToken, SpeechVocabulary?, Task<Recognized>>? offlineRequest = null, string? address = null)
    {
        token.ThrowIfCancellationRequested();
        if (stopping.IsCancellationRequested || samples.Length < Recognizer.SampleRate / 10 ||
            !samples.Any(v => Math.Abs(v) > 1e-5f)) return new("", "");
        for (var attempt = 0; attempt < 2 && !stopping.IsCancellationRequested; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping, token);
            deadline.CancelAfter(timeout);
            var watch = Stopwatch.StartNew();
            try
            {
                var result = (offlineRequest ?? RequestAsync)(samples, deadline.Token, vocabulary).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                Log.Debug($"asr: {service} completed in {watch.ElapsedMilliseconds} ms");
                return ApplyVocabulary(result, vocabulary);
            }
            catch (CloudRequestException e)
            {
                var status = e.Status is { } code ? $", {code}" : "";
                Log.Debug($"asr: {service} failed ({e.Kind}{status}) in {watch.ElapsedMilliseconds} ms");
                if (address != null && e.IsConnectFailure)
                {
                    token.ThrowIfCancellationRequested();
                    throw new MediaImportException(MediaFailure.QwenAlignerUnreachable, address);
                }
                if (!e.Retryable || e.Status == 408) break;
            }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or WebSocketException
                or IOException or JsonException)
            {
                token.ThrowIfCancellationRequested();
                var kind = e is OperationCanceledException && !stopping.IsCancellationRequested ? "timeout" : e.GetType().Name;
                Log.Debug($"asr: {service} failed ({kind}) in {watch.ElapsedMilliseconds} ms");
                // The service may already have billed the clip; do not resend on an ambiguous failure.
                break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (stopping.IsCancellationRequested || !allowFallback) return new("", "");
        return TryRecognizeFallback(fallback, samples, token, vocabulary, notifyUnavailable: true) ?? new("", "");
    }

    internal ISpeechRecognizer? LocalFallback => fallback is { IsRemote: false } ? fallback : null;

    // A live socket may already have uploaded the samples. Only this path narrows the
    // configured fallback to a local decoder; ordinary clips and imports keep their contract.
    internal Recognized? TryRecognizeLocally(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary,
        bool notifyUnavailable = true) => TryRecognizeFallback(LocalFallback, samples, token, vocabulary, notifyUnavailable);

    private Recognized? TryRecognizeFallback(ISpeechRecognizer? decoder, float[] samples, CancellationToken token,
        SpeechVocabulary? vocabulary, bool notifyUnavailable)
    {
        var result = decoder is IDeferredSpeechFallback deferred ? deferred.TryRecognize(samples, token, vocabulary)
            : decoder?.Recognize(samples, token, vocabulary);
        token.ThrowIfCancellationRequested();
        if (stopping.IsCancellationRequested) return null;
        // Report a load failure even if an earlier clip successfully fell back (or vice versa).
        var flag = result != null ? 1 : 2;
        if ((result != null || notifyUnavailable) && (Interlocked.Or(ref warned, flag) & flag) == 0)
            failed?.Invoke(result != null);
        return result;
    }

    // The archive scheduler owns retries. Never turn a failed request into an empty success or use live fallback.
    /// Most clips one pass may have in flight against this service. A service that refuses
    /// concurrent requests lowers the pass to one, whatever the caller asked for.
    internal virtual int MaxConcurrentRequests => ArchiveTranscription.MaximumConcurrency;

    internal async Task<Recognized> RecognizeArchiveSegmentAsync(float[] samples, SpeechVocabulary? vocabulary,
        Action<string> stage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        deadline.CancelAfter(timeout);
        try
        {
            var result = await RequestArchiveAsync(samples, deadline.Token, vocabulary, stage).ConfigureAwait(false);
            // A finalized response is usable even if cancellation raced this continuation.
            return ApplyVocabulary(result, vocabulary);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception) when (deadline.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            throw new CloudRequestException("timeout");
        }
        catch (HttpRequestException e) when (e.StatusCode is { } status)
        {
            throw new CloudRequestException("http_error", (int)status, CloudRequestException.TransientStatus((int)status));
        }
        catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException)
        {
            throw new CloudRequestException("disconnected");
        }
        catch (JsonException) { throw new CloudRequestException("invalid_response"); }
    }

    internal Recognized ApplyVocabulary(Recognized result, SpeechVocabulary? vocabulary)
    {
        // A timed-segment decoder lays its lines out from the raw pieces: the glossary runs per line
        // there, so a replacement never moves another line's offsets.
        if (Capabilities.HasFlag(SpeechCapabilities.TimedSegments)) return result;
        if ((vocabulary?.Fix ?? Fix) is not { } fix || result.Text.Length == 0) return result;
        try
        {
            var (text, fixes) = fix(result.Text);
            return result with { Text = text, Fixes = fixes.Count == 0 ? null : fixes };
        }
        catch (Exception e)
        {
            Log.Debug($"asr: glossary fix failed ({e.GetType().Name})");
            return result;
        }
    }

    private protected virtual Task<Recognized> RequestArchiveAsync(float[] samples, CancellationToken token,
        SpeechVocabulary? vocabulary, Action<string> stage)
    {
        stage("request");
        return RequestAsync(samples, token, vocabulary);
    }

    public async Task<RemoteAsrTestResult> TestConnectionAsync(CancellationToken token)
    {
        var tone = new float[Recognizer.SampleRate * 2];
        for (var i = 0; i < tone.Length; i++)
            tone[i] = .03f * MathF.Sin(2 * MathF.PI * 440 * i / Recognizer.SampleRate);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        deadline.CancelAfter(timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            await RequestAsync(tone, deadline.Token, vocabulary: null).ConfigureAwait(false);
            return new(true, Localization.L.F("连接成功（{0} ms）", watch.ElapsedMilliseconds), watch.ElapsedMilliseconds);
        }
        catch (CloudRequestException e)
        {
            var message = e.Status is { } status ? $"HTTP {status}" : Localization.L.T("远程 ASR 连接测试失败");
            return new(false, message, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(false, Localization.L.T("连接超时"), watch.ElapsedMilliseconds);
        }
        catch (Exception e) when (e is HttpRequestException or WebSocketException or IOException or JsonException or InvalidOperationException)
        {
            return new(false, Localization.L.T("远程 ASR 连接测试失败"), watch.ElapsedMilliseconds);
        }
    }

    protected abstract Task<Recognized> RequestAsync(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary);

    protected internal static string? LanguageHint(string? value)
    {
        var code = value?.Trim().Split('-')[0].ToLowerInvariant();
        return code is { Length: 2 or 3 } && code != "auto" && code.All(char.IsAsciiLetterLower) ? code : null;
    }

    protected internal static string RecognizedLanguage(string? code, string text) =>
        LanguageHint(code) != null ? Languages.TranslationCode(code!) : Languages.FromRecognizer(null, text, multilingual: true);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        lifetime.Dispose();
        if (ownsFallback) fallback?.Dispose();
    }
}

internal enum CloudQuotaFailure { None, Throttled, Exhausted }

// Only locally defined kinds and numeric status codes may reach the log.
internal sealed class CloudRequestException(string kind, int? status = null, bool retryable = true,
    CloudQuotaFailure? quota = null) : Exception(kind)
{
    public string Kind { get; } = kind;
    public int? Status { get; } = status;
    public CloudQuotaFailure Quota { get; } = quota ?? (status == 429 && retryable ? CloudQuotaFailure.Throttled : CloudQuotaFailure.None);
    public bool RateLimited => Retryable && Quota == CloudQuotaFailure.Throttled;
    public bool Retryable { get; } = retryable && quota != CloudQuotaFailure.Exhausted;
    public bool IsConnectFailure => Status == null && Kind is "connect_failed" or "connect_timeout";

    public static bool TransientStatus(int status) => status is 408 or 429 || status >= 500;
}
