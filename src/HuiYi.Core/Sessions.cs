using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HuiYi.Localization;

namespace HuiYi;

/// One recognized line. Field names match Cicada's session.json so records stay interchangeable.
public sealed class TranscriptLine
{
    internal TranscriptLine ShallowCopy() => (TranscriptLine)MemberwiseClone();

    public string Id { get; set; } = "";
    /// Seconds from the start of the session.
    public double T { get; set; }
    /// "them" (system audio) or "me" (microphone).
    public string Speaker { get; set; } = "them";
    public string Src { get; set; } = "";
    public string? Dst { get; set; }
    /// A hand-edited translation is independent of the source/cleaned revision.
    public long? TranslationEditUtcTicks { get; set; }
    /// The saved translation predates a user-approved source correction.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? TranslationStale { get; set; }
    public string SrcLang { get; set; } = "auto";
    public string DstLang { get; set; } = "zh-CN";
    public int? Voice { get; set; }
    /// Seconds from the start of the session at which the line ended (not in Cicada's format).
    public double? End { get; set; }
    /// Words the user's glossary corrected in `Src` (not in Cicada's format; absent when none).
    public List<LineFix>? Fixes { get; set; }
    /// Source text before the first positional correction.
    public string? OriginalSource { get; set; }
    /// Marked by the user as a highlight during or after the meeting (omitted when false/null).
    public bool? Starred { get; set; }
}

/// A word the glossary corrected in a line: recognized as `From`, written `To`.
public sealed class LineFix
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";

    /// The corrections still visible in the final text (cleanup may have dropped a piece), one per pair.
    public static List<LineFix>? Kept(IReadOnlyList<TermFix>? fixes, string text)
    {
        if (fixes == null) return null;
        var kept = fixes.Where(f => f.To.Length > 0 && text.Contains(f.To))
            .Select(f => (f.From, f.To)).Distinct().Select(p => new LineFix { From = p.From, To = p.To }).ToList();
        return kept.Count > 0 ? kept : null;
    }

    /// Both lists together, without repeats.
    public static List<LineFix>? Merge(List<LineFix>? a, IReadOnlyList<LineFix>? b)
    {
        if (b == null || b.Count == 0) return a;
        var all = (a ?? []).Concat(b).GroupBy(f => (f.From, f.To)).Select(g => g.First()).ToList();
        return all.Count > 0 ? all : null;
    }
}

/// One screen capture attached to a meeting (stored locally under the meeting folder's snapshots/).
public sealed class MeetingSnapshot
{
    public string Id { get; set; } = "";
    /// Seconds since the start of the meeting when the screenshot was taken.
    public double T { get; set; }
    public string FileName { get; set; } = "";
    /// Optional AI vision description or user caption fused into AI meeting notes.
    public string? Caption { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Session
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public List<TranscriptLine> Lines { get; set; } = [];
    public bool HasAudio { get; set; }
    public MeetingNotes? Notes { get; set; }
    /// The saved notes predate an ordinary source-text edit, without a change to speaker mapping.
    public bool? NotesTextStale { get; set; }
    [JsonIgnore] internal bool NotesAreStale => NotesTextStale == true || LocalTranscript?.NotesStale == true;
    /// 整理稿 (not in Cicada's format; absent until written).
    public CleanTranscript? Cleaned { get; set; }
    /// Synced only for meetings with a manual draft revision.
    public DraftReview? DraftReview { get; set; }
    public List<DraftConflict>? DraftConflicts { get; set; }
    /// Windows Todo Center participation; missing on older or imported meetings means off.
    public bool? IncludeInTodoCenter { get; set; }
    public long? TodoInclusionUtcTicks { get; set; }
    public Dictionary<string, TodoCompletionEdit>? TodoCompletionEdits { get; set; }
    public long? TitleEditUtcTicks { get; set; }
    internal Session ShallowCopy() => (Session)MemberwiseClone();
    public bool? Renamed { get; set; }
    /// UTC timestamp of the last explicit title rename, enabling field-level LWW merge during sync (omitted when null).
    public DateTime? TitleUpdatedAt { get; set; }
    /// The notes template picked for this meeting; nil follows the default.
    public string? TemplateId { get; set; }
    /// Names the user gave voices, keyed by voice id. An empty name means "not the AI's guess": the
    /// voice shows as 发言人 N.
    public Dictionary<string, string>? VoiceNames { get; set; }
    /// Names the AI read from the conversation, keyed by voice id; shown until the user says otherwise.
    public Dictionary<string, VoiceGuess>? VoiceGuesses { get; set; }
    /// Per-meeting speaker display override; null follows AppSettings.SpeakerDisplay.
    public SpeakerDisplayMode? SpeakerDisplay { get; set; }
    /// Personal scratchpad notes jotted by the user during or after the meeting; prioritized by AI notes.
    public string? UserNotes { get; set; }
    /// Normalized speaker voiceprint centroids keyed by voice id (embedding vectors only, never audio),
    /// enabling post-meeting enrollment into the global VoiceLibrary.
    public Dictionary<string, float[]>? VoiceVectors { get; set; }
    /// Screen captures / PPT slides attached during or after the meeting (omitted when null).
    public List<MeetingSnapshot>? Snapshots { get; set; }
    [JsonIgnore] internal SessionStore.TranscriptState? LocalTranscript { get; set; }
    [JsonIgnore] internal SessionStore.GroupDestination? GroupExportDestination { get; set; }
    [JsonIgnore] internal SessionStore.RecordingTitleMove? PendingRecordingTitle { get; set; }
    // A manual merge takes precedence over a queued automatic speaker review.
    internal bool HasExplicitVoiceMerge { get; set; }

    [JsonIgnore] internal bool UsesNotesTitle => !(Renamed ?? IsUserTitle(Title));
    // A reviewed empty transcript may be the deliberate deletion of its last line, not of the meeting.
    [JsonIgnore] internal bool HasSyncableDrafts => EndedAt != null && (Lines.Count > 0 || DraftReview != null);

    private static bool IsUserTitle(string title) => !string.IsNullOrWhiteSpace(title) && !LegacyDefaultTitle.IsMatch(title);
    private static readonly System.Text.RegularExpressions.Regex LegacyDefaultTitle = new(
        @"\A会议 (?:\d{4}年)?\d{1,2}月\d{1,2}日 \d{1,2}:\d{2}\z");

    /// Times are stored in UTC: a live meeting is measured against UtcNow (against local Now it ran 8 h long in China).
    [JsonIgnore] public TimeSpan Duration => (EndedAt ?? DateTime.UtcNow).ToUniversalTime() - StartedAt.ToUniversalTime();

    /// The user's title, generated notes title, or the localized placeholder. Time is shown separately.
    [JsonIgnore]
    public string DisplayTitle => DisplayTitleFor(L.Language);

    public string DisplayTitleFor(string language)
    {
        if (!UsesNotesTitle && !string.IsNullOrWhiteSpace(Title)) return Title;
        if (!string.IsNullOrWhiteSpace(Notes?.Title)) return Notes.Title;
        // An imported media filename is useful until notes provide a title.
        return IsUserTitle(Title) ? Title : L.For(language, "未命名会议");
    }

    public string SuggestedFileName(string extension) => SuggestedFileName(extension, null);

    public string SuggestedFileName(string extension, string? suffix) =>
        MeetingFileName.Create(StartedAt, DisplayTitle, string.IsNullOrWhiteSpace(suffix) ? extension : $"_{suffix.Trim()}{extension}");

    public static string DefaultTitle(DateTime date) => "会议 " + date.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
}

/// Dates as Swift's `.iso8601` strategy writes and reads them: UTC, whole seconds, "Z".
public sealed class Iso8601Converter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTime.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Iso8601Converter(), new JsonStringEnumConverter() },
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// One folder per meeting under %APPDATA%\HuiYi\Sessions\<id>\session.json. Thread-safe; the
/// live session is saved at most every 2 s.
public sealed partial class SessionStore
{
    private readonly object gate = new();
    private readonly List<Session> sessions = [];
    private readonly string root;
    private Timer? saveTimer;
    private readonly HashSet<string> dirty = [];

    public string? LiveId { get; private set; }
    public event Action? Changed;

    public SessionStore(string? rootFolder = null)
    {
        root = rootFolder ?? Paths.Sessions;
        Directory.CreateDirectory(root);
        Load();
        LoadOrganization();
        var retired = Path.Combine(root, ".retired-sessions");
        if (Directory.Exists(retired))
            foreach (var folder in Directory.EnumerateDirectories(retired)) CleanRetiredFolder(folder);
    }

    public string Folder(string id) => Path.Combine(root, id);

    public IReadOnlyList<Session> All
    {
        get { lock (gate) return sessions.ToList(); }
    }

    public Session? Get(string id)
    {
        lock (gate) return sessions.FirstOrDefault(s => s.Id == id);
    }

    /// A copy of a meeting's lines, safe to read while the live meeting keeps adding to it.
    public List<TranscriptLine> LinesOf(string id)
    {
        lock (gate) return sessions.FirstOrDefault(s => s.Id == id)?.Lines.ToList() ?? [];
    }

    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LoadAll();
        Log.Debug($"store: {sessions.Count} meetings, {sessions.Sum(s => s.Lines.Count)} lines loaded in {watch.ElapsedMilliseconds} ms");
    }

    private void LoadAll()
    {
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            try
            {
                var file = Path.Combine(dir, "session.json");
                if (!File.Exists(file)) continue;
                var json = File.ReadAllText(file);
                var s = JsonSerializer.Deserialize<Session>(json, Json.Options);
                if (s == null) continue;
                ReadTranscriptState(s, json);
                s.EndedAt ??= s.Lines.Count > 0 ? s.StartedAt.AddSeconds(s.Lines[^1].T + 5) : s.StartedAt;
                sessions.Add(s);
            }
            catch (Exception e)
            {
                Log.Debug($"store: could not read {Path.GetFileName(dir)}: {e.GetType().Name}");
            }
        }
        sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
    }

    public Session Begin(string? groupId = null) => Begin(groupId, null);

    internal Session Begin(string? groupId, bool? includeInTodoCenter, Action<Session>? onBound = null)
    {
        var now = DateTime.UtcNow;
        var s = new Session
        {
            // Include a 4-hex suffix so two devices starting a meeting in the same second never collide during cloud sync.
            Id = now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..4],
            Title = Session.DefaultTitle(now),
            StartedAt = now,
            IncludeInTodoCenter = includeInTodoCenter,
        };
        lock (gate)
        {
            // Two meetings in one second: keep ids unique.
            while (sessions.Any(x => x.Id == s.Id)) s.Id += "b";
            Directory.CreateDirectory(Folder(s.Id));
            try { BindNewMeeting(s.Id, groupId); }
            catch
            {
                Directory.Delete(Folder(s.Id));
                throw;
            }
            sessions.Insert(0, s);
            LiveId = s.Id;
        }
        onBound?.Invoke(s);
        Changed?.Invoke();
        return s;
    }

    /// `at`: when the meeting really ended, for one that ended by itself after a hang-up or silence.
    public void End(DateTime? at = null) => End(at, deferTranscript: false);

    internal sealed record TranscriptEnding(Session Owner, DateTime EndedAt, GroupDestination? Destination);
    private readonly Dictionary<string, TranscriptEnding> pendingTranscriptEndings = [];
    private readonly Dictionary<string, TranscriptEnding> failedTranscriptSaves = [];

    internal bool IsTranscriptEndingPending(string id)
    {
        lock (gate) return pendingTranscriptEndings.ContainsKey(id);
    }

    internal TranscriptEnding? End(DateTime? at, bool deferTranscript)
    {
        TranscriptEnding? ending = null;
        var removedTodos = false;
        lock (gate)
        {
            var id = LiveId;
            LiveId = null;
            var s = id == null ? null : sessions.FirstOrDefault(x => x.Id == id);
            if (s == null) return null;
            var now = DateTime.UtcNow;
            s.EndedAt = at is { } a ? new DateTime(Math.Min(now.Ticks, Math.Max(s.StartedAt.Ticks, a.ToUniversalTime().Ticks)), DateTimeKind.Utc) : now;
            if (s.Lines.Count == 0)
            {
                // Nothing was said: don't keep an empty meeting around.
                sessions.Remove(s);
                meetingEdits.Remove(s.Id);
                removedTodos = s.IncludeInTodoCenter == true && s.Notes != null;
                try { Directory.Delete(Folder(s.Id), true); } catch { }
                try { RemoveOrganization(s.Id); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Ending capture must still notify listeners if sidecar cleanup needs a retry.
                    Log.Debug($"store: organization cleanup failed {error.GetType().Name}");
                }
            }
            else
            {
                ending = new(s, s.EndedAt.Value, ExportDestination(s.Id));
                failedTranscriptSaves.Remove(s.Id);
                if (deferTranscript) pendingTranscriptEndings[s.Id] = ending;
                else pendingTranscriptEndings.Remove(s.Id);
                SaveEndedTranscriptLocked(ending, export: !deferTranscript);
            }
        }
        if (removedTodos) TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return ending;
    }

    internal bool FinishEndedTranscript(TranscriptEnding ending)
    {
        lock (gate)
        {
            var id = ending.Owner.Id;
            if (!ReferenceEquals(pendingTranscriptEndings.GetValueOrDefault(id), ending)) return false;
            pendingTranscriptEndings.Remove(id);
            if (!IsSameEnding(ending)) return false;
            SaveEndedTranscriptLocked(ending, export: true);
            return true;
        }
    }

    private bool IsSameEnding(TranscriptEnding ending) => ReferenceEquals(Get(ending.Owner.Id), ending.Owner)
        && ending.Owner.EndedAt == ending.EndedAt && LiveId != ending.Owner.Id;

    private void SaveEndedTranscriptLocked(TranscriptEnding ending, bool export, bool retry = false)
    {
        var s = ending.Owner;
        try
        {
            WriteSessionLocked(s.Id, s, durable: true);
            if (export)
            {
                failedTranscriptSaves.Remove(s.Id);
                QueueGroupExport(s, MeetingDraft.Transcript, ending.Destination, retry);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"store: save ended meeting failed {e.GetType().Name}");
            if (export && ending.Destination is { } target && target.Binding.Includes(MeetingDraft.Transcript)
                && SameDestination(s.Id, target))
            {
                failedTranscriptSaves[s.Id] = ending;
                _ = Task.Run(() => GroupExportFailed?.Invoke(s.Id, MeetingDraft.Transcript, true));
            }
        }
    }

    public void Mutate(string id, Action<Session> change) => MutateDeferred(id, change)?.Invoke();

    // Commit a line with its run state, but notify subscribers outside the listener's lock.
    internal Action? MutateDeferred(string id, Action<Session> change) =>
        MutateIfChangedDeferred(id, s => { change(s); return true; }, out _);

    internal bool MutateIfChanged(string id, Func<Session, bool> change)
    {
        var notify = MutateIfChangedDeferred(id, change, out var changed);
        if (changed) notify?.Invoke();
        return changed;
    }

    internal Action? MutateIfChangedDeferred(string id, Func<Session, bool> change, out bool changed)
    {
        bool todoChanged;
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == id);
            var priorNotes = s?.Notes;
            var priorTitle = s?.Title;
            var priorRenamed = s?.Renamed;
            var priorStart = s?.StartedAt;
            var priorIncluded = s?.IncludeInTodoCenter;
            if (s == null || !change(s))
            {
                changed = false;
                return null;
            }
            todoChanged = (priorIncluded == true || s.IncludeInTodoCenter == true)
                && (priorIncluded != s.IncludeInTodoCenter || !ReferenceEquals(s.Notes, priorNotes)
                    || s.Title != priorTitle || s.Renamed != priorRenamed || s.StartedAt != priorStart);
            dirty.Add(id);
            changed = true;
        }
        ScheduleSave();
        return () =>
        {
            if (todoChanged) TodoCenterChanged?.Invoke();
            Changed?.Invoke();
        };
    }

    internal void RollbackStart(string id, Session? before)
    {
        lock (gate)
        {
            if (LiveId != id) return;
            LiveId = null;
            var at = sessions.FindIndex(s => s.Id == id);
            if (at < 0) return;
            if (before != null)
            {
                sessions[at] = before;
                dirty.Add(id);
            }
            else
            {
                sessions.RemoveAt(at);
                meetingEdits.Remove(id);
                dirty.Remove(id);
                try { Directory.Delete(Folder(id), recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Debug($"store: failed start folder cleanup ({e.GetType().Name})"); }
                try { RemoveOrganization(id); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                { Log.Debug($"store: failed start organization cleanup ({e.GetType().Name})"); }
            }
        }
        if (before != null) SaveNow(id);
        Changed?.Invoke();
    }

    public void SetNotes(string id, MeetingNotes notes)
    {
        EnsureTodoIds(notes);
        Mutate(id, s =>
        {
            var previousTitle = s.DisplayTitle;
            s.Notes = WithCompletionEdits(notes, s.TodoCompletionEdits);
            s.NotesTextStale = null;
            if (notes.Final && s.EndedAt != null && s.UsesNotesTitle) RenameRecording(s, previousTitle);
        });
    }

    public void SetCleaned(string id, CleanTranscript? cleaned) => Mutate(id, s => s.Cleaned = cleaned);

    /// The notes template for one meeting (nil: the default).
    public void SetTemplate(string id, string? templateId) => Mutate(id, s => s.TemplateId = templateId);

    /// Per-meeting speaker display mode override (null: follow AppSettings.SpeakerDisplay).
    public void SetSpeakerDisplay(string id, SpeakerDisplayMode? mode) => Mutate(id, s => s.SpeakerDisplay = mode);

    /// Toggles highlight star on a transcript line and persists the session immediately.
    public bool ToggleLineStar(string id, string lineId)
    {
        var nowStarred = false;
        var changed = false;
        Mutate(id, s =>
        {
            var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
            if (line == null) return;
            nowStarred = line.Starred != true;
            line.Starred = nowStarred ? true : null;
            changed = true;
        });
        if (changed) SaveNow(id);
        return nowStarred;
    }

    /// Returns the local directory path for meeting `id` (for resolving attached snapshots or local recordings).
    public string SessionFolder(string id) => Folder(id);

    /// Saves a meeting screenshot image into `<session>/snapshots/<file>` and records metadata immediately.
    public MeetingSnapshot? AddSnapshot(string id, double t, byte[] imageBytes, string ext = ".png", string? caption = null)
    {
        if (imageBytes == null || imageBytes.Length == 0) return null;
        var cleanExt = string.IsNullOrWhiteSpace(ext) ? ".png" : (ext.StartsWith('.') ? ext : "." + ext);
        var snapId = Guid.NewGuid().ToString("N")[..10];
        var fileName = $"{snapId}{cleanExt.ToLowerInvariant()}";
        var dir = Path.Combine(Folder(id), "snapshots");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, fileName), imageBytes);

        var entry = new MeetingSnapshot
        {
            Id = snapId,
            T = Math.Max(0, Math.Round(t, 2)),
            FileName = fileName,
            Caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim(),
            CreatedAt = DateTime.UtcNow,
        };
        var added = false;
        Mutate(id, s =>
        {
            s.Snapshots ??= [];
            s.Snapshots.Add(entry);
            added = true;
        });
        if (!added) return null;
        SaveNow(id);
        return entry;
    }

    public void SetSnapshotCaption(string id, string snapshotId, string? caption)
    {
        var changed = false;
        Mutate(id, s =>
        {
            var hit = s.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
            if (hit == null) return;
            hit.Caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
            changed = true;
        });
        if (changed) SaveNow(id);
    }

    public void RemoveSnapshot(string id, string snapshotId)
    {
        string? fileName = null;
        Mutate(id, s =>
        {
            if (s.Snapshots == null) return;
            var hit = s.Snapshots.FirstOrDefault(x => x.Id == snapshotId);
            if (hit == null) return;
            fileName = hit.FileName;
            s.Snapshots.Remove(hit);
            if (s.Snapshots.Count == 0) s.Snapshots = null;
        });
        if (fileName != null)
        {
            SaveNow(id);
            try { File.Delete(Path.Combine(Folder(id), "snapshots", fileName)); } catch { }
        }
    }

    public void WaitRecordingArchives() => WaitRecordingSavesAsync().GetAwaiter().GetResult();

    /// Marks whether a locally archived audio file is available for click-to-replay verification.
    public void SetHasAudio(string id, bool hasAudio)
    {
        Mutate(id, s => s.HasAudio = hasAudio);
        SaveNow(id);
        if (hasAudio) QueueRecordingTitleMove(id, RecordingTitleStage.WaitingForArchive);
    }

    /// Saves personal scratchpad notes for a meeting (blank clears the field).
    public void SetUserNotes(string id, string? notes)
    {
        Mutate(id, s =>
        {
            var clean = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
            s.UserNotes = clean;
        });
        SaveNow(id);
    }

    public void Rename(string id, string title) => MutateIfChanged(id, s =>
    {
        s.PendingRecordingTitle = null;
        var previousTitle = s.DisplayTitle;
        var next = title.Trim();
        if (s.Title == next && s.Renamed == true) return false;
        s.Title = next;
        s.Renamed = true;
        s.TitleUpdatedAt = MonotonicUtcSecond(s.TitleUpdatedAt);
        s.TitleEditUtcTicks = Math.Max(NextEditTime(s.TitleEditUtcTicks), s.TitleUpdatedAt.Value.Ticks);
        EditsFor(id).Title = Interlocked.Increment(ref meetingEditVersion);
        RenameRecording(s, previousTitle);
        return true;
    });

    /// The user named a voice ("" = plain 发言人 N, turning down the AI's guess).
    public void SetVoiceName(string id, int voice, string name) => TrySetVoiceName(id, voice, name, _ => true);

    internal bool TrySetVoiceName(string id, int voice, string name, Func<Session, bool> canApply)
    {
        var applied = false;
        MutateIfChanged(id, s =>
        {
            if (!canApply(s)) return false;
            (s.VoiceNames ??= new())[voice.ToString()] = name.Trim();
            return applied = true;
        });
        return applied;
    }

    /// Reassigns a single transcript line to another speaker ("me", an existing voice id, or a newly
    /// created named speaker when `voice` is null and `newSpeakerName` is provided). Returns true if changed.
    public bool ReassignLineSpeaker(string id, string lineId, string speaker, int? voice, string? newSpeakerName = null)
    {
        var changed = false;
        Mutate(id, s =>
        {
            var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
            if (line == null) return;
            var targetSpeaker = string.Equals(speaker, "me", StringComparison.OrdinalIgnoreCase) ? "me" : "them";
            int? targetVoice = null;
            if (targetSpeaker == "them")
            {
                var trimmedName = newSpeakerName?.Trim() ?? "";
                if (voice is { } existingVoice)
                {
                    targetVoice = existingVoice;
                    if (trimmedName.Length > 0)
                    {
                        s.VoiceNames ??= new();
                        s.VoiceNames[existingVoice.ToString()] = trimmedName;
                    }
                }
                else if (trimmedName.Length > 0)
                {
                    // Reuse existing speaker if the typed name matches one already in this meeting.
                    if (SpeakerLabels.NamedAlike(s, -1, trimmedName) is { } existing)
                    {
                        targetVoice = existing;
                    }
                    else
                    {
                        targetVoice = SpeakerLabels.NextVoiceId(s);
                        s.VoiceNames ??= new();
                        s.VoiceNames[targetVoice.Value.ToString()] = trimmedName;
                    }
                }
            }
            if (line.Speaker == targetSpeaker && line.Voice == targetVoice) return;
            line.Speaker = targetSpeaker;
            line.Voice = targetVoice;
            changed = true;
        });
        if (changed) SaveNow(id);
        return changed;
    }

    /// Updates a single transcript line's source text (and optionally translation), clearing stale
    /// glossary highlight spans when `Src` changes. Rejects blank `Src` and skips disk writes on no-op.
    public bool UpdateLineText(string id, string lineId, string src, string? dst = null)
    {
        if (string.IsNullOrWhiteSpace(lineId)) return false;
        var cleanSrc = src?.Trim() ?? "";
        if (cleanSrc.Length == 0) return false;
        var changed = false;
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == id);
            if (s == null || s.Lines.FirstOrDefault(l => l.Id == lineId) is not { } line) return false;
            if (!string.Equals(line.Src, cleanSrc, StringComparison.Ordinal))
            {
                InvalidateDraftsAfterLineEdit(s, sourceTextOnly: true);
                line.OriginalSource ??= line.Src;
                line.Src = cleanSrc;
                // Sentence edits are independent; dependent drafts and an untouched translation need review.
                line.Fixes = null;
                if (!string.IsNullOrWhiteSpace(line.Dst)) line.TranslationStale = true;
                changed = true;
            }
            if (dst != null)
            {
                var cleanDst = dst.Trim();
                var nextDst = cleanDst.Length == 0 ? null : cleanDst;
                if (!string.Equals(line.Dst, nextDst, StringComparison.Ordinal))
                {
                    var priorSource = changed ? null : TranslationBoundDraftSource(s);
                    line.Dst = nextDst;
                    line.TranslationStale = null;
                    line.TranslationEditUtcTicks = Math.Max(DateTime.UtcNow.Ticks, (line.TranslationEditUtcTicks ?? 0) + 1);
                    RebindDraftsAfterTranslationEdit(s, priorSource);
                    changed = true;
                }
            }
            if (changed) dirty.Add(id);
        }
        if (!changed) return false;
        SaveNow(id);
        Changed?.Invoke();
        return true;
    }

    /// Removes a single transcript line by id and persists immediately when removed.
    public bool DeleteLine(string id, string lineId)
    {
        if (string.IsNullOrWhiteSpace(lineId)) return false;
        var removed = false;
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == id);
            if (s == null) return false;
            if (s.Lines.Any(l => l.Id == lineId))
            {
                InvalidateDraftsAfterLineEdit(s);
                s.Lines.RemoveAll(l => l.Id == lineId);
                dirty.Add(id);
                removed = true;
            }
        }
        if (!removed) return false;
        SaveNow(id);
        Changed?.Invoke();
        return true;
    }

    /// Stores a guessed speaker name (e.g. from the global voiceprint library) unless overridden by user.
    public void SetVoiceGuess(string id, int voice, VoiceGuess guess) => Mutate(id, s =>
    {
        s.VoiceGuesses ??= new();
        s.VoiceGuesses[voice.ToString()] = guess;
    });

    /// Stores the latest normalized voiceprint centroid for `voice` (never raw audio).
    public void SetVoiceVector(string id, int voice, float[] vector)
    {
        var norm = VoiceLibrary.Normalize(vector);
        if (norm == null) return;
        Mutate(id, s =>
        {
            s.VoiceVectors ??= new();
            s.VoiceVectors[voice.ToString()] = norm;
        });
    }

    /// A snapshot of a meeting safe to read on any thread (lines copied).
    public Session? Snapshot(string id)
    {
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == id);
            return s == null ? null : new Session
            {
                Id = s.Id, Title = s.Title, StartedAt = s.StartedAt, EndedAt = s.EndedAt,
                Lines = s.Lines.Select(l => new TranscriptLine
                {
                    Id = l.Id, T = l.T, End = l.End, Speaker = l.Speaker, Src = l.Src, Dst = l.Dst,
                    SrcLang = l.SrcLang, DstLang = l.DstLang, Voice = l.Voice, Starred = l.Starred,
                    TranslationStale = l.TranslationStale, TranslationEditUtcTicks = l.TranslationEditUtcTicks,
                    Fixes = l.Fixes?.Select(f => new LineFix { From = f.From, To = f.To }).ToList(), OriginalSource = l.OriginalSource,
                }).ToList(),
                LocalTranscript = s.LocalTranscript, GroupExportDestination = ExportDestination(id),
                HasAudio = s.HasAudio, Notes = s.Notes, NotesTextStale = s.NotesTextStale, Cleaned = s.Cleaned, Renamed = s.Renamed,
                DraftReview = s.DraftReview, DraftConflicts = s.DraftConflicts,
                TitleUpdatedAt = s.TitleUpdatedAt, TemplateId = s.TemplateId,
                IncludeInTodoCenter = s.IncludeInTodoCenter,
                TodoInclusionUtcTicks = s.TodoInclusionUtcTicks,
                TodoCompletionEdits = s.TodoCompletionEdits == null ? null : new(s.TodoCompletionEdits, StringComparer.Ordinal),
                TitleEditUtcTicks = s.TitleEditUtcTicks,
                VoiceNames = s.VoiceNames == null ? null : new(s.VoiceNames),
                VoiceGuesses = s.VoiceGuesses == null ? null : new(s.VoiceGuesses),
                SpeakerDisplay = s.SpeakerDisplay,
                UserNotes = s.UserNotes,
                VoiceVectors = s.VoiceVectors == null ? null : s.VoiceVectors.ToDictionary(kv => kv.Key, kv => (float[])kv.Value.Clone()),
                Snapshots = s.Snapshots?.Select(x => new MeetingSnapshot
                {
                    Id = x.Id, T = x.T, FileName = x.FileName, Caption = x.Caption, CreatedAt = x.CreatedAt,
                }).ToList(),
            };
        }
    }

    public void Delete(string id)
    {
        var removed = false;
        try
        {
            lock (gate)
            {
                RequireSession(id);
                if (LiveId == id) throw new InvalidOperationException("The live meeting cannot be deleted.");
                // Resolve the known meeting before touching any path or sidecar entry.
                var retired = RetireSessionFolder(id);
                sessions.RemoveAll(s => s.Id == id);
                CleanRetiredFolder(retired);
                dirty.Remove(id);
                meetingEdits.Remove(id);
                removed = true;
                RemoveOrganization(id);
            }
        }
        finally
        {
            if (removed)
            {
                TodoCenterChanged?.Invoke();
                Changed?.Invoke();
            }
        }
    }

    /// Inserts or replaces a completed meeting from cloud sync while preserving its exact ID.
    /// Never overwrites an active live meeting.
    /// Persists a synced meeting while keeping its eligible local transcript backup.
    public bool UpsertSynced(Session session) => UpsertSynced(session, long.MaxValue, out _);

    internal bool UpsertSynced(Session session, long editsSince, out Session? saved)
    {
        saved = null;
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.Id) || !session.HasSyncableDrafts)
            return false;
        if (session.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || session.Id.Contains('/') || session.Id.Contains('\\'))
            return false;

        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, Json.Options), Json.Options)!;
        lock (gate)
        {
            if (LiveId == copy.Id) return false;
            var current = sessions.FirstOrDefault(s => s.Id == copy.Id);
            // Recheck reviewed pairs under the store lock. A hand edit can occur after the
            // cloud comparison, including when the first decision was a straight download.
            copy.LocalTranscript = session.LocalTranscript;
            if (current != null && (current.DraftReview != null || copy.DraftReview != null
                || current.DraftConflicts != null || copy.DraftConflicts != null))
                copy = Sync.SyncEngine.MergeSessions(current, copy, preferLocal: false);
            else if (session.LocalTranscript == null)
            {
                if (current?.LocalTranscript?.HasSyncTranscriptProtection == true)
                    copy = Sync.SyncEngine.MergeSessions(current, copy, preferLocal: false);
                else ReconcileSyncDrafts(copy, current, session, session);
            }
            if (current != null) KeepMeetingEdits(copy, current, editsSince);
            WriteSessionLocked(copy.Id, copy);
            sessions.RemoveAll(s => s.Id == copy.Id);
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            saved = Snapshot(copy.Id);
        }
        TodoCenterChanged?.Invoke();
        Changed?.Invoke();
        return true;
    }

    /// Removes a meeting deleted on another synced device; ignores missing or currently live meetings.
    public bool DeleteSynced(string id)
    {
        var removed = false;
        lock (gate)
        {
            if (LiveId == id) return false;
            if (!sessions.Any(s => s.Id == id)) return false;
            string? retired;
            try { retired = RetireSessionFolder(id); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            sessions.RemoveAll(s => s.Id == id);
            CleanRetiredFolder(retired);
            dirty.Remove(id);
            meetingEdits.Remove(id);
            RemoveOrganization(id);
            removed = true;
        }
        if (removed)
        {
            TodoCenterChanged?.Invoke();
            Changed?.Invoke();
        }
        return removed;
    }

    private string? RetireSessionFolder(string id)
    {
        var source = Folder(id);
        if (!Directory.Exists(source)) return null;
        // First move the whole meeting out of the loader's immediate children. Recursive deletion
        // must not start while any of this meeting's files may still be used by the app.
        var trash = Path.Combine(root, ".retired-sessions");
        Directory.CreateDirectory(trash);
        var target = Path.Combine(trash, Guid.NewGuid().ToString("N"));
        Directory.Move(source, target);
        return target;
    }

    private static void CleanRetiredFolder(string? folder)
    {
        if (folder == null) return;
        try { Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Log.Debug($"store: retired folder cleanup deferred ({e.GetType().Name})"); }
    }

    private void ScheduleSave()
    {
        lock (gate)
        {
            saveTimer ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            saveTimer.Change(2000, Timeout.Infinite);
        }
    }

    public void Flush()
    {
        string[] ids;
        lock (gate)
        {
            ids = dirty.ToArray();
            dirty.Clear();
        }
        foreach (var id in ids) SaveNow(id);
    }

    internal Session? SaveExtractedVoiceVectors(string id, IReadOnlyDictionary<string, (string Name, float[] Vector)> extracted)
    {
        var changed = false;
        Session? snapshot;
        lock (gate)
        {
            var s = sessions.FirstOrDefault(value => value.Id == id);
            if (s == null || LiveId == id) return null;
            var previous = s.VoiceVectors;
            var next = previous == null ? new Dictionary<string, float[]>() : new(previous);
            foreach (var (key, sample) in extracted)
            {
                if (VoiceHistoryLearning.StoredLabel(s, key) != sample.Name
                    || next.GetValueOrDefault(key) is { } existing && VoiceLibrary.Normalize(existing) != null) continue;
                next[key] = sample.Vector;
                changed = true;
            }
            if (changed)
            {
                s.VoiceVectors = next;
                try { WriteSessionLocked(id, s); }
                catch
                {
                    s.VoiceVectors = previous;
                    throw;
                }
            }
            snapshot = Snapshot(id);
        }
        if (changed) Changed?.Invoke();
        return snapshot;
    }

    public void SaveNow(string id)
    {
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == id);
            if (s == null) return;
            try
            {
                WriteSessionLocked(id, s);
            }
            catch (Exception e)
            {
                Log.Debug($"store: save failed {e.GetType().Name}");
            }
        }
    }
    private void WriteSessionLocked(string id, Session s, bool durable = false)
    {
        Directory.CreateDirectory(Folder(id));
        var file = Path.Combine(Folder(id), "session.json");
        if (durable) WriteDurable(file, LocalSessionJson(s));
        else
        {
            File.WriteAllText(file + ".tmp", LocalSessionJson(s));
            File.Move(file + ".tmp", file, true);
        }
        dirty.Remove(id);
    }
}

/// Plain text and Markdown exports of a meeting.
public static class TranscriptExport
{
    public static string Clock(double t)
    {
        var s = Math.Max(0, (int)t);
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60:00}:{s % 60:00}";
    }

    /// Legacy combined export used by the existing text/CLI and non-Windows manual exporters.
    public static string Markdown(Session s, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        CanExportMarkdown(s) ? BuildDocument(s, defaultDisplay, null, markdown: true) : "";

    public static string? Markdown(Session s, MeetingDraft draft, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        IsAvailable(s, draft) ? BuildDocument(s, defaultDisplay, draft, markdown: true) : null;

    /// A manual export renders only its validated selection, with one shared title and meeting header.
    internal static string DraftDocument(Session s, MeetingDraft drafts, SpeakerDisplayMode defaultDisplay, bool markdown) =>
        BuildDocument(s, defaultDisplay, drafts, markdown, manual: true);

    /// Proofreading terms alone are useful in the app but are not a formal notes draft.
    public static bool CanExportMarkdown(Session s) => HasNotesBody(s.Notes) || s.Lines.Count > 0 || s.Cleaned is { Paragraphs.Count: > 0 };

    public static bool HasNotesBody(MeetingNotes? notes) => notes != null &&
        (!string.IsNullOrWhiteSpace(notes.Summary) || notes.Topics.Count > 0 || notes.Parts().Any(part => part.Items.Count > 0));

    public static bool IsAvailable(Session s, MeetingDraft draft) => draft switch
    {
        MeetingDraft.Notes => s.Notes is { } notes && HasNotesBody(notes) && (notes.Covered == 0 || notes.Covered == s.Lines.Count)
            && !s.NotesAreStale,
        MeetingDraft.Cleaned => s.Cleaned is { Paragraphs.Count: > 0 } clean && clean.Covered == s.Lines.Count
            && s.LocalTranscript?.CleanedStale != true && HasCleanedSourceLines(s, clean),
        MeetingDraft.Transcript => s.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Src)),
        _ => false,
    };

    private static bool HasCleanedSourceLines(Session s, CleanTranscript clean)
    {
        var lineIds = s.Lines.Select(line => line.Id).ToHashSet(StringComparer.Ordinal);
        return clean.Paragraphs.All(p => p.Lines.Count > 0 && p.Lines.All(lineIds.Contains));
    }

    private static string BuildDocument(Session s, SpeakerDisplayMode defaultDisplay, MeetingDraft? drafts, bool markdown, bool manual = false)
    {
        var sb = new System.Text.StringBuilder();
        var start = s.StartedAt.ToLocalTime();
        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        // Every time is a real clock time: the meeting's start plus the seconds in.
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        bool Includes(MeetingDraft draft) => drafts == null || (drafts.Value & draft) != 0;
        string Heading(string text, string level) => markdown ? $"{level} {text}" : text;
        var bullet = markdown ? "- " : "• ";
        void AppendQuote(string text, string plainPrefix = "")
        {
            if (manual && markdown) AppendMarkdownQuote(sb, text);
            else sb.AppendLine((markdown ? "> " : plainPrefix) + text);
        }
        sb.AppendLine(Heading(s.DisplayTitle, "#"));
        sb.AppendLine();
        var end = s.EndedAt?.ToLocalTime();
        sb.AppendLine($"{NotesPrompt.When(start)}{(end != null ? $" – {end:HH:mm}" : "")} · 时长 {Clock(s.Duration.TotalSeconds)}");
        sb.AppendLine();
        if (Includes(MeetingDraft.Notes) && s.Notes is { } written && HasNotesBody(written))
        {
            var n = SpeakerLabels.FormatNotes(written, SpeakerLabels.NamesForNotes(s), mode);
            sb.AppendLine(Heading("纪要", "##"));
            sb.AppendLine();
            if (s.NotesAreStale)
            {
                AppendQuote(L.T("这份纪要基于旧逐字稿。可使用当前逐字稿重新整理。"));
                sb.AppendLine();
            }
            if (n.Summary.Length > 0)
            {
                AppendQuote(n.Summary);
                sb.AppendLine();
            }
            if (n.Topics.Count > 0)
            {
                sb.AppendLine(Heading("议题", "###"));
                sb.AppendLine();
                foreach (var t in n.Topics)
                {
                    var topic = $"{At(t.Start)} {t.Title}";
                    sb.AppendLine(markdown && t.Sections == null ? $"**{topic}**" : Heading(topic, "####"));
                    if (!string.IsNullOrEmpty(t.Summary)) sb.AppendLine(t.Summary);
                    for (var i = 0; i < t.Points.Count; i++)
                        sb.AppendLine($"{bullet}{t.Points[i]}{(t.PointTime(i) is { } pt ? $"（{At(pt)}）" : "")}");
                    if (t.Fishbone is { } f)
                    {
                        sb.AppendLine($"{bullet}原因分析：{f.Question}");
                        foreach (var b in f.Branches) sb.AppendLine($"  {bullet}{b.Label}：{b.Detail}");
                    }
                    sb.AppendLine();
                    WriteParts(t.Sections ?? [], "#####");
                }
            }
            void WriteParts(IEnumerable<NoteSection> parts, string level)
            {
                foreach (var part in parts.Where(p => p.Items.Count > 0))
                {
                    sb.AppendLine(Heading(part.Title, level));
                    sb.AppendLine();
                    var configurable = part.Owner != null;
                    string Evidence(NoteItem i) => configurable && i.T is { } t ? $"（{At(t)}）" : "";
                    if (TodoCenter.IsTodoSection(part))
                    {
                        var owner = part.Owner != false;
                        var due = part.Due != false;
                        if (markdown)
                        {
                            sb.AppendLine($"| 事项 |{(owner ? " 负责人 |" : "")}{(due ? " 截止时间 |" : "")}");
                            sb.AppendLine($"|---|{(owner ? "---|" : "")}{(due ? "---|" : "")}");
                        }
                        static string Cell(string s) => s.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
                        foreach (var i in part.Items)
                        {
                            var done = configurable && i.Done == true ? "✓ " : "";
                            if (markdown)
                                sb.AppendLine($"| {done}{Cell(i.Text)}{Evidence(i)} |{(owner ? $" {Cell(i.Owner ?? "—")} |" : "")}{(due ? $" {Cell(i.Due ?? "—")} |" : "")}");
                            else
                            {
                                sb.AppendLine($"{bullet}{done}{i.Text}{Evidence(i)}");
                                if (owner) sb.AppendLine($"  负责人：{i.Owner ?? "—"}");
                                if (due) sb.AppendLine($"  截止时间：{i.Due ?? "—"}");
                            }
                        }
                    }
                    else
                    {
                        foreach (var i in part.Items)
                        {
                            var extra = new[] { i.Owner, i.Due }.Where(x => !string.IsNullOrEmpty(x)).ToList();
                            sb.AppendLine($"{bullet}{i.Text}{(extra.Count > 0 ? $"（{string.Join("，", extra)}）" : "")}{Evidence(i)}");
                        }
                    }
                    sb.AppendLine();
                }
            }
            WriteParts(n.Parts(), "###");
        }
        if (drafts == null && !string.IsNullOrWhiteSpace(s.UserNotes))
        {
            sb.AppendLine("## 我的笔记");
            sb.AppendLine();
            sb.AppendLine(s.UserNotes.Trim());
            sb.AppendLine();
        }
        if (drafts == null && s.Snapshots is { Count: > 0 })
        {
            sb.AppendLine("## 会议截图");
            sb.AppendLine();
            foreach (var snap in s.Snapshots.OrderBy(x => x.T))
            {
                sb.AppendLine($"- **{At(snap.T)}** `snapshots/{snap.FileName}`");
                sb.AppendLine($"  ![{At(snap.T)}](snapshots/{snap.FileName})");
                if (!string.IsNullOrWhiteSpace(snap.Caption))
                    sb.AppendLine($"  > {snap.Caption.Replace("\n", "\n  > ")}");
            }
            sb.AppendLine();
        }
        if (Includes(MeetingDraft.Cleaned) && s.Cleaned is { Paragraphs.Count: > 0 })
        {
            sb.AppendLine(Heading("整理稿", "##"));
            sb.AppendLine();
            sb.AppendLine();
            AppendCleaned(sb, s, mode, markdown, manual);
        }
        if (!Includes(MeetingDraft.Transcript)) return sb.ToString();
        sb.AppendLine(Heading("逐字稿", "##"));
        sb.AppendLine();
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        foreach (var l in s.Lines)
        {
            var who = SpeakerLabels.Who(l, numbers, names, mode);
            var star = l.Starred == true ? "★ " : "";
            sb.AppendLine(markdown ? $"{star}**{At(l.T)} {who}** {l.Src}  " : $"{star}[{At(l.T)}] {who}  {l.Src}");
            if (!string.IsNullOrEmpty(l.Dst))
            {
                if (l.TranslationStale == true) AppendQuote(L.T("译文未同步"), plainPrefix: "  ");
                AppendQuote(l.Dst, plainPrefix: "  ");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// 整理稿 alone: Markdown, or plain text when `markdown` is false. Empty when none was written.
    public static string Cleaned(Session s, SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name, bool markdown = true)
    {
        var sb = new System.Text.StringBuilder();
        if (s.Cleaned is not { Paragraphs.Count: > 0 }) return "";
        var start = s.StartedAt.ToLocalTime();
        var end = s.EndedAt?.ToLocalTime();
        sb.AppendLine(markdown ? $"# {s.DisplayTitle} · 整理稿" : $"{s.DisplayTitle} · 整理稿");
        sb.AppendLine();
        sb.AppendLine($"{NotesPrompt.When(start)}{(end != null ? $" – {end:HH:mm}" : "")} · 时长 {Clock(s.Duration.TotalSeconds)}");
        sb.AppendLine();
        AppendCleaned(sb, s, SpeakerLabels.DisplayModeOf(s, defaultDisplay), markdown);
        return sb.ToString();
    }

    /// The speaker a 整理稿 paragraph shows: its first line's.
    public static string CleanedWho(Session s, CleanParagraph p, IReadOnlyDictionary<string, int> numbers, IReadOnlyDictionary<int, string> names,
        SpeakerDisplayMode mode, Func<int, string>? numbered = null, string? meLabel = null, string? fallbackLabel = null)
    {
        var first = p.Lines.Count > 0 ? s.Lines.FirstOrDefault(l => l.Id == p.Lines[0]) : null;
        return first == null ? (fallbackLabel ?? "发言人") : SpeakerLabels.Who(first, numbers, names, mode, numbered, meLabel, fallbackLabel);
    }

    private static void AppendMarkdownQuote(System.Text.StringBuilder sb, string text)
    {
        // Keep blank lines and both code fences in the same block quote, not in the next section.
        using var lines = new System.IO.StringReader(text);
        while (lines.ReadLine() is { } line) sb.Append("> ").AppendLine(line);
    }

    private static void AppendCleaned(System.Text.StringBuilder sb, Session s, SpeakerDisplayMode mode, bool markdown, bool manual = false)
    {
        if (s.LocalTranscript?.CleanedStale == true)
        {
            sb.AppendLine((markdown ? "> " : "") + L.T("逐字稿有更新，可重新生成整理稿"));
            sb.AppendLine();
        }
        var start = s.StartedAt.ToLocalTime();
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        foreach (var p in s.Cleaned!.Paragraphs)
        {
            var who = CleanedWho(s, p, numbers, names, mode);
            if (manual && p.Kept == true) who += " · " + L.T("保留原话");
            var at = NotesPrompt.ClockAt(start, p.T);
            sb.AppendLine(markdown ? $"**{at} {who}**  " : $"[{at}] {who}");
            sb.AppendLine(p.Text);
            if (p.Flags is { Count: > 0 } flags)
                foreach (var f in flags)
                {
                    var note = $"待确认：{f.Text}{(f.Note.Length > 0 ? $" — {f.Note}" : "")}";
                    if (manual && markdown) AppendMarkdownQuote(sb, note);
                    else sb.AppendLine((markdown ? "> " : "  ") + note);
                }
            sb.AppendLine();
        }
    }

    public enum SubtitleTrack
    {
        Bilingual,
        SourceOnly,
        TranslationOnly,
    }

    /// Exports SubRip (.srt) subtitles with monotonic non-overlapping cue timestamps.
    public static string Srt(
        Session s,
        SubtitleTrack track = SubtitleTrack.Bilingual,
        bool includeSpeaker = false,
        SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        BuildSubtitles(s, vtt: false, track, includeSpeaker, defaultDisplay);

    /// Exports WebVTT (.vtt) subtitles with monotonic non-overlapping cue timestamps.
    public static string Vtt(
        Session s,
        SubtitleTrack track = SubtitleTrack.Bilingual,
        bool includeSpeaker = false,
        SpeakerDisplayMode defaultDisplay = SpeakerDisplayMode.Name) =>
        BuildSubtitles(s, vtt: true, track, includeSpeaker, defaultDisplay);

    private static string BuildSubtitles(
        Session s,
        bool vtt,
        SubtitleTrack track,
        bool includeSpeaker,
        SpeakerDisplayMode defaultDisplay)
    {
        var sb = new System.Text.StringBuilder();
        if (vtt)
        {
            sb.Append("WEBVTT\n\n");
        }

        var lines = s.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Src) || !string.IsNullOrWhiteSpace(l.Dst)).ToList();
        if (lines.Count == 0) return sb.ToString();

        var mode = SpeakerLabels.DisplayModeOf(s, defaultDisplay);
        var numbers = includeSpeaker ? SpeakerLabels.Numbers(s.Lines) : null;
        var names = includeSpeaker ? SpeakerLabels.Names(s) : null;

        var cueIndex = 0;
        var lastEnd = 0.0;
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var src = CleanCueLine(l.Src);
            var dst = l.TranslationStale == true ? "" : CleanCueLine(l.Dst);

            var payload = new List<string>(2);
            switch (track)
            {
                case SubtitleTrack.SourceOnly:
                    if (src.Length > 0) payload.Add(src);
                    else if (dst.Length > 0) payload.Add(dst);
                    break;
                case SubtitleTrack.TranslationOnly:
                    if (dst.Length > 0) payload.Add(dst);
                    else if (src.Length > 0) payload.Add(src);
                    break;
                default:
                    if (src.Length > 0) payload.Add(src);
                    if (dst.Length > 0 && !string.Equals(dst, src, StringComparison.Ordinal)) payload.Add(dst);
                    break;
            }
            if (payload.Count == 0) continue;

            if (includeSpeaker && numbers != null && names != null)
            {
                var who = SpeakerLabels.Who(l, numbers, names, mode);
                if (!string.IsNullOrWhiteSpace(who)) payload[0] = $"{who}: {payload[0]}";
            }

            var start = Math.Max(0.0, l.T);
            if (start < lastEnd) start = lastEnd;

            double end;
            if (l.End is { } explicitEnd && explicitEnd > start + 0.2)
            {
                end = explicitEnd;
            }
            else
            {
                var estimate = Math.Clamp(payload[0].Length * 0.14, 1.5, 5.0);
                end = start + estimate;
            }

            if (i + 1 < lines.Count)
            {
                var nextStart = Math.Max(0.0, lines[i + 1].T);
                if (nextStart > start + 0.3 && end > nextStart)
                    end = nextStart;
            }
            if (end <= start + 0.2) end = start + 0.5;
            lastEnd = end;

            cueIndex++;
            if (!vtt) sb.Append(cueIndex).Append('\n');
            sb.Append(FormatSubtitleTime(start, vtt))
              .Append(" --> ")
              .Append(FormatSubtitleTime(end, vtt))
              .Append('\n');
            foreach (var row in payload)
                sb.Append(row).Append('\n');
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string CleanCueLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace("-->", "->").Trim();
    }

    private static string FormatSubtitleTime(double seconds, bool vtt)
    {
        var totalMs = (long)Math.Round(Math.Max(0.0, seconds) * 1000.0, MidpointRounding.AwayFromZero);
        var ms = totalMs % 1000;
        var totalSec = totalMs / 1000;
        var sec = totalSec % 60;
        var min = (totalSec / 60) % 60;
        var hr = totalSec / 3600;
        var sep = vtt ? '.' : ',';
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{hr:00}:{min:00}:{sec:00}{sep}{ms:000}");
    }
}
