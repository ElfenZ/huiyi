using System.IO;
using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;

namespace HuiYi.App;

/// 导入音视频's own acceptance: what the window shows before 开始转录, and what one confirmed import
/// writes (its group, its 待办 choice and the two remembered switches).
public static partial class Snapshot
{
    private static void VerifyRetiredImportChoice(AppModel model, string folder)
    {
        var settings = model.Settings;
        var saved = (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice, settings.RemoteAsr);
        var retired = AppSettings.LocalAsrChoice(AsrModel.Qwen3Asr17B);
        try
        {
            settings.AsrRealtimeChoice = settings.AsrTranscribeChoice = retired;
            Save(new SetupWindow(model, preview: true), folder, "setup-retired-17b");
            var sceneSettings = new SettingsWindow(model);
            Save(sceneSettings, folder, "settings-asr-retired-17b", keepOpen: true);
            SyncCheck(sceneSettings.RealtimeAsrPicker.Choice == null && sceneSettings.TranscribeAsrPicker.Choice == null,
                "A missing retired model must not be selected by either scene picker");
            sceneSettings.Close();
            settings.RemoteAsr = new RemoteAsrSettings
            {
                Provider = RemoteAsrPresets.Custom, Protocol = RemoteAsrProtocols.OpenAi,
                BaseUrl = "http://127.0.0.1:19571/v1", Model = "Qwen3-ASR-1.7B",
            };
            var legacy = AppModel.LegacyImportAsrChoice;
            SyncCheck(model.IsAsrChoiceReady(legacy, AsrScene.Transcribe), "Expected a selectable legacy import service");
            var window = new MediaImportWindow(model);
            Prepare(window);
            SyncCheck(model.ImportAsrChoice == retired && window.ModelPicker.Choice == null && window.ModelPicker.HasItems,
                "A missing local transcription model must not preselect a ready legacy service");
            window.ChooseFile(Path.Combine(Path.GetTempPath(), "huiyi-import-fixture.mp4"));
            SyncCheck(!window.StartButton.IsEnabled, "Import must wait for an explicit ready model selection");
            Save(window, folder, "media-import-retired-17b", keepOpen: true);
            window.ModelPicker.SelectedValue = legacy;
            SyncCheck(window.ModelPicker.Choice == legacy && window.StartButton.IsEnabled && settings.AsrTranscribeChoice == retired,
                "The legacy service must remain an explicit, one-import choice");
            window.Close();
        }
        finally { (settings.AsrRealtimeChoice, settings.AsrTranscribeChoice, settings.RemoteAsr) = saved; }
    }

    /// The window as the user meets it: nothing chosen, a link and a file that can be replaced or
    /// removed, the hint for each glossary combination, and the two switches.
    internal static void VerifyMediaImportSetup(AppModel model, string folder)
    {
        VerifyRetiredImportChoice(model, folder);
        var store = model.Store;
        var group = store.CreateGroup("导入演示");
        var emptyGroup = store.CreateGroup("导入演示空组");
        const string globalText = "导入演示全局词";
        model.Glossary.SaveIn(null, new GlossaryTerm { Text = globalText });
        model.Glossary.SaveIn(group.Id, new GlossaryTerm { Text = "导入验证词" });
        var saved = (model.Settings.ImportIncludeInTodoCenter, model.Settings.ImportKeepAudio, model.Settings.GlossaryOn);
        try
        {
            model.Settings.ImportIncludeInTodoCenter = AppSettings.ImportChoices.Default.IncludeInTodoCenter;
            model.Settings.ImportKeepAudio = AppSettings.ImportChoices.Default.KeepAudio;
            model.Settings.GlossaryOn = true;
            var window = new MediaImportWindow(model);
            Prepare(window);
            SyncCheck(window.ImportedId == null && window.ChosenSource == null && !window.StartButton.IsEnabled,
                "The import window offered to transcribe before a source was chosen.");
            SyncCheck(window.TodoSwitch.IsChecked == AppSettings.ImportChoices.Default.IncludeInTodoCenter
                && window.KeepAudioSwitch.IsChecked == AppSettings.ImportChoices.Default.KeepAudio,
                "The import switches did not start at the first-run defaults.");
            SyncCheck(window.GroupPicker.Items.Count == store.Groups.Count + 1, "The group list is not 未分组 plus every group.");
            Save(window, folder, "media-import-empty", keepOpen: true);

            // Showing a source never starts transcription, and 开始转录 also needs a model choice.
            var canStart = window.ModelPicker.Choice != null;
            window.ChooseFile(Path.Combine(Path.GetTempPath(), "huiyi-import-fixture.mp4"));
            SyncCheck(window.ChosenSource != null && window.StartButton.IsEnabled == canStart && window.ImportedId == null
                && window.SourceRowVisibility == Visibility.Visible && window.SourcePickerVisibility == Visibility.Collapsed,
                "Choosing a file must fold the picker without starting on its own; 开始转录 also needs a model choice.");
            Save(window, folder, "media-import-file", keepOpen: true);
            Click(window.ReplaceButton);
            CheckSourcePicker(window);

            const string link = "https://www.bilibili.com/video/BV1fixture";
            window.LinkBox.Text = link;
            Click(window.ParseButton);
            SyncCheck(window.ChosenSource == link && window.StartButton.IsEnabled == canStart
                && window.SourceRowVisibility == Visibility.Visible && window.SourcePickerVisibility == Visibility.Collapsed,
                "Parsing a video link must select it and fold the picker.");
            Save(window, folder, "media-import-link", keepOpen: true);
            Click(window.ReplaceButton);
            CheckSourcePicker(window);
            SyncCheck(window.LinkBox.Text == link && window.LinkBox.IsEnabled && !window.LinkBox.IsReadOnly,
                "更换 must put the current link back into the editable field.");
            Save(window, folder, "media-import-replace-link", keepOpen: true);
            window.LinkBox.Text = link + "2";
            Click(window.ParseButton);
            SyncCheck(window.ChosenSource == link + "2" && window.StartButton.IsEnabled == canStart, "The edited link was not selected.");
            Click(window.RemoveButton);
            CheckSourcePicker(window);
            SyncCheck(window.LinkBox.Text.Length == 0, "移除 left the old URL in the field.");
            Save(window, folder, "media-import-removed", keepOpen: true);

            // The glossary line beside the group: project + global, global only, all global, and off.
            Select(window, group.Id);
            SyncCheck(window.GroupHintText.StartsWith(Head("项目 + 全局 · {0} 条，同名词以项目为准"), StringComparison.Ordinal),
                "A group with its own terms was not described as project + global: " + window.GroupHintText);
            Save(window, folder, "media-import-group", keepOpen: true);
            Select(window, emptyGroup.Id);
            SyncCheck(window.GroupHintText.StartsWith(Head("仅全局词库 · {0} 条，这个分组暂无词条"), StringComparison.Ordinal),
                "A group without its own terms was not described as global only: " + window.GroupHintText);
            Save(window, folder, "media-import-group-global-only", keepOpen: true);
            Select(window, "");
            SyncCheck(window.GroupHintText.StartsWith(Head("全局词库 · {0} 条"), StringComparison.Ordinal),
                "未分组 was not described as the global glossary: " + window.GroupHintText);
            model.Settings.GlossaryOn = false;
            Select(window, group.Id);
            SyncCheck(window.GroupHintText == L.T("词库已关闭，转录不使用词条。"),
                "A closed glossary was not said: " + window.GroupHintText);
            Save(window, folder, "media-import-glossary-off", keepOpen: true);
            model.Settings.GlossaryOn = true;
            Select(window, "");

            window.TodoSwitch.IsChecked = true;
            window.KeepAudioSwitch.IsChecked = false;
            window.ChooseFile(Path.Combine(Path.GetTempPath(), "huiyi-import-fixture.mp4"));
            Save(window, folder, "media-import-ready", keepOpen: true);
            window.Close();
            File.WriteAllText(Path.Combine(folder, "media-import-verification.txt"),
                "Rendered from the real window: no source (开始转录 off), a chosen file, a parsed link, 更换 and 移除, "
                + "the project + global / global only / glossary off hints, and both switches.");
        }
        finally
        {
            (model.Settings.ImportIncludeInTodoCenter, model.Settings.ImportKeepAudio, model.Settings.GlossaryOn) = saved;
            model.Glossary.DeleteIn(group.Id, model.Glossary.TermsIn(group.Id).First(t => t.Text == "导入验证词"));
            model.Glossary.DeleteIn(null, model.Glossary.TermsIn(null).First(t => t.Text == globalText));
            store.DeleteGroup(group.Id);
            store.DeleteGroup(emptyGroup.Id);
        }
    }

    private static void CheckSourcePicker(MediaImportWindow window) =>
        SyncCheck(window.ChosenSource == null && !window.StartButton.IsEnabled
            && window.SourcePickerVisibility == Visibility.Visible && window.SourceRowVisibility == Visibility.Collapsed,
            "Returning to source selection must clear the selected source and disable 开始转录.");

    /// The translated line up to its count: "项目 + 全局 · " and so on, without depending on how many terms apply.
    private static string Head(string key) => L.F(key, 0).Split('0')[0];

    private static void Select(MediaImportWindow window, string groupId)
    {
        window.GroupPicker.SelectedItem = window.GroupPicker.Items.OfType<ComboBoxItem>()
            .First(item => Equals(item.Tag, groupId));
        window.UpdateLayout();
    }

    /// One confirmed import end to end with the decoder replaced: the meeting joins the chosen group, its
    /// 待办 choice is saved with it, the two switches are remembered, the home page's stays put, and a
    /// cancelled import changes nothing.
    internal static async Task VerifyImportCommit(AppModel model, string folder, string wavFile)
    {
        var store = model.Store;
        var group = store.CreateGroup("导入验收组");
        var term = new GlossaryTerm { Text = "导入验收词", Misheard = ["导入验收次"] };
        model.Glossary.SaveIn(group.Id, term);
        var before = AppSettings.Load();
        SyncCheck(model.IsAsrChoiceReady(model.ImportAsrChoice, AsrScene.Transcribe), "the import acceptance needs a ready transcription model");
        try
        {
            // 待办 on, local audio off: off means no temporary WAV, so this run saves cleanly and closes.
            const bool wantedTodo = true;
            const bool wantedAudio = false;
            var window = new MediaImportWindow(model);
            Prepare(window);
            Select(window, group.Id);
            window.TodoSwitch.IsChecked = wantedTodo;
            window.KeepAudioSwitch.IsChecked = wantedAudio;
            window.ChooseFile(wavFile);
            AppModel.MediaRecognitionRoute? used = null;
            window.StartAction = (source, remote) => window.Run(source, remote, confirmation: _ => true, recognize: (route, _, _, _, _) =>
            {
                used = route;
                var now = DateTime.UtcNow;
                return Task.FromResult(new Session
                {
                    Title = "导入验收", StartedAt = now, EndedAt = now.AddSeconds(90),
                    Lines = [new() { Id = "l1", T = 0, End = 4, Src = "导入验收次" }],
                });
            });
            Click(window.StartButton);
            for (var i = 0; i < 200 && window.ImportedId == null && window.IsVisible; i++)
                await Task.Delay(50);
            var id = window.ImportedId ?? throw new InvalidOperationException("a confirmed import did not save its meeting");
            SyncCheck(store.GroupOf(id) == group.Id, "the imported meeting did not join the chosen group");
            SyncCheck(store.Get(id)!.IncludeInTodoCenter == wantedTodo,
                "the imported meeting did not keep the 待办 choice shown in the window");
            SyncCheck(used?.Vocabulary?.Terms.Any(t => t.Text == "导入验收词") == true,
                "the transcript's vocabulary did not carry the chosen group's terms");
            var after = AppSettings.Load();
            SyncCheck(after.ImportIncludeInTodoCenter == wantedTodo && after.ImportKeepAudio == wantedAudio,
                "the two import switches were not remembered after the meeting was saved");
            SyncCheck(after.IncludeNewMeetingsInTodoCenter == before.IncludeNewMeetingsInTodoCenter,
                "an import changed the live meeting's 待办 default");
            if (window.IsVisible) window.Close();
            // Remove the fixture meeting so the acceptance leaves the record list as it found it.
            store.Delete(id);

            // Cancelling leaves both switches, the group and the meetings exactly as they were.
            var window2 = new MediaImportWindow(model);
            Prepare(window2);
            Select(window2, group.Id);
            window2.TodoSwitch.IsChecked = !after.ImportIncludeInTodoCenter;
            window2.KeepAudioSwitch.IsChecked = !after.ImportKeepAudio;
            window2.ChooseFile(wavFile);
            window2.StartAction = (source, remote) =>
                window2.Run(source, remote, recognize: (_, _, _, _, _) => Task.FromException<Session>(new OperationCanceledException()));
            Click(window2.StartButton);
            for (var i = 0; i < 100 && window2.ImportedId == null; i++) await Task.Delay(50);
            SyncCheck(window2.ImportedId == null && window2.IsVisible, "a cancelled import closed the window or saved a meeting");
            var cancelled = AppSettings.Load();
            SyncCheck(cancelled.ImportIncludeInTodoCenter == after.ImportIncludeInTodoCenter && cancelled.ImportKeepAudio == after.ImportKeepAudio,
                "a cancelled import changed the remembered switches");
            window2.Close();
            File.WriteAllText(Path.Combine(folder, "import-commit-verification.txt"),
                "Confirmed import: the group on the meeting, 待办 saved with it, both switches remembered, the home page's default untouched. "
                + "Cancelled import: no meeting, window stays open, switches unchanged.");
        }
        finally
        {
            model.Glossary.DeleteIn(group.Id, model.Glossary.TermsIn(group.Id).FirstOrDefault(t => t.Text == "导入验收词")!);
            store.DeleteGroup(group.Id);
        }
    }
}
