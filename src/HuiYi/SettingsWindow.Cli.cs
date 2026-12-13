using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using HuiYi.Cli;
using HuiYi.Localization;
using Microsoft.Win32;

namespace HuiYi.App;

/// The 命令行工具 row of the 通用 page: puts the folder with huiyi.exe on the user's PATH, or takes it off again.
public partial class SettingsWindow
{
    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout,
        out IntPtr result);

    /// The folder beside the running app: Velopack's `current` folder, which stays put across updates, whatever place the
    /// person chose to install into.
    private static string CliFolder => Path.Combine(AppContext.BaseDirectory, "cli");

    private static bool CliShipped => File.Exists(Path.Combine(CliFolder, "huiyi.exe"));

    private static bool CliOnPath => CliInstall.PathHas(ReadUserPath(out _), CliFolder);

    /// The user's PATH as stored, %VARIABLES% unexpanded (the Environment class would expand and so freeze them).
    private static string ReadUserPath(out RegistryValueKind kind)
    {
        kind = RegistryValueKind.ExpandString;
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        // No key or no Path value (a fresh account) reads as empty; GetValueKind throws for a missing value.
        if (key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value) return "";
        if (key.GetValueKind("Path") == RegistryValueKind.String) kind = RegistryValueKind.String;
        return value;
    }

    private void RenderCli()
    {
        if (!CliShipped)
        {
            UiText.Set(CliState, "Text", () => L.T("未添加到 PATH"));
            UiText.Set(CliHelp, "Text", () => L.T("当前不是安装版（开发版），没有命令行工具。"));
            CliBtn.IsEnabled = false;
            UiText.Set(CliBtn, "Content", () => L.T("添加到 PATH"));
            return;
        }
        var on = CliOnPath;
        UiText.Set(CliState, "Text", () => on ? L.T("已添加到 PATH") : L.T("未添加到 PATH"));
        UiText.Set(CliBtn, "Content", () => on ? L.T("从 PATH 移除") : L.T("添加到 PATH"));
        UiText.Set(CliHelp, "Text", CliHelpText);
        CliBtn.IsEnabled = true;
    }

    /// The help line under the button, in the current language.
    private static string CliHelpText() =>
        L.T("在终端或脚本里用 huiyi 命令管理会议，输入 huiyi help 查看用法。重新打开终端后生效。");

    private void Cli_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = ReadUserPath(out var kind);
            var next = CliInstall.PathHas(path, CliFolder) ? CliInstall.PathRemove(path, CliFolder) : CliInstall.PathAdd(path, CliFolder);
            using var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true)
                ?? Registry.CurrentUser.CreateSubKey("Environment");
            if (next.Length == 0) key.DeleteValue("Path", throwOnMissingValue: false);
            else key.SetValue("Path", next, kind);
            // Tells running programs (Explorer, which starts new terminals) to read the environment again; it can block
            // while one hangs, so not on the UI thread.
            Task.Run(() => SendMessageTimeout(new IntPtr(0xFFFF), WmSettingChange, IntPtr.Zero, "Environment", SmtoAbortIfHung, 1500,
                out _));
        }
        catch (Exception ex)
        {
            // The app has no information box without a cancel button, so the confirmation box carries the message.
            Dialog.Confirm(this, L.T("命令行工具"), L.F("命令行工具操作失败：{0}", ex.Message));
        }
        RenderCli();
    }
}
