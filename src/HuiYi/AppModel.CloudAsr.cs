using HuiYi.Localization;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    public string ActiveAsrBackend => AsrBackends.Normalize(Settings.AsrBackend);
    private volatile bool applyingWindowsAsr;
    internal bool AsrBusy => applyingWindowsAsr || LiveAsrBusy || Meeting?.IsRedoing == true || Volatile.Read(ref transcribing) != 0;
    private bool LiveAsrBusy => IsListening || Speak?.Status is not (null or SpeakEngine.State.Idle);

    internal static string AsrBackendName(string backend) => backend switch
    {
        AsrBackends.DeepSeek => "DeepSeek ASR",
        AsrBackends.Soniox => "Soniox",
        AsrBackends.ElevenLabs => "ElevenLabs",
        AsrBackends.Volc => L.T("豆包语音"),
        AsrBackends.DashScope => L.T("阿里云百炼"),
        AsrBackends.OpenAi => L.T("OpenAI 兼容"),
        _ => L.T("本机识别"),
    };

    private Recognizer LoadLocal(AsrModel model, string? language) =>
        new(Models, threads: AppSettings.ClampAsrThreads(Settings.AsrThreads), model: model,
            language: AsrModels.IsQwen(model) ? null : language);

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
        var terms = Glossary.ActiveTerms(context.Template, context.Project);
        if (freeze)
        {
            var fixer = new TermFixer(terms);
            return new(terms, fixer.Fix, target);
        }
        return new(terms, text => Glossary.FixWithDetails(text, context.Template, context.Project), target);
    }

    internal SpeechVocabulary CaptureRecordingVocabulary(string id, MediaRecognitionRoute route) =>
        Vocabulary(GlossaryFor(id), route.Cloud is { } cloud ? cloud.Language : route.LocalLanguage, freeze: true);

    internal sealed record CloudAsrRoute(string Backend, string? Language, string Model = "", string Address = "", string Region = "")
    {
        // Kept only in the confirmed in-memory route; never serialized or formatted by the record.
        internal Func<string?>? ConfirmedKey { get; init; }
        internal bool AutoFallback { get; init; }
        internal TimeSpan? Timeout { get; init; }
        internal bool AllowsAnonymous => Backend == AsrBackends.OpenAi && OpenAiPreset(Address).Id == RemoteAsrPresets.Custom;

        internal string ModelLabel => Backend switch
        {
            AsrBackends.DeepSeek => "DeepSeek ASR",
            AsrBackends.Volc => "bigmodel",
            AsrBackends.DashScope => DashScopeSpeechRecognizer.DefaultModel,
            AsrBackends.Soniox when string.IsNullOrWhiteSpace(Model) => SonioxRecognizer.DefaultModel,
            AsrBackends.ElevenLabs when string.IsNullOrWhiteSpace(Model) => ElevenLabsRecognizer.DefaultModel,
            _ => Model,
        };

        internal string? CredentialDestination => Backend switch
        {
            AsrBackends.DeepSeek => DeepSeekSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Soniox => SonioxRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.ElevenLabs => ElevenLabsRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.Volc => VolcSpeechRecognizer.Endpoint.AbsoluteUri,
            AsrBackends.DashScope => DashScopeSpeechRecognizer.WorkspaceEndpoint(Address.ToLowerInvariant(), Region)?.AbsoluteUri,
            AsrBackends.OpenAi when OpenAiSpeechRecognizer.TryBaseUrl(Address, out var url) => url + "/audio/transcriptions",
            _ => null,
        };

        internal string Destination => CredentialDestination is { } endpoint
            ? $"{AsrBackendName(Backend)} ({endpoint})" : AsrBackendName(Backend);
    }

    private static CloudAsrRoute CaptureCloudAsrRoute(AppSettings settings, string backend)
    {
        var route = DescribeCloudAsrRoute(settings, backend);
        var key = ReadBoundKey(settings, route);
        return route with
        {
            ConfirmedKey = () => key,
            AutoFallback = settings.WindowsAsrFallback,
            Timeout = settings.WindowsAsrTimeoutSeconds == 0 ? null : TimeSpan.FromSeconds(Math.Clamp(settings.WindowsAsrTimeoutSeconds, 5, 60)),
        };
    }

    internal static CloudAsrRoute DescribeCloudAsrRoute(AppSettings settings, string backend) => backend switch
    {
        AsrBackends.DeepSeek => new(backend, settings.DeepSeekAsrLanguage),
        AsrBackends.Soniox => new(backend, settings.SonioxAsrLanguage, settings.SonioxAsrModel),
        AsrBackends.ElevenLabs => new(backend, settings.ElevenLabsAsrLanguage, settings.ElevenLabsAsrModel),
        AsrBackends.Volc => new(backend, settings.VolcAsrLanguage),
        AsrBackends.DashScope => new(backend, settings.DashScopeAsrLanguage, Address: settings.DashScopeAsrWorkspace, Region: settings.DashScopeAsrRegion),
        AsrBackends.OpenAi => new(backend, settings.OpenAiAsrLanguage, settings.OpenAiAsrModel, settings.OpenAiAsrBaseUrl),
        _ => throw new ArgumentOutOfRangeException(nameof(backend)),
    };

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

    private Recognizer? LoadLocalAsrFallback(AsrModel asrModel, string? asrLang)
    {
        var ready = AsrModels.All.Select(m => m.Model).Where(m => !AsrModels.IsQwen(m))
            .Prepend(asrModel).Distinct().Where(Models.IsAsrReady).ToList();
        if (ready.Count == 0) return null;
        try { return LoadLocal(ready[0], asrLang); }
        catch (Exception e)
        {
            Log.Debug($"asr: local fallback load failed ({e.GetType().Name})");
            return null;
        }
    }

    private void LiveCloudFailed(bool hasFallback) => Ui(() => Toast?.Invoke(hasFallback
        ? L.T("云识别暂不可用，已改用本机识别这一句。")
        : L.T("云识别暂不可用，且没有可用的本机模型。请检查设置或网络。")));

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
            AsrBackends.Volc => new VolcSpeechRecognizer(key, route.Language,
                fallback: fallback, failed: failed, timeout: route.Timeout),
            AsrBackends.DashScope => new DashScopeSpeechRecognizer(route.Address, route.Region,
                key, route.Language, fallback: fallback, failed: failed, timeout: route.Timeout),
            AsrBackends.OpenAi => new OpenAiSpeechRecognizer(route.Address, key,
                route.Model, route.Language, fallback, failed, route.Timeout, route.AllowsAnonymous),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };
    }

    internal static RemoteAsrPreset OpenAiPreset(string? address)
    {
        if (OpenAiSpeechRecognizer.TryBaseUrl(address, out var normalized))
        {
            foreach (var preset in RemoteAsrPresets.All.Where(p => p.Id is not (RemoteAsrPresets.DeepSeek or RemoteAsrPresets.Custom)))
                if (normalized == preset.DefaultBaseUrl) return preset;
        }
        return RemoteAsrPresets.Find(RemoteAsrPresets.Custom);
    }

    internal static string? ReadBoundKey(AppSettings settings, CloudAsrRoute route)
    {
        if (route.CredentialDestination is not { } destination) return null;
        if (settings.WindowsAsrCredentials?.GetValueOrDefault(route.Backend) is { } binding)
            return binding.Destination == destination ? AIKey.Read(binding.KeyId) : null;
        // Legacy keys are eligible only for the unchanged legacy endpoint and provider.
        if (DescribeCloudAsrRoute(settings, route.Backend).CredentialDestination != destination) return null;
        return AIKey.Read(route.Backend switch
        {
            AsrBackends.DeepSeek => DeepSeekSpeechRecognizer.KeyId,
            AsrBackends.Soniox => SonioxRecognizer.KeyId,
            AsrBackends.ElevenLabs => ElevenLabsRecognizer.KeyId,
            AsrBackends.Volc => VolcSpeechRecognizer.KeyId,
            AsrBackends.DashScope => DashScopeSpeechRecognizer.KeyId,
            _ => OpenAiSpeechRecognizer.KeyId,
        });
    }

    internal async Task<bool> ApplyWindowsAsr(CloudAsrRoute? route, string? typedKey, CancellationToken token)
    {
        lock (transcribeGate)
        {
            if (AsrBusy) return false;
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
            next = Settings.CopyForAsrEdit();
            ConfigureAsr(next, route, newId);
            if (!next.TrySave()) return false;
            saved = true;
            ConfigureAsr(Settings, route, newId, next.WindowsAsrCredentials);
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

    private static void ConfigureAsr(AppSettings settings, CloudAsrRoute? route, string? newId,
        Dictionary<string, AppSettings.AsrCredentialBinding>? preparedBindings = null)
    {
        settings.AsrBackend = route?.Backend ?? AsrBackends.Local;
        if (route == null) return;
        if (newId != null)
        {
            if (preparedBindings != null) settings.WindowsAsrCredentials = preparedBindings;
            else
            {
                settings.WindowsAsrCredentials = settings.WindowsAsrCredentials == null ? new() : new(settings.WindowsAsrCredentials);
                settings.WindowsAsrCredentials[route.Backend] = new(newId, route.CredentialDestination!);
            }
        }
        settings.WindowsAsrFallback = route.AutoFallback;
        settings.WindowsAsrTimeoutSeconds = (int)(route.Timeout?.TotalSeconds ?? 0);
        var language = route.Language ?? "auto";
        switch (route.Backend)
        {
            case AsrBackends.DeepSeek: settings.DeepSeekAsrLanguage = language; break;
            case AsrBackends.Soniox: settings.SonioxAsrLanguage = language; settings.SonioxAsrModel = route.Model; break;
            case AsrBackends.ElevenLabs: settings.ElevenLabsAsrLanguage = language; settings.ElevenLabsAsrModel = route.Model; break;
            case AsrBackends.Volc: settings.VolcAsrLanguage = language; break;
            case AsrBackends.DashScope:
                settings.DashScopeAsrLanguage = language;
                settings.DashScopeAsrWorkspace = route.Address;
                settings.DashScopeAsrRegion = route.Region;
                break;
            case AsrBackends.OpenAi:
                settings.OpenAiAsrLanguage = language;
                settings.OpenAiAsrModel = route.Model;
                settings.OpenAiAsrBaseUrl = route.Address;
                break;
        }
    }

    internal async Task<bool> ReloadAsr()
    {
        if (AsrBusy) return false;
        if (loading != null)
        {
            try { await loading; } catch { }
        }
        if (AsrBusy) return false;
        UnloadEngines();
        StateChanged?.Invoke();
        if (!ModelsReady) return true;
        var ok = await EnsureEngines();
        StateChanged?.Invoke();
        return ok;
    }
}
