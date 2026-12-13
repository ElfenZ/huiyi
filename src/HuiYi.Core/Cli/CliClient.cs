using System.IO.Pipes;

namespace HuiYi.Cli;

/// The `huiyi` tool's end of the channel: connects to the app of one data folder (starting it when it isn't running),
/// sends one request and hands every message back until the final `result` or `error`.
public sealed class CliClient(string roamingFolder, Func<Task>? launchApp)
{
    private readonly string pipeName = CliProtocol.PipeName(roamingFolder);

    /// How long to wait for a running app to answer before trying to start it.
    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(1);

    /// How long a just-launched app has to open the channel.
    internal TimeSpan LaunchWait { get; init; } = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(100);

    /// Sends `r` and returns the exit code: 0 after `result`, the error's code after `error`, 3 when no app could be
    /// reached, 1 when the app hung up before finishing ("app closed"). Every message, including a made-up `error` for
    /// those last two cases, goes to `onMessage`.
    public async Task<int> RunAsync(CliRequest r, Action<CliMessage> onMessage, CancellationToken ct)
    {
        var (pipe, reason) = await Connect(ct);
        if (pipe == null)
        {
            onMessage(CliMessage.Fail(CliExit.Unreachable, reason));
            return CliExit.Unreachable;
        }
        await using (pipe)
        {
            using var reader = new StreamReader(pipe, CliProtocol.Utf8, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, CliProtocol.Utf8, 4096, leaveOpen: true) { NewLine = "\n" };
            try
            {
                await writer.WriteLineAsync(CliProtocol.Write(r).AsMemory(), ct);
                await writer.FlushAsync(ct);
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    var m = CliProtocol.ReadMessage(line);
                    if (m == null) continue;
                    onMessage(m);
                    if (m.Kind == "result") return CliExit.Ok;
                    if (m.Kind == "error") return m.Code == CliExit.Ok ? CliExit.Failed : m.Code;
                }
            }
            catch (IOException)
            {
                // The pipe broke: the same as the app hanging up.
            }
        }
        onMessage(CliMessage.Fail(CliExit.Failed, "app closed"));
        return CliExit.Failed;
    }

    /// The connected pipe, or null and why not. `launchApp` is called at most once.
    private async Task<(NamedPipeClientStream? Pipe, string Reason)> Connect(CancellationToken ct)
    {
        var pipe = await TryConnect(ConnectTimeout, ct);
        if (pipe != null) return (pipe, "");
        if (launchApp == null) return (null, "HuiYi is not running");
        try
        {
            await launchApp();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (null, "could not start HuiYi: " + e.Message);
        }
        pipe = await TryConnect(LaunchWait, ct);
        return pipe != null ? (pipe, "") : (null, "HuiYi did not answer after it was started");
    }

    /// Keeps trying until `timeout` is up: ConnectAsync waits for a missing channel itself, and a refused or broken
    /// attempt (a stale socket of an app that crashed, the app still starting) is tried again shortly after.
    private async Task<NamedPipeClientStream?> TryConnect(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return null;
            // CurrentUserOnly: .NET refuses an app (or impostor) running as another user.
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync((int)Math.Ceiling(left.TotalMilliseconds), ct);
                return pipe;
            }
            catch (TimeoutException)
            {
                await pipe.DisposeAsync();
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync();
                await Task.Delay(RetryPause, ct);
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }
    }
}
