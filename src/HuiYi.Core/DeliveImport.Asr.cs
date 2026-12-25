using System.Text.Json;
using System.Text.RegularExpressions;
using HuiYi.Speech;

namespace HuiYi;

public static partial class DeliveImport
{
    public sealed record AsrParameter(string Provider, string? Model, string? Language, string? Address = null,
        string? Region = null, bool Supported = true);

    public sealed record AsrMergeResult(IReadOnlyList<AsrParameter> Providers, IReadOnlyList<string> Conflicts,
        IReadOnlyList<string> Unsupported, bool Changed);

    public static async Task<IReadOnlyList<AsrParameter>> ReadAsrParameters(string jsonPath, CancellationToken token = default)
    {
        using var stream = File.OpenRead(jsonPath);
        var envelope = await JsonSerializer.DeserializeAsync<SettingsEnvelope>(stream, Json.Options, token).ConfigureAwait(false);
        return ParseAsrParameters(envelope?.Settings ?? default);
    }

    private sealed record SettingsEnvelope(JsonElement Settings);

    private static IReadOnlyList<AsrParameter> ParseAsrParameters(JsonElement settings)
    {
        var configs = Property(settings, "providerConfigs");
        var vendors = configs.ValueKind == JsonValueKind.Object ? configs.EnumerateObject().Select(p => p.Name).ToList() : [];
        if (StringValue(Property(settings, "currentVendor")) is { } current && !vendors.Contains(current)) vendors.Add(current);
        var result = new List<AsrParameter>();
        foreach (var source in vendors.Order(StringComparer.Ordinal))
        {
            // Never show arbitrary keys from a backup in UI or logs.
            var id = source switch
            {
                "local_openai" or "openai-compatible" or "custom" => RemoteAsrPresets.Custom,
                "aliyun" => AsrBackends.DashScope,
                _ => source,
            };
            if (id is not (AsrBackends.Soniox or AsrBackends.ElevenLabs or AsrBackends.Volc or AsrBackends.DashScope
                or AsrBackends.DeepSeek or AsrBackends.Deepgram or AsrBackends.Mistral or RemoteAsrPresets.OpenAi
                or RemoteAsrPresets.Groq or RemoteAsrPresets.SiliconFlow or RemoteAsrPresets.Custom))
            {
                result.Add(new(source is "cloudflare" or "gladia" or "assemblyai" or "local_whisper_cpp" ? source : "unknown",
                    null, null, Supported: false));
                continue;
            }
            var config = Property(configs, source);
            var rawModel = StringValue(Property(config, "model"));
            var model = rawModel != null && Regex.IsMatch(rawModel, @"\A[@a-zA-Z0-9_.:/-]{1,150}\z") ? rawModel : null;
            var hints = Property(config, "languageHints");
            if (hints.ValueKind == JsonValueKind.Undefined && source == AsrBackends.Soniox) hints = Property(settings, "languageHints");
            var languages = hints.ValueKind == JsonValueKind.Array ? hints.EnumerateArray().Select(StringValue).ToArray() : [];
            var language = languages.FirstOrDefault(h => h != null) ?? StringValue(Property(config, "language"));
            language = language?.ToLowerInvariant();
            if (language == null || !Regex.IsMatch(language, @"\A(?:auto|multi|[a-z]{2,3}(?:-[a-z0-9]{2,8})*)\z")) language = null;
            if (id == AsrBackends.Soniox && languages.Length > 0)
            {
                var codes = languages.OfType<string>().Select(x => x.ToLowerInvariant()).Where(x => Regex.IsMatch(x, @"\A[a-z]{2,3}\z")).Distinct();
                var joined = string.Join(',', codes);
                if (joined.Length > 0) language = joined;
            }
            if (id == AsrBackends.Volc && language != null)
            {
                language = language.Split('-')[0];
                if (!VolcSpeechRecognizer.SupportsLanguage(language)) language = null;
            }
            if (id is not (AsrBackends.Soniox or AsrBackends.Deepgram) && language != "multi") language = language?.Split('-')[0];
            if (id != AsrBackends.Deepgram && language == "multi") language = null;
            if (id == AsrBackends.Deepgram && model?.StartsWith("flux", StringComparison.Ordinal) == true) model = DeepgramSpeechRecognizer.DefaultModel;
            if (id == AsrBackends.ElevenLabs && model == "scribe_v2_realtime") model = "scribe_v2";
            if (id == AsrBackends.Soniox && model?.StartsWith("stt-async-", StringComparison.Ordinal) == true) model = SonioxRecognizer.DefaultModel;
            if (id == AsrBackends.Mistral && model?.Contains("realtime", StringComparison.Ordinal) == true) model = MistralSpeechRecognizer.DefaultModel;

            string? address = null, region = null;
            if (id == RemoteAsrPresets.Custom && OpenAiSpeechRecognizer.TryBaseUrl(StringValue(Property(config, "baseUrl")), out var url))
            {
                // Delive's local OpenAI provider stores a server root; HuiYi stores the API base.
                address = source == "local_openai" && !url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? url + "/v1" : url;
            }
            if (id == AsrBackends.DashScope)
            {
                var workspace = StringValue(Property(config, "workspace"))?.ToLowerInvariant();
                if (workspace != null && DashScopeSpeechRecognizer.ValidWorkspace(workspace)) address = workspace;
                var place = StringValue(Property(config, "region"));
                if (place is DashScopeSpeechRecognizer.Beijing or DashScopeSpeechRecognizer.Singapore) region = place;
            }
            result.Add(new(id, model, language, address, region));
        }
        return result;
    }

    private static JsonElement Property(JsonElement node, string name) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;
    private static string? StringValue(JsonElement node) => node.ValueKind == JsonValueKind.String && node.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    /// Updates only empty fields; built-in defaults are replaceable until the provider is explicitly saved.
    public static AsrMergeResult MergeAsrParameters(AppSettings settings, IReadOnlyList<AsrParameter> parameters)
    {
        var conflicts = new HashSet<string>();
        var providers = parameters.Where(p => p.Supported).ToArray();
        bool changed = providers.Any(p => p.Provider == AsrBackends.DashScope) && settings.BindLegacyDashScope();
        foreach (var p in providers)
        {
            var wasConfigured = settings.WindowsAsrCredentials?.ContainsKey(p.Provider) == true
                || settings.WindowsAsrTimeouts?.GetValueOrDefault(p.Provider) > 0;
            string Merge(string? incoming, string? old, string defaultValue = "", bool configured = false)
            {
                if (string.IsNullOrWhiteSpace(incoming) || old == incoming) return old ?? "";
                if (string.IsNullOrWhiteSpace(old) || (!configured && !wasConfigured && old == defaultValue))
                {
                    changed = true;
                    return incoming;
                }
                conflicts.Add(p.Provider);
                return old;
            }
            switch (p.Provider)
            {
                case AsrBackends.Soniox:
                    settings.SonioxAsrModel = Merge(p.Model, settings.SonioxAsrModel, SonioxRecognizer.DefaultModel);
                    settings.SonioxAsrLanguage = Merge(p.Language, settings.SonioxAsrLanguage, "auto");
                    break;
                case AsrBackends.ElevenLabs:
                    settings.ElevenLabsAsrModel = Merge(p.Model, settings.ElevenLabsAsrModel, ElevenLabsRecognizer.DefaultModel);
                    settings.ElevenLabsAsrLanguage = Merge(p.Language, settings.ElevenLabsAsrLanguage, "auto");
                    break;
                case AsrBackends.Deepgram:
                    settings.DeepgramAsrModel = Merge(p.Model, settings.DeepgramAsrModel, DeepgramSpeechRecognizer.DefaultModel);
                    settings.DeepgramAsrLanguage = Merge(p.Language, settings.DeepgramAsrLanguage, "auto");
                    break;
                case AsrBackends.Mistral:
                    settings.MistralAsrModel = Merge(p.Model, settings.MistralAsrModel, MistralSpeechRecognizer.DefaultModel);
                    settings.MistralAsrLanguage = Merge(p.Language, settings.MistralAsrLanguage, "auto");
                    break;
                case AsrBackends.Volc:
                    settings.VolcAsrLanguage = Merge(p.Language, settings.VolcAsrLanguage, "auto");
                    break;
                case AsrBackends.DeepSeek:
                    settings.DeepSeekAsrLanguage = Merge(p.Language, settings.DeepSeekAsrLanguage, "auto");
                    break;
                case AsrBackends.DashScope:
                    if (settings.WindowsAsrCredentials?.GetValueOrDefault(AsrBackends.DashScope) is { } binding &&
                        DashScopeSpeechRecognizer.WorkspaceEndpoint((p.Address ?? settings.DashScopeAsrWorkspace).ToLowerInvariant(),
                            p.Region ?? settings.DashScopeAsrRegion)?.AbsoluteUri != binding.Destination)
                    {
                        conflicts.Add(p.Provider);
                        break;
                    }
                    settings.DashScopeAsrWorkspace = Merge(p.Address, settings.DashScopeAsrWorkspace);
                    settings.DashScopeAsrRegion = Merge(p.Region, settings.DashScopeAsrRegion, DashScopeSpeechRecognizer.Beijing);
                    settings.DashScopeAsrLanguage = Merge(p.Language, settings.DashScopeAsrLanguage, "auto");
                    // An imported workspace is not evidence that an unbound legacy key belongs to it.
                    if (settings.WindowsAsrCredentials?.ContainsKey(AsrBackends.DashScope) != true &&
                        DashScopeSpeechRecognizer.WorkspaceEndpoint(settings.DashScopeAsrWorkspace, settings.DashScopeAsrRegion) != null)
                    {
                        settings.WindowsAsrCredentials = settings.WindowsAsrCredentials == null ? new() : new(settings.WindowsAsrCredentials);
                        settings.WindowsAsrCredentials[AsrBackends.DashScope] = new(DashScopeSpeechRecognizer.KeyId, "");
                        changed = true;
                    }
                    break;
                default:
                    var preset = RemoteAsrPresets.Find(p.Provider);
                    var old = settings.WindowsOpenAiSlots?.GetValueOrDefault(p.Provider);
                    if (old == null && settings.WindowsOpenAiSlots == null && settings.SelectedOpenAiPreset() == p.Provider
                        && !string.IsNullOrWhiteSpace(settings.OpenAiAsrBaseUrl))
                        old = new(settings.OpenAiAsrBaseUrl, settings.OpenAiAsrModel, settings.OpenAiAsrLanguage);
                    var address = Merge(p.Address ?? (old == null ? preset.DefaultBaseUrl : null), old?.Address, configured: true);
                    var model = Merge(p.Model ?? (old == null ? preset.DefaultModel : null), old?.Model, configured: true);
                    var language = Merge(p.Language ?? (old == null ? "auto" : null), old?.Language, configured: true);
                    var slot = new AppSettings.OpenAiAsrSlot(address, model, language, old?.Credential);
                    if (slot != old)
                    {
                        settings.WindowsOpenAiSlots = settings.WindowsOpenAiSlots == null ? new() : new(settings.WindowsOpenAiSlots);
                        settings.WindowsOpenAiSlots[p.Provider] = slot;
                        changed = true;
                    }
                    break;
            }
        }
        return new(providers, conflicts.ToArray(), parameters.Where(p => !p.Supported).Select(p => p.Provider).Distinct().ToArray(), changed);
    }
}
