using System.Windows.Controls;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using HuiYi.Localization;
using Microsoft.Win32;

namespace HuiYi.App;

public partial class MainWindow
{
    private void OpenRecording_Click(object sender, RoutedEventArgs e)
    {
        if (selected is { } id) LaunchRecording(id, reveal: false);
    }

    private void RevealRecording_Click(object sender, RoutedEventArgs e)
    {
        if (selected is { } id) LaunchRecording(id, reveal: true);
    }

    private const string SaveRecordingLabel = "另存录音…";
    private const string MissingRecordingMessage = "本地录音已不存在。";

    private void LaunchRecording(string id, bool reveal)
    {
        // The file may have been moved or removed since this meeting was displayed.
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        if (selected == id) ApplyAudioPath(path);
        if (path == null)
        {
            model.Say(L.T(MissingRecordingMessage));
            return;
        }

        try
        {
            var start = reveal
                ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{path}\"")
                : new ProcessStartInfo(path) { UseShellExecute = true };
            using var process = Process.Start(start);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Debug($"audio: file action failed ({ex.GetType().Name})");
            model.Say(L.T(File.Exists(path)
                ? "无法打开本机录音，请检查文件和系统的默认播放器。"
                : MissingRecordingMessage));
        }
    }

    internal void AddRecordingExport(ContextMenu menu, string id)
    {
        if (id == model.Store.LiveId || AudioArchive.FindAudioFile(model.Store.SessionFolder(id)) is not { } source) return;
        menu.Items.Add(new Separator());
        var save = UiText.Bind(new MenuItem(), ("Header", () => L.T(SaveRecordingLabel)));
        save.Click += async (_, _) => await SaveRecording(id, source);
        menu.Items.Add(save);
    }

    private async Task SaveRecording(string id, string source)
    {
        var folder = model.Store.SessionFolder(id);
        bool SourceIsAvailable() => AudioArchive.FindAudioFiles(folder).Contains(source, StringComparer.OrdinalIgnoreCase);
        if (model.Store.Get(id) is not { } session || !SourceIsAvailable())
        {
            model.Say(L.T(MissingRecordingMessage));
            return;
        }

        try
        {
            var extension = Path.GetExtension(source);
            var name = RecordingBackup.SuggestedFileName(session.StartedAt, session.DisplayTitle, source);
            var picker = RecordingSaveDialog(source, name, L.T(SaveRecordingLabel));
            while (picker.ShowDialog(this) == true)
            {
                if (!SourceIsAvailable())
                {
                    model.Say(L.T(MissingRecordingMessage));
                    return;
                }
                var destination = picker.FileName;
                if (!string.Equals(Path.GetExtension(destination), extension, StringComparison.OrdinalIgnoreCase))
                {
                    Dialog.Confirm(this, L.T("无法另存录音"), L.F("请保留录音的 {0} 扩展名。", extension), L.T("确定"));
                    continue;
                }
                if (!RecordingBackup.DestinationsAreOutside(folder, [destination]))
                {
                    Dialog.Confirm(this, L.T("无法另存录音"), L.T("请选择会议目录之外的保存位置。"), L.T("确定"));
                    continue;
                }
                await CopyRecordings(folder, [(source, destination)]);
                return;
            }
        }
        catch (Exception ex) when (IsRecordingSaveError(ex))
        {
            Log.Debug($"audio: export failed ({ex.GetType().Name})");
            if (!SourceIsAvailable()) model.Say(L.T(MissingRecordingMessage));
            else Dialog.Confirm(this, L.T("无法另存录音"), L.T("请检查保存位置是否可写，以及磁盘空间是否充足。"), L.T("确定"));
        }
    }

    private static SaveFileDialog RecordingSaveDialog(string source, string fileName, string title)
    {
        var extension = Path.GetExtension(source);
        return new SaveFileDialog
        {
            Title = title,
            FileName = fileName,
            Filter = $"{extension[1..].ToUpperInvariant()} (*{extension})|*{extension}",
            DefaultExt = extension,
            AddExtension = true,
            OverwritePrompt = true,
        };
    }

    private async Task CopyRecordings(string folder, IReadOnlyList<(string Source, string Destination)> copies)
    {
        IsEnabled = false;
        try { await Task.Run(() => RecordingBackup.SaveCopies(folder, copies)); }
        finally { IsEnabled = true; }
    }

    private static bool IsRecordingSaveError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException;
}
