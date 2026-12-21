using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace HuiYi.App;

public static partial class Snapshot
{
    // Called only by --snapshot --demo; both the voice library and all its vectors are synthetic.
    private static void VerifyVoiceRename(string folder)
    {
        Directory.CreateDirectory(folder);
        var steps = new List<string>();
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            steps.Add(description);
        }

        var file = Path.Combine(Paths.Roaming, "snapshot-voice-library.json");
        var voices = new VoiceLibrary(file);
        var original = voices.Enroll("林晓 / Alex Lin", [1f, 0f, 0f])!;
        var other = voices.Enroll("Mina Chen", [0f, 1f, 0f])!;
        var language = L.Language;
        var scale = ReadingScale.Interface.Factor;
        try
        {
            L.SetLanguage("zh-CN");
            ReadingScale.Interface.Factor = 1.1;
            var library = new VoiceLibraryWindow(voices);
            try
            {
                Save(library, folder, "01-library-zh-cn-110", keepOpen: true);
                Check(((ScaleTransform)((FrameworkElement)((Border)library.Content).Child).LayoutTransform).ScaleX == 1.1,
                    "The actual WPF library uses 110% interface scale.");
                Check(Buttons(library, "改名").Count() == 2 && Buttons(library, "移除").Count() == 2,
                    "Each profile has a visible Rename and Remove action.");
                var before = File.ReadAllText(file);
                Edit(library, original.Name, (dialog, field) =>
                {
                    field.Text = "不保存的名字";
                    Click(Buttons(dialog, "取消").Single());
                });
                Check(File.ReadAllText(file) == before && voices.Match([1f, 0f, 0f])?.Name == original.Name,
                    "Cancel closes the actual modal without writing or changing the name.");

                Edit(library, original.Name, (dialog, field) =>
                {
                    Check(((ScaleTransform)((Border)((Border)dialog.Content).Child).LayoutTransform).ScaleX == 1.1,
                        "The actual WPF rename dialog also uses 110% interface scale.");
                    Save(dialog, folder, "02-rename-zh-cn-110", keepOpen: true);
                    var save = Buttons(dialog, "保存").Single();
                    field.Text = "   ";
                    Click(save);
                    Check(dialog.IsVisible && TextIsVisible(dialog, "请输入声纹名称。"), "Blank name shows an inline error and keeps the modal open.");
                    field.Text = "  miNA cHen  ";
                    ConfirmMerge(dialog, save, confirm: false, "03-merge-cancel-zh-cn");
                    Check(dialog.IsVisible && File.ReadAllText(file) == before,
                        "Cancelling the case-insensitive merge leaves both library entries untouched.");
                    field.Text = "  林晓（产品）  ";
                    Click(save);
                });
                Save(library, folder, "03-renamed-zh-cn-110", keepOpen: true);
                var reloaded = new VoiceLibrary(file).Match([1f, 0f, 0f]);
                Check(TextIsVisible(library, "林晓（产品）") && !TextIsVisible(library, original.Name) && TextIsVisible(library, other.Name)
                      && reloaded?.Name == "林晓（产品）" && reloaded.Id == original.Id && reloaded.Samples == original.Samples
                      && reloaded.Embedding.SequenceEqual(original.Embedding),
                    "Save refreshes the list; reopening the file matches the original synthetic vector to the new label and same ID.");

                L.SetLanguage("en");
                ReadingScale.Interface.Factor = Math.Max(1, scale);
                library.Width = library.MinWidth;
                Save(library, folder, "04-library-en-narrow", keepOpen: true);
                Edit(library, other.Name, (dialog, field) =>
                {
                    field.Text = "林晓（产品）";
                    ConfirmMerge(dialog, Buttons(dialog, "保存").Single(), confirm: true, "05-collision-en-narrow");
                });
                var merged = new VoiceLibrary(file).Profiles.Single();
                Check(voices.Count == 1 && merged.Id == original.Id && merged.Samples == 2,
                    "Confirming the merge saves one profile under the existing name and ID.");
            }
            finally { library.Close(); }
        }
        finally
        {
            L.SetLanguage(language);
            ReadingScale.Interface.Factor = scale;
        }
        File.WriteAllLines(Path.Combine(folder, "checks.txt"), steps);

        void ConfirmMerge(Window rename, Button save, bool confirm, string image)
        {
            Exception? failure = null;
            var interaction = rename.Dispatcher.BeginInvoke(new Action(() =>
            {
                var confirmation = Application.Current.Windows.OfType<Dialog>().SingleOrDefault(d => d.Owner == rename && d.IsVisible);
                try
                {
                    Check(confirmation != null && TextIsVisible(confirmation, "已有同名声纹，合并为一人？"),
                        "The actual collision opens an owned confirmation with the localized prompt.");
                    Save(confirmation!, folder, image, keepOpen: true);
                    var action = Buttons(confirmation!, confirm ? "合并" : "取消").Single();
                    // Use real Button.OnClick semantics so the IsCancel command runs as it does for the user.
                    var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(action);
                    var invoke = (System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)!;
                    invoke.Invoke();
                }
                catch (Exception ex)
                {
                    failure = ex;
                    confirmation?.Close();
                }
            }), DispatcherPriority.ApplicationIdle);
            Click(save);
            if (interaction.Abort()) throw new InvalidOperationException("Saving a duplicate did not open its confirmation.");
            if (failure != null) throw new InvalidOperationException("Voice merge confirmation failed.", failure);
        }

        void Edit(Window library, string originalName, Action<Window, TextBox> exercise)
        {
            var row = Descendants(library).OfType<Grid>().Single(grid => grid.Children.OfType<StackPanel>()
                .Any(panel => panel.Children.OfType<TextBlock>().Any(text => text.Text == originalName)));
            var rename = Buttons(row, "改名").Single();
            Exception? failure = null;
            var interaction = library.Dispatcher.BeginInvoke(new Action(() =>
            {
                VoiceRenameWindow? dialog = null;
                try
                {
                    dialog = Application.Current.Windows.OfType<VoiceRenameWindow>().Single();
                    var field = Descendants(dialog).OfType<TextBox>().Single();
                    Check(dialog.IsVisible && dialog.Owner == library && field.Text == originalName && field.SelectedText == originalName,
                        "The actual Rename action opens an owned WPF modal with the current name prefilled and selected.");
                    exercise(dialog, field);
                    Check(!dialog.IsVisible, "The final action closes the modal.");
                }
                catch (Exception ex)
                {
                    failure = ex;
                    if (dialog?.IsVisible == true) dialog.Close();
                }
            }), DispatcherPriority.ApplicationIdle);
            Click(rename);
            if (interaction.Abort()) throw new InvalidOperationException("Rename did not open its modal.");
            if (failure != null) throw new InvalidOperationException("Voice rename interaction failed.", failure);
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static IEnumerable<Button> Buttons(DependencyObject root, string key) =>
        Descendants(root).OfType<Button>().Where(b => b.IsVisible && Equals(b.Content, L.T(key)));
    private static bool TextIsVisible(DependencyObject root, string textOrKey) =>
        Descendants(root).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == L.T(textOrKey));
}
