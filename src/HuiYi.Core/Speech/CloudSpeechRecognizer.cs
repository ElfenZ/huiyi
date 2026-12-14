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
    private readonly Action<bool>? failed;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken stopping;
    private int warned;
    private int disposed;

    protected CloudSpeechRecognizer(string service, ISpeechRecognizer? fallback, Action<bool>? failed, TimeSpan? timeout)
    {
        this.service = service;
        this.fallback = fallback;
        this.failed = failed;
        this.timeout = timeout ?? TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        stopping = lifetime.Token;
    }

    public abstract SpeechCapabilities Capabilities { get; }
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; init; }

    public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None);

    public Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples, token, null);

    /// Decodes a clip within its request budget, using the scoped vocabulary and optional local fallback.
    public Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        Recognize(samples, token, vocabulary, allowFallback: true);

    internal Recognized RecognizeRemoteOnly(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary) =>
        Recognize(samples, token, vocabulary, allowFallback: false);

    private Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary, bool allowFallback)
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
                var result = RequestAsync(samples, deadline.Token, vocabulary).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                Log.Debug($"asr: {service} completed in {watch.ElapsedMilliseconds} ms");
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
            catch (CloudRequestException e)
            {
                var status = e.Status is { } code ? $", {code}" : "";
                Log.Debug($"asr: {service} failed ({e.Kind}{status}) in {watch.ElapsedMilliseconds} ms");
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
        if (fallback is IDeferredSpeechFallback deferred)
        {
            var result = deferred.TryRecognize(samples, token, vocabulary);
            token.ThrowIfCancellationRequested();
            if (stopping.IsCancellationRequested) return new("", "");
            // Report a load failure even if an earlier clip successfully fell back (or vice versa).
            var flag = result != null ? 1 : 2;
            if ((Interlocked.Or(ref warned, flag) & flag) == 0) failed?.Invoke(result != null);
            return result ?? new("", "");
        }
        if (Interlocked.Exchange(ref warned, 1) == 0) failed?.Invoke(fallback != null);
        return fallback?.Recognize(samples, token, vocabulary) ?? new("", "");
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

    protected static string? LanguageHint(string? value)
    {
        var code = value?.Trim().Split('-')[0].ToLowerInvariant();
        return code is { Length: 2 or 3 } && code != "auto" && code.All(char.IsAsciiLetterLower) ? code : null;
    }

    protected static string RecognizedLanguage(string? code, string text) =>
        LanguageHint(code) != null ? Languages.TranslationCode(code!) : Languages.FromRecognizer(null, text, multilingual: true);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        lifetime.Dispose();
        fallback?.Dispose();
    }
}

// Only locally defined kinds and numeric status codes may reach the log.
internal sealed class CloudRequestException(string kind, int? status = null, bool retryable = true) : Exception(kind)
{
    public string Kind { get; } = kind;
    public int? Status { get; } = status;
    public bool Retryable { get; } = retryable;

    public static bool TransientStatus(int status) => status is 408 or 429 || status >= 500;
}
