using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Layout;
using HuiYi.Cli;
using HuiYi.Localization;

namespace HuiYi.Mac;

/// The 命令行工具 row of the 通用 page: links `huiyi` to the huiyi-cli inside this app, in /usr/local/bin when the person
/// allows it, else in ~/.local/bin.
public sealed partial class SettingsWindow
{
    private const string SystemLink = "/usr/local/bin/huiyi";

    private static readonly string UserLink = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "huiyi");

    private TextBlock? cliState, cliHelp;
    private Button? cliBtn;
    private bool cliBusy;

    /// huiyi-cli beside this app's executable, or null in a dev build (nothing to link to).
    private static string? CliPath
    {
        get
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            var cli = dir == null ? null : Path.Combine(dir, "huiyi-cli");
            return cli != null && File.Exists(cli) ? cli : null;
        }
    }

    private Control BuildCli()
    {
        cliState = new TextBlock
        {
            FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        };
        cliHelp = Helper();
        cliBtn = new Button { VerticalAlignment = VerticalAlignment.Center };
        cliBtn.Click += (_, _) => OnCliClick();
        DockPanel.SetDock(cliBtn, Dock.Right);
        RenderCli();
        return Panel(Overline(L.T("命令行工具")), new DockPanel { Children = { cliBtn, cliState } }, cliHelp);
    }

    /// The link that points at this app's huiyi-cli, or null.
    private static string? InstalledLink()
    {
        var cli = CliPath;
        if (cli == null) return null;
        if (CliInstall.LinksTo(SystemLink, cli)) return SystemLink;
        return CliInstall.LinksTo(UserLink, cli) ? UserLink : null;
    }

    private void RenderCli()
    {
        if (cliState == null || cliHelp == null || cliBtn == null) return;
        var link = InstalledLink();
        cliBtn.IsEnabled = CliPath != null && !cliBusy;
        cliBtn.Content = link != null ? L.T("卸载") : L.T("安装 huiyi 命令");
        cliState.Text = link != null ? L.F("已安装：{0}", link) : L.T("未安装");
        if (CliPath == null) cliHelp.Text = L.T("当前不是安装版（开发版），没有命令行工具。");
        else if (link == UserLink)
            cliHelp.Text = L.F("已装到 {0}（没有写入 /usr/local/bin）。请把 ~/.local/bin 加入 PATH。", UserLink);
        else cliHelp.Text = L.T("在终端或脚本里用 huiyi 命令管理会议，输入 huiyi help 查看用法。");
    }

    private async void OnCliClick()
    {
        var cli = CliPath;
        if (cli == null || cliBusy) return;
        cliBusy = true;
        string? error = null;
        try
        {
            RenderCli();
            var link = InstalledLink();
            error = await Task.Run(() => link != null ? Uninstall(link) : Install(cli));
        }
        catch (Exception e)
        {
            Log.Debug($"cli: {e.GetType().Name}");
            error = e.Message;
        }
        finally
        {
            cliBusy = false;
        }
        try
        {
            RenderCli();
            if (error != null && cliHelp != null) cliHelp.Text = L.F("命令行工具操作失败：{0}", error);
        }
        catch (Exception e)
        {
            Log.Debug($"cli: render {e.GetType().Name}");
        }
    }

    /// Why `link` may not be replaced: something that is not our symlink is already there. Null when the path is free or ours.
    private static string? Blocked(string link) =>
        (File.Exists(link) || Directory.Exists(link) || new FileInfo(link).LinkTarget != null) && !CliInstall.IsCliLink(link)
            ? L.F("{0} 已存在，不是 huiyi 命令的链接，没有改动", link) : null;

    /// Links in /usr/local/bin through the administrator prompt; when that is refused or fails, in ~/.local/bin instead.
    /// Returns an error text, or null on success.
    private static string? Install(string cli)
    {
        var blocked = Blocked(SystemLink) ?? Blocked(UserLink);
        if (blocked != null) return blocked;
        var failed = Admin(CliInstall.LinkCommand(cli, SystemLink));
        if (failed == null) return null;
        Log.Debug($"cli: administrator link failed ({CliInstall.Brief(failed)}), using ~/.local/bin");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UserLink)!);
            if (new FileInfo(UserLink).LinkTarget != null || File.Exists(UserLink)) File.Delete(UserLink);
            File.CreateSymbolicLink(UserLink, cli);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// Removes `link` when it is a symlink to a huiyi-cli (never a real file someone else put there).
    private static string? Uninstall(string link)
    {
        if (!CliInstall.IsCliLink(link)) return null;
        try
        {
            File.Delete(link);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return link == SystemLink ? Admin($"rm -f {CliInstall.ShellQuote(link)}") : e.Message;
        }
    }

    /// Runs a shell line as administrator (the system password prompt). Null on success, else why it did not run.
    private static string? Admin(string shell)
    {
        var info = new ProcessStartInfo("/usr/bin/osascript") { RedirectStandardError = true, RedirectStandardOutput = true };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(CliInstall.AdminScript(shell));
        try
        {
            using var p = Process.Start(info)!;
            // Both pipes are read at once: a full one would stall the child while we wait on the other.
            var output = p.StandardOutput.ReadToEndAsync();
            var err = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            Task.WaitAll(output, err);
            return p.ExitCode == 0 ? null : err.Result.Trim();
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            return e.Message;
        }
    }
}
