using System.Text.Json;

namespace HuiYi;

public enum DesktopThemeMode { System, Light, Dark }
public enum DisplayMode { Notes, Subtitles }
public enum TrayClickAction { RealtimePanel, QuickStart, MeetingRecords }
/// App appearance across normal windows and dialogs; live overlays stay dark.
public enum AppTheme { System, Light, Dark }
/// The hold-to-talk key. `RightCommand` is the Mac's (where `RightCtrl`, the default, means 右 Option).
public enum SpeakKey { RightCtrl, RightAlt, RightCommand }
/// How named speakers appear in transcripts, notes and exports.
public enum SpeakerDisplayMode { Name, NameWithNumber, NumberOnly }

/// Every setting, saved as %APPDATA%\HuiYi\settings.json. Never holds an API key.
public sealed class AppSettings
{
    /// The AI services set up (notes, sentence translation, speaker names), and the one in use.
    public List<AiProvider> Providers { get; set; } = [];
    public string? ActiveProviderId { get; set; }

    public AiProvider? ActiveProvider() =>
        Providers.FirstOrDefault(p => p.Id == ActiveProviderId) ?? Providers.FirstOrDefault();

    public AiProvider? SelectedTranslationProvider() => MachineTranslators.AiSourceServiceId(MachineTranslator) is { } id
        ? Providers.FirstOrDefault(p => p.Id == id) : null;

    public bool ResetMissingTranslationService()
    {
        if (MachineTranslators.AiSourceServiceId(MachineTranslator) == null || SelectedTranslationProvider() != null) return false;
        MachineTranslator = MachineTranslators.Auto;
        return true;
    }

    /// "auto" follows the system languages; otherwise a target code ("zh-CN", "en"…).
    public string Target { get; set; } = "auto";
    public DisplayMode Display { get; set; } = DisplayMode.Notes;
    /// Interface only; subtitle and notes languages keep their own settings.
    public string UiLanguage { get; set; } = "auto";
    /// App theme for normal windows & dialogs (System follows OS Light/Dark).
    public AppTheme Theme { get; set; } = AppTheme.System;
    /// Overall desktop interface scale (0.80–2.00, 5% steps) for records, settings, and secondary windows.
    public double UiScale { get; set; } = 1.0;
    public static double ClampUiScale(double value) =>
        Math.Clamp(double.IsNaN(value) || double.IsInfinity(value) ? 1.0 : Math.Round(value * 20) / 20.0, 0.8, 2.0);
    [System.Text.Json.Serialization.JsonIgnore]
    public DesktopThemeMode DesktopTheme
    {
        get => (DesktopThemeMode)Theme;
        set => Theme = (AppTheme)value;
    }
    /// Listen to the microphone too, beside what the PC plays: my own words, or a room round one
    /// mic. On by default, as a meeting app records both ends.
    public bool ListenMic { get; set; } = true;
    /// The last successful new Windows meeting’s Todo Center choice.
    public bool IncludeNewMeetingsInTodoCenter { get; set; }
    public sealed record NewMeetingChoices(string? Project, string AsrChoice, bool IncludeInTodoCenter);
    public NewMeetingChoices? LastNewMeeting { get; set; }

    /// Call only after a new meeting has started; cancel, failure and resume keep the prior snapshot.
    public bool TryRememberNewMeeting(NewMeetingChoices choices)
    {
        lock (SettingsGate)
        {
            if (LastNewMeeting == choices && IncludeNewMeetingsInTodoCenter == choices.IncludeInTodoCenter) return true;
            var previous = (LastNewMeeting, IncludeNewMeetingsInTodoCenter);
            (LastNewMeeting, IncludeNewMeetingsInTodoCenter) = (choices, choices.IncludeInTodoCenter);
            if (TrySaveCore()) return true;
            (LastNewMeeting, IncludeNewMeetingsInTodoCenter) = previous;
            return false;
        }
    }
    /// The last successful 导入音视频 加入待办中心 choice, kept apart from the live meeting's. Off until
    /// the first import that turns it on.
    public bool ImportIncludeInTodoCenter { get; set; }
    /// The last successful 导入音视频 保留本地音频副本 choice; on until the user turns it off (the
    /// import window shipped with it checked).
    public bool ImportKeepAudio { get; set; } = true;

    /// What one import will do after saving the meeting; nothing is remembered by a cancelled or failed one.
    public readonly record struct ImportChoices(bool IncludeInTodoCenter, bool KeepAudio)
    {
        public static ImportChoices Default => new(false, true);
    }

    /// Remembers the import window's two choices only once its meeting is saved. A failed write puts both
    /// back, so what the window shows is what the next start reads.
    public bool TryRememberImportChoices(ImportChoices choices)
    {
        lock (SettingsGate)
        {
            var previous = new ImportChoices(ImportIncludeInTodoCenter, ImportKeepAudio);
            ImportIncludeInTodoCenter = choices.IncludeInTodoCenter;
            ImportKeepAudio = choices.KeepAudio;
            if (TrySaveCore()) return true;
            (ImportIncludeInTodoCenter, ImportKeepAudio) = (previous.IncludeInTodoCenter, previous.KeepAudio);
            return false;
        }
    }

    /// The microphone listened to (an endpoint id); null: my real one, never the virtual cable.
    public string? ListenMicId { get; set; }
    /// Keep the live panel and subtitles out of screenshots, recordings and screen shares (with a
    /// badge). Off by default: people screenshot the panel. (Replaces NotesCapturable, whose saved
    /// "false" would otherwise keep hiding it.)
    public bool HideFromCaptures { get; set; }
    /// Translate the subtitles. Off by default: many meetings only need the words and the notes,
    /// and with it off nothing is sent to a translator.
    public bool TranslationOn { get; set; }
    /// The source for live drafts: "auto", a free engine id, legacy "ai", or "ai:<serviceId>".
    public string MachineTranslator { get; set; } = MachineTranslators.Auto;
    /// Tell the other side's voices apart (发言人 1、发言人 2…). On by default.
    public bool SpeakerVoices { get; set; } = true;
    public string VoiceMatchMode { get; set; } = "centered";
    /// After a meeting, check who said what again over its whole recording (kept until then). On by default.
    public bool RedoSpeakers { get; set; } = true;
    /// Default way named speakers appear across transcripts, notes and exports.
    public SpeakerDisplayMode SpeakerDisplay { get; set; } = SpeakerDisplayMode.Name;
    /// Custom trigger keywords that prompt earlier AI speaker-name extraction; null uses SpeakerNameGuess.DefaultKeywords.
    public List<string>? SpeakerNameKeywords { get; set; }
    /// Notes updated every ~45 s while the meeting runs; off, written once when it ends (issue #3: tokens).
    public bool LiveNotes { get; set; } = true;
    /// 生成纪要时一并生成整理稿: off by default, as it costs about as much again as the transcript is long.
    public bool CleanupWithNotes { get; set; }
    /// Correct recognized text against the glossary (its misheard spellings and sound-alikes). On by default.
    public bool GlossaryOn { get; set; } = true;
    /// When a line has words that sound close to a glossary term, ask the AI whether they were
    /// misheard. Off by default: it uses the user's AI quota.
    public bool GlossaryAiCheck { get; set; }
    public double SubtitleFontSize { get; set; } = 26;
    /// Whole-window opacity (0.35–1.0) for the Windows live panel & floating subtitles and Android floating subtitle bar.
    public double OverlayOpacity { get; set; } = 1.0;
    public static double ClampOpacity(double value) =>
        Math.Clamp(double.IsNaN(value) || double.IsInfinity(value) ? 1.0 : value, 0.35, 1.0);
    /// How large the reading text is in the records window (transcript lines and notes): 1.0 is the
    /// original size, 0.8–2.0. The live panel and floating subtitles keep their own independent sizes.
    public double ReadingScale { get; set; } = 1.0;
    /// Preferred Windows records sidebar width, in logical DIPs before interface zoom.
    public double RecordsSidebarWidth { get; set; } = 290;
    public const double MinimumReadingScale = 0.8, MaximumReadingScale = 2.0;
    public static double ClampReadingScale(double value) =>
        Math.Clamp(double.IsNaN(value) || double.IsInfinity(value) ? 1.0 : value, 0.8, 2.0);
    /// Independent reading text scale for the live panel (null falls back to ReadingScale for upgrades).
    public double? LivePanelReadingScale { get; set; }
    public double EffectiveLivePanelReadingScale() => ClampReadingScale(LivePanelReadingScale ?? ReadingScale);
    /// The notes template new meetings use (built-in id or one of the user's).
    public string DefaultTemplateId { get; set; } = NoteTemplates.DefaultId;
    /// "auto": the notes follow the subtitles' target language.
    public string NotesLanguage { get; set; } = "auto";

    public bool SpeakEnabled { get; set; }
    public SpeakKey SpeakKey { get; set; } = SpeakKey.RightCtrl;
    /// What I speak into the room: "auto" is the language the other side last spoke.
    public string SpeakTarget { get; set; } = "auto";
    /// Playback speed level for simultaneous interpretation / face-to-face TTS (1 = slowest .. 5 = fastest, default 3 = 1.0x).
    public int SpeakSpeed { get; set; } = 3;
    public static int ClampSpeakSpeed(int level) => level <= 0 ? 3 : Math.Clamp(level, 1, 5);
    public static double SpeakSpeedRate(int level) => ClampSpeakSpeed(level) switch
    {
        1 => 0.75,
        2 => 0.88,
        3 => 1.0,
        4 => 1.15,
        _ => 1.30,
    };
    /// The Windows voice for speak-back, per language code; empty picks the first that fits.
    public Dictionary<string, string> Voices { get; set; } = new();
    /// Also play what is spoken into the room on my own speakers.
    public bool SpeakMonitor { get; set; }
    /// While interpreting is on, make "CABLE Output" the system's default microphone, so meeting apps on
    /// "default" hear the interpreted voice with no setup; switched back when it goes off or the app quits.
    public bool SpeakRouteMic { get; set; } = true;
    /// The microphone I speak into (an endpoint id); null: the system default from before the switch.
    public string? SpeakMicId { get; set; }
    /// The default microphone the switch replaced, kept on disk so a crash still gets it back next start.
    public string? SpeakSavedMicId { get; set; }
    private VoiceCloneSettings voiceClone = new();
    /// Cloud voice cloning ("我的声音") preferences for simultaneous interpretation; API keys live only in AIKey.
    public VoiceCloneSettings VoiceClone
    {
        get => voiceClone;
        set => voiceClone = value ?? new();
    }

    public bool FollowMeetingApps { get; set; } = true;
    public MeetingEndWatch.Silence SilenceEnd { get; set; } = MeetingEndWatch.Silence.Prompt;
    public int SilenceMinutes { get; set; } = 10;

    public bool LaunchAtLogin { get; set; }
    /// Prefer China mirror (hf-mirror) when downloading on-device speech models; falls back to official hosts on failure.
    public bool ChinaMirror { get; set; } = true;
    /// Local baseline used for Windows fallback and echo recognition, and the Android model.
    public string AsrModel { get; set; } = "sensevoice";
    public const string FollowLiveAsr = "follow";
    /// Legacy Windows setting used only when migrating a missing transcription choice.
    public string AsrTranscribeModel { get; set; } = FollowLiveAsr;

    public Speech.AsrModel? ExplicitTranscribeModel() => Speech.AsrModels.All.FirstOrDefault(m =>
        m.Id.Equals(AsrTranscribeModel?.Trim(), StringComparison.OrdinalIgnoreCase))?.Model;
    public Speech.AsrModel LocalTranscribeModel() => AsrChoiceLocalModel(TranscribeAsrChoice()) ?? Speech.AsrModels.Parse(AsrModel);
    public Speech.AsrModel LocalRedoModel(Speech.AsrModel? currentLocal) =>
        AsrChoiceLocalModel(TranscribeAsrChoice()) ?? currentLocal ?? Speech.AsrModels.Parse(AsrModel);
    public string? AsrRealtimeChoice { get; set; }
    public string? AsrTranscribeChoice { get; set; }
    /// Legacy Windows migration; non-Windows clients still use this setting directly.
    public bool SonioxContinuousStream { get; set; }
    public Dictionary<string, Speech.RealtimeAsrProfile>? RealtimeAsrProfiles { get; set; }
    public Dictionary<string, Speech.RealtimeAsrMode>? RealtimeAsrModes { get; set; }

    private Speech.RealtimeAsrProfile DefaultRealtimeAsrProfile(string choice)
    {
        if (AsrChoiceRemoteBackend(choice) != Speech.AsrBackends.Soniox)
            return new(Speech.RealtimeAsrProtocol.FileOrLocal);
        var address = Speech.SonioxRecognizer.Endpoint.AbsoluteUri;
        var binding = WindowsAsrCredentials?.GetValueOrDefault(Speech.AsrBackends.Soniox)
            ?? new(Speech.SonioxRecognizer.KeyId, address);
        var model = SonioxAsrModel?.Trim();
        // Older Windows settings occasionally held a file-only model in this built-in slot.
        // Apply its existing migration rule here; explicit protocol profiles keep their exact ID.
        if (string.IsNullOrEmpty(model) || model.StartsWith("stt-async-", StringComparison.Ordinal))
            model = Speech.SonioxRecognizer.DefaultModel;
        return new(Speech.RealtimeAsrProtocol.Soniox, address, model, SonioxAsrLanguage, binding)
            { LegacySonioxCredential = binding };
    }

    public Speech.RealtimeAsrProfile GetRealtimeAsrProfile(string choice)
    {
        choice = ResolveAsrChoice(choice);
        var baseline = DefaultRealtimeAsrProfile(choice);
        var profile = RealtimeAsrProfiles?.GetValueOrDefault(choice) ?? baseline;
        return profile with { Mode = GetRealtimeAsrMode(choice, profile), LegacySonioxCredential = baseline.LegacySonioxCredential };
    }

    /// Looks up the proposed identity rather than inheriting the previous model or address's mode.
    public Speech.RealtimeAsrMode GetRealtimeAsrMode(string choice, Speech.RealtimeAsrProfile profile)
    {
        choice = ResolveAsrChoice(choice);
        if (RealtimeAsrModes?.TryGetValue(profile.ModeKey(choice), out var saved) == true)
            return saved;
        return profile.Protocol == Speech.RealtimeAsrProtocol.OpenAiRealtime ||
            RealtimeAsrModes == null && SonioxContinuousStream && profile.Protocol == Speech.RealtimeAsrProtocol.Soniox &&
            profile.ModeKey(choice) == DefaultRealtimeAsrProfile(choice).ModeKey(choice)
            ? Speech.RealtimeAsrMode.ContinuousLocal : Speech.RealtimeAsrMode.LocalSegmentation;
    }

    /// Changes the edit copy only. Save it through TrySave before publishing it to a running app.
    public bool SetRealtimeAsrProfile(string choice, Speech.RealtimeAsrProfile profile)
    {
        if (AsrChoiceLocalModel(choice) == null && AsrChoiceRemoteBackend(choice) == null) return false;
        choice = ResolveAsrChoice(choice);
        var backend = AsrChoiceRemoteBackend(choice);
        var baseline = DefaultRealtimeAsrProfile(choice);
        profile = profile with { LegacySonioxCredential = baseline.LegacySonioxCredential };
        if (!profile.CanSave() || profile.Protocol != Speech.RealtimeAsrProtocol.FileOrLocal &&
            backend != Speech.AsrBackends.Soniox && AsrChoiceOpenAiPreset(choice) == null ||
            backend == Speech.AsrBackends.Soniox && profile.Protocol != Speech.RealtimeAsrProtocol.Soniox) return false;
        // Copy-on-write: an ASR settings draft must not mutate the running settings before saving.
        RealtimeAsrProfiles = RealtimeAsrProfiles == null ? new() : new(RealtimeAsrProfiles);
        RealtimeAsrModes = RealtimeAsrModes == null ? LegacyRealtimeAsrModes() : new(RealtimeAsrModes);
        RealtimeAsrModes[profile.ModeKey(choice)] = profile.Mode;
        if (profile.Protocol == Speech.RealtimeAsrProtocol.FileOrLocal ||
            backend == Speech.AsrBackends.Soniox && (profile with { Mode = baseline.Mode }) == baseline)
            RealtimeAsrProfiles.Remove(choice);
        else RealtimeAsrProfiles[choice] = profile with { Address = profile.Destination!, Model = profile.Model.Trim() };
        return true;
    }

    /// Clears one option's live overrides and modes on the edit copy. Remove the returned AIKey
    /// only after saving that copy. File and shared bindings remain owned by their configurations.
    public string? RemoveRealtimeAsrProfile(string choice)
    {
        if (AsrChoiceLocalModel(choice) == null && AsrChoiceRemoteBackend(choice) == null) return null;
        choice = ResolveAsrChoice(choice);
        Speech.RealtimeAsrProfile? removed = null;
        if (RealtimeAsrProfiles?.ContainsKey(choice) == true)
        {
            RealtimeAsrProfiles = new(RealtimeAsrProfiles);
            RealtimeAsrProfiles.Remove(choice, out removed);
        }
        var modes = RealtimeAsrModes == null ? LegacyRealtimeAsrModes() : new(RealtimeAsrModes);
        foreach (var key in modes.Keys.Where(key => key.StartsWith(choice + "\n", StringComparison.Ordinal)).ToArray())
            modes.Remove(key);
        RealtimeAsrModes = modes;
        if (removed?.DedicatedKeyId is not { } keyId ||
            RealtimeAsrProfiles?.Values.Any(p => p.Credential?.KeyId == keyId) == true ||
            WindowsAsrCredentials?.Values.Any(binding => binding.KeyId == keyId) == true ||
            WindowsOpenAiSlots?.Values.Any(slot => slot.Credential?.KeyId == keyId) == true) return null;
        return keyId;
    }

    private Dictionary<string, Speech.RealtimeAsrMode> LegacyRealtimeAsrModes()
    {
        var modes = new Dictionary<string, Speech.RealtimeAsrMode>();
        if (SonioxContinuousStream)
        {
            var choice = RemoteAsrChoice(Speech.AsrBackends.Soniox);
            modes[DefaultRealtimeAsrProfile(choice).ModeKey(choice)] = Speech.RealtimeAsrMode.ContinuousLocal;
        }
        return modes;
    }

    public static string LocalAsrChoice(Speech.AsrModel model) => "local:" + Speech.AsrModels.IdOf(model);
    public static string RemoteAsrChoice(string backend, string? preset = null) => "remote:" + backend + (preset == null ? "" : ":" + preset);
    public static Speech.AsrModel? AsrChoiceLocalModel(string? choice) => Speech.AsrModels.All
        .FirstOrDefault(m => choice == "local:" + m.Id)?.Model;
    public static string? AsrChoiceOpenAiPreset(string? choice) => Speech.RemoteAsrPresets.All
        .FirstOrDefault(p => p.Id != Speech.RemoteAsrPresets.DeepSeek && choice == RemoteAsrChoice(Speech.AsrBackends.OpenAi, p.Id))?.Id;
    public static string? AsrChoiceRemoteBackend(string? choice) => AsrChoiceOpenAiPreset(choice) != null ? Speech.AsrBackends.OpenAi
        : choice?.StartsWith("remote:", StringComparison.Ordinal) == true && Speech.AsrBackends.Normalize(choice[7..]) != Speech.AsrBackends.Local ? choice[7..] : null;

    public string ResolveAsrChoice(string choice)
    {
        if (choice == RemoteAsrChoice(Speech.AsrBackends.OpenAi)) return RemoteAsrChoice(Speech.AsrBackends.OpenAi, SelectedOpenAiPreset());
        return AsrChoiceLocalModel(choice) != null || AsrChoiceRemoteBackend(choice) != null ? choice : LocalAsrChoice(Speech.AsrModels.Parse(AsrModel));
    }

    public string RealtimeAsrChoice()
    {
        var backend = Speech.AsrBackends.Normalize(AsrBackend);
        return ResolveAsrChoice(AsrRealtimeChoice ?? (backend == Speech.AsrBackends.Local
            ? LocalAsrChoice(Speech.AsrModels.Parse(AsrModel)) : RemoteAsrChoice(backend)));
    }
    public string TranscribeAsrChoice() => ResolveAsrChoice(AsrTranscribeChoice ?? (ExplicitTranscribeModel() is { } local
        ? LocalAsrChoice(local) : RealtimeAsrChoice()));

    public void SyncLegacyWindowsAsr()
    {
        var choice = RealtimeAsrChoice();
        AsrBackend = AsrChoiceRemoteBackend(choice) ?? Speech.AsrBackends.Local;
        if (AsrChoiceLocalModel(choice) is { } model) AsrModel = Speech.AsrModels.IdOf(model);
    }

    private bool MigrateWindowsAsr(JsonElement source)
    {
        var changed = false;
        // Upstream 0.8.9 used flags for live ASR, while personal releases had a separate backend.
        // Restore only upstream live routing: a previously unconfigured file import stays local.
        var upstreamLive = !source.TryGetProperty("asrBackend", out _) && !source.TryGetProperty("asrRealtimeChoice", out _)
            && (UseSonioxAsr || UseRemoteAsr);
        string? migratedRemoteBackend = null;
        if (!source.TryGetProperty("asrRealtimeChoice", out _))
        {
            if (upstreamLive && UseSonioxAsr) AsrRealtimeChoice = RemoteAsrChoice(Speech.AsrBackends.Soniox);
            else if (upstreamLive && Speech.RemoteAsrProtocols.Normalize(RemoteAsr.Protocol) == Speech.RemoteAsrProtocols.DeepSeek
                && Speech.RemoteAsrRecognizer.ResolveEndpoint(RemoteAsr.BaseUrl, RemoteAsr.Protocol) == Speech.DeepSeekSpeechRecognizer.Endpoint.AbsoluteUri)
            {
                migratedRemoteBackend = Speech.AsrBackends.DeepSeek;
                AsrRealtimeChoice = RemoteAsrChoice(migratedRemoteBackend);
                DeepSeekAsrLanguage = RemoteAsr.Language;
                WindowsAsrCredentials ??= new();
                WindowsAsrCredentials.TryAdd(Speech.AsrBackends.DeepSeek, new(Speech.RemoteAsrSettings.KeyId, Speech.DeepSeekSpeechRecognizer.Endpoint.AbsoluteUri));
            }
            else if (upstreamLive && Speech.RemoteAsrProtocols.Normalize(RemoteAsr.Protocol) != Speech.RemoteAsrProtocols.DeepSeek
                && Speech.OpenAiSpeechRecognizer.ResolveEndpoint(RemoteAsr.BaseUrl, RemoteAsr.Protocol) is { } endpoint)
            {
                var preset = Speech.RemoteAsrProtocols.Normalize(RemoteAsr.Protocol) == Speech.RemoteAsrProtocols.Bailian
                    ? Speech.RemoteAsrPresets.Bailian : OpenAiPresetForAddress(RemoteAsr.BaseUrl).Id;
                WindowsOpenAiSlots ??= new();
                WindowsOpenAiSlots.TryAdd(preset, new(RemoteAsr.BaseUrl,
                    string.IsNullOrWhiteSpace(RemoteAsr.Model) ? Speech.RemoteAsrPresets.Find(preset).DefaultModel : RemoteAsr.Model,
                    RemoteAsr.Language, new(Speech.RemoteAsrSettings.KeyId, endpoint)));
                WindowsOpenAiPreset = preset;
                migratedRemoteBackend = Speech.AsrBackends.OpenAi;
                AsrRealtimeChoice = RemoteAsrChoice(migratedRemoteBackend, preset);
            }
            else AsrRealtimeChoice = RealtimeAsrChoice();
            changed = true;
        }
        if (!source.TryGetProperty("asrTranscribeChoice", out _))
        {
            AsrTranscribeChoice = upstreamLive
                ? LocalAsrChoice(ExplicitTranscribeModel() ?? Speech.AsrModels.Parse(AsrModel))
                : TranscribeAsrChoice();
            changed = true;
        }
        if (AsrRealtimeChoice == RemoteAsrChoice(Speech.AsrBackends.OpenAi)) { AsrRealtimeChoice = ResolveAsrChoice(AsrRealtimeChoice); changed = true; }
        if (AsrTranscribeChoice == RemoteAsrChoice(Speech.AsrBackends.OpenAi)) { AsrTranscribeChoice = ResolveAsrChoice(AsrTranscribeChoice); changed = true; }
        changed |= BindLegacyDashScope();
        if (migratedRemoteBackend != null && !source.TryGetProperty("windowsAsrFallback", out _))
            WindowsAsrFallback = RemoteAsr.FallbackToLocal;
        // The upstream HTTP settings applied only to its selected backend, not to Soniox or other providers.
        var migrateRemoteTimeout = migratedRemoteBackend != null && !source.TryGetProperty("windowsAsrTimeoutSeconds", out _)
            && WindowsAsrTimeouts?.ContainsKey(migratedRemoteBackend) != true;
        if (WindowsAsrTimeouts == null)
        {
            WindowsAsrTimeouts = Speech.AsrBackends.Remote.ToDictionary(id => id, _ => WindowsAsrTimeoutSeconds);
            changed = true;
        }
        if (migrateRemoteTimeout) WindowsAsrTimeouts[migratedRemoteBackend!] = RemoteAsr.EffectiveTimeoutSeconds();
        if (WindowsOpenAiSlots == null)
        {
            var preset = SelectedOpenAiPreset();
            WindowsOpenAiPreset = preset;
            WindowsOpenAiSlots = new();
            if (!string.IsNullOrWhiteSpace(OpenAiAsrBaseUrl) || !string.IsNullOrWhiteSpace(OpenAiAsrModel)
                || (!string.IsNullOrWhiteSpace(OpenAiAsrLanguage) && !OpenAiAsrLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase)))
            {
                var credential = WindowsAsrCredentials?.GetValueOrDefault(Speech.AsrBackends.OpenAi);
                if (credential == null && Speech.OpenAiSpeechRecognizer.ResolveEndpoint(OpenAiAsrBaseUrl,
                    Speech.RemoteAsrPresets.Find(preset).Protocol) is { } destination)
                    credential = new(Speech.OpenAiSpeechRecognizer.KeyId, destination);
                WindowsOpenAiSlots[preset] = new(OpenAiAsrBaseUrl, OpenAiAsrModel, OpenAiAsrLanguage, credential);
            }
            changed = true;
        }
        return changed;
    }

    /// Spoken language hint for multilingual Whisper models ("auto" or ISO code like "ru", "de", "fr").
    public string AsrLanguage { get; set; } = "auto";
    /// Speech recognition stays on this device until a Windows user explicitly chooses a cloud backend.
    public string AsrBackend { get; set; } = Speech.AsrBackends.Local;
    public Dictionary<string, AsrCredentialBinding>? WindowsAsrCredentials { get; set; }
    public sealed record AsrCredentialBinding(string KeyId, string Destination);
    public bool WindowsAsrFallback { get; set; } = true;
    /// Zero preserves each legacy adapter's default timeout.
    public int WindowsAsrTimeoutSeconds { get; set; }
    public Dictionary<string, int>? WindowsAsrTimeouts { get; set; }
    public int AsrTimeout(string backend)
    {
        var seconds = WindowsAsrTimeouts?.GetValueOrDefault(backend, WindowsAsrTimeoutSeconds) ?? WindowsAsrTimeoutSeconds;
        // Keep the shorter budgets supported by the upstream HTTP settings.
        return seconds == 0 ? 0 : Math.Clamp(seconds, Speech.RemoteAsrSettings.MinimumTimeoutSeconds, Speech.CloudSpeechRecognizer.MaximumTimeoutSeconds);
    }
    public string? WindowsOpenAiPreset { get; set; }
    public Dictionary<string, OpenAiAsrSlot>? WindowsOpenAiSlots { get; set; }
    public sealed record OpenAiAsrSlot(string Address, string Model, string Language, AsrCredentialBinding? Credential = null);

    public static Speech.RemoteAsrPreset OpenAiPresetForAddress(string? address)
    {
        if (Speech.OpenAiSpeechRecognizer.TryBaseUrl(address, out var url))
            foreach (var preset in Speech.RemoteAsrPresets.All)
                if (preset.Id is not (Speech.RemoteAsrPresets.DeepSeek or Speech.RemoteAsrPresets.Custom) && preset.DefaultBaseUrl == url)
                    return preset;
        return Speech.RemoteAsrPresets.Find(Speech.RemoteAsrPresets.Custom);
    }

    public string SelectedOpenAiPreset() => WindowsOpenAiPreset ?? OpenAiPresetForAddress(OpenAiAsrBaseUrl).Id;
    public string DeepSeekAsrLanguage { get; set; } = "auto";
    public string SonioxAsrModel { get; set; } = Speech.SonioxRecognizer.DefaultModel;
    public string SonioxAsrLanguage { get; set; } = "auto";
    public string OpenAiAsrBaseUrl { get; set; } = "";
    public string OpenAiAsrModel { get; set; } = "";
    public string OpenAiAsrLanguage { get; set; } = "auto";
    public string ElevenLabsAsrModel { get; set; } = Speech.ElevenLabsRecognizer.DefaultModel;
    public string ElevenLabsAsrLanguage { get; set; } = "auto";
    public string DeepgramAsrModel { get; set; } = Speech.DeepgramSpeechRecognizer.DefaultModel;
    public string DeepgramAsrLanguage { get; set; } = "auto";
    public string MistralAsrModel { get; set; } = Speech.MistralSpeechRecognizer.DefaultModel;
    public string MistralAsrLanguage { get; set; } = "auto";
    public string VolcAsrLanguage { get; set; } = "auto";
    public string DashScopeAsrWorkspace { get; set; } = "";
    public string DashScopeAsrRegion { get; set; } = Speech.DashScopeSpeechRecognizer.Beijing;
    public string DashScopeAsrLanguage { get; set; } = "auto";
    /// The self-hosted Qwen3-ASR + aligner service: its address may be the root, its `/v1`, or the
    /// whole endpoint. Empty until the user configures it; no address ships with the app.
    public string QwenAlignerAsrBaseUrl { get; set; } = "";
    public string QwenAlignerAsrModel { get; set; } = Speech.QwenAlignerRecognizer.DefaultModel;
    public string QwenAlignerAsrLanguage { get; set; } = "auto";

    // Legacy versions stored each provider's parameters directly, even when no key had been saved yet.
    public bool HasWindowsAsrParameters(string backend, string? presetId = null)
    {
        static bool SetLanguage(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Equals("auto", StringComparison.OrdinalIgnoreCase);
        static bool ChangedModel(string? value, string defaultModel) => !string.IsNullOrWhiteSpace(value) && value != defaultModel;
        if (backend != Speech.AsrBackends.OpenAi && AsrTimeout(backend) != WindowsAsrTimeoutSeconds) return true;
        return backend switch
        {
            Speech.AsrBackends.DeepSeek => SetLanguage(DeepSeekAsrLanguage),
            Speech.AsrBackends.Soniox => SetLanguage(SonioxAsrLanguage) || ChangedModel(SonioxAsrModel, Speech.SonioxRecognizer.DefaultModel),
            Speech.AsrBackends.ElevenLabs => SetLanguage(ElevenLabsAsrLanguage) || ChangedModel(ElevenLabsAsrModel, Speech.ElevenLabsRecognizer.DefaultModel),
            Speech.AsrBackends.Deepgram => SetLanguage(DeepgramAsrLanguage) || ChangedModel(DeepgramAsrModel, Speech.DeepgramSpeechRecognizer.DefaultModel),
            Speech.AsrBackends.Mistral => SetLanguage(MistralAsrLanguage) || ChangedModel(MistralAsrModel, Speech.MistralSpeechRecognizer.DefaultModel),
            Speech.AsrBackends.Volc => SetLanguage(VolcAsrLanguage),
            Speech.AsrBackends.QwenAligner => !string.IsNullOrWhiteSpace(QwenAlignerAsrBaseUrl)
                || SetLanguage(QwenAlignerAsrLanguage)
                || (!string.IsNullOrWhiteSpace(QwenAlignerAsrModel) && QwenAlignerAsrModel != Speech.QwenAlignerRecognizer.DefaultModel),
            Speech.AsrBackends.DashScope => SetLanguage(DashScopeAsrLanguage) || !string.IsNullOrWhiteSpace(DashScopeAsrWorkspace)
                || (!string.IsNullOrWhiteSpace(DashScopeAsrRegion) && DashScopeAsrRegion != Speech.DashScopeSpeechRecognizer.Beijing),
            Speech.AsrBackends.OpenAi => WindowsOpenAiSlots?.ContainsKey(presetId ?? SelectedOpenAiPreset()) == true
                || WindowsOpenAiSlots == null && (presetId == null || presetId == SelectedOpenAiPreset())
                    && (!string.IsNullOrWhiteSpace(OpenAiAsrBaseUrl) || !string.IsNullOrWhiteSpace(OpenAiAsrModel) || SetLanguage(OpenAiAsrLanguage)),
            _ => false,
        };
    }

    /// When true, replaces on-device ASR inference with a configured remote ASR HTTP API (local Silero VAD still segments speech).
    public bool UseRemoteAsr { get; set; }
    /// Use Soniox for live speech recognition on Windows. The API key lives only in AIKey.
    public bool UseSonioxAsr { get; set; }
    /// When using local ASR, optionally send each finished utterance to the configured remote ASR in the background to refine accuracy.
    public bool RefineWithRemoteAsr { get; set; }
    private Speech.RemoteAsrSettings remoteAsr = new();
    /// Remote ASR configuration (DeepSeek ASR / OpenAI-compatible `/audio/transcriptions`); API key lives only in AIKey.
    public Speech.RemoteAsrSettings RemoteAsr
    {
        get => remoteAsr;
        set => remoteAsr = value ?? new();
    }
    /// CPU threads the on-device recognizer uses (1–8). Fewer: quieter and lighter beside other apps.
    public int AsrThreads { get; set; } = 4;
    public static int ClampAsrThreads(int value) => Math.Clamp(value, 1, 8);
    private TrayClickAction trayAction;
    private bool hasTrayAction;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TrayClickStarts
    {
        get => trayAction == TrayClickAction.QuickStart;
        set => TrayAction = value ? TrayClickAction.QuickStart : TrayClickAction.RealtimePanel;
    }
    // Keep the old wire value readable in either field order and useful to a downgraded app.
    [System.Text.Json.Serialization.JsonInclude, System.Text.Json.Serialization.JsonPropertyName("trayClickStarts")]
    private bool LegacyTrayClickStarts
    {
        get => TrayClickStarts;
        set { if (!hasTrayAction) trayAction = value ? TrayClickAction.QuickStart : TrayClickAction.RealtimePanel; }
    }
    public TrayClickAction TrayAction
    {
        get => trayAction;
        set { hasTrayAction = true; trayAction = Enum.IsDefined(value) ? value : TrayClickAction.RealtimePanel; }
    }
    /// Automatically run AI vision description on captured meeting screenshots when an AI service is configured.
    public bool SnapshotVisionOn { get; set; } = true;
    /// Optional local compressed audio retention for click-to-replay transcript verification (off by default, never synced).
    public bool KeepAudio { get; set; }
    /// Windows only: reduce loudspeaker echo when creating a new meeting playback archive.
    public bool ReduceArchiveEcho { get; set; } = true;
    /// Automatic retention window in days for locally kept meeting audio (0 = keep until deleted).
    public int AudioRetentionDays { get; set; } = 30;
    /// Keep display awake while listening to a meeting so live captions and transcripts stay visible. On by default.
    public bool KeepScreenOn { get; set; } = true;
    /// Notify when a meeting app activates the microphone while HuiYi is idle (never auto-records without user click).
    public bool MeetingDetectPrompt { get; set; } = true;
    /// Android floating bilingual subtitle overlay toggle (requires SYSTEM_ALERT_WINDOW on demand).
    public bool AndroidFloatingSubtitles { get; set; }
    public bool OnboardingDone { get; set; }
    /// Optional WebDAV cloud sync configuration (passwords and E2EE passphrases live only in AIKey).
    public Sync.SyncSettings Sync { get; set; } = new();

    internal bool BindLegacyDashScope()
    {
        if (WindowsAsrCredentials?.ContainsKey(Speech.AsrBackends.DashScope) == true ||
            Speech.DashScopeSpeechRecognizer.WorkspaceEndpoint(DashScopeAsrWorkspace.ToLowerInvariant(), DashScopeAsrRegion) is not { } endpoint) return false;
        WindowsAsrCredentials = WindowsAsrCredentials == null ? new() : new(WindowsAsrCredentials);
        WindowsAsrCredentials[Speech.AsrBackends.DashScope] = new(Speech.DashScopeSpeechRecognizer.KeyId, endpoint.AbsoluteUri);
        return true;
    }

    private static readonly object SettingsGate = new();
    private static string File => Path.Combine(Paths.Roaming, "settings.json");

    public static AppSettings Load(bool writeMigration = true)
    {
        lock (SettingsGate) return LoadCore(writeMigration);
    }

    private static AppSettings LoadCore(bool writeMigration)
    {
        try
        {
            if (System.IO.File.Exists(File))
            {
                using var source = JsonDocument.Parse(System.IO.File.ReadAllText(File));
                var settings = source.RootElement.Deserialize<AppSettings>(Json.Options) ?? new();
                if (OperatingSystem.IsWindows() && source.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = source.RootElement;
                    var changed = settings.MigrateWindowsAsr(root);
                    if (!root.TryGetProperty("trayAction", out _) && root.TryGetProperty("trayClickStarts", out _))
                        changed = true;
                    if (settings.RealtimeAsrModes == null && settings.SonioxContinuousStream)
                    {
                        settings.RealtimeAsrModes = settings.LegacyRealtimeAsrModes();
                        changed = true;
                    }
                    if (!root.TryGetProperty("theme", out _) && root.TryGetProperty("desktopTheme", out var legacyTheme))
                    {
                        if (Enum.TryParse<DesktopThemeMode>(legacyTheme.ToString(), ignoreCase: true, out var mode) && Enum.IsDefined(mode))
                            settings.DesktopTheme = mode;
                        if (!root.TryGetProperty("uiScale", out _))
                        {
                            settings.UiScale = ClampUiScale(settings.ReadingScale);
                            settings.LivePanelReadingScale ??= settings.ReadingScale;
                            settings.ReadingScale = 1;
                        }
                        changed = true;
                    }
                    if (writeMigration && changed) settings.TrySave();
                }
                return settings;
            }
        }
        catch (Exception e)
        {
            Log.Debug($"settings: unreadable ({e.GetType().Name}), using defaults");
        }
        return new();
    }

    public void Save() => TrySave();

    public AppSettings CopyForAsrEdit() => (AppSettings)MemberwiseClone();

    public bool TrySave()
    {
        lock (SettingsGate) return TrySaveCore();
    }

    private bool TrySaveCore()
    {
        string? pending = null;
        try
        {
            if (OperatingSystem.IsWindows()) SyncLegacyWindowsAsr();
            Directory.CreateDirectory(Paths.Roaming);
            pending = File + "." + Guid.NewGuid().ToString("N") + ".tmp";
            System.IO.File.WriteAllText(pending, JsonSerializer.Serialize(this, Json.Options));
            System.IO.File.Move(pending, File, overwrite: true);
            return true;
        }
        catch (Exception e)
        {
            Log.Debug($"settings: save failed ({e.GetType().Name})");
            return false;
        }
        finally
        {
            if (pending != null)
                try { System.IO.File.Delete(pending); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
