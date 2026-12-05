using System.Text.Json;
using System.Text.RegularExpressions;

namespace HuiYi;

/// One downloadable file attached to a GitHub release.
public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size);

/// Parsed summary of a newer GitHub release and its matching Android APK, if present.
public sealed record ReleaseInfo(
    string Version,
    string Tag,
    string HtmlUrl,
    List<string> Notes,
    ReleaseAsset? ApkAsset);

/// Pure parsing and version-comparison helpers for checking GitHub Releases.
public static class ReleaseCheck
{
    public const string RepoUrl = "https://github.com/LingyiChen-AI/huiyi";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/LingyiChen-AI/huiyi/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/LingyiChen-AI/huiyi/releases";

    /// Parses "v0.4.0", "0.4", or "1.2.3-beta.1" into a normalized 4-part Version; null if invalid.
    public static Version? ParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var parsed)) return null;
        return new Version(
            parsed.Major,
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
    }

    /// True when candidate parses cleanly and is strictly newer than current.
    public static bool IsNewer(string? candidate, string? current)
    {
        var next = ParseVersion(candidate);
        var now = ParseVersion(current);
        if (next == null || now == null) return false;
        return next > now;
    }

    /// Picks the Android APK asset matching the device's first supported ABI (arm64-v8a or x86_64).
    public static ReleaseAsset? PickAndroidApk(
        IReadOnlyList<ReleaseAsset> assets,
        IReadOnlyList<string> supportedAbis)
    {
        if (assets.Count == 0) return null;
        var apks = assets
            .Where(a => !string.IsNullOrWhiteSpace(a.Name)
                        && !string.IsNullOrWhiteSpace(a.DownloadUrl)
                        && a.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (apks.Count == 0) return null;

        foreach (var abi in supportedAbis)
        {
            if (string.IsNullOrWhiteSpace(abi)) continue;
            var norm = abi.Trim().ToLowerInvariant();
            if (norm.Contains("arm64"))
            {
                var hit = apks.FirstOrDefault(a =>
                    a.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
            }
            else if (norm is "x86_64" or "x64" || norm.Contains("x86_64"))
            {
                var hit = apks.FirstOrDefault(a =>
                    a.Name.Contains("x64", StringComparison.OrdinalIgnoreCase)
                    || a.Name.Contains("x86_64", StringComparison.OrdinalIgnoreCase));
                if (hit != null) return hit;
            }
        }

        // Universal APK (no ABI qualifier in name) if published in the future.
        return apks.FirstOrDefault(a =>
            !a.Name.Contains("arm64", StringComparison.OrdinalIgnoreCase)
            && !a.Name.Contains("x64", StringComparison.OrdinalIgnoreCase)
            && !a.Name.Contains("x86", StringComparison.OrdinalIgnoreCase)
            && !a.Name.Contains("armeabi", StringComparison.OrdinalIgnoreCase));
    }

    /// Extracts short "- ..." bullets from release markdown, skipping the 下载 section and everything after "---".
    public static List<string> ParseNotesBullets(string? markdown)
    {
        var output = new List<string>();
        if (string.IsNullOrWhiteSpace(markdown)) return output;

        var section = "";
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "---") break;
            if (line.StartsWith('#'))
            {
                section = line.TrimStart('#').Trim();
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal) && section != "下载")
            {
                var text = Regex.Replace(
                    line[2..],
                    @"\s*\[[^\]]+\]\([^)]+\)(\s*·\s*\[[^\]]+\]\([^)]+\))*\s*$",
                    "");
                text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
                text = text.Replace("**", "").Replace("`", "").Trim();
                if (text.Length > 0) output.Add(text);
            }
        }

        return output;
    }

    /// Parses a GitHub /releases/latest payload and returns ReleaseInfo only when it is strictly newer.
    public static ReleaseInfo? ParseLatestRelease(
        string json,
        string currentVersion,
        IReadOnlyList<string> supportedAbis)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
            return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
            return null;

        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString()?.Trim() ?? "" : "";
        var parsed = ParseVersion(tag);
        if (parsed == null || !IsNewer(tag, currentVersion)) return null;

        var displayVersion = parsed.Revision > 0
            ? $"{parsed.Major}.{parsed.Minor}.{parsed.Build}.{parsed.Revision}"
            : $"{parsed.Major}.{parsed.Minor}.{parsed.Build}";
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) && !string.IsNullOrWhiteSpace(urlEl.GetString())
            ? urlEl.GetString()!.Trim()
            : ReleasesPageUrl;
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;

        var assets = new List<ReleaseAsset>();
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var url = item.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() ?? "" : "";
                var size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sVal) ? sVal : 0L;
                if (name.Length > 0 && url.Length > 0)
                    assets.Add(new ReleaseAsset(name, url, size));
            }
        }

        return new ReleaseInfo(
            Version: displayVersion,
            Tag: tag,
            HtmlUrl: htmlUrl,
            Notes: ParseNotesBullets(body),
            ApkAsset: PickAndroidApk(assets, supportedAbis));
    }
}
