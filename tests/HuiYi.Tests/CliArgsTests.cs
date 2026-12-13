using HuiYi.CommandLine;

namespace HuiYi.Tests;

public class CliArgsTests
{
    [Fact]
    public void ParsesTwoWordCommands()
    {
        var notes = CliArgs.Parse(["notes", "generate", "abc", "--no-wait"]);
        Assert.Equal("notes.generate", notes.Command);
        Assert.Equal(["abc"], notes.Positional);
        Assert.True(notes.Has("no-wait"));

        Assert.Equal("todo.done", CliArgs.Parse(["todo", "done", "m1", "2"]).Command);
        Assert.Equal("group.create", CliArgs.Parse(["group", "create", "周会"]).Command);
        // `notes ID` is the read command, its id is not a subcommand.
        var read = CliArgs.Parse(["notes", "latest"]);
        Assert.Equal("notes", read.Command);
        Assert.Equal(["latest"], read.Positional);
    }

    [Fact]
    public void ParsesOptionsAndEquals()
    {
        var p = CliArgs.Parse(["list", "--limit", "5", "--group=周会", "--json", "-o", "/tmp/x"]);
        Assert.Null(p.Error);
        Assert.Equal("list", p.Command);
        Assert.Equal("5", p.Value("limit"));
        Assert.Equal("周会", p.Value("group"));
        Assert.True(p.Has("json"));
        Assert.Null(p.Value("json"));
        Assert.Equal("/tmp/x", p.Value("o"));
        Assert.Empty(p.Positional);
    }

    [Fact]
    public void OptionsMayComeBeforeTheCommand()
    {
        var p = CliArgs.Parse(["--data", "/d", "show", "latest"]);
        Assert.Equal("show", p.Command);
        Assert.Equal("/d", p.Value("data"));
        Assert.Equal(["latest"], p.Positional);
    }

    [Fact]
    public void DoubleDashStopsOptions()
    {
        var p = CliArgs.Parse(["search", "--", "--json", "x"]);
        Assert.Null(p.Error);
        Assert.False(p.Has("json"));
        Assert.Equal(["--json", "x"], p.Positional);
    }

    [Fact]
    public void MissingValueIsError()
    {
        Assert.NotNull(CliArgs.Parse(["list", "--limit"]).Error);
        Assert.NotNull(CliArgs.Parse(["list", "--limit", "--json"]).Error);
    }

    [Fact]
    public void UnknownOptionIsError()
    {
        Assert.Contains("--nope", CliArgs.Parse(["list", "--nope"]).Error);
        Assert.NotNull(CliArgs.Parse(["list", "--json=1"]).Error);
    }
}
