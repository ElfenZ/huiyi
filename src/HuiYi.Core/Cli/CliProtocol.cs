using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HuiYi.Cli;

/// One command sent by the `huiyi` tool to the app: the command name (see CliCommands) and its options, keyed by
/// option name without dashes (`noWait`, `ids`, ...). It is the first and only line the tool writes on a connection.
public sealed record CliRequest(string Command, Dictionary<string, JsonElement> Args);

/// One line the app sends back. `Kind` is `result`, `progress`, `line`, `log` or `error`; a request ends with
/// exactly one `result` or `error`. `Code` of an `error` is the tool's exit code (see CliExit).
public sealed record CliMessage(string Kind, JsonElement? Data = null, string? Text = null, int Code = 0)
{
    /// The command finished; `data` is what it produced (null for nothing).
    public static CliMessage Result(object? data) => new("result", CliProtocol.ToData(data));

    /// The command failed with an exit code; `data` carries details such as the candidates of an ambiguous id.
    public static CliMessage Fail(int code, string text, object? data = null) => new("error", CliProtocol.ToData(data), text, code);

    /// How far a long command (import, transcribe) has come, from 0 to 1.
    public static CliMessage Progress(double fraction) => new("progress", CliProtocol.ToData(Math.Clamp(fraction, 0, 1)));

    /// A transcript line of the live meeting, for `follow`.
    public static CliMessage Line(object line) => new("line", CliProtocol.ToData(line));

    /// A note for the person running the command that doesn't end it.
    public static CliMessage Log(string text) => new("log", Text: text);

    /// True for the message that ends a request.
    [JsonIgnore] public bool IsFinal => Kind is "result" or "error";
}

/// The tool's exit codes, which are also the `Code` of an `error` message.
public static class CliExit
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int Unreachable = 3;
    public const int NotFound = 4;
}

/// The wire between the `huiyi` tool and the app: a named pipe (a Unix domain socket on the Mac) for the current user
/// only, one request per connection, one UTF-8 JSON object per line in each direction.
public static class CliProtocol
{
    /// The longest socket path a Mac accepts (sun_path holds 104 bytes with the terminating zero; Linux allows 108).
    private const int MaxSocketPathBytes = 103;

    /// The owner-only modes of the socket's folder and of the socket itself.
    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode SocketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    /// UTF-8 without a byte order mark: a BOM at the start of the first line would break its JSON.
    public static readonly UTF8Encoding Utf8 = new(false);

    /// The envelope: camelCase, nulls and a zero code left out, CJK kept readable.
    private static readonly JsonSerializerOptions Wire = new(Json.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        PropertyNameCaseInsensitive = true,
    };

    /// The channel of one data folder: `huiyi-` and the first 16 hex digits of the SHA-256 of the lower-cased full path,
    /// so two copies of the app with different data folders never answer each other's tool. It stays short because a
    /// Unix domain socket path (see PipeName) is limited to about 104 characters.
    public static string ChannelName(string roamingFolder)
    {
        var full = Path.GetFullPath(roamingFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant()));
        return "huiyi-" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// What both ends pass to NamedPipeServerStream / NamedPipeClientStream for one data folder. On Windows the channel
    /// name. Elsewhere an absolute socket path, which .NET uses as it is: by default it would put the socket in the temp
    /// folder ($TMPDIR), and an app started by the Mac's LaunchServices and a tool in an SSH shell or a sandbox see
    /// different ones and never meet. The path is `~/Library/Caches/HuiYi/<channel>.sock` on the Mac and
    /// `~/.cache/HuiYi/<channel>.sock` elsewhere; when the home folder is so deep the path won't fit a socket address,
    /// `/tmp/huiyi-<uid>/<channel>.sock`.
    public static string PipeName(string roamingFolder) =>
        PipeName(roamingFolder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// PipeName with the home folder given, for tests.
    internal static string PipeName(string roamingFolder, string home)
    {
        var channel = ChannelName(roamingFolder);
        if (OperatingSystem.IsWindows()) return channel;
        var folder = OperatingSystem.IsMacOS()
            ? Path.Combine(home, "Library", "Caches", "HuiYi")
            : Path.Combine(home, ".cache", "HuiYi");
        var path = Path.Combine(folder, channel + ".sock");
        if (Path.IsPathRooted(home) && Encoding.UTF8.GetByteCount(path) <= MaxSocketPathBytes) return path;
        return Path.Combine("/tmp", $"huiyi-{geteuid()}", channel + ".sock");
    }

    /// The app's side, before it opens the channel: makes the socket's folder, owner-only (0700). An existing folder must
    /// be a real folder this user owns: changing its mode only works for the owner, so a folder someone else made under
    /// /tmp makes this throw UnauthorizedAccessException and the app keeps retrying instead of listening there. Nothing
    /// to do on Windows, where the pipe has no file.
    public static void PrepareChannel(string pipeName)
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = Path.GetDirectoryName(pipeName)!;
        var info = Directory.CreateDirectory(folder, FolderMode);
        if (info.LinkTarget != null) throw new UnauthorizedAccessException("the channel folder is a link");
        File.SetUnixFileMode(folder, FolderMode);
    }

    /// The app's side, once the socket exists: owner-only read and write (0600). .NET leaves it at the umask's mode;
    /// the folder already keeps others out, this is a second fence. A failure changes nothing that matters.
    public static void LockChannel(string pipeName)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(pipeName, SocketMode); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    /// A value as message data, written the way meetings are saved (camelCase, UTC dates, enum names).
    public static JsonElement? ToData(object? value) => value switch
    {
        null => null,
        JsonElement e => e,
        _ => JsonSerializer.SerializeToElement(value, Json.Options),
    };

    /// A request as its line (without the newline).
    public static string Write(CliRequest r) => JsonSerializer.Serialize(r, Wire);

    /// A message as its line (without the newline).
    public static string Write(CliMessage m) => JsonSerializer.Serialize(m, Wire);

    /// The request on a line, or null when the line isn't one.
    public static CliRequest? ReadRequest(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var r = JsonSerializer.Deserialize<CliRequest>(line, Wire);
            if (r == null || string.IsNullOrWhiteSpace(r.Command)) return null;
            return r with { Args = r.Args ?? [] };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// The message on a line, or null when the line isn't one.
    public static CliMessage? ReadMessage(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            var m = JsonSerializer.Deserialize<CliMessage>(line, Wire);
            return m == null || string.IsNullOrEmpty(m.Kind) ? null : m;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
