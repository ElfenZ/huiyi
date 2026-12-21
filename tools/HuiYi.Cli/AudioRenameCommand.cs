using HuiYi;
using System.Text.Json;

internal static class AudioRenameCommand
{
    public static int Run(string[] args)
    {
        string? directory = null, rollback = null;
        bool dryRun = false, apply = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data-dir" when directory == null && i + 1 < args.Length && !args[i + 1].StartsWith("--"):
                    directory = args[++i];
                    break;
                case "--rollback" when rollback == null && i + 1 < args.Length && !args[i + 1].StartsWith("--"):
                    rollback = args[++i];
                    break;
                case "--apply" when !apply: apply = true; break;
                case "--dry-run" when !dryRun: dryRun = true; break;
                default: return Usage();
            }
        }
        directory ??= Environment.GetEnvironmentVariable("HUIYI_DATA");
        if (string.IsNullOrWhiteSpace(directory) || (apply && dryRun) || (rollback != null && (apply || dryRun))) return Usage();
        try
        {
            if (rollback != null)
            {
                Console.WriteLine($"Restored: {AudioRename.Move(AudioRename.ReadPlan(rollback), directory, rollback: true)}");
                return 0;
            }
            var plan = AudioRename.Scan(directory);
            foreach (var entry in plan.Entries) Console.WriteLine($"{entry.From} → {entry.To}");
            if (!apply || plan.Entries.Count == 0)
            {
                Console.WriteLine($"{(apply ? "Renamed" : "Preview")}: {plan.Entries.Count}; no files changed.");
                return 0;
            }
            Console.WriteLine($"Recovery map: {AudioRename.WritePlan(plan)}");
            Console.WriteLine($"Renamed: {AudioRename.Move(plan, directory)}");
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine($"rename-audio: {e.Message}");
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: huiyi-cli rename-audio --data-dir <directory> [--dry-run | --apply | --rollback <map.json>]");
        Console.Error.WriteLine("Set --data-dir or HUIYI_DATA explicitly. The default is dry-run.");
        return 2;
    }
}
