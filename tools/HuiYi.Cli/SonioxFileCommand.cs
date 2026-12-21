using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HuiYi;
using HuiYi.Speech;

internal static class SonioxFileCommand
{
    internal const string Usage = "soniox-file <media file> --out <json file> [--confirm-upload] [--no-glossary] [--term <word>]...";
    internal sealed record Options(string Input, string Output, bool ConfirmUpload, bool NoGlossary, IReadOnlyList<string> Terms);

    internal static Options? Parse(string[] args)
    {
        static bool IsValue(string arg) => !string.IsNullOrWhiteSpace(arg) && !arg.StartsWith("--", StringComparison.Ordinal);
        if (args.Length == 0 || !IsValue(args[0])) return null;
        string? output = null;
        var confirmed = false;
        var noGlossary = false;
        var terms = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when output == null && i + 1 < args.Length && IsValue(args[i + 1]):
                    output = args[++i]; break;
                case "--term" when i + 1 < args.Length && IsValue(args[i + 1]):
                    terms.Add(args[++i].Trim()); break;
                case "--confirm-upload" when !confirmed:
                    confirmed = true; break;
                case "--no-glossary" when !noGlossary:
                    noGlossary = true; break;
                default: return null;
            }
        }
        return output == null ? null : new(args[0], output, confirmed, noGlossary, terms);
    }

    internal static async Task<int> Run(string[] args, TextWriter output, CancellationToken token,
        Func<Options, CancellationToken, Task>? submit = null)
    {
        if (Parse(args) is not { } options) { output.WriteLine(Usage); return 2; }
        try
        {
            var input = Path.GetFullPath(options.Input);
            var destination = Path.GetFullPath(options.Output);
            // No download consent and no app settings, keys, or upload path before confirmation.
            using (var media = await new WindowsMediaAudioExtractor(padForVad: false).OpenAsync(input, null, token))
            {
                output.WriteLine($"Audio duration: {media.DurationSeconds.ToString("F3", CultureInfo.InvariantCulture)} s");
                if (!options.ConfirmUpload)
                {
                    output.WriteLine("Nothing was uploaded. Add --confirm-upload to send the full audio to api.soniox.com; Soniox bills by audio duration.");
                    return 0;
                }
                if (media.DurationSeconds > SonioxAsyncClient.MaximumSeconds)
                    throw new SonioxFileException(SonioxFileFailure.DurationLimit);
            }
            if (File.Exists(destination) || Directory.Exists(destination))
            { output.WriteLine("Output path already exists."); return 2; }
            await (submit ?? Submit)(options with { Input = input, Output = destination }, token);
            output.WriteLine("Transcript and diagnostics written.");
            return 0;
        }
        catch (SonioxFileException e)
        { output.WriteLine($"Soniox job did not finish: {e.Failure} (HTTP {e.Status})."); return 1; }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { output.WriteLine("Canceled."); return 1; }
        catch (Exception e) when (e is not OutOfMemoryException)
        { output.WriteLine($"Cannot run Soniox file transcription ({e.GetType().Name})."); return 1; }
    }

    private static async Task Submit(Options options, CancellationToken token)
    {
        // A development run should not write to the app's debug log.
        Log.Disabled = true;
        if (Environment.GetEnvironmentVariable("HUIYI_DATA") is { Length: > 0 } dataDir) Paths.Roaming = dataDir;
        WindowsPlatform.EnsureRegistered();
        var settings = AppSettings.Load(writeMigration: false);
        var binding = settings.WindowsAsrCredentials?.GetValueOrDefault(AsrBackends.Soniox);
        var key = binding == null ? AIKey.Read(SonioxRecognizer.KeyId)
            : binding.Destination == SonioxRecognizer.Endpoint.AbsoluteUri ? AIKey.Read(binding.KeyId) : null;
        if (string.IsNullOrWhiteSpace(key)) throw new SonioxFileException(SonioxFileFailure.Configuration);

        SpeechVocabulary? vocabulary = null;
        if (!options.NoGlossary && settings.GlossaryOn)
        {
            var glossary = new Glossary();
            var context = settings.DefaultTemplateId;
            var active = glossary.ActiveTerms(context);
            vocabulary = new SpeechVocabulary(active, new TermFixer(active).Fix) { HotwordTerms = glossary.HotwordTerms(context) };
        }
        if (options.Terms.Count > 0)
        {
            // CLI hints must not rewrite the returned text; the comparison measures Soniox alone.
            var added = options.Terms.Select(term => new GlossaryTerm { Text = term });
            vocabulary = vocabulary == null
                ? new SpeechVocabulary([], text => (text, [])) { HotwordTerms = added.ToArray() }
                : vocabulary with { HotwordTerms = [.. vocabulary.HotwordTerms, .. added] };
        }
        var models = new ModelStore(Environment.GetEnvironmentVariable("HUIYI_LOCAL_MODELS"));
        var withVoices = settings.SpeakerVoices && models.IsSpeakerReady;
        var stages = new StageTimes();
        SonioxFileDiagnostics? diagnostics = null;
        var session = await SonioxFileTranscription.RunAsync(options.Input, new WindowsMediaAudioExtractor(padForVad: false),
            new SonioxAsyncClient(key), settings.SonioxAsrLanguage, vocabulary, stages, token,
            speakerModels: withVoices ? models : null, library: withVoices ? new VoiceLibrary() : null,
            diagnostics: result => diagnostics = result);
        stages.Finish();
        await using var stream = new FileStream(options.Output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, new
        {
            Lines = session.Lines.Select(line => new { line.T, line.End, line.Voice, line.Src }),
            Statistics = diagnostics,
            StageSeconds = stages.Seconds,
        }, new JsonSerializerOptions { WriteIndented = true }, token);
    }

    private sealed class StageTimes : IProgress<SonioxFileProgress>
    {
        private SonioxFileStage? current;
        private long started;
        public Dictionary<string, double> Seconds { get; } = new();
        public void Report(SonioxFileProgress value)
        {
            if (current == value.Stage) return;
            Finish();
            current = value.Stage;
            started = Stopwatch.GetTimestamp();
        }
        public void Finish()
        {
            if (current is not { } stage) return;
            var name = stage.ToString();
            Seconds[name] = Seconds.GetValueOrDefault(name) + Stopwatch.GetElapsedTime(started).TotalSeconds;
            current = null;
        }
    }
}
