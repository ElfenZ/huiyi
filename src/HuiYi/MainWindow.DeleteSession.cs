using System.IO;
using HuiYi.Localization;

namespace HuiYi.App;

public partial class MainWindow
{
    private async void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        var title = L.F("删除「{0}」？", session.DisplayTitle);
        var folder = model.Store.SessionFolder(id);
        var recordings = AudioArchive.FindAudioFiles(folder).ToArray();
        if (recordings.Length == 0)
        {
            if (Dialog.ConfirmMeetingDeletion(this, title, L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), hasRecording: false) != true) return;
        }
        else
        {
            var save = Dialog.ConfirmMeetingDeletion(this, title,
                L.F("逐字稿和纪要会被删除。这场会议有 {0} 个本地录音文件，可以先另存，或连同会议一起删除。", recordings.Length), hasRecording: true);
            if (save == null) return;
            if (save == true && !await SaveRecordings(folder, session, recordings)) return;
        }

        if (!recordings.SequenceEqual(AudioArchive.FindAudioFiles(folder), StringComparer.OrdinalIgnoreCase))
        {
            model.Say(L.T("本地录音已变化，请重新确认删除。"));
            return;
        }
        if (selected == id) ApplyAudioPath(null);
        LibraryAction(() => model.Store.Delete(id));
        if (selected == id && model.Store.Get(id) == null) selected = null;
        RefreshList();
    }

    private async Task<bool> SaveRecordings(string folder, Session session, string[] recordings)
    {
        var copies = new List<(string Source, string Destination)>();
        try
        {
            foreach (var source in recordings)
            {
                var name = RecordingBackup.SuggestedFileName(session.StartedAt, session.DisplayTitle, source);
                var picker = RecordingSaveDialog(source, name, L.F("另存录音（{0}/{1}）", copies.Count + 1, recordings.Length));
                while (true)
                {
                    if (picker.ShowDialog(this) != true) return false;
                    if (!string.Equals(Path.GetExtension(source), Path.GetExtension(picker.FileName), StringComparison.OrdinalIgnoreCase))
                    {
                        Dialog.Confirm(this, L.T("无法另存录音"), L.F("请保留录音的 {0} 扩展名。", Path.GetExtension(source)), L.T("确定"));
                        continue;
                    }
                    if (RecordingBackup.DestinationsAreOutside(folder, copies.Select(c => c.Destination).Append(picker.FileName))) break;
                    Dialog.Confirm(this, L.T("无法另存录音"), L.T("请为每份录音选择不同的文件，并保存到会议目录之外。"), L.T("确定"));
                }
                copies.Add((source, picker.FileName));
            }
            await CopyRecordings(folder, copies);
            return true;
        }
        catch (Exception ex) when (IsRecordingSaveError(ex))
        {
            Log.Debug($"audio: backup failed ({ex.GetType().Name})");
            Dialog.Confirm(this, L.T("无法另存录音"), L.T("未删除会议或本地录音。请检查保存位置是否可写，以及磁盘空间是否充足。"), L.T("确定"));
            return false;
        }
    }
}
