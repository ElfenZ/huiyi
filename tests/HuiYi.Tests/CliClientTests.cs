using System.Text.Json;
using HuiYi.Cli;

namespace HuiYi.Tests;

/// The command-line end of the channel: naming, starting the app, and an app that goes away.
public sealed class CliClientTests : IDisposable
{
    private readonly FakeCliApp app = new();
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));

    public CliClientTests() => app.Add("20261201-100000-aaaa", "周会", null, "第一句");

    public void Dispose()
    {
        timeout.Dispose();
        app.Dispose();
    }

    private static CliRequest Request(string command, object args) =>
        new(command, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(args))!);

    [Fact]
    public void ChannelNameDependsOnDataFolder()
    {
        var a = CliProtocol.ChannelName("/Users/x/HuiYi");
        Assert.NotEqual(a, CliProtocol.ChannelName("/Users/y/HuiYi"));
        Assert.Equal(a, CliProtocol.ChannelName("/USERS/X/HuiYi"));
        Assert.Matches("^huiyi-[0-9a-f]{16}$", a);
    }

    [Fact]
    public void SocketPathDoesNotDependOnTheTempFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = CliProtocol.PipeName("/Users/x/HuiYi", "/Users/x");
        Assert.StartsWith("/Users/x/", path);
        Assert.EndsWith(CliProtocol.ChannelName("/Users/x/HuiYi") + ".sock", path);
        // A home too deep for a socket address falls back to a per-user folder under /tmp.
        var deep = CliProtocol.PipeName("/Users/x/HuiYi", "/" + new string('h', 90));
        Assert.Matches(@"^/tmp/huiyi-\d+/huiyi-[0-9a-f]{16}\.sock$", deep);
    }

    [Fact]
    public async Task ConnectsWhenTheToolSeesAnotherTempFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        var before = Environment.GetEnvironmentVariable("TMPDIR");
        var other = Directory.CreateTempSubdirectory("HuiYi-tmpdir-").FullName;
        await using var server = new CliServer(app, app.Roaming);
        try
        {
            server.Start();
            // The app came from LaunchServices, the tool from an SSH shell or a sandbox with its own TMPDIR.
            Environment.SetEnvironmentVariable("TMPDIR", other + "/");
            var code = await new CliClient(app.Roaming, null) { ConnectTimeout = TimeSpan.FromSeconds(5) }
                .RunAsync(Request("status", new { }), _ => { }, timeout.Token);
            Assert.Equal(0, code);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", before);
            // Not recursive: a test running meanwhile may have made its own temp folder in there.
            try { Directory.Delete(other); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task StartsAppWhenChannelMissing()
    {
        await using var server = new CliServer(app, app.Roaming);
        var launches = 0;
        var client = new CliClient(app.Roaming, () =>
        {
            launches++;
            // The app takes a moment to come up after it is launched.
            _ = Task.Delay(500).ContinueWith(_ => server.Start(), TaskScheduler.Default);
            return Task.CompletedTask;
        });
        var code = await client.RunAsync(Request("status", new { }), _ => { }, timeout.Token);
        Assert.Equal(0, code);
        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task UnreachableWithoutAppIsExitThree()
    {
        CliMessage? last = null;
        var launches = 0;
        var client = new CliClient(app.Roaming, () => { launches++; return Task.CompletedTask; })
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            LaunchWait = TimeSpan.FromMilliseconds(300),
        };
        var code = await client.RunAsync(Request("status", new { }), m => last = m, timeout.Token);
        Assert.Equal(3, code);
        Assert.Equal(1, launches);
        Assert.Equal(3, last?.Code);
    }

    [Fact]
    public async Task ServerGoneMidStreamEndsCleanly()
    {
        var server = new CliServer(app, app.Roaming);
        server.Start();
        await app.StartListening(null);
        app.Say("一");
        var following = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CliMessage? last = null;
        var run = new CliClient(app.Roaming, null).RunAsync(Request("follow", new { fromStart = true }), m =>
        {
            last = m;
            if (m.Kind == "line") following.TrySetResult();
        }, timeout.Token);
        await following.Task.WaitAsync(timeout.Token);
        await server.DisposeAsync();
        Assert.Equal(1, await run);
        Assert.Equal("error", last?.Kind);
        Assert.Equal("app closed", last?.Text);
    }
}
