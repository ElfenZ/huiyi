using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi;

public sealed record DeliveImportProgress(int Done, int Total);
public sealed record DeliveImportIssue(int Record, string Kind, string? SourceId = null);

public sealed class DeliveImportResult
{
    public int Total { get; internal set; }
    public int Valid { get; internal set; }
    public int WithMedia { get; internal set; }
    public int Imported { get; internal set; }
    public int Existing { get; internal set; }
    public int Encoded { get; internal set; }
    public int ExistingAudio { get; internal set; }
    public TimeSpan AudioDuration { get; internal set; }
    public long AudioBytes { get; internal set; }
    public int ProjectGroups { get; internal set; }
    public int MatchedProjectRecords { get; internal set; }
    public int UnmatchedProjectRecords { get; internal set; }
    public int CreatedGroups { get; internal set; }
    public int GroupedRecords { get; internal set; }
    public int PreservedGroups { get; internal set; }
    public IReadOnlyList<DeliveImport.AsrParameter> AsrParameters { get; internal set; } = [];
    public List<DeliveImportIssue> Issues { get; } = [];
}

public static partial class DeliveImport
{
    internal const string SessionIdPrefix = "delive-";
    public delegate TimeSpan EncodeAudio(string input, string output, CancellationToken token);

    /// With no store, only inventories the source; with no encoder, imports text only.
    public static Task<DeliveImportResult> Run(string jsonPath, string mediaRoot, SessionStore? store,
        EncodeAudio? encoder, int? limit = null, IProgress<DeliveImportProgress>? progress = null,
        CancellationToken token = default)
    {
        var completion = new TaskCompletionSource<DeliveImportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A dedicated worker keeps conversion below normal priority without slowing the UI or other threads.
        new Thread(() =>
        {
            try { completion.SetResult(Import(jsonPath, mediaRoot, store, encoder, limit, progress, token)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.SetCanceled(token); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Delive import", Priority = ThreadPriority.BelowNormal }.Start();
        return completion.Task;
    }

    private static DeliveImportResult Import(string jsonPath, string mediaRoot, SessionStore? store,
        EncodeAudio? encoder, int? limit, IProgress<DeliveImportProgress>? progress, CancellationToken token)
    {
        if (limit is <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (!Directory.Exists(mediaRoot)) throw new DirectoryNotFoundException();
        using var stream = File.OpenRead(jsonPath);
        var options = new JsonSerializerOptions(Json.Options) { Converters = { new RecordConverter() } };
        var backup = JsonSerializer.DeserializeAsync<Backup>(stream, options, token).AsTask().GetAwaiter().GetResult();
        var sessions = backup?.Sessions ?? throw new InvalidDataException("Missing sessions array");
        var groups = ResolveProjectGroups(backup!.Topics);
        var result = new DeliveImportResult { Total = Math.Min(sessions.Count, limit ?? int.MaxValue), ProjectGroups = groups.Count, AsrParameters = ParseAsrParameters(backup.Settings) };
        var assignments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (groups.Count > 0) store?.EnsureDeliveOrganizationAvailable();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        progress?.Report(new(0, result.Total));
        for (var i = 0; i < result.Total; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sessions[i];
            var id = source?.Id;
            var validId = id != null && id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
            void Issue(string kind) => result.Issues.Add(new(i + 1, kind, validId ? id : null));
            try
            {
                if (!validId || !ids.Add(id!) || Map(source!) is not { } session)
                {
                    Issue("invalid-record");
                    continue;
                }
                result.Valid++;
                var projectIds = GetProjectIds(source!);
                var group = ChooseProject(source!, projectIds, groups);
                if (group != null) result.MatchedProjectRecords++;
                else if (projectIds.Count > 0) result.UnmatchedProjectRecords++;
                if (store != null)
                {
                    if (store.TryImportDelive(session)) result.Imported++;
                    else result.Existing++;
                    if (group != null) assignments.Add(session.Id, group.Id);
                }
                var inputFolder = Path.Combine(mediaRoot, id!);
                var input = FindSourceAudio(inputFolder, source!.SourceMeta?.AudioFileName);
                if (input == null)
                {
                    if (encoder != null) Issue("missing-audio");
                    continue;
                }
                result.WithMedia++;
                if (store == null || encoder == null) continue;
                var folder = store.SessionFolder(session.Id);
                if (AudioArchive.FindAudioFile(folder) != null)
                {
                    if (store.Get(session.Id)?.HasAudio != true) store.SetHasAudio(session.Id, true);
                    result.ExistingAudio++;
                    continue;
                }
                var savedSession = store.Get(session.Id) ?? session;
                var output = AudioArchive.AvailableTitledFile(folder, savedSession.StartedAt, savedSession.DisplayTitle, ".m4a");
                var temporary = Path.Combine(folder, "audio.delive-tmp.m4a");
                try
                {
                    var duration = encoder(input, temporary, token);
                    if (duration <= TimeSpan.Zero || new FileInfo(temporary).Length <= 128)
                        throw new InvalidDataException("Encapsulation failed");
                    token.ThrowIfCancellationRequested();
                    File.Move(temporary, output);
                    store.SetHasAudio(session.Id, true);
                    result.Encoded++;
                    result.AudioDuration += duration;
                    result.AudioBytes += new FileInfo(output).Length;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Issue("audio-" + ex.GetType().Name);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Issue("session-" + ex.GetType().Name);
            }
            finally
            {
                progress?.Report(new(i + 1, result.Total));
            }
        }
        token.ThrowIfCancellationRequested();
        if (store != null && groups.Count > 0)
            (result.CreatedGroups, result.GroupedRecords, result.PreservedGroups) = store.ApplyDeliveOrganization(groups.Values, assignments);
        return result;
    }

    private static string? FindSourceAudio(string folder, string? savedName)
    {
        if (!Directory.Exists(folder)) return null;
        var candidates = Directory.EnumerateFiles(folder).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".wav" or ".mp3" or ".webm")
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        return candidates.FirstOrDefault(p => string.Equals(Path.GetFileName(p), savedName, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(p => string.Equals(Path.GetFileNameWithoutExtension(p), "source-audio", StringComparison.OrdinalIgnoreCase))
            ?? (candidates.Count == 1 ? candidates[0] : null);
    }

    private static Session? Map(Input input)
    {
        var start = DateFromEpoch(input.CreatedAt);
        if (start == null && DateTime.TryParseExact($"{input.Date} {input.Time}", "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var local)) start = local;
        if (start == null) return null;
        var session = new Session
        {
            Id = SessionIdPrefix + input.Id,
            StartedAt = start.Value,
            Title = Nonblank(input.Title) ?? Session.DefaultTitle(start.Value),
            Renamed = Nonblank(input.Title) != null,
        };
        var speakers = new Dictionary<string, int>(StringComparer.Ordinal);
        int Voice(string id)
        {
            if (!speakers.TryGetValue(id, out var voice)) speakers[id] = voice = speakers.Count + 1;
            return voice;
        }
        foreach (var speaker in input.Speakers ?? [])
        {
            if (Nonblank(speaker?.Id) is not { } id) continue;
            if ((Nonblank(speaker!.DisplayName) ?? Nonblank(speaker.Label)) is { } name)
            {
                session.VoiceNames ??= [];
                session.VoiceNames[Voice(id).ToString(CultureInfo.InvariantCulture)] = name;
            }
        }
        var channel = input.SourceMeta?.CaptureMode == "microphone" ? "me" : "them";
        var destination = Nonblank(input.TranslatedTranscript?.TargetLanguage) ?? "auto";
        foreach (var segment in input.Segments ?? [])
        {
            if (Nonblank(segment?.Text) is not { } text || segment!.IsFinal == false) continue;
            var offset = Seconds(segment.StartMs);
            var end = Seconds(segment.EndMs);
            session.Lines.Add(new TranscriptLine
            {
                Id = (session.Lines.Count + 1).ToString(CultureInfo.InvariantCulture), Src = text,
                Dst = Nonblank(segment.TranslatedText), SrcLang = Nonblank(segment.Language) ?? "auto", DstLang = destination,
                Speaker = channel, Voice = Nonblank(segment.SpeakerId) is { } speakerId ? Voice(speakerId) : null,
                T = offset ?? 0, End = offset != null && end >= offset ? end : null,
            });
        }
        if (session.Lines.Count == 0 && Nonblank(input.Transcript) is { } fallback)
        {
            session.Lines.Add(new TranscriptLine { Id = "1", Src = fallback, Dst = Nonblank(input.TranslatedTranscript?.Text), DstLang = destination, Speaker = channel });
        }
        var duration = Math.Max(Seconds(input.Duration) ?? 0, session.Lines.Select(l => l.End ?? l.T).DefaultIfEmpty().Max());
        session.EndedAt = duration < (DateTime.MaxValue - start.Value).TotalSeconds ? start.Value.AddSeconds(duration) : start;
        if (input.PostProcess is { } notes && notes.Status is null or "success")
        {
            var summary = Nonblank(notes.Summary);
            var todos = (notes.ActionItems ?? []).Where(x => Nonblank(x) != null).Select(x => new NoteItem { Text = x! }).ToList();
            var topics = (notes.Chapters ?? []).Where(x => Nonblank(x?.Title) != null).Select(x => new NoteTopic
            {
                Title = x!.Title!, Summary = x.Summary ?? "", Start = Seconds(x.StartMs) ?? 0,
            }).ToList();
            if (summary != null || todos.Count > 0 || topics.Count > 0)
                session.Notes = new MeetingNotes { Title = Nonblank(notes.TitleSuggestion), Summary = summary ?? "", Todos = todos, Topics = topics,
                    UpdatedAt = DateFromEpoch(notes.GeneratedAt), Covered = session.Lines.Count, Final = true };
        }
        return session;
    }

    private static string? Nonblank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static double? Seconds(double? ms) => ms >= 0 && ms < TimeSpan.MaxValue.TotalMilliseconds ? ms / 1000 : null;
    private static DateTime? DateFromEpoch(long? value) => value is > 0 and <= 253402300799999
        ? DateTimeOffset.FromUnixTimeMilliseconds(value.Value).UtcDateTime : null;

    // Buffer one record at a time: a corrupt row should not prevent importing the rest of a backup.
    private sealed class RecordConverter : JsonConverter<Input>
    {
        public override Input? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            try { return document.RootElement.Deserialize<Input>(Json.Options); }
            catch (JsonException) { return null; }
        }

        public override void Write(Utf8JsonWriter writer, Input value, JsonSerializerOptions options) => throw new NotSupportedException();
    }

    private sealed record Backup(List<Input?>? Sessions, JsonElement Topics, JsonElement Settings);
    private sealed record Input(string? Id, string? Title, long? CreatedAt, string? Date, string? Time, double? Duration,
        string? Transcript, Translation? TranslatedTranscript, List<Part?>? Segments, List<Speaker?>? Speakers, Source? SourceMeta, Notes? PostProcess,
        JsonElement ProjectIds, JsonElement TopicId, JsonElement DefaultSaveProjectId);
    private sealed record Translation(string? Text, string? TargetLanguage);
    private sealed record Part(string? Text, string? TranslatedText, double? StartMs, double? EndMs, string? SpeakerId, string? Language, bool? IsFinal);
    private sealed record Speaker(string? Id, string? Label, string? DisplayName);
    private sealed record Source(string? CaptureMode, string? AudioFileName);
    private sealed record Notes(string? Summary, string? Status, long? GeneratedAt, List<string?>? ActionItems, List<Chapter?>? Chapters, string? TitleSuggestion);
    private sealed record Chapter(string? Title, string? Summary, double? StartMs);
}
