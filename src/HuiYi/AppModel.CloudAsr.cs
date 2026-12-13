using HuiYi.Localization;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    /// Backend that is currently in use by the live engines.
    public string ActiveAsrBackend => AsrBackends.Normalize(AppSettings.AsrChoiceRemoteBackend(EffectiveRealtimeChoice));
    /// Whether any work is still using recognition resources.
    internal bool AsrBusy => LiveAsrBusy || Meeting?.IsRedoing == true || Volatile.Read(ref transcribing) != 0;
    private bool LiveAsrBusy => IsListening || Speak?.Status is not (null or SpeakEngine.State.Idle);

    /// Display name of a backend, separate from its persisted route ID.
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
        _ => L.T("本机识别"),
    };

    private Recognizer LoadLocal(AsrModel model, string? language) =>
        new(Models, threads: AppSettings.ClampAsrThreads(Settings.AsrThreads), model: model,
            language: AsrModels.IsQwen(model) ? null : language)
        {
            Hotwords = () => Settings.GlossaryOn ? Glossary.ActiveTerms(Glossary.CurrentTemplate()).Select(term => term.Text) : [],
        };

    private string GlossaryTemplate(string? id) => TemplateFor(id == null ? null : Store.Get(id)).Id;

    private SpeechVocabulary Vocabulary(string template, string? language = null, bool freeze = false)
    {
        if (!Settings.GlossaryOn) return new([], text => (text, []));
        string? target = Settings.TranslationOn
            ? Settings.Target == "auto" ? Languages.FollowSystemTarget(language, SystemLanguages()) : Settings.Target
            : null;
        var terms = Glossary.ActiveTerms(template);
        if (freeze)
        {
            var fixer = new TermFixer(terms);
            return new(terms.AsReadOnly(), fixer.Fix, target);
        }
        return new(terms, text => Glossary.FixWithDetails(text, template), target);
    }

    /// Describes a cloud destination and the settings approved for a recognition task.
    internal sealed record CloudAsrRoute(string Backend, string? Language, string Model = "", string Address = "", string Region = "")
    {
        // Kept only in the confirmed in-memory route; never serialized or formatted by the record.
        internal Func<string?>? ConfirmedKey { get; init; }
        /// Original HTTP route, retained so existing users need not configure the service twice.
        internal RemoteAsrSettings? Legacy { get; init; }
        /// May use a ready local model when the service fails.
        internal bool AutoFallback { get; init; }
        /// Explicit per-request deadline, or null to use the adapter default.
        internal TimeSpan? Timeout { get; init; }
        /// Identifies a saved OpenAI-compatible endpoint when applicable.
        internal string? PresetId { get; init; }
        /// Stable per-preset slot used to store settings and find its credential.
        internal string OpenAiSlot => PresetId ?? OpenAiPreset(Address).Id;
        /// Only custom endpoints can be intentionally used without a credential.
        internal bool AllowsAnonymous => Backend == AsrBackends.OpenAi && OpenAiSlot == RemoteAsrPresets.Custom;

        /// Name shown before sending the clip to a service.
        internal string ModelLabel => Backend switch
        {
            AsrBackends.DeepSeek => "DeepSeek ASR",
            AsrBackends.Volc => "bigmodel",
            AsrBackends.DashScope => DashScopeSpeechRecognizer.DefaultModel,
            AsrBackends.Soniox when string.IsNullOrWhiteSpace(Model) => SonioxRecognizer.DefaultModel,
            AsrBackends.ElevenLabs when string.IsNullOrWhiteSpace(Model) => ElevenLabsRecognizer.DefaultModel,
            _ => Model,
        };

        /// Canonical endpoint the stored key is authorized to contact.
        internal string? CredentialDestination => Backend switch
        {
            AsrBackends.DeepSeek => DeepSeekSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Soniox => SonioxRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.ElevenLabs => ElevenLabsRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Deepgram => DeepgramSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Mistral => MistralSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Volc => VolcSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.DashScope => DashScopeSpeechRecognizer.WorkspaceEndpoint(Address.ToLowerInvariant(), Region)?.AbsoluteUri,
            AsrBackends.OpenAi when OpenAiSpeechRecognizer.TryBaseUrl(Address, out var url) => url + "/audio/transcriptions",
            _ => null,
        };

        internal string Destination
        {
            get
            {
                if (Legacy is { } legacy)
                    return new Uri(RemoteAsrRecognizer.ResolveEndpoint(legacy.BaseUrl, legacy.Protocol)).GetLeftPart(UriPartial.Authority);
                return CredentialDestination is { } endpoint ? $"{AsrBackendName(Backend)} ({endpoint})" : AsrBackendName(Backend);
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
            Timeout = seconds == 0 ? null : TimeSpan.FromSeconds(Math.Clamp(seconds,
                CloudSpeechRecognizer.MinimumTimeoutSeconds, CloudSpeechRecognizer.MaximumTimeoutSeconds)),
        };
    }

    /// Reads the selected route without loading its key.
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
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };

    // Files and meetings both use the Soniox real-time socket, one clip at a time.
    private static string SonioxRealtimeModel(string? model) => string.IsNullOrWhiteSpace(model) || model.StartsWith("stt-async-", StringComparison.Ordinal)
        ? SonioxRecognizer.DefaultModel : model;

    private static CloudAsrRoute DescribeOpenAi(AppSettings settings, string presetId)
    {
        var slot = settings.WindowsOpenAiSlots?.GetValueOrDefault(presetId);
        return new(AsrBackends.OpenAi, slot?.Language ?? "auto", slot?.Model ?? "", slot?.Address ?? "") { PresetId = presetId };
    }

    private (ISpeechRecognizer Active, Recognizer? Local) LoadRecognizer(AsrModel asrModel, string? asrLang, CloudAsrRoute? route)
    {
        if (route == null)
        {
            var local = LoadLocal(asrModel, asrLang);
            return (local, local);
        }

        // Live also uses its fallback for echo and default local rechecks.
        var fallback = LoadLocalAsrFallback(asrModel, asrLang);
        return (LoadCloudRecognizer(route, route.AutoFallback ? fallback : null, LiveCloudFailed), fallback);
    }

    private AsrModel? FindLocalAsrFallback(AsrModel preferred) => AsrModels.All.Select(m => m.Model)
        .Where(m => !AsrModels.IsQwen(m)).Prepend(preferred).Distinct()
        .Where(Models.IsAsrReady).Select(model => (AsrModel?)model).FirstOrDefault();

    private Recognizer? LoadLocalAsrFallback(AsrModel preferred, string? language) => FindLocalAsrFallback(preferred) is { } model
        ? TryLoadLocalAsrFallback(model, model == preferred ? language : null) : null;

    private Recognizer? TryLoadLocalAsrFallback(AsrModel model, string? language)
    {
        try { return LoadLocal(model, language); }
        catch (Exception e)
        {
            Log.Debug($"asr: local fallback load failed ({e.GetType().Name})");
            return null;
        }
    }

    private void LiveCloudFailed(bool hasFallback) => Ui(() => Toast?.Invoke(hasFallback
        ? L.T("云识别暂不可用，已改用本机识别这一句。")
        : L.T("云识别暂不可用，且没有可用的本机模型。请检查设置或网络。")));

    /// Builds a recognizer for the confirmed route and optional fallback.
    internal CloudSpeechRecognizer LoadCloudRecognizer(CloudAsrRoute route, Recognizer? fallback = null, Action<bool>? failed = null)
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
                route.Model, route.Language, fallback, failed, route.Timeout, route.AllowsAnonymous),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    internal static RemoteAsrPreset OpenAiPreset(string? address) => AppSettings.OpenAiPresetForAddress(address);

    /// Reads a key only if its stored destination matches the route.
    internal static string? ReadBoundKey(AppSettings settings, CloudAsrRoute route)
    {
        if (route.CredentialDestination is not { } destination) return null;
        var binding = route.Backend == AsrBackends.OpenAi && settings.WindowsOpenAiSlots != null
            ? settings.WindowsOpenAiSlots.GetValueOrDefault(route.OpenAiSlot)?.Credential
            : settings.WindowsAsrCredentials?.GetValueOrDefault(route.Backend);
        if (binding != null)
            return binding.Destination == destination ? AIKey.Read(binding.KeyId) : null;
        return null;
    }

    internal bool HasAsrProviderConfiguration(string backend, string? preset)
    {
        return Settings.HasWindowsAsrParameters(backend, preset);
    }

    internal bool IsAsrProviderSelected(string backend, string? preset) =>
        AsrProviderMatches(RealtimeChoice, backend, preset) || AsrProviderMatches(TranscribeChoice, backend, preset);

    private static bool AsrProviderMatches(string? choice, string backend, string? preset) =>
        AppSettings.AsrChoiceRemoteBackend(choice) == backend &&
        (backend != AsrBackends.OpenAi || AppSettings.AsrChoiceOpenAiPreset(choice) == preset);

    /// Removes the provider and resets dependent scene choices after saving.
    internal bool TryDeleteAsrProvider(string backend, string? preset)
    {
        if (AsrBusy || loading is { IsCompleted: false }) return false;
        var next = Settings.CopyForAsrEdit();
        var keys = new HashSet<string>();
        var resetLive = AsrProviderMatches(RealtimeChoice, backend, preset);
        var resetFile = AsrProviderMatches(TranscribeChoice, backend, preset);
        var resetLoaded = AsrProviderMatches(loadedRealtimeChoice, backend, preset);
        var fallback = AppSettings.LocalAsrChoice(AsrModel.SenseVoice);

        void ClearProvider(AppSettings target)
        {
            if (resetLive) target.AsrRealtimeChoice = fallback;
            if (resetFile) target.AsrTranscribeChoice = fallback;
            if (resetLive) target.SyncWindowsLocalAsrPreference();
            target.WindowsAsrCredentials = target.WindowsAsrCredentials == null ? new() : new(target.WindowsAsrCredentials);
            if (backend == AsrBackends.OpenAi && preset != null)
            {
                target.WindowsOpenAiSlots = target.WindowsOpenAiSlots == null ? new() : new(target.WindowsOpenAiSlots);
                if (target.WindowsOpenAiSlots.Remove(preset, out var slot) && slot.Credential != null) keys.Add(slot.Credential.KeyId);
                if (target.SelectedOpenAiPreset() == preset) target.WindowsOpenAiPreset = RemoteAsrPresets.Custom;
                if (target.WindowsOpenAiSlots.Count != 0) return; // OpenAI-compatible presets share the existing timeout.
            }
            else
            {
                if (target.WindowsAsrCredentials.Remove(backend, out var binding)) keys.Add(binding.KeyId);
                ConfigureAsr(target, DescribeCloudAsrRoute(new AppSettings(), backend), null, selectOpenAiPreset: false);
            }
            target.WindowsAsrTimeouts = target.WindowsAsrTimeouts == null ? new() : new(target.WindowsAsrTimeouts);
            target.WindowsAsrTimeouts.Remove(backend);
        }

        ClearProvider(next);
        if (!next.TrySave()) return false;
        ClearProvider(Settings);
        foreach (var key in keys) AIKey.RemoveRetiredCredential(key, ActiveAsrKeyIds(Settings));
        if (resetLoaded) UnloadEngines();
        if (resetLive || resetLoaded) RefreshRealtimeWhenIdle();
        NotifyAsrConfigurationState();
        return true;
    }

    private static IEnumerable<string> ActiveAsrKeyIds(AppSettings settings) =>
        (settings.WindowsAsrCredentials?.Values.Select(binding => binding.KeyId) ?? [])
        .Concat(settings.WindowsOpenAiSlots?.Values.Select(slot => slot.Credential).OfType<AppSettings.AsrCredentialBinding>()
            .Select(binding => binding.KeyId) ?? [])
        .Append(RemoteAsrSettings.KeyId);

    /// Saves credentials before publishing their settings, then removes the superseded binding if unused.
    internal bool TrySaveAsrProvider(CloudAsrRoute route, string? typedKey, bool selectOpenAiPreset = false)
    {
        if (!AsrBackends.Remote.Contains(route.Backend) || route.CredentialDestination == null) return false;
        var key = string.IsNullOrWhiteSpace(typedKey) ? ReadBoundKey(Settings, route) : typedKey;
        if (key == null && !route.AllowsAnonymous || route.Backend == AsrBackends.OpenAi && string.IsNullOrWhiteSpace(route.Model)) return false;
        var id = !string.IsNullOrWhiteSpace(typedKey) || route.AllowsAnonymous && key == null ? $"asr-{route.Backend}-{Guid.NewGuid():N}" : null;
        if (!string.IsNullOrWhiteSpace(typedKey) && !AIKey.Save(id!, typedKey)) return false;
        var previousId = route.Backend == AsrBackends.OpenAi
            ? Settings.WindowsOpenAiSlots?.GetValueOrDefault(route.OpenAiSlot)?.Credential?.KeyId
            : Settings.WindowsAsrCredentials?.GetValueOrDefault(route.Backend)?.KeyId;
        var next = Settings.CopyForAsrEdit();
        ConfigureAsr(next, route, id, selectOpenAiPreset);
        if (!next.TrySave())
        {
            if (id != null) AIKey.Remove(id);
            return false;
        }
        ConfigureAsr(Settings, route, id, selectOpenAiPreset);
        if (id != null) AIKey.RemoveRetiredCredential(previousId, ActiveAsrKeyIds(Settings));
        if (AppSettings.AsrChoiceRemoteBackend(RealtimeChoice) == route.Backend
            && (route.Backend != AsrBackends.OpenAi || AppSettings.AsrChoiceOpenAiPreset(RealtimeChoice) == route.OpenAiSlot))
        {
            refreshRealtime = true;
            RefreshRealtimeWhenIdle();
        }
        NotifyAsrConfigurationState();
        return true;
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

    private static void ConfigureAsr(AppSettings settings, CloudAsrRoute route, string? newId, bool selectOpenAiPreset = true)
    {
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
                }
                break;
        }
    }

    /// Requests a reload while no recognition is active.
    internal Task<bool> ReloadAsr()
    {
        if (AsrBusy) return Task.FromResult(false);
        refreshRealtime = true;
        return ModelsReady ? EnsureRealtimeEngines() : Task.FromResult(true);
    }
}
