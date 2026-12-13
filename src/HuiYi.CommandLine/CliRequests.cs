using System.Text.Json;
using HuiYi.Cli;

namespace HuiYi.CommandLine;

/// What the tool sends to the app for each command, and which commands may start the app.
internal static class CliRequests
{
    private static readonly HashSet<string> Launching = new(StringComparer.Ordinal)
    {
        "start", "notes.generate", "ask", "translate", "import", "transcribe", "rename", "move", "archive", "restore",
        "delete", "todo.done", "todo.undone", "group.create", "group.rename", "group.delete",
    };

    /// True for the commands that need the app to do work, so a missing app is started for them. `status`, `stop` and
    /// `follow` only look at an app that is already there: without one they fail at once with exit 3.
    public static bool StartsApp(string command) => Launching.Contains(command);

    /// The request for a parsed app command. Relative file paths are resolved against `cwd` (the app's own working
    /// folder is somewhere else). Throws ExitException (usage) for a line the app would refuse anyway.
    public static CliRequest BuildRequest(CliParsed p, string cwd)
    {
        var a = new Dictionary<string, object?>();
        var pos = p.Positional;
        string Need(int i, string what) =>
            i < pos.Count ? pos[i] : throw Usage($"missing {what} (try `huiyi {p.Command} --help`)");
        var wire = p.Command;
        switch (p.Command)
        {
            case "start":
                a["id"] = p.Value("resume");
                break;
            case "follow":
                if (p.Has("from-start")) a["fromStart"] = true;
                break;
            case "notes.generate":
                a["id"] = Need(0, "meeting id");
                a["template"] = p.Value("template");
                if (p.Has("no-wait")) a["noWait"] = true;
                break;
            case "ask":
                if (p.Value("group") is { } group)
                {
                    a["group"] = group;
                    a["question"] = Need(0, "question");
                }
                else
                {
                    a["id"] = Need(0, "meeting id");
                    a["question"] = Need(1, "question");
                }
                break;
            case "translate":
                a["text"] = Need(0, "text");
                a["to"] = p.Value("to");
                a["from"] = p.Value("from");
                break;
            case "import":
                a["file"] = MediaSource(Need(0, "file or link"), cwd);
                if (p.Has("keep-audio")) a["keepAudio"] = true;
                a["group"] = p.Value("group");
                a["title"] = p.Value("title");
                if (p.Has("notes")) a["notes"] = true;
                break;
            case "transcribe":
                a["file"] = Path.GetFullPath(Need(0, "file"), cwd);
                break;
            case "rename":
                a["id"] = Need(0, "meeting id");
                if (pos.Count < 2) throw Usage("missing title");
                a["title"] = string.Join(" ", pos.Skip(1));
                break;
            case "move":
                a["ids"] = Ids(p);
                a["group"] = MoveTarget(p);
                break;
            case "archive": case "restore":
                a["ids"] = Ids(p);
                break;
            case "delete":
                if (!p.Has("yes")) throw Usage("delete removes meetings and their recordings; add --yes to confirm");
                a["ids"] = Ids(p);
                a["yes"] = true;
                break;
            case "todo.done": case "todo.undone":
                wire = "todo";
                a["id"] = Need(0, "meeting id");
                if (!int.TryParse(Need(1, "to-do index"), out var index) || index < 1)
                    throw Usage("INDEX must be a whole number from 1");
                a["index"] = index;
                a["done"] = p.Command == "todo.done";
                break;
            case "group.create":
                a["name"] = Need(0, "group name");
                break;
            case "group.rename":
                a["group"] = Need(0, "group");
                a["name"] = Need(1, "new name");
                break;
            case "group.delete":
                a["group"] = Need(0, "group");
                break;
        }
        var args = a.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
        return new CliRequest(wire, args);
    }

    /// `--group none` takes the meetings out of their group (the app reads "" as that).
    private static string MoveTarget(CliParsed p)
    {
        var group = p.Value("group") ?? throw Usage("move needs --group G (or --group none)");
        return group.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : group;
    }

    private static List<string> Ids(CliParsed p)
    {
        if (p.Positional.Count == 0) throw Usage("missing meeting ids");
        return p.Positional.ToList();
    }

    /// A link stays as it is; a file path becomes absolute here.
    private static string MediaSource(string file, string cwd)
    {
        if (Uri.TryCreate(file, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
            return file;
        return Path.GetFullPath(file, cwd);
    }

    private static ExitException Usage(string message) => new(CliExitCodes.Usage, message);
}
