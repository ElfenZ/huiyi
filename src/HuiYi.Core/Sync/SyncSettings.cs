namespace HuiYi.Sync;

public static class WebDavPresets
{
    public const string NutstoreId = "nutstore";
    public const string CustomId = "custom";
    public const string NutstoreUrl = "https://dav.jianguoyun.com/dav/";
    public const string NutstoreHelpUrl = "https://www.jianguoyun.com/";
}

/// Persisted cloud sync configuration (saved in settings.json). Never holds passwords or passphrases.
public sealed class SyncSettings
{
    public bool Enabled { get; set; }
    /// "nutstore" (坚果云) or "custom" (自定义 WebDAV / NAS / Alist / Nextcloud).
    public string Preset { get; set; } = WebDavPresets.NutstoreId;
    public string ServerUrl { get; set; } = WebDavPresets.NutstoreUrl;
    public string RemoteFolder { get; set; } = "HuiYiSync";
    public string Username { get; set; } = "";
    /// Automatically sync on startup and after a meeting ends.
    public bool AutoSync { get; set; } = true;
    /// Optional end-to-end encryption (passphrase lives only in AIKey).
    public bool EncryptEnabled { get; set; }
    public string DeviceId { get; set; } = "";

    public string EnsureDeviceId()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
            DeviceId = Guid.NewGuid().ToString("N")[..12];
        return DeviceId;
    }

    public string NormalizedServerUrl()
    {
        var raw = (ServerUrl ?? "").Trim();
        if (raw.Length == 0) return "";
        return raw.EndsWith('/') ? raw : raw + "/";
    }

    public string NormalizedFolder()
    {
        var raw = (RemoteFolder ?? "").Trim().Replace('\\', '/').Trim('/');
        if (raw.Length == 0) return "HuiYiSync";
        // Reject path traversal segments.
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not "." and not "..")
            .ToArray();
        return parts.Length == 0 ? "HuiYiSync" : string.Join('/', parts);
    }

    /// Validates whether required WebDAV sync fields (including stored secrets) are ready.
    public SyncValidation Validate(string? password, string? passphrase)
    {
        var url = NormalizedServerUrl();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new(false, SyncValidationError.InvalidServerUrl);
        if (string.IsNullOrWhiteSpace(Username))
            return new(false, SyncValidationError.MissingUsername);
        if (string.IsNullOrWhiteSpace(password))
            return new(false, SyncValidationError.MissingPassword);
        if (EncryptEnabled && string.IsNullOrWhiteSpace(passphrase))
            return new(false, SyncValidationError.MissingPassphrase);
        return new(true, SyncValidationError.None);
    }
}

public enum SyncValidationError
{
    None,
    InvalidServerUrl,
    MissingUsername,
    MissingPassword,
    MissingPassphrase,
}

public readonly record struct SyncValidation(bool Ok, SyncValidationError Error);

/// Encrypted credential accessors backed by platform AIKey (DPAPI on Windows, AndroidKeyStore on Android).
public static class SyncSecrets
{
    public const string PasswordKeyId = "sync-webdav-password";
    public const string PassphraseKeyId = "sync-e2ee-passphrase";

    public static string? ReadPassword() => AIKey.Read(PasswordKeyId);
    public static bool SavePassword(string password) => AIKey.Save(PasswordKeyId, password);
    public static void RemovePassword() => AIKey.Remove(PasswordKeyId);

    public static string? ReadPassphrase() => AIKey.Read(PassphraseKeyId);
    public static bool SavePassphrase(string passphrase) => AIKey.Save(PassphraseKeyId, passphrase);
    public static void RemovePassphrase() => AIKey.Remove(PassphraseKeyId);
}
