using System.IO;
using HuiYi.Localization;
using System.Windows;
using System.Windows.Threading;
using HuiYi.Audio;
using HuiYi.Speak;
using HuiYi.Speech;
using HuiYi.Sync;

namespace HuiYi.App;

/// The product name shown to users. Kept in one place: it is not "Cicada"/"知了", which belong to
/// the macOS project this one follows.
public static class Brand
{
    public static string Name => L.Language.StartsWith("zh") ? L.T("会译") : "HuiYi";
    public static string Tagline => L.T("会议实时字幕与纪要");
}

/// Wires the engines together and owns the windows. Engines raise events on worker threads; every
/// handler here hops to the UI thread first.
public sealed partial class AppModel
{
    public AppSettings Settings { get; } = AppSettings.Load();
    public SessionStore Store { get; } = new();
    public AiClient Ai { get; } = new();
    public ModelStore Models { get; } = new();
    public TranslationService Translator { get; }
    private readonly AiClient translationAi;
    private string? translationAiProviderId;
    public NotesEngine Notes { get; }
    /// 整理稿: the transcript cleaned up by the AI, written on request (or with the notes, if asked).
    public CleanupEngine Cleanup { get; }
    public MeetingController? Meeting { get; private set; }
    public SpeakEngine? Speak { get; private set; }
    /// 同声传译's microphone switch: CABLE Output as the system mic while it is on.
    public MicRouting Routing { get; }
    public ISpeechRecognizer? Recognizer { get; private set; }
    /// The user's own notes templates (built-in ones are in `NoteTemplates.BuiltIn`).
    public List<NoteTemplate> MyTemplates { get; } = NoteTemplates.LoadMine();
    /// The user's glossary: recognition is corrected against it, translations and notes follow it.
    public Glossary Glossary { get; }
    public GlossaryReview GlossaryReview { get; } = new();
    /// Cross-meeting voiceprint library (stores normalized embeddings only, never raw audio).
    public VoiceLibrary Voices { get; } = new();
    /// Cross-device WebDAV cloud sync engine (completed meetings, organization, glossary, templates).
    public SyncEngine Sync { get; }

    public IReadOnlyList<NoteTemplate> Templates => NoteTemplates.All(MyTemplates);

    /// The template a meeting's notes follow: its own pick, else the default.
    public NoteTemplate TemplateFor(Session? s) => NoteTemplates.Find(s?.TemplateId ?? Settings.DefaultTemplateId, MyTemplates);

    public void SaveTemplates() => TrySaveTemplates([.. MyTemplates]);

    public bool TrySaveTemplates(List<NoteTemplate> mine)
    {
        if (!NoteTemplates.TrySaveMine(mine)) return false;
        MyTemplates.Clear();
        MyTemplates.AddRange(mine);
        // A deleted default falls back to the general template.
        if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
        {
            Settings.DefaultTemplateId = NoteTemplates.DefaultId;
            Settings.Save();
        }
        StateChanged?.Invoke();
        Sync.RequestAutoSync(5000);
        return true;
    }

    private void ApplySyncedTemplates(List<NoteTemplate> synced)
    {
        Ui(() =>
        {
            MyTemplates.Clear();
            MyTemplates.AddRange(synced.Where(t => !t.BuiltIn));
            NoteTemplates.SaveMine(MyTemplates);
            if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
            {
                Settings.DefaultTemplateId = NoteTemplates.DefaultId;
                Settings.Save();
            }
            StateChanged?.Invoke();
        });
    }

    public event Action? StateChanged;
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action? NotesChanged;
    public event Action? CleanupChanged;
    public event Action? SpeakChanged;
    public event Action<string>? Toast;
    public event Action<MeetingEndWatch.Pending?>? EndPending;

    private readonly Dispatcher ui = Application.Current.Dispatcher;
    private Task? loading;
    private AsrEngines? asrEngines;
    private Voiceprints? voiceprints;
    private Native.KeyWatch? keyWatch;

    public bool IsListening => Meeting?.IsListening == true;
    public bool IsPaused => Meeting?.IsPaused == true;
    public string? LiveSessionId => Meeting?.SessionId;
    internal object? ListeningRun => Meeting?.ListeningRun;
    public AsrModel ActiveAsrModel => AppSettings.AsrChoiceLocalModel(EffectiveRealtimeChoice) ?? AsrModels.Parse(Settings.AsrModel);
    public bool ModelsReady => IsAsrChoiceReady(RealtimeChoice, AsrScene.Realtime) && Models.IsVadReady;

    public static IReadOnlyList<string> SystemLanguages()
    {
        try { return Windows.System.UserProfile.GlobalizationPreferences.Languages.ToArray(); }
        catch { return [System.Globalization.CultureInfo.CurrentUICulture.Name]; }
    }

    public AppModel(bool preview = false)
    {
        Glossary = new(projectExists: Store.HasGroup);
        L.SetLanguage(Settings.UiLanguage);
        ReadingScale.Records.Factor = Settings.ReadingScale;
        ReadingScale.Instance.Factor = Settings.EffectiveLivePanelReadingScale();
        ReadingScale.Interface.Factor = Settings.UiScale;
        Routing = new MicRouting(Settings);
        // A recording kept for the after-meeting check outlives the app only if it crashed: drop it,
        // unless echo reduction was running then: keep the raw tracks and turn echo reduction off.
        if (!preview)
        {
            ArchiveEchoCancellation.PrepareRecordingsOnStartup(Paths.Recordings, Settings, out var echoSettingChanged);
            if (echoSettingChanged) Settings.Save();
        }
        Ai.Provider = Settings.ActiveProvider;
        Ai.Settings = () => Settings;
        Ai.Refresh();
        TranslationSourceWasRemoved = Settings.ResetMissingTranslationService();
        if (TranslationSourceWasRemoved) Settings.Save();
        translationAi = Ai.CreateSibling(Settings.SelectedTranslationProvider);
        translationAiProviderId = Settings.SelectedTranslationProvider()?.Id;
        Translator = new TranslationService(Ai, translationAi);
        Notes = new NotesEngine(Ai, Store)
        {
            Template = TemplateFor,
            SpeakerDisplay = SpeakerDisplayFor,
            Terms = Glossary,
            UseGlossary = () => Settings.GlossaryOn,
            GlossaryProject = s => ProjectFor(s.Id),
            Live = () => Settings.LiveNotes,
            Language = () => Languages.EnglishName(
                Settings.NotesLanguage != "auto" ? Settings.NotesLanguage
                : Settings.Target != "auto" ? Settings.Target : Languages.MyLanguage(SystemLanguages())),
            OnFinalNotes = OnFinalNotesAsync,
        };
        Store.SetGroupExportDefaultSpeakerDisplay(Settings.SpeakerDisplay);
        Store.GroupExportFailed += (_, draft, sessionSave) => Say(sessionSave
            ? L.T("逐字稿未保存，无法自动导出。请检查会议数据目录后，从导出菜单重试。")
            : L.F("{0}自动导出失败。检查分组导出文件夹后，可从本场会议的导出菜单重试。", DraftLabel(draft)));
        Store.GroupExportRetried += (_, draft) => Say(L.F("已重新导出{0}", DraftLabel(draft)));
        Cleanup = new CleanupEngine(Ai, Store)
        {
            Terms = Glossary,
            UseGlossary = () => Settings.GlossaryOn,
            GlossaryProject = s => Store.GroupOf(s.Id),
            Template = s => TemplateFor(s).Id,
        };
        Translator.Terms = Glossary;
        Translator.UseGlossary = () => Settings.GlossaryOn;
        Translator.Machine = () => Settings.MachineTranslator;
        Glossary.CurrentTemplate = () => TemplateFor(null).Id;
        Ai.Changed += () => Ui(() => StateChanged?.Invoke());
        Sync = new SyncEngine(() => Settings.Sync, Store, Glossary, () => MyTemplates.ToList(), ApplySyncedTemplates, voices: Voices);
        Sync.Changed += () => Ui(() => StateChanged?.Invoke());
        Notes.Changed += () => Ui(() =>
        {
            NotesChanged?.Invoke();
            if (!IsListening) Sync.RequestAutoSync(6000);
        });
        Cleanup.Changed += () => Ui(() =>
        {
            CleanupChanged?.Invoke();
            if (!IsListening) Sync.RequestAutoSync(6000);
        });
        Store.Changed += () =>
        {
            if (!IsListening) Sync.RequestAutoSync(6000);
        };
        Glossary.Changed += () =>
        {
            if (!IsListening) Sync.RequestAutoSync(6000);
        };
        Voices.Changed += () =>
        {
            if (!IsListening) Sync.RequestAutoSync(6000);
        };
        Translator.MachineLimited += id => Ui(() =>
        {
            var who = MachineTranslators.ById(id) is { } e ? L.T(e.Name) : L.T("免费翻译");
            Toast?.Invoke(translationAi.Usable
                ? L.F("{0}暂时连不上，正在说的话先不翻译，整句译文由 {1} 提供", who, translationAi.Current?.Name)
                : L.F("{0}暂时连不上，字幕先只显示原文。可以在「设置 › 翻译与字幕」换一个翻译源", who));
        });
        if (!preview)
        {
            Models.PreferChinaMirror = Settings.ChinaMirror;
            if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
            if (translationAi.State == AiClient.KeyState.Unchecked) _ = translationAi.Check();
            if (ModelsReady) _ = EnsureRealtimeEngines();
            ApplySpeakKey();
            _ = Task.Run(() => AudioArchive.PruneExpired(Store, Settings.AudioRetentionDays));
            Sync.RequestAutoSync(2500);
        }
    }

    private void Ui(Action a)
    {
        if (ui.CheckAccess()) a();
        else ui.BeginInvoke(a);
    }

    private sealed record AsrEngines(ISpeechRecognizer Recognizer, OnDemandLocalAsr? Fallback, OnDemandLocalAsr? EchoLocal,
        ListenEngine Listen, MeetingController Meeting, SpeakEngine Speak, string Choice, CloudAsrRoute? Route) : IDisposable
    {
        internal bool HoldsModel(AsrModel model) => (Recognizer as OnDemandLocalAsr)?.Model == model ||
            Fallback?.Model == model || EchoLocal?.Model == model;

        public void Dispose()
        {
            try { Listen.Dispose(); }
            finally
            {
                try { Recognizer.Dispose(); } // The remote recognizer owns its failure fallback.
                finally { if (!ReferenceEquals(EchoLocal, Fallback)) EchoLocal?.Dispose(); }
            }
        }
    }

    private AsrEngines PrepareEngines(CloudAsrRoute? route, string? choice = null)
    {
        choice ??= route == null
            ? AppSettings.LocalAsrChoice(AsrModels.Parse(Settings.AsrModel))
            : AppSettings.RemoteAsrChoice(route.Backend, route.Backend == AsrBackends.OpenAi ? route.OpenAiSlot : null);
        var baseline = AsrModels.Parse(Settings.AsrModel);
        var asrModel = AppSettings.AsrChoiceLocalModel(choice) ?? baseline;
        var asrLang = asrModel == baseline ? Settings.AsrLanguage : null;
        var language = route == null ? asrLang : route.Language;
        ISpeechRecognizer rec;
        ISpeechRecognizer? echo = null;
        OnDemandLocalAsr? primaryLocal = null, fallback = null, echoLocal = null;
        if (route == null)
        {
            // Realtime recognition never loads the retired local 1.7B, even when an old setting
            // still names it as the preferred model.
            if (!AsrModelPolicy.IsOffered(asrModel))
                throw new InvalidOperationException(RetiredAsrHintMessage(AppSettings.LocalAsrChoice(asrModel), AsrScene.Realtime));
            rec = primaryLocal = DeferLocal(asrModel, asrLang);
        }
        else
        {
            // Echo and the local review can use the same weights as failover, but none load until a decode needs them.
            if (FindLocalAsrFallback(asrModel) is { } target)
                echoLocal = DeferLocal(target, target == asrModel ? asrLang : null);
            fallback = route.AutoFallback ? echoLocal : null;
            var cloud = LoadCloudRecognizer(route, fallback, LiveCloudFailed);
            rec = cloud;
            // Soniox may already have billed these samples; echo checks use an available local model only.
            // A live protocol setup names its own destination: echo checks must not send audio to the file address instead.
            echo = cloud is SonioxRecognizer || LiveProfile(choice) != null ? echoLocal : new WindowsEchoAsr(cloud, echoLocal);
        }
        // Whisper decodes autoregressively over a 30 s window: use 12 s max segments (cut at acoustic
        // energy valleys) so full sentences stay intact without mid-word chops or cut-boundary ellipses,
        // and pace live drafts by model speed (backlog guard skips drafts if behind).
        var partialEvery = asrModel switch
        {
            AsrModel.WhisperBase => TimeSpan.FromMilliseconds(1000),
            AsrModel.WhisperSmall => TimeSpan.FromMilliseconds(1800),
            _ => (TimeSpan?)null,
        };
        var listen = new ListenEngine(rec, Models, partialEvery: partialEvery, maxSpeech: 12f, echoRecognizer: echo);
        // Voiceprints load on first use; without the model, lines just stay 对方.
        Voiceprints? prints = null;
        var printsFailed = false;
        Voiceprints? Prints()
        {
            if (prints != null || printsFailed) return prints;
            try { prints = new Voiceprints(Models); voiceprints = prints; }
            catch (Exception e)
            {
                printsFailed = true;
                Log.Debug($"voiceprint model failed to load: {e.Message}");
            }
            return prints;
        }
        var tagger = new SpeakerTagger(Prints);
        // A long stretch holding two people (no pause between them) is cut where the voice changes.
        listen.Turns = (samples, heard) =>
        {
            if (!Settings.SpeakerVoices || Prints() is not { } p) return [];
            var finder = new TurnFinder(p.Embed, tagger.Nearest);
            return finder.Points(samples, heard.SentenceEnds());
        };
        var meeting = new MeetingController(Settings, Store, Translator, Notes, listen, SystemLanguages,
            tagger, new SpeakerNamer(Ai, Store), Voices);
        var speak = new SpeakEngine(Settings, rec, Translator, () => meeting.TheirLanguage, SystemLanguages, Ai, new WindowsSpeakPlatform());
        meeting.SubtitleChanged += s => Ui(() =>
        {
            if (ReferenceEquals(Meeting, meeting) && meeting.AcceptsSubtitle(s)) Subtitle?.Invoke(s);
        });
        meeting.LineChanged += id => Ui(() => LineChanged?.Invoke(id));
        meeting.StateChanged += () => Ui(() =>
        {
            UpdateScreenAwake();
            StateChanged?.Invoke();
            RefreshRealtimeWhenIdle();
        });
        meeting.Error += m => Ui(() => Toast?.Invoke(m));
        meeting.EndPending += p => Ui(() => EndPending?.Invoke(p));
        meeting.RedoForMeeting = (id, slice, lines, step) => Prints() is { } vp
            ? RedoMeeting(id, slice, lines, vp, primaryLocal, echoLocal, step) : null;
        meeting.ArchiveAudio = (id, paths) => Store.WriteRecordingArchive(id, paths, (folder, tracks) =>
            WindowsAudioArchive.CompressMeetingArchive(folder, tracks, Settings, archiveEchoShutdown.Token));
        meeting.CheckMeetingLine = CheckLine;
        meeting.VocabularyContext = GlossaryFor;
        meeting.SpeechVocabularyFor = (id, project) => Vocabulary(new(TemplateFor(Store.Get(id)).Id, project),
            language);
        speak.GlossaryContextFor = () => GlossaryFor(meeting.SessionId);
        speak.SpeechVocabularyFor = context => Vocabulary(context, language);
        meeting.Redone += (id, relabelled, split) => Ui(() => Toast?.Invoke(
            L.F("已用整场录音重新校对了发言人：{0} 句有调整{1}，纪要会随之更新。", relabelled + split, (split > 0 ? $"（其中 {split} 句拆成了两个人）" : ""))));
        speak.MyMic = Routing.MyMicId;
        speak.StateChanged += () => Ui(() => { SpeakChanged?.Invoke(); RefreshRealtimeWhenIdle(); });
        speak.Problem += m => Ui(() => Toast?.Invoke(m));
        speak.Spoke += (src, sl, dst, dl) => meeting.AddMine(src, sl, dst, dl);
        return new(rec, fallback, echoLocal, listen, meeting, speak, choice, route);
    }

    private void InstallEngines(AsrEngines engines)
    {
        loadedRealtimeChoice = engines.Choice;
        loadedCloudAsrRoute = engines.Route is { } route ? route with { ConfirmedKey = null } : null;
        asrEngines = engines;
        Recognizer = engines.Recognizer;
        Meeting = engines.Meeting;
        Speak = engines.Speak;
    }

    private void UnloadEngines()
    {
        var old = asrEngines;
        var oldPrints = voiceprints;
        loadedRealtimeChoice = null;
        loadedCloudAsrRoute = null;
        asrEngines = null;
        Recognizer = null;
        voiceprints = null;
        Meeting = null;
        Speak = null;
        try { old?.Dispose(); }
        catch (Exception e) { Log.Debug($"asr: engine release failed ({e.GetType().Name})"); }
        try { oldPrints?.Dispose(); }
        catch (Exception e) { Log.Debug($"asr: voiceprint release failed ({e.GetType().Name})"); }
    }

    /// Switches the active ASR model (and/or Whisper hint); the new weights load on first use.
    public async Task<bool> SwitchAsrModel(AsrModel nextModel, string? language = null)
    {
        if (AsrBusy || !AsrModelPolicy.IsOffered(nextModel)) return false;
        Settings.AsrTranscribeChoice ??= Settings.OnboardingDone ? TranscribeChoice : AppSettings.LocalAsrChoice(nextModel);
        if (AppSettings.AsrChoiceRemoteBackend(RealtimeChoice) == null)
            Settings.AsrRealtimeChoice = AppSettings.LocalAsrChoice(nextModel);
        Settings.AsrModel = AsrModels.IdOf(nextModel);
        if (language != null) Settings.AsrLanguage = language;
        Settings.Save();
        return await ReloadAsr();
    }

    /// Deletes a non-active ASR model's files to free disk space.
    public bool DeleteAsrModel(AsrModel target)
    {
        lock (transcribeGate)
        {
            if (!CanDeleteAsrModel(target)) return false;
            Models.DeleteAsr(target);
        }
        StateChanged?.Invoke();
        return true;
    }

    /// Prepares the live route without loading native ASR weights.
    public Task<bool> EnsureEngines() => applyingWindowsAsr ? Task.FromResult(false)
        : (IsListening || AsrBusy) && Meeting != null ? Task.FromResult(true)
        : EnsureRealtimeEngines();

    /// Developer switch (--feed): listen to this audio file instead of the PC, at real speed.
    public string? FeedFile { get; set; }
    /// Developer switch (--feed-mic): the microphone channel from this file too (with --feed), e.g. the
    /// video as a microphone hears it from the speakers.
    public string? FeedMicFile { get; set; }

    // One draft for new meetings opened from either window; keep it out of the saved ASR defaults.
    internal const string UnavailableMeetingGroup = "会议分组已不可用，请重新选择。";
    internal const string RestoreMeetingGroupFirst = "请先恢复分组。";
    private const string AsrChangedDuringStart = "语音识别配置已更改，请重新开始会议。";
    internal event Action? RealtimeSelectionChanged;
    // Shared by the records window, the live panel and the tray. An explicit pick wins over the last
    // meeting that actually started, which wins over the saved defaults.
    private bool pickedGroup;
    private string? nextGroup, nextModel;
    private bool? nextTodos;
    internal string? NextMeetingGroup => pickedGroup ? nextGroup : Settings.LastNewMeeting?.Project;
    internal string? NextMeetingModelOverride => nextModel;
    internal string NextMeetingModel => nextModel ?? Settings.LastNewMeeting?.AsrChoice ?? RealtimeChoice;
    internal bool NextMeetingTodos => nextTodos ?? Settings.LastNewMeeting?.IncludeInTodoCenter ?? Settings.IncludeNewMeetingsInTodoCenter;
    internal bool IsStartingMeeting => startingMeeting != null;

    internal void SelectNextMeetingGroup(string? group)
    {
        if (IsStartingMeeting || IsListening || NextMeetingGroup == group) return;
        (pickedGroup, nextGroup) = (true, group);
        RealtimeSelectionChanged?.Invoke();
    }

    internal void SelectNextMeetingModel(string choice)
    {
        if (IsStartingMeeting || IsListening || NextMeetingModel == choice) return;
        nextModel = choice;
        RealtimeSelectionChanged?.Invoke();
    }

    internal void SelectNextMeetingTodos(bool include)
    {
        if (IsStartingMeeting || IsListening || NextMeetingTodos == include) return;
        nextTodos = include;
        RealtimeSelectionChanged?.Invoke();
    }

    /// Cloud refinement of a locally recognised meeting is allowed once, for the shown destination and model.
    private RefinementOffer? refinementGrant;
    internal sealed record RefinementOffer(string Destination, string Model);

    /// What refinement would send where for the next meeting, or null when it cannot happen.
    internal RefinementOffer? OfferRefinement()
    {
        if (!Settings.RefineWithRemoteAsr || AppSettings.AsrChoiceLocalModel(NextMeetingModel) == null
            || AppSettings.AsrChoiceRemoteBackend(TranscribeChoice) is not { } backend) return null;
        var route = DescribeCloudAsrRoute(Settings, backend, AppSettings.AsrChoiceOpenAiPreset(TranscribeChoice));
        var key = route.CredentialDestination == null ? null : ReadBoundKey(Settings, route);
        return CanRefineWith(route, key) ? new(route.Destination, route.ModelLabel) : null;
    }

    internal bool RefinementGranted => refinementGrant != null && refinementGrant == OfferRefinement();

    internal void GrantRefinement(bool on)
    {
        if (IsStartingMeeting || IsListening) return;
        refinementGrant = on ? OfferRefinement() : null;
        RealtimeSelectionChanged?.Invoke();
    }

    internal static string RefinementMessage(RefinementOffer offer) =>
        L.F("本场会议每段本机识别完成的语音及服务支持的热词将发送至 {0}。模型：{1}。取消则仅使用本机实时识别。", offer.Destination, offer.Model);

    /// Answers the engine's question without a dialog: yes only for exactly what was authorised.
    internal bool ConfirmGrantedRefinement(string message) =>
        RefinementGranted && message == RefinementMessage(refinementGrant!);

    internal bool CanStartInGroup(string? group) => string.IsNullOrEmpty(group) || Store.HasActiveGroup(group);

    private TaskCompletionSource<bool>? startingMeeting;
    private CancellationTokenSource? cancelMeetingStart;
    private volatile bool shuttingDown;
    private readonly CancellationTokenSource archiveEchoShutdown = new();
    private volatile bool openingMeetingCapture;

    public Task<bool> StartListening(string? project = null, string? choice = null,
        string? resumeSessionId = null, Func<string, bool>? confirmRefinement = null, bool? includeInTodoCenter = null) =>
        StartListening(CancellationToken.None, project, choice, resumeSessionId, confirmRefinement, includeInTodoCenter);

    internal Task<bool> StartListening(CancellationToken requestCancellation, string? project, string? choice,
        string? resumeSessionId = null, Func<string, bool>? confirmRefinement = null, bool? includeInTodoCenter = null,
        Action<string>? onFailure = null)
    {
        TaskCompletionSource<bool> request;
        CancellationTokenSource cancellation;
        lock (transcribeGate)
        {
            if (shuttingDown || requestCancellation.IsCancellationRequested) return Task.FromResult(false);
            if (IsListening) return Task.FromResult(true);
            if (startingMeeting != null) return startingMeeting.Task;
            request = startingMeeting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // Link only when creating the request. A later caller joining this task cannot cancel it.
            cancellation = cancelMeetingStart = requestCancellation.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(requestCancellation) : new();
        }
        return StartAndRelease();

        async Task<bool> StartAndRelease()
        {
            var success = false;
            try
            {
                RealtimeSelectionChanged?.Invoke();
                return success = await StartMeeting(project, choice, resumeSessionId, confirmRefinement, includeInTodoCenter,
                    message => { if (!cancellation.IsCancellationRequested) (onFailure ?? Say)(message); }, cancellation.Token);
            }
            finally
            {
                lock (transcribeGate)
                {
                    startingMeeting = null;
                    cancelMeetingStart = null;
                    cancellation.Dispose();
                    request.TrySetResult(success);
                }
                if (success)
                {
                    // The meeting that just started is now what the next one begins from.
                    (pickedGroup, nextGroup, nextModel, nextTodos) = (false, null, null, null);
                    refinementGrant = null;
                }
                RealtimeSelectionChanged?.Invoke();
            }
        }
    }

    private async Task<bool> StartMeeting(string? project, string? choice, string? resumeSessionId,
        Func<string, bool>? confirmRefinement, bool? includeInTodoCenter, Action<string> reportFailure, CancellationToken cancellation)
    {
        Log.Debug($"listen: start requested (model {choice ?? "default"}, {(resumeSessionId == null ? "new" : "resume")})");
        if (!CheckMeetingGroup(project, resumeSessionId, reportFailure)) return false;
        if (choice != null && !IsAsrChoiceReady(choice, AsrScene.Realtime))
        {
            Log.Debug($"listen: start refused, model {choice} is not ready");
            reportFailure(StartBlockedMessage(choice));
            return false;
        }
        if (!await EnsureRealtimeEngines(choice, reportLoadFailure: false))
        {
            Log.Debug("listen: start refused, the recognizer is not available (see the asr: line above)");
            reportFailure(StartBlockedMessage(choice));
            return false;
        }
        if (cancellation.IsCancellationRequested) return false;
        if (IsListening) return true;
        var liveRoute = LiveRouteOf(choice ?? RealtimeChoice);
        var refinement = CaptureMeetingRefinement(loadedRealtimeChoice, resumeSessionId, project, confirmRefinement);
        if (cancellation.IsCancellationRequested) return false;
        if (IsListening) return true;
        IAudioSource? source = null;
        IPreparableAudioSource? loopback = null;
        SwitchableSource? nextMic = null;
        var micOnly = false;
        var ownsSource = true;
        lock (transcribeGate)
        {
            if (separateTranscriber || applyingWindowsAsr || loading != null)
            {
                reportFailure(L.T("请等本机转录完成后再开始会议或同声传译。"));
                return false;
            }
            if (!CheckRealtimeRoute(choice ?? RealtimeChoice, reportFailure)) return false;
            openingMeetingCapture = true;
        }
        try
        {
            // Confirm at least one enabled live input before touching the record. A --feed request
            // checks only its file, never opens a live device, and keeps the first decoded audio.
            try
            {
                if (FeedFile is { } feed)
                {
                    var file = new FileSource(feed);
                    source = FeedMicFile is { } micFeed ? new BothEnds(file, new FileSource(micFeed)) : file;
                    await file.PrepareAsync().WaitAsync(cancellation);
                }
                else
                {
                    var (pc, microphone) = WindowsCaptureSources?.Invoke() ?? CreateWindowsCaptureSources();
                    loopback = pc;
                    nextMic = microphone != null ? new SwitchableSource(microphone, Settings.ListenMic) : null;
                    try { await loopback.PrepareAsync().WaitAsync(cancellation); }
                    catch (Exception e) when (!cancellation.IsCancellationRequested && nextMic != null && Settings.ListenMic)
                    {
                        Log.Debug($"listen: system audio unavailable, checking microphone ({e.GetType().Name})");
                        loopback.Dispose();
                        loopback = null;
                        nextMic.On = true;
                        await nextMic.PrepareAsync().WaitAsync(cancellation);
                        micOnly = true;
                    }
                    source = new BothEnds(loopback != null ? new SteadySource(loopback) : null,
                        nextMic != null ? new SteadySource(nextMic) : null,
                        muteMic: () => Speak?.Status == SpeakEngine.State.Recording || Speak?.IsMonitoringPlayback == true,
                        mutePc: () => Speak?.IsMonitoringPlayback == true);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
            catch (Exception e)
            {
                Log.Debug($"listen: capture startup failed ({e.GetType().Name})");
                reportFailure(L.T("无法开始收听，请检查音频设备后重试。"));
                return false;
            }
            lock (transcribeGate)
            {
                if (cancellation.IsCancellationRequested) return false;
                if (micOnly && !Settings.ListenMic)
                {
                    reportFailure(L.T("无法开始收听，请检查音频设备后重试。"));
                    return false;
                }
                if (!CheckMeetingGroup(project, resumeSessionId, reportFailure)) return false;
                var selectedChoice = choice ?? RealtimeChoice;
                if (!CheckRealtimeRoute(selectedChoice, reportFailure)) return false;
                if (LiveRouteOf(selectedChoice) != liveRoute)
                {
                    reportFailure(L.T(AsrChangedDuringStart));
                    return false;
                }
                if (!IsAsrChoiceReady(selectedChoice, AsrScene.Realtime) || !Models.IsVadReady)
                {
                    reportFailure(StartBlockedMessage(selectedChoice));
                    return false;
                }
                bool? participation = string.IsNullOrWhiteSpace(resumeSessionId)
                    ? includeInTodoCenter ?? Settings.IncludeNewMeetingsInTodoCenter : null;
                try
                {
                    if (nextMic != null) nextMic.On = Settings.ListenMic;
                    if (cancellation.IsCancellationRequested) return false;
                    ownsSource = false; // TryStart owns the source even if binding the record throws.
                    var started = Meeting!.TryStart(source, project, resumeSessionId, refinement, participation, selectedChoice);
                    if (!started) return IsListening;
                }
                catch (Exception e) when (Meeting?.SessionId == null && e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    // The store checks under its own lock; a group can change after our preflight.
                    if (CheckMeetingGroup(project, resumeSessionId, reportFailure))
                        reportFailure(L.T(resumeSessionId == null ? "无法保存会议分组，未开始收听。" : "无法继续此会议"));
                    return false;
                }
                micSwitch = nextMic;
                // Only a new meeting that really started is remembered: cancel, failure and resume keep the last one.
                if (participation is { } included && !Settings.TryRememberNewMeeting(
                        new(string.IsNullOrEmpty(project) ? null : project, selectedChoice, included)))
                    Toast?.Invoke(L.T("无法保存下次会议的选择。"));
            }
        }
        finally
        {
            if (ownsSource)
            {
                if (source != null) source.Dispose();
                else
                {
                    loopback?.Dispose();
                    nextMic?.Dispose();
                }
            }
            lock (transcribeGate) openingMeetingCapture = false;
        }
        StateChanged?.Invoke();
        return true;
    }

    /// Everything that decides where this meeting's audio goes, key binding included.
    private string LiveRouteOf(string choice)
    {
        if (LiveProfile(choice) is not { } live) return choice;
        return string.Join("\n", choice, live.Protocol, live.Destination, live.Model, live.Language, live.Mode,
            live.Credential?.KeyId, live.Credential?.Destination);
    }

    private bool CheckRealtimeRoute(string choice, Action<string> reportFailure)
    {
        if (loadedRealtimeChoice == choice && LoadedRealtimeRouteIsCurrent()) return true;
        reportFailure(L.T(AsrChangedDuringStart));
        return false;
    }

    private bool CheckMeetingGroup(string? project, string? resumeSessionId, Action<string> reportFailure)
    {
        if (resumeSessionId != null)
        {
            if (!Store.IsMeetingGroupArchived(resumeSessionId)) return true;
            reportFailure(L.T(RestoreMeetingGroupFirst));
        }
        else
        {
            if (CanStartInGroup(project)) return true;
            reportFailure(L.T(UnavailableMeetingGroup));
        }
        return false;
    }

    internal Func<(IPreparableAudioSource Pc, Func<IPreparableAudioSource>? Microphone)>? WindowsCaptureSources { get; set; }

    private (IPreparableAudioSource Pc, Func<IPreparableAudioSource>? Microphone) CreateWindowsCaptureSources()
    {
        // Do not record our own interpreting cable. Keep the microphone unopened until enabled.
        DefaultDevices.KeepRealSpeaker();
        return (new LoopbackSource(), DefaultDevices.Mics().Count > 0 ? () => new MicSource(ListenMicId) : null);
    }

    private SwitchableSource? micSwitch;

    /// Why a start was refused, in words the user can act on (the details go to the debug log).
    private string StartBlockedMessage(string? choice)
    {
        if (Meeting?.IsRedoing == true) return L.T("正在后台校对上一场会议的发言人，校对完成后才能开始新会议。");
        if (applyingWindowsAsr || Volatile.Read(ref transcribing) != 0) return L.T("请等本机转录完成后再开始会议或同声传译。");
        var selected = choice ?? RealtimeChoice;
        if (RetiredAsrHintMessage(selected, AsrScene.Realtime) is { } retired)
            return retired;
        if (IsAsrChoiceReady(selected, AsrScene.Realtime) && Models.IsVadReady)
            return L.T("识别引擎没能启动，请检查设置里的语音识别配置。");
        return LiveProfile(selected) != null && Models.IsVadReady
            ? L.T("请在设置里检查这个模型的实时转写地址和密钥。")
            : L.T("请先完成识别模型下载");
    }

    /// The microphone button (panel and subtitles): heard or not, now and for the next meetings.
    public void SetMic(bool on)
    {
        if (Settings.ListenMic == on) return;
        Settings.ListenMic = on;
        Settings.Save();
        if (micSwitch != null) micSwitch.On = on;
        Log.Debug($"listen: microphone {(on ? "on" : "off")}");
        StateChanged?.Invoke();
    }

    /// The room's microphone: the one chosen, else my real one (never the cable, which is the
    /// system default while interpreting is on).
    public string? ListenMicId() =>
        Settings.ListenMicId is { } chosen && DefaultDevices.Active(chosen) ? chosen : Routing.MyMicId();

    internal void StopListening(object expectedRun)
    {
        if (Meeting?.TryStop(expectedRun) != true) return;
        StateChanged?.Invoke();
        Sync.RequestAutoSync(4000);
    }

    public void SetPaused(bool paused)
    {
        if (Meeting is not { IsListening: true } meeting || meeting.IsPaused == paused) return;
        if (paused) Speak?.CancelRecording();
        meeting.SetPaused(paused);
    }

    public void TogglePaused() => SetPaused(!IsPaused);

    public void KeepGoing() => Meeting?.KeepGoing();

    /// The translation switch (panel, tray menu, settings): one place, so they all agree.
    public void SetTranslation(bool on)
    {
        if (Settings.TranslationOn == on) return;
        Settings.TranslationOn = on;
        Settings.Save();
        if (on) Meeting?.TranslationResumed();
        StateChanged?.Invoke();
    }

    public SpeakerDisplayMode SpeakerDisplayFor(Session? s) => SpeakerLabels.DisplayModeOf(s, Settings.SpeakerDisplay);

    internal void SetDefaultSpeakerDisplay(SpeakerDisplayMode mode)
    {
        Store.SetGroupExportDefaultSpeakerDisplay(mode);
        Settings.SpeakerDisplay = mode;
    }

    /// Who said a line of the live meeting ("发言人 2", a name, "名称（发言人 2）", or 发言人) and their number, if shown.
    public (string Who, int? Number) SpeakerOf(string? lineId)
    {
        if (lineId == null || LiveSessionId is not { } id || Store.Snapshot(id) is not { } s) return (L.T("发言人"), null);
        var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
        if (line == null) return (L.T("发言人"), null);
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        var mode = SpeakerDisplayFor(s);
        int? number = numbers.TryGetValue(lineId, out var n) ? n : null;
        var label = line.Speaker == "me" ? L.T("我") : number is { } speaker
            ? SpeakerLabels.Format(speaker, names.GetValueOrDefault(speaker), mode, num => L.F("发言人 {0}", num)) : L.T("发言人");
        return (label, number);
    }

    private (string Text, IReadOnlyList<TermFix> Fixes) FixLiveText(string text)
    {
        if (!Settings.GlossaryOn) return (text, []);
        var context = GlossaryFor(LiveSessionId);
        return Glossary.FixWithDetails(text, context.Template, context.Project);
    }

    /// The glossary's AI check: only for a line with words that sound close to a term, and only
    /// corrections into the glossary's spellings are taken.
    private async Task<List<LineFix>?> CheckLine(string id, string text)
    {
        if (!Settings.GlossaryAiCheck || !Settings.GlossaryOn || !Ai.Usable) return null;
        var context = GlossaryFor(id);
        var suspects = Glossary.Suspects(text, context.Template, context.Project);
        if (suspects.Count == 0) return null;
        var terms = Glossary.ActiveTerms(context.Template, context.Project);
        var reply = await Ai.Chat(GlossaryAiCheck.Prompt(text, suspects, terms), "Judge each word.", AiClient.Priority.Notes,
            json: true, maxTokens: null, timeout: TimeSpan.FromSeconds(20), temperature: 0);
        var fixes = GlossaryAiCheck.Corrections(reply, suspects);
        Log.Debug($"glossary: AI check on {suspects.Count} suspect(s), {(fixes == null ? "no change taken" : $"{fixes.Count} correction(s)")}");
        return fixes;
    }

    private Task<Recognized?> RefineLineAsync(string sessionId, float[] samples, CancellationToken ct)
    {
        if (Settings.UseRemoteAsr || !Settings.RefineWithRemoteAsr || !Settings.RemoteAsr.IsConfigured())
            return Task.FromResult<Recognized?>(null);
        var context = GlossaryFor(sessionId);
        Func<string, (string Text, IReadOnlyList<TermFix>? Fixes)>? fix = Settings.GlossaryOn
            ? text => Glossary.FixWithDetails(text, context.Template, context.Project)
            : null;
        return RemoteAsrRecognizer.TranscribeOnceAsync(Settings.RemoteAsr, samples, fix, ct: ct);
    }

    private Task OnFinalNotesAsync(string id)
    {
        // Generating a second draft is an independent preference; selecting a draft for export never generates it.
        if (Settings.CleanupWithNotes && Store.Snapshot(id) is { } s && !TranscriptExport.IsAvailable(s, MeetingDraft.Cleaned))
            Cleanup.Generate(id);
        return Task.CompletedTask;
    }

    internal static string DraftLabel(MeetingDraft draft) => draft switch
    {
        MeetingDraft.Notes => L.T("纪要"),
        MeetingDraft.Cleaned => L.T("整理稿"),
        MeetingDraft.Transcript => L.T("逐字稿"),
        _ => throw new ArgumentOutOfRangeException(nameof(draft)),
    };

    /// A short message at the corner of the screen.
    public void Say(string message) => Ui(() => Toast?.Invoke(message));

    /// A misheard word written right everywhere in one meeting, saved as one durable edit: each line holding
    /// it is corrected and marked, and its translation is shown as out of date rather than redone.
    /// Returns how many places changed.
    public int CorrectMeeting(string sessionId, string heard, string right)
    {
        var count = Store.CorrectMeeting(sessionId, heard, right);
        if (count > 0) Sync.RequestAutoSync(3000);
        return count;
    }

    /// Attaches a PNG screenshot to a meeting and optionally runs AI vision extraction in the background.
    public MeetingSnapshot? AttachSnapshot(string sessionId, double secondsIn, byte[] pngBytes)
    {
        var snap = Store.AddSnapshot(sessionId, secondsIn, pngBytes, ".png");
        if (snap == null) return null;
        Say(L.T("已保存会议截图"));
        if (Settings.SnapshotVisionOn && Ai.HasKey)
            _ = DescribeSnapshotAsync(sessionId, snap.Id, pngBytes);
        return snap;
    }

    public async Task<bool> DescribeSnapshotAsync(string sessionId, string snapshotId, byte[]? pngBytes = null)
    {
        if (!Ai.HasKey) return false;
        try
        {
            if (pngBytes == null)
            {
                var snap = Store.Snapshot(sessionId)?.Snapshots?.FirstOrDefault(x => x.Id == snapshotId);
                if (snap == null) return false;
                var path = Path.Combine(Store.SessionFolder(sessionId), "snapshots", snap.FileName);
                if (!File.Exists(path)) return false;
                pngBytes = await File.ReadAllBytesAsync(path);
            }
            var caption = await Ai.DescribeImageAsync(pngBytes, "image/png");
            if (string.IsNullOrWhiteSpace(caption)) return false;
            Store.SetSnapshotCaption(sessionId, snapshotId, caption);
            Ui(() => NotesChanged?.Invoke());
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"snapshot: vision failed ({ex.GetType().Name})");
            return false;
        }
    }

    /// Whether this speaker has a saved or live voiceprint centroid that can be enrolled in the global library.
    public bool CanEnrollVoice(string sessionId, int voice) => VoiceVectorOf(sessionId, voice) != null;

    /// Enrolls a speaker's voiceprint centroid into the cross-meeting global voice library.
    public bool EnrollVoice(string sessionId, int voice, string name)
    {
        var vec = VoiceVectorOf(sessionId, voice);
        if (vec == null || string.IsNullOrWhiteSpace(name)) return false;
        var stable = Meeting?.SessionId == sessionId
            ? Meeting.StableVoiceCentroids() : VoiceCentering.StableFrom(Store.Snapshot(sessionId));
        return Voices.Enroll(name, vec, VoiceCentering.Center(stable).GetValueOrDefault(voice.ToString())) != null;
    }

    public bool ConfirmVoiceGuess(string sessionId, int voice, string name)
    {
        var s = Store.Snapshot(sessionId);
        var key = voice.ToString();
        if (s == null || s.VoiceNames?.ContainsKey(key) == true || s.VoiceGuesses?.GetValueOrDefault(key)?.Name != name)
            return false;
        if (!EnrollVoice(sessionId, voice, name)) return false;
        RenameVoice(sessionId, voice, name);
        return true;
    }

    private float[]? VoiceVectorOf(string sessionId, int voice)
    {
        if (Meeting?.SessionId == sessionId && Meeting.VoiceCentroid(voice) is { Length: > 0 } live)
            return live;
        return Store.Snapshot(sessionId)?.VoiceVectors?.GetValueOrDefault(voice.ToString());
    }

    /// Names a voice in a meeting; every view of its notes redraws with the name.
    /// Renames a speaker in this meeting only. A name another voice already has never merges them:
    /// merging is its own, explicit action.
    public void RenameVoice(string sessionId, int voice, string name)
    {
        UiWatch.Time("rename voice", () =>
        {
            Store.SetVoiceName(sessionId, voice, name);
            NotesChanged?.Invoke();
        });
    }

    public bool MergeVoice(string sessionId, int from, int into)
    {
        if (Meeting is { } live && live.SessionId == sessionId)
        {
            if (from == into || Store.Snapshot(sessionId) is not { } session ||
                !session.Lines.Any(l => l.Speaker == "them" && l.Voice == from) ||
                !session.Lines.Any(l => l.Speaker == "them" && l.Voice == into)) return false;
            live.MergeVoices(sessionId, from, into);
        }
        else if (!Store.MergeArchivedVoices(sessionId, from, into)) return false;
        NotesChanged?.Invoke();
        return true;
    }

    public bool UndoVoiceMerge(string sessionId)
    {
        if (!Store.UndoVoiceMerge(sessionId)) return false;
        NotesChanged?.Invoke();
        return true;
    }

    /// Reassigns a single transcript line to another speaker ("me", an existing voice, or a new named speaker).
    public bool ReassignLineSpeaker(string sessionId, string lineId, string speaker, int? voice, string? newSpeakerName = null)
    {
        var changed = Store.ReassignLineSpeaker(sessionId, lineId, speaker, voice, newSpeakerName);
        if (changed)
        {
            LineChanged?.Invoke(lineId);
            NotesChanged?.Invoke();
        }
        return changed;
    }

    /// Updates a single transcript line's text (and optionally translation), notifies live views, and schedules cloud sync.
    public bool UpdateLineText(string sessionId, string lineId, string src, string? dst = null)
    {
        var changed = Store.UpdateLineText(sessionId, lineId, src, dst);
        if (changed)
        {
            LineChanged?.Invoke(lineId);
            Sync.RequestAutoSync(3000);
        }
        return changed;
    }

    /// Deletes a single transcript line, notifies live views, and schedules cloud sync.
    public bool DeleteLine(string sessionId, string lineId)
    {
        var removed = Store.DeleteLine(sessionId, lineId);
        if (removed)
        {
            LineChanged?.Invoke(lineId);
            Sync.RequestAutoSync(3000);
        }
        return removed;
    }

    internal bool TranslationSourceWasRemoved { get; set; }

    public void SaveSettings(string? editedProviderId = null)
    {
        TranslationSourceWasRemoved |= Settings.ResetMissingTranslationService();
        var id = Settings.SelectedTranslationProvider()?.Id;
        if (id != translationAiProviderId || (id != null && editedProviderId == id))
        {
            translationAiProviderId = id;
            translationAi.Refresh();
        }
        Settings.Save();
        if (micSwitch != null) micSwitch.On = Settings.ListenMic;
        // Checking the system mic asks Windows about every audio device (half a second or more): only
        // when 同声传译 or its routing changed, not for every switch flipped in settings (issue #1).
        ApplySpeakKey(route: routedFor != (Settings.SpeakEnabled, Settings.SpeakRouteMic));
        UpdateScreenAwake();
        StateChanged?.Invoke();
    }

    private void UpdateScreenAwake() => Ui(() => Native.SetKeepScreenOn(!shuttingDown && IsListening && Settings.KeepScreenOn));

    public void SetInterfaceScale(double value)
    {
        ReadingScale.Interface.Factor = AppSettings.ClampUiScale(value);
        Settings.UiScale = ReadingScale.Interface.Factor;
        Settings.Save();
    }

    public void SetReadingScale(double value)
    {
        Settings.LivePanelReadingScale ??= ReadingScale.Instance.Factor;
        ReadingScale.Records.Factor = value;
        Settings.ReadingScale = ReadingScale.Records.Factor;
        Settings.Save();
    }

    public void SetTheme(AppTheme mode)
    {
        Settings.Theme = mode;
        App.RefreshDesktopTheme();
        Settings.Save();
    }

    internal double SubtitleSize => ClampSubtitleSize(Settings.SubtitleFontSize);
    internal event Action? SubtitleSizeChanged;

    internal void SetSubtitleSize(double value)
    {
        value = ClampSubtitleSize(value);
        if (Settings.SubtitleFontSize == value) return;
        Settings.SubtitleFontSize = value;
        Settings.Save();
        SubtitleSizeChanged?.Invoke();
    }

    private static double ClampSubtitleSize(double value) => Math.Clamp(double.IsFinite(value) ? value : 26, 16, 72);

    public void SetLivePanelReadingScale(double value)
    {
        ReadingScale.Instance.Factor = value;
        Settings.LivePanelReadingScale = ReadingScale.Instance.Factor;
        Settings.Save();
    }

    private (bool On, bool Route)? routedFor;

    /// 同声传译 on or off: the push-to-talk key is watched, and the system mic switched, only while it is on.
    public void ApplySpeakKey(bool route = true)
    {
        if (route)
        {
            routedFor = (Settings.SpeakEnabled, Settings.SpeakRouteMic);
            try { Routing.Apply(); }
            catch (Exception e) { Log.Debug($"routing: {e.Message}"); }
        }
        var key = Settings.SpeakKey == SpeakKey.RightAlt ? Native.VK_RMENU : Native.VK_RCONTROL;
        if (!Settings.SpeakEnabled)
        {
            keyWatch?.Dispose();
            keyWatch = null;
            return;
        }
        if (keyWatch == null)
        {
            keyWatch = new Native.KeyWatch(key);
            keyWatch.Down += BeginHoldSpeak;
            keyWatch.Up += EndHoldSpeak;
        }
        keyWatch.Key = key;
    }

    private volatile bool speakKeyDown;

    public void BeginHoldSpeak()
    {
        speakKeyDown = true;
        Ui(() => _ = PressSpeak());
    }

    public void EndHoldSpeak()
    {
        speakKeyDown = false;
        Ui(() => Speak?.Release());
    }

    private async Task PressSpeak()
    {
        if (!(IsListening ? await EnsureEngines() : await EnsureRealtimeEngines())) { Toast?.Invoke(L.T("请先完成识别模型下载")); return; }
        lock (transcribeGate)
        {
            if (separateTranscriber || applyingWindowsAsr || loading != null || !IsListening && loadedRealtimeChoice != RealtimeChoice)
            {
                Toast?.Invoke(L.T("请等本机转录完成后再开始会议或同声传译。"));
                return;
            }
            if (!speakKeyDown || IsPaused) return;
            Speak?.Press();
        }
    }

    /// One-click VB-CABLE (settings and setup share it). Returns what to tell the user, null when it just worked.
    public async Task<string?> InstallCable(IProgress<string>? progress = null)
    {
        var (result, error) = await VirtualCable.Install(progress);
        if (result == VirtualCable.InstallResult.Installed) ApplySpeakKey();
        StateChanged?.Invoke();
        return result switch
        {
            VirtualCable.InstallResult.Installed => null,
            VirtualCable.InstallResult.NeedsRestart => L.T("安装程序已经运行完。如果这里还显示没装上，重启电脑后就能用了。"),
            VirtualCable.InstallResult.Cancelled => L.T("安装已取消。"),
            _ => L.T("安装没成功：") + error + L.T("。也可以去 vb-audio.com/Cable 手动下载安装。"),
        };
    }

    public void Shutdown()
    {
        lock (transcribeGate)
        {
            if (shuttingDown) return;
            shuttingDown = true;
            cancelMeetingStart?.Cancel();
        }
        if (ui.CheckAccess()) Native.SetKeepScreenOn(false);
        else if (!ui.HasShutdownStarted) ui.Invoke(() => Native.SetKeepScreenOn(false));
        Sync.Dispose();
        keyWatch?.Dispose();
        try { Routing.Restore(); }
        catch (Exception e) { Log.Debug($"routing: restore failed {e.Message}"); }
        Speak?.CancelRecording();
        archiveEchoShutdown.Cancel();
        // Stop serializes with automatic stop. The store tracks audio saves even after engine reload.
        Meeting?.Stop();
        using (var saveDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try { Store.WaitRecordingSavesAsync(saveDeadline.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (saveDeadline.IsCancellationRequested)
            {
                Log.Debug("app: stopped waiting for recording saves after 15 s");
            }
        }
        Store.DiscardRedoTracks();
        lock (transcribeGate)
        {
            // Busy workers still own these engines; process exit or the idle timer will release them.
            if (!AsrBusy) UnloadEngines();
        }
        Store.Flush();
    }
}
