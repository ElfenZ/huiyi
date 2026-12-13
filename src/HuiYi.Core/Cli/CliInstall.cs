using System.Text;

namespace HuiYi.Cli;

/// The pure parts of putting the `huiyi` command on the PATH (the settings pages do the rest): editing a PATH value on
/// Windows, symlinks and the administrator script on a Mac, and finding the real file behind a symlink.
public static class CliInstall
{
    /// True when `dir` is one of the entries of a PATH value. Entries compare case-insensitively, without a trailing slash.
    public static bool PathHas(string? path, string dir) => Entries(path).Any(e => Same(e, dir));

    /// The PATH value with `dir` appended after the existing text (which stays as it is), or unchanged when it is already there.
    public static string PathAdd(string? path, string dir)
    {
        if (PathHas(path, dir)) return path ?? "";
        if (string.IsNullOrEmpty(path)) return Trim(dir);
        return path.EndsWith(';') ? path + Trim(dir) : path + ";" + Trim(dir);
    }

    /// The PATH value without the entries equal to `dir`; every other entry, empty ones included, stays byte for byte.
    public static string PathRemove(string? path, string dir) =>
        string.Join(';', (path ?? "").Split(';').Where(e => !Same(e.Trim(), dir) || e.Trim().Length == 0));

    private static IEnumerable<string> Entries(string? path) =>
        (path ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Trim(string dir) => dir.TrimEnd('\\', '/');

    private static bool Same(string a, string b) => string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

    /// `path` with every symlink followed (the file itself when it is not a link). The tool is usually started through
    /// /usr/local/bin/huiyi, and its own location is how it finds the .app around it.
    public static string Resolve(string path)
    {
        try
        {
            var target = new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true);
            return target?.FullName ?? Path.GetFullPath(path);
        }
        catch (IOException)
        {
            return Path.GetFullPath(path);
        }
    }

    /// The .app bundle three levels above Contents/MacOS/<exe> (following symlinks), or null when `exe` is not inside one.
    public static string? BundleOf(string exe)
    {
        var bundle = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Resolve(exe))));
        return bundle != null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && Directory.Exists(bundle)
            ? bundle : null;
    }

    /// True when `link` is a symlink whose final target is `cli`.
    public static bool LinksTo(string link, string cli)
    {
        try
        {
            var info = new FileInfo(link);
            return info.LinkTarget != null && string.Equals(Resolve(link), Resolve(cli), StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// True when `link` is a symlink to some huiyi-cli (ours or one of an older install), so removing it is safe.
    public static bool IsCliLink(string link)
    {
        try
        {
            var info = new FileInfo(link);
            return info.LinkTarget != null && Path.GetFileName(Resolve(link)) == "huiyi-cli";
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// The first line of an osascript error with folder paths cut out, short enough for the debug log.
    public static string Brief(string error)
    {
        var line = error.Split('\n')[0];
        line = System.Text.RegularExpressions.Regex.Replace(line, @"/\S+", "<path>");
        return line.Length > 120 ? line[..120] : line;
    }

    /// `text` as one single-quoted shell word.
    public static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// `shell` inside an AppleScript `do shell script` that asks for the administrator password.
    public static string AdminScript(string shell)
    {
        var sb = new StringBuilder("do shell script \"");
        foreach (var c in shell) sb.Append(c is '\\' or '"' ? "\\" + c : c.ToString());
        return sb.Append("\" with administrator privileges").ToString();
    }

    /// The shell line that links `link` to `cli`, creating the folder first. Always uses POSIX slashes
    /// (Path.GetDirectoryName turns them into backslashes on Windows).
    public static string LinkCommand(string cli, string link)
    {
        var trimmed = link.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        var dir = slash > 0 ? trimmed[..slash] : "/";
        return $"mkdir -p {ShellQuote(dir)} && ln -sfn {ShellQuote(cli)} {ShellQuote(link)}";
    }
}
