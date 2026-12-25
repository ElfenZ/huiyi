using HuiYi.Localization;
using Microsoft.Win32;
using System.IO;
using System.Windows.Controls;

namespace HuiYi.App;

public partial class MainWindow
{
    private void AddGroupExportActions(ContextMenu menu, SessionGroup group)
    {
        var configure = UiText.Bind(new MenuItem(), ("Header", () => L.T("分组自动导出…")));
        configure.Click += (_, _) =>
        {
            menu.IsOpen = false;
            var (binding, legacy) = model.Store.GetGroupExportBinding(group.Id);
            var options = new GroupExportDialog(binding, legacy) { Owner = this };
            if (options.ShowDialog() == true)
                LibraryAction(() => model.Store.SetGroupExportBinding(group.Id, options.Selection));
        };
        menu.Items.Add(configure);
    }

    internal MeetingDraft VisibleDraft => TabCleaned.IsChecked == true ? MeetingDraft.Cleaned
        : TabLines.IsChecked == true ? MeetingDraft.Transcript : MeetingDraft.Notes;

    private void ChooseManualDrafts(string id, ManualDraftExport.Format format)
    {
        if (model.Store.Snapshot(id) is not { } meeting) return;
        var options = new ManualDraftExportDialog(meeting, VisibleDraft, format) { Owner = this };
        var accepted = options.ShowDialog() == true;
        if (options.DraftToView != MeetingDraft.None)
        {
            // The existing tab exposes its generate/update control without making an AI request.
            if (options.DraftToView == MeetingDraft.Cleaned) TabCleaned.IsChecked = true;
            else TabNotes.IsChecked = true;
            ShowDetail(id, keepTab: true);
        }
        if (!accepted) return;

        var drafts = options.Selection;
        var merge = options.Merge;
        string? destination;
        if (ManualDraftExport.UsesFolder(drafts, merge))
        {
            var picker = new OpenFolderDialog { Title = L.T("选择文件夹…") };
            destination = picker.ShowDialog(this) == true ? picker.FolderName : null;
        }
        else
        {
            var extension = ManualDraftExport.Extension(format);
            destination = PickExportFile(meeting.SuggestedFileName(extension), extension, ManualDraftExportDialog.FormatLabel(format),
                protectExisting: true, title: options.Title);
        }
        var result = ManualDraftExport.Save(model.Store, id, format, drafts, merge, destination, model.Settings.SpeakerDisplay);
        switch (result.Status)
        {
            case ManualDraftExport.Status.Completed:
                Native.Open(Path.GetDirectoryName(result.Saved[0])!);
                break;
            case ManualDraftExport.Status.Unavailable:
                model.Say(L.T("稿件在导出前发生变化，请返回会议查看或更新。"));
                break;
            case ManualDraftExport.Status.InvalidSelection:
                model.Say(L.T("请至少选择一份可用稿件。"));
                break;
            case ManualDraftExport.Status.Failed:
                var saved = result.Saved.Count == 0 ? L.T("无") : FileNames(result.Saved);
                var status = L.F("已导出：{0}", saved) + "\n" + L.F("未导出：{0}", FileNames(result.NotSaved));
                Dialog.Confirm(this, L.T("导出失败"), status + "\n\n" + L.T("请检查保存位置是否可写，或换一个文件名后重试。"), L.T("确定"));
                break;
        }

        static string FileNames(IEnumerable<string> paths) => "\n" + string.Join("\n", paths.Select(Path.GetFileName));
    }

    private string? PickExportFile(string name, string extension, string filter, bool protectExisting, string title = "")
    {
        var picker = new SaveFileDialog
        {
            FileName = name, Filter = filter + "|*" + extension, DefaultExt = extension, AddExtension = true,
            Title = title, OverwritePrompt = !protectExisting,
        };
        while (picker.ShowDialog(this) == true)
        {
            if (!protectExisting || (!File.Exists(picker.FileName) && !Directory.Exists(picker.FileName))) return picker.FileName;
            if (!Dialog.Confirm(this, L.T("导出文件已存在"), L.T("为保留原文件，请换一个文件名或位置。"), L.T("另存为"))) return null;
            var folder = Path.GetDirectoryName(picker.FileName)!;
            picker.InitialDirectory = folder;
            for (var number = 2; ; number++)
            {
                var candidate = MeetingFileName.Numbered(name, number);
                var path = Path.Combine(folder, candidate);
                if (File.Exists(path) || Directory.Exists(path)) continue;
                picker.FileName = candidate;
                break;
            }
        }
        return null;
    }
}
