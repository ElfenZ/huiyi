using System.IO.Pipes;

namespace HuiYi.Cli;

/// The app's end of the channel: accepts connections from the `huiyi` tool, many at once (a `follow` stays open while
/// other commands come and go), reads one request from each and answers it through CliCommands.
public sealed class CliServer : IAsyncDisposable
{
    /// How long to wait for the tool to hang up after the final message, so it reads every line before the pipe goes.
    private static readonly TimeSpan HangUpWait = TimeSpan.FromSeconds(2);

    /// The longest request line accepted: a real one is a few hundred bytes; this keeps a broken client from filling memory.
    internal const int MaxRequestBytes = 1 << 20;

    /// How long a client has to send its request line before the connection is dropped.
    private static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(10);

    /// The pause before trying to open the channel again after it could not be opened.
    private static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(1);

    private readonly CliCommands commands;
    private readonly string pipeName;
    private readonly CancellationTokenSource shutdown = new();
    private readonly object gate = new();
    private readonly HashSet<Stream> pipes = [];
    private readonly HashSet<Task> connections = [];
    private Task? acceptLoop;
    private bool disposed;

    /// `roamingFolder` names the channel (Paths.Roaming by default, the folder the app keeps its meetings in).
    public CliServer(ICliApp app, string? roamingFolder = null)
    {
        commands = new CliCommands(app);
        pipeName = CliProtocol.PipeName(roamingFolder ?? Paths.Roaming);
    }

    /// Starts accepting connections. Calling it again does nothing.
    public void Start()
    {
        lock (gate)
        {
            if (disposed || acceptLoop != null) return;
            acceptLoop = Task.Run(() => AcceptLoop(shutdown.Token));
        }
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                CliProtocol.PrepareChannel(pipeName);
                // CurrentUserOnly: on the Mac .NET also checks the connecting process's user id (getpeereid) and
                // refuses anyone else, on top of the owner-only folder and socket.
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                CliProtocol.LockChannel(pipeName);
                if (!Track(pipe)) return;
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (Exception e)
            {
                // Closing, or the channel can't be opened (another copy of the app owns it, no permission, short of
                // handles): the app must keep running either way, so note the kind of failure and try again later.
                if (pipe != null)
                {
                    Untrack(pipe);
                    await DisposeQuietly(pipe);
                }
                if (ct.IsCancellationRequested) return;
                Log.Debug($"cli: channel unavailable {e.GetType().Name}");
                try { await Task.Delay(RetryPause, ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            var task = Task.Run(() => Serve(pipe, ct));
            lock (gate) connections.Add(task);
            _ = task.ContinueWith(t => { lock (gate) connections.Remove(t); }, TaskScheduler.Default);
        }
    }

    private static async Task DisposeQuietly(Stream s)
    {
        try { await s.DisposeAsync(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private bool Track(Stream pipe)
    {
        lock (gate)
        {
            if (!disposed) return pipes.Add(pipe);
        }
        pipe.Dispose();
        return false;
    }

    private void Untrack(Stream pipe)
    {
        lock (gate) pipes.Remove(pipe);
    }

    /// One connection: read the request, run it, send its messages one line at a time, hang up.
    private async Task Serve(NamedPipeServerStream pipe, CancellationToken appCt)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(appCt);
        var writer = new StreamWriter(pipe, CliProtocol.Utf8, 4096, leaveOpen: true) { NewLine = "\n" };
        // Never disposed: a late progress report may still call Send after the connection is gone.
        var sendGate = new SemaphoreSlim(1, 1);
        var ended = false;

        void Cancel()
        {
            try { connection.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        // Messages come from the command and from event handlers (follow): one line at a time, nothing after the end.
        async Task Send(CliMessage m)
        {
            if (Volatile.Read(ref ended)) return;
            await sendGate.WaitAsync();
            try
            {
                if (ended) return;
                await writer.WriteLineAsync(CliProtocol.Write(m));
                await writer.FlushAsync();
                if (m.IsFinal) ended = true;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The tool went away: stop the command.
                ended = true;
                Cancel();
            }
            finally
            {
                sendGate.Release();
            }
        }

        try
        {
            var (line, tooLarge) = await ReadRequestLine(pipe, connection.Token);
            // The tool writes nothing after its request; reading on notices when it hangs up (Ctrl+C on `follow`).
            var hangUp = WatchHangUp(pipe, Cancel, connection.Token);
            var request = CliProtocol.ReadRequest(line);
            if (tooLarge)
            {
                await Send(CliMessage.Fail(CliExit.Usage, "request too large"));
            }
            else if (request == null)
            {
                await Send(CliMessage.Fail(CliExit.Usage, "bad request"));
            }
            else
            {
                try
                {
                    await commands.Run(request, Send, connection.Token);
                }
                catch (OperationCanceledException) when (connection.IsCancellationRequested)
                {
                    // The tool hung up or the app is closing: there is no one to tell.
                }
                catch (Exception e)
                {
                    Log.Debug($"cli: {request.Command} failed {e.GetType().Name}");
                    await Send(CliMessage.Fail(CliExit.Failed, "internal error: " + e.GetType().Name));
                }
            }
            if (!ended && !appCt.IsCancellationRequested) await Send(CliMessage.Fail(CliExit.Failed, "no result"));
            await Task.WhenAny(hangUp, Task.Delay(HangUpWait, appCt)).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The tool or the app went away mid-request, or sent no request in time.
        }
        finally
        {
            Volatile.Write(ref ended, true);
            Untrack(pipe);
            await DisposeQuietly(pipe);
        }
    }

    /// The first line of the connection (UTF-8, without the newline), read byte by byte up to MaxRequestBytes and within
    /// RequestWait. `TooLarge` when no newline came within the cap; the line is null when the client hung up first.
    /// Throws OperationCanceledException when the client is too slow or the app closes.
    internal static async Task<(string? Line, bool TooLarge)> ReadRequestLine(Stream pipe, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(RequestWait);
        var bytes = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var n = await pipe.ReadAsync(buffer, wait.Token);
            if (n == 0) return (bytes.Length == 0 ? null : CliProtocol.Utf8.GetString(bytes.ToArray()), false);
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, n);
            var take = newline < 0 ? n : newline;
            if (bytes.Length + take > MaxRequestBytes) return (null, true);
            bytes.Write(buffer, 0, take);
            // Anything after the newline is ignored: one request per connection.
            if (newline >= 0) return (CliProtocol.Utf8.GetString(bytes.ToArray()), false);
        }
    }

    /// Reads and discards whatever else the client sends until it hangs up, then calls `hungUp`.
    private static Task WatchHangUp(Stream pipe, Action hungUp, CancellationToken ct) => Task.Run(async () =>
    {
        var buffer = new byte[4096];
        try
        {
            while (await pipe.ReadAsync(buffer, ct) > 0) { }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        hungUp();
    });

    /// Stops accepting and closes every open connection without a final message: the tool reports "app closed".
    public async ValueTask DisposeAsync()
    {
        Task? loop;
        Stream[] open;
        Task[] running;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            loop = acceptLoop;
            open = pipes.ToArray();
            pipes.Clear();
        }
        shutdown.Cancel();
        foreach (var p in open) await DisposeQuietly(p);
        // Neither the loop nor a connection may fail the app's shutdown.
        if (loop != null) await loop.ContinueWith(_ => { }, TaskScheduler.Default);
        lock (gate) running = connections.ToArray();
        await Task.WhenAll(running).ContinueWith(_ => { }, TaskScheduler.Default);
        shutdown.Dispose();
    }
}
