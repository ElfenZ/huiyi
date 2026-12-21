using HuiYi.Localization;
using HuiYi.Speech;
using HuiYi.Sync;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Store = HuiYi.SessionStore;

namespace HuiYi.App;

internal sealed class RecordingTranscriptWindow : Window
{
    private readonly AppModel model;
    internal AsrChoicePicker ModelPicker { get; } = new();
    private readonly Store.TranscriptPreview original;
    private readonly AudioArchive.Identity? archive;
    private readonly TextBlock routeText = Text(), status = Text(), sync = Text();
    internal Button StartButton { get; }
    private readonly Button retry, retryFailed, apply, restore, close;
    private readonly ProgressBar progress = new() { Height = 5, Maximum = 1, Visibility = Visibility.Collapsed };
    private readonly TextBox candidateText;
    private CancellationTokenSource? running;
    private Session? candidate;
    private ArchiveTranscription? archiveWork;
    private AppModel.MediaRecognitionRoute? archiveRoute;
    private readonly SortedDictionary<(double Start, int Index), ArchiveSegmentPreview> archivePreview = new();
    private readonly DispatcherTimer previewUpdate = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(80) };
    private bool stale, audioInvalid, closed;
    internal string SessionId => original.Meeting.Id;

    internal RecordingTranscriptWindow(AppModel model, Store.TranscriptPreview original)
    {
        this.model = model;
        this.original = original;
        archive = AudioArchive.Identify(model.Store.SessionFolder(SessionId));
        UiText.Set(this, "Title", () => L.T("重新转录录音"));
        Width = 820;
        Height = 620;
        Background = (Brush)FindResource("Ground");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new(22), LastChildFill = true };
        Content = root;
        var header = new StackPanel { Margin = new(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(new TextBlock { Text = original.Meeting.DisplayTitle, FontSize = DesktopType.MeetingTitle, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        header.Children.Add(ModelPicker.MakeLabel("识别模型"));
        header.Children.Add(ModelPicker);
        ModelPicker.Refresh(model, model.TranscribeChoice, AsrScene.Transcribe, explicitChoice: model.Settings.AsrTranscribeChoice != null);
        ModelPicker.Picked += _ => PreviewRoute();
        header.Children.Add(routeText);
        PreviewRoute();
        header.Children.Add(UiText.Bind(Text(), ("Text", () => L.T("新稿不会沿用旧译文、星标或发言人编号与姓名。混合录音无法恢复原来的音轨归属。"))));
        header.Children.Add(sync);
        var footer = new StackPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        footer.Children.Add(progress);
        footer.Children.Add(status);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(actions);
        close = Action("关闭", (_, _) => { if (running != null) Cancel(); else Close(); });
        restore = Action("恢复旧稿", (_, _) => Change(restoreOld: true));
        retry = Action("改用本机重试", async (_, _) => await Run(local: true));
        retry.Visibility = Visibility.Collapsed;
        retryFailed = Action("仅重试失败部分", async (_, _) => await Run(local: false, failedOnly: true));
        retryFailed.Visibility = Visibility.Collapsed;
        StartButton = Action("开始转录", async (_, _) => await Run(local: false), primary: true);
        apply = Action("采用新稿", (_, _) => Change(restoreOld: false), primary: true);
        foreach (var button in new[] { close, restore, retry, retryFailed, StartButton, apply }) actions.Children.Add(button);
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new());
        columns.ColumnDefinitions.Add(new() { Width = new(12) });
        columns.ColumnDefinitions.Add(new());
        var oldPane = Pane("当前逐字稿", out var oldText);
        oldText.Text = Format(original.Meeting);
        var newPane = Pane("新稿预览", out candidateText);
        previewUpdate.Tick += (_, _) => ShowArchivePreview();
        Grid.SetColumn(newPane, 2);
        columns.Children.Add(oldPane);
        columns.Children.Add(newPane);
        root.Children.Add(columns);
        var viewport = new System.Windows.Controls.ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Content = null;
        viewport.Content = root;
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, root, minWidth: 490, minHeight: 430);
        Closing += (_, e) => { if (running != null) { e.Cancel = true; running.Cancel(); } };
        model.Sync.Changed += SyncChanged;
        model.StateChanged += Refresh;
        Closed += (_, _) =>
        {
            closed = true;
            Cancel();
            previewUpdate.Stop();
            archiveWork?.Dispose();
            archiveWork = null;
            model.Sync.Changed -= SyncChanged;
            model.StateChanged -= Refresh;
        };
        if (archive == null) Status("没有可读取的本机录音，无法重新转录。");
        Refresh();
    }

    private static TextBlock Text() => new() { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Foreground = Theme.Grey, Margin = new(0, 5, 0, 3) };

    private Button Action(string label, RoutedEventHandler click, bool primary = false)
    {
        var button = new Button { Style = (Style)FindResource(primary ? "PrimaryBtn" : "GhostBtn"), Margin = new(6, 4, 0, 0) };
        UiText.Set(button, "Content", () => L.T(label));
        button.Click += click;
        return button;
    }

    private static FrameworkElement Pane(string label, out TextBox body)
    {
        var panel = new DockPanel();
        var title = UiText.Bind(new TextBlock { FontSize = DesktopType.Label, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 5) }, ("Text", () => L.T(label)));
        DockPanel.SetDock(title, Dock.Top);
        panel.Children.Add(title);
        body = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = DesktopType.Body, VerticalContentAlignment = VerticalAlignment.Top, Padding = new(10), Background = Theme.Surface, BorderBrush = Theme.Line };
        panel.Children.Add(body);
        return panel;
    }

    private static string Format(Session session) => string.Join("\n\n", session.Lines.Select(l =>
        $"{TranscriptExport.Clock(l.T)}  {l.Src}" + (string.IsNullOrWhiteSpace(l.Dst) ? "" : "\n" + l.Dst)));

    private void PreviewRoute()
    {
        var choice = ModelPicker.Choice;
        if (AppSettings.AsrChoiceRemoteBackend(choice) is { } backend)
        {
            var cloud = AppModel.DescribeCloudAsrRoute(model.Settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice));
            UiText.Set(routeText, "Text", () => backend == AsrBackends.Soniox ? SonioxFileUi.Route()
                : L.F("云端 · {0} · {1}", cloud.Destination, cloud.ModelLabel));
        }
        else if (AppSettings.AsrChoiceLocalModel(choice) is { } local)
            UiText.Set(routeText, "Text", () => L.F("本机 · {0}。音频不会上传。", L.T(AsrModels.InfoOf(local).NameKey)));
        else UiText.Set(routeText, "Text", () => model.RetiredAsrHintMessage(model.TranscribeChoice, AsrScene.Transcribe)
            ?? L.T(AsrChoicePicker.ModelLibraryHint));
    }

    private void DescribeRoute(AppModel.MediaRecognitionRoute use) => UiText.Set(routeText, "Text", () =>
        use.Cloud switch
        {
            { Backend: AsrBackends.Soniox } => SonioxFileUi.Route(),
            { } cloud => L.F("云端 · {0} · {1}", cloud.Destination, cloud.ModelLabel),
            _ => L.F("本机 · {0}。音频不会上传。", L.T(AsrModels.InfoOf(use.LocalModel).NameKey)),
        });

    private void Status(string key) => UiText.Set(status, "Text", () => L.T(key));
    private bool SyncBlocked() => model.Settings.Sync.Enabled || model.Sync.Status.State == SyncState.Syncing;
    private void SyncChanged() => Dispatcher.BeginInvoke((Action)Refresh);

    internal void Refresh()
    {
        if (closed) return;
        var blocked = SyncBlocked();
        UiText.Set(sync, "Text", () => L.T(blocked
            ? "云同步开启或正在同步：可以预览，不能采用或恢复。"
            : "采用或恢复只修改本机。重新开启云同步时，其他设备的稿件可能与本机冲突。"));
        bool idle = running == null;
        bool hasPreview = candidate != null;
        StartButton.IsEnabled = idle && !stale && !audioInvalid && archive != null;
        StartButton.Style = (Style)FindResource(hasPreview ? "GhostBtn" : "PrimaryBtn");
        UiText.Set(StartButton, "Content", () => L.T(hasPreview ? "重新转录" : "开始转录"));
        apply.Visibility = hasPreview ? Visibility.Visible : Visibility.Collapsed;
        apply.IsEnabled = idle && !stale && !audioInvalid && !blocked && (archiveWork?.CanAdopt(acceptMissing: true) ?? true);
        UiText.Set(apply, "Content", () => L.T(archiveWork?.FailedCount > 0 ? "采用有缺失的新稿" : "采用新稿"));
        retryFailed.Visibility = archiveWork?.CanRetry == true ? Visibility.Visible : Visibility.Collapsed;
        retryFailed.IsEnabled = idle && !stale && !audioInvalid;
        restore.Visibility = model.Store.CanRestoreTranscript(SessionId) ? Visibility.Visible : Visibility.Collapsed;
        restore.IsEnabled = idle && !stale && !blocked;
        retry.IsEnabled = idle && !stale;
        ModelPicker.IsEnabled = idle && !stale;
        UiText.Set(close, "Content", () => L.T(idle ? "关闭" : "取消"));
    }

    internal async Task Run(bool local, Func<string, bool>? confirmation = null,
        Func<AppModel.MediaRecognitionRoute, string, IProgress<double>, CancellationToken, SpeechVocabulary, Task<Session>>? recognize = null,
        bool failedOnly = false)
    {
        if (closed || running != null || stale || audioInvalid || archive == null) return;
        if (failedOnly && (archiveRoute == null || archiveWork?.CanRetry != true)) return;
        var folder = model.Store.SessionFolder(SessionId);
        if (!AudioArchive.Matches(archive, AudioArchive.Identify(folder))) { InvalidateAudio(); return; }
        if (!model.Store.IsCurrentTranscript(original)) { InvalidateTranscript(); return; }
        var choice = ModelPicker.Choice;
        if (!failedOnly && !local && (choice == null || !model.IsAsrChoiceReady(choice, AsrScene.Transcribe)))
        {
            ModelPicker.Refresh(model, model.TranscribeChoice, AsrScene.Transcribe, explicitChoice: model.Settings.AsrTranscribeChoice != null);
            PreviewRoute();
            Status("请选择一个已就绪的识别模型。");
            return;
        }
        var use = failedOnly ? archiveRoute! : model.CaptureMediaRecognitionRoute(choice, sessionId: SessionId, localOnly: local);
        DescribeRoute(use);
        if (!failedOnly && use.Cloud is { } cloud)
        {
            var message = use.IsSonioxFile ? SonioxFileUi.Confirm()
                : L.F("录音和此服务支持的热词将发送到 {0}。识别模型：{1}。", cloud.Destination, cloud.ModelLabel);
            if (!(confirmation?.Invoke(message) ?? Dialog.Confirm(this, L.T("发送音频进行云识别？"), message, L.T("发送并识别")))) return;
        }
        if (!model.Store.IsCurrentTranscript(original)) { InvalidateTranscript(); return; }
        if (closed) return;
        using var audio = AudioArchive.OpenMatching(folder, archive);
        if (audio == null) { InvalidateAudio(); return; }
        candidate = null;
        // An owner can close this window without waiting for its Closing handler. While running,
        // the operation alone owns the spool; Closed can only dispose an idle draft.
        var operationWork = failedOnly ? archiveWork : null;
        if (!failedOnly) archiveWork?.Dispose();
        archiveWork = null;
        if (!failedOnly)
        {
            archiveRoute = null;
            archivePreview.Clear();
            candidateText.Clear();
        }
        retry.Visibility = Visibility.Collapsed;
        running = new();
        var operation = running;
        var token = operation.Token;
        progress.Value = 0;
        progress.IsIndeterminate = true;
        progress.Visibility = Visibility.Visible;
        Status("正在转录录音…");
        Refresh();
        try
        {
            var reporter = new Progress<double>(value =>
            {
                if (closed || running != operation) return;
                progress.IsIndeterminate = false;
                progress.Value = value;
            });
            Session result;
            if (recognize == null && use.Cloud is { Legacy: null })
            {
                if (!failedOnly && !use.IsSonioxFile) Status("正在切分录音…");
                var fileStages = new Progress<SonioxFileProgress>(stage =>
                {
                    if (closed || running != operation) return;
                    UiText.Set(status, "Text", () => SonioxFileUi.Stage(stage));
                });
                var segments = new Progress<ArchiveTranscriptProgress>(update =>
                {
                    if (closed || running != operation) return;
                    if (update.Segment is { } item)
                    {
                        archivePreview[(item.Start, item.Index)] = item;
                        if (!previewUpdate.IsEnabled) previewUpdate.Start();
                    }
                    progress.IsIndeterminate = false;
                    progress.Value = update.Total == 0 ? 0 : (double)update.Completed / update.Total;
                    UiText.Set(status, "Text", () => update.Retrying > 0
                        ? L.F("已处理 {0}/{1} 段：有稿 {2} 段，无文字 {3} 段，失败 {4} 段，待重试 {5} 段。",
                            update.Completed, update.Total, update.WithTranscript, update.Empty, update.Failed, update.Retrying)
                        : L.F("已处理 {0}/{1} 段：有稿 {2} 段，无文字 {3} 段，失败 {4} 段。",
                            update.Completed, update.Total, update.WithTranscript, update.Empty, update.Failed));
                });
                var recognized = await model.TranscribeArchiveCloud(use, audio.Name, operationWork,
                    reporter, segments, token, fileStages);
                operationWork = recognized.Work;
                result = recognized.Draft;
            }
            else
            {
                result = recognize == null
                    ? await model.TranscribeMedia(use, audio.Name, reporter, token, null, archived: true)
                    : await recognize(use, audio.Name, reporter, token, use.Vocabulary!);
            }
            token.ThrowIfCancellationRequested();
            if (closed) return;
            if (!model.Store.IsCurrentTranscript(original)) { InvalidateTranscript(); return; }
            if (!AudioArchive.Matches(archive, AudioArchive.Identify(folder))) { InvalidateAudio(); return; }
            if (previewUpdate.IsEnabled) ShowArchivePreview();
            if (operationWork?.UnreachableService is { } address)
            {
                UiText.Set(status, "Text", () => MediaImportException.QwenAlignerMessage(address) + " "
                    + L.T("网络恢复后，点「仅重试失败部分」继续。"));
                return;
            }
            if (operationWork is { FailedCount: > 0 } incomplete)
            {
                if (incomplete.CanAdopt(acceptMissing: true)) candidate = result;
                UiText.Set(status, "Text", () => L.F("有稿 {0} 段，无文字 {1} 段，失败 {2} 段。可仅重试失败部分。",
                    incomplete.WithTranscriptCount, incomplete.EmptyCount, incomplete.FailedCount));
                return;
            }
            if (!result.Lines.Any(l => !string.IsNullOrWhiteSpace(l.Src)))
            {
                if (operationWork is { EmptyCount: > 0 } empty)
                    UiText.Set(status, "Text", () => L.F("识别已完成，但 {0} 段均无文字。", empty.EmptyCount));
                else Status("文件中未识别到语音");
                return;
            }
            candidate = result;
            candidateText.Text = Format(result);
            if (operationWork is { EmptyCount: > 0 } finished)
                UiText.Set(status, "Text", () => L.F("有稿 {0} 段，无文字 {1} 段。请核对新稿；采用前不会改变当前逐字稿。",
                    finished.WithTranscriptCount, finished.EmptyCount));
            else Status("请核对新稿。采用前不会改变当前逐字稿。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!closed) Status(failedOnly && operationWork?.CanRetry == true
                ? "已取消重试，原稿未更改。可以继续重试剩余部分。" : "已取消转录，原稿未更改。");
        }
        catch (SonioxFileException e)
        {
            Log.Debug($"soniox async: recording transcription failed ({e.Failure}, status={e.Status})");
            if (!closed) UiText.Set(status, "Text", () => SonioxFileUi.Failure(e));
        }
        catch (Exception e)
        {
            Log.Debug($"retranscribe: {e.GetType().Name}");
            if (closed) return;
            if (!AudioArchive.Matches(archive, AudioArchive.Identify(folder))) InvalidateAudio();
            else
            {
                Status(e is InvalidOperationException ? e.Message : "无法识别这份录音，原稿未更改。");
                if (use.Cloud != null) retry.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (operationWork != null)
            {
                if (!closed && !stale && !audioInvalid && (failedOnly || !token.IsCancellationRequested))
                {
                    archiveWork = operationWork;
                    archiveRoute = use;
                }
                else operationWork.Dispose();
            }
            operation.Dispose();
            running = null;
            if (!closed)
            {
                if (previewUpdate.IsEnabled) ShowArchivePreview();
                progress.Visibility = Visibility.Collapsed;
                Refresh();
            }
        }
    }

    internal Store.TranscriptChange? Change(bool restoreOld, Func<bool>? confirm = null)
    {
        if (closed || running != null || stale || (!restoreOld && (candidate == null || audioInvalid))) return null;
        if (SyncBlocked()) return Store.TranscriptChange.SyncEnabled;
        var missing = restoreOld ? 0 : archiveWork?.FailedCount ?? 0;
        var label = restoreOld ? "恢复旧稿" : missing > 0 ? "采用有缺失的新稿" : "采用新稿";
        var message = restoreOld ? L.T("恢复上一次保留的逐字稿及对应发言人信息？当前逐字稿将被替换。")
            : missing > 0 ? L.F("有 {0} 段识别失败，不会写入新稿。确定接受缺失并替换逐字稿吗？旧稿会保留，纪要不会自动重整。", missing)
            : L.T("用新稿替换这场会议的逐字稿？旧稿会保留，纪要不会自动重整。");
        if (!(confirm?.Invoke() ?? Dialog.Confirm(this, L.T(label), message, L.T(label)))) return null;
        if (!restoreOld && archiveWork?.CanAdopt(acceptMissing: missing > 0) == false) return null;
        var result = model.Sync.ChangeLocalTranscript(original, restoreOld ? null : candidate, archive);
        switch (result)
        {
            case Store.TranscriptChange.Success: Close(); break;
            case Store.TranscriptChange.Conflict:
                InvalidateTranscript();
                break;
            case Store.TranscriptChange.NoRecording: InvalidateAudio(); break;
            case Store.TranscriptChange.SyncEnabled: Refresh(); break;
            default: Status("未能保存逐字稿，当前稿件未更改。请重试。"); break;
        }
        Refresh();
        return result;
    }

    private void ShowArchivePreview()
    {
        previewUpdate.Stop();
        var offset = candidateText.VerticalOffset;
        candidateText.Text = string.Join("\n\n", archivePreview.Values.Where(item => item.Lines.Count > 0 || item.Failed || item.Retrying).SelectMany(item =>
            item.Failed
                ? [L.F("{0}–{1} 识别失败", TranscriptExport.Clock(item.Start), TranscriptExport.Clock(item.End))]
                : item.Retrying
                    ? [L.F("{0}–{1} 待重试", TranscriptExport.Clock(item.Start), TranscriptExport.Clock(item.End))]
                    : item.Lines.Select(line => $"{TranscriptExport.Clock(line.T)}  {line.Src}")));
        candidateText.ScrollToVerticalOffset(offset);
    }

    internal void Cancel() => running?.Cancel();

    private void InvalidateTranscript()
    {
        stale = true;
        Status("这场会议的逐字稿已变化，请重新打开后再试。");
        Refresh();
    }

    private void InvalidateAudio()
    {
        candidate = null;
        previewUpdate.Stop();
        archiveWork?.Dispose();
        archiveWork = null;
        archiveRoute = null;
        archivePreview.Clear();
        candidateText.Clear();
        audioInvalid = true;
        retry.Visibility = Visibility.Collapsed;
        Status("本机录音已更换或移除，请重新打开后再试。");
        Refresh();
    }
}
