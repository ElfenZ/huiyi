using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public sealed partial class AppModel
{
    private string? loadedRealtimeChoice, loadingRealtimeChoice;
    private CloudAsrRoute? loadedCloudAsrRoute;
    private bool refreshRealtime;

    public string RealtimeChoice => Settings.RealtimeAsrChoice();
    public string TranscribeChoice => Settings.TranscribeAsrChoice();

    /// Offers the old single-service configuration only when the user picks it in the import list,
    /// without changing either scene default or silently replacing an unavailable local model.
    internal const string LegacyImportAsrChoice = AsrModelPolicy.LegacyImportChoice;

    /// Keeps the saved transcription choice, including a missing local retired model, so the
    /// import window shows the missing-model hint instead of jumping to an old remote service.
    internal string ImportAsrChoice => TranscribeChoice;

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

    /// Checks a selected model, including the old remote configuration exposed by the import picker.
    /// File scenes admit an already-installed retired local 1.7B; realtime never does.
    public bool IsAsrChoiceReady(string choice, AsrScene scene)
    {
        if (choice == LegacyImportAsrChoice) return scene == AsrScene.Transcribe && Settings.RemoteAsr.IsConfigured();
        if (AppSettings.AsrChoiceLocalModel(choice) is { } local)
            return AsrModelPolicy.IsLocalReady(local, scene, Models.IsReady, Models.IsAsrReady);
        if (AppSettings.AsrChoiceRemoteBackend(choice) is not { } backend) return false;
        // A live protocol setup has its own address and key, whichever way it segments; a missing file key must not block it.
        if (scene == AsrScene.Realtime && LiveProfile(choice) is { } live) return live.IsReady();
        return IsAsrProviderReady(backend, AppSettings.AsrChoiceOpenAiPreset(choice));
    }

    /// A live address saved for a service that has no file configuration.
    internal bool HasLiveOnlyConfiguration(string id) => AsrLiveSettings.Offers(id)
        && Settings.RealtimeAsrProfiles?.ContainsKey(AsrLiveSettings.ChoiceOf(id)) == true;

    /// The live protocol profile of a remote choice, else null (local model or file-style recognition).
    internal RealtimeAsrProfile? LiveProfile(string choice)
    {
        if (AppSettings.AsrChoiceRemoteBackend(choice) == null) return null;
        var profile = Settings.GetRealtimeAsrProfile(choice);
        return profile.Protocol != RealtimeAsrProtocol.FileOrLocal ? profile : null;
    }

    /// Explains why a saved retired local 1.7B choice is unavailable in `scene`, with the 0.6B
    /// recommendation; null when the choice is usable or unrelated to the retired model.
    public string? RetiredAsrHintMessage(string? choice, AsrScene scene) => AsrModelPolicy.IsRetiredLocalChoice(choice)
        ? AsrModelPolicy.HintMessage(choice, scene, Models.IsAsrReady(AsrModel.Qwen3Asr17B), Models.IsReady(AsrModel.Qwen3Asr06B))
        : null;

    internal bool IsAsrProviderReady(string backend, string? presetId = null)
    {
        var route = DescribeCloudAsrRoute(Settings, backend, presetId);
        if (route.CredentialDestination == null) return false;
        if (backend == AsrBackends.OpenAi)
            return !string.IsNullOrWhiteSpace(route.Model)
                && (ReadBoundKey(Settings, route) != null || route.AllowsAnonymous &&
                    (Settings.WindowsOpenAiSlots == null || Settings.WindowsOpenAiSlots.GetValueOrDefault(route.OpenAiSlot)?.Credential?.Destination == route.CredentialDestination));
        // A self-hosted service may be anonymous: a saved valid address, a model and a language it
        // takes are what make it ready, and a key is only one way to reach it. The saved address is
        // compared by the endpoint it resolves to, so root, /v1 and the full endpoint all count.
        if (backend == AsrBackends.QwenAligner)
            return !string.IsNullOrWhiteSpace(route.Model)
                && QwenAlignerRecognizer.ValidLanguage(route.Language)
                && (ReadBoundKey(Settings, route) != null
                    || route.AllowsAnonymous && route.CredentialDestination != null && Settings.QwenAlignerAsrBaseUrl == route.Address);
        return ReadBoundKey(Settings, route) != null;
    }

    public bool TrySetTranscribeChoice(string choice)
    {
        choice = Settings.ResolveAsrChoice(choice);
        if (!IsAsrChoiceReady(choice, AsrScene.Transcribe)) return false;
        var copy = Settings.CopyForAsrEdit();
        copy.AsrTranscribeChoice = choice;
        if (!copy.TrySave()) return false;
        Settings.AsrTranscribeChoice = choice;
        NotifyAsrConfigurationState();
        return true;
    }

    public bool TrySetRealtimeChoice(string choice, bool initializeTranscription = false)
    {
        choice = Settings.ResolveAsrChoice(choice);
        if (!IsAsrChoiceReady(choice, AsrScene.Realtime)) return false;
        var copy = Settings.CopyForAsrEdit();
        copy.AsrTranscribeChoice ??= initializeTranscription ? choice : TranscribeChoice;
        copy.AsrRealtimeChoice = choice;
        // Changing the default is an explicit pick too: it replaces the model remembered from last time.
        if (copy.LastNewMeeting is { } last) copy.LastNewMeeting = last with { AsrChoice = choice };
        if (!copy.TrySave()) return false;
        Settings.AsrTranscribeChoice = copy.AsrTranscribeChoice;
        Settings.AsrRealtimeChoice = choice;
        Settings.LastNewMeeting = copy.LastNewMeeting;
        nextModel = null;
        Settings.SyncLegacyWindowsAsr();
        NotifyAsrConfigurationState();
        RefreshRealtimeWhenIdle();
        return true;
    }

    /// Saves one model's live setup on a copy first, then publishes it and reloads recognition when idle.
    internal bool TrySetRealtimeAsrProfile(string choice, RealtimeAsrProfile profile)
    {
        // A meeting that is starting already decided where its audio goes.
        if (IsStartingMeeting) return false;
        var previousKey = DedicatedLiveKey(Settings.GetRealtimeAsrProfile(choice));
        var copy = Settings.CopyForAsrEdit();
        if (!copy.SetRealtimeAsrProfile(choice, profile) || !copy.TrySave()) return false;
        Settings.RealtimeAsrProfiles = copy.RealtimeAsrProfiles;
        Settings.RealtimeAsrModes = copy.RealtimeAsrModes;
        // A replaced or abandoned live key is removed only after the new setup is on disk, and only if unused.
        if (previousKey != null && !LiveKeyInUse(previousKey)) AIKey.Remove(previousKey);
        if (Settings.ResolveAsrChoice(choice) == RealtimeChoice)
        {
            refreshRealtime = true;
            RefreshRealtimeWhenIdle();
        }
        NotifyAsrConfigurationState();
        return true;
    }

    /// The key id saved for this live setup alone (never a key shared with file transcription).
    private static string? DedicatedLiveKey(RealtimeAsrProfile profile) =>
        profile.Credential?.KeyId is { } id && id.StartsWith("asr-realtime-", StringComparison.Ordinal) ? id : null;

    private bool LiveKeyInUse(string keyId) => Settings.RealtimeAsrProfiles?.Values.Any(p => p.Credential?.KeyId == keyId) == true
        || Settings.WindowsAsrCredentials?.Values.Any(b => b.KeyId == keyId) == true
        || Settings.WindowsOpenAiSlots?.Values.Any(o => o.Credential?.KeyId == keyId) == true;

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
        NotifyAsrConfigurationState();
        return true;
    }

    private string? lastRefreshSkip;

    private void RefreshRealtimeWhenIdle()
    {
        if (shuttingDown || loadedRealtimeChoice == RealtimeChoice && !refreshRealtime) return;
        if (AsrBusy || loadingRealtimeChoice != null || loading is { IsCompleted: false })
        {
            // A model change that does nothing must leave a trace; said once per reason, not per state change.
            var why = $"{RealtimeChoice}: {BusyReason()}, loading={loadingRealtimeChoice ?? "-"}";
            if (why != lastRefreshSkip) Log.Debug($"asr: model change waits, recognizer busy ({why})");
            lastRefreshSkip = why;
            return;
        }
        lastRefreshSkip = null;
        _ = EnsureRealtimeEngines();
    }

    private string BusyReason() =>
        $"listening={IsListening}, redoing={Meeting?.IsRedoing == true}, transcribing={Volatile.Read(ref transcribing) != 0}, applying={applyingWindowsAsr}, live={LiveAsrBusy}";

    // A failed capture can leave a one-meeting route loaded even though it was never the saved
    // realtime default. Compare the actual engine's route, including the in-memory credential.
    private bool LoadedRealtimeRouteIsCurrent()
    {
        if (asrEngines?.Route is not { } loaded) return true;
        var current = CaptureCloudAsrRoute(Settings, loaded.Backend, loaded.PresetId);
        return (loaded with { ConfirmedKey = null }) == (current with { ConfirmedKey = null })
            && string.Equals(loaded.ConfirmedKey?.Invoke(), current.ConfirmedKey?.Invoke(), StringComparison.Ordinal);
    }

    private async Task<bool> EnsureRealtimeEngines(string? requested = null, bool reportLoadFailure = true)
    {
        while (true)
        {
            Task attempt;
            string choice;
            bool owner;
            lock (transcribeGate)
            {
                if (shuttingDown) return false;
                choice = requested ?? RealtimeChoice;
                if (loading is { } pending)
                {
                    Log.Debug($"asr: waiting for the recognizer load already running ({loadingRealtimeChoice ?? "-"})");
                    attempt = pending;
                    owner = false;
                }
                else
                {
                    if (Meeting != null && loadedRealtimeChoice == choice && (!refreshRealtime || AsrBusy)
                        && LoadedRealtimeRouteIsCurrent()) return true;
                    if (AsrBusy || !IsAsrChoiceReady(choice, AsrScene.Realtime) || !Models.IsVadReady)
                    {
                        Log.Debug($"asr: recognizer not loaded for {choice}: busy={AsrBusy} ({BusyReason()}), ready={IsAsrChoiceReady(choice, AsrScene.Realtime)}, vad={Models.IsVadReady}");
                        return false;
                    }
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
                    if (reportLoadFailure) Say(L.T("识别模型加载失败"));
                    return false;
                }
            }
        }
    }

    private async Task LoadRealtimeEngines(string choice)
    {
        // Keep publication on the dispatcher and yield until the shared task has been recorded.
        await Task.Yield();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Log.Debug($"asr: loading recognizer {choice}");
        // A load that never returns blocks every later start and model change: say so while it hangs.
        var stalled = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(20), stalled.Token).ContinueWith(
            t => { if (!t.IsCanceled) Log.Debug($"asr: recognizer {choice} still loading after 20 s"); }, TaskScheduler.Default);
        try
        {
            var backend = AppSettings.AsrChoiceRemoteBackend(choice);
            var route = backend == null ? null : CaptureCloudAsrRoute(Settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice));
            var candidate = await Task.Run(() => PrepareEngines(route, choice));
            lock (transcribeGate)
            {
                if (shuttingDown)
                {
                    candidate.Dispose();
                    return;
                }
                UnloadEngines();
                InstallEngines(candidate);
            }
            Log.Debug($"asr: recognizer {choice} loaded in {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception e)
        {
            Log.Debug($"asr: recognizer {choice} failed to load after {watch.ElapsedMilliseconds} ms ({e.GetType().Name})");
            throw;
        }
        finally
        {
            stalled.Cancel();
            stalled.Dispose();
            lock (transcribeGate)
            {
                loading = null;
                loadingRealtimeChoice = null;
            }
            NotifyAsrConfigurationState();
        }
    }
}
