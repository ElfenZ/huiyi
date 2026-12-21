using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HuiYi.Audio;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyMeetingVoice(string folder)
    {
        Directory.CreateDirectory(folder);
        var previous = L.Language;
        try
        {
            Exercise("zh-CN", 560, "01-preview-zh-wide", "02-suggestion-zh-wide", [1, 0], false);
            Exercise("en", 410, "03-preview-en-narrow", "04-suggestion-en-narrow", [1, 0], false);
            Exercise("en", 410, null, "05-no-suggestion-en-narrow", [0, 1], false);
            Exercise("zh-CN", 560, "06-model-missing-zh-wide", null, null, true);
        }
        finally { L.SetLanguage(previous); }

        void Exercise(string language, double width, string? previewShot, string? resultShot, float[]? vector, bool recording)
        {
            L.SetLanguage(language);
            var root = Path.Combine(Paths.Roaming, "single-voice-" + (resultShot ?? previewShot));
            var store = new SessionStore(Path.Combine(root, "Sessions"));
            var id = store.Begin().Id;
            store.Mutate(id, session =>
            {
                session.Lines.Add(new() { Id = "a", T = 0, End = 3, Voice = 0, Src = "A synthetic demo sentence." });
                session.Lines.Add(new() { Id = "b", T = 4, End = 7, Voice = 0, Src = "Another synthetic demo sentence." });
            });
            store.End();
            if (vector != null) store.SetVoiceVector(id, 0, vector);
            if (recording)
            {
                using var wav = new Pcm16WavWriter(Path.Combine(store.SessionFolder(id), "audio.wav"));
                wav.Write(new float[7 * 16000]);
            }
            var lib = new VoiceLibrary(Path.Combine(root, "voices.json"));
            lib.Enroll("Alex Lin", [1, 0]);
            var learning = new VoiceHistoryLearning(store, lib);
            var window = new MeetingVoiceWindow(learning, new ModelStore(Path.Combine(root, "empty-models")), id) { Width = width };
            try
            {
                Prepare(window);
                Wait(window, () => TextIsVisible(window, "缺少声纹模型。请在设置中安装；现在只能使用已有向量。") || Buttons(window, "开始学习和比对").Any(b => b.IsEnabled));
                if (previewShot != null) Save(window, folder, previewShot, keepOpen: true);
                if (resultShot == null)
                {
                    if (Buttons(window, "开始学习和比对").Single().IsEnabled) throw new InvalidOperationException("Missing model allowed extraction.");
                    return;
                }
                Click(Buttons(window, "开始学习和比对").Single());
                Wait(window, () => Buttons(window, "采用所选姓名").Any());
                if (store.Get(id)!.VoiceNames != null) throw new InvalidOperationException("Preview applied a name.");
                var suggested = Descendants(window).OfType<CheckBox>().SingleOrDefault();
                if ((suggested != null) != (vector![0] == 1) || suggested?.IsChecked == true)
                    throw new InvalidOperationException("Unexpected suggestions or selection.");
                Save(window, folder, resultShot, keepOpen: true);
                if (suggested != null)
                {
                    suggested.IsChecked = true;
                    Click(Buttons(window, "采用所选姓名").Single());
                    if (store.Get(id)?.VoiceNames?.GetValueOrDefault("0") != "Alex Lin") throw new InvalidOperationException("Name was not adopted.");
                }
            }
            finally { window.Close(); }
        }

        static void Wait(Window window, Func<bool> condition)
        {
            var frame = new DispatcherFrame();
            var end = DateTime.UtcNow.AddSeconds(10);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) => { if (condition() || DateTime.UtcNow >= end) frame.Continue = false; };
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            if (!condition()) throw new InvalidOperationException($"Meeting voice dialog did not reach its expected state ({window.Title}).");
        }
    }
}
