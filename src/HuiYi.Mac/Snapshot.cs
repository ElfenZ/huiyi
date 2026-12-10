using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

namespace HuiYi.Mac;

/// `HuiYi --snapshot <folder>`: renders every window off screen to PNG and quits, for checking the
/// interface without a desktop, permissions or a meeting (the Windows app's Snapshot.cs). Works on a
/// copy of the meetings: it must never touch the user's records. `--demo` uses made-up meetings.
public static class Snapshot
{
    /// The headless session builds the app from here: rendered with Skia, as on screen.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public static int Run(string folder, string[] args)
    {
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(Path.GetTempPath(), "HuiYi-snapshot");
        if (Directory.Exists(copy)) Directory.Delete(copy, true);
        // --demo: made-up meetings (for the README's screenshots) instead of a copy of the real ones.
        if (args.Contains("--demo")) HuiYi.App.Demo.Write(Path.Combine(copy, "Sessions"));
        else CopyFolder(Path.Combine(Paths.Roaming, "Sessions"), Path.Combine(copy, "Sessions"));
        foreach (var file in new[] { "settings.json", "templates.json", "glossary.json" })
        {
            var from = Path.Combine(Paths.Roaming, file);
            if (File.Exists(from)) File.Copy(from, Path.Combine(copy, file), true);
        }
        Paths.Roaming = copy;

        using var session = HeadlessUnitTestSession.StartNew(typeof(Snapshot), AvaloniaTestIsolationLevel.PerTest);
        var count = session.Dispatch(() =>
        {
            var model = new MacAppModel(preview: true);
            if (Array.IndexOf(args, "--ui-language") is var i and >= 0 && i + 1 < args.Length) Localization.L.SetLanguage(args[i + 1]);
            var shots = 0;
            void Shot(Window w, string name)
            {
                w.Show();
                Dispatcher.UIThread.RunJobs();
                using var frame = w.CaptureRenderedFrame();
                frame?.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                Console.WriteLine($"snapshot: {name}.png");
                w.Close();
                shots++;
            }

            var panel = new LivePanel(model);
            panel.ShowReady(show: false);
            Shot(panel, "panel-ready");

            var last = model.Store.All.FirstOrDefault(s => s.Lines.Count > 0);
            if (last != null)
            {
                foreach (var notes in new[] { false, true })
                {
                    var p = new LivePanel(model);
                    p.Preview(last.Id, notes);
                    Shot(p, notes ? "panel-notes" : "panel-lines");
                }
            }

            var subtitles = new SubtitleWindow(model);
            Shot(subtitles, "subtitles");

            for (var step = 0; step < 4; step++)
            {
                var setup = new SetupWindow(model);
                setup.ShowStep(step);
                Shot(setup, $"setup-{step + 1}");
            }
            return shots;
        }, CancellationToken.None).GetAwaiter().GetResult();
        return count > 0 ? 0 : 1;
    }

    /// `HuiYi --export-iconset <folder.iconset>`: the mark at every size an .icns holds, for iconutil
    /// (scripts/mac-app.sh builds the app icon from it).
    public static int ExportIconset(string folder)
    {
        Directory.CreateDirectory(folder);
        using var session = HeadlessUnitTestSession.StartNew(typeof(Snapshot), AvaloniaTestIsolationLevel.PerTest);
        session.Dispatch(() =>
        {
            foreach (var size in new[] { 16, 32, 128, 256, 512 })
            {
                using (var one = Icons.Mark(size, false)) one.Save(Path.Combine(folder, $"icon_{size}x{size}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                using var two = Icons.Mark(size * 2, false);
                two.Save(Path.Combine(folder, $"icon_{size}x{size}@2x.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
        return 0;
    }

    private static void CopyFolder(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(from, to));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(from, to), true);
    }
}
