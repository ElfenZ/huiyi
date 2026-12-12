using HuiYi.Localization;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HuiYi.Setup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        L.SetLanguage("auto");
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
    }
}

/// One page: where to install, and an install button. The work is Velopack's Setup.exe (embedded),
/// run silently with installto; it makes the shortcuts and the Apps & features entry, and the app
/// updates itself in place afterwards.
internal sealed class SetupForm : Form
{
    private const string PackId = "HuiYi.App";
    private const string MainExe = "HuiYi.exe";
    private const string InstalledExe = @"current\HuiYi.exe";
    private const string UpdaterExe = "Update.exe";
    private const string LauncherExe = "会译.exe";
    private const string InstalledManifest = @"current\sq.version";
    private static readonly Version BuildVersion = typeof(SetupForm).Assembly.GetName().Version;
    private static readonly string TargetVersion = BuildVersion.ToString(3);
    private static readonly Color Accent = Color.FromArgb(0x11, 0x9C, 0x7A);
    private static readonly Color Ink = Color.FromArgb(0x1E, 0x22, 0x35);
    private static readonly Color Grey = Color.FromArgb(0x6B, 0x70, 0x80);

    private readonly TextBox pathBox;
    private readonly Button browseBtn;
    private readonly Button installBtn;
    private readonly Button cancelBtn;
    private readonly Label statusLabel;
    private readonly ProgressBar progress;
    private readonly string existing;
    private bool installing;

    public SetupForm()
    {
        SuspendLayout();
        Text = L.T("安装 会译");
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Microsoft YaHei UI", 9.5f);
        BackColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        // Coordinates and padding below are authored at 96 DPI. Set this before the first layout
        // so Windows scales fonts and controls together on high-DPI displays.
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(560, 400);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowOnly;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 8,
            Padding = new Padding(28, 24, 28, 20), Margin = Padding.Empty,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 8; i++)
            layout.RowStyles.Add(new RowStyle(i == 6 ? SizeType.Percent : SizeType.AutoSize, i == 6 ? 100 : 0));
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var logo = new PictureBox
        {
            Image = new Icon(Icon, 64, 64).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom,
            Size = new Size(56, 56), Margin = new Padding(0, 0, 16, 0),
        };
        var heading = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty,
        };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var titleRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = Padding.Empty,
        };
        var title = new Label
        {
            Text = L.T("安装 会译"), Font = new Font(Font.FontFamily, 16f, FontStyle.Bold), ForeColor = Ink,
            AutoSize = true, Margin = new Padding(0, 0, 12, 0),
        };
        var versionLabel = new Label
        {
            Text = L.F("版本 {0}.{1}.{2}", BuildVersion.Major, BuildVersion.Minor, BuildVersion.Build), ForeColor = Grey,
            AutoSize = true, Margin = new Padding(0, 9, 0, 0),
        };
        titleRow.Controls.AddRange([title, versionLabel]);
        var subtitle = new Label
        {
            Text = L.T("Windows 上的 AI 会议助手：实时字幕与翻译、AI 纪要、同声传译"),
            ForeColor = Grey, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0, 8, 0, 0),
            MaximumSize = new Size(432, 0),
        };
        heading.Controls.Add(titleRow, 0, 0);
        heading.Controls.Add(subtitle, 0, 1);
        header.Controls.Add(logo, 0, 0);
        header.Controls.Add(heading, 1, 0);
        layout.Controls.Add(header, 0, 0);
        var where = new Label
        {
            Text = L.T("安装位置"), ForeColor = Ink, Font = new Font(Font, FontStyle.Bold),
            AutoSize = true, Margin = new Padding(0, 24, 0, 8),
        };
        layout.Controls.Add(where, 0, 1);
        existing = InstalledAt();
        var pathRow = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty,
        };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        pathBox = new TextBox
        {
            Text = existing ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), PackId),
            Dock = DockStyle.Fill, Margin = new Padding(0, 4, 10, 4),
        };
        browseBtn = FlatButton(L.T("浏览…"), false);
        browseBtn.AutoSize = true;
        browseBtn.MinimumSize = new Size(86, 32);
        browseBtn.Margin = Padding.Empty;
        browseBtn.Click += (_, _) => Browse();
        pathRow.Controls.Add(pathBox, 0, 0);
        pathRow.Controls.Add(browseBtn, 1, 0);
        layout.Controls.Add(pathRow, 0, 2);
        var help = new Label
        {
            Text = existing != null
                ? L.T("已经安装在这里，将覆盖安装为这个版本。要换位置，请先在 Windows「设置 › 应用」里卸载会译。")
                : L.T("程序约 300 MB；首次启动还会下载约 260 MB 的识别模型。装在当前用户下，不需要管理员权限，之后会自动更新。"),
            ForeColor = Grey, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0, 10, 0, 0),
            MaximumSize = new Size(504, 0),
        };
        layout.Controls.Add(help, 0, 3);
        if (existing != null)
        {
            pathBox.ReadOnly = true;
            browseBtn.Enabled = false;
        }
        progress = new ProgressBar
        {
            Style = ProgressBarStyle.Marquee, Dock = DockStyle.Top, Height = 6,
            Margin = new Padding(0, 18, 0, 0), Visible = false,
        };
        layout.Controls.Add(progress, 0, 4);
        statusLabel = new Label
        {
            ForeColor = Grey, AutoSize = true, Dock = DockStyle.Top, Margin = new Padding(0, 10, 0, 0),
            MaximumSize = new Size(504, 0),
        };
        layout.Controls.Add(statusLabel, 0, 5);
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Margin = new Padding(0, 20, 0, 0),
        };
        installBtn = FlatButton(existing != null ? L.T("更新") : L.T("安装"), true);
        installBtn.AutoSize = true;
        installBtn.MinimumSize = new Size(100, 36);
        installBtn.Margin = Padding.Empty;
        installBtn.Click += async (_, _) => await Install();
        cancelBtn = FlatButton(L.T("取消"), false);
        cancelBtn.AutoSize = true;
        cancelBtn.MinimumSize = new Size(100, 36);
        cancelBtn.Margin = new Padding(0, 0, 10, 0);
        cancelBtn.Click += (_, _) => Close();
        actions.Controls.AddRange([installBtn, cancelBtn]);
        layout.Controls.Add(actions, 0, 7);
        AcceptButton = installBtn;
        Shown += (_, _) =>
        {
            ActiveControl = installBtn;
            pathBox.SelectionStart = pathBox.Text.Length;
            pathBox.SelectionLength = 0;
        };
        CancelButton = cancelBtn;
        FormClosing += (_, e) => { if (installing && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
        Controls.Add(layout);
        ResumeLayout(true);
    }

    private Button FlatButton(string text, bool primary)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink,
        };
        b.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(0xD5, 0xD9, 0xE3);
        b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(0x0E, 0x87, 0x6A) : Color.FromArgb(0xF3, 0xF5, 0xF9);
        return b;
    }

    /// Where Velopack installed it before (its Apps & features entry), if anywhere.
    private static string InstalledAt()
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{PackId}");
        var dir = key?.GetValue("InstallLocation") as string;
        // The manifest identifies an incomplete HuiYi installation even when its root files are gone.
        return dir != null && ReadInstalledVersion(dir) != null ? dir : null;
    }

    private void Browse()
    {
        using var dialog = new FolderBrowserDialog { Description = L.T("选择安装会译的文件夹"), ShowNewFolderButton = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var chosen = dialog.SelectedPath;
        // A folder with other things in it gets its own 会译 subfolder, so uninstalling never touches them.
        var name = Path.GetFileName(chosen.TrimEnd('\\'));
        var empty = !Directory.EnumerateFileSystemEntries(chosen).Any();
        pathBox.Text = empty || name.Equals("HuiYi", StringComparison.OrdinalIgnoreCase) ? chosen : Path.Combine(chosen, "HuiYi");
    }

    /// Can we write there without administrator rights? (Program Files can't: nor could updates later.)
    private static bool Writable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".huiyi-write-test-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task Install()
    {
        var dir = pathBox.Text.Trim();
        if (dir.Length == 0 || !Path.IsPathRooted(dir))
        {
            MessageBox.Show(this, L.T("请选择一个完整的文件夹路径，例如 D:\\Apps\\HuiYi。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        dir = Path.GetFullPath(dir);
        var closeApp = TargetProcesses(dir).Any(p => p.IsApp);
        if (closeApp && MessageBox.Show(this, L.T("会译正在运行，安装前需要先关闭它（正在记录的会议会被中断）。\n\n现在关闭并继续吗？"), Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        installing = true;
        installBtn.Enabled = cancelBtn.Enabled = browseBtn.Enabled = pathBox.Enabled = false;
        progress.Visible = true;
        statusLabel.Text = L.T("正在等待安装目录就绪…");
        var (ok, error) = await Task.Run(() => RunVelopack(dir, closeApp, () =>
            BeginInvoke((Action)(() => statusLabel.Text = L.T("正在安装，大约需要半分钟…")))));
        progress.Visible = false;
        if (!ok)
        {
            installing = false;
            statusLabel.Text = "";
            MessageBox.Show(this, L.T("安装没有成功：") + error, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            installBtn.Enabled = cancelBtn.Enabled = true;
            browseBtn.Enabled = pathBox.Enabled = existing == null;
            return;
        }
        statusLabel.Text = L.T("安装完成，正在打开会译…");
        var app = Path.Combine(dir, InstalledExe);
        try { if (File.Exists(app)) Process.Start(new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(app) }); }
        catch { }
        await Task.Delay(1200);
        installing = false;
        Close();
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int size);

    private static IEnumerable<(Process Process, string Name, bool IsApp)> TargetProcesses(string dir)
    {
        foreach (var file in new[] { MainExe, UpdaterExe, LauncherExe })
        {
            var isApp = file == MainExe;
            var name = Path.GetFileNameWithoutExtension(file);
            var expected = Path.Combine(dir, isApp ? InstalledExe : file);
            var portableApp = isApp ? Path.Combine(dir, file) : null;
            var running = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in running)
                {
                    // Query the executable across bitness without requiring terminate rights. Keep the
                    // handle open while yielding so this PID cannot be reused during the close attempt.
                    using var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
                    if (handle.IsInvalid) continue;
                    var image = new StringBuilder(32768);
                    var length = image.Capacity;
                    if (QueryFullProcessImageName(handle, 0, image, ref length))
                    {
                        var executable = image.ToString();
                        if (string.Equals(executable, expected, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(executable, portableApp, StringComparison.OrdinalIgnoreCase))
                            yield return (process, file, isApp);
                    }
                }
            }
            finally
            {
                foreach (var process in running) process.Dispose();
            }
        }
    }

    private static bool IsCleanupCommand(string commandLine, string dir)
    {
        if (string.IsNullOrEmpty(commandLine)) return false;
        var match = Regex.Match(commandLine, @"(?:^|\s)/C\s+choice /C Y /N /D Y /T 3 & rmdir /s /q ""([^""]+)""\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success) return false;
        try
        {
            return string.Equals(Path.GetFullPath(match.Groups[1].Value).TrimEnd('\\'),
                dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
        {
            return false;
        }
    }

    private static bool HasScheduledCleanup(string dir)
    {
        // Query only the Velopack 1.2.161 cleanup pattern, then match its exact destination.
        using var search = new ManagementObjectSearcher(@"root\cimv2", "SELECT CommandLine FROM Win32_Process " +
            "WHERE Name = 'cmd.exe' AND CommandLine LIKE '%choice /C Y /N /D Y /T 3 & rmdir /s /q %'");
        using var processes = search.Get();
        foreach (ManagementBaseObject process in processes)
        {
            using (process)
                if (IsCleanupCommand(process["CommandLine"] as string, dir)) return true;
        }
        return false;
    }

    private static string WaitForTarget(string dir)
    {
        // The updater can exit as it spawns the detached cleanup. Require a quiet window, then
        // separately check that the exact command for this directory is no longer running.
        var timeout = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        var previous = TargetState(dir);
        string[] running;
        var cleanup = false;
        do
        {
            running = TargetProcesses(dir).Select(p => p.Name).Distinct().ToArray();
            var state = TargetState(dir);
            if (running.Length > 0 || previous != state) quiet.Restart();
            previous = state;
            if (quiet.ElapsedMilliseconds >= 4000)
            {
                // Keep the preflight bounded even if the WMI provider isn't responding.
                var pending = Task.Run(() => HasScheduledCleanup(dir));
                try
                {
                    if (!pending.Wait((int)Math.Max(0, Math.Min(3000, 15000 - timeout.ElapsedMilliseconds))))
                        return L.T("无法确认卸载清理是否完成。请稍后重试，或重启 Windows 后再安装。");
                    cleanup = pending.Result;
                }
                catch (AggregateException e)
                {
                    return L.T("无法确认卸载清理是否完成。请稍后重试，或重启 Windows 后再安装。") + "\n" + e.GetBaseException().Message;
                }
                if (!cleanup && state == TargetState(dir) && !TargetProcesses(dir).Any()) return null;
                quiet.Restart();
            }
            Thread.Sleep(250);
        } while (timeout.ElapsedMilliseconds < 15000);

        return running.Length > 0
            ? L.F("这些安装目录中的进程还未退出：{0}。请关闭它们后重试。", string.Join(", ", running))
            : cleanup ? L.T("该目录的卸载清理尚未完成。请稍后重试。")
            : L.T("安装目录仍在变化。请等待卸载完成后重试。");
    }

    private static (bool Exists, DateTime RootWrite, DateTime CurrentWrite, bool Updater, bool Launcher) TargetState(string dir) =>
        (Directory.Exists(dir), Directory.GetLastWriteTimeUtc(dir), Directory.GetLastWriteTimeUtc(Path.Combine(dir, "current")),
            File.Exists(Path.Combine(dir, UpdaterExe)), File.Exists(Path.Combine(dir, LauncherExe)));

    private static string ReadInstalledVersion(string dir)
    {
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd";
            var metadata = XDocument.Load(Path.Combine(dir, InstalledManifest)).Element(ns + "package")?.Element(ns + "metadata");
            var version = metadata?.Element(ns + "version")?.Value.Trim();
            return metadata?.Element(ns + "id")?.Value == PackId && !string.IsNullOrEmpty(version) ? version : null;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string ValidateTarget(string dir)
    {
        if (File.Exists(dir)) return L.T("安装位置已被文件占用。请选择其他文件夹。");
        try
        {
            // Velopack --silent can overwrite non-empty folders without asking. Only replace our own package.
            if (Directory.EnumerateFileSystemEntries(dir).Any() && ReadInstalledVersion(dir) == null)
                return L.T("此文件夹不为空，且无法确认为会译的安装目录。请选择空文件夹，以免覆盖其他文件。");
        }
        catch (DirectoryNotFoundException) { }
        return null;
    }

    private static string VerifyInstallation(string dir)
    {
        // The packaged root launcher is expected even though Velopack ignores stub extraction errors.
        string[] required = [UpdaterExe, LauncherExe, InstalledExe, InstalledManifest];
        var missing = required.Where(file => !File.Exists(Path.Combine(dir, file))).ToArray();
        if (missing.Length > 0) return L.F("安装后缺少文件：{0}。", string.Join(", ", missing));

        var version = ReadInstalledVersion(dir);
        if (version == null) return L.F("无法读取有效的安装版本清单：{0}。", InstalledManifest);
        return version == TargetVersion ? null : L.F("安装版本不匹配：应为 {0}，实际为 {1}。", TargetVersion, version);
    }

    private static bool IsAtOrBelow(string path, string dir)
    {
        var root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        return (Path.GetFullPath(path).TrimEnd('\\') + "\\").StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static (bool Ok, string Error) RunVelopack(string dir, bool closeApp, Action installing)
    {
        var runId = Guid.NewGuid().ToString("N");
        var temp = Path.Combine(Path.GetTempPath(), "HuiYi-setup-" + runId);
        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HuiYi-InstallerLogs");
        if (IsAtOrBelow(logDir, dir) || IsAtOrBelow(dir, logDir))
            return (false, L.T("此位置与安装日志目录重叠。请选择其他安装位置。"));
        var log = Path.Combine(logDir, $"setup-{DateTime.Now:yyyyMMdd-HHmmss}-{runId}.log");
        Mutex gate = null;
        var entered = false;
        var closeErrors = new List<string>();
        (bool, string) Fail(string error)
        {
            try
            {
                File.AppendAllLines(log, new[] { "", $"[HuiYi Setup] {dir}", error }.Concat(closeErrors));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return (false, File.Exists(log) ? error + "\n\n" + L.F("安装日志：{0}", log) : error);
            }
            return (false, error + "\n\n" + L.F("安装日志：{0}", log));
        }

        try
        {
            Directory.CreateDirectory(logDir);
            using var user = WindowsIdentity.GetCurrent();
            gate = new Mutex(false, $@"Global\HuiYi.Setup.{PackId}.{user.User.Value}");
            try { entered = gate.WaitOne(0); }
            catch (AbandonedMutexException) { entered = true; }
            if (!entered) return Fail(L.T("另一个会译安装程序正在运行。请等待它完成后重试。"));

            var unsafeTarget = ValidateTarget(dir);
            if (unsafeTarget != null) return Fail(unsafeTarget);
            using var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("VelopackSetup.exe");
            if (payload == null) return Fail(L.T("安装包不完整（缺少程序文件），请重新下载。"));
            Directory.CreateDirectory(temp);
            var setup = Path.Combine(temp, "Setup.exe");
            using (var file = File.Create(setup)) payload.CopyTo(file);

            if (closeApp)
            {
                // Never terminate the updater or stub; they may still be finishing an uninstall or launch.
                foreach (var target in TargetProcesses(dir).Where(p => p.IsApp))
                {
                    try { target.Process.Kill(); }
                    catch (Exception e) when (e is Win32Exception || e is InvalidOperationException)
                    {
                        closeErrors.Add($"Unable to close {target.Name} ({target.Process.Id}): {e.Message}");
                    }
                }
            }

            var blocked = WaitForTarget(dir);
            if (blocked != null) return Fail(blocked);
            unsafeTarget = ValidateTarget(dir);
            if (unsafeTarget != null) return Fail(unsafeTarget);
            if (!Writable(dir)) return Fail(L.T("没有权限写入这个文件夹（例如 Program Files 需要管理员权限，以后自动更新也会写不进去）。\n\n请换一个位置，例如 D:\\Apps\\HuiYi。"));

            installing();
            // Escape trailing separators inside the quoted Windows argument.
            var trailing = dir.Length - dir.TrimEnd('\\').Length;
            using var p = Process.Start(new ProcessStartInfo(setup, $"--silent --installto \"{dir}{new string('\\', trailing)}\" --log \"{log}\"")
            {
                UseShellExecute = false, CreateNoWindow = true,
            });
            p.WaitForExit();
            if (p.ExitCode != 0) return Fail(VelopackFailure(log) ?? L.F("安装程序返回 {0}。{1}", p.ExitCode, ""));
            var validationError = VerifyInstallation(dir);
            if (validationError != null) return Fail(validationError);
            // Velopack can return 0 on cancellation while an existing same-version install stays intact.
            if (VelopackFailure(log, cancelledOnly: true) is string cancellation) return Fail(cancellation);
            return (true, null);
        }
        catch (Exception e)
        {
            return Fail(e.Message);
        }
        finally
        {
            try { Directory.Delete(temp, true); }
            catch (DirectoryNotFoundException) { }
            catch (IOException e) { Trace.TraceWarning("Unable to clean temporary installer payload: {0}", e.Message); }
            catch (UnauthorizedAccessException e) { Trace.TraceWarning("Unable to clean temporary installer payload: {0}", e.Message); }
            finally
            {
                if (entered) gate.ReleaseMutex();
                gate?.Dispose();
            }
        }
    }

    private static string VelopackFailure(string log, bool cancelledOnly = false)
    {
        try
        {
            if (!File.Exists(log)) return null;
            var lines = File.ReadAllLines(log);
            if (lines.Any(line => line.Contains("Directory already exists, and user cancelled overwrite.") ||
                                  line.Contains("Cancelling setup. Pre-requisites not installed.")))
                return L.T("安装已取消，未替换现有程序。");
            if (cancelledOnly) return null;
            var errors = lines.Where(line => line.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
            if (errors.Any(line => line.IndexOf("Failed to remove existing application directory", StringComparison.OrdinalIgnoreCase) >= 0))
                return L.T("无法替换原安装目录。请关闭会译和占用该目录的程序，然后重试。");
            return errors.LastOrDefault();
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            return null;
        }
    }
}
