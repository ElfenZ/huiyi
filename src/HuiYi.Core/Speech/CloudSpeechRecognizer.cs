using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace HuiYi.Speech;

/// A paid whole-clip decoder. Owns the optional local fallback; does not use it for successful empty results.
public abstract class CloudSpeechRecognizer : ISpeechRecognizer
{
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
        this.timeout = timeout ?? TimeSpan.FromSeconds(4);
        stopping = lifetime.Token;
    }

    public abstract SpeechCapabilities Capabilities { get; }
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; init; }

    public Recognized Recognize(float[] samples)
    {
        if (stopping.IsCancellationRequested || samples.Length < Recognizer.SampleRate / 10 ||
            !samples.Any(v => Math.Abs(v) > 1e-5f)) return new("", "");
        for (var attempt = 0; attempt < 2 && !stopping.IsCancellationRequested; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(timeout);
            var watch = Stopwatch.StartNew();
            try
            {
                var result = RequestAsync(samples, deadline.Token).GetAwaiter().GetResult();
                Log.Debug($"asr: {service} completed in {watch.ElapsedMilliseconds} ms");
                if (Fix is not { } fix || result.Text.Length == 0) return result;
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
                Log.Debug($"asr: {service} failed ({e.Kind}{(e.Status is { } status ? $", {status}" : "")}) in {watch.ElapsedMilliseconds} ms");
                if (!e.Retryable) break;
            }
            catch (Exception e) when (e is OperationCanceledException or HttpRequestException or WebSocketException
                or IOException or JsonException)
            {
                var kind = e is OperationCanceledException && !stopping.IsCancellationRequested ? "timeout" : e.GetType().Name;
                Log.Debug($"asr: {service} failed ({kind}) in {watch.ElapsedMilliseconds} ms");
            }
        }
        if (stopping.IsCancellationRequested) return new("", "");
        if (Interlocked.Exchange(ref warned, 1) == 0) failed?.Invoke(fallback != null);
        return fallback?.Recognize(samples) ?? new("", "");
    }

    protected abstract Task<Recognized> RequestAsync(float[] samples, CancellationToken token);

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
