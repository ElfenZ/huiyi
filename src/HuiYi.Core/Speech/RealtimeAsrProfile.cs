using System.Text.Json.Serialization;

namespace HuiYi.Speech;

public enum RealtimeAsrMode { LocalSegmentation, ContinuousLocal, ContinuousModel }
public enum RealtimeAsrProtocol { FileOrLocal, Soniox, OpenAiRealtime }

/// Live-only protocol configuration. File transcription has its own endpoint and credential.
public sealed record RealtimeAsrProfile(
    RealtimeAsrProtocol Protocol, string Address = "", string Model = "", string Language = "auto",
    AppSettings.AsrCredentialBinding? Credential = null, RealtimeAsrMode Mode = RealtimeAsrMode.LocalSegmentation)
{
    private const string KeyPrefix = "asr-realtime-";
    private static readonly IReadOnlyList<RealtimeAsrMode> Segmented = Array.AsReadOnly(new[] { RealtimeAsrMode.LocalSegmentation });
    private static readonly IReadOnlyList<RealtimeAsrMode> Soniox = Array.AsReadOnly(Enum.GetValues<RealtimeAsrMode>());
    private static readonly IReadOnlyList<RealtimeAsrMode> OpenAi = Array.AsReadOnly(new[] { RealtimeAsrMode.ContinuousLocal });
    // Populated from the owning settings, never accepted from a profile payload.
    [JsonIgnore] internal AppSettings.AsrCredentialBinding? LegacySonioxCredential { get; init; }
    public const string OpenAiDefaultAddress = "wss://api.openai.com/v1/realtime?intent=transcription";

    [JsonIgnore]
    public IReadOnlyList<RealtimeAsrMode> SupportedModes => Protocol switch
    {
        RealtimeAsrProtocol.FileOrLocal => Segmented,
        RealtimeAsrProtocol.Soniox => Soniox,
        RealtimeAsrProtocol.OpenAiRealtime => OpenAi,
        _ => [],
    };

    [JsonIgnore]
    public string? Destination
    {
        get
        {
            if (Protocol is not (RealtimeAsrProtocol.Soniox or RealtimeAsrProtocol.OpenAiRealtime) ||
                !Uri.TryCreate(Address?.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback)) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Host.Length == 0) return null;
            if (Protocol == RealtimeAsrProtocol.Soniox) return uri.Query.Length == 0 ? uri.AbsoluteUri : null;
            if (uri.Query == "?intent=transcription") return uri.AbsoluteUri;
            return uri.Query.Length == 0 ? new UriBuilder(uri) { Query = "intent=transcription" }.Uri.AbsoluteUri : null;
        }
    }

    // Use this binding's KeyId with AIKey.Save; never reuse a binding after changing destination.
    public AppSettings.AsrCredentialBinding? CreateCredentialBinding() => Destination is { } destination
        ? new(KeyPrefix + Guid.NewGuid().ToString("N"), destination) : null;

    [JsonIgnore]
    internal string? DedicatedKeyId => Credential is { KeyId: { } keyId } && IsDedicatedKeyId(keyId) ? keyId : null;

    private static bool IsDedicatedKeyId(string keyId) => keyId.StartsWith(KeyPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(keyId[KeyPrefix.Length..], "N", out _);

    internal bool CanSave() => SupportedModes.Contains(Mode) && (Protocol == RealtimeAsrProtocol.FileOrLocal ||
        Destination is { } destination && !string.IsNullOrWhiteSpace(Model) &&
        (Credential == null || IsBoundTo(destination, Credential)));

    private bool IsBoundTo(string destination, AppSettings.AsrCredentialBinding credential) =>
        destination == credential.Destination &&
        (IsDedicatedKeyId(credential.KeyId) ||
         Protocol == RealtimeAsrProtocol.Soniox && destination == SonioxRecognizer.Endpoint.AbsoluteUri &&
         credential == LegacySonioxCredential);

    internal string? ReadKey() => Destination is { } destination && Credential is { } credential && IsBoundTo(destination, credential)
        ? AIKey.Read(credential.KeyId) : null;

    public bool IsReady() => CanSave() && (Protocol == RealtimeAsrProtocol.FileOrLocal || ReadKey() != null);

    internal string ModeKey(string choice) => $"{choice}\n{Protocol}\n{Destination}\n{Model?.Trim()}";
}
