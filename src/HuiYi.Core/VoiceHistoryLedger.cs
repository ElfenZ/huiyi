using System.Text.Json;

namespace HuiYi;

internal sealed record VoiceHistoryKey(string SessionId, string VoiceId);

internal sealed class VoiceHistoryLedger
{
    public List<VoiceHistoryKey> Learned { get; set; } = [];
    public PendingEnrollment? Pending { get; set; }
    public sealed record PendingEnrollment(VoiceHistoryKey Key, Guid Stage);

    public static VoiceHistoryLedger Read(string library)
    {
        var path = library + ".history.json";
        VoiceHistoryLedger ledger;
        try
        {
            using var stream = File.OpenRead(path);
            ledger = JsonSerializer.Deserialize<VoiceHistoryLedger>(stream, Json.Options)
                ?? throw new InvalidDataException("Missing voice history ledger.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
        if (ledger.Pending is { } pending)
        {
            // The atomic replacement consumes the unique staging file; that is the commit marker.
            // A surviving stage has never been enrolled, so allow that sample to be retried.
            if (!File.Exists(StagePath(library, pending.Stage))) ledger.Learned.Add(pending.Key);
        }
        return ledger;
    }

    public void SaveEnrollment(string library, VoiceHistoryKey key, List<VoiceProfile> profiles)
    {
        var previous = Pending;
        var path = library + ".history.json";
        var stage = Guid.NewGuid();
        var staged = StagePath(library, stage);
        var journalWritten = false;
        var folder = Path.GetDirectoryName(library);
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        try
        {
            Write(staged, profiles);
            Pending = new(key, stage);
            Write(path + ".tmp", this);
            File.Move(path + ".tmp", path, overwrite: true);
            journalWritten = true;
            File.Move(staged, library, overwrite: true);
        }
        finally
        {
            // Never remove a published stage unless the ledger no longer references it.
            if (!journalWritten) TryDelete(staged);
            else if (previous != null) TryDelete(StagePath(library, previous.Stage));
        }
    }

    private static string StagePath(string library, Guid stage) => $"{library}.history-{stage:N}.tmp";

    private static void Write<T>(string path, T value)
    {
        using var file = File.Create(path);
        JsonSerializer.Serialize(file, value, Json.Options);
        file.Flush(flushToDisk: true);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
