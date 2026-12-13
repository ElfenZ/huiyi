namespace HuiYi.CommandLine;

/// A command line taken apart: the command (two-word ones joined with a dot, like `notes.generate`), the arguments
/// that are not options, and the options. A flag's value is null; `Error` is set when the line cannot be understood.
public sealed record CliParsed(string Command, IReadOnlyList<string> Positional, IReadOnlyDictionary<string, string?> Options,
    string? Error)
{
    /// True when the option was given.
    public bool Has(string name) => Options.ContainsKey(name);

    /// The option's value, or null when it is absent or a flag.
    public string? Value(string name) => Options.TryGetValue(name, out var v) ? v : null;
}

/// The command-line parser: `--key value`, `--key=value`, `--flag`, `-o value`, and `--` to end the options.
public static class CliArgs
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "data", "group", "format", "o", "search", "since", "limit", "template", "resume", "title", "to", "from",
    };

    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
    {
        "json", "all", "archived", "yes", "help", "version", "from-start", "no-wait", "keep-audio", "notes",
    };

    /// Words that, after these commands, make a two-word command.
    private static readonly Dictionary<string, string[]> SubCommands = new(StringComparer.Ordinal)
    {
        ["notes"] = ["generate"],
        ["todo"] = ["done", "undone"],
        ["group"] = ["create", "rename", "delete"],
    };

    /// Splits `args` (the process arguments without the program name).
    public static CliParsed Parse(string[] args)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? error = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                positional.AddRange(args.Skip(i + 1));
                break;
            }
            if (!IsOption(arg))
            {
                positional.Add(arg);
                continue;
            }
            var (name, inline) = Split(arg);
            if (ValueOptions.Contains(name))
            {
                if (inline != null) options[name] = inline;
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) options[name] = args[++i];
                else error ??= $"option --{name} needs a value";
            }
            else if (Flags.Contains(name))
            {
                if (inline != null) error ??= $"option --{name} takes no value";
                else options[name] = null;
            }
            else
            {
                error ??= $"unknown option {arg}";
            }
        }
        var command = positional.Count > 0 ? positional[0] : "";
        if (positional.Count > 0) positional.RemoveAt(0);
        if (SubCommands.TryGetValue(command, out var subs) && positional.Count > 0 && subs.Contains(positional[0]))
        {
            command = command + "." + positional[0];
            positional.RemoveAt(0);
        }
        return new CliParsed(command, positional, options, error);
    }

    /// `--name`, `--name=value` or a short `-o`; a lone `-` and negative numbers are plain arguments.
    private static bool IsOption(string arg)
    {
        if (arg.StartsWith("--", StringComparison.Ordinal)) return arg.Length > 2;
        return arg.Length == 2 && arg[0] == '-' && char.IsLetter(arg[1]);
    }

    private static (string Name, string? Value) Split(string arg)
    {
        if (!arg.StartsWith("--", StringComparison.Ordinal))
            return arg[1] == 'h' ? ("help", null) : (arg[1].ToString(), null);
        var body = arg[2..];
        var eq = body.IndexOf('=');
        var name = eq < 0 ? body : body[..eq];
        if (name == "output") name = "o";
        return (name, eq < 0 ? null : body[(eq + 1)..]);
    }
}
