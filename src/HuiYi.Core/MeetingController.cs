using HuiYi.Audio;
using HuiYi.Speech;

namespace HuiYi;

/// Wires one meeting together: listening → lines in the record → translation → notes, and the live
/// subtitle (last line + the line being said). UI-free: events fire on worker threads.
public sealed class MeetingController
{
    /// `LineId`: the finished line shown (for whose voice it is), nil while nothing is.
    /// Source and Translation are the running streams (recent lines and the one being said);
    /// Partial and PartialTranslation are only the line being said.
    public sealed record Subtitle(string Source, string Translation, bool Live, string? LineId = null,
        string Partial = "", string PartialTranslation = "")
    {
        // Lifecycle metadata for delivery; not part of the subtitle payload.
        [System.Text.Json.Serialization.JsonIgnore] public string? SessionId { get; init; }
        [System.Text.Json.Serialization.JsonIgnore] public bool Ended { get; init; }
        internal object? Run { get; init; }
    }

    private RunState? lastStartedRun;

    // Check at consumption as well as publication: UI dispatch can outlive the source meeting.
    public bool AcceptsSubtitle(Subtitle frame)
    {
        lock (gate)
            return frame.Run != null && ReferenceEquals(frame.Run, frame.Ended ? lastStartedRun : ListeningRun)
                && (!frame.Ended || ListeningRun == null);
    }

    public event Action<string>? LineChanged;      // line id (added or updated)
    public event Action<Subtitle>? SubtitleChanged;
    public event Action? StateChanged;
    /// A non-empty meeting just ended and was saved to the store: passes its session id.
    public event Action<string>? MeetingEnded;
    public event Action<string>? Error;
    public event Action<MeetingEndWatch.Pending?>? EndPending;
    /// The after-meeting check changed the record: session id, lines relabelled, lines split.
    public event Action<string, int, int>? Redone;

    /// Runs the after-meeting check (MeetingRedo with the app's models); null leaves records as heard.
    /// Its arguments: the recording read a stretch at a time, the lines, and a step callback.
    public Func<Func<double, double, float[]>, IReadOnlyList<TranscriptLine>, Action<int, int>, MeetingRedo.Plan?>? Redo { get; set; }
    public Func<string, Func<double, double, float[]>, IReadOnlyList<TranscriptLine>, Action<int, int>, MeetingRedo.Plan?>? RedoForMeeting { get; set; }
    public Func<string, string, Task<List<LineFix>?>>? CheckMeetingLine { get; set; }
    public Func<string, GlossaryContext>? VocabularyContext { get; set; }
    public Func<string, string?, SpeechVocabulary>? SpeechVocabularyFor { get; set; }

    /// Optional platform audio archiver invoked when `settings.KeepAudio` is enabled: receives (sessionId, channelWavPaths),
    /// writes a compressed local audio file inside the session folder, and returns its path (or null). Never synced.
    public Func<string, string?[], string?>? ArchiveAudio { get; set; }
    /// One after-meeting check at a time: two meetings ending close together queue up.
    private static readonly SemaphoreSlim RedoGate = new(1, 1);
    /// The glossary's AI check (off unless the user turns it on): corrections for a line just heard,
    /// or null. Runs in the background; the line is updated when it answers.
    public Func<string, Task<List<LineFix>?>>? CheckLine { get; set; }
    /// Platform-provided refinement for finished local-ASR segments when enabled in settings.
    /// A dispatcher explicitly authorized at Start takes precedence for that capture.
    public Func<string, float[], CancellationToken, Task<Recognized?>>? RefineLine { get; set; }
    private Func<float[], CancellationToken, Task<Recognized?>>? refineLine;
    private readonly SemaphoreSlim refineSlots = new(2, 2);
    private int refinePending;
    private const int MaxRefinePending = 12;
    /// Meeting apps currently using a microphone (id → display name); overridden per platform.
    public static Func<Dictionary<string, string>> DefaultMeetingApps { get; set; } = () => new();
    /// Per-instance override for active meeting app detection; falls back to DefaultMeetingApps.
    public Func<Dictionary<string, string>>? ActiveMeetingApps { get; set; }
    /// One recording per channel (the PC, the microphone), checked separately after the meeting.
    private (LiveRecordingQueue Queue, IRecordingSink Sink)? recording;
    internal Func<string, IRecordingSink>? RecordingSinkFactory { get; init; }

    internal interface IRecordingSink : LiveRecordingQueue.ISink
    {
        string?[] Paths { get; }
    }
    /// Lines heard on the microphone in this meeting (by id): the after-meeting check runs them
    /// against the microphone's recording, the rest against the PC's.
    private readonly HashSet<string> micLines = [];
    private readonly Dictionary<string, HashSet<Task>> transcriptCorrections = [];
    private sealed class RunState(string sessionId)
    {
        public string SessionId { get; } = sessionId;
        public readonly object FinalGate = new();
    }

    public string? SessionId { get; private set; }
    public SessionGroupBinding? LiveProject { get; private set; }
    public sealed record SessionGroupBinding(string SessionId, string? Project);
    /// A resumed meeting keeps its stored ID but gets a new listening run.
    public object? ListeningRun { get; private set; }
    public bool IsListening => SessionId != null;
    public bool IsStopping => listen.IsStopping;
    internal Task StopCompletion => listen.StopCompletion;
    private bool stopping;
    public bool IsPaused { get; private set; }
    /// Active meeting duration in seconds, excluding any paused intervals.
    public double ElapsedSeconds
    {
        get
        {
            lock (gate)
            {
                if (SessionId == null) return 0;
                var now = IsPaused && pausedSinceUtc.HasValue ? pausedSinceUtc.Value : DateTime.UtcNow;
                return Math.Max(0, priorDurationSeconds + (now - startedAt - totalPausedDuration).TotalSeconds);
            }
        }
    }
    /// The language the other side spoke last (for speak-back's "auto" target).
    public string? TheirLanguage { get; private set; }

    private readonly AppSettings settings;
    private readonly SessionStore store;
    private readonly TranslationService translator;
    private readonly NotesEngine notes;
    private readonly ListenEngine listen;
    private readonly Func<IReadOnlyList<string>> systemLanguages;
    private readonly SpeakerTagger? speakers;
    private readonly SpeakerNamer? namer;
    private readonly VoiceLibrary? voiceLibrary;
    private readonly Dictionary<int, int> voiceSampleCounts = [];
    private readonly object gate = new();
    private readonly object lifecycleGate = new();
    private readonly object postProcessGate = new();
    private readonly List<Task> postProcessTasks = [];

    public bool IsRedoing
    {
        get { lock (postProcessGate) return postProcessTasks.Count > 0; }
    }

    /// Waits until any active or queued after-meeting speaker check completes.
    public async Task WaitPostProcessAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            Task[] snapshot;
            lock (postProcessGate)
            {
                if (postProcessTasks.Count == 0) return;
                snapshot = [.. postProcessTasks];
            }
            await Task.WhenAll(snapshot).WaitAsync(ct);
        }
    }

    private DateTime startedAt;
    private DateTime? pausedSinceUtc;
    private TimeSpan totalPausedDuration;
    private double timeOffsetSeconds;
    private double priorDurationSeconds;
    private bool isResumedSession;
    /// Per channel: the line a following piece may join, how it ended.
    private readonly string?[] lastThemId = new string?[2];
    private readonly bool[] lastCut = new bool[2];
    private readonly double[] lastEnd = new double[2];
    /// The line heard last on either channel: the subtitle shows it.
    private string? lastShownId;
    private string partial = "";
    private string partialLang = "";
    private string partialTranslation = "";
    /// The text partialTranslation was made from (the line goes on while it is out).
    private string partialTranslatedFrom = "";
    /// The ended sentences of the line being said, translated once and kept: the next drafts translate
    /// only what follows, so a sentence already read isn't reworded every second.
    private string frozenSrc = "", frozenDst = "";
    /// A line just finished whose own translation hasn't come yet: the subtitle keeps showing the
    /// draft of it meanwhile, instead of dropping it for a second.
    private readonly Dictionary<string, string> standIns = [];
    /// Lines whose translation on screen stays (the draft, with any words it lacked translated and
    /// added on). Their own translation, a second later, goes into the record but not on screen:
    /// swapped in, the sentence just read turned into other words saying the same thing.
    private readonly HashSet<string> settled = [];
    private int partialEpoch;
    private int? snapshotChannel;
    private string snapshotText = "";
    private bool draftInFlight;
    private CancellationTokenSource? snapshotRetry;
    private string lastDraftSent = "";
    private DateTime lastDraftAt = DateTime.MinValue;
    private MeetingEndWatch? endWatch;
    private Timer? endTimer;

    public MeetingController(AppSettings settings, SessionStore store, TranslationService translator, NotesEngine notes,
        ListenEngine listen, Func<IReadOnlyList<string>> systemLanguages, SpeakerTagger? speakers = null, SpeakerNamer? namer = null,
        VoiceLibrary? voiceLibrary = null)
    {
        this.speakers = speakers;
        this.namer = namer;
        this.voiceLibrary = voiceLibrary;
        if (namer != null)
        {
            namer.Keywords = () => settings.SpeakerNameKeywords;
            namer.Guessed += id =>
            {
                if (id == SessionId) LineChanged?.Invoke("");
            };
        }
        this.settings = settings;
        this.store = store;
        this.translator = translator;
        this.notes = notes;
        this.listen = listen;
        this.systemLanguages = systemLanguages;
        listen.PartialWithEpoch += OnPartial;
        listen.Final += OnFinal;
        listen.Failed += m => Error?.Invoke(m);
        translator.Glossary = () => notes.Glossary;
    }

    /// The language subtitles go into for speech in `source`.
    public string TargetFor(string? source) =>
        settings.Target == "auto" ? Languages.FollowSystemTarget(source, systemLanguages()) : settings.Target;

    /// The language the notes are written in.
    public string NotesLanguage() =>
        Languages.EnglishName(settings.NotesLanguage != "auto" ? settings.NotesLanguage
            : settings.Target != "auto" ? settings.Target : Languages.MyLanguage(systemLanguages()));

    /// Returns the live normalized voiceprint centroid for `voice` in the current meeting, if available.
    public float[]? VoiceCentroid(int voice) => speakers?.CentroidOf(voice);

    public Dictionary<string, float[]> StableVoiceCentroids()
    {
        int[] stable;
        lock (gate) stable = voiceSampleCounts.Where(x => x.Value >= 2).Select(x => x.Key).ToArray();
        var centroids = new Dictionary<string, float[]>();
        foreach (var voice in stable)
            if (VoiceCentroid(voice) is { } centroid) centroids[voice.ToString()] = centroid;
        return centroids;
    }

    public bool TryStart(IAudioSource source, string? resumeSessionId = null, string? project = null) =>
        StartCore(source, project, resumeSessionId, null, null, disposeIfBusy: true);

    public void Start(IAudioSource source, string? project = null, string? resumeSessionId = null,
        Func<float[], CancellationToken, Task<Recognized?>>? refinement = null) =>
        StartCore(source, project, resumeSessionId, refinement, null, disposeIfBusy: false);

    /// Binds a confirmed capture to a meeting. The caller must finish opening the primary source
    /// before calling: a failed open must never touch the stored record, especially on resume.
    public bool TryStart(IAudioSource source, string? project, string? resumeSessionId,
        Func<float[], CancellationToken, Task<Recognized?>>? refinement, bool? includeInTodoCenter, string? realtimeChoice = null) =>
        StartCore(source, project, resumeSessionId, refinement, includeInTodoCenter, disposeIfBusy: true, realtimeChoice);

    private bool StartCore(IAudioSource source, string? project, string? resumeSessionId,
        Func<float[], CancellationToken, Task<Recognized?>>? refinement, bool? includeInTodoCenter, bool disposeIfBusy,
        string? realtimeChoice = null)
    {
        lock (lifecycleGate)
        {
            if (IsListening || stopping || IsStopping)
            {
                if (disposeIfBusy) source.Dispose();
                return false;
            }
            var resuming = !string.IsNullOrWhiteSpace(resumeSessionId);
            Session? s = null;
            Session? before = null;
            var handedToListen = false;
            double offsetSec = 0;
            try
            {
                var liveProfile = realtimeChoice == null ? null : settings.GetRealtimeAsrProfile(realtimeChoice);
                if (realtimeChoice != null && (AppSettings.AsrChoiceLocalModel(realtimeChoice) == null &&
                    AppSettings.AsrChoiceRemoteBackend(realtimeChoice) == null || liveProfile?.IsReady() != true))
                    throw new InvalidOperationException(Localization.L.T("识别引擎没能启动，请检查设置里的语音识别配置。"));
                double priorSec = 0;
                if (resuming)
                {
                    before = store.Snapshot(resumeSessionId!)
                        ?? throw new ArgumentException("Unknown meeting.", nameof(resumeSessionId));
                    var lastLineEnd = before.Lines.Count > 0
                        ? Math.Max(0, before.Lines[^1].End ?? before.Lines[^1].T)
                        : 0;
                    var wallOffset = Math.Max(0, (DateTime.UtcNow - before.StartedAt.ToUniversalTime()).TotalSeconds);
                    offsetSec = Math.Round(Math.Max(wallOffset, lastLineEnd + 1.0), 2);
                    priorSec = Math.Max(0, ((before.EndedAt ?? DateTime.UtcNow).ToUniversalTime() - before.StartedAt.ToUniversalTime()).TotalSeconds);
                    s = store.Resume(resumeSessionId!, bound => s = bound);
                }
                else
                {
                    s = store.Begin(project, includeInTodoCenter, bound => s = bound);
                }
                var boundProject = store.GroupOf(s.Id);
                lock (gate)
                {
                    LiveProject = new(s.Id, boundProject);
                    SessionId = s.Id;
                    refineLine = refinement;
                    ListeningRun = lastStartedRun = new RunState(s.Id);
                    startedAt = resuming ? DateTime.UtcNow : s.StartedAt;
                    timeOffsetSeconds = offsetSec;
                    priorDurationSeconds = priorSec;
                    isResumedSession = resuming;
                    IsPaused = false;
                    pausedSinceUtc = null;
                    totalPausedDuration = TimeSpan.Zero;
                    TheirLanguage = null;
                    Array.Clear(lastThemId);
                    lastShownId = null;
                    micLines.Clear();
                    standIns.Clear();
                    settled.Clear();
                    voiceSampleCounts.Clear();
                    partialEpoch++;
                    draftInFlight = false;
                    lastDraftSent = "";
                    snapshotChannel = null;
                    snapshotText = "";
                    partial = partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
                }
                var run = ListeningRun!;
                var sessionId = s.Id;
                if (resuming) speakers?.Seed(s);
                else speakers?.Reset();
                if (!resuming) recording = StartRecording(s.Id);
                notes.Language = NotesLanguage;
                notes.Begin(s.Id);
                handedToListen = true;
                listen.Start(source, SpeechVocabularyFor is { } speech ? () => speech(s.Id, boundProject) : null,
                    recording?.Queue, run, settings.SonioxContinuousStream,
                    () => store.LinesOf(sessionId).TakeLast(SonioxContext.RecentLineCount).Select(line => line.Src).ToArray(),
                    liveProfile, settings.AsrTimeout(AsrBackends.Soniox));
                var watch = endWatch = new MeetingEndWatch(EndConfig(), DateTime.Now);
                endTimer = new Timer(_ => TickEnd(watch, s.Id, run), null, 5000, 5000);
            }
            catch
            {
                lock (gate)
                {
                    ClearListeningRun();
                    lastStartedRun = null;
                }
                endTimer?.Dispose();
                endTimer = null;
                endWatch = null;
                if (handedToListen)
                {
                    listen.CancelInput();
                    listen.RequestStop();
                }
                else DisposeSource(source);
                if (recording is { } failedRecording)
                {
                    recording = null;
                    failedRecording.Queue.CompleteInput();
                    _ = store.TrackRecordingSave(async () =>
                    {
                        await failedRecording.Queue.Completion.ConfigureAwait(false);
                        store.DeleteRecordingTracks(failedRecording.Sink.Paths);
                    });
                }
                if (s != null)
                {
                    notes.Abort(s.Id);
                    try { store.RollbackStart(s.Id, before); }
                    catch (Exception e) { Log.Debug($"meeting: startup rollback notification failed ({e.GetType().Name})"); }
                }
                throw;
            }
            Log.Debug(resuming ? $"meeting: resumed {s.Id} (+{offsetSec:0.0}s)" : $"meeting: started {s.Id}");
        }
        StateChanged?.Invoke();
        return true;
    }

    private static void DisposeSource(IAudioSource source)
    {
        try { source.Dispose(); }
        catch (Exception e) { Log.Debug($"meeting: source cleanup failed ({e.GetType().Name})"); }
    }

    public void Stop(DateTime? at = null) => StopCore(at, expectedRun: null);

    /// A delayed confirmation can only stop the run for which it was opened.
    public bool TryStop(object expectedRun) => StopCore(at: null, expectedRun);

    private bool StopCore(DateTime? at, object? expectedRun)
    {
        RunState stoppingRun;
        var stopSentinel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelTask = stopSentinel.Task;
        bool continuous;
        TimeSpan tailBudget;
        lock (lifecycleGate)
        {
            if (stopping || SessionId == null || (expectedRun != null && !ReferenceEquals(ListeningRun, expectedRun))) return false;
            stopping = true;
            stoppingRun = (RunState)ListeningRun!;
            lock (postProcessGate) postProcessTasks.Add(sentinelTask);
            continuous = listen.UsesContinuousStream;
            tailBudget = listen.StopTailBudget;
            // Shutdown waits for the store, including a resumed run without a recording sink.
            if (recording != null || continuous) store.TrackRecordingSave(sentinelTask);
            endTimer?.Dispose();
            endTimer = null;
            endWatch = null;
            listen.RequestStop();
        }

        if (continuous)
        {
            var endedAt = at ?? DateTime.UtcNow;
            var cleanup = listen.StopCompletion;
            _ = Task.Run(async () =>
            {
                // Give the stream and its cancellation-aware clip fallback a short opportunity,
                // but always end and persist the meeting even if a decoder or device hangs.
                await Task.WhenAny(cleanup, Task.Delay(tailBudget + TimeSpan.FromMilliseconds(500))).ConfigureAwait(false);
                FinishStop(endedAt, stoppingRun, stopSentinel);
            });
        }
        else
        {
            // No lifecycle lock is held while a normal tail final gets its short opportunity.
            listen.DrainTailBriefly();
            FinishStop(at, stoppingRun, stopSentinel);
        }
        return true;
    }

    private void FinishStop(DateTime? at, RunState stoppingRun, TaskCompletionSource stopSentinel)
    {
        string? savedSessionId = null;
        lock (lifecycleGate)
        {
            try
            {
                var id = SessionId;
                if (id != null && speakers != null)
                {
                    int[] seenVoices;
                    lock (gate) seenVoices = [.. voiceSampleCounts.Keys];
                    foreach (var v in seenVoices)
                    {
                        if (speakers.CentroidOf(v) is { } vec)
                            store.SetVoiceVector(id, v, vec);
                    }
                }
                HashSet<string> mic;
                Task corrections;
                lock (gate)
                {
                    mic = [.. micLines];
                    corrections = Task.WhenAll(transcriptCorrections.GetValueOrDefault(stoppingRun.SessionId) ?? []);
                    ClearListeningRun();
                }
                var captured = recording;
                recording = null;
                var wantRedo = captured != null && id != null && store.Get(id)?.HasExplicitVoiceMerge != true && (RedoForMeeting != null || Redo != null)
                    && settings.RedoSpeakers && settings.SpeakerVoices
                    && store.LinesOf(id).Count(l => l.Speaker == "them") >= 4;
                var deferTranscript = wantRedo || !corrections.IsCompleted;
                var ending = store.End(at, deferTranscript);
                if (id != null && ending != null)
                {
                    savedSessionId = id;
                    notes.Finish(generate: !deferTranscript);
                    if (!deferTranscript) namer?.Guess(id, force: true);
                }
                else if (id != null) notes.Abort(id);
                Log.Debug($"meeting: ended {id}");
                var retained = false;
                Task? save = null;
                if (id != null && captured is { } capture)
                {
                    var archive = settings.KeepAudio && savedSessionId != null ? ArchiveAudio : null;
                    var recognition = listen.Completion;
                    save = store.TrackRecordingSave(async () =>
                    {
                        try
                        {
                            // This completion covers finalizing the WAV writers, the requested
                            // archive, and temporary cleanup if no correction owns the tracks.
                            if (await capture.Queue.Completion.ConfigureAwait(false) != null)
                            {
                                Error?.Invoke(HuiYi.Localization.L.T("录音保存失败"));
                                return;
                            }
                            var audio = capture.Sink.Paths;
                            if (archive != null && audio.Any(p => p != null))
                                SaveRecordingArchive(id, archive, audio);
                            if (wantRedo && audio.Any(p => p != null))
                            {
                                // Correction can reuse the live decoder. If it is still occupied
                                // after saving, skip correction rather than pinning the tracks and
                                // reporting an indefinitely busy correction.
                                if (recognition.IsCompletedSuccessfully) retained = store.RetainRedoTracks(audio);
                                else Log.Debug("redo: skipped because the previous recognition worker has not returned");
                            }
                        }
                        finally
                        {
                            if (!retained) store.DeleteRecordingTracks(capture.Sink.Paths);
                        }
                    });
                }
                if (id != null && (save != null || deferTranscript && ending != null))
                {
                    lock (postProcessGate)
                    {
                        Task? postProcess = null;
                        postProcess = Task.Run(async () =>
                        {
                            try
                            {
                                await corrections.ConfigureAwait(false);
                                if (save != null) await save.ConfigureAwait(false);
                                if (retained && captured is { } completed && ending != null) RedoSpeakers(ending, completed.Sink.Paths, mic);
                            }
                            finally
                            {
                                try
                                {
                                    if (retained && captured is { } completed) store.DeleteRecordingTracks(completed.Sink.Paths);
                                    // Even when a correction fails, finish the draft we actually kept.
                                    if (deferTranscript && ending != null && store.FinishEndedTranscript(ending))
                                    {
                                        _ = notes.Update(id, final: true);
                                        namer?.Guess(id, force: true);
                                    }
                                }
                                finally
                                {
                                    bool idle;
                                    lock (postProcessGate)
                                    {
                                        postProcessTasks.Remove(postProcess!);
                                        idle = postProcessTasks.Count == 0;
                                    }
                                    if (idle) StateChanged?.Invoke();
                                }
                            }
                        });
                        postProcessTasks.Add(postProcess);
                    }
                }
            }
            finally
            {
                if (recording is { } interrupted)
                {
                    recording = null;
                    interrupted.Queue.CompleteInput();
                    _ = store.TrackRecordingSave(async () =>
                    {
                        await interrupted.Queue.Completion.ConfigureAwait(false);
                        store.DeleteRecordingTracks(interrupted.Sink.Paths);
                    });
                }
                lock (postProcessGate) postProcessTasks.Remove(stopSentinel.Task);
                stopping = false;
                stopSentinel.TrySetResult();
            }
        }
        var cleanup = listen.StopCompletion;
        if (!cleanup.IsCompleted) _ = NotifyStopCompleted(cleanup);
        SubtitleChanged?.Invoke(new Subtitle("", "", false) { SessionId = stoppingRun.SessionId, Ended = true, Run = stoppingRun });
        StateChanged?.Invoke();
        EndPending?.Invoke(null);
        if (savedSessionId != null) MeetingEnded?.Invoke(savedSessionId);
    }

    private async Task NotifyStopCompleted(Task cleanup)
    {
        try { await cleanup.ConfigureAwait(false); }
        finally { StateChanged?.Invoke(); }
    }

    // Called with gate held; invalidate the run before another one can reuse the session ID.
    private void ClearListeningRun()
    {
        SessionId = null;
        refineLine = null;
        LiveProject = null;
        ListeningRun = null;
        CancelSnapshotRetry();
        IsPaused = false;
        pausedSinceUtc = null;
        totalPausedDuration = TimeSpan.Zero;
        micLines.Clear();
    }

    // MARK: The recording for the after-meeting check

    internal void SaveRecordingArchive(string id, Func<string, string?[], string?> archive, string?[] audio)
    {
        if (store.Get(id) == null) return;
        var continuing = AudioArchive.HasRecordingArchive(store.SessionFolder(id));
        string? saved = null;
        try { saved = archive(id, audio); }
        catch (Exception e) { Log.Debug($"audio: archive failed ({e.GetType().Name})"); }
        if (string.IsNullOrEmpty(saved))
        {
            Log.Debug("audio: normal archive unavailable; trying the playback WAV");
            try { saved = store.KeepFallbackRecording(id, audio); }
            catch (Exception e) { Log.Debug($"audio: archive WAV fallback failed ({e.GetType().Name})"); }
            // A resumed desktop meeting keeps the earlier recording and deliberately publishes a WAV.
            if ((!continuing || saved == null) && store.Get(id) != null)
                Error?.Invoke(HuiYi.Localization.L.T(saved != null ? "录音归档失败，已保留 WAV 回放" : "录音归档失败，未能保存回放"));
        }
        if (!string.IsNullOrEmpty(saved))
        {
            store.SetHasAudio(id, true);
            Log.Debug($"audio: archived local recording for {id}");
        }
    }

    private (LiveRecordingQueue Queue, IRecordingSink Sink)? StartRecording(string id)
    {
        var wantRedo = (RedoForMeeting != null || Redo != null) && settings.RedoSpeakers && settings.SpeakerVoices;
        var wantKeep = settings.KeepAudio && ArchiveAudio != null;
        if (!wantRedo && !wantKeep) return null;
        var sink = RecordingSinkFactory?.Invoke(id) ?? new RecordingSink(Paths.Recordings, id);
        return (new LiveRecordingQueue(sink), sink);
    }

    /// Only the recording worker opens, writes and closes these files. Never create empty tracks.
    private sealed class RecordingSink(string directory, string id) : IRecordingSink
    {
        private readonly Pcm16WavWriter?[] writers = new Pcm16WavWriter?[2];
        public string?[] Paths { get; } = new string?[2];

        public void Write(int channel, float[] samples)
        {
            if (writers[channel] is not { } writer)
            {
                Directory.CreateDirectory(directory);
                var path = Paths[channel] = Path.Combine(directory, id + (channel == 0 ? ".wav" : "-mic.wav"));
                writers[channel] = writer = new Pcm16WavWriter(path, Recognizer.SampleRate);
            }
            writer.Write(samples);
        }

        public void Dispose()
        {
            try { writers[0]?.Dispose(); }
            finally { writers[1]?.Dispose(); }
        }
    }

    /// Who said what, checked again over the whole meeting, each channel against its own
    /// recording (so my words are never re-heard as the video's); then the recordings are deleted.
    private void RedoSpeakers(SessionStore.TranscriptEnding ending, string?[] paths, HashSet<string> mic)
    {
        RedoGate.Wait();
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        try
        {
            // Background work: whatever the user does meanwhile comes first.
            thread.Priority = ThreadPriority.BelowNormal;
            for (var ch = 0; ch < paths.Length; ch++)
                if (paths[ch] is { } path) RedoSpeakers(ending, path, ch == 1 ? mic.Contains : l => !mic.Contains(l));
        }
        finally
        {
            thread.Priority = priority;
            RedoGate.Release();
        }
    }

    private void RedoSpeakers(SessionStore.TranscriptEnding ending, string path, Func<string, bool> ofChannel)
    {
        var id = ending.Owner.Id;
        try
        {
            var snap = store.Snapshot(id);
            var lines = snap?.Lines.Where(l => ofChannel(l.Id)).ToList();
            if (snap == null || snap.EndedAt != ending.EndedAt || lines == null || (RedoForMeeting == null && Redo == null)
                || lines.Count(l => l.Speaker == "them") < 4) return;
            using var recording = new RecordingReader(path);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var said = watch.Elapsed;
            var paused = TimeSpan.Zero;
            // Native model threads ignore .NET thread priority, so the check rests as long as it just
            // worked (about half the CPU on average): the PC stays smooth for whatever is in front.
            var restFrom = watch.Elapsed;
            void Step(int done, int total)
            {
                // A new meeting is being heard: it needs the recognizer; carry on once it ends.
                if (IsListening)
                {
                    var at = watch.Elapsed;
                    Log.Debug($"redo: paused at {done}/{total} while a meeting is heard");
                    while (IsListening) Thread.Sleep(1000);
                    paused += watch.Elapsed - at;
                }
                else
                {
                    var worked = watch.Elapsed - restFrom;
                    if (worked > TimeSpan.FromMilliseconds(20))
                        Thread.Sleep((int)Math.Min(worked.TotalMilliseconds, 1500));
                }
                restFrom = watch.Elapsed;
                if (watch.Elapsed - said < TimeSpan.FromSeconds(60)) return;
                said = watch.Elapsed;
                Log.Debug($"redo: {done}/{total} steps, {watch.Elapsed.TotalSeconds:F0} s");
            }
            var plan = RedoForMeeting is { } redo ? redo(id, recording.Slice, lines, Step) : Redo!(recording.Slice, lines, Step);
            Log.Debug($"redo: {recording.Seconds:F0} s checked in {watch.ElapsedMilliseconds} ms" +
                      (paused > TimeSpan.Zero ? $" ({paused.TotalSeconds:F0} s of it paused)" : "") +
                      $", {plan?.Relabelled ?? 0} relabelled, {plan?.Split ?? 0} split");
            if (plan == null || plan.Lines.Count == 0) return;
            var added = new List<string>();
            var applied = store.ApplyPostMeetingRedo(ending, snap, s =>
            {
                var rebuilt = new List<TranscriptLine>();
                foreach (var l in s.Lines)
                {
                    if (!plan.Lines.TryGetValue(l.Id, out var pieces) || pieces.Count == 0)
                    {
                        rebuilt.Add(l);
                        continue;
                    }
                    if (pieces.Count == 1)
                    {
                        l.Voice = pieces[0].Voice;
                        rebuilt.Add(l);
                        continue;
                    }
                    // The line held two people: one line each, translated again.
                    for (var k = 0; k < pieces.Count; k++)
                    {
                        var p = pieces[k];
                        var line = k == 0 ? l : new TranscriptLine { Id = Guid.NewGuid().ToString("N")[..12], Speaker = "them" };
                        line.T = p.Start;
                        line.End = p.End;
                        line.Src = p.Text;
                        line.SrcLang = p.Lang;
                        line.DstLang = TargetFor(p.Lang);
                        line.Dst = null;
                        line.Voice = p.Voice;
                        rebuilt.Add(line);
                        added.Add(line.Id);
                    }
                }
                s.Lines = rebuilt;
            });
            if (!applied) return;
            if (settings.TranslationOn) foreach (var lineId in added) TranslateLine(id, lineId);
            Redone?.Invoke(id, plan.Relabelled, plan.Split);
        }
        catch (Exception e)
        {
            Log.Debug($"redo: failed {e.Message}");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    private MeetingEndWatch.Config EndConfig() => new()
    {
        FollowApps = settings.FollowMeetingApps,
        Silence = settings.SilenceEnd,
        SilenceAfter = TimeSpan.FromMinutes(Math.Max(1, settings.SilenceMinutes)),
    };

    /// Translation was switched on mid-meeting: translate the last few lines of the other side, so
    /// what is on screen reads in both languages at once.
    public void TranslationResumed()
    {
        if (SessionId is not { } id) return;
        foreach (var l in store.LinesOf(id).Where(l => l.Speaker == "them" && l.Dst == null).TakeLast(6))
        {
            // The target may have changed since the line was heard.
            store.Mutate(id, _ => l.DstLang = TargetFor(l.SrcLang));
            TranslateLine(id, l.Id);
        }
    }

    /// Pauses or resumes the active meeting without ending the session.
    public void SetPaused(bool paused)
    {
        string? id;
        lock (lifecycleGate)
        {
            if (!IsListening || IsPaused == paused || stopping && listen.UsesContinuousStream) return;
            id = SessionId;
            if (paused)
            {
                lock (gate)
                {
                    IsPaused = true;
                    pausedSinceUtc = DateTime.UtcNow;
                    snapshotChannel = null;
                    snapshotText = "";
                    CancelSnapshotRetry();
                    Array.Clear(lastThemId);
                    partial = partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
                    lastDraftSent = "";
                    partialEpoch++;
                }
                listen.SetPaused(true);
                EndPending?.Invoke(null);
                Log.Debug($"meeting: paused {id}");
            }
            else
            {
                lock (gate)
                {
                    if (pausedSinceUtc.HasValue)
                    {
                        var delta = DateTime.UtcNow - pausedSinceUtc.Value;
                        if (delta > TimeSpan.Zero) totalPausedDuration += delta;
                    }
                    pausedSinceUtc = null;
                    IsPaused = false;
                }
                endWatch?.Heard(DateTime.Now);
                listen.SetPaused(false);
                Log.Debug($"meeting: resumed {id}");
            }
        }
        if (id != null) Render(id);
        StateChanged?.Invoke();
    }

    public void TogglePaused() => SetPaused(!IsPaused);

    /// "继续记录": the end prompt was dismissed.
    public void KeepGoing()
    {
        endWatch?.KeepGoing(DateTime.Now);
        EndPending?.Invoke(null);
    }

    private void TickEnd(MeetingEndWatch w, string id, object run)
    {
        if (w != endWatch || id != SessionId || IsPaused) return;
        w.Settings = EndConfig();
        var said = store.Get(id)?.Lines.Count > 0;
        var before = w.Waiting;
        var reason = w.Tick(DateTime.Now, (ActiveMeetingApps ?? DefaultMeetingApps)(), said);
        if (reason != null)
        {
            if (StopCore(reason is MeetingEndWatch.Reason.AppLeft ? DateTime.Now.AddSeconds(-30) : null, run))
                Log.Debug($"meeting: ended by itself ({reason.GetType().Name})");
            return;
        }
        if (w == endWatch && !Equals(before, w.Waiting)) EndPending?.Invoke(w.Waiting);
    }

    // MARK: Listening

    private void OnPartial(string text, string lang, int inputEpoch, int? channel, string? translationSource)
    {
        int epoch;
        string source;
        string? id;
        object? run;
        lock (gate)
        {
            if (SessionId == null || IsPaused || inputEpoch != listen.InputEpoch) return;
            if (snapshotChannel != channel)
            {
                snapshotChannel = channel;
                CancelSnapshotRetry();
                partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = lastDraftSent = "";
                partialEpoch++;
            }
            snapshotText = translationSource ?? "";
            if (channel != null)
            {
                // Compare the translation source, not the short tail displayed on the subtitle.
                var languageChanged = lang != partialLang;
                if (languageChanged) lastDraftSent = "";
                if (languageChanged || !snapshotText.StartsWith(frozenSrc, StringComparison.Ordinal))
                    frozenSrc = frozenDst = "";
                if (languageChanged || !snapshotText.StartsWith(partialTranslatedFrom, StringComparison.Ordinal))
                {
                    partialTranslation = frozenDst;
                    partialTranslatedFrom = frozenSrc;
                    lastDraftSent = "";
                }
            }
            partial = channel == null ? HeardText.Stitch(partial, text) : text;
            source = channel == null ? partial : snapshotText;
            partialLang = lang;
            if (text.Length == 0) partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
            epoch = partialEpoch;
            id = SessionId;
            run = ListeningRun;
        }
        if (text.Length > 0) endWatch?.Heard(DateTime.Now);
        if (id != null)
        {
            Render(id, run);
            TranslateDraft(id, source, lang, epoch, run, snapshot: channel != null);
        }
    }

    private void TranslateDraft(string id, string text, string lang, int epoch, object? run, bool snapshot = false)
    {
        if (!settings.TranslationOn || text.Length < 2 || translator.MachineResting) return;
        var target = TargetFor(lang);
        if (Languages.SameLanguage(lang, target)) return;
        string keptSrc, keptDst, ended, going, nextSrc;
        lock (gate)
        {
            // One draft at a time, at most one a second: the free endpoint blocks eager clients.
            if (!ReferenceEquals(ListeningRun, run) || id != SessionId || IsPaused || epoch != partialEpoch || draftInFlight || text == lastDraftSent) return;
            if (snapshot && (text != snapshotText || lang != partialLang)) return;
            var wait = TimeSpan.FromSeconds(1) - (DateTime.Now - lastDraftAt);
            if (wait > TimeSpan.Zero)
            {
                // Unchanged snapshots are not emitted again, so retry the latest one when allowed.
                if (snapshot && snapshotRetry == null)
                    _ = RetrySnapshotDraft(id, run, wait, snapshotRetry = new());
                return;
            }
            // Where the kept pieces end in the text now (its punctuation, a word or two, may have been
            // redone). Lost: what is on screen stays, and the line's end fills in the rest.
            var at = snapshot || frozenSrc.Length == 0 ? frozenSrc.Length : StableDraft.After(frozenSrc, text);
            if (at < 0) return;
            keptSrc = frozenSrc;
            keptDst = frozenDst;
            var rest = text[at..];
            var cut = StableDraft.EndedUpTo(rest);
            ended = rest[..cut];
            going = rest[cut..];
            nextSrc = text[..(at + cut)];
            // Pieces that ended are translated once and kept; the piece being said is translated as it
            // goes, so the translation keeps up with the speaker (only its own words may still change).
            if (!rest.Any(char.IsLetterOrDigit)) return;
            draftInFlight = true;
            lastDraftSent = text;
            lastDraftAt = DateTime.Now;
        }
        var context = VocabularyContext?.Invoke(id);
        var names = NamesFor(id);
        _ = Task.Run(async () =>
        {
            // Pieces that just ended, then the one being said: shown together, in one change.
            string? endedOut = ended.Any(char.IsLetterOrDigit) ? await translator.Translate(ended, lang, target, TranslationService.Kind.Draft, context: context, names: names) : "";
            string? goingOut = endedOut != null && going.Any(char.IsLetterOrDigit)
                ? await translator.Translate(going, lang, target, TranslationService.Kind.Draft, context: context, names: names) : "";
            bool again, retrySnapshot;
            lock (gate)
            {
                if (!ReferenceEquals(ListeningRun, run)) return;
                draftInFlight = false;
                if (endedOut != null && epoch == partialEpoch && partial.Length > 0 && frozenSrc == keptSrc &&
                    (!snapshot || partialLang == lang && snapshotText.StartsWith(nextSrc, StringComparison.Ordinal)))
                {
                    frozenSrc = nextSrc;
                    frozenDst = StableDraft.Join(keptDst, endedOut, target);
                    var keepTail = goingOut != null && (!snapshot || snapshotText.StartsWith(text, StringComparison.Ordinal));
                    partialTranslation = StableDraft.Join(frozenDst, keepTail ? goingOut! : "", target);
                    partialTranslatedFrom = keepTail ? text : frozenSrc;
                }
                // The line grew while this one was out: translate what is there now.
                retrySnapshot = snapshotChannel != null;
                again = partial.Length > 0 && partial != lastDraftSent && epoch == partialEpoch;
            }
            Render(id, run);
            if (retrySnapshot) TranslateCurrentSnapshot(id, run);
            else if (again) TranslateDraft(id, partial, partialLang, epoch, run);
        });
    }

    // Called under gate when the snapshot is no longer on screen.
    private void CancelSnapshotRetry()
    {
        var retry = snapshotRetry;
        snapshotRetry = null;
        retry?.Cancel();
        retry?.Dispose();
    }

    private async Task RetrySnapshotDraft(string id, object? run, TimeSpan wait, CancellationTokenSource retry)
    {
        try { await Task.Delay(wait, retry.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (gate)
        {
            if (snapshotRetry != retry) return;
            snapshotRetry = null;
            retry.Dispose();
        }
        TranslateCurrentSnapshot(id, run);
    }

    private void TranslateCurrentSnapshot(string id, object? run)
    {
        string text, lang;
        int epoch;
        lock (gate)
        {
            if (snapshotChannel == null || !ReferenceEquals(ListeningRun, run)) return;
            (text, lang, epoch) = (snapshotText, partialLang, partialEpoch);
        }
        TranslateDraft(id, text, lang, epoch, run, snapshot: true);
    }

    private void OnFinal(HeardSegment seg)
    {
        RunState? run;
        lock (gate)
        {
            run = seg.ListeningRun as RunState ?? ListeningRun as RunState;
            if (run == null || !ReferenceEquals(ListeningRun, run)) return;
        }
        // Each listening run owns its own final gate. An old worker can finish without holding
        // the next run behind it; its run identity also rejects all late state writes.
        lock (run.FinalGate) OnFinalOne(seg, run);
    }

    private bool IsCurrentRun(object run)
    {
        lock (gate) return ReferenceEquals(ListeningRun, run);
    }

    private void OnFinalOne(HeardSegment seg, object run)
    {
        string id;
        double offset;
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run) || SessionId is not { } active) return;
            id = active;
            offset = timeOffsetSeconds;
        }
        var target = TargetFor(seg.Lang);
        // Two voices never share a line: hear whose this is first (tens of milliseconds). A line with
        // hardly a letter (a breath, a click) gets no voiceprint.
        int? voice = settings.SpeakerVoices && speakers != null && seg.Samples != null && seg.Text.Count(char.IsLetter) >= 2
            ? speakers.Voice(seg.Samples, () => IsCurrentRun(run), (from, into) => Relabel(from, into, run)) : null;
        // Seconds since the meeting started, from the audio clock (plus resume offset when continuing an ended meeting).
        var t = offset + seg.Start;
        var segEnd = offset + seg.End;
        string lineId;
        bool joined;
        string draft, draftFrom, endedSrc, endedDst;
        var fromSnapshot = false;
        Func<string, float[], CancellationToken, Task<Recognized?>>? refine;
        Action? notifyStore;
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run)) return;
            endWatch?.Heard(DateTime.Now);
            // Whisper can return "auto"; it is not a language for speak-back.
            if (!string.IsNullOrWhiteSpace(seg.Lang) && !seg.Lang.Equals("auto", StringComparison.OrdinalIgnoreCase))
                TheirLanguage = seg.Lang;
            refine = refineLine is { } captured ? (_, samples, ct) => captured(samples, ct)
                : !settings.UseRemoteAsr && settings.RefineWithRemoteAsr ? RefineLine : null;
            draft = draftFrom = endedSrc = endedDst = "";
            // A delayed final is still valid for the transcript, but cannot consume the live draft
            // from a newer interval (the other audio channel may already have resumed).
            if (!IsPaused && (snapshotChannel == null || snapshotChannel == seg.Channel) &&
                (seg.InputEpoch == null || seg.InputEpoch == listen.InputEpoch))
            {
                fromSnapshot = snapshotChannel != null;
                draft = partialTranslation;
                draftFrom = partialTranslatedFrom;
                endedSrc = frozenSrc;
                endedDst = frozenDst;
                partial = "";
                snapshotChannel = null;
                snapshotText = "";
                CancelSnapshotRetry();
                partialTranslation = partialTranslatedFrom = frozenSrc = frozenDst = "";
                lastDraftSent = "";
                partialEpoch++;
            }
            // A piece joins only the line before it on its own channel: the PC and the microphone
            // are two people, never one line. Timed lines already have their own replay positions.
            var ch = Math.Clamp(seg.Channel, 0, 1);
            var prev = lastThemId[ch] == null ? null : store.Get(id)?.Lines.FirstOrDefault(l => l.Id == lastThemId[ch]);
            var prevCut = lastCut[ch];
            var closeBefore = t - lastEnd[ch];
            joined = prev != null && !seg.KeepSeparate && !seg.NewSpeaker && !seg.StartsAfterPause && prev.SrcLang == seg.Lang
                     && (voice == null || prev.Voice == null || voice == prev.Voice)
                     && HeardText.Continues(prev.Src, seg.Text, closeBefore, prevCut);
            lastCut[ch] = seg.Cut;
            lastEnd[ch] = segEnd;
            if (joined)
            {
                lineId = prev!.Id;
                var text = HeardText.Join(prev.Src, seg.Text, stripEllipsis: prevCut);
                notifyStore = store.MutateDeferred(id, _ =>
                {
                    prev.Src = text;
                    prev.End = Math.Round(segEnd, 2);
                    prev.Fixes = LineFix.Merge(prev.Fixes, seg.Fixes);
                });
            }
            else
            {
                lineId = Guid.NewGuid().ToString("N")[..12];
                var line = new TranscriptLine
                {
                    Id = lineId, T = Math.Round(t, 2), End = Math.Round(segEnd, 2), Speaker = "them",
                    Src = seg.Text, SrcLang = seg.Lang, DstLang = target, Voice = voice, Fixes = seg.Fixes?.ToList(),
                };
                // Two channels hand lines over out of order: keep the transcript in time order.
                notifyStore = store.MutateDeferred(id, s =>
                {
                    var at = s.Lines.Count;
                    while (at > 0 && s.Lines[at - 1].T > line.T) at--;
                    s.Lines.Insert(at, line);
                });
                lastThemId[ch] = lineId;
                if (ch == 1) micLines.Add(lineId);
            }
        }
        notifyStore?.Invoke();
        string? missing = null;
        string? expect = null;
        var needsTranslation = settings.TranslationOn && !Languages.SameLanguage(seg.Lang, target);
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run)) return;
            lastShownId = lineId;
            if (!needsTranslation)
            {
                // Finalized line needs no translation (same language as target): never keep a stale
                // draft translation from a misdetected partial (e.g. "hat" -> "帽子" over a Chinese line).
                standIns.Remove(lineId);
                settled.Remove(lineId);
            }
            else
            {
                // What the draft lacks of the line, null when the recognizer heard it again differently.
                bool Within(string from) => from.Length > 0 && StableDraft.Letters(from) <= StableDraft.Letters(seg.Text) + StableDraft.MaxDrift;
                string? Rest(string from) => fromSnapshot ? StableDraft.RestFromPrefix(from, seg.Text)
                    : Within(from) ? StableDraft.Rest(from, seg.Text) ?? StableDraft.RestLoosely(from, seg.Text) : null;
                var rest = draft.Length > 0 ? Rest(draftFrom) : null;
                // The sentence being said came out differently once finished: keep the sentences that had
                // ended, and translate the rest of the line after them.
                if (rest == null && endedDst.Length > 0 && Rest(endedSrc) is { } afterEnded)
                {
                    draft = endedDst;
                    rest = afterEnded;
                }
                if (rest != null)
                {
                    // A piece joined on: the line's translation as on screen plus the draft of the piece.
                    // The earlier part must have words on screen that stay (kept, or its own translation).
                    var before = joined ? standIns.GetValueOrDefault(lineId) ?? store.Get(id)?.Lines.FirstOrDefault(l => l.Id == lineId)?.Dst : null;
                    var stays = !joined || (before is { Length: > 0 } && (settled.Contains(lineId) || !standIns.ContainsKey(lineId)));
                    standIns[lineId] = expect = StableDraft.Join(before ?? "", draft, target);
                    if (stays)
                    {
                        settled.Add(lineId);
                        if (rest.Length > 0) missing = rest;
                    }
                    else settled.Remove(lineId);
                }
                else
                {
                    // No draft to keep: the line's own translation shows when it comes.
                    if (!fromSnapshot && draft.Length > 0 && Within(draftFrom))
                    {
                        var before = joined ? standIns.GetValueOrDefault(lineId) ?? store.Get(id)?.Lines.FirstOrDefault(l => l.Id == lineId)?.Dst : null;
                        standIns[lineId] = StableDraft.Join(before ?? "", draft, target);
                    }
                    settled.Remove(lineId);
                }
            }
        }
        LineChanged?.Invoke(lineId);
        if (!IsCurrentRun(run)) return;
        Render(id, run);
        if (voice is { } v && speakers?.CentroidOf(v) is { } centroid)
            UpdateVoiceProfile(id, v, centroid, run);
        if (missing != null) _ = AddMissing(id, lineId, missing, seg.Lang, target, expect!);
        TranslateLine(id, lineId);
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run)) return;
            if (CheckMeetingLine is { } scopedCheck) TrackCorrection(id, Task.Run(() => Check(scopedCheck, id, lineId, seg.Text)));
            else if (CheckLine is { } check) TrackCorrection(id, Task.Run(() => Check((_, text) => check(text), id, lineId, seg.Text)));
            if (refine is not null && seg.Samples is { Length: >= 4800 }
                && QueueRefine(refine, id, lineId, seg.Text, seg.Samples, voice != null) is { } job) TrackCorrection(id, job);
        }
        // Trigger early name extraction when a cue keyword appears, else check every 20 lines.
        namer?.OnLine(id, seg.Text, voice != null);
    }

    private void UpdateVoiceProfile(string sessionId, int voice, float[] centroid, object run)
    {
        int count;
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run)) return;
            voiceSampleCounts.TryGetValue(voice, out count);
            count++;
            voiceSampleCounts[voice] = count;
        }
        // Persist updated voiceprint centroid at powers of two so post-meeting enrollment has a clean centroid without disk churn.
        if ((count & (count - 1)) == 0)
            store.SetVoiceVector(sessionId, voice, centroid);

        if (count >= 2) EvaluateVoiceProfiles(sessionId, voice.ToString(), reevaluate: count == 2);
    }

    private void EvaluateVoiceProfiles(string sessionId, string? key, bool reevaluate)
    {
        if (voiceLibrary == null || voiceLibrary.Count == 0) return;
        var legacy = string.Equals(settings.VoiceMatchMode, "legacy", StringComparison.OrdinalIgnoreCase);
        if (legacy && key == null) return;
        var stable = StableVoiceCentroids();
        var centered = VoiceCentering.Center(stable);
        var profiles = voiceLibrary.Profiles;
        var changed = false;
        // When a voice first becomes stable the whole meeting mean changes. Revisit all
        // unnamed voices then; in legacy mode only the current voice is ever assigned.
        var revisit = !legacy && reevaluate;
        var candidates = revisit ? stable.Keys.Order(StringComparer.Ordinal).ToArray()
            : key != null && stable.ContainsKey(key) ? [key] : [];
        store.MutateIfChanged(sessionId, s =>
        {
            if (revisit && s.VoiceGuesses != null)
                foreach (var candidate in s.VoiceGuesses.Where(kv => kv.Value.Evidence == VoiceLibrary.GuessEvidence).Select(kv => kv.Key).ToArray())
                    changed |= s.VoiceGuesses.Remove(candidate);
            foreach (var candidate in candidates)
            {
                if (s.VoiceNames?.ContainsKey(candidate) == true) continue;
                var previous = s.VoiceGuesses?.GetValueOrDefault(candidate);
                if (previous != null && (legacy || previous.Evidence != VoiceLibrary.GuessEvidence)) continue;
                var decision = VoiceLibrary.Compare(profiles, stable[candidate], centered.GetValueOrDefault(candidate));
                var oldName = Taken(s, candidate, decision.LegacyName) ? null : decision.LegacyName;
                var newName = Taken(s, candidate, decision.Name) ? null : decision.Name;
                static string Logged(string? name) => name == null ? "none" : System.Text.Json.JsonSerializer.Serialize(name);
                Log.Debug(FormattableString.Invariant($"voices: legacy={Logged(oldName)} centered={Logged(newName)}{(newName != null && !decision.Automatic ? " (guess)" : "")} raw={decision.RawScore:F3} residual={decision.CenteredScore:F3} stable={stable.Count}"));
                var selected = legacy ? oldName : newName;
                if (!legacy && selected != null && decision.Automatic)
                {
                    (s.VoiceNames ??= new())[candidate] = selected;
                    s.VoiceGuesses?.Remove(candidate);
                    changed = true;
                }
                else if (selected != null)
                {
                    var next = new VoiceGuess(selected, legacy ? VoiceLibrary.LegacyEvidence : VoiceLibrary.GuessEvidence);
                    if (next == previous) continue;
                    (s.VoiceGuesses ??= new())[candidate] = next;
                    changed = true;
                }
                else if (previous != null)
                {
                    s.VoiceGuesses!.Remove(candidate);
                    changed = true;
                }
            }
            return changed;
        });
        if (changed) LineChanged?.Invoke("");

        static bool Taken(Session s, string key, string? name) => name != null &&
            (s.VoiceNames?.Any(kv => kv.Key != key && string.Equals(kv.Value, name, StringComparison.CurrentCultureIgnoreCase)) == true
             || s.VoiceGuesses?.Any(kv => kv.Key != key && string.Equals(kv.Value.Name, name, StringComparison.CurrentCultureIgnoreCase)) == true);
    }

    /// Asks the AI check about a piece just heard; its corrections go into the line (wherever the
    /// misheard words still are), marked like the glossary's own, and the line is translated again.
    private async Task Check(Func<string, string, Task<List<LineFix>?>> check, string sessionId, string lineId, string heard)
    {
        try
        {
            if (await check(sessionId, heard) is not { Count: > 0 } fixes) return;
            var changed = false;
            store.Mutate(sessionId, s =>
            {
                if (s.Lines.FirstOrDefault(l => l.Id == lineId) is not { } line) return;
                foreach (var f in fixes)
                {
                    if (!line.Src.Contains(f.From)) continue;
                    line.Src = line.Src.Replace(f.From, f.To);
                    line.Fixes = LineFix.Merge(line.Fixes, [f]);
                    changed = true;
                }
            });
            if (!changed) return;
            // Corrected words: the draft on screen says the old ones, the new translation must show.
            lock (gate) settled.Remove(lineId);
            Log.Debug($"glossary: the AI check corrected {fixes.Count} word(s) in a line");
            LineChanged?.Invoke(lineId);
            Render(sessionId);
            TranslateLine(sessionId, lineId);
        }
        catch (Exception e) { Log.Debug($"glossary: AI check failed {e.Message}"); }
    }

    // Registration and the stop snapshot share gate, so no text-changing job is queued after finalization.
    private void TrackCorrection(string id, Task task)
    {
        if (!transcriptCorrections.TryGetValue(id, out var pending)) transcriptCorrections[id] = pending = [];
        pending.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (gate)
            {
                pending.Remove(completed);
                if (pending.Count == 0) transcriptCorrections.Remove(id);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private Task? QueueRefine(Func<string, float[], CancellationToken, Task<Recognized?>> refine, string sessionId, string lineId,
        string localSegmentText, float[] samples, bool hasVoice)
    {
        // Cap queued audio segments so a slow network can never accumulate unbounded PCM buffers.
        if (Interlocked.Increment(ref refinePending) > MaxRefinePending)
        {
            Interlocked.Decrement(ref refinePending);
            Log.Debug("remote-asr: refine queue full, skipping segment");
            return null;
        }
        return Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await refineSlots.WaitAsync().ConfigureAwait(false);
                acquired = true;
                var refined = await refine(sessionId, samples, CancellationToken.None).ConfigureAwait(false);
                if (refined == null || string.IsNullOrWhiteSpace(refined.Text)) return;

                var cleanRefined = refined.Text.Trim();
                var cleanLocal = localSegmentText.Trim();
                if (cleanRefined.Length == 0 || string.Equals(cleanRefined, cleanLocal, StringComparison.Ordinal))
                    return;

                var refinedFixes = LineFix.Kept(refined.Fixes, cleanRefined);
                var changed = false;
                var langChanged = false;
                string? updatedSrc = null;

                store.Mutate(sessionId, s =>
                {
                    if (s.Lines.FirstOrDefault(l => l.Id == lineId) is not { } line) return;
                    string nextSrc;
                    if (string.Equals(line.Src.Trim(), cleanLocal, StringComparison.Ordinal))
                    {
                        nextSrc = cleanRefined;
                        line.Fixes = refinedFixes;
                    }
                    else
                    {
                        var idx = line.Src.IndexOf(localSegmentText, StringComparison.Ordinal);
                        if (idx < 0) idx = line.Src.IndexOf(cleanLocal, StringComparison.Ordinal);
                        if (idx < 0) return;
                        var replaceLen = line.Src.IndexOf(localSegmentText, StringComparison.Ordinal) >= 0
                            ? localSegmentText.Length
                            : cleanLocal.Length;
                        nextSrc = string.Concat(line.Src.AsSpan(0, idx), cleanRefined, line.Src.AsSpan(idx + replaceLen));
                        line.Fixes = LineFix.Merge(line.Fixes, refinedFixes);
                    }
                    if (string.Equals(line.Src, nextSrc, StringComparison.Ordinal)) return;
                    line.Src = nextSrc;
                    updatedSrc = nextSrc;
                    if (!string.IsNullOrWhiteSpace(refined.Lang)
                        && !refined.Lang.Equals("auto", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(line.SrcLang, refined.Lang, StringComparison.OrdinalIgnoreCase))
                    {
                        line.SrcLang = refined.Lang;
                        line.DstLang = TargetFor(refined.Lang);
                        langChanged = true;
                    }
                    if (Languages.SameLanguage(line.SrcLang, line.DstLang))
                        line.Dst = null;
                    changed = true;
                });

                if (!changed) return;
                lock (gate)
                {
                    settled.Remove(lineId);
                    standIns.Remove(lineId);
                }
                if (SessionId != sessionId) store.SaveNow(sessionId);
                Log.Debug($"remote-asr: refined line {lineId}{(langChanged ? " (lang updated)" : "")}");
                LineChanged?.Invoke(lineId);
                Render(sessionId);
                TranslateLine(sessionId, lineId);
                if (!string.IsNullOrEmpty(updatedSrc)) namer?.OnLine(sessionId, updatedSrc, hasVoice);
            }
            catch (Exception ex)
            {
                Log.Debug($"remote-asr: background refine failed ({ex.GetType().Name})");
            }
            finally
            {
                if (acquired) refineSlots.Release();
                Interlocked.Decrement(ref refinePending);
            }
        });
    }

    /// The words the draft lacked when the line ended, translated and added after what is on screen.
    /// Failing, the line's own translation shows instead when it comes.
    private async Task AddMissing(string sessionId, string lineId, string missing, string lang, string target, string expect)
    {
        var outText = await translator.Translate(missing, lang, target, TranslationService.Kind.Draft,
            context: VocabularyContext?.Invoke(sessionId), names: NamesFor(sessionId));
        lock (gate)
        {
            if (!standIns.TryGetValue(lineId, out var now) || now != expect || !settled.Contains(lineId)) return;
            if (outText != null) standIns[lineId] = StableDraft.Join(now, outText, target);
            else
            {
                settled.Remove(lineId);
                if (store.Get(sessionId)?.Lines.FirstOrDefault(l => l.Id == lineId)?.Dst != null) standIns.Remove(lineId);
            }
        }
        LineChanged?.Invoke(lineId);
        Render(sessionId);
    }

    /// The translation of a line as the live views show it while the meeting runs: what was on screen
    /// (the draft, grown), not the line's own translation that came later in other words. Null: the
    /// line's own.
    public string? Shown(string lineId)
    {
        lock (gate) return standIns.GetValueOrDefault(lineId);
    }

    private IReadOnlyList<string>? NamesFor(string id) => VocabularyContext == null ? null : NotesEngine.GlossaryFrom(store.Get(id)?.Notes);

    private void TranslateLine(string sessionId, string lineId, int attempt = 0, GlossaryContext? context = null)
    {
        var line = store.Get(sessionId)?.Lines.FirstOrDefault(l => l.Id == lineId);
        if (line == null || !settings.TranslationOn) return;
        var src = line.Src;
        if (Languages.SameLanguage(line.SrcLang, line.DstLang)) return;
        string? shown;
        lock (gate) shown = standIns.GetValueOrDefault(lineId);
        context ??= VocabularyContext?.Invoke(sessionId);
        var names = NamesFor(sessionId);
        _ = Task.Run(async () =>
        {
            var outText = await translator.Translate(src, line.SrcLang, line.DstLang, TranslationService.Kind.Sentence, shown, context, names);
            if (outText == null)
            {
                // No translator answered: try again later so the record ends up bilingual.
                if (attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20 * (attempt + 1)));
                    if (line.Dst == null && line.Src == src) TranslateLine(sessionId, lineId, attempt + 1, context);
                }
                return;
            }
            // The line grew while this was out: its newer translation wins.
            if (line.Src != src) return;
            store.Mutate(sessionId, _ => line.Dst = outText);
            bool kept;
            lock (gate)
            {
                kept = settled.Contains(lineId);
                if (!kept) standIns.Remove(lineId);
            }
            LineChanged?.Invoke(lineId);
            if (!kept) Render(sessionId);
        });
    }

    /// A stray voice was folded into a main one: its lines (and a name given to it, if the main
    /// voice has none) move over, so the transcript shows one person where it showed two.
    private void Relabel(int from, int into, object run)
    {
        string id;
        Action? notify;
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run) || SessionId is not { } active) return;
            id = active;
            MergeVoiceCounts(from, into);
            notify = store.MutateDeferred(id, s => SpeakerLabels.MergeVoice(s, from, into));
        }
        notify?.Invoke();
        if (!IsCurrentRun(run)) return;
        EvaluateVoiceProfiles(id, key: null, reevaluate: true);
        LineChanged?.Invoke("");
    }

    /// The user said two voices are one person. In the meeting being
    /// heard, what they say next goes to that one voice too.
    public void MergeVoices(string id, int from, int into)
    {
        if (from == into) return;
        if (id == SessionId)
        {
            speakers?.Merge(from, into);
            MergeVoiceCounts(from, into);
        }
        store.Mutate(id, s => SpeakerLabels.MergeVoice(s, from, into));
        if (id == SessionId) EvaluateVoiceProfiles(id, key: null, reevaluate: true);
        Log.Debug($"speakers: voice {from} merged into {into}");
        LineChanged?.Invoke("");
    }

    /// An explicit live merge takes precedence over the automatic after-meeting review.
    public bool MergeLiveVoices(string id, int from, int into)
    {
        RunState? run;
        lock (lifecycleGate) run = ListeningRun as RunState;
        if (run == null) return false;
        Action? notify;
        lock (run.FinalGate)
        lock (gate)
        {
            if (!ReferenceEquals(ListeningRun, run) || SessionId != id) return false;
            notify = store.MergeLiveVoicesDeferred(id, from, into, out var changed);
            if (!changed) return false;
            speakers?.Merge(from, into);
            MergeVoiceCounts(from, into);
        }
        notify?.Invoke();
        if (IsCurrentRun(run))
        {
            EvaluateVoiceProfiles(id, key: null, reevaluate: true);
            LineChanged?.Invoke("");
        }
        return true;
    }

    private void MergeVoiceCounts(int from, int into)
    {
        lock (gate)
            if (voiceSampleCounts.Remove(from, out var count))
                voiceSampleCounts[into] = voiceSampleCounts.GetValueOrDefault(into) + count;
    }

    /// Something I said into the room (speak-back), recorded as "me".
    public void AddMine(string src, string srcLang, string? dst, string dstLang)
    {
        var id = SessionId;
        if (id == null) return;
        var t = isResumedSession ? timeOffsetSeconds + listen.FedSeconds : ElapsedSeconds;
        var line = new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N")[..12], T = Math.Round(t, 2),
            Speaker = "me", Src = src, SrcLang = srcLang, Dst = dst, DstLang = dstLang,
        };
        store.Mutate(id, s => s.Lines.Add(line));
        endWatch?.Heard(DateTime.Now);
        LineChanged?.Invoke(line.Id);
    }

    /// The subtitle: two running streams, what was said and its translation — the last few lines
    /// heard plus the one being said. The subtitle window shows the end of each. The AI's translation
    /// of a line comes a second or so after the line: until then the translation stream keeps the
    /// lines before it rather than going blank, and the new translation is added on, not swapped in.
    private void Render(string id, object? expectedRun = null)
    {
        List<TranscriptLine> recent = [];
        string p, pt, pl, translation;
        object? run;
        lock (gate)
        {
            if (SessionId != id || expectedRun != null && !ReferenceEquals(ListeningRun, expectedRun)) return;
            run = ListeningRun;
            if (lastShownId != null && store.Get(id)?.Lines is { } lines)
                recent = Recent(lines, lastShownId);
            p = partial;
            pt = partialTranslation;
            pl = partialLang;
            var lang = pl.Length > 0 ? pl : recent.LastOrDefault()?.SrcLang;
            var join = Languages.Joiner(TargetFor(lang));
            translation = string.Join(join, recent.Select(l => standIns.GetValueOrDefault(l.Id) ?? l.Dst ?? "").Append(pt).Where(x => x.Length > 0));
        }
        var last = recent.LastOrDefault();
        var srcJoin = Languages.Joiner(pl.Length > 0 ? pl : last?.SrcLang ?? "en");
        var source = string.Join(srcJoin, recent.Select(l => l.Src).Append(p).Where(x => x.Length > 0));
        SubtitleChanged?.Invoke(new Subtitle(source, translation, p.Length > 0, last?.Id, p, pt) { SessionId = id, Run = run });
    }


    /// The lines still on screen: the one last shown and up to two heard just before it, back to
    /// the first pause of more than ten seconds (after a pause the subtitle starts afresh).
    internal static List<TranscriptLine> Recent(IReadOnlyList<TranscriptLine> lines, string lastId)
    {
        var at = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
            if (lines[i].Id == lastId) { at = i; break; }
        if (at < 0) return [];
        var recent = new List<TranscriptLine> { lines[at] };
        for (var i = at - 1; i >= 0 && recent.Count < 3; i--)
        {
            var l = lines[i];
            if (l.Speaker != "them") continue;
            var gap = recent[0].T - (l.End ?? l.T);
            if (gap > 10) break;
            recent.Insert(0, l);
        }
        return recent;
    }
}
