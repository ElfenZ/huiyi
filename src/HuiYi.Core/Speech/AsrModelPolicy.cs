using HuiYi.Localization;

namespace HuiYi.Speech;

/// Where a recognition model choice is used. The retired local Qwen3-ASR 1.7B is never allowed for
/// realtime recognition or automatic fallback; an already-installed copy remains selectable for
/// file import and re-transcription.
public enum AsrScene
{
    Realtime,
    Transcribe,
}

public enum RetiredModelHint
{
    None,
    UseInstalled06B,
    Download06B,
}

/// Windows policy for the retired local 1.7B, picker choices and automatic fallback.
public static class AsrModelPolicy
{
    /// Offered only when the user opens the legacy-service option themselves, never preselected.
    public const string LegacyImportChoice = "remote:configured";

    public static bool IsOffered(AsrModel model) => model != AsrModel.Qwen3Asr17B;

    /// True only for the local retired model choice. Remote models that happen to be named
    /// "Qwen3-ASR-1.7B" are a different service and are never matched here.
    public static bool IsRetiredLocalChoice(string? choice) =>
        AppSettings.AsrChoiceLocalModel(choice) == AsrModel.Qwen3Asr17B;

    /// The local retired model is ready for file scenes only when its files are installed;
    /// every other local model keeps the existing fully-ready rule.
    public static bool IsLocalReady(AsrModel model, AsrScene scene, Func<AsrModel, bool> isReady,
        Func<AsrModel, bool> isAsrReady) =>
        model == AsrModel.Qwen3Asr17B
            ? scene == AsrScene.Transcribe && isAsrReady(model)
            : isReady(model);

    /// Offered local models for a picker, plus an installed retired model only in file scenes.
    public static IReadOnlyList<AsrModel> LocalChoices(AsrScene scene, Func<AsrModel, bool> isAsrReady) =>
        AsrModels.All.Select(m => m.Model)
            .Where(model => IsOffered(model) || scene == AsrScene.Transcribe && isAsrReady(model))
            .ToArray();

    /// All picker choices before the caller filters them by readiness. Remote services are listed
    /// as-is: a company server whose model is also called "Qwen3-ASR-1.7B" is never filtered out.
    public static IEnumerable<string> CandidateChoices(AsrScene scene, Func<AsrModel, bool> isAsrReady, bool includeLegacy)
    {
        var locals = LocalChoices(scene, isAsrReady).Select(AppSettings.LocalAsrChoice);
        var remotes = AsrBackends.Remote.Where(id => id != AsrBackends.OpenAi).Select(id => AppSettings.RemoteAsrChoice(id))
            .Concat(RemoteAsrPresets.All.Where(p => p.Id != RemoteAsrPresets.DeepSeek)
                .Select(p => AppSettings.RemoteAsrChoice(AsrBackends.OpenAi, p.Id)));
        return locals.Concat(remotes).Concat(includeLegacy ? [LegacyImportChoice] : Array.Empty<string>());
    }

    /// Automatic fallback candidates: exclude scene-disallowed models first, then prefer the
    /// preferred model if it is allowed and ready, otherwise the next ready offered model in
    /// catalog order. Qwen3-ASR 1.7B is never a fallback candidate.
    public static AsrModel? FindFallback(AsrModel preferred, Func<AsrModel, bool> isReady) =>
        LocalChoices(AsrScene.Realtime, isReady)
            .OrderByDescending(model => model == preferred)
            .Where(isReady)
            .Select(model => (AsrModel?)model)
            .FirstOrDefault();

    /// Why an old local 1.7B selection cannot run in a scene, or None when it is usable.
    public static RetiredModelHint HintFor(string? choice, AsrScene scene, bool installed17B, bool installed06B)
    {
        if (!IsRetiredLocalChoice(choice)) return RetiredModelHint.None;
        if (scene == AsrScene.Transcribe && installed17B) return RetiredModelHint.None;
        return installed06B ? RetiredModelHint.UseInstalled06B : RetiredModelHint.Download06B;
    }

    /// User-facing explanation with the 0.6B recommendation for an unavailable local 1.7B choice.
    public static string? HintMessage(string? choice, AsrScene scene, bool installed17B, bool installed06B)
    {
        if (HintFor(choice, scene, installed17B, installed06B) == RetiredModelHint.None) return null;
        if (scene == AsrScene.Realtime)
            return L.T(installed06B
                ? "实时识别不再使用本机 Qwen3-ASR 1.7B，推荐改用已安装的 Qwen3-ASR 0.6B。"
                : "实时识别不再使用本机 Qwen3-ASR 1.7B，请在模型库下载 Qwen3-ASR 0.6B 后使用。");
        return L.T(installed06B
            ? "本机 Qwen3-ASR 1.7B 未安装或文件不完整，推荐改用已安装的 Qwen3-ASR 0.6B。"
            : "本机 Qwen3-ASR 1.7B 未安装或文件不完整，请在模型库下载 Qwen3-ASR 0.6B 后使用。");
    }
}
