using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace HuiYi.Speech;

/// A paid whole-clip decoder. Owns the optional local fallback; does not use it for successful empty results.
public abstract class CloudSpeechRecognizer : ISpeechRecognizer
{
    /// Shortest deadline offered for cloud clips, which can themselves be 10–12 seconds long.
    public const int MinimumTimeoutSeconds = 15;
    /// Default request budget in seconds, including upload and service processing.
    public const int DefaultTimeoutSeconds = 30;
    /// Upper limit for a configured cloud deadline.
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

    /// Reports the model identifier used by existing callers.
    public AsrModel Model => AsrModel.SenseVoice;
    /// Reports whether audio is decoded by a network service.
    public bool IsRemote => true;
    /// Reports whether recognition is billed and returns token timings.
    public abstract SpeechCapabilities Capabilities { get; }
    /// Default glossary correction for calls without task-scoped vocabulary.
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }

    /// Decodes the supplied 16 kHz PCM clip.
    public Recognized Recognize(float[] samples) => Recognize(samples, CancellationToken.None);

    /// Decodes the supplied 16 kHz PCM clip.
    public Recognized Recognize(float[] samples, CancellationToken token) => Recognize(samples, token, null);

    /// Decodes the supplied 16 kHz PCM clip.
    public Recognized Recognize(float[] samples, CancellationToken token, SpeechVocabulary? vocabulary)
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
                // The service may already have billed the clip, so do not resend on an ambiguous failure.
                break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (stopping.IsCancellationRequested) return new("", "");
        if (Interlocked.Exchange(ref warned, 1) == 0) failed?.Invoke(fallback != null);
        return fallback?.Recognize(samples, token, vocabulary) ?? new("", "");
    }

    /// Tests the service using a generated tone, without sending meeting audio.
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
        catch (Exception e) when (e is HttpRequestException or WebSocketException
            or IOException or JsonException or InvalidOperationException)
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

    /// Releases recognizer resources and cancels owned work.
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
    /// Safe category for logging without provider response text.
    public string Kind { get; } = kind;
    /// Numeric response status if available.
    public int? Status { get; } = status;
    /// Indicates an explicitly transient service failure.
    public bool Retryable { get; } = retryable;

    /// Identifies HTTP service errors eligible for retry.
    public static bool TransientStatus(int status) => status is 408 or 429 || status >= 500;
}
