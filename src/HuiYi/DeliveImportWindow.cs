using System.IO;
using System.Windows;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;
using Microsoft.Win32;

namespace HuiYi.App;

internal sealed class DeliveImportWindow : Window
{
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Grey, Margin = new(0, 12, 0, 0) };
    private readonly ProgressBar progress = new() { Height = 5, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private CancellationTokenSource? cancellation;

    public DeliveImportWindow(AppModel model)
    {
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)FindResource("Ground");
        Foreground = Theme.Ink;
        UiText.Set(this, nameof(Title), () => L.T("导入 Delive 记录…"));
        var panel = new StackPanel { Margin = new(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        MaxHeight = SystemParameters.WorkArea.Height * .9;
        var heading = new TextBlock { FontSize = DesktopType.Heading, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 12) };
        UiText.Set(heading, nameof(TextBlock.Text), () => L.T("导入 Delive 记录…"));
        panel.Children.Add(heading);
        var json = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
        var folder = new OpenFolderDialog();
        var start = new Button { Style = (Style)FindResource("PrimaryBtn"), Padding = new(14, 7, 14, 7), IsEnabled = false };
        var importAsr = new Button { Style = (Style)FindResource("Btn"), Padding = new(14, 7, 14, 7), Margin = new(0, 0, 8, 0), IsEnabled = false };
        var close = new Button { Style = (Style)FindResource("Btn"), Padding = new(14, 7, 14, 7), Margin = new(0, 0, 8, 0), IsCancel = true };
        Button Picker(string key, Func<string?> pick)
        {
            var row = new DockPanel { Margin = new(0, 6, 0, 0) };
            var button = new Button { Style = (Style)FindResource("Btn"), Padding = new(10, 6, 10, 6) };
            UiText.Set(button, nameof(ContentControl.Content), () => L.T(key));
            var name = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(10, 0, 0, 0) };
            row.Children.Add(button);
            row.Children.Add(name);
            panel.Children.Add(row);
            button.Click += (_, _) =>
            {
                if (pick() is not { } value) return;
                name.Text = value;
                name.ToolTip = value;
                importAsr.IsEnabled = json.FileName.Length > 0;
                start.IsEnabled = json.FileName.Length > 0 && folder.FolderName.Length > 0;
            };
            return button;
        }
        var pickJson = Picker("选择会话 JSON", () => json.ShowDialog(this) == true ? json.FileName : null);
        var pickFolder = Picker("选择录音目录", () => folder.ShowDialog(this) == true ? folder.FolderName : null);
        panel.Children.Add(status);
        panel.Children.Add(progress);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 18, 0, 0) };
        buttons.Children.Add(close);
        buttons.Children.Add(importAsr);
        buttons.Children.Add(start);
        panel.Children.Add(buttons);
        UiText.Set(start, nameof(ContentControl.Content), () => L.T("开始导入"));
        UiText.Set(close, nameof(ContentControl.Content), () => L.T("关闭"));
        UiText.Set(importAsr, nameof(ContentControl.Content), () => L.T("只导入识别参数"));
        string Name(string id) => id switch
        {
            "cloudflare" => "Cloudflare Workers AI", "local_whisper_cpp" => "whisper.cpp",
            "assemblyai" => "AssemblyAI", "gladia" => "Gladia", "unknown" => L.T("未知服务商"),
            _ => AsrChoicePicker.ProviderName(AsrBackends.Remote.Contains(id) ? id : AsrBackends.OpenAi, id),
        };
        Func<string> ImportParameters(IReadOnlyList<DeliveImport.AsrParameter> entries)
        {
            var (result, pending, saved) = model.ImportDeliveAsr(entries);
            return () =>
            {
                if (entries.Count == 0) return L.T("备份中没有识别参数。");
                var lines = new List<string>();
                if (!saved) lines.Add(L.T("设置未保存，请重试"));
                else if (result.Changed) lines.Add(L.T("已导入识别参数，未更改实时识别或转录选择。"));
                else if (result.Providers.Count > 0 && result.Conflicts.Count == 0) lines.Add(L.T("识别参数无需更新。"));
                if (result.Conflicts.Count > 0) lines.Add(L.F("保留已有配置（参数冲突）：{0}", string.Join(", ", result.Conflicts.Select(Name))));
                if (pending.Length > 0) lines.Add(L.F("请到字幕页的模型库填写 API Key（自建服务可直接保存）：{0}", string.Join(", ", pending.Select(Name))));
                if (result.Unsupported.Count > 0) lines.Add(L.F("暂不支持：{0}", string.Join(", ", result.Unsupported.Select(Name))));
                return string.Join(Environment.NewLine, lines);
            };
        }
        async Task RunImport(bool parametersOnly)
        {
            if (!parametersOnly && model.Settings.Sync.Enabled)
            {
                UiText.Set(status, nameof(TextBlock.Text), () => L.T("先关闭会译的云同步，再导入 Delive 记录。"));
                return;
            }
            using var tokenSource = new CancellationTokenSource();
            cancellation = tokenSource;
            pickJson.IsEnabled = pickFolder.IsEnabled = start.IsEnabled = importAsr.IsEnabled = false;
            UiText.Set(close, nameof(ContentControl.Content), () => L.T("取消"));
            UiText.Set(status, nameof(TextBlock.Text), () => L.T("正在读取会话 JSON…"));
            progress.Visibility = Visibility.Visible;
            progress.IsIndeterminate = true;
            try
            {
                if (parametersOnly)
                {
                    var entries = await DeliveImport.ReadAsrParameters(json.FileName, tokenSource.Token);
                    tokenSource.Token.ThrowIfCancellationRequested();
                    UiText.Set(status, nameof(TextBlock.Text), ImportParameters(entries));
                    return;
                }
                var updates = new Progress<DeliveImportProgress>(data =>
                {
                    if (cancellation != tokenSource) return;
                    progress.IsIndeterminate = false;
                    progress.Maximum = Math.Max(data.Total, 1);
                    progress.Value = data.Done;
                    UiText.Set(status, nameof(TextBlock.Text), () => L.F("正在导入：{0}/{1}", data.Done, data.Total));
                });
                var result = await DeliveImport.Run(json.FileName, folder.FolderName, model.Store, WindowsAudioArchive.ImportToM4a, progress: updates, token: tokenSource.Token);
                tokenSource.Token.ThrowIfCancellationRequested();
                var asrSummary = result.AsrParameters.Count == 0 ? null : ImportParameters(result.AsrParameters);
                UiText.Set(status, nameof(TextBlock.Text), () =>
                {
                    var summary = L.F("新增 {0} 条，已有 {1} 条，录音转码 {2} 个，未完成 {3} 项。", result.Imported, result.Existing, result.Encoded, result.Issues.Count);
                    if (result.ProjectGroups > 0)
                        summary += Environment.NewLine + L.F("新建 {0} 个分组，归组 {1} 条记录。", result.CreatedGroups, result.GroupedRecords);
                    return asrSummary == null ? summary : summary + Environment.NewLine + asrSummary();
                });
            }
            catch (OperationCanceledException)
            {
                UiText.Set(status, nameof(TextBlock.Text), () => L.T(parametersOnly ? "已取消" : "已取消。再次导入会接着处理未完成的记录。"));
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
                UiText.Set(status, nameof(TextBlock.Text), () => L.T(parametersOnly ? "无法读取识别参数，请检查 Delive 备份 JSON。" : "导入未完成。请检查会话 JSON、录音目录和磁盘空间。"));
            }
            finally
            {
                cancellation = null;
                pickJson.IsEnabled = pickFolder.IsEnabled = true;
                importAsr.IsEnabled = json.FileName.Length > 0;
                start.IsEnabled = importAsr.IsEnabled && folder.FolderName.Length > 0;
                UiText.Set(close, nameof(ContentControl.Content), () => L.T("关闭"));
                progress.Visibility = Visibility.Collapsed;
            }
        }
        importAsr.Click += async (_, _) => await RunImport(parametersOnly: true);
        start.Click += async (_, _) => await RunImport(parametersOnly: false);
        close.Click += (_, _) => { if (cancellation != null) cancellation.Cancel(); else Close(); };
        Closing += (_, e) => { if (cancellation != null) { e.Cancel = true; cancellation.Cancel(); } };
    }
}
