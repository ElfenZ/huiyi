using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using HuiYi;
using HuiYi.Speech;

internal static class SonioxFileCommand
{
    internal const string Usage = "soniox-file <media file> --out <json file> [--confirm-upload]";
    internal sealed record Options(string Input, string Output, bool ConfirmUpload);

    internal static Options? Parse(string[] args)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]) || args[0].StartsWith("--", StringComparison.Ordinal)) return null;
        string? output = null;
        var confirmed = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--out" && output == null && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1])
                && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) output = args[++i];
            else if (args[i] == "--confirm-upload" && !confirmed) confirmed = true;
            else return null;
        }
        return output == null ? null : new(args[0], output, confirmed);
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
        if (Environment.GetEnvironmentVariable("HUIYI_DATA") is { Length: > 0 } dataDir) Paths.Roaming = dataDir;
        WindowsPlatform.EnsureRegistered();
        var settings = AppSettings.Load(writeMigration: false);
        var binding = settings.WindowsAsrCredentials?.GetValueOrDefault(AsrBackends.Soniox);
        var key = binding == null ? AIKey.Read(SonioxRecognizer.KeyId)
            : binding.Destination == SonioxRecognizer.Endpoint.AbsoluteUri ? AIKey.Read(binding.KeyId) : null;
        if (string.IsNullOrWhiteSpace(key)) throw new SonioxFileException(SonioxFileFailure.Configuration);

        SpeechVocabulary? vocabulary = null;
        if (settings.GlossaryOn)
        {
            var glossary = new Glossary();
            var context = settings.DefaultTemplateId;
            var fixer = new TermFixer(glossary.ActiveTerms(context));
            vocabulary = new SpeechVocabulary(glossary.ActiveTerms(context), fixer.Fix) { HotwordTerms = glossary.HotwordTerms(context) };
        }
        var models = new ModelStore();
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
