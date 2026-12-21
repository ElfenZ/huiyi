using System.IO;
using System.Windows;
using System.Windows.Threading;
using HuiYi.Localization;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyVoiceHistory(string folder)
    {
        Directory.CreateDirectory(folder);
        var root = Path.Combine(Paths.Roaming, "voice-history-demo");
        var store = new SessionStore(Path.Combine(root, "Sessions"));
        var library = new VoiceLibrary(Path.Combine(root, "voice-library.json"));
        library.Enroll("Mina Chen", [1, 0]);
        void Meeting(string? name)
        {
            var s = store.Begin();
            store.Mutate(s.Id, m =>
            {
                m.Lines.Add(new() { Id = "a", T = 0, End = 12, Voice = 0, Src = "Demo line" });
                m.Lines.Add(new() { Id = "b", T = 15, End = 27, Voice = 0, Src = "Demo line" });
                m.VoiceVectors = new() { ["0"] = [1, 0] };
                if (name != null) m.VoiceNames = new() { ["0"] = name };
            });
            store.End();
        }
        Meeting("Mina Chen");
        Meeting("Mina Chen");
        Meeting("林晓 / Alex Lin");
        Meeting(null);
        var learning = new VoiceHistoryLearning(store, library);
        var preview = learning.Scan();
        if (preview.Meetings != 3 || preview.SkippedMeetings != 1 || preview.People.Count != 2)
            throw new InvalidOperationException("Voice history demo produced an unexpected plan.");
        var previous = L.Language;
        try
        {
            L.SetLanguage("zh-CN");
            var lib = new VoiceLibraryWindow(library, owner =>
            {
                var window = new VoiceHistoryWindow(learning, App.Model.Models, owner);
                window.RenderPreview(preview);
                window.ShowDialog();
            });
            Save(lib, folder, "01-library-entry", keepOpen: true);
            try
            {
                DriveModal<VoiceHistoryWindow>(Buttons(lib, "从历史会议学习声纹").Single(), window =>
                {
                    Save(window, folder, "02-learning-preview", keepOpen: true);
                    var captured = false;
                    window.ProgressRendered += p =>
                    {
                        if (p.Done != 1 || captured) return;
                        window.UpdateLayout();
                        SaveElement((FrameworkElement)window.Content, folder, "03-learning-progress", window.Background);
                        captured = true;
                    };
                    var frame = new DispatcherFrame();
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                    timer.Tick += (_, _) =>
                    {
                        if (DateTime.UtcNow >= deadline || (captured && Buttons(window, "停止学习").Count() == 0))
                            frame.Continue = false;
                    };
                    Click(Buttons(window, "开始学习").Single());
                    timer.Start();
                    try { Dispatcher.PushFrame(frame); }
                    finally { timer.Stop(); }
                    window.Close();
                    if (!captured || library.Count != 2 || learning.Scan().Meetings != 0)
                        throw new InvalidOperationException("Voice history did not display real progress and complete the isolated demo.");
                });
            }
            finally { lib.Close(); }
        }
        finally { L.SetLanguage(previous); }
    }
}
