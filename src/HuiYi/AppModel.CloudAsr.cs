using HuiYi.Localization;
using HuiYi.Speak;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    public string ActiveAsrBackend => AsrBackends.Normalize(Settings.AsrBackend);
    internal bool AsrBusy => LiveAsrBusy || Volatile.Read(ref transcribing) != 0;
    private bool LiveAsrBusy => IsListening || Speak?.Status is not (null or SpeakEngine.State.Idle);

    internal static string AsrBackendName(string backend) => backend switch
    {
        AsrBackends.Soniox => "Soniox",
        AsrBackends.ElevenLabs => "ElevenLabs",
        AsrBackends.Volc => L.T("豆包语音"),
        AsrBackends.DashScope => L.T("阿里云百炼"),
        AsrBackends.OpenAi => L.T("OpenAI 兼容"),
        _ => L.T("本机识别"),
    };

    private Recognizer LoadLocal(AsrModel model, string? language) =>
        new(Models, threads: AppSettings.ClampAsrThreads(Settings.AsrThreads), model: model,
            language: AsrModels.IsQwen(model) ? null : language)
        {
            Fix = FixAsrText,
            Hotwords = () => Settings.GlossaryOn ? Glossary.ActiveTerms(Glossary.CurrentTemplate()).Select(t => t.Text) : [],
        };

    private (string Text, IReadOnlyList<TermFix> Fixes) FixAsrText(string text) =>
        Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, []);

    private (ISpeechRecognizer Active, Recognizer? Local) LoadRecognizer(AsrModel asrModel, string? asrLang)
    {
        var backend = ActiveAsrBackend;
        if (backend == AsrBackends.Local)
        {
            var local = LoadLocal(asrModel, asrLang);
            return (local, local);
        }

        // This fallback belongs to the live backend (failover, echo and default local rechecks).
        Recognizer? fallback = null;
        var ready = AsrModels.All.Select(m => m.Model).Where(m => !AsrModels.IsQwen(m))
            .Prepend(asrModel).Distinct().Where(Models.IsAsrReady).ToList();
        if (ready.Count > 0)
        {
            try { fallback = LoadLocal(ready[0], asrLang); }
            catch (Exception e) { Log.Debug($"asr: local fallback load failed ({e.GetType().Name})"); }
        }

        void Failed(bool hasFallback) => Ui(() => Toast?.Invoke(hasFallback
            ? L.T("云识别暂不可用，已改用本机识别这一句。")
            : L.T("云识别暂不可用，且没有可用的本机模型。请检查设置或网络。")));

        CloudSpeechRecognizer active = backend switch
        {
            AsrBackends.Soniox => new SonioxRecognizer(AIKey.Read(SonioxRecognizer.KeyId) ?? "", Settings.SonioxAsrModel,
                Settings.SonioxAsrLanguage, Context, fallback, Failed) { Fix = FixAsrText },
            AsrBackends.ElevenLabs => new ElevenLabsRecognizer(AIKey.Read(ElevenLabsRecognizer.KeyId) ?? "", Settings.ElevenLabsAsrModel,
                Settings.ElevenLabsAsrLanguage, ActiveAsrTerms, fallback, Failed) { Fix = FixAsrText },
            AsrBackends.Volc => new VolcSpeechRecognizer(AIKey.Read(VolcSpeechRecognizer.KeyId) ?? "", Settings.VolcAsrLanguage,
                ActiveAsrTerms, fallback, Failed) { Fix = FixAsrText },
            AsrBackends.DashScope => new DashScopeSpeechRecognizer(Settings.DashScopeAsrWorkspace, Settings.DashScopeAsrRegion,
                AIKey.Read(DashScopeSpeechRecognizer.KeyId) ?? "", Settings.DashScopeAsrLanguage, ActiveAsrTerms, fallback, Failed)
                { Fix = FixAsrText },
            _ => new OpenAiSpeechRecognizer(Settings.OpenAiAsrBaseUrl, AIKey.Read(OpenAiSpeechRecognizer.KeyId) ?? "",
                Settings.OpenAiAsrModel, Settings.OpenAiAsrLanguage, fallback, Failed) { Fix = FixAsrText },
        };
        return (active, fallback);
    }

    private IEnumerable<string> ActiveAsrTerms() => Settings.GlossaryOn
        ? Glossary.ActiveTerms(Glossary.CurrentTemplate()).Select(term => term.Text)
        : [];

    private SonioxContext? Context()
    {
        if (!Settings.GlossaryOn) return null;
        string? target = Settings.TranslationOn
            ? Settings.Target == "auto" ? Languages.FollowSystemTarget(Settings.SonioxAsrLanguage, SystemLanguages()) : Settings.Target
            : null;
        return SonioxContext.Build(Glossary, Glossary.CurrentTemplate(), target);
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
