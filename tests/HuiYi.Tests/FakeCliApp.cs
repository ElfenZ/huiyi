using HuiYi.Cli;

namespace HuiYi.Tests;

/// An `ICliApp` over a real SessionStore in a temp data folder, with listening and media recognition faked.
/// Everything runs inline: there is no UI thread to marshal to.
internal sealed class FakeCliApp : ICliApp, IDisposable
{
    public FakeCliApp()
    {
        Roaming = Path.Combine(Path.GetTempPath(), "HuiYi-cli-" + Guid.NewGuid().ToString("N")[..12]);
        Store = new SessionStore(Path.Combine(Roaming, "Sessions"));
        Ai = new AiClient();
        Notes = new NotesEngine(Ai, Store);
        Translator = new TranslationService(Ai);
    }

    public string Roaming { get; }
    public SessionStore Store { get; }
    public NotesEngine Notes { get; }
    public AiClient Ai { get; }
    public TranslationService Translator { get; }
    public AppSettings Settings { get; } = new();
    public string Version => "9.9.9";
    public bool IsListening { get; private set; }
    public string? LiveId => Store.LiveId;
    public event Action<string>? LineChanged;
    public List<string> Imported { get; } = [];

    /// When set, ImportMedia and Transcribe throw what it makes instead of succeeding.
    public Func<Exception>? MediaFailure { get; set; }

    public Task<T> Ui<T>(Func<Task<T>> work) => work();

    public Task<bool> StartListening(string? resumeId)
    {
        Store.Begin();
        IsListening = true;
        return Task.FromResult(true);
    }

    public Task StopListening()
    {
        IsListening = false;
        Store.End();
        return Task.CompletedTask;
    }

    /// A recognized line in the live meeting, announced the way MeetingController does.
    public void Say(string text, string srcLang = "auto", string dstLang = "zh-CN")
    {
        var id = LiveId ?? throw new InvalidOperationException("not listening");
        var line = new TranscriptLine
        {
            Id = Guid.NewGuid().ToString("N")[..12], Src = text, T = Store.LinesOf(id).Count, SrcLang = srcLang, DstLang = dstLang,
        };
        Store.Mutate(id, s => s.Lines.Add(line));
        LineChanged?.Invoke(line.Id);
    }

    /// A finished meeting with the given lines and notes, added the way cloud sync adds one.
    public Session Add(string id, string title, MeetingNotes? notes = null, params string[] lines)
    {
        var date = DateTime.ParseExact(id[..15], "yyyyMMdd-HHmmss", null,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        var s = new Session
        {
            Id = id, Title = title, Renamed = true, StartedAt = date, EndedAt = date.AddMinutes(30), Notes = notes,
            Lines = lines.Select((l, i) => new TranscriptLine { Id = "l" + i, Src = l, T = i }).ToList(),
        };
        Store.UpsertSynced(s);
        return s;
    }

    public async Task<string> ImportMedia(string fileOrUrl, bool keepAudio, Func<Session, string> save,
        IProgress<double> progress, CancellationToken ct)
    {
        progress.Report(0.5);
        await Task.Yield();
        if (MediaFailure != null) throw MediaFailure();
        progress.Report(1);
        Imported.Add(fileOrUrl);
        var started = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        return save(new Session
        {
            Title = "导入的会", Renamed = false, StartedAt = started, EndedAt = started.AddMinutes(1),
            Lines = [new() { Id = "l0", Src = "导入的内容" }],
        });
    }

    public Task<Session> Transcribe(string file, IProgress<double> progress, CancellationToken ct)
    {
        if (MediaFailure != null) throw MediaFailure();
        progress.Report(1);
        return Task.FromResult(new Session
        {
            Id = "t", Title = Path.GetFileName(file),
            Lines = [new() { Id = "a", T = 1.5, Speaker = "them", Src = "你好" }],
        });
    }

    public Task DeleteMeetings(IReadOnlyList<string> ids)
    {
        if (ids.Any(id => id == Store.LiveId)) throw new InvalidOperationException("the live meeting cannot be deleted");
        foreach (var id in ids) Store.Delete(id);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Store.Flush();
        try { Directory.Delete(Roaming, true); } catch (IOException) { }
    }
}
