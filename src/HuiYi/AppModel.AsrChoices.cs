using HuiYi.Speech;
using HuiYi.Localization;

namespace HuiYi.App;

public sealed partial class AppModel
{
    private string? loadedRealtimeChoice, loadingRealtimeChoice;
    private AsrModel? loadedLocalModel;
    private CloudAsrRoute? loadedCloudAsrRoute;
    private bool refreshRealtime;

    /// Configured model for future live recognition.
    public string RealtimeChoice => Settings.RealtimeAsrChoice();
    /// Configured model for importing and transcribing files.
    public string TranscribeChoice => Settings.TranscribeAsrChoice();
    /// Offers the original remote service when the preferred file model is unavailable.
    internal string ImportAsrChoice => !IsAsrChoiceReady(TranscribeChoice) && Settings.RemoteAsr.IsConfigured()
        ? AppSettings.ExistingRemoteAsrChoice : TranscribeChoice;

    /// Currently loaded live model, if an engine is already running.
    public string EffectiveRealtimeChoice => loadedRealtimeChoice ?? RealtimeChoice;

    /// Cloud route associated with the currently loaded engine.
    internal CloudAsrRoute? LoadedCloudAsrRoute => loadedCloudAsrRoute;

    /// Changes fallback policy after persisting it.
    internal bool TrySetAsrFallback(bool enabled)
    {
        var copy = Settings.CopyForAsrEdit();
        copy.WindowsAsrFallback = enabled;
        if (!copy.TrySave()) return false;
        Settings.WindowsAsrFallback = enabled;
        if (AppSettings.AsrChoiceRemoteBackend(RealtimeChoice) != null)
        {
            refreshRealtime = true;
            RefreshRealtimeWhenIdle();
        }
        NotifyAsrConfigurationState();
        return true;
    }

    /// Checks whether the chosen local model or remote service can be used.
    public bool IsAsrChoiceReady(string choice)
    {
        if (choice == AppSettings.ExistingRemoteAsrChoice) return Settings.RemoteAsr.IsConfigured();
        if (AppSettings.AsrChoiceLocalModel(choice) is { } local) return Models.IsReady(local);
        if (AppSettings.AsrChoiceRemoteBackend(choice) is not { } backend) return false;
        return IsAsrProviderReady(backend, AppSettings.AsrChoiceOpenAiPreset(choice));
    }

    internal bool IsAsrProviderReady(string backend, string? presetId = null)
    {
        var route = DescribeCloudAsrRoute(Settings, backend, presetId);
        return route.CredentialDestination != null
            && (backend != AsrBackends.OpenAi || !string.IsNullOrWhiteSpace(route.Model))
            && (ReadBoundKey(Settings, route) != null || route.AllowsAnonymous &&
                (Settings.WindowsOpenAiSlots == null || Settings.WindowsOpenAiSlots.GetValueOrDefault(route.OpenAiSlot)?.Credential?.Destination == route.CredentialDestination));
    }

    /// Persists the default for file recognition without changing the live engine.
    public bool TrySetTranscribeChoice(string choice)
    {
        choice = Settings.ResolveAsrChoice(choice);
        if (!IsAsrChoiceReady(choice)) return false;
        var copy = Settings.CopyForAsrEdit();
        copy.AsrTranscribeChoice = choice;
        if (!copy.TrySave()) return false;
        Settings.AsrTranscribeChoice = choice;
        NotifyAsrConfigurationState();
        return true;
    }

    /// Persists the new live default and refreshes the engine when idle.
    public bool TrySetRealtimeChoice(string choice, bool initializeTranscription = false)
    {
        choice = Settings.ResolveAsrChoice(choice);
        if (!IsAsrChoiceReady(choice)) return false;
        var copy = Settings.CopyForAsrEdit();
        copy.AsrTranscribeChoice ??= initializeTranscription ? choice : TranscribeChoice;
        copy.AsrRealtimeChoice = choice;
        if (!copy.TrySave()) return false;
        Settings.AsrTranscribeChoice = copy.AsrTranscribeChoice;
        Settings.AsrRealtimeChoice = choice;
        Settings.SyncWindowsLocalAsrPreference();
        NotifyAsrConfigurationState();
        RefreshRealtimeWhenIdle();
        return true;
    }

    /// Selects a saved OpenAI-compatible route with a usable credential.
    internal bool TrySelectOpenAiPreset(string presetId)
    {
        if (Settings.WindowsOpenAiSlots?.GetValueOrDefault(presetId) == null) return false;
        var route = DescribeCloudAsrRoute(Settings, AsrBackends.OpenAi, presetId);
        if (route.CredentialDestination == null || string.IsNullOrWhiteSpace(route.Model)
            || !route.AllowsAnonymous && ReadBoundKey(Settings, route) == null) return false;
        var next = Settings.CopyForAsrEdit();
        next.WindowsOpenAiPreset = presetId;
        if (!next.TrySave()) return false;
        Settings.WindowsOpenAiPreset = presetId;
        NotifyAsrConfigurationState();
        return true;
    }

    private void RefreshRealtimeWhenIdle()
    {
        if (AsrBusy || loadingRealtimeChoice != null || loading is { IsCompleted: false } || (loadedRealtimeChoice == RealtimeChoice && !refreshRealtime)) return;
        _ = EnsureRealtimeEngines();
    }

    private async Task<bool> EnsureRealtimeEngines(string? requested = null)
    {
        while (true)
        {
            Task attempt;
            string choice;
            bool owner;
            lock (transcribeGate)
            {
                choice = requested ?? RealtimeChoice;
                if (loading is { } pending) { attempt = pending; owner = false; }
                else
                {
                    if (Meeting != null && loadedRealtimeChoice == choice && (!refreshRealtime || AsrBusy)) return true;
                    if (AsrBusy || !IsAsrChoiceReady(choice) || !Models.IsVadReady) return false;
                    refreshRealtime = false;
                    loadingRealtimeChoice = choice;
                    attempt = loading = LoadRealtimeEngines(choice);
                    owner = true;
                }
            }
            try { await attempt; }
            catch (Exception e)
            {
                Log.Debug($"asr: waiting recognizer load failed ({e.GetType().Name})");
                if (owner)
                {
                    Say(L.T("识别模型加载失败"));
                    return false;
                }
            }
        }
    }

    private async Task LoadRealtimeEngines(string choice)
    {
        // Keep publication on the dispatcher and yield until the shared task has been recorded.
        await Task.Yield();
        try
        {
            var backend = AppSettings.AsrChoiceRemoteBackend(choice);
            var route = backend == null ? null : CaptureCloudAsrRoute(Settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice));
            var candidate = await Task.Run(() => PrepareEngines(route, choice));
            lock (transcribeGate)
            {
                UnloadEngines();
                InstallEngines(candidate);
            }
        }
        finally
        {
            lock (transcribeGate)
            {
                loading = null;
                loadingRealtimeChoice = null;
            }
            NotifyAsrConfigurationState();
        }
    }
}
