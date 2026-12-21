using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HuiYi;

[Flags]
public enum MeetingDraft { None = 0, Notes = 1, Cleaned = 2, Transcript = 4 }

public sealed record GroupExportBinding(string Folder, MeetingDraft Drafts)
{
    public bool Includes(MeetingDraft draft) => (Drafts & draft) != 0;

    public string Subfolder(MeetingDraft draft) => Drafts is MeetingDraft.None or MeetingDraft.Notes or MeetingDraft.Cleaned or MeetingDraft.Transcript
        ? "" : draft switch
    {
        MeetingDraft.Notes => "Notes",
        MeetingDraft.Cleaned => "Cleaned",
        MeetingDraft.Transcript => "Transcript",
        _ => throw new ArgumentOutOfRangeException(nameof(draft)),
    };
}

public sealed partial class SessionStore
{
    internal sealed record GroupDestination(string GroupId, GroupExportBinding Binding, bool Legacy);
    private sealed class PendingGroupExport(Session owner, Session saved, GroupDestination destination)
    {
        internal Session Owner { get; } = owner;
        internal Session Saved { get; } = saved;
        internal GroupDestination Destination { get; } = destination;
        internal bool Failed { get; set; }
    }

    private readonly object groupExportFileGate = new();
    private readonly Dictionary<(string Id, MeetingDraft Draft), PendingGroupExport> groupExports = [];
    private readonly HashSet<Task> groupExportTasks = [];

    internal Func<SpeakerDisplayMode> GroupExportSpeakerDisplay { get; set; } = () => SpeakerDisplayMode.Name;

    public void SetGroupExportDefaultSpeakerDisplay(SpeakerDisplayMode mode)
    {
        lock (gate) GroupExportSpeakerDisplay = () => mode;
    }
    public event Action<string, MeetingDraft, bool>? GroupExportFailed;
    public event Action<string, MeetingDraft>? GroupExportRetried;

    public (GroupExportBinding? Binding, bool Legacy) GetGroupExportBinding(string groupId)
    {
        lock (gate)
        {
            if (organization.ExportBindings?.GetValueOrDefault(groupId) is { } binding) return (binding, false);
            return organization.ExportFolders?.GetValueOrDefault(groupId) is { } folder
                ? (new(folder, MeetingDraft.Notes), true) : (null, false);
        }
    }

    public string? GroupExportFolder(string groupId) => GetGroupExportBinding(groupId).Binding?.Folder;

    // Existing Mac folder picker keeps any options already set on this device.
    public void SetGroupExportFolder(string groupId, string? folder) => SetGroupExportBinding(groupId, folder == null ? null :
        new(folder, GetGroupExportBinding(groupId).Binding?.Drafts ?? MeetingDraft.Notes));

    public void SetGroupExportBinding(string groupId, GroupExportBinding? binding) => ChangeOrganization(next =>
    {
        RequireGroup(next, groupId);
        next.ExportFolders?.Remove(groupId);
        if (binding == null || binding.Drafts == MeetingDraft.None)
        {
            next.ExportBindings?.Remove(groupId);
            return;
        }
        if ((binding.Drafts & ~SessionGroupExport.AllDrafts) != 0) throw new ArgumentOutOfRangeException(nameof(binding));
        var normalized = binding with { Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(binding.Folder)) };
        if (next.ExportBindings?.GetValueOrDefault(groupId) != normalized)
            (next.ExportBindings ??= [])[groupId] = normalized;
    });

    private GroupDestination? ExportDestination(string id)
    {
        if (organization.Sessions.GetValueOrDefault(id)?.GroupId is not { } groupId) return null;
        var (binding, legacy) = GetGroupExportBinding(groupId);
        return binding == null ? null : new(groupId, binding, legacy);
    }

    private bool SameDestination(string id, GroupDestination expected) => ExportDestination(id) is { } current
        && current.GroupId == expected.GroupId && current.Legacy == expected.Legacy
        && (current.Legacy ? current.Binding == expected.Binding : ReferenceEquals(current.Binding, expected.Binding));

    /// Called with gate held, only after the corresponding session.json write succeeds.
    private void QueueGroupExport(Session owner, MeetingDraft draft, GroupDestination? destination, bool retry = false)
    {
        if (destination == null || !destination.Binding.Includes(draft) || !SameDestination(owner.Id, destination)
            || owner.EndedAt == null || !TranscriptExport.IsAvailable(owner, draft)) return;
        if (draft == MeetingDraft.Transcript) failedTranscriptSaves.Remove(owner.Id);
        var job = new PendingGroupExport(owner, Snapshot(owner.Id)!, destination);
        var key = (owner.Id, draft);
        groupExports[key] = job;
        StartGroupExport(key, job, retry);
    }

    public IReadOnlyList<MeetingDraft> FailedGroupExports(string id)
    {
        lock (gate)
        {
            var failed = groupExports.Where(entry => entry.Key.Id == id && entry.Value.Failed && ExportIsCurrent(entry.Key, entry.Value))
                .Select(entry => entry.Key.Draft);
            if (failedTranscriptSaves.GetValueOrDefault(id) is { } ending && CanRetryTranscriptSave(ending))
                failed = failed.Append(MeetingDraft.Transcript).Distinct();
            return failed.ToArray();
        }
    }

    public void RetryGroupExport(string id, MeetingDraft draft)
    {
        var key = (id, draft);
        lock (gate)
        {
            if (draft == MeetingDraft.Transcript && failedTranscriptSaves.GetValueOrDefault(id) is { } ending && CanRetryTranscriptSave(ending))
            {
                failedTranscriptSaves.Remove(id);
                TrackGroupExportTask(Task.Run(() =>
                {
                    lock (gate)
                    {
                        if (CanRetryTranscriptSave(ending)) SaveEndedTranscriptLocked(ending, export: true, retry: true);
                    }
                }));
                return;
            }
            if (groupExports.GetValueOrDefault(key) is not { Failed: true } job || !ExportIsCurrent(key, job)) return;
            job.Failed = false;
            StartGroupExport(key, job, retry: true);
        }
    }

    private bool CanRetryTranscriptSave(TranscriptEnding ending) => IsSameEnding(ending)
        && ending.Destination is { } destination && SameDestination(ending.Owner.Id, destination);

    private bool ExportIsCurrent((string Id, MeetingDraft Draft) key, PendingGroupExport job)
    {
        var current = Get(key.Id);
        var saved = job.Saved;
        if (current == null || current != job.Owner || current.EndedAt == null || current.EndedAt != saved.EndedAt
            || current.LocalTranscript?.Revision != saved.LocalTranscript?.Revision || !SameDestination(key.Id, job.Destination)
            || !TranscriptExport.IsAvailable(current, key.Draft)) return false;
        return key.Draft switch
        {
            MeetingDraft.Notes => ReferenceEquals(current.Notes, saved.Notes),
            MeetingDraft.Cleaned => ReferenceEquals(current.Cleaned, saved.Cleaned),
            MeetingDraft.Transcript => SameTranscriptDraft(current, saved),
            _ => false,
        };
    }

    private void StartGroupExport((string Id, MeetingDraft Draft) key, PendingGroupExport job, bool retry)
    {
        var task = Task.Run(() =>
        {
            bool IsCurrent() => ReferenceEquals(groupExports.GetValueOrDefault(key), job) && ExportIsCurrent(key, job);
            bool? written;
            while (true)
            {
                var defaultMode = GroupExportSpeakerDisplay();
                Session snapshot;
                SpeakerDisplayMode mode;
                lock (gate)
                {
                    if (!IsCurrent())
                    {
                        if (ReferenceEquals(groupExports.GetValueOrDefault(key), job)) groupExports.Remove(key);
                        return;
                    }
                    mode = SpeakerLabels.DisplayModeOf(job.Owner, defaultMode);
                    snapshot = job.Saved.ShallowCopy();
                    snapshot.SpeakerDisplay = mode;
                }
                var markdown = TranscriptExport.Markdown(snapshot, key.Draft, mode);
                var refreshDisplay = false;
                lock (groupExportFileGate)
                {
                    written = markdown == null ? null : SessionGroupExport.TryWrite(snapshot, key.Draft, Folder(key.Id), job.Destination.Binding, markdown, publish: write =>
                    {
                        lock (gate)
                        {
                            if (!IsCurrent()) return false;
                            refreshDisplay = SpeakerLabels.DisplayModeOf(job.Owner, GroupExportSpeakerDisplay()) != mode;
                            if (refreshDisplay) return false;
                            write();
                            return true;
                        }
                    });
                    if (refreshDisplay) continue;
                    lock (gate)
                    {
                        if (!ReferenceEquals(groupExports.GetValueOrDefault(key), job)) return;
                        if (written == false && IsCurrent()) job.Failed = true;
                        else groupExports.Remove(key);
                    }
                }
                break;
            }
            if (job.Failed) GroupExportFailed?.Invoke(key.Id, key.Draft, false);
            else if (written == true && retry) GroupExportRetried?.Invoke(key.Id, key.Draft);
        });
        TrackGroupExportTask(task);
    }

    private void TrackGroupExportTask(Task task)
    {
        groupExportTasks.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (gate) groupExportTasks.Remove(completed);
            if (completed.Exception is { } error) Log.Debug($"group export: {error.GetBaseException().GetType().Name}");
        }, TaskScheduler.Default);
    }

    public async Task WaitGroupExportsAsync()
    {
        while (true)
        {
            Task[] active;
            lock (gate) active = groupExportTasks.Where(task => !task.IsCompleted).ToArray();
            if (active.Length == 0) return;
            await Task.WhenAll(active).ConfigureAwait(false);
        }
    }
}

public static class SessionGroupExport
{
    public const MeetingDraft AllDrafts = MeetingDraft.Notes | MeetingDraft.Cleaned | MeetingDraft.Transcript;
    internal const string IndexName = "group-draft-exports.json";
    private static readonly StringComparer FilePaths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private sealed record IndexEntry(string Name, string? Previous);

    internal static bool? TryWrite(Session session, MeetingDraft draft, string meetingFolder, GroupExportBinding binding,
        string markdown, Func<Action, bool> publish)
    {
        try
        {
            if (!Directory.Exists(binding.Folder)) throw new DirectoryNotFoundException();
            var subfolder = binding.Subfolder(draft);
            var folder = Path.Combine(binding.Folder, subfolder);
            if (subfolder.Length != 0)
            {
                var directory = Directory.CreateDirectory(folder);
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Draft directory is a link.");
            }
            var resolved = RecordingBackup.ResolveDirectory(folder);
            var key = (OperatingSystem.IsWindows() ? resolved.ToUpperInvariant() : resolved) + "\n" + draft;
            // The legacy mixed Markdown and its index are not part of this ownership namespace.
            var indexPath = Path.Combine(meetingFolder, IndexName);
            var exports = File.Exists(indexPath)
                ? JsonSerializer.Deserialize<Dictionary<string, IndexEntry>>(File.ReadAllText(indexPath), Json.Options) ?? throw new JsonException()
                : [];
            var owner = $"<!-- HuiYi draft {Convert.ToBase64String(Encoding.UTF8.GetBytes(session.Id))} {draft} ";
            var previous = exports.GetValueOrDefault(key);
            var oldPath = IndexedFile(previous?.Name);
            var name = session.SuggestedFileName(".md");
            var target = Path.Combine(folder, name);
            for (var n = 2; Occupied(target) && !Owns(target, owner); n++)
                target = Path.Combine(folder, MeetingFileName.Numbered(name, n));

            // Reuse a numbered export even when the original collision has since disappeared.
            if (oldPath != null && SameSuggestedName(Path.GetFileName(oldPath), name)) target = oldPath;
            else if (!Occupied(target))
            {
                // The Markdown may have landed before an interrupted index commit.
                target = Directory.EnumerateFiles(folder, "*.md")
                    .Where(p => SameSuggestedName(Path.GetFileName(p), name)).Order(StringComparer.Ordinal)
                    .FirstOrDefault(p => Owns(p, owner)) ?? target;
            }
            var retired = !FilePaths.Equals(oldPath, target) ? oldPath : null;
            var older = IndexedFile(previous?.Previous);
            var payload = owner + Integrity(markdown) + " -->\n" + markdown;
            if (!publish(() => AtomicWrite(target, payload, temporary => File.Move(temporary, target, overwrite: Owns(target, owner)))))
                return null;
            if (older != null && !FilePaths.Equals(older, target) && !FilePaths.Equals(older, retired) && Owns(older, owner)) File.Delete(older);
            exports[key] = new(Path.GetFileName(target), retired == null ? null : Path.GetFileName(retired));
            AtomicWrite(indexPath, JsonSerializer.Serialize(exports, Json.Options), temporary => File.Move(temporary, indexPath, overwrite: true));
            if (retired != null && Owns(retired, owner)) File.Delete(retired);
            return true;

            string? IndexedFile(string? filename)
            {
                if (filename == null || Path.GetFileName(filename) != filename || !filename.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return null;
                var path = Path.Combine(folder, filename);
                return Owns(path, owner) ? path : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException or System.Security.SecurityException)
        {
            Log.Debug($"group export: {e.GetType().Name}");
            return false;
        }
    }

    private static bool SameSuggestedName(string actual, string suggested)
    {
        if (actual == suggested) return true;
        var prefix = Path.GetFileNameWithoutExtension(suggested) + " (";
        return actual.StartsWith(prefix, StringComparison.Ordinal) && actual.EndsWith(").md", StringComparison.Ordinal)
            && actual.Length > prefix.Length + 4
            && int.TryParse(actual.AsSpan(prefix.Length, actual.Length - prefix.Length - 4), out var number) && number >= 2;
    }

    private static bool Occupied(string path) => File.Exists(path) || Directory.Exists(path);

    private static string Integrity(string markdown) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(markdown)));

    private static bool Owns(string path, string owner)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
        using var reader = File.OpenText(path);
        var marker = reader.ReadLine();
        // The integrity field also catches local edits that left the ownership line in place.
        return marker is { } && marker.Length == owner.Length + 68 && marker.StartsWith(owner, StringComparison.Ordinal)
            && marker.EndsWith(" -->", StringComparison.Ordinal)
            && marker.AsSpan(owner.Length, 64).SequenceEqual(Integrity(reader.ReadToEnd()));
    }

    private static void AtomicWrite(string path, string text, Action<string> publish)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".huiyi-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            publish(temporary);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
