using System.Diagnostics;
using HuiYi;

internal static class DeliveCommand
{
    public const string Usage = "huiyi-cli import-delive <extracted.json> <mediaRoot> [--no-audio] [--limit N] [--dry-run] [--data-dir <directory>]";

    public static async Task<int> Run(string[] args)
    {
        var dryRun = false;
        var noAudio = false;
        int? limit = null;
        string? explicitDir = null;
        if (args.Length < 2 || args[0].StartsWith("--") || args[1].StartsWith("--")) return Invalid();
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dry-run" when !dryRun: dryRun = true; break;
                case "--no-audio" when !noAudio: noAudio = true; break;
                case "--limit" when limit == null && i + 1 < args.Length && int.TryParse(args[i + 1], out var n) && n > 0:
                    limit = n;
                    i++;
                    break;
                case "--data-dir" when explicitDir == null && i + 1 < args.Length && !args[i + 1].StartsWith("--") && !string.IsNullOrWhiteSpace(args[i + 1]):
                    explicitDir = args[++i];
                    break;
                default: return Invalid();
            }
        }
        var data = explicitDir ?? Environment.GetEnvironmentVariable("HUIYI_DATA");
        if (!dryRun && string.IsNullOrWhiteSpace(data))
        {
            Console.Error.WriteLine("Set HUIYI_DATA or supply --data-dir to write records. Use --dry-run to count without writing.");
            return 2;
        }

        using var cancel = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; cancel.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            SessionStore? store = null;
            if (!dryRun)
            {
                var target = Path.GetFullPath(data!);
                var deliveData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "delive");
                if (IsInside(args[1], target) || IsInside(deliveData, target))
                {
                    Console.Error.WriteLine("The HuiYi data directory must be outside the Delive data and recording directories.");
                    return 2;
                }
                Paths.Roaming = target;
                Paths.Local = target; // Keep the import log inside the chosen data directory as well.
                store = new SessionStore();
            }
            var time = Stopwatch.StartNew();
            var result = await DeliveImport.Run(args[0], args[1], store, noAudio ? null : WindowsAudioArchive.ImportToM4a,
                limit, dryRun ? null : new ConsoleProgress(), cancel.Token);
            Console.WriteLine($"{(dryRun ? "Dry run" : "Import")}: {result.Total} examined, {result.Valid} valid, {result.WithMedia} with source audio; " +
                $"{result.Imported} imported, {result.Existing} already imported, {result.Encoded} recordings encoded, {result.ExistingAudio} already encoded.");
            Console.WriteLine($"Projects: {result.ProjectGroups} valid groups; {result.MatchedProjectRecords} matched records, " +
                $"{result.UnmatchedProjectRecords} with no matching project, " +
                $"{result.Valid - result.MatchedProjectRecords - result.UnmatchedProjectRecords} without projects.");
            if (!dryRun)
                Console.WriteLine($"Organization: {result.CreatedGroups} groups created, {result.GroupedRecords} records grouped, {result.PreservedGroups} existing assignments kept.");
            Console.WriteLine($"Encoded duration: {result.AudioDuration:c}; bytes: {result.AudioBytes}; elapsed: {time.Elapsed:c}.");
            foreach (var issue in result.Issues)
                Console.WriteLine($"Record {issue.Record}{(issue.SourceId == null ? "" : " (" + issue.SourceId + ")")}: {issue.Kind}");
            return 0;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.Error.WriteLine("Interrupted. Run the same command to resume.");
            return 130;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            Console.Error.WriteLine($"Could not import Delive records: {ex.GetType().Name}. Check the backup and directory arguments.");
            return 1;
        }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    private static bool IsInside(string source, string target)
    {
        var relative = Path.GetRelativePath(source, target);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar);
    }

    private static int Invalid()
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private sealed class ConsoleProgress : IProgress<DeliveImportProgress>
    {
        public void Report(DeliveImportProgress value) => Console.Error.WriteLine($"{value.Done}/{value.Total}");
    }
}
