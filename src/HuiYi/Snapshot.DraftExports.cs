using HuiYi.Localization;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace HuiYi.App;

public static partial class Snapshot
{
    // Synthetic sessions, the production WPF controls, and real files in the evidence folder.
    internal static async Task VerifyDraftExports(AppModel model, string folder)
    {
        Directory.CreateDirectory(folder);
        var checks = new List<string>();
        L.SetLanguage("zh-CN");
        var store = model.Store;
        var destination = Directory.CreateDirectory(Path.Combine(folder, "samples")).FullName;
        var group = store.CreateGroup("上线复核");
        store.SetGroupExportBinding(group.Id, new(destination, MeetingDraft.Notes | MeetingDraft.Transcript));
        var meeting = store.Begin(group.Id);
        var start = new DateTime(2026, 12, 18, 23, 56, 0, DateTimeKind.Local);
        store.Mutate(meeting.Id, s =>
        {
            s.StartedAt = start.ToUniversalTime();
            s.Lines = [new() { Id = "one", T = 35, Src = "逐字稿标记：我先再跑一次支付压测。", Dst = "I'll run another payments load test first." },
                new() { Id = "two", T = 301, Src = "逐字稿标记：等网关组确认阈值再推送。", Voice = 1 }];
            s.UserNotes = "个人草稿标记：不进入三个分稿。";
        });
        store.Rename(meeting.Id, "12月上线复核");
        store.End(start.AddMinutes(8));
        var snapshot = store.Snapshot(meeting.Id)!;
        var notes = new MeetingNotes
        {
            Final = true, Covered = 2,
            Summary = "```text\n纪要标记：支付压测继续，网关阈值确认后推送。\n\n复核前确认阈值。\n```",
            Topics = [new() { Start = 35, Title = "支付压测", Points = ["加跑一次压测"],
                Sections = [new() { Key = "cause", Title = "原因分析", Items = [new() { Text = "压测环境有波动", T = 35 }] }] },
                new() { Start = 301, Title = "网关推送", Sections = [new() { Key = "decisions", Title = "决策与结论",
                    Items = [new() { Text = "网关组确认阈值后推送", T = 301 }] }] }],
            Sections = [new() { Key = "todos", Title = "统一待办", Style = "todo", Owner = true, Due = true,
                Items = [new() { Text = "提交复核结果", Owner = "网关组", Due = "12月21日", T = 301 }] }],
        };
        Check(store.TrySetGeneratedNotes(snapshot, notes), "最终纪要已保存。");
        store.SetCleaned(meeting.Id, new CleanTranscript
        {
            Covered = 2, Paragraphs = [new() { Lines = ["one"], T = 35, Text = "整理稿标记：先再做一次支付压测。", Kept = true },
                new() { Lines = ["two"], T = 301, Text = "整理稿标记：网关组确认阈值后再推送。" }],
        });
        store.SaveNow(meeting.Id);
        var cleanSample = Directory.CreateDirectory(Path.Combine(folder, "manual-sample")).FullName;
        var cleanDocument = TranscriptExport.Markdown(store.Snapshot(meeting.Id)!, MeetingDraft.Cleaned, model.Settings.SpeakerDisplay)
            ?? throw new InvalidOperationException("Synthetic cleaned draft did not render.");
        File.WriteAllText(Path.Combine(cleanSample, meeting.SuggestedFileName(".md")), cleanDocument);
        await store.WaitGroupExportsAsync();
        var binding = store.GetGroupExportBinding(group.Id).Binding!;
        string Document(MeetingDraft draft) => File.ReadAllText(Directory.GetFiles(Path.Combine(destination, binding.Subfolder(draft)), "*.md").Single());
        var rendered = new[] { Document(MeetingDraft.Notes), cleanDocument, Document(MeetingDraft.Transcript) };
        var markers = new[] { "纪要标记", "整理稿标记", "逐字稿标记" };
        Check(rendered.Select((document, i) => markers.Where(document.Contains).SequenceEqual([markers[i]])
            && !document.Contains("个人草稿标记")).All(x => x), "落盘 Markdown 三稿互不混入个人草稿或其他稿件。");
        Check(rendered[0].IndexOf("原因分析", StringComparison.Ordinal) < rendered[0].IndexOf("决策与结论", StringComparison.Ordinal)
            && rendered[0].IndexOf("决策与结论", StringComparison.Ordinal) < rendered[0].IndexOf("统一待办", StringComparison.Ordinal),
            "两议题栏目先于整场待办，且按原顺序导出。");
        File.Copy(Path.Combine(store.SessionFolder(meeting.Id), "group-draft-exports.json"), Path.Combine(folder, "draft-index.json"), overwrite: true);
        File.Copy(Path.Combine(store.SessionFolder(meeting.Id), "session.json"), Path.Combine(folder, "synthetic-session.json"), overwrite: true);

        var main = new MainWindow(model) { Width = 1000, Height = 680 };
        try
        {
            Prepare(main);
            var node = main.SessionList.Items.OfType<SessionGroupNode>().Single(item => item.Id == group.Id);
            var row = node.Children.Single(item => item.Id == meeting.Id);
            main.PopulateTreeMenu(new ContextMenu(), row);
            Check(main.TitleBox.Text == "12月上线复核", "正文标题只保留人工写入的月份。");
            var menu = main.BuildExportMenu();
            var labels = menu.Items.OfType<MenuItem>().Select(item => item.Header).OfType<string>().ToArray();
            foreach (var key in new[] { "Word 文档 (.docx)", "导出 Markdown…", "文本 (.txt)", "整理稿（纯文本）", "双语字幕 (.srt)" })
                Check(labels.Count(label => label == L.T(key)) == 1, $"导出菜单保留唯一入口：{L.T(key)}。");
            SaveExportMenu(main, folder, "meeting-export-menu");

            var formats = Enum.GetValues<ManualDraftExport.Format>();
            foreach (var format in formats)
            {
                foreach (var (view, selectTab) in new (MeetingDraft, Action)[]
                {
                    (MeetingDraft.Notes, () => main.ShowTab(true)),
                    (MeetingDraft.Cleaned, main.ShowCleanedTab),
                    (MeetingDraft.Transcript, () => main.ShowTab(false)),
                })
                {
                    selectTab();
                    var dialog = new ManualDraftExportDialog(store.Snapshot(meeting.Id)!, main.VisibleDraft, format);
                    Prepare(dialog);
                    try
                    {
                        var merge = Choice(dialog, "合并为一个文件");
                        Check(dialog.Selection == view && Descendants(dialog).OfType<CheckBox>().Count(choice => choice.IsChecked == true) == 1
                            && !merge.IsEnabled && !dialog.Merge && ShowsCount(dialog, 1),
                            $"{format} 从 {view} 页签打开，只选择当前稿，禁用合并，显示 1 个文件。");
                        if (view != MeetingDraft.Notes) continue;
                        if (format == ManualDraftExport.Format.Word) Save(dialog, folder, "manual-word-default", keepOpen: true);

                        var notesChoice = Choice(dialog, "纪要");
                        var cleanChoice = Choice(dialog, "整理稿");
                        var transcriptChoice = Choice(dialog, "逐字稿");
                        Toggle(cleanChoice);
                        Check(merge.IsEnabled && !dialog.Merge && ShowsCount(dialog, 2), $"{format} 选两稿，启用合并但不勾选，显示 2 个文件。");
                        Toggle(transcriptChoice);
                        Check(dialog.Selection == SessionGroupExport.AllDrafts && !dialog.Merge && ShowsCount(dialog, 3),
                            $"{format} 选三稿，默认分开并显示 3 个文件。");
                        if (format == ManualDraftExport.Format.Word) Save(dialog, folder, "manual-word-split", keepOpen: true);
                        var files = Directory.CreateDirectory(Path.Combine(folder, "manual", format.ToString())).FullName;
                        var extension = ManualDraftExport.Extension(format);
                        Check(ManualDraftExport.UsesFolder(dialog.Selection, dialog.Merge), $"{format} 分稿交给同一个目标目录。");
                        var separate = ManualDraftExport.Save(store, meeting.Id, format, dialog.Selection, dialog.Merge, files, model.Settings.SpeakerDisplay);
                        Check(separate.Status == ManualDraftExport.Status.Completed && separate.Saved.Select(Path.GetFileName)
                            .SequenceEqual(new[] { "纪要", "整理稿", "逐字稿" }.Select(draft => $"12月上线复核-{draft}{extension}"))
                            && separate.Saved.All(File.Exists), $"{format} 窗口三选分开，实际写出三个会议名-稿件名文件。");
                        Toggle(merge);
                        Check(dialog.Merge && ShowsCount(dialog, 1) && !ManualDraftExport.UsesFolder(dialog.Selection, dialog.Merge),
                            $"{format} 勾选合并，改用单文件路径并显示 1 个文件。");
                        if (format == ManualDraftExport.Format.Markdown) Save(dialog, folder, "manual-markdown-merged", keepOpen: true);
                        var combinedPath = Path.Combine(files, "12月上线复核-合并" + extension);
                        var combined = ManualDraftExport.Save(store, meeting.Id, format, dialog.Selection, dialog.Merge, combinedPath, model.Settings.SpeakerDisplay);
                        Check(combined.Status == ManualDraftExport.Status.Completed && combined.Saved.SequenceEqual([combinedPath])
                            && File.Exists(combinedPath), $"{format} 窗口三选合并，实际写出一个同格式文件。");

                        Toggle(cleanChoice);
                        Toggle(transcriptChoice);
                        Check(!dialog.Merge && !merge.IsEnabled && ShowsCount(dialog, 1), $"{format} 退回单选时清除并禁用合并。");
                        Toggle(notesChoice);
                        Check(dialog.Selection == MeetingDraft.None && !AcceptButton(dialog).IsEnabled && ShowsCount(dialog, 0),
                            $"{format} 清空后显示 0 个文件并禁止导出。");
                        Toggle(notesChoice);
                        Toggle(cleanChoice);
                        Check(!dialog.Merge && merge.IsEnabled && ShowsCount(dialog, 2), $"{format} 从零重新选两稿时不会恢复合并。");
                        Toggle(merge);
                    }
                    finally { dialog.Close(); }
                    if (view == MeetingDraft.Notes)
                    {
                        var reopened = new ManualDraftExportDialog(store.Snapshot(meeting.Id)!, main.VisibleDraft, format);
                        Prepare(reopened);
                        Check(!reopened.Merge && reopened.Selection == MeetingDraft.Notes && ShowsCount(reopened, 1),
                            $"{format} 在上一次仍勾选合并的情况下重开，恢复只选当前稿且未勾选合并。");
                        if (format == ManualDraftExport.Format.Text) Save(reopened, folder, "manual-txt-reopened");
                        else reopened.Close();
                    }
                }
            }
            var missing = store.Snapshot(meeting.Id)!;
            missing.Notes = new() { Summary = "旧纪要", Covered = 1 };
            missing.Cleaned = null;
            var unavailable = new ManualDraftExportDialog(missing, MeetingDraft.Cleaned, ManualDraftExport.Format.Markdown);
            Prepare(unavailable);
            Check(unavailable.Selection == MeetingDraft.None && !AcceptButton(unavailable).IsEnabled
                && !Choice(unavailable, "纪要").IsEnabled && !Choice(unavailable, "整理稿").IsEnabled
                && Choice(unavailable, "逐字稿").IsEnabled && ShowsCount(unavailable, 0),
                "当前稿缺失时默认空选，不替选可用逐字稿；过期纪要与缺失整理稿置灰。");
            Save(unavailable, folder, "manual-export-unavailable", keepOpen: true);
            ClickView(unavailable, "前往查看");
            Check(unavailable.DraftToView == MeetingDraft.Cleaned && !unavailable.IsVisible, "缺失整理稿的查看按钮独立关闭选稿并请求对应页签。");
            var outdated = new ManualDraftExportDialog(missing, MeetingDraft.Notes, ManualDraftExport.Format.Word);
            Prepare(outdated);
            ClickView(outdated, "前往更新");
            Check(outdated.DraftToView == MeetingDraft.Notes && !outdated.IsVisible, "过期纪要的更新按钮独立关闭选稿并请求对应页签。");
            var empty = new ManualDraftExportDialog(new Session(), MeetingDraft.Transcript, ManualDraftExport.Format.Text);
            Prepare(empty);
            Check(!Choice(empty, "逐字稿").IsEnabled && Descendants(empty).OfType<TextBlock>().Any(t => t.Text == L.T("这场会议还没有对话内容")),
                "无对话的逐字稿置灰并说明原因。");
            empty.Close();

            var groupMenu = new ContextMenu();
            main.PopulateTreeMenu(groupMenu, node);
            Check(groupMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, L.T("分组自动导出…"))),
                "分组右键菜单可进入自动导出设置。");
            var config = new GroupExportDialog(new(destination, MeetingDraft.Notes), legacy: true);
            Prepare(config);
            try
            {
                Check(config.Selection?.Drafts == MeetingDraft.Notes, "旧绑定默认只选纪要。");
                Save(config, folder, "group-export-legacy-single", keepOpen: true);
                var draftToggles = Descendants(config).OfType<CheckBox>().Select(check =>
                    (IToggleProvider)new CheckBoxAutomationPeer(check).GetPattern(PatternInterface.Toggle)!).ToArray();
                draftToggles[1].Toggle();
                draftToggles[2].Toggle();
                Check(config.Selection?.Drafts == SessionGroupExport.AllDrafts, "WPF 三稿可独立多选。");
                Save(config, folder, "group-export-three", keepOpen: true);
                foreach (var toggle in draftToggles) toggle.Toggle();
                Check(config.Selection == null && Descendants(config).OfType<Button>().Any(b => b.IsDefault && b.IsEnabled
                    && Equals(b.Content, L.T("关闭自动导出"))), "清空后必须通过关闭自动导出动作保存。");
                Save(config, folder, "group-export-disabled", keepOpen: true);
            }
            finally { config.Close(); }
        }
        finally { main.Close(); }
        L.SetLanguage("en");
        DesktopTheme.Apply(DesktopThemeMode.Dark, false);
        var dark = new ManualDraftExportDialog(store.Snapshot(meeting.Id)!, MeetingDraft.Notes, ManualDraftExport.Format.Markdown) { Width = 380 };
        Prepare(dark);
        Toggle(Choice(dark, "整理稿"));
        Check(ShowsCount(dark, 2) && dark.Title == "Export Markdown (.md)", "英文深色窄窗口显示本地化标题和文件数。");
        Save(dark, folder, "manual-markdown-en-dark");
        Save(new GroupExportDialog(binding with { Drafts = SessionGroupExport.AllDrafts }, legacy: false) { Width = 380 }, folder, "group-export-en-narrow-dark");
        var localTitles = new[] { "zh-CN", "zh-TW", "en", "ja", "ko" }.Select(language => new Session().DisplayTitleFor(language));
        Check(localTitles.Distinct().Count() == 5, "五种界面语言均有无标题占位文本。");
        File.WriteAllLines(Path.Combine(folder, "interaction.txt"), checks);

        static CheckBox Choice(Window dialog, string key) =>
            Descendants(dialog).OfType<CheckBox>().Single(check => Equals(check.Content, L.T(key)));
        static Button AcceptButton(Window dialog) => Descendants(dialog).OfType<Button>().Single(button => button.IsDefault);
        static bool ShowsCount(Window dialog, int count) =>
            Descendants(dialog).OfType<TextBlock>().Any(text => text.Text == L.F("导出文件数：{0}", count));
        static void Toggle(CheckBox check) =>
            ((IToggleProvider)new CheckBoxAutomationPeer(check).GetPattern(PatternInterface.Toggle)!).Toggle();
        static void ClickView(Window dialog, string key) => Descendants(dialog).OfType<Button>()
            .Single(button => Equals(button.Content, L.T(key))).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        void Check(bool condition, string verification)
        {
            if (!condition) throw new InvalidOperationException(verification);
            checks.Add(verification);
        }
    }
}
