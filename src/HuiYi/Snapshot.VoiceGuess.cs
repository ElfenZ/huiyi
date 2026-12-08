using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HuiYi.Localization;

namespace HuiYi.App;

public static partial class Snapshot
{
    private static void VerifyVoiceGuess(AppModel model, string folder)
    {
        var s = model.Store.Begin();
        float[][] vectors = [[1, 0, 0], [0, 1, 0], [0, 0, 1]];
        for (var voice = 0; voice < vectors.Length; voice++)
        {
            var v = voice;
            model.Store.SetVoiceVector(s.Id, v, vectors[v]);
            model.Store.Mutate(s.Id, session =>
            {
                for (var i = 0; i < 2; i++)
                    session.Lines.Add(new TranscriptLine { Id = $"guess-{v}-{i}", T = 2 * v + i, Voice = v, Src = "Synthetic meeting example line" });
            });
        }
        model.Store.End();
        model.Store.SetVoiceVector(s.Id, 0, vectors[0]);
        const string name = "Alex Lin";
        model.Voices.Enroll(name, vectors[0]);
        model.Store.SetVoiceGuess(s.Id, 0, new VoiceGuess(name, VoiceLibrary.GuessEvidence));
        var language = L.Language;
        var scale = ReadingScale.Interface.Factor;
        try
        {
            foreach (var (lang, factor, file) in new[] { ("zh-CN", 1.1, "speakers-guess-zh-cn-110"), ("en", 2.0, "speakers-guess-en-200-narrow") })
            {
                L.SetLanguage(lang);
                ReadingScale.Interface.Factor = factor;
                var window = new SpeakersWindow(model, s.Id);
                if (factor == 2) window.Width = window.MinWidth;
                try
                {
                    Save(window, folder, file, keepOpen: true);
                    var zoom = ((ScaleTransform)((FrameworkElement)((Border)window.Content).Child).LayoutTransform).ScaleX;
                    if (Math.Abs(zoom - factor) > .01) throw new InvalidOperationException($"Unexpected speaker editor zoom: {zoom:F3}");
                    var confirm = Buttons(window, "确认疑似").Single();
                    if (!confirm.IsVisible || !confirm.IsEnabled) throw new InvalidOperationException("Voice confirmation is unavailable.");
                    if (factor != 2) continue;
                    Click(confirm);
                    var saved = model.Store.Snapshot(s.Id);
                    var profile = model.Voices.Profiles.Single(p => p.Name == name);
                    if (saved?.VoiceNames?.GetValueOrDefault("0") != name || profile.Centered == null || profile.CenteredSamples != 1 || profile.Samples != 2)
                        throw new InvalidOperationException("Voice confirmation did not name and enroll the speaker.");
                }
                finally { window.Close(); }
            }
        }
        finally
        {
            L.SetLanguage(language);
            ReadingScale.Interface.Factor = scale;
        }
    }
}
