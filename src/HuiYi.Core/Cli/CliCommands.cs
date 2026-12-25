using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using HuiYi.Speech;

namespace HuiYi.Cli;

/// Every command the `huiyi` tool asks the running app to do, written once against ICliApp.
///
/// Commands and their args (option names without dashes; `id` takes a full id, unique prefix, `latest` or `live`):
/// `status`; `start` [id]; `stop`; `follow` [fromStart]; `notes.generate` id [template] [noWait];
/// `ask` question and id or group; `translate` text [to] [from]; `import` file [keepAudio] [group] [title] [notes] [noWait];
/// `transcribe` file; `rename` id title; `move` ids group ("" takes them out of their group); `archive` ids; `restore` ids;
/// `delete` ids yes; `todo` id index done (true marks it done, false undone); `group.create` name;
/// `group.rename` group name; `group.delete` group. `ids` is an array (a single `id` also works); `file` is an absolute path
/// (import also takes an http(s) link), because the app does not share the tool's working folder.
///
/// A request ends with one `result` or `error`: code 2 for an unknown command or a missing/invalid arg, 4 for an unknown
/// meeting, group, template or to-do (ambiguous ids list their candidates), 1 for anything else that failed.
public sealed class CliCommands(ICliApp app)
{
    /// How often `follow` checks whether recording stopped when no line comes.
    private static readonly TimeSpan FollowPoll = TimeSpan.FromMilliseconds(250);

    /// The commands that change meetings or their organisation, after which the store is written out at once.
    private static readonly HashSet<string> Writes =
    [
        "rename", "move", "archive", "restore", "delete", "todo", "group.create", "group.rename", "group.delete",
        "import", "notes.generate",
    ];

    /// Runs one request, sending its messages through `send` and ending with exactly one `result` or `error`.
    public async Task Run(CliRequest r, Func<CliMessage, Task> send, CancellationToken ct)
    {
        CliMessage end;
        try
        {
            var result = await Dispatch(r.Command, new CliArgs(r.Args ?? []), send, ct);
            // The tool reads the data folder directly: what a command changed is on disk before it gets its answer.
            if (Writes.Contains(r.Command)) await Ui(() => { app.Store.Flush(); return true; });
            end = CliMessage.Result(result);
        }
        catch (CliFail f)
        {
            end = CliMessage.Fail(f.Code, f.Message, f.Details);
        }
        catch (AiException e)
        {
            end = CliMessage.Fail(CliExit.Failed, AiReason(e));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not the tool hanging up: something inside gave up waiting (an HTTP request's timeout).
            end = CliMessage.Fail(CliExit.Failed, "timed out");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            end = CliMessage.Fail(CliExit.Failed, StoreReason(e));
        }
        await send(end);
    }

    /// The store's own checks (a live meeting can't be archived, group names must be unique, ...) say why in English;
    /// their text goes out without the "(Parameter 'name')" an ArgumentException adds. File and permission errors carry
    /// the system's localized text and maybe a path, so only their type is named.
    internal static string StoreReason(Exception e)
    {
        switch (e)
        {
            case ArgumentException a when a.ParamName != null:
                var text = a.Message;
                var cut = text.LastIndexOf(" (Parameter '", StringComparison.Ordinal);
                return cut > 0 ? text[..cut] : text;
            case ArgumentException or InvalidOperationException:
                return e.Message;
            default:
                return $"file access failed ({e.GetType().Name})";
        }
    }

    /// Fixed English for an import or transcription failure. The known kinds have English messages of their own; any
    /// other exception's text may be localized by the system or quote a path, so only its type is named.
    internal static string MediaReason(string what, Exception e) => e switch
    {
        ModelsNotReadyException or MediaImportException => $"{what} failed: {e.Message}",
        _ => $"{what} failed ({e.GetType().Name})",
    };

    private Task<object?> Dispatch(string command, CliArgs a, Func<CliMessage, Task> send, CancellationToken ct) => command switch
    {
        "status" => Status(),
        "start" => Start(a),
        "stop" => Stop(),
        "follow" => Follow(a, send, ct),
        "notes.generate" => GenerateNotes(a, ct),
        "ask" => Ask(a, ct),
        "translate" => Translate(a),
        "import" => Import(a, send, ct),
        "transcribe" => Transcribe(a, send, ct),
        "rename" => Rename(a),
        "move" => Move(a),
        "archive" => SetArchived(a, true),
        "restore" => SetArchived(a, false),
        "delete" => Delete(a),
        "todo" => Todo(a),
        "group.create" => CreateGroup(a),
        "group.rename" => RenameGroup(a),
        "group.delete" => DeleteGroup(a),
        _ => throw CliFail.Usage($"unknown command: {command}"),
    };

    /// Runs plain code on the UI thread; an exception comes back through the task.
    private Task<T> Ui<T>(Func<T> work) => app.Ui(() =>
    {
        try { return Task.FromResult(work()); }
        catch (Exception e) { return Task.FromException<T>(e); }
    });

    private async Task<object?> Status()
    {
        return await Ui(() =>
        {
            var live = app.IsListening ? app.LiveId : null;
            var title = live == null ? null : app.Store.Get(live)?.DisplayTitle;
            return new { version = app.Version, listening = app.IsListening, liveId = live, liveTitle = title };
        });
    }

    private async Task<object?> Start(CliArgs a)
    {
        var key = a.Str("id");
        var resume = key == null ? null : (await Meeting(key)).Id;
        if (await Ui(() => app.IsListening)) throw new CliFail(CliExit.Failed, "already listening");
        if (!await app.Ui(() => app.StartListening(resume))) throw new CliFail(CliExit.Failed, "could not start listening");
        return await Ui(() => new { id = app.LiveId });
    }

    private async Task<object?> Stop()
    {
        var live = await Ui(() => app.IsListening ? app.LiveId ?? "" : null);
        if (live == null) throw new CliFail(CliExit.Failed, "not listening");
        await app.Ui(async () =>
        {
            await app.StopListening();
            return true;
        });
        return new { id = live.Length > 0 ? live : null };
    }

    private async Task<object?> Follow(CliArgs a, Func<CliMessage, Task> send, CancellationToken ct)
    {
        var fromStart = a.Flag("fromStart");
        var changed = Channel.CreateUnbounded<string>();
        void OnLine(string lineId) => changed.Writer.TryWrite(lineId);
        // Subscribe before reading what is there, so no line falls between the two (one may come twice: same id).
        app.LineChanged += OnLine;
        try
        {
            var (live, display, translating) = await Ui(() =>
                (app.IsListening ? app.LiveId : null, app.Settings.SpeakerDisplay, app.Settings.TranslationOn));
            if (live == null) throw new CliFail(CliExit.Failed, "not listening");
            var follow = new FollowState(live, display, translating, send);
            if (fromStart) await SendLines(follow, null);
            while (true)
            {
                await SendChanged(changed.Reader, follow);
                if (!await Ui(() => app.IsListening && app.LiveId == live)) break;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(FollowPoll);
                try { await changed.Reader.WaitToReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            await SendChanged(changed.Reader, follow);
            // Recording is over: lines still waiting for a translation won't change much now, so they go out as final.
            if (follow.Pending.Count > 0) await SendLines(follow, follow.Pending.ToList(), allFinal: true);
            return new { id = live };
        }
        finally
        {
            app.LineChanged -= OnLine;
        }
    }

    /// What one `follow` needs to send lines: the meeting, how speakers and translations are shown, and the ids of the
    /// lines that went out as not final yet.
    private sealed record FollowState(string Live, SpeakerDisplayMode Display, bool Translating, Func<CliMessage, Task> Send)
    {
        public HashSet<string> Pending { get; } = [];
    }

    private async Task SendChanged(ChannelReader<string> reader, FollowState follow)
    {
        var ids = new List<string>();
        while (reader.TryRead(out var id))
            if (id.Length > 0 && !ids.Contains(id)) ids.Add(id);
        if (ids.Count > 0) await SendLines(follow, ids);
    }

    /// Sends the live meeting's lines (only `ids` when given) as `line` messages. A line is final once its translation
    /// is in, when it needs none, when translation is off, or with `allFinal`: after that it rarely changes.
    private async Task SendLines(FollowState follow, IReadOnlyCollection<string>? ids, bool allFinal = false)
    {
        var s = app.Store.Snapshot(follow.Live);
        if (s == null) return;
        var numbers = SpeakerLabels.Numbers(s);
        var names = SpeakerLabels.Names(s);
        var mode = SpeakerLabels.DisplayModeOf(s, follow.Display);
        foreach (var l in s.Lines)
        {
            if (ids != null && !ids.Contains(l.Id)) continue;
            var final = allFinal || l.Dst != null || !follow.Translating || Languages.SameLanguage(l.SrcLang, l.DstLang);
            if (final) follow.Pending.Remove(l.Id);
            else follow.Pending.Add(l.Id);
            var speaker = SpeakerLabels.Who(l, numbers, names, mode);
            await follow.Send(CliMessage.Line(new { id = l.Id, t = l.T, speaker, src = l.Src, dst = l.Dst, final }));
        }
    }

    private async Task<object?> GenerateNotes(CliArgs a, CancellationToken ct)
    {
        var s = await Meeting(a.Need("id"));
        var template = a.Str("template");
        var templateId = template == null ? null : Template(template);
        var noWait = a.Flag("noWait");
        if (await Ui(() => app.Store.LinesOf(s.Id).Count == 0)) throw new CliFail(CliExit.Failed, NoTranscript);
        await Ui(() =>
        {
            if (templateId != null) app.Store.SetTemplate(s.Id, templateId);
            app.Notes.Generate(s.Id);
            return true;
        });
        if (noWait) return new { id = s.Id, started = true };
        var failure = await WaitForNotes(s.Id, ct);
        if (failure != null) throw new CliFail(CliExit.Failed, failure);
        return await NotesOf(s.Id);
    }

    /// Waits for the notes engine to go idle; the reason notes for `id` failed, or null when they were written.
    private async Task<string?> WaitForNotes(string id, CancellationToken ct)
    {
        await app.Ui(async () =>
        {
            await app.Notes.WaitIdleAsync(ct);
            return true;
        });
        return await Ui(() =>
        {
            if (app.Notes.LastFailedId != id) return null;
            return app.Store.LinesOf(id).Count == 0 ? NoTranscript : NotesReason(app.Notes.Status);
        });
    }

    private const string NoTranscript = "meeting has no transcript yet";

    /// Fixed English for each way notes fail: never the engine's LastError, which is localized and can quote the service.
    private static string NotesReason(NotesEngine.State state) => state switch
    {
        NotesEngine.State.NoKey => "no AI service configured",
        NotesEngine.State.InvalidKey => "AI key rejected",
        NotesEngine.State.RateLimited => "rate limited",
        _ => "notes generation failed",
    };

    private Task<object?> NotesOf(string id) => Ui<object?>(() =>
    {
        var s = app.Store.Get(id);
        return new { id, title = s?.DisplayTitle, notes = s?.Notes };
    });

    private static string Template(string key)
    {
        var all = NoteTemplates.All(NoteTemplates.LoadMine());
        var hit = all.FirstOrDefault(t => t.Id == key)
                  ?? all.FirstOrDefault(t => string.Equals(t.Name, key.Trim(), StringComparison.OrdinalIgnoreCase));
        return hit?.Id ?? throw new CliFail(CliExit.NotFound, $"template not found: {key}");
    }

    private async Task<object?> Ask(CliArgs a, CancellationToken ct)
    {
        var question = a.Need("question");
        var id = a.Str("id");
        var group = a.Str("group");
        if ((id == null) == (group == null)) throw CliFail.Usage("ask needs a meeting id or a group, not both");
        var (hasKey, display) = await Ui(() => (app.Ai.HasKey, app.Settings.SpeakerDisplay));
        if (!hasKey) throw new CliFail(CliExit.Failed, "no AI service configured");
        try
        {
            if (id != null)
            {
                var s = await Meeting(id);
                var snapshot = app.Store.Snapshot(s.Id) ?? s;
                return new { answer = await MeetingQa.AskSessionAsync(app.Ai, snapshot, question, null, display, ct) };
            }
            var g = await Group(group!);
            var members = await Ui(() => app.Store.All.Where(x => app.Store.GroupOf(x.Id) == g.Id)
                .Select(x => app.Store.Snapshot(x.Id) ?? x).ToList());
            if (members.Count == 0) throw new CliFail(CliExit.Failed, $"group has no meetings: {g.Name}");
            return new { answer = await MeetingQa.AskGroupAsync(app.Ai, members, g.Name, question, null, display, ct) };
        }
        catch (Exception e) when (e is not (CliFail or AiException or OperationCanceledException))
        {
            throw new CliFail(CliExit.Failed, "AI request failed: " + e.GetType().Name);
        }
    }

    private async Task<object?> Translate(CliArgs a)
    {
        var text = a.Need("text");
        var from = a.Str("from") ?? Languages.FromRecognizer(null, text);
        var to = a.Str("to") ?? await Ui(() => app.Settings.Target == "auto"
            ? Languages.FollowSystemTarget(from, [CultureInfo.CurrentUICulture.Name])
            : app.Settings.Target);
        string? translated;
        try
        {
            translated = await app.Translator.Translate(text, from, to, TranslationService.Kind.Sentence);
        }
        catch (Exception e) when (e is not (AiException or OperationCanceledException))
        {
            throw new CliFail(CliExit.Failed, "translation failed: " + e.GetType().Name);
        }
        if (translated == null) throw new CliFail(CliExit.Failed, "translation failed");
        return new { text = translated, from, to };
    }

    private async Task<object?> Import(CliArgs a, Func<CliMessage, Task> send, CancellationToken ct)
    {
        var file = Source(a.Need("file"), links: true);
        var keepAudio = a.Flag("keepAudio");
        var title = a.Str("title")?.Trim();
        var groupKey = a.Str("group");
        var notes = a.Flag("notes");
        var noWait = a.Flag("noWait");
        // Look the group up first: an unknown one should fail before minutes of importing, not after.
        var group = groupKey == null ? null : await Group(groupKey);
        var target = await Ui(() => app.Store.BeginMediaImport(group?.Id));

        string Save(Session session)
        {
            // The first published transcript and its auto-export must have the same title and group.
            if (!string.IsNullOrEmpty(title))
            {
                session.Title = title;
                session.Renamed = true;
            }
            return target.Save(session).Id;
        }

        var progress = new ProgressRelay(send);
        string id;
        try
        {
            id = await app.Ui(() => app.ImportMedia(file, keepAudio, Save, progress, ct));
        }
        catch (Exception e) when (e is not (CliFail or OperationCanceledException or ImportGroupMissingException))
        {
            throw new CliFail(CliExit.Failed, MediaReason("import", e));
        }
        finally
        {
            await progress.Drain();
        }
        if (!notes) return await Ui(() => new { id, title = app.Store.Get(id)?.DisplayTitle });
        await Ui(() =>
        {
            app.Notes.Generate(id);
            return true;
        });
        // The meeting is in either way: a notes failure is reported beside it rather than failing the import.
        var failure = noWait ? null : await WaitForNotes(id, ct);
        if (failure != null) await send(CliMessage.Log(failure));
        return await Ui(() =>
        {
            var s = app.Store.Get(id);
            return new { id, title = s?.DisplayTitle, notes = noWait ? null : s?.Notes, notesError = failure };
        });
    }

    private async Task<object?> Transcribe(CliArgs a, Func<CliMessage, Task> send, CancellationToken ct)
    {
        var file = Source(a.Need("file"), links: false);
        var progress = new ProgressRelay(send);
        Session s;
        try
        {
            s = await app.Ui(() => app.Transcribe(file, progress, ct));
        }
        catch (Exception e) when (e is not (CliFail or OperationCanceledException))
        {
            throw new CliFail(CliExit.Failed, MediaReason("transcription", e));
        }
        finally
        {
            await progress.Drain();
        }
        // The whole session as meetings are saved (lines with t, speaker, src): the tool formats it with CliFormat.
        return s;
    }

    /// A media argument: an http(s) link when allowed, else an absolute path to a file that exists.
    private static string Source(string file, bool links)
    {
        if (links && Uri.TryCreate(file, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
            return file;
        if (!Path.IsPathFullyQualified(file)) throw CliFail.Usage($"file path must be absolute: {file}");
        if (!File.Exists(file)) throw new CliFail(CliExit.NotFound, $"file not found: {file}");
        return file;
    }

    private async Task<object?> Rename(CliArgs a)
    {
        var s = await Meeting(a.Need("id"));
        var title = a.Need("title").Trim();
        await Ui(() =>
        {
            app.Store.Rename(s.Id, title);
            return true;
        });
        return new { id = s.Id, title };
    }

    private async Task<object?> Move(CliArgs a)
    {
        var ids = await Meetings(a);
        if (!a.Has("group")) throw CliFail.Usage("missing --group");
        var key = a.Str("group");
        var group = string.IsNullOrWhiteSpace(key) ? null : await Group(key);
        await Ui(() =>
        {
            app.Store.MoveToGroup(ids, group?.Id);
            return true;
        });
        return new { ids, group = group?.Name };
    }

    private async Task<object?> SetArchived(CliArgs a, bool archived)
    {
        var ids = await Meetings(a);
        await Ui(() =>
        {
            app.Store.SetArchived(ids, archived);
            return true;
        });
        return new { ids, archived };
    }

    private async Task<object?> Delete(CliArgs a)
    {
        if (!a.Flag("yes")) throw CliFail.Usage("delete needs --yes");
        var ids = await Meetings(a);
        await app.Ui(async () =>
        {
            await app.DeleteMeetings(ids);
            return true;
        });
        return new { deleted = ids };
    }

    private async Task<object?> Todo(CliArgs a)
    {
        var s = await Meeting(a.Need("id"));
        var index = a.NeedInt("index");
        if (!a.Has("done")) throw CliFail.Usage("missing done or undone");
        var done = a.Flag("done");
        // Look the item up and mark it in one go, so nothing changes the notes in between. Every copy of the item is
        // set, which also makes asking twice harmless.
        var text = await Ui(() =>
        {
            var notes = app.Store.Get(s.Id)?.Notes;
            var items = notes == null ? [] : TodoCenter.Items(notes);
            if (index < 1 || index > items.Count) return null;
            var item = items[index - 1];
            if (!app.Store.SetTodoDone(s.Id, item.Text, item.Owner, item.Due, done))
                throw new CliFail(CliExit.Failed, $"could not save to-do {index} in meeting {s.Id}");
            return item.Text;
        });
        if (text == null) throw new CliFail(CliExit.NotFound, $"to-do {index} not found in meeting {s.Id}");
        return new { id = s.Id, index, text, done };
    }

    private async Task<object?> CreateGroup(CliArgs a)
    {
        var name = a.Need("name");
        var g = await Ui(() => app.Store.CreateGroup(name));
        return new { id = g.Id, name = g.Name };
    }

    private async Task<object?> RenameGroup(CliArgs a)
    {
        var g = await Group(a.Need("group"));
        var name = a.Need("name");
        await Ui(() =>
        {
            app.Store.RenameGroup(g.Id, name);
            return true;
        });
        return new { id = g.Id, name = name.Trim() };
    }

    private async Task<object?> DeleteGroup(CliArgs a)
    {
        var g = await Group(a.Need("group"));
        await Ui(() =>
        {
            app.Store.DeleteGroup(g.Id);
            return true;
        });
        return new { id = g.Id, name = g.Name };
    }

    /// A meeting by id, prefix, `latest` or `live`, looked up in the app's in-memory store.
    private async Task<Session> Meeting(string key)
    {
        var (all, live) = await Ui(() => (app.Store.All, app.LiveId ?? app.Store.LiveId));
        var r = CliQuery.Resolve(all, key, live);
        if (r.Value != null) return r.Value;
        if (r.Candidates.Count > 1)
        {
            var candidates = r.Candidates.Select(s => new { id = s.Id, title = s.DisplayTitle }).ToList();
            throw new CliFail(CliExit.NotFound, $"ambiguous meeting id: {key}", new { candidates });
        }
        throw new CliFail(CliExit.NotFound, $"meeting not found: {key}");
    }

    /// The meetings of `ids` (or a single `id`), each resolved, without repeats.
    private async Task<List<string>> Meetings(CliArgs a)
    {
        var keys = a.Ids();
        var ids = new List<string>();
        foreach (var key in keys)
        {
            var id = (await Meeting(key)).Id;
            if (!ids.Contains(id)) ids.Add(id);
        }
        return ids;
    }

    private async Task<SessionGroup> Group(string key)
    {
        var groups = await Ui(() => app.Store.Groups);
        var r = CliQuery.ResolveGroup(groups, key);
        if (r.Value != null) return r.Value;
        if (r.Candidates.Count > 1)
        {
            var candidates = r.Candidates.Select(g => new { id = g.Id, title = g.Name }).ToList();
            throw new CliFail(CliExit.NotFound, $"ambiguous group: {key}", new { candidates });
        }
        throw new CliFail(CliExit.NotFound, $"group not found: {key}");
    }

    /// A short English reason for an AI failure; never the key, the prompt or the service's reply.
    private static string AiReason(AiException e) => e.Failure switch
    {
        AiFailure.NoKey => "no AI service configured",
        AiFailure.InvalidKey => "AI key rejected",
        AiFailure.RateLimited => "rate limited",
        _ => "AI request failed: " + e.Failure,
    };

    /// Progress reports turned into `progress` messages in the order they came, without blocking the reporter.
    private sealed class ProgressRelay(Func<CliMessage, Task> send) : IProgress<double>
    {
        private readonly object gate = new();
        private Task last = Task.CompletedTask;

        /// Queues a `progress` message behind the ones before it and returns at once: the importer reports from its
        /// own thread and must not wait for the pipe.
        public void Report(double value)
        {
            lock (gate) last = last.ContinueWith(_ => send(CliMessage.Progress(value)), TaskScheduler.Default).Unwrap();
        }

        /// Waits until every report so far has been sent (a failed send is left to the final message to notice).
        public async Task Drain()
        {
            Task pending;
            lock (gate) pending = last;
            try { await pending; }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
    }
}

/// A command that failed with an exit code; `Details` go out as the error message's data.
internal sealed class CliFail(int code, string message, object? data = null) : Exception(message)
{
    /// The exit code the tool ends with (see CliExit).
    public int Code { get; } = code;

    /// Extra data for the error message, such as the candidates of an ambiguous id.
    public object? Details { get; } = data;

    /// A usage error (exit code 2): a missing, mistyped or contradictory option.
    public static CliFail Usage(string message) => new(CliExit.Usage, message);
}

/// A request's options, read with the checks that turn a missing or mistyped one into a usage error.
internal sealed class CliArgs(Dictionary<string, JsonElement> args)
{
    private JsonElement? Get(string name) =>
        args.TryGetValue(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v : null;

    /// True when the option was given at all (even as null or "").
    public bool Has(string name) => args.ContainsKey(name);

    /// The option as text, null when it is missing or null; any other kind of value is a usage error.
    public string? Str(string name)
    {
        if (Get(name) is not { } v) return null;
        if (v.ValueKind != JsonValueKind.String) throw CliFail.Usage($"--{name} must be text");
        return v.GetString();
    }

    /// The option as text that is not blank; missing or blank is a usage error.
    public string Need(string name)
    {
        var s = Str(name);
        if (string.IsNullOrWhiteSpace(s)) throw CliFail.Usage($"missing --{name}");
        return s;
    }

    /// The option as true or false, false when missing; any other value is a usage error.
    public bool Flag(string name) => Get(name) switch
    {
        null => false,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => throw CliFail.Usage($"--{name} must be true or false"),
    };

    /// The option as a whole number that fits an int; missing or anything else is a usage error.
    public int NeedInt(string name)
    {
        if (Get(name) is not { } v) throw CliFail.Usage($"missing --{name}");
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n)) throw CliFail.Usage($"--{name} must be a whole number");
        return n;
    }

    /// `ids` as an array of text, or a single `id`; at least one.
    public List<string> Ids()
    {
        var list = new List<string>();
        if (Get("ids") is { } v)
        {
            if (v.ValueKind != JsonValueKind.Array) throw CliFail.Usage("--ids must be a list");
            foreach (var e in v.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(e.GetString()))
                    throw CliFail.Usage("ids must be text");
                list.Add(e.GetString()!);
            }
        }
        else if (Str("id") is { Length: > 0 } one) list.Add(one);
        if (list.Count == 0) throw CliFail.Usage("missing meeting ids");
        return list;
    }
}
