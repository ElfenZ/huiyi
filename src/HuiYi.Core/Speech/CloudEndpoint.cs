namespace HuiYi.Speech;

/// Where a self-hosted service lives, checked the same way for every cloud decoder: https, or plain
/// http only on the user's own network; never credentials in the address, a query string or a
/// fragment. Redirects are refused by the clients themselves (AllowAutoRedirect = false), so a
/// changed destination can never receive another destination's key.
internal static class CloudEndpoint
{
    /// True for loopback, private LAN (RFC 1918, link-local, IPv6 ULA) and bare/.local hostnames:
    /// traffic that never leaves the user's own network.
    public static bool IsLocalNetwork(Uri uri)
    {
        if (uri.IsLoopback) return true;
        if (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip))
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    /// A service address that may be used at all: absolute, http(s), no user info, query or fragment.
    public static bool TryParse(string? value, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var parsed) || parsed.Host.Length == 0) return false;
        if (parsed.Scheme != "https" && !(parsed.Scheme == "http" && IsLocalNetwork(parsed))) return false;
        if (parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0) return false;
        uri = parsed;
        return true;
    }

    /// The address without its path: scheme and authority only, no trailing slash.
    public static string Root(Uri uri) => uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
}
