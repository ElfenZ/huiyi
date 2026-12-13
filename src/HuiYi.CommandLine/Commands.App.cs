using System.Text.Json;
using HuiYi.Cli;

namespace HuiYi.CommandLine;

/// The commands that go through the running app.
internal sealed partial class CliRun
{
    private static readonly string[] TranscribeFormats = ["txt", "srt", "vtt", "json"];

    private bool progressShown;

    /// Runs one of the commands that need the app. A write command never touches the data folder itself.
    public async Task<int> RunApp(CancellationToken ct)
    {
        var request = CliRequests.BuildRequest(p, Directory.GetCurrentDirectory());
        if (p.Command is "notes.generate") TranscriptFormat(["md", "txt", "json"], "md");
        if (p.Command is "transcribe") TranscriptFormat(TranscribeFormats, "txt");
        var printed = new HashSet<string>();
        var pending = new Dictionary<string, JsonElement>();
        CliMessage? final = null;
        void OnMessage(CliMessage m)
        {
            // Output closed (`| head`): stop the command instead of reading on.
            if (StdOut.Closed) throw new OperationCanceledException();
            switch (m.Kind)
            {
                case "progress": ShowProgress(m); break;
                case "log": EndProgress(); Console.Error.WriteLine("huiyi: " + m.Text); break;
                case "line": OnLine(m, printed, pending); break;
                default: final = m; break;
            }
        }
        var launcher = CliRequests.StartsApp(p.Command) ? AppLauncher.For(dataGiven) : null;
        var client = new CliClient(roaming, launcher);
        int code;
        try
        {
            code = await client.RunAsync(request, OnMessage, ct);
        }
        catch (OperationCanceledException) when (p.Command == "follow" || StdOut.Closed)
        {
            // Ctrl-C ends `follow`: what is waiting for its translation is shown first.
            EndProgress();
            if (!StdOut.Closed) foreach (var l in pending.Values) PrintLine(l);
            return 0;
        }
        EndProgress();
        if (StdOut.Closed) return 0;
        if (final == null) return code;
        if (final.Kind == "error") return ReportError(final, code, launcher == null);
        if (p.Command == "follow")
        {
            foreach (var l in pending.Values) PrintLine(l);
            return code;
        }
        Print(final.Data ?? default);
        return code;
    }

    private int ReportError(CliMessage m, int code, bool noLauncher)
    {
        var text = m.Text ?? "failed";
        if (code == CliExitCodes.Unreachable && text == "HuiYi is not running" && CliRequests.StartsApp(p.Command) && noLauncher)
            text += " and no app was found to start (set HUIYI_APP to its path)";
        Console.Error.WriteLine("huiyi: " + text);
        if (m.Data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("candidates", out var list))
            foreach (var c in list.EnumerateArray())
                Console.Error.WriteLine($"  {Str(c, "id")}\t{Str(c, "title")}");
        return code;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private void ShowProgress(CliMessage m)
    {
        if (Console.IsErrorRedirected || m.Data is not { ValueKind: JsonValueKind.Number } n) return;
        Console.Error.Write($"\r{(int)Math.Round(n.GetDouble() * 100)}%  ");
        progressShown = true;
    }

    private void EndProgress()
    {
        if (!progressShown) return;
        Console.Error.Write("\r      \r");
        progressShown = false;
    }

    private void OnLine(CliMessage m, HashSet<string> printed, Dictionary<string, JsonElement> pending)
    {
        if (m.Data is not { } line) return;
        if (AsJson)
        {
            Out(line.GetRawText());
            return;
        }
        var id = Str(line, "id");
        if (line.TryGetProperty("final", out var f) && f.ValueKind == JsonValueKind.True)
        {
            pending.Remove(id);
            if (printed.Add(id)) PrintLine(line);
        }
        else if (!printed.Contains(id))
        {
            pending[id] = line.Clone();
        }
    }

    private static void PrintLine(JsonElement l)
    {
        var t = l.TryGetProperty("t", out var tv) && tv.ValueKind == JsonValueKind.Number ? tv.GetDouble() : 0;
        Out($"[{TranscriptExport.Clock(t)}] {Str(l, "speaker")}: {Str(l, "src")}");
        if (Str(l, "dst") is { Length: > 0 } dst) Out("    " + dst);
    }

    /// Prints a command's result: the whole JSON with --json, else the short text for that command.
    private void Print(JsonElement data)
    {
        if (AsJson)
        {
            Out(data.ValueKind == JsonValueKind.Undefined ? "{}" : CliFormat.Json(data));
            return;
        }
        switch (p.Command)
        {
            case "status": PrintStatus(data); break;
            case "start": case "stop": Out(Str(data, "id")); break;
            case "follow": break;
            case "notes.generate": PrintGeneratedNotes(data); break;
            case "ask": Out(Str(data, "answer")); break;
            case "translate": Out(Str(data, "text")); break;
            case "import": Out(Str(data, "id")); break;
            case "transcribe": PrintTranscription(data); break;
            case "rename": Out($"renamed {Str(data, "id")}"); break;
            case "move": Out($"moved {Count(data, "ids")} meeting(s)"); break;
            case "archive": Out($"archived {Count(data, "ids")} meeting(s)"); break;
            case "restore": Out($"restored {Count(data, "ids")} meeting(s)"); break;
            case "delete": Out($"deleted {Count(data, "deleted")} meeting(s)"); break;
            case "todo.done": case "todo.undone":
                Out($"{Str(data, "id")}#{p.Positional[1]} {(p.Command == "todo.done" ? "done" : "open")}: {Str(data, "text")}");
                break;
            case "group.create": Out($"{Str(data, "id")}\t{Str(data, "name")}"); break;
            case "group.rename": Out($"renamed group {Str(data, "id")} to {Str(data, "name")}"); break;
            default: Out($"deleted group {Str(data, "name")}"); break;
        }
    }

    private static int Count(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.GetArrayLength() : 0;

    private static void PrintStatus(JsonElement d)
    {
        var listening = d.TryGetProperty("listening", out var l) && l.ValueKind == JsonValueKind.True;
        Out($"HuiYi {Str(d, "version")} is running");
        Out(listening ? "listening: yes" : "listening: no");
        if (Str(d, "liveId") is { Length: > 0 } id) Out($"meeting: {id}\t{Str(d, "liveTitle")}");
    }

    private void PrintGeneratedNotes(JsonElement d)
    {
        if (d.TryGetProperty("started", out var started) && started.ValueKind == JsonValueKind.True)
        {
            Out($"started {Str(d, "id")}");
            return;
        }
        var s = Meeting(Str(d, "id"));
        // The app has just written the notes; show the app's own copy rather than whatever is on disk by now.
        if (d.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Object)
            s.Notes = n.Deserialize<MeetingNotes>(HuiYi.Json.Options);
        StdOut.Write(CliFormat.Notes(s, TranscriptFormat(["md", "txt", "json"], "md")));
    }

    private void PrintTranscription(JsonElement d)
    {
        var s = d.Deserialize<Session>(HuiYi.Json.Options) ?? new Session();
        StdOut.Write(CliFormat.Transcript(s, TranscriptFormat(TranscribeFormats, "txt")));
    }
}
