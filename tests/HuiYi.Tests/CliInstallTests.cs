using HuiYi.Cli;
using Xunit;

namespace HuiYi.Tests;

public sealed class CliInstallTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "huiyi-cliinstall-" + Guid.NewGuid().ToString("N"));

    public CliInstallTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void PathAddAppendsOnceAndComparesCaseInsensitively()
    {
        var added = CliInstall.PathAdd(@"C:\a;%USERPROFILE%\b", @"C:\App\cli");
        Assert.Equal(@"C:\a;%USERPROFILE%\b;C:\App\cli", added);
        Assert.Equal(@"C:\a;C:\App\cli", CliInstall.PathAdd(@"C:\a;", @"C:\App\cli"));
        Assert.Equal(added, CliInstall.PathAdd(added, @"c:\app\CLI\"));
        Assert.Equal(@"C:\App\cli", CliInstall.PathAdd(null, @"C:\App\cli"));
    }

    [Fact]
    public void PathRemoveDropsEveryMatchAndKeepsTheRest()
    {
        Assert.Equal(@"C:\a;;%USERPROFILE%\b;;", CliInstall.PathRemove(@"C:\a;;C:\App\cli;%USERPROFILE%\b;;c:\app\cli\;", @"C:\App\cli"));
        Assert.False(CliInstall.PathHas(@"C:\a", @"C:\App\cli"));
        Assert.Equal("", CliInstall.PathRemove(null, @"C:\App\cli"));
    }

    [Fact]
    public void BundleOfFollowsSymlinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var macos = Path.Combine(dir, "HuiYi.app", "Contents", "MacOS");
        Directory.CreateDirectory(macos);
        var cli = Path.Combine(macos, "huiyi-cli");
        File.WriteAllText(cli, "x");
        var bin = Path.Combine(dir, "bin");
        Directory.CreateDirectory(bin);
        var link = Path.Combine(bin, "huiyi");
        File.CreateSymbolicLink(link, cli);
        Assert.Equal(Path.Combine(dir, "HuiYi.app"), CliInstall.BundleOf(cli));
        Assert.Equal(Path.Combine(dir, "HuiYi.app"), CliInstall.BundleOf(link));
        Assert.Null(CliInstall.BundleOf(Path.Combine(bin, "nothing")));
        Assert.True(CliInstall.LinksTo(link, cli));
        Assert.True(CliInstall.IsCliLink(link));
        Assert.False(CliInstall.LinksTo(cli, cli));
        Assert.False(CliInstall.IsCliLink(cli));
    }

    [Fact]
    public void AdminScriptQuotesPathsWithSpacesAndQuotes()
    {
        var shell = CliInstall.LinkCommand("/Applications/My \"App\".app/it's/huiyi-cli", "/usr/local/bin/huiyi");
        Assert.Equal("mkdir -p '/usr/local/bin' && "
            + "ln -sfn '/Applications/My \"App\".app/it'\\''s/huiyi-cli' '/usr/local/bin/huiyi'", shell);
        var script = CliInstall.AdminScript(shell);
        Assert.StartsWith("do shell script \"mkdir -p '/usr/local/bin'", script);
        Assert.Contains("My \\\"App\\\".app", script);
        Assert.EndsWith("\" with administrator privileges", script);
    }
}
