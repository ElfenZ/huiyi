using System.Diagnostics;
using HuiYi.Cli;

namespace HuiYi.CommandLine;

/// Starts the app in the background when a write command finds it not running.
internal static class AppLauncher
{
    /// How to start the app, or null when there is nothing to start (the tool then fails at once with exit 3). Only the
    /// commands that need the app to do work call this (see CliRequests.StartsApp): `status`, `stop` and `follow` never start it.
    /// HUIYI_APP overrides the default location: an .app bundle, a .dll of a dev build, or an executable.
    public static Func<Task>? For(string? dataFolder)
    {
        var target = Environment.GetEnvironmentVariable("HUIYI_APP");
        if (string.IsNullOrWhiteSpace(target)) target = Default();
        if (target == null) return null;
        var path = target;
        return () => Task.Run(() => Start(path, dataFolder));
    }

    /// Windows: ..\HuiYi.exe next to cli\huiyi.exe. Mac: the .app three levels above Contents/MacOS/huiyi-cli.
    private static string? Default()
    {
        var self = Environment.ProcessPath;
        if (self == null) return null;
        if (OperatingSystem.IsMacOS())
        {
            // Usually started through a symlink (/usr/local/bin/huiyi): the bundle is around the real file.
            return CliInstall.BundleOf(self);
        }
        var exe = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self) ?? "", "..", "HuiYi.exe"));
        return File.Exists(exe) ? exe : null;
    }

    private static void Start(string path, string? data)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException($"HUIYI_APP not found: {path}");
        var extra = data == null ? new List<string>() : ["--data", data];
        if (path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && OperatingSystem.IsMacOS())
        {
            Run("open", ["-g", "-a", path, "--args", "--background", .. extra], waitForExit: true);
        }
        else if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            Run("dotnet", [path, "--background", .. extra], waitForExit: false);
        }
        else
        {
            Run(path, ["--background", .. extra], waitForExit: false);
        }
    }

    /// Starts `file` and does not wait for it (except `open`, which returns at once). Neither platform lets the background
    /// app inherit our stdout/stderr pipes — otherwise any script or AI tool capturing `huiyi`'s output hangs waiting for
    /// EOF until the app exits. On Windows ShellExecuteEx (UseShellExecute = true) launches detached without handle
    /// inheritance; on Unix the shell redirects all streams to /dev/null.
    internal static ProcessStartInfo BuildStartInfo(string file, IReadOnlyList<string> args, bool waitForExit, bool isWindows)
    {
        if (!waitForExit && isWindows)
        {
            var win = new ProcessStartInfo(file)
            {
                UseShellExecute = true,
                WindowStyle = file.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                    ? ProcessWindowStyle.Hidden
                    : ProcessWindowStyle.Normal,
            };
            foreach (var a in args) win.ArgumentList.Add(a);
            return win;
        }
        var info = new ProcessStartInfo(waitForExit ? file : "/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (waitForExit)
        {
            foreach (var a in args) info.ArgumentList.Add(a);
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("\"$0\" \"$@\" >/dev/null 2>&1 </dev/null &");
            info.ArgumentList.Add(file);
            foreach (var a in args) info.ArgumentList.Add(a);
        }
        return info;
    }

    private static void Run(string file, List<string> args, bool waitForExit)
    {
        var isWindows = OperatingSystem.IsWindows();
        var info = BuildStartInfo(file, args, waitForExit, isWindows);
        using var p = Process.Start(info) ?? throw new InvalidOperationException($"could not run {file}");
        if (!waitForExit && isWindows) return;
        p.WaitForExit(10_000);
        if (p.HasExited && p.ExitCode != 0) throw new InvalidOperationException($"{file} exited with {p.ExitCode}");
    }
}
