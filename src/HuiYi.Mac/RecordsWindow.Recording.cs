using Avalonia.Controls;
using Avalonia.Platform.Storage;
using HuiYi.Localization;

namespace HuiYi.Mac;

/// A meeting's local recordings: 另存录音… in the export menu, and saving them before the meeting is
/// deleted (the Windows app's MainWindow.AudioFile and .DeleteSession).
public partial class RecordsWindow
{
    private const string SaveRecordingLabel = "另存录音…";
    private const string MissingRecordingMessage = "本地录音已不存在。";

    /// 另存录音… at the end of the export menu, when the meeting has a recording and isn't the live one.
    private void AddRecordingExport(ContextMenu menu, string id)
    {
        if (id == model.Store.LiveId || AudioArchive.Identify(model.Store.SessionFolder(id)) is not { } recording) return;
        menu.Items.Add(new Separator());
        var save = new MenuItem { Header = L.T(SaveRecordingLabel) };
        save.Click += (_, _) => _ = SaveRecording(id, recording);
        menu.Items.Add(save);
    }

    private async Task SaveRecording(string id, AudioArchive.Identity recording)
    {
        var folder = model.Store.SessionFolder(id);
        var source = recording.Path;
        bool SourceIsAvailable() => AudioArchive.Matches(recording, AudioArchive.Identify(folder));
        if (model.Store.Get(id) is not { } session || !SourceIsAvailable())
        {
            model.Say(L.T(MissingRecordingMessage));
            return;
        }

        try
        {
            var name = RecordingBackup.SuggestedFileName(session.StartedAt, session.DisplayTitle, source);
            while (await PickRecordingDestination(source, name, L.T(SaveRecordingLabel)) is { } destination)
            {
                if (!HasRecordingExtension(source, destination))
                {
                    await Dialog.Tell(this, L.T("无法另存录音"), L.F("请保留录音的 {0} 扩展名。", Path.GetExtension(source)));
                    continue;
                }
                if (!RecordingBackup.DestinationsAreOutside(folder, [destination]))
                {
                    await Dialog.Tell(this, L.T("无法另存录音"), L.T("请选择会议目录之外的保存位置。"));
                    continue;
                }
                using var input = AudioArchive.OpenMatching(folder, recording);
                if (input == null)
                {
                    model.Say(L.T(MissingRecordingMessage));
                    return;
                }
                IsEnabled = false;
                try { await Task.Run(() => RecordingBackup.SaveOpenCopy(folder, input, destination)); }
                finally { IsEnabled = true; }
                // As the other exports do: show where the copy went.
                MacWindows.Reveal(destination);
                return;
            }
        }
        catch (Exception ex) when (IsRecordingSaveError(ex))
        {
            Log.Debug($"audio: export failed ({ex.GetType().Name})");
            if (!SourceIsAvailable()) model.Say(L.T(MissingRecordingMessage));
            else await Dialog.Tell(this, L.T("无法另存录音"), L.T("请检查保存位置是否可写，以及磁盘空间是否充足。"));
        }
    }

    private async void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        var title = L.F("删除「{0}」？", session.DisplayTitle);
        var folder = model.Store.SessionFolder(id);
        var recordings = AudioArchive.FindAudioFiles(folder).ToArray();
        if (recordings.Length == 0)
        {
            if (!await Dialog.Confirm(this, title, L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), L.T("删除"), danger: true)) return;
        }
        else
        {
            var choice = await MeetingDeletionDialog.Ask(this, title,
                L.F("逐字稿和纪要会被删除。这场会议有 {0} 个本地录音文件，可以先另存，或连同会议一起删除。", recordings.Length));
            if (choice == MeetingDeletion.Cancel) return;
            // Cancelling a save, or a copy that fails, keeps the meeting and its recordings.
            if (choice == MeetingDeletion.SaveRecordingsFirst && !await SaveRecordings(folder, session, recordings)) return;
        }

        // A recording that appeared or went away meanwhile wasn't part of what was agreed to.
        if (!recordings.SequenceEqual(AudioArchive.FindAudioFiles(folder), StringComparer.OrdinalIgnoreCase))
        {
            model.Say(L.T("本地录音已变化，请重新确认删除。"));
            return;
        }
        LibraryAction(() => model.DeleteSessions([id]));
    }

    /// Asks where each recording goes, then copies them all; false when a pick was cancelled or a copy
    /// failed (nothing is deleted then).
    private async Task<bool> SaveRecordings(string folder, Session session, string[] recordings)
    {
        var copies = new List<(string Source, string Destination)>();
        try
        {
            foreach (var source in recordings)
            {
                var name = RecordingBackup.SuggestedFileName(session.StartedAt, session.DisplayTitle, source);
                var title = L.F("另存录音（{0}/{1}）", copies.Count + 1, recordings.Length);
                while (true)
                {
                    if (await PickRecordingDestination(source, name, title) is not { } destination) return false;
                    if (!HasRecordingExtension(source, destination))
                    {
                        await Dialog.Tell(this, L.T("无法另存录音"), L.F("请保留录音的 {0} 扩展名。", Path.GetExtension(source)));
                        continue;
                    }
                    if (RecordingBackup.DestinationsAreOutside(folder, copies.Select(c => c.Destination).Append(destination)))
                    {
                        copies.Add((source, destination));
                        break;
                    }
                    await Dialog.Tell(this, L.T("无法另存录音"), L.T("请为每份录音选择不同的文件，并保存到会议目录之外。"));
                }
            }
            await CopyRecordings(folder, copies);
            return true;
        }
        catch (Exception ex) when (IsRecordingSaveError(ex))
        {
            Log.Debug($"audio: backup failed ({ex.GetType().Name})");
            await Dialog.Tell(this, L.T("无法另存录音"), L.T("未删除会议或本地录音。请检查保存位置是否可写，以及磁盘空间是否充足。"));
            return false;
        }
    }

    /// The save panel for one recording, offering only its own format; null when cancelled.
    private async Task<string?> PickRecordingDestination(string source, string fileName, string title)
    {
        var extension = Path.GetExtension(source).TrimStart('.');
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = fileName, DefaultExtension = extension, ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(extension.ToUpperInvariant()) { Patterns = ["*." + extension] }],
        });
        return file?.TryGetLocalPath();
    }

    private static bool HasRecordingExtension(string source, string destination) =>
        string.Equals(Path.GetExtension(source), Path.GetExtension(destination), StringComparison.OrdinalIgnoreCase);

    /// Copies off the UI thread, the window disabled meanwhile so the meeting can't change under it.
    private async Task CopyRecordings(string folder, IReadOnlyList<(string Source, string Destination)> copies)
    {
        IsEnabled = false;
        try { await Task.Run(() => RecordingBackup.SaveCopies(folder, copies)); }
        finally { IsEnabled = true; }
    }

    private static bool IsRecordingSaveError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
