using System.Reflection;
using System.Text;

namespace HuiYi.CommandLine;

/// The `huiyi` entry point: parses the line, then runs a read command on the data folder or an app command over the channel.
internal static class Program
{
    private static readonly HashSet<string> ReadCommands = new(StringComparer.Ordinal)
    {
        "list", "show", "transcript", "notes", "search", "todos", "groups", "templates", "export", "audio",
    };

    private static readonly HashSet<string> AppCommands = new(StringComparer.Ordinal)
    {
        "status", "start", "stop", "follow", "notes.generate", "ask", "translate", "import", "transcribe", "rename", "move",
        "archive", "restore", "delete", "todo.done", "todo.undone", "group.create", "group.rename", "group.delete",
    };

    /// Runs the tool and returns its exit code (0 ok, 1 failed, 2 usage, 3 app not reachable, 4 not found).
    public static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); }
        catch (IOException) { }
        // The tool only reads the data folder and talks to the app: it must not write the app's debug log.
        Log.Disabled = true;
        var p = CliArgs.Parse(args);
        if (p.Error != null) return Fail(CliExitCodes.Usage, p.Error + " (try `huiyi help`)");
        if (p.Command == "version" || (p.Command == "" && p.Has("version"))) return Version();
        if (p.Command == "help" || (p.Command == "" && p.Has("help")))
        {
            StdOut.Line(Help.For(HelpTopic(p)));
            return 0;
        }
        if (p.Command == "")
        {
            Console.Error.WriteLine(Help.General);
            return CliExitCodes.Usage;
        }
        var known = ReadCommands.Contains(p.Command) || AppCommands.Contains(p.Command);
        if (!known) return Fail(CliExitCodes.Usage, $"unknown command '{p.Command}' (try `huiyi help`)");
        if (p.Has("help"))
        {
            StdOut.Line(Help.For(p.Command));
            return 0;
        }
        var roaming = CliPaths.Roaming(p.Value("data"));
        Paths.Roaming = roaming;
        // The app that is started must use the same folder: it only reads --data, not HUIYI_DATA.
        var explicitFolder = p.Value("data") != null || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HUIYI_DATA"));
        var run = new CliRun(p, roaming, explicitFolder ? roaming : null);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        try
        {
            var code = ReadCommands.Contains(p.Command) ? run.RunRead() : await run.RunApp(cts.Token);
            return StdOut.Closed ? 0 : code;
        }
        catch (ExitException e)
        {
            return Fail(e.Code, e.Message);
        }
        catch (OperationCanceledException)
        {
            return p.Command == "follow" || StdOut.Closed ? 0 : CliExitCodes.Failed;
        }
    }

    /// `help notes generate` asks about the two-word command; `help list` about one word.
    private static string HelpTopic(CliParsed p)
    {
        if (p.Positional.Count >= 2) return p.Positional[0] + "." + p.Positional[1];
        return p.Positional.Count == 1 ? p.Positional[0] : "";
    }

    private static int Version()
    {
        var v = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        StdOut.Line("huiyi " + v.Split('+')[0]);
        return 0;
    }

    private static int Fail(int code, string message)
    {
        Console.Error.WriteLine("huiyi: " + message);
        return code;
    }
}
