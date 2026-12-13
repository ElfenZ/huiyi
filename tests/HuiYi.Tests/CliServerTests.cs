using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using HuiYi.Cli;

namespace HuiYi.Tests;

/// The app end of the channel: a real pipe between CliClient and CliServer over a fake app.
public sealed class CliServerTests : IAsyncLifetime
{
    private const string A = "20261201-100000-aaaa";
    private readonly FakeCliApp app = new();
    private CliServer server = null!;
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

    public Task InitializeAsync()
    {
        app.Add(A, "周会", null, "第一句");
        server = new CliServer(app, app.Roaming);
        server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        timeout.Dispose();
        app.Dispose();
    }

    private static Dictionary<string, JsonElement> Args(object args) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!;

    private Task<int> Run(string command, object args, Action<CliMessage>? onMessage = null) =>
        new CliClient(app.Roaming, null).RunAsync(new CliRequest(command, Args(args)), onMessage ?? (_ => { }), timeout.Token);

    [Fact]
    public async Task RenameRoundTrip()
    {
        var code = await Run("rename", new { id = "20261201", title = "新名字" });
        Assert.Equal(0, code);
        Assert.Equal("新名字", app.Store.Get(A)!.Title);
    }

    [Fact]
    public async Task UnknownCommandIsUsageError()
    {
        CliMessage? last = null;
        var code = await Run("fly", new { }, m => last = m);
        Assert.Equal(2, code);
        Assert.Equal("error", last?.Kind);
        Assert.Equal(2, last?.Code);
    }

    [Fact]
    public async Task DeleteNeedsYes()
    {
        Assert.Equal(2, await Run("delete", new { ids = new[] { A } }));
        Assert.NotNull(app.Store.Get(A));
        Assert.Equal(0, await Run("delete", new { ids = new[] { A }, yes = true }));
        Assert.Null(app.Store.Get(A));
    }

    [Fact]
    public async Task FollowStreamsLinesThenEnds()
    {
        await app.StartListening(null);
        app.Say("一");
        var lines = new List<string>();
        var kinds = new List<string>();
        var code = await Run("follow", new { fromStart = true }, m =>
        {
            kinds.Add(m.Kind);
            if (m.Kind != "line") return;
            lines.Add(m.Data!.Value.GetProperty("src").GetString()!);
            // The first line means follow has subscribed: say one more, and stop after it arrives.
            if (lines.Count == 1) app.Say("二");
            else if (lines.Count == 2) _ = app.StopListening();
        });
        Assert.Equal(0, code);
        Assert.Equal(["一", "二"], lines);
        Assert.Equal(["line", "line", "result"], kinds);
    }

    [Fact]
    public async Task ServesTwoConnectionsAtOnce()
    {
        await app.StartListening(null);
        app.Say("一");
        var following = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var follow = Run("follow", new { fromStart = true }, m =>
        {
            if (m.Kind == "line") following.TrySetResult();
        });
        await following.Task.WaitAsync(timeout.Token);
        Assert.Equal(0, await Run("rename", new { id = A, title = "同时改名" }));
        Assert.Equal("同时改名", app.Store.Get(A)!.Title);
        Assert.False(follow.IsCompleted);
        await app.StopListening();
        Assert.Equal(0, await follow);
    }
    /// Sends raw bytes as the request (written alongside, since the server may answer before reading them all) and
    /// returns the one message that comes back.
    private async Task<CliMessage?> Raw(byte[] request)
    {
        await using var pipe = new NamedPipeClientStream(".", CliProtocol.PipeName(app.Roaming), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token);
        var writing = Task.Run(async () =>
        {
            try { await pipe.WriteAsync(request, timeout.Token); }
            catch (IOException) { }
        });
        using var reader = new StreamReader(pipe, CliProtocol.Utf8, false, 4096, leaveOpen: true);
        var line = await reader.ReadLineAsync(timeout.Token);
        await writing;
        return CliProtocol.ReadMessage(line);
    }

    [Fact]
    public async Task GarbledRequestIsUsageError()
    {
        var m = await Raw(Encoding.UTF8.GetBytes("{not json\n"));
        Assert.Equal("error", m?.Kind);
        Assert.Equal(2, m?.Code);
        Assert.Equal("bad request", m?.Text);
    }

    [Fact]
    public async Task OversizedRequestIsRefused()
    {
        var huge = new byte[CliServer.MaxRequestBytes + 4096];
        Array.Fill(huge, (byte)'a');
        var m = await Raw(huge);
        Assert.Equal(2, m?.Code);
        Assert.Equal("request too large", m?.Text);
    }
}
