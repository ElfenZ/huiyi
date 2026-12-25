using HuiYi.Localization;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    public string ActiveAsrBackend => AsrBackends.Normalize(AppSettings.AsrChoiceRemoteBackend(EffectiveRealtimeChoice));
    private volatile bool applyingWindowsAsr;
    internal bool AsrBusy => applyingWindowsAsr || LiveAsrBusy || Meeting?.IsRedoing == true || Volatile.Read(ref transcribing) != 0;
    private bool LiveAsrBusy => openingMeetingCapture || IsListening || Meeting?.IsStopping == true
        || Speak?.Status is not (null or SpeakEngine.State.Idle);

    internal static string AsrBackendName(string backend) => backend switch
    {
        AsrBackends.DeepSeek => "DeepSeek ASR",
        AsrBackends.Soniox => "Soniox",
        AsrBackends.ElevenLabs => "ElevenLabs",
        AsrBackends.Deepgram => "Deepgram",
        AsrBackends.Mistral => "Mistral Voxtral",
        AsrBackends.Volc => L.T("豆包语音"),
        AsrBackends.DashScope => L.T("阿里云百炼"),
        AsrBackends.OpenAi => L.T("OpenAI 兼容"),
        AsrBackends.QwenAligner => L.T("Qwen3-ASR + ForcedAligner（自建）"),
        _ => L.T("本机识别"),
    };

    private Recognizer LoadLocal(AsrModel model, string? language, int? threads = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var recognizer = new Recognizer(Models, threads: threads ?? AppSettings.ClampAsrThreads(Settings.AsrThreads),
            model: model, language: AsrModels.IsQwen(model) ? null : language);
        Log.Debug($"asr: local {AsrModels.IdOf(model)} loaded in {watch.ElapsedMilliseconds} ms");
        return recognizer;
    }

    private OnDemandLocalAsr DeferLocal(AsrModel model, string? language)
    {
        var threads = AppSettings.ClampAsrThreads(Settings.AsrThreads);
        return new(model, language, () => LoadLocal(model, language, threads), tryWhenIdle: release =>
        {
            lock (transcribeGate)
            {
                if (startingMeeting != null || AsrBusy) return false;
                release();
                return true;
            }
        });
    }

    private string? ProjectFor(string id) => Meeting?.LiveProject is { } live && live.SessionId == id
        ? live.Project : Store.GroupOf(id);

    internal GlossaryContext GlossaryFor(string? id) => new(TemplateFor(id == null ? null : Store.Get(id)).Id,
        id == null ? null : ProjectFor(id));

    private SpeechVocabulary Vocabulary(GlossaryContext context, string? language = null, bool freeze = false)
    {
        if (!Settings.GlossaryOn) return new([], text => (text, []));
        string? target = Settings.TranslationOn
            ? Settings.Target == "auto" ? Languages.FollowSystemTarget(language, SystemLanguages()) : Settings.Target
            : null;
        // One snapshot for both: corrections keep the scope's own order, the decoder gets the two
        // libraries alternately so a service stopping at its own limit takes from each. A save
        // between two reads could otherwise make the two lists disagree.
        var (terms, hotwords) = Glossary.InjectionScope(context.Template, context.Project);
        if (freeze)
        {
            var fixer = new TermFixer(terms);
            return new(terms.AsReadOnly(), fixer.Fix, target) { HotwordTerms = hotwords.AsReadOnly() };
        }
        return new(terms, text => Glossary.FixWithDetails(text, context.Template, context.Project), target)
        {
            HotwordTerms = hotwords,
        };
    }

    internal sealed record CloudAsrRoute(string Backend, string? Language, string Model = "", string Address = "", string Region = "")
    {
        // Kept only in the confirmed in-memory route; never serialized or formatted by the record.
        internal Func<string?>? ConfirmedKey { get; init; }
        /// Original remote HTTP settings, only set when importing with the older service configuration.
        internal RemoteAsrSettings? Legacy { get; init; }
        internal bool AutoFallback { get; init; }
        internal TimeSpan? Timeout { get; init; }
        internal string? PresetId { get; init; }
        internal string OpenAiSlot => PresetId ?? OpenAiPreset(Address).Id;
        private string OpenAiProtocol => RemoteAsrPresets.Find(OpenAiSlot).Protocol;
        /// A configured address that needs no key: the OpenAI-compatible custom slot on the user's own
        /// network, and the self-hosted aligner service. One rule, read by every caller, so a new
        /// anonymous-capable service cannot be half-admitted (ready in one place, refused in another).
        internal bool AllowsAnonymous => Backend switch
        {
            AsrBackends.OpenAi => OpenAiSlot == RemoteAsrPresets.Custom,
            AsrBackends.QwenAligner => true,
            _ => false,
        };

        internal string ModelLabel => Backend switch
        {
            AsrBackends.DeepSeek => "DeepSeek ASR",
            AsrBackends.Volc => "bigmodel",
            AsrBackends.DashScope => DashScopeSpeechRecognizer.DefaultModel,
            AsrBackends.Soniox when string.IsNullOrWhiteSpace(Model) => SonioxRecognizer.DefaultModel,
            AsrBackends.ElevenLabs when string.IsNullOrWhiteSpace(Model) => ElevenLabsRecognizer.DefaultModel,
            AsrBackends.QwenAligner when string.IsNullOrWhiteSpace(Model) => QwenAlignerRecognizer.DefaultModel,
            _ => Model,
        };

        internal string? CredentialDestination => Backend switch
        {
            AsrBackends.DeepSeek => DeepSeekSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Soniox => SonioxRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.ElevenLabs => ElevenLabsRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Deepgram => DeepgramSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Mistral => MistralSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Volc => VolcSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.DashScope => DashScopeSpeechRecognizer.WorkspaceEndpoint(Address.ToLowerInvariant(), Region)?.AbsoluteUri,
            AsrBackends.OpenAi => OpenAiSpeechRecognizer.ResolveEndpoint(Address, OpenAiProtocol),
            // The user's own host: the binding is the resolved endpoint the key was saved for.
            AsrBackends.QwenAligner when QwenAlignerRecognizer.TryResolve(Address, out var qwen) => qwen,
            _ => null,
        };

        /// Displays the configured server before sending audio, without showing credentials or URL queries.
        internal string Destination
        {
            get
            {
                if (Legacy is { } legacy)
                {
                    var endpoint = new Uri(RemoteAsrRecognizer.ResolveEndpoint(legacy.BaseUrl, legacy.Protocol));
                    return endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
                }
                return CredentialDestination is { } address ? $"{AsrBackendName(Backend)} ({address})" : AsrBackendName(Backend);
            }
        }
    }

    private static CloudAsrRoute CaptureCloudAsrRoute(AppSettings settings, string backend, string? preset = null)
    {
        var route = DescribeCloudAsrRoute(settings, backend, preset);
        var key = ReadBoundKey(settings, route);
        var seconds = settings.AsrTimeout(backend);
        return route with
        {
            ConfirmedKey = () => key,
            AutoFallback = settings.WindowsAsrFallback,
            Timeout = seconds == 0 ? null : TimeSpan.FromSeconds(seconds),
        };
    }

    internal static CloudAsrRoute DescribeCloudAsrRoute(AppSettings settings, string backend, string? presetId = null) => backend switch
    {
        AsrBackends.DeepSeek => new(backend, settings.DeepSeekAsrLanguage),
        AsrBackends.Soniox => new(backend, settings.SonioxAsrLanguage, SonioxRealtimeModel(settings.SonioxAsrModel)),
        AsrBackends.ElevenLabs => new(backend, settings.ElevenLabsAsrLanguage, settings.ElevenLabsAsrModel),
        AsrBackends.Deepgram => new(backend, settings.DeepgramAsrLanguage, settings.DeepgramAsrModel),
        AsrBackends.Mistral => new(backend, settings.MistralAsrLanguage, settings.MistralAsrModel),
        AsrBackends.Volc => new(backend, settings.VolcAsrLanguage),
        AsrBackends.DashScope => new(backend, settings.DashScopeAsrLanguage, Address: settings.DashScopeAsrWorkspace, Region: settings.DashScopeAsrRegion),
        AsrBackends.OpenAi => DescribeOpenAi(settings, presetId ?? settings.SelectedOpenAiPreset()),
        AsrBackends.QwenAligner => new(backend, settings.QwenAlignerAsrLanguage,
            string.IsNullOrWhiteSpace(settings.QwenAlignerAsrModel) ? QwenAlignerRecognizer.DefaultModel : settings.QwenAlignerAsrModel,
            settings.QwenAlignerAsrBaseUrl),
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };

    // A lower local override is useful for Soniox accounts with a smaller concurrent connection quota.
    private static int ArchiveAsrConcurrency() => int.TryParse(Environment.GetEnvironmentVariable("HUIYI_ARCHIVE_ASR_CONCURRENCY"), out var value)
        ? Math.Clamp(value, 1, ArchiveTranscription.MaximumConcurrency) : ArchiveTranscription.DefaultConcurrency;

    // Archived and live clips both use the Soniox real-time protocol.
    private static string SonioxRealtimeModel(string? model) => string.IsNullOrWhiteSpace(model) || model.StartsWith("stt-async-", StringComparison.Ordinal)
        ? SonioxRecognizer.DefaultModel : model;

    private static CloudAsrRoute DescribeOpenAi(AppSettings settings, string presetId)
    {
        var slot = settings.WindowsOpenAiSlots?.GetValueOrDefault(presetId);
        if (slot == null && settings.WindowsOpenAiSlots == null && presetId == settings.SelectedOpenAiPreset())
            slot = new(settings.OpenAiAsrBaseUrl, settings.OpenAiAsrModel, settings.OpenAiAsrLanguage);
        return new(AsrBackends.OpenAi, slot?.Language ?? "auto", slot?.Model ?? "", slot?.Address ?? "") { PresetId = presetId };
    }

    private AsrModel? FindLocalAsrFallback(AsrModel preferred) =>
        OnDemandLocalAsr.FindAvailable(preferred, Models.IsAsrReady);

    /// The fallback model a cloud route would use, from the same candidate rule as live fallback.
    internal bool HasLocalAsrFallback => FindLocalAsrFallback(AsrModels.Parse(Settings.AsrModel)) != null;

    internal void RefreshCloudFallbackAfterDownload()
    {
        if (asrEngines is { Route: not null } engines
            && engines.EchoLocal?.Model != FindLocalAsrFallback(AsrModels.Parse(Settings.AsrModel)))
        {
            refreshRealtime = true;
            RefreshRealtimeWhenIdle();
        }
    }

    private void LiveCloudFailed(bool hasFallback) => Ui(() => Toast?.Invoke(hasFallback
        ? L.T("云识别暂不可用，已改用本机识别这一句。")
        : L.T("云识别暂不可用，且没有可用的本机模型。请检查设置或网络。")));

    internal CloudSpeechRecognizer LoadCloudRecognizer(CloudAsrRoute route, ISpeechRecognizer? fallback = null, Action<bool>? failed = null)
    {
        var key = route.ConfirmedKey?.Invoke() ?? "";
        return route.Backend switch
        {
            AsrBackends.DeepSeek => new DeepSeekSpeechRecognizer(key, route.Language, fallback, failed, route.Timeout),
            AsrBackends.Soniox => new SonioxRecognizer(key, route.Model,
                route.Language, fallback: fallback, failed: failed, timeout: route.Timeout),
            AsrBackends.ElevenLabs => new ElevenLabsRecognizer(key, route.Model,
                route.Language, fallback: fallback, failed: failed, timeout: route.Timeout),
            AsrBackends.Deepgram => new DeepgramSpeechRecognizer(key, route.Model, route.Language, fallback, failed, route.Timeout),
            AsrBackends.Mistral => new MistralSpeechRecognizer(key, route.Model, route.Language, fallback, failed, route.Timeout),
            AsrBackends.Volc => new VolcSpeechRecognizer(key, route.Language,
                fallback: fallback, failed: failed, timeout: route.Timeout),
            AsrBackends.DashScope => new DashScopeSpeechRecognizer(route.Address, route.Region,
                key, route.Language, fallback: fallback, failed: failed, timeout: route.Timeout),
            AsrBackends.OpenAi => new OpenAiSpeechRecognizer(route.Address, key,
                route.Model, route.Language, fallback, failed, route.Timeout, route.AllowsAnonymous, RemoteAsrPresets.Find(route.OpenAiSlot).Protocol),
            // Its own host: anonymous is allowed there, and the key is only ever the one bound to
            // this exact endpoint.
            AsrBackends.QwenAligner => new QwenAlignerRecognizer(route.Address, key,
                route.Model, route.Language, fallback, failed, route.Timeout, allowsAnonymous: true),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    internal static RemoteAsrPreset OpenAiPreset(string? address) => AppSettings.OpenAiPresetForAddress(address);

    internal static string? ReadBoundKey(AppSettings settings, CloudAsrRoute route)
    {
        if (route.CredentialDestination is not { } destination) return null;
        var binding = route.Backend == AsrBackends.OpenAi && settings.WindowsOpenAiSlots != null
            ? settings.WindowsOpenAiSlots.GetValueOrDefault(route.OpenAiSlot)?.Credential
            : settings.WindowsAsrCredentials?.GetValueOrDefault(route.Backend);
        if (binding != null)
            return binding.Destination == destination ? AIKey.Read(binding.KeyId) : null;
        // Once migrated, the OpenAI slot owns its binding. An empty slot must never inherit another preset's key.
        if (route.Backend == AsrBackends.OpenAi && settings.WindowsOpenAiSlots != null) return null;
        // Legacy keys are eligible only for the unchanged legacy endpoint and provider.
        if (route.Backend == AsrBackends.OpenAi
            && (OpenAiPreset(settings.OpenAiAsrBaseUrl).Id != route.OpenAiSlot
                || OpenAiSpeechRecognizer.ResolveEndpoint(settings.OpenAiAsrBaseUrl,
                    RemoteAsrPresets.Find(route.OpenAiSlot).Protocol) != destination)) return null;
        if (DescribeCloudAsrRoute(settings, route.Backend, route.PresetId).CredentialDestination != destination) return null;
        var legacyId = LegacyWindowsAsrKeyId(route.Backend);
        return legacyId == null ? null : AIKey.Read(legacyId);
    }

    private static string? LegacyWindowsAsrKeyId(string backend) => backend switch
    {
        AsrBackends.DeepSeek => DeepSeekSpeechRecognizer.KeyId,
        AsrBackends.Soniox => SonioxRecognizer.KeyId,
        AsrBackends.ElevenLabs => ElevenLabsRecognizer.KeyId,
        AsrBackends.Volc => VolcSpeechRecognizer.KeyId,
        AsrBackends.DashScope => DashScopeSpeechRecognizer.KeyId,
        AsrBackends.OpenAi => OpenAiSpeechRecognizer.KeyId,
        _ => null,
    };

    internal bool HasAsrProviderConfiguration(string backend, string? preset)
    {
        if (Settings.HasWindowsAsrParameters(backend, preset)) return true;
        if (backend == AsrBackends.OpenAi && preset != AppSettings.OpenAiPresetForAddress(Settings.OpenAiAsrBaseUrl).Id) return false;
        var binding = Settings.WindowsAsrCredentials?.GetValueOrDefault(backend);
        return (binding?.KeyId ?? LegacyWindowsAsrKeyId(backend)) is { } id && AIKey.Read(id) != null;
    }

    internal bool IsAsrProviderSelected(string backend, string? preset) =>
        AsrProviderMatches(RealtimeChoice, backend, preset) || AsrProviderMatches(TranscribeChoice, backend, preset);

    private static bool AsrProviderMatches(string? choice, string backend, string? preset) =>
        AppSettings.AsrChoiceRemoteBackend(choice) == backend &&
        (backend != AsrBackends.OpenAi || AppSettings.AsrChoiceOpenAiPreset(choice) == preset);

    internal bool TryDeleteAsrProvider(string backend, string? preset)
    {
        if (IsStartingMeeting || AsrBusy || loading is { IsCompleted: false }) return false;
        var next = Settings.CopyForAsrEdit();
        var keys = new HashSet<string>();
        if (LegacyWindowsAsrKeyId(backend) is { } legacy &&
            (backend != AsrBackends.OpenAi || preset == AppSettings.OpenAiPresetForAddress(Settings.OpenAiAsrBaseUrl).Id)) keys.Add(legacy);
        var resetLive = AsrProviderMatches(RealtimeChoice, backend, preset);
        var resetFile = AsrProviderMatches(TranscribeChoice, backend, preset);
        var resetLoaded = AsrProviderMatches(loadedRealtimeChoice, backend, preset);
        var fallback = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);

        void ClearProvider(AppSettings target)
        {
            // The live setup of this very service goes with it; its own key only when nothing else uses it.
            var live = backend == AsrBackends.OpenAi ? preset == null ? null : AppSettings.RemoteAsrChoice(backend, preset)
                : AppSettings.RemoteAsrChoice(backend);
            if (live != null && target.RemoveRealtimeAsrProfile(live) is { } liveKey) keys.Add(liveKey);
            // A remembered model that no longer exists falls back with the defaults; group and todo stay.
            if (target.LastNewMeeting is { } last && AsrProviderMatches(last.AsrChoice, backend, preset))
                target.LastNewMeeting = last with { AsrChoice = fallback };
            if (resetLive) target.AsrRealtimeChoice = fallback;
            if (resetFile) target.AsrTranscribeChoice = fallback;
            if (resetLive) target.SyncLegacyWindowsAsr();
            target.WindowsAsrCredentials = target.WindowsAsrCredentials == null ? new() : new(target.WindowsAsrCredentials);
            if (backend == AsrBackends.OpenAi && preset != null)
            {
                target.WindowsOpenAiSlots = target.WindowsOpenAiSlots == null ? new() : new(target.WindowsOpenAiSlots);
                if (target.WindowsOpenAiSlots.Remove(preset, out var slot) && slot.Credential != null) keys.Add(slot.Credential.KeyId);
                if (target.SelectedOpenAiPreset() == preset) target.WindowsOpenAiPreset = RemoteAsrPresets.Custom;
                if (AppSettings.OpenAiPresetForAddress(target.OpenAiAsrBaseUrl).Id == preset)
                {
                    target.OpenAiAsrBaseUrl = target.OpenAiAsrModel = "";
                    target.OpenAiAsrLanguage = "auto";
                    if (target.WindowsAsrCredentials.Remove(backend, out var binding)) keys.Add(binding.KeyId);
                }
                if (target.WindowsOpenAiSlots.Count != 0) return; // OpenAI-compatible presets share the existing timeout.
            }
            else
            {
                if (target.WindowsAsrCredentials.Remove(backend, out var binding)) keys.Add(binding.KeyId);
                ConfigureAsr(target, DescribeCloudAsrRoute(new AppSettings(), backend), null, selectRealtime: false, selectOpenAiPreset: false);
            }
            target.WindowsAsrTimeouts = target.WindowsAsrTimeouts == null ? new() : new(target.WindowsAsrTimeouts);
            target.WindowsAsrTimeouts.Remove(backend);
        }

        ClearProvider(next);
        if (!next.TrySave()) return false;
        ClearProvider(Settings);
        if (nextModel != null && AsrProviderMatches(nextModel, backend, preset)) nextModel = null;
        foreach (var key in keys)
            if (!Settings.WindowsAsrCredentials!.Values.Any(b => b.KeyId == key) &&
                Settings.WindowsOpenAiSlots?.Values.Any(s => s.Credential?.KeyId == key) != true &&
                Settings.RealtimeAsrProfiles?.Values.Any(p => p.Credential?.KeyId == key) != true) AIKey.Remove(key);
        if (resetLoaded) UnloadEngines();
        if (resetLive || resetLoaded) RefreshRealtimeWhenIdle();
        NotifyAsrConfigurationState();
        RealtimeSelectionChanged?.Invoke();
        return true;
    }

    // Keep references from both the preset slots and the legacy mirror used by personal installations.
    private static HashSet<string> ReferencedAsrKeys(AppSettings settings)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal) { RemoteAsrSettings.KeyId };
        if (settings.WindowsAsrCredentials != null)
            foreach (var binding in settings.WindowsAsrCredentials.Values) ids.Add(binding.KeyId);
        if (settings.WindowsOpenAiSlots != null)
            foreach (var slot in settings.WindowsOpenAiSlots.Values)
                if (slot.Credential is { } binding) ids.Add(binding.KeyId);
        foreach (var backend in AsrBackends.Remote)
        {
            if (settings.WindowsAsrCredentials?.ContainsKey(backend) == true) continue;
            if (backend == AsrBackends.OpenAi && settings.WindowsOpenAiSlots != null) continue;
            if (LegacyWindowsAsrKeyId(backend) is { } legacy) ids.Add(legacy);
        }
        return ids;
    }

    private static void RemoveSupersededAsrKeys(HashSet<string> previous, AppSettings current)
    {
        previous.ExceptWith(ReferencedAsrKeys(current));
        foreach (var id in previous) AIKey.Remove(id);
    }

    /// Stores a configured provider without switching live recognition; retires unused keys only after saving.
    internal bool TrySaveAsrProvider(CloudAsrRoute route, string? typedKey, bool selectOpenAiPreset = false)
    {
        if (applyingWindowsAsr || !AsrBackends.Remote.Contains(route.Backend) || route.CredentialDestination == null) return false;
        // A self-hosted service may be reached without a key; the others need one (or an anonymous OpenAI slot).
        var anonymous = route.AllowsAnonymous;
        var hasNewKey = !string.IsNullOrWhiteSpace(typedKey);
        var key = hasNewKey ? typedKey : ReadBoundKey(Settings, route);
        if ((key == null && !anonymous) ||
            (route.Backend is AsrBackends.OpenAi or AsrBackends.QwenAligner && string.IsNullOrWhiteSpace(route.Model))) return false;
        var id = hasNewKey || anonymous && key == null ? $"asr-{route.Backend}-{Guid.NewGuid():N}" : null;
        if (hasNewKey && !AIKey.Save(id!, typedKey!)) return false;
        var previousKeys = ReferencedAsrKeys(Settings);
        var next = Settings.CopyForAsrEdit();
        ConfigureAsr(next, route, id, selectRealtime: false, selectOpenAiPreset);
        if (!next.TrySave())
        {
            if (id != null) AIKey.Remove(id);
            return false;
        }
        ConfigureAsr(Settings, route, id, selectRealtime: false, selectOpenAiPreset);
        RemoveSupersededAsrKeys(previousKeys, Settings);
        if (AppSettings.AsrChoiceRemoteBackend(RealtimeChoice) == route.Backend
            && (route.Backend != AsrBackends.OpenAi || AppSettings.AsrChoiceOpenAiPreset(RealtimeChoice) == route.OpenAiSlot))
        {
            refreshRealtime = true;
            RefreshRealtimeWhenIdle();
        }
        NotifyAsrConfigurationState();
        return true;
    }

    /// Prepares the new live route without loading native ASR weights, then saves it before publication.
    internal async Task<bool> ApplyWindowsAsr(CloudAsrRoute? route, string? typedKey, CancellationToken token)
    {
        lock (transcribeGate)
        {
            if (shuttingDown || AsrBusy || loading != null) return false;
            applyingWindowsAsr = true;
        }
        AsrEngines? candidate = null;
        string? newId = null;
        var saved = false;
        AppSettings? next = null;
        try
        {
            NotifyAsrConfigurationState();
            if (loading != null) { try { await loading; } catch { } }
            if (route != null && !Models.IsVadReady) await Models.EnsureVadAsync(ct: token);
            if (route != null || Models.IsReady(ActiveAsrModel))
                candidate = await Task.Run(() => PrepareEngines(route), token);
            token.ThrowIfCancellationRequested();
            if (shuttingDown) return false;
            if (!string.IsNullOrEmpty(typedKey) && route != null)
            {
                newId = $"asr-{route.Backend}-{Guid.NewGuid():N}";
                if (!AIKey.Save(newId, typedKey)) return false;
            }
            else if (route is { Backend: AsrBackends.OpenAi } && route.ConfirmedKey?.Invoke() == null)
            {
                // An explicitly selected anonymous destination must not inherit the legacy key.
                newId = $"asr-{route.Backend}-{Guid.NewGuid():N}";
            }
            else if (route is { Backend: AsrBackends.QwenAligner } && route.ConfirmedKey?.Invoke() == null)
                // A self-hosted service reached without a key: the slot is still explicit, so a key
                // saved for another address is never used for this one.
                newId = $"asr-{route.Backend}-{Guid.NewGuid():N}";
            var previousKeys = ReferencedAsrKeys(Settings);
            next = Settings.CopyForAsrEdit();
            ConfigureAsr(next, route, newId);
            if (route != null) next.WindowsAsrFallback = route.AutoFallback;
            if (!next.TrySave()) return false;
            saved = true;
            ConfigureAsr(Settings, route, newId);
            Settings.WindowsAsrFallback = next.WindowsAsrFallback;
            RemoveSupersededAsrKeys(previousKeys, Settings);
            UnloadEngines();
            if (candidate != null) InstallEngines(candidate);
            candidate = null;
            return true;
        }
        catch (Exception e) when (!saved && e is not OperationCanceledException)
        {
            Log.Debug($"asr: configuration failed ({e.GetType().Name})");
            return false;
        }
        finally
        {
            if (!saved && newId != null) AIKey.Remove(newId);
            try { candidate?.Dispose(); }
            finally
            {
                applyingWindowsAsr = false;
                NotifyAsrConfigurationState();
            }
        }
    }

    private void NotifyAsrConfigurationState()
    {
        if (StateChanged is not { } observers) return;
        foreach (Action observer in observers.GetInvocationList())
        {
            try { observer(); }
            catch (Exception e) { Log.Debug($"asr: configuration observer failed ({e.GetType().Name})"); }
        }
    }

    private static void ConfigureAsr(AppSettings settings, CloudAsrRoute? route, string? newId, bool selectRealtime = true, bool selectOpenAiPreset = true)
    {
        if (selectRealtime)
        {
            var previousTranscribe = settings.TranscribeAsrChoice();
            settings.AsrRealtimeChoice = route == null ? AppSettings.LocalAsrChoice(AsrModels.Parse(settings.AsrModel)) : AppSettings.RemoteAsrChoice(route.Backend, route.Backend == AsrBackends.OpenAi ? route.OpenAiSlot : null);
            settings.AsrTranscribeChoice ??= settings.OnboardingDone ? previousTranscribe : settings.AsrRealtimeChoice;
            settings.SyncLegacyWindowsAsr();
        }
        if (route == null) return;
        if (newId != null && route.Backend != AsrBackends.OpenAi)
        {
            settings.WindowsAsrCredentials = settings.WindowsAsrCredentials == null ? new() : new(settings.WindowsAsrCredentials);
            settings.WindowsAsrCredentials[route.Backend] = new(newId, route.CredentialDestination!);
        }
        settings.WindowsAsrTimeouts = settings.WindowsAsrTimeouts == null ? new() : new(settings.WindowsAsrTimeouts);
        settings.WindowsAsrTimeouts[route.Backend] = (int)(route.Timeout?.TotalSeconds ?? 0);
        var language = route.Language ?? "auto";
        switch (route.Backend)
        {
            case AsrBackends.DeepSeek: settings.DeepSeekAsrLanguage = language; break;
            case AsrBackends.Soniox: settings.SonioxAsrLanguage = language; settings.SonioxAsrModel = route.Model; break;
            case AsrBackends.ElevenLabs: settings.ElevenLabsAsrLanguage = language; settings.ElevenLabsAsrModel = route.Model; break;
            case AsrBackends.Deepgram: settings.DeepgramAsrLanguage = language; settings.DeepgramAsrModel = route.Model; break;
            case AsrBackends.Mistral: settings.MistralAsrLanguage = language; settings.MistralAsrModel = route.Model; break;
            case AsrBackends.Volc: settings.VolcAsrLanguage = language; break;
            case AsrBackends.DashScope:
                settings.DashScopeAsrLanguage = language;
                settings.DashScopeAsrWorkspace = route.Address;
                settings.DashScopeAsrRegion = route.Region;
                break;
            case AsrBackends.OpenAi:
                var slotId = route.OpenAiSlot;
                var oldSlots = settings.WindowsOpenAiSlots;
                settings.WindowsOpenAiSlots = oldSlots == null ? new() : new(oldSlots);
                var binding = newId != null ? new AppSettings.AsrCredentialBinding(newId, route.CredentialDestination!)
                    : oldSlots?.GetValueOrDefault(slotId)?.Credential;
                settings.WindowsOpenAiSlots[slotId] = new(route.Address, route.Model, language, binding);
                if (selectOpenAiPreset)
                {
                    settings.WindowsOpenAiPreset = slotId;
                    settings.OpenAiAsrBaseUrl = route.Address;
                    settings.OpenAiAsrModel = route.Model;
                    settings.OpenAiAsrLanguage = language;
                    if (binding != null)
                    {
                        settings.WindowsAsrCredentials = settings.WindowsAsrCredentials == null ? new() : new(settings.WindowsAsrCredentials);
                        settings.WindowsAsrCredentials[route.Backend] = binding;
                    }
                }
                break;
            case AsrBackends.QwenAligner:
                settings.QwenAlignerAsrLanguage = language;
                settings.QwenAlignerAsrModel = route.Model;
                // The address as the user wrote it (root, /v1 or the whole endpoint), so the form shows
                // what they typed; the resolved endpoint is the key's binding, never the stored text.
                settings.QwenAlignerAsrBaseUrl = route.Address;
                break;
        }
    }

    internal (DeliveImport.AsrMergeResult Result, string[] Pending, bool Saved) ImportDeliveAsr(IReadOnlyList<DeliveImport.AsrParameter> parameters)
    {
        var next = Settings.CopyForAsrEdit();
        var result = DeliveImport.MergeAsrParameters(next, parameters);
        if (result.Changed)
        {
            if (applyingWindowsAsr || !next.TrySave()) return (result, [], false);
            DeliveImport.MergeAsrParameters(Settings, parameters);
        }
        var pending = result.Providers.Select(p => p.Provider).Distinct().Where(id =>
        {
            var route = AsrBackends.Remote.Contains(id) ? DescribeCloudAsrRoute(Settings, id) : DescribeCloudAsrRoute(Settings, AsrBackends.OpenAi, id);
            var binding = route.Backend == AsrBackends.OpenAi
                ? Settings.WindowsOpenAiSlots?.GetValueOrDefault(id)?.Credential
                : Settings.WindowsAsrCredentials?.GetValueOrDefault(id);
            return result.Conflicts.Contains(id) || binding == null || binding.Destination != route.CredentialDestination;
        }).ToArray();
        return (result, pending, true);
    }

    internal Task<bool> ReloadAsr()
    {
        if (AsrBusy) return Task.FromResult(false);
        refreshRealtime = true;
        return ModelsReady ? EnsureRealtimeEngines() : Task.FromResult(true);
    }
}
