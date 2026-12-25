using System.Text.Json;
using HuiYi.Cli;
using HuiYi.CommandLine;
using CliArgs = HuiYi.CommandLine.CliArgs;

namespace HuiYi.Tests;

public class CliRequestTests
{
    private static readonly string Cwd = Path.Combine(Path.GetTempPath(), "huiyi-cwd");

    private static CliRequest Build(params string[] args) => CliRequests.BuildRequest(CliArgs.Parse(args), Cwd);

    private static ExitException Usage(params string[] args) =>
        Assert.Throws<ExitException>(() => Build(args));

    [Fact]
    public void TodoDoneAndUndoneUseTheTodoCommand()
    {
        var done = Build("todo", "done", "m1", "2");
        Assert.Equal("todo", done.Command);
        Assert.Equal("m1", done.Args["id"].GetString());
        Assert.Equal(2, done.Args["index"].GetInt32());
        Assert.Equal(JsonValueKind.True, done.Args["done"].ValueKind);
        Assert.Equal(JsonValueKind.False, Build("todo", "undone", "m1", "2").Args["done"].ValueKind);
    }

    [Fact]
    public void BadTodoIndexIsUsageError()
    {
        Assert.Equal(CliExitCodes.Usage, Usage("todo", "done", "m1", "0").Code);
        Assert.Equal(CliExitCodes.Usage, Usage("todo", "done", "m1", "x").Code);
        Assert.Equal(CliExitCodes.Usage, Usage("todo", "done", "m1").Code);
    }

    [Fact]
    public void MoveNoneSendsEmptyGroup()
    {
        var r = Build("move", "a", "b", "--group", "none");
        Assert.Equal("", r.Args["group"].GetString());
        Assert.Equal(["a", "b"], r.Args["ids"].EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("周会", Build("move", "a", "--group", "周会").Args["group"].GetString());
        Assert.Equal(CliExitCodes.Usage, Usage("move", "a").Code);
    }

    [Fact]
    public void DeleteNeedsYes()
    {
        Assert.Equal(CliExitCodes.Usage, Usage("delete", "a").Code);
        var r = Build("delete", "a", "--yes");
        Assert.Equal(JsonValueKind.True, r.Args["yes"].ValueKind);
    }

    [Fact]
    public void ImportMakesRelativePathsAbsoluteAndKeepsLinks()
    {
        var r = Build("import", "talk.mp4", "--title", "T", "--group", "导入", "--keep-audio");
        Assert.Equal(Path.GetFullPath("talk.mp4", Cwd), r.Args["file"].GetString());
        Assert.Equal("T", r.Args["title"].GetString());
        Assert.Equal("导入", r.Args["group"].GetString());
        Assert.Equal(JsonValueKind.True, r.Args["keepAudio"].ValueKind);
        Assert.Equal("https://x.test/a.mp4", Build("import", "https://x.test/a.mp4").Args["file"].GetString());
    }

    [Fact]
    public void AskWithGroupSendsGroupNotId()
    {
        var g = Build("ask", "--group", "周会", "进度如何?");
        Assert.Equal("周会", g.Args["group"].GetString());
        Assert.False(g.Args.ContainsKey("id"));
        Assert.Equal("进度如何?", g.Args["question"].GetString());
        var one = Build("ask", "latest", "进度如何?");
        Assert.Equal("latest", one.Args["id"].GetString());
        Assert.False(one.Args.ContainsKey("group"));
    }

    [Fact]
    public void OnlyWorkCommandsStartTheApp()
    {
        foreach (var c in new[] { "status", "stop", "follow" }) Assert.False(CliRequests.StartsApp(c));
        foreach (var c in new[] { "start", "rename", "import", "todo.done", "group.create" }) Assert.True(CliRequests.StartsApp(c));
    }

    [Fact]
    public void WindowsAppLaunchUsesShellExecuteSoPipesAreNotInherited()
    {
        var exe = AppLauncher.BuildStartInfo(@"C:\App\HuiYi.exe", ["--background", "--data", @"C:\d"], waitForExit: false, isWindows: true);
        Assert.True(exe.UseShellExecute);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Normal, exe.WindowStyle);
        Assert.Equal(["--background", "--data", @"C:\d"], exe.ArgumentList);

        var dll = AppLauncher.BuildStartInfo("dotnet", [@"C:\App\HuiYi.dll", "--background"], waitForExit: false, isWindows: true);
        Assert.True(dll.UseShellExecute);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, dll.WindowStyle);

        var unix = AppLauncher.BuildStartInfo("/app/HuiYi", ["--background"], waitForExit: false, isWindows: false);
        Assert.False(unix.UseShellExecute);
        Assert.Equal("/bin/sh", unix.FileName);
    }
}
