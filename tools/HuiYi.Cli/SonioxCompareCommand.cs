#if WINDOWS
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using HuiYi;
using HuiYi.Audio;
using HuiYi.Speech;
using NAudio.Wave;

internal static class SonioxCompareCommand
{
    private const int Rate = Recognizer.SampleRate;

    public static async Task<int> Run(string[] args)
    {
        var usageOnly = args is ["--usage", _, "--confirm-upload"];
        var options = usageOnly ? null : CompareOptions.Parse(args);
        if (options == null && !usageOnly)
        {
            Console.Error.WriteLine(CompareOptions.Usage);
            Console.Error.WriteLine("soniox-rt-compare --usage <existing-out-dir> --confirm-upload (read-only Soniox usage lookup; no audio)");
            return 2;
        }
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        Log.Disabled = true;
        try
        {
            if (!usageOnly) return await Run(options!, stop.Token);
            return await SonioxCompareBilling.Run(LocalPath(args[1]), () => Credentials().Key, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { Console.Error.WriteLine("Canceled."); return 1; }
        catch (CompareSetupException e) { Console.Error.WriteLine(e.Message); return 1; }
        catch (Exception e) when (e is not OutOfMemoryException)
        { Console.Error.WriteLine($"Experiment failed ({e.GetType().Name}). No provider payload was logged."); return 1; }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static async Task<int> Run(CompareOptions options, CancellationToken token)
    {
        var input = LocalPath(options.Input);
        var output = LocalPath(options.Output);
        if (!File.Exists(input)) throw new CompareSetupException("Audio does not exist.");
        if (options.Confirm && (Directory.Exists(output) || File.Exists(output)))
            throw new CompareSetupException("Use a new output directory so earlier results are not overwritten.");
        var reference = options.Reference == null ? [] : SonioxCompareMetrics.ReadReference(
            File.ReadLines(LocalPath(options.Reference)), options.From * 1000, options.To * 1000);
        if (options.Reference != null && reference.Length == 0) throw new CompareSetupException("No reference rows in the selected range.");
        var modelRoot = Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS");
        if (string.IsNullOrWhiteSpace(modelRoot)) throw new CompareSetupException("Set HUIYI_LOCAL_MODELS to a local Silero fixture directory.");
        var models = new ModelStore(LocalPath(modelRoot));
        if (!models.IsVadReady) throw new CompareSetupException("The local Silero fixture requires silero_vad.onnx and .ok.");
        var temp = Directory.CreateTempSubdirectory("huiyi-soniox-compare-");
        try
        {
            var wav = Path.Combine(temp.FullName, "clip.wav");
            await Decode(input, wav, options.To - options.From, options.From, token);
            byte[] pcm;
            using (var reader = new WaveFileReader(wav))
            {
                if (reader.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, Channels: 1, SampleRate: Rate, BitsPerSample: 16 }
                    || reader.Length <= 0 || reader.Length % 2 != 0 || reader.Length / 2 > Math.Floor((options.To - options.From) * Rate))
                    throw new CompareSetupException("ffmpeg did not produce a nonempty 16 kHz mono PCM16 slice within the requested range.");
                pcm = new byte[checked((int)reader.Length)];
                reader.ReadExactly(pcm);
            }
            var seconds = pcm.Length / (2d * Rate);
            var clips = await Cut(wav, pcm.Length / 2, models, token);
            if (clips.Length == 0) throw new CompareSetupException("No VAD segments in the selected range.");
            var vadSeconds = clips.Sum(c => c.Samples.Length) / (double)Rate;
            var projected = CompareBudget.Price("rt", (options.BaselineOnly ? vadSeconds : 2 * vadSeconds + 2 * seconds))
                + CompareBudget.Price("async", seconds);
            Console.WriteLine(FormattableString.Invariant($"{seconds:F3}s PCM, {clips.Length} VAD segments ({vadSeconds:F3}s), {reference.Length} reference rows; nominal estimate ${projected:F5} (no retries)."));
            if (!options.Confirm) { Console.WriteLine("Local preview only: no settings, credential, uploads, or results written."); return 0; }
            if (projected > CompareBudget.Limit) throw new CompareSetupException("Estimated cost is above $0.30. No uploads attempted.");

            var (settings, key) = Credentials();
            SpeechVocabulary? vocabulary = null;
            if (settings.GlossaryOn)
            {
                var glossary = new Glossary();
                var (terms, hotwords) = glossary.InjectionScope(settings.DefaultTemplateId, project: null);
                vocabulary = new(terms, text => (text, [])) { HotwordTerms = hotwords };
            }
            using var recognizer = new SonioxRecognizer(key, SonioxRecognizer.DefaultModel, settings.SonioxAsrLanguage);
            // Use the product's actual frame, including its language normalization and terms budget.
            var startMethod = typeof(SonioxRecognizer).GetMethod("StartFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var config = (byte[])startMethod.Invoke(recognizer, [vocabulary])!;
            var termCount = System.Text.Json.Nodes.JsonNode.Parse(config)?["context"]?["terms"]?.AsArray().Count ?? 0;
            Directory.CreateDirectory(output);
            using var budget = new CompareBudget(Path.Combine(output, "uploads.tsv"));
            var tasks = new List<Task<CompareArm>>
            {
                Save(SonioxCompareRt.Segmented("A", key, config, clips, false, budget, token)),
                Save(SonioxCompareAsync.Run(key, wav, seconds, settings.SonioxAsrLanguage, vocabulary, clips, budget, token)),
            };
            if (!options.BaselineOnly)
            {
                tasks.Add(Save(SonioxCompareRt.Segmented("A-prime", key, config, clips, true, budget, token)));
                tasks.Add(Save(SonioxCompareRt.Continuous("B", key, config, clips, pcm, false, budget, token)));
                tasks.Add(Save(SonioxCompareRt.Continuous("C", key, config, clips, pcm, true, budget, token)));
            }
            var results = await Task.WhenAll(tasks);
            SonioxCompareReport.Write(output, options, seconds, termCount, reference, results, budget);
            return results.Any(a => a.Rows.All(row => row.Status is "failed" or "timeout" || row.Status.StartsWith("HTTP ")
                || row.Status.StartsWith("Soniox ") || row.Status is "transport" or "invalid wire JSON")) ? 1 : 0;

            async Task<CompareArm> Save(Task<CompareArm> task)
            {
                var result = await task;
                SonioxCompareReport.SaveArm(output, options, result);
                Console.WriteLine(FormattableString.Invariant($"{result.Name}: {result.SentSeconds:F3}s sent, {result.Requests} attempts, {result.FailedRequests} request failures, estimated ${result.EstimatedUsd:F5}."));
                return result;
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    private static (AppSettings Settings, string Key) Credentials()
    {
        // Same read-only settings and DPAPI lookup used by the existing soniox-file command.
        WindowsPlatform.EnsureRegistered();
        var settings = AppSettings.Load(writeMigration: false);
        var binding = settings.WindowsAsrCredentials?.GetValueOrDefault(AsrBackends.Soniox);
        var key = binding == null ? AIKey.Read(SonioxRecognizer.KeyId)
            : binding.Destination == SonioxRecognizer.Endpoint.AbsoluteUri ? AIKey.Read(binding.KeyId) : null;
        if (string.IsNullOrWhiteSpace(key) || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new CompareSetupException("Soniox is not configured for the approved endpoint.");
        return (settings, key);
    }

    private static string LocalPath(string input)
    {
        var path = Path.GetFullPath(input);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new CompareSetupException("Use local file paths, not UNC or network drives.");
        return path;
    }

    private static async Task Decode(string input, string wav, double duration, double from, CancellationToken token)
    {
        var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        string[] ffmpegArgs = ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-protocol_whitelist", "file",
            "-ss", from.ToString("0.#########", CultureInfo.InvariantCulture), "-i", input, "-map", "0:a:0", "-vn", "-map_metadata", "-1",
            "-af", FormattableString.Invariant($"aresample=16000,atrim=end_sample={Math.Floor(duration * Rate)}"),
            "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav];
        foreach (var arg in ffmpegArgs) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception) { throw new CompareSetupException("ffmpeg could not be started. Put ffmpeg on PATH."); }
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
        await error;
        if (process.ExitCode != 0) throw new CompareSetupException($"ffmpeg could not decode the requested audio (exit {process.ExitCode}).");
    }

    private static async Task<CompareClip[]> Cut(string wav, int actualSamples, ModelStore models, CancellationToken token)
    {
        using var stub = new SegmentRecorder();
        using var source = new Pcm16WavSource(wav);
        using var engine = new ListenEngine(stub, models);
        var segments = new List<CompareClip>();
        var failed = false;
        void Fail(string _) { failed = true; engine.CancelInput(); source.Stop(); }
        source.Finished += engine.CompleteInput;
        engine.Failed += Fail;
        engine.Final += segment =>
        {
            var start = (int)Math.Round(segment.Start * Rate);
            var samples = segment.Samples!;
            // The finite source appends silence for the VAD only. Never send it to Soniox.
            var keep = Math.Min(samples.Length, actualSamples - start);
            if (keep > 0) segments.Add(new(new(start * 1000d / Rate, (start + keep) * 1000d / Rate),
                keep == samples.Length ? samples : samples[..keep]));
        };
        engine.Start(source);
        using var cancellation = token.Register(() => { engine.CancelInput(); source.Stop(); });
        await engine.Completion;
        token.ThrowIfCancellationRequested();
        if (failed) throw new CompareSetupException("Offline ListenEngine segmentation failed.");
        return segments.ToArray();
    }

    private sealed class SegmentRecorder : ISpeechRecognizer
    {
        public SpeechCapabilities Capabilities => SpeechCapabilities.Metered | SpeechCapabilities.WordTimestamps;
        public Recognized Recognize(float[] samples) => new("segment", "en");
        public void Dispose() { }
    }
}
#endif

internal sealed class CompareSetupException(string message) : Exception(message);
