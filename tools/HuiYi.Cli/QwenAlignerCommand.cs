using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using HuiYi;
using HuiYi.Audio;
using HuiYi.Speech;

internal static class QwenAlignerCommand
{
    private const string Service = "http://192.168.233.77:18083";
    internal const string Usage = "qwen-aligner <audio> [--from seconds --to seconds] --out <json>";
    internal sealed record Options(string Input, string Output, double From, double? To);

    internal static Options? Parse(string[] args)
    {
        static bool IsValue(string value) => !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal);
        if (args.Length == 0 || !IsValue(args[0])) return null;
        string? output = null;
        double? from = null;
        double? to = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when output == null && i + 1 < args.Length && IsValue(args[i + 1]):
                    output = args[++i];
                    break;
                case "--from" when from == null && i + 1 < args.Length && ReadSeconds(args[i + 1], out var start):
                    from = start;
                    i++;
                    break;
                case "--to" when to == null && i + 1 < args.Length && ReadSeconds(args[i + 1], out var end):
                    to = end;
                    i++;
                    break;
                default:
                    return null;
            }
        }
        if (output == null || to is { } limit && limit <= (from ?? 0)) return null;
        return new(args[0], output, from ?? 0, to);

        static bool ReadSeconds(string value, out double seconds) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
            && double.IsFinite(seconds) && seconds >= 0;
    }

    internal static async Task<int> Run(string[] args, TextWriter output, CancellationToken token)
    {
        if (Parse(args) is not { } options)
        {
            output.WriteLine(Usage);
            return 2;
        }
        string? priorLocal = null;
        var priorLogging = false;
        try
        {
            var input = Path.GetFullPath(options.Input);
            var destination = Path.GetFullPath(options.Output);
            if (File.Exists(destination) || Directory.Exists(destination))
            {
                output.WriteLine("Output path already exists.");
                return 2;
            }
            if (!File.Exists(input))
            {
                output.WriteLine("Input audio file does not exist.");
                return 2;
            }

            priorLocal = Paths.Local;
            priorLogging = Log.Disabled;
            Log.Disabled = true;
            // This command never authorizes an ffmpeg download. Use an unused path for the
            // extractor's optional lookup, without creating a temporary data directory.
            Paths.Local = Path.Combine(Path.GetTempPath(), $"huiyi-qwen-aligner-{Guid.NewGuid():N}");
            var modelRoot = Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS");
            var models = new ModelStore(modelRoot);
            if (string.IsNullOrWhiteSpace(modelRoot) || !models.IsVadReady)
            {
                output.WriteLine("Silero VAD is not ready. Set HUIYI_LOCAL_MODELS to a directory containing silero_vad.onnx and silero_vad.onnx.ok.");
                return 1;
            }

            var watch = Stopwatch.StartNew();
            using var media = await new WindowsMediaAudioExtractor(padForVad: false).OpenAsync(input, null, token).ConfigureAwait(false);
            var from = Math.Min(options.From, media.DurationSeconds);
            var to = Math.Min(options.To ?? media.DurationSeconds, media.DurationSeconds);
            if (to <= from)
            {
                output.WriteLine("The selected time range is empty.");
                return 2;
            }

            using var window = new WindowSource(media.Source, from, to);
            using var recognizer = new QwenAlignerRecognizer(
                Service, "", QwenAlignerRecognizer.DefaultModel,
                language: null, allowsAnonymous: true);
            using var archive = await MediaImport.PrepareArchive(
                Path.GetFileNameWithoutExtension(input), to - from, window, recognizer, models,
                ArchiveTranscription.DefaultConcurrency, progress: null, token).ConfigureAwait(false);
            var session = await archive.RunAsync(recognizer, vocabulary: null, models, distinguishVoices: models.IsSpeakerReady,
                retryFailed: false, progress: null, token).ConfigureAwait(false);
            watch.Stop();

            var result = Describe(session, from, to, new(archive.SegmentCount, archive.FailedCount, archive.EmptyCount,
                session.Lines.Count, to - from, watch.Elapsed.TotalSeconds, archive.UnreachableService != null));
            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            await using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(stream, result, JsonFormat, token).ConfigureAwait(false);
            output.WriteLine($"Segments: {archive.SegmentCount}; lines: {result.Lines.Length}; failed: {archive.FailedCount}; elapsed: {watch.Elapsed.TotalSeconds:F2} s");
            if (archive.UnreachableService is { } service) output.WriteLine($"Cannot reach {service}.");
            output.WriteLine("T\tEnd\tVoice\tSrc");
            foreach (var line in result.Lines)
                output.WriteLine(FormattableString.Invariant($"{line.T:F3}\t{line.End:F3}\t{(line.Voice?.ToString() ?? "-")}\t{line.Src}"));
            return archive.FailedCount == 0 ? 0 : 1;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            output.WriteLine("Canceled.");
            return 1;
        }
        catch (MediaImportException e)
        {
            output.WriteLine($"Qwen Aligner transcription failed: {e.Message}");
            return 1;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            output.WriteLine($"Cannot run Qwen Aligner transcription ({e.GetType().Name}): {e.Message}");
            return 1;
        }
        finally
        {
            if (priorLocal != null)
            {
                Paths.Local = priorLocal;
                Log.Disabled = priorLogging;
            }
        }
    }

    internal sealed record Line(double T, double? End, int? Voice, string Src);
    internal sealed record Statistics(int Segments, int FailedSegments, int EmptySegments, int Lines,
        double AudioSeconds, double ElapsedSeconds, bool Unreachable);
    internal sealed record Result(string Service, double From, double To, Line[] Lines, Statistics Statistics);
    internal static readonly JsonSerializerOptions JsonFormat = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static Result Describe(Session session, double from, double to, Statistics statistics) =>
        new(Service, from, to, session.Lines.Select(line => new Line(line.T + from, line.End + from, line.Voice, line.Src)).ToArray(), statistics);

    private sealed class WindowSource : IFiniteAudioSource
    {
        private readonly IFiniteAudioSource source;
        private readonly long startSamples;
        private readonly long endSamples;
        private long seen;
        private int finished;

        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
        public event Action? Finished;
        public bool CanWait => source.CanWait;

        public WindowSource(IFiniteAudioSource source, double from, double to)
        {
            this.source = source;
            startSamples = (long)Math.Round(from * Recognizer.SampleRate);
            endSamples = (long)Math.Round(to * Recognizer.SampleRate);
            source.Samples += OnSamples;
            source.Failed += OnFailed;
            source.Finished += OnFinished;
        }

        public void Start() => source.Start();

        public void Stop() => source.Stop();

        public void Dispose()
        {
            source.Samples -= OnSamples;
            source.Failed -= OnFailed;
            source.Finished -= OnFinished;
            source.Stop();
        }

        private void OnSamples(float[] chunk)
        {
            if (Volatile.Read(ref finished) != 0 || chunk.Length == 0) return;
            var chunkStart = Interlocked.Read(ref seen);
            Interlocked.Add(ref seen, chunk.Length);
            var start = Math.Max(0, startSamples - chunkStart);
            var end = Math.Min(chunk.Length, endSamples - chunkStart);
            if (end > start) Samples?.Invoke(start == 0 && end == chunk.Length ? chunk : chunk[(int)start..(int)end]);
            if (chunkStart + chunk.Length >= endSamples) Complete();
        }

        private void OnFinished() => Complete();
        private void OnFailed(string error) => Failed?.Invoke(error);
        private void Complete()
        {
            if (Interlocked.Exchange(ref finished, 1) != 0) return;
            source.Stop();
            // The product file source appends the same two seconds to close the last VAD clip.
            for (var i = 0; i < 20; i++) Samples?.Invoke(new float[Recognizer.SampleRate / 10]);
            Finished?.Invoke();
        }
    }
}
