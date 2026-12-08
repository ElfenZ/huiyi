using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    private string? loadedRealtimeChoice, loadingRealtimeChoice;
    private AsrModel? loadedLocalModel;
    private CloudAsrRoute? loadedCloudAsrRoute;
    private bool refreshRealtime;

    public string RealtimeChoice => Settings.RealtimeAsrChoice();
    public string TranscribeChoice => Settings.TranscribeAsrChoice();
    public string EffectiveRealtimeChoice => loadedRealtimeChoice ?? RealtimeChoice;

    internal CloudAsrRoute? LoadedCloudAsrRoute => loadedCloudAsrRoute;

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

    public bool IsAsrChoiceReady(string choice)
    {
        if (AppSettings.AsrChoiceLocalModel(choice) is { } local) return Models.IsReady(local);
        if (AppSettings.AsrChoiceRemoteBackend(choice) is not { } backend) return false;
        return IsAsrProviderReady(backend);
    }

    internal bool IsAsrProviderReady(string backend, string? presetId = null)
    {
        var route = DescribeCloudAsrRoute(Settings, backend, presetId);
        return route.CredentialDestination != null
            && (backend != AsrBackends.OpenAi || !string.IsNullOrWhiteSpace(route.Model))
            && (ReadBoundKey(Settings, route) != null || route.AllowsAnonymous &&
                (Settings.WindowsOpenAiSlots == null || Settings.WindowsOpenAiSlots.GetValueOrDefault(route.OpenAiSlot)?.Credential?.Destination == route.CredentialDestination));
    }

    public bool TrySetTranscribeChoice(string choice)
    {
        if (!IsAsrChoiceReady(choice)) return false;
        var copy = Settings.CopyForAsrEdit();
        copy.AsrTranscribeChoice = choice;
        if (!copy.TrySave()) return false;
        Settings.AsrTranscribeChoice = choice;
        NotifyAsrConfigurationState();
        return true;
    }

    public bool TrySetRealtimeChoice(string choice, bool initializeTranscription = false)
    {
        if (!IsAsrChoiceReady(choice)) return false;
        var copy = Settings.CopyForAsrEdit();
        copy.AsrTranscribeChoice ??= initializeTranscription ? choice : TranscribeChoice;
        copy.AsrRealtimeChoice = choice;
        if (!copy.TrySave()) return false;
        Settings.AsrTranscribeChoice = copy.AsrTranscribeChoice;
        Settings.AsrRealtimeChoice = choice;
        Settings.SyncLegacyWindowsAsr();
        NotifyAsrConfigurationState();
        RefreshRealtimeWhenIdle();
        return true;
    }

    internal bool TrySelectOpenAiPreset(string presetId)
    {
        if (applyingWindowsAsr || Settings.WindowsOpenAiSlots?.GetValueOrDefault(presetId) == null) return false;
        var route = DescribeCloudAsrRoute(Settings, AsrBackends.OpenAi, presetId);
        if (route.CredentialDestination == null || string.IsNullOrWhiteSpace(route.Model)
            || !route.AllowsAnonymous && ReadBoundKey(Settings, route) == null) return false;
        var next = Settings.CopyForAsrEdit();
        next.WindowsOpenAiPreset = presetId;
        if (!next.TrySave()) return false;
        Settings.WindowsOpenAiPreset = presetId;
        if (AppSettings.AsrChoiceRemoteBackend(RealtimeChoice) == AsrBackends.OpenAi)
        {
            refreshRealtime = true;
            RefreshRealtimeWhenIdle();
        }
        NotifyAsrConfigurationState();
        return true;
    }

    private void RefreshRealtimeWhenIdle()
    {
        if (AsrBusy || loadingRealtimeChoice != null || loading is { IsCompleted: false } || (loadedRealtimeChoice == RealtimeChoice && !refreshRealtime)) return;
        _ = EnsureRealtimeEngines(RealtimeChoice);
    }

    private async Task<bool> EnsureRealtimeEngines(string choice)
    {
        if (loading is { IsCompleted: false } pending)
        {
            try { await pending; } catch { }
        }
        if (MeetingsUseChoice()) return true;
        if (AsrBusy || !IsAsrChoiceReady(choice)) return false;
        if (!Models.IsVadReady) return false;
        var loadingDefault = choice == RealtimeChoice;
        UnloadEngines();
        refreshRealtime = false;
        loadingRealtimeChoice = choice;
        loading = Task.Run(() => LoadRealtimeEngines(choice));
        try { await loading; return MeetingsUseChoice(); }
        catch (Exception e)
        {
            Log.Debug($"asr: recognizer load failed ({e.GetType().Name})");
            return false;
        }
        finally
        {
            loadingRealtimeChoice = null;
            if (loadingDefault && (choice != RealtimeChoice || refreshRealtime)) RefreshRealtimeWhenIdle();
            NotifyAsrConfigurationState();
        }

        bool MeetingsUseChoice() => Meeting != null && loadedRealtimeChoice == choice && (!refreshRealtime || AsrBusy);
    }
}
