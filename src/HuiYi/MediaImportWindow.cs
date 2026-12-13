using System.IO;
using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;
using Microsoft.Win32;

namespace HuiYi.App;

public sealed class MediaImportWindow : Window
{
    private readonly AppModel model;
    internal AsrChoicePicker ModelPicker { get; } = new();
    private readonly TextBox link = new();
    private readonly CheckBox keepAudio = new() { IsChecked = true, FontSize = DesktopType.Detail, Foreground = Theme.Grey, Margin = new(2, 12, 0, 0), Cursor = System.Windows.Input.Cursors.Hand };
    private readonly TextBlock routeHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Margin = new(0, 4, 0, 16) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Grey, FontSize = DesktopType.Detail, Margin = new(2, 14, 0, 0), Visibility = Visibility.Collapsed };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 5, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button file = new() { FontSize = DesktopType.Label, Padding = new(22, 8, 22, 8), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Button download = new() { FontSize = DesktopType.Label, Padding = new(16, 7, 16, 7), Margin = new(8, 0, 0, 0), IsEnabled = false };
    private readonly Button cancel = new() { FontSize = DesktopType.Label, Padding = new(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 20, 0, 0) };
    private readonly Border drop = new();
    private readonly System.Windows.Shapes.Rectangle outline = new()
    {
        Stroke = Theme.Line, StrokeThickness = 1.5, StrokeDashArray = [4, 3], RadiusX = 12, RadiusY = 12, IsHitTestVisible = false,
    };
    private CancellationTokenSource? cancellation;
    private bool saving;
    public string? ImportedId { get; private set; }

    /// Media the recognizer can read (Media Foundation): the picker's filter and what a drop accepts.
    private static readonly string[] Kinds = [".wav", ".mp3", ".m4a", ".mp4", ".wma", ".aac", ".flac", ".wmv", ".avi", ".mov", ".mkv", ".webm"];

    public MediaImportWindow(AppModel model)
    {
        this.model = model;
        // One column: the file (what most people import) as the big target, a link below it.
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)FindResource("Ground");
        Foreground = Theme.Ink;
        UiText.Set(this, "Title", () => L.T("导入音视频"));
        var panel = new StackPanel { Margin = new(24, 22, 24, 20) };
        var heading = new TextBlock { FontSize = DesktopType.Heading, FontWeight = FontWeights.SemiBold };
        UiText.Set(heading, "Text", () => L.T("导入音视频"));
        panel.Children.Add(heading);
        routeHint.Style = (Style)FindResource("DesktopHelper");
        var modelLabel = ModelPicker.MakeLabel("识别模型");
        modelLabel.Margin = new(0, 8, 0, 0);
        panel.Children.Add(modelLabel);
        panel.Children.Add(ModelPicker);
        ModelPicker.Refresh(model, model.ImportAsrChoice,
            explicitChoice: model.Settings.AsrTranscribeChoice != null, includeLegacy: true);
        ModelPicker.Picked += _ => PreviewRoute();
        PreviewRoute();
        panel.Children.Add(routeHint);

        // The drop target: a dashed card that lights up while a file is dragged over it.
        var inside = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        inside.Children.Add(new TextBlock
        {
            Text = "\uE8B5", FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 28,
            Foreground = Theme.Primary, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 0, 0, 12),
        });
        file.Style = (Style)FindResource("PrimaryBtn");
        UiText.Set(file, "Content", () => L.T("选择本地文件"));
        inside.Children.Add(file);
        var hint = new TextBlock { FontSize = DesktopType.Detail, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new(0, 10, 0, 0) };
        UiText.Set(hint, "Text", () => L.T("也可以把文件拖到这里 · 支持 WAV、MP3、M4A、MP4、FLAC 等"));
        inside.Children.Add(hint);
        drop.Child = inside;
        drop.Background = Theme.Surface;
        drop.CornerRadius = new CornerRadius(12);
        drop.Padding = new Thickness(20, 24, 20, 22);
        drop.AllowDrop = true;
        drop.DragEnter += (_, e) => Hover(e, true);
        drop.DragOver += (_, e) => Hover(e, true);
        drop.DragLeave += (_, _) => Light(false);
        drop.Drop += async (_, e) =>
        {
            Light(false);
            if (Dropped(e) is { } path) await Run(path, false);
        };
        // The dashed outline over the card (a Border can't dash).
        var target = new Grid();
        target.Children.Add(drop);
        target.Children.Add(outline);
        panel.Children.Add(target);

        // Or a link.
        var or = new Grid { Margin = new(0, 18, 0, 10) };
        or.ColumnDefinitions.Add(new ColumnDefinition());
        or.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        or.ColumnDefinitions.Add(new ColumnDefinition());
        var orText = new TextBlock { FontSize = DesktopType.Detail, Foreground = Theme.Grey, Margin = new(10, 0, 10, 0) };
        UiText.Set(orText, "Text", () => L.T("或粘贴视频链接"));
        Grid.SetColumn(orText, 1);
        foreach (var col in new[] { 0, 2 })
        {
            var line = new Border { Height = 1, Background = Theme.Line, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(line, col);
            or.Children.Add(line);
        }
        or.Children.Add(orText);
        panel.Children.Add(or);
        var linkRow = new DockPanel();
        download.Style = (Style)FindResource("Btn");
        UiText.Set(download, "Content", () => L.T("识别链接"));
        DockPanel.SetDock(download, Dock.Right);
        linkRow.Children.Add(download);
        link.Style = (Style)FindResource("Field");
        UiText.Set(link, "Tag", () => L.T("B 站、YouTube 等视频页面的链接"));
        link.TextChanged += (_, _) => download.IsEnabled = cancellation == null && link.Text.Trim().Length > 0;
        link.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && download.IsEnabled) await Run(link.Text.Trim(), true); };
        linkRow.Children.Add(link);
        panel.Children.Add(linkRow);

        UiText.Set(keepAudio, "Content", () => L.T("保留本地音频副本，供逐字稿回听"));
        panel.Children.Add(keepAudio);

        panel.Children.Add(status);
        panel.Children.Add(progress);
        cancel.Style = (Style)FindResource("Btn");
        UiText.Set(cancel, "Content", () => L.T("关闭"));
        panel.Children.Add(cancel);
        var viewport = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, panel, minWidth: 475);
        Width = Math.Max(Width, MinWidth);
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        file.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Filter = L.T("音视频文件") + "|" + string.Join(";", Kinds.Select(k => "*" + k)) + "|" + L.T("所有文件") + "|*.*"
            };
            if (picker.ShowDialog(this) == true) await Run(picker.FileName, false);
        };
        download.Click += async (_, _) => await Run(link.Text.Trim(), true);
        cancel.Click += (_, _) =>
        {
            if (cancellation == null) Close();
            else if (!saving) cancellation.Cancel();
        };
        Closing += (_, e) =>
        {
            if (cancellation == null) return;
            e.Cancel = true;
            if (!saving) cancellation.Cancel();
        };
    }

    private void Light(bool on)
    {
        drop.Background = on ? Theme.PrimarySoft : Theme.Surface;
        outline.Stroke = on ? Theme.Primary : Theme.Line;
    }

    private void Hover(DragEventArgs e, bool on)
    {
        var ok = cancellation == null && Dropped(e) != null;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        Light(ok && on);
    }

    /// The one media file being dropped, or null.
    private static string? Dropped(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && File.Exists(files[0])
        && Kinds.Contains(Path.GetExtension(files[0]).ToLowerInvariant()) ? files[0] : null;

    private static string RouteDescription(AppModel.CloudAsrRoute? cloud) => cloud != null
        ? L.F("云识别：{0}。音频将发送到此服务。", cloud.Destination)
        : L.T("在本机识别，不上传音频。");

    private void PreviewRoute()
    {
        var choice = ModelPicker.Choice;
        var route = AppSettings.AsrChoiceRemoteBackend(choice) is { } backend
            ? AppModel.DescribeCloudAsrRoute(model.Settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice)) : null;
        UiText.Set(routeHint, "Text", () => choice == null ? L.T(AsrChoicePicker.ModelLibraryHint) : RouteDescription(route));
    }

    private const string FfmpegTitle = "下载 ffmpeg？";
    private const string FfmpegApprove = "下载并继续";
    private static string FfmpegMessage(long bytes) => L.F("Windows 无法解码此文件。需下载约 {0} MB 的 ffmpeg 组件来提取音轨。", (long)Math.Ceiling(bytes / 1_000_000.0));

    internal static Window PreviewFfmpegConsent(long bytes) => Dialog.ForSnapshot(L.T(FfmpegTitle), FfmpegMessage(bytes), L.T(FfmpegApprove), false);

    /// Runs one import with its chosen recognizer and confirms any audio upload first.
    internal async Task Run(string input, bool remote, Func<string, bool>? confirmation = null,
        Func<AppModel.MediaRecognitionRoute, string, IProgress<double>, CancellationToken, string?, Task<Session>>? recognize = null)
    {
        if (cancellation != null || ImportedId != null) return;
        if (ModelPicker.Choice is not { } choice || !model.IsAsrChoiceReady(choice))
        {
            ModelPicker.Refresh(model, model.ImportAsrChoice,
                explicitChoice: model.Settings.AsrTranscribeChoice != null, includeLegacy: true);
            PreviewRoute();
            status.Visibility = Visibility.Visible;
            UiText.Set(status, "Text", () => L.T("请选择一个已就绪的识别模型。"));
            return;
        }
        var route = model.CaptureMediaRecognitionRoute(choice);
        UiText.Set(routeHint, "Text", () => RouteDescription(route.Cloud));
        if (route.Cloud is { } cloud)
        {
            var message = L.F("录音和此服务支持的热词将发送到 {0}。识别模型：{1}。", cloud.Destination, cloud.ModelLabel);
            if (!(confirmation?.Invoke(message) ?? Dialog.Confirm(this, L.T("发送音频进行云识别？"), message, L.T("发送并识别")))) return;
        }

        cancellation = new();
        var token = cancellation.Token;
        var saveAudio = keepAudio.IsChecked == true;
        file.IsEnabled = download.IsEnabled = link.IsEnabled = keepAudio.IsEnabled = ModelPicker.IsEnabled = false;
        status.Visibility = Visibility.Visible;
        drop.AllowDrop = false;
        UiText.Set(cancel, "Content", () => L.T("取消"));
        progress.IsIndeterminate = true;
        progress.Visibility = Visibility.Visible;
        progress.Value = 0;
        string? directory = null;
        string? tempWav = saveAudio ? Path.Combine(Path.GetTempPath(), $"HuiYi-import-audio-{Guid.NewGuid():N}.wav") : null;
        var archiveFailed = false;
        try
        {
            using var weights = model.ReserveImportWeights(route);
            var path = input;
            string? title = null;
            if (remote)
            {
                UiText.Set(status, "Text", () => L.T("正在下载音轨，首次使用会下载 yt-dlp…"));
                directory = Path.Combine(Path.GetTempPath(), "HuiYi-import-" + Guid.NewGuid().ToString("N"));
                var downloaded = await VideoDownload.Download(input, directory, token);
                path = downloaded.Path;
                title = downloaded.Title;
            }
            UiText.Set(status, "Text", () => L.T("正在识别音轨…"));
            progress.IsIndeterminate = false;
            var reporter = new Progress<double>(value => progress.Value = value);
            var stages = new Progress<MediaExtractionStage>(stage =>
            {
                if (cancellation?.Token != token || saving) return;
                progress.IsIndeterminate = stage == MediaExtractionStage.Extracting;
                UiText.Set(status, "Text", () => L.T(stage switch
                {
                    MediaExtractionStage.Downloading => "正在下载 ffmpeg…",
                    MediaExtractionStage.Extracting => "正在提取音轨…",
                    _ => "正在识别音轨…",
                }));
            });
            var extractor = new WindowsMediaAudioExtractor((bytes, ct) => Dispatcher.InvokeAsync(() =>
                Dialog.Confirm(this, L.T(FfmpegTitle), FfmpegMessage(bytes), L.T(FfmpegApprove)),
                System.Windows.Threading.DispatcherPriority.Normal, ct).Task, stages);
            var session = await (recognize == null ? model.TranscribeMedia(route, path, reporter, token, tempWav, extractor: extractor)
                : recognize(route, path, reporter, token, tempWav));
            if (title != null) session.Title = title;
            session.TemplateId = model.Settings.DefaultTemplateId;
            token.ThrowIfCancellationRequested();
            // Publishing the meeting is the last cancellation boundary; commit and archiving cannot be interrupted.
            saving = true;
            cancel.IsEnabled = false;
            UiText.Set(cancel, "Content", () => L.T("关闭"));
            UiText.Set(status, "Text", () => L.T("正在保存会议记录…"));
            progress.IsIndeterminate = true;
            var id = await Task.Run(() => model.Store.Import(session));
            ImportedId = id;
            if (tempWav != null)
            {
                UiText.Set(status, "Text", () => L.T("正在保存本地音频…"));
                archiveFailed = !await SaveAudio(id, tempWav);
                if (archiveFailed) UiText.Set(status, "Text", () => L.T("会议已保存，本地音频未能保存。"));
            }
        }
        catch (OperationCanceledException) { UiText.Set(status, "Text", () => L.T("已取消导入")); }
        catch (ModelsNotReadyException)
        {
            UiText.Set(status, "Text", () => L.T("导入失败") + " · " + L.T("请先完成识别模型下载"));
        }
        catch (MediaImportException known)
        {
            Log.Debug($"import: failed {known.Failure}");
            UiText.Set(status, "Text", () => L.T("导入失败") + " · " + known.Localized);
        }
        catch (Exception error)
        {
            Log.Debug($"import: failed {error.GetType().Name}");
            // Decoder failures may include a private file path. Keep that out of the debug log.
            UiText.Set(status, "Text", () => L.T("导入失败") + " · " + error.Message);
        }
        finally
        {
            cancellation.Dispose(); cancellation = null;
            saving = false;
            var retry = ImportedId == null;
            file.IsEnabled = link.IsEnabled = keepAudio.IsEnabled = ModelPicker.IsEnabled = retry;
            download.IsEnabled = retry && link.Text.Trim().Length > 0;
            drop.AllowDrop = retry;
            progress.IsIndeterminate = false;
            progress.Visibility = Visibility.Collapsed;
            cancel.IsEnabled = true;
            UiText.Set(cancel, "Content", () => L.T("关闭"));
        }
        if (ImportedId != null && !archiveFailed) Close();
    }

    private async Task<bool> SaveAudio(string id, string wav)
    {
        try
        {
            var folder = model.Store.SessionFolder(id);
            var archived = await Task.Run(() => WindowsAudioArchive.CompressToLocalArchive(folder, [wav]));
            if (archived != null)
            {
                model.Store.SetHasAudio(id, true);
                return true;
            }
            Log.Debug("import: audio archive failed (empty)");
        }
        catch (Exception ex)
        {
            // Keep the imported meeting and avoid logging private paths.
            Log.Debug($"import: audio archive failed ({ex.GetType().Name})");
        }
        return false;
    }
}
