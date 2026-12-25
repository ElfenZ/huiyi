using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using HuiYi.Localization;
using HuiYi.Speech;
using Microsoft.Win32;

namespace HuiYi.App;

/// 导入音视频: pick one source (a file, dropped or chosen, or a parsed video link), a group and the
/// transcription model, then 开始转录. Nothing is transcribed before that button: a drop only fills
/// the source row, which can be replaced or removed.
public sealed class MediaImportWindow : Window
{
    private readonly AppModel model;
    internal AsrChoicePicker ModelPicker { get; } = new();
    internal ComboBox GroupPicker { get; } = new();
    internal TextBox LinkBox => link;
    internal CheckBox TodoSwitch => includeInTodos;
    internal CheckBox KeepAudioSwitch => keepAudio;
    internal Button StartButton => start;
    internal Button ReplaceButton => replace;
    internal Button RemoveButton => forget;
    internal Button ParseButton => parse;
    internal Visibility SourcePickerVisibility => pick.Visibility;
    internal Visibility SourceRowVisibility => sourceRow.Visibility;

    private readonly TextBox link = new();
    private readonly CheckBox includeInTodos = new();
    private readonly CheckBox keepAudio = new();
    private readonly TextBlock groupHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Foreground = Theme.Grey, Margin = new(0, 4, 0, 0) };
    private readonly TextBlock routeHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = DesktopType.Detail, Foreground = Theme.Grey, Margin = new(0, 4, 0, 0) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Theme.Grey, FontSize = DesktopType.Detail, Margin = new(0, 12, 0, 0), Visibility = Visibility.Collapsed };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 1, Height = 5, Margin = new(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button file = new() { FontSize = DesktopType.Label, Padding = new(16, 6, 16, 6), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Button parse = new() { FontSize = DesktopType.Label, Padding = new(14, 6, 14, 6), Margin = new(8, 0, 0, 0) };
    private readonly Button start = new() { FontSize = DesktopType.Label, Padding = new(24, 8, 24, 8), IsEnabled = false, IsDefault = true };
    private readonly Button cancel = new() { FontSize = DesktopType.Label, Padding = new(18, 6, 18, 6), Margin = new(0, 0, 10, 0) };
    private readonly Border drop = new();
    /// The two ways to pick a source; folded away once one is chosen.
    private readonly StackPanel pick = new();
    private readonly Border sourceRow = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock sourceName = new()
    {
        VerticalAlignment = VerticalAlignment.Center, FontSize = DesktopType.Label, TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock sourceIcon = new()
    {
        FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = DesktopType.Label,
        Foreground = Theme.Primary, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0),
    };
    private readonly Button replace = new() { FontSize = DesktopType.Detail, Padding = new(10, 3, 10, 3) };
    private readonly Button forget = new() { FontSize = DesktopType.Detail, Padding = new(8, 3, 8, 3), Margin = new(6, 0, 0, 0) };
    private readonly System.Windows.Shapes.Rectangle outline = new()
    {
        Stroke = Theme.Line, StrokeThickness = 1.5, StrokeDashArray = [4, 3], RadiusX = 12, RadiusY = 12, IsHitTestVisible = false,
    };
    private CancellationTokenSource? cancellation;
    private bool saving;
    private string? chosen;
    private bool chosenRemote;
    public string? ImportedId { get; private set; }

    /// The source chosen so far (a path or a link), or null: what 开始转录 will transcribe.
    internal string? ChosenSource => chosen;

    /// Developer snapshot: replaces what 开始转录 runs, so the button can be pressed without decoding.
    internal Func<string, bool, Task>? StartAction { get; set; }

    /// Media the recognizer can read (Media Foundation): the picker's filter and what a drop accepts.
    private static readonly string[] Kinds = [".wav", ".mp3", ".m4a", ".mp4", ".wma", ".aac", ".flac", ".wmv", ".avi", ".mov", ".mkv", ".webm"];

    public MediaImportWindow(AppModel model)
    {
        this.model = model;
        Width = 560; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)FindResource("Ground");
        Foreground = Theme.Ink;
        // The title bar already says 导入音视频; a second heading just repeats it.
        UiText.Set(this, "Title", () => L.T("导入音视频"));
        var panel = new StackPanel { Margin = new(24, 20, 24, 18) };

        // Where the audio comes from. Until a source is chosen both ways show (a drop card and a link
        // field); once chosen they fold away into one compact row, which 更换 or 移除 brings back.
        panel.Children.Add(UiText.Bind(new TextBlock { Style = (Style)FindResource("DesktopSectionLabel"), Margin = new(0, 0, 0, 8) },
            ("Text", () => L.T("来源"))));
        pick = new StackPanel();
        pick.Children.Add(BuildDropTarget());
        pick.Children.Add(BuildLinkRow());
        panel.Children.Add(pick);
        panel.Children.Add(BuildSourceRow());

        // Group beside model: both decide the transcript, both are fixed when 开始转录 is pressed.
        panel.Children.Add(BuildChoices());

        foreach (var box in new[] { includeInTodos, keepAudio })
        {
            box.Style = (Style)FindResource("SwitchRow");
            box.Margin = new(0, 10, 0, 0);
            panel.Children.Add(box);
        }
        UiText.Set(includeInTodos, "Content", () => L.T("加入待办中心"));
        SetName(includeInTodos, "加入待办中心");
        UiText.Set(keepAudio, "Content", () => L.T("保留本地音频副本，供逐字稿回听"));
        SetName(keepAudio, "保留本地音频副本，供逐字稿回听");
        // Each import remembers its own two choices; the live meeting's switch stays independent.
        includeInTodos.IsChecked = model.Settings.ImportIncludeInTodoCenter;
        keepAudio.IsChecked = model.Settings.ImportKeepAudio;

        panel.Children.Add(status);
        panel.Children.Add(progress);
        panel.Children.Add(BuildButtons());

        var viewport = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Content = viewport;
        ReadingScale.ApplyTo(this, viewport, panel, minWidth: 500);
        Width = Math.Max(Width, MinWidth);
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;

        RefreshGroups();
        ModelPicker.Refresh(model, model.ImportAsrChoice, AsrScene.Transcribe,
            explicitChoice: model.Settings.AsrTranscribeChoice != null, includeLegacy: true);
        ModelPicker.Picked += _ => PreviewRoute();
        PreviewRoute();
        RefreshGroupHint();
        UpdateSource();
        // The glossary or the template may change in a window opened from here.
        Activated += (_, _) => RefreshGroupHint();
    }

    private static void SetName(FrameworkElement element, string key) =>
        element.SetBinding(AutomationProperties.NameProperty,
            new System.Windows.Data.Binding(nameof(UiText.Value)) { Source = new UiText(() => L.T(key)) });

    /// The dashed card a file can be dropped on, with the picker as a secondary button under it.
    private FrameworkElement BuildDropTarget()
    {
        var inside = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        file.Style = (Style)FindResource("Btn");
        UiText.Set(file, "Content", () => L.T("选择本地文件"));
        inside.Children.Add(file);
        var hint = new TextBlock
        {
            FontSize = DesktopType.Detail, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Margin = new(0, 8, 0, 0),
        };
        UiText.Set(hint, "Text", () => L.T("也可以把文件拖到这里"));
        inside.Children.Add(hint);
        var formats = new TextBlock
        {
            FontSize = DesktopType.Detail, Foreground = Theme.Grey2, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Margin = new(0, 4, 0, 0),
        };
        UiText.Set(formats, "Text", () => L.T("支持 WAV、MP3、M4A、MP4、MOV、MKV 等音视频文件"));
        inside.Children.Add(formats);
        drop.Child = inside;
        drop.Background = Theme.Surface;
        drop.CornerRadius = new CornerRadius(12);
        drop.Padding = new Thickness(18, 16, 18, 16);
        drop.AllowDrop = true;
        drop.DragEnter += (_, e) => Hover(e, true);
        drop.DragOver += (_, e) => Hover(e, true);
        drop.DragLeave += (_, _) => Light(false);
        // A drop only chooses the file: the meeting is made when 开始转录 is pressed.
        drop.Drop += (_, e) =>
        {
            Light(false);
            if (Dropped(e) is { } path) ChooseFile(path);
        };
        var target = new Grid();
        target.Children.Add(drop);
        target.Children.Add(outline);
        return target;
    }

    private FrameworkElement BuildLinkRow()
    {
        var stack = new StackPanel { Margin = new(0, 16, 0, 0) };
        var or = new Grid { Margin = new(0, 0, 0, 8) };
        or.ColumnDefinitions.Add(new ColumnDefinition());
        or.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        or.ColumnDefinitions.Add(new ColumnDefinition());
        var text = new TextBlock { FontSize = DesktopType.Detail, Foreground = Theme.Grey, Margin = new(10, 0, 10, 0) };
        UiText.Set(text, "Text", () => L.T("或粘贴视频链接"));
        Grid.SetColumn(text, 1);
        foreach (var col in new[] { 0, 2 })
        {
            var line = new Border { Height = 1, Background = Theme.Line, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(line, col);
            or.Children.Add(line);
        }
        or.Children.Add(text);
        stack.Children.Add(or);
        var row = new DockPanel();
        parse.Style = (Style)FindResource("Btn");
        UiText.Set(parse, "Content", () => L.T("解析"));
        parse.IsEnabled = false;
        DockPanel.SetDock(parse, Dock.Right);
        row.Children.Add(parse);
        link.Style = (Style)FindResource("Field");
        UiText.Set(link, "Tag", () => L.T("B 站、YouTube 等视频页面的链接"));
        link.TextChanged += (_, _) => parse.IsEnabled = Busy == false && ImportedId == null && link.Text.Trim().Length > 0;
        link.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true; // Enter here parses the link; it must not also press 开始转录.
            if (parse.IsEnabled) ParseLink();
        };
        row.Children.Add(link);
        stack.Children.Add(row);
        return stack;
    }

    /// What will be transcribed: the chosen file's name or the parsed link, with 更换 and 移除.
    private FrameworkElement BuildSourceRow()
    {
        sourceRow.Margin = new Thickness(0);
        sourceRow.Background = Theme.Surface;
        sourceRow.BorderBrush = Theme.Line;
        sourceRow.BorderThickness = new Thickness(1);
        sourceRow.CornerRadius = new CornerRadius(8);
        sourceRow.Padding = new Thickness(12, 8, 10, 8);
        var row = new DockPanel();
        replace.Style = (Style)FindResource("Btn");
        UiText.Set(replace, "Content", () => L.T("更换"));
        DockPanel.SetDock(replace, Dock.Right);
        replace.Click += (_, _) => ReplaceSource();
        row.Children.Add(replace);
        forget.Style = (Style)FindResource("GhostBtn");
        UiText.Set(forget, "Content", () => L.T("移除"));
        DockPanel.SetDock(forget, Dock.Right);
        forget.Click += (_, _) => ClearSource();
        row.Children.Add(forget);
        sourceIcon.Text = "\uE8A5";
        DockPanel.SetDock(sourceIcon, Dock.Left);
        row.Children.Add(sourceIcon);
        row.Children.Add(sourceName);
        sourceRow.Child = row;
        return sourceRow;
    }

    private FrameworkElement BuildChoices()
    {
        var grid = new Grid { Margin = new(0, 18, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var groups = new StackPanel();
        groups.Children.Add(FieldLabel("分组"));
        GroupPicker.Style = (Style)FindResource("DesktopPhraseComboBox");
        GroupPicker.SelectedValuePath = nameof(ComboBoxItem.Tag);
        GroupPicker.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        GroupPicker.MinWidth = 0;
        GroupPicker.Margin = new(0, 0, 0, 0);
        GroupPicker.SetBinding(AutomationProperties.NameProperty,
            new System.Windows.Data.Binding(nameof(UiText.Value)) { Source = new UiText(() => L.T("分组")) });
        GroupPicker.SelectionChanged += (_, _) => { RefreshGroupHint(); UpdateSource(); };
        groups.Children.Add(GroupPicker);
        groups.Children.Add(groupHint);
        var models = new StackPanel();
        // The picker's own Label would render in another face and weight than the 分组 label beside it.
        ModelPicker.SetAccessibleName("转录模型");
        models.Children.Add(FieldLabel("转录模型"));
        models.Children.Add(ModelPicker);
        models.Children.Add(routeHint);
        Grid.SetColumn(models, 2);
        grid.Children.Add(groups);
        grid.Children.Add(models);
        return grid;
    }

    private FrameworkElement BuildButtons()
    {
        var row = new Grid { Margin = new(0, 20, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cancel.Style = (Style)FindResource("Btn");
        UiText.Set(cancel, "Content", () => L.T("取消"));
        cancel.Click += (_, _) =>
        {
            // While the meeting is being written nothing can be undone, so the button only closes.
            if (cancellation == null) Close();
            else if (!saving) cancellation.Cancel();
        };
        Grid.SetColumn(cancel, 1);
        row.Children.Add(cancel);
        start.Style = (Style)FindResource("PrimaryBtn");
        UiText.Set(start, "Content", () => L.T("开始转录"));
        start.Click += async (_, _) =>
        {
            if (chosen is not { } source || Busy || ImportedId != null) return;
            if (StartAction is { } action) await action(source, chosenRemote);
            else await Run(source, chosenRemote);
        };
        Grid.SetColumn(start, 2);
        row.Children.Add(start);
        file.Click += (_, _) => { if (!Busy) PickFile(); };
        parse.Click += (_, _) => ParseLink();
        Closing += (_, e) =>
        {
            if (cancellation == null) return;
            e.Cancel = true;
            if (!saving) cancellation.Cancel();
        };
        return row;
    }

    private bool Busy => cancellation != null || saving;

    /// A column label above a picker, the same for both columns.
    private static TextBlock FieldLabel(string key) => UiText.Bind(
        new TextBlock { FontSize = DesktopType.Label, Margin = new(0, 0, 0, 4) }, ("Text", () => L.T(key)));

    private string? GroupId => GroupPicker.SelectedItem is ComboBoxItem { Tag: string id } && id.Length > 0 ? id : null;

    private void RefreshGroups(bool requireSelection = false)
    {
        var current = GroupPicker.SelectedValue as string;
        GroupPicker.Items.Clear();
        var template = (DataTemplate)FindResource("DesktopPhraseComboText");
        var none = UiText.Bind(new ComboBoxItem { Content = L.T("未分组"), Tag = "", ContentTemplate = template }, ("Content", () => L.T("未分组")));
        GroupPicker.Items.Add(none);
        foreach (var group in SessionGroupOrder.ByName(model.Store.Groups.Where(g => !g.Archived)))
            GroupPicker.Items.Add(new ComboBoxItem { Content = group.Name, Tag = group.Id, ContentTemplate = template, ToolTip = group.Name });
        GroupPicker.SelectedItem = requireSelection ? null
            : GroupPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, current)) ?? none;
    }

    private void RejectGroup(bool archived)
    {
        RefreshGroups(requireSelection: true);
        ShowStatus(() => L.T(archived ? "分组已归档，请重新选择分组后再次开始转录。"
            : "分组已不存在，请重新选择分组后再次开始转录。"));
    }

    /// The words this import will use: the effective terms of the group and the template, or off.
    private void RefreshGroupHint()
    {
        var group = GroupId;
        var template = model.TemplateFor(null).Id;
        UiText.Set(groupHint, "Text", () => DescribeGlossary(group, template));
    }

    internal string GroupHintText => groupHint.Text;

    private string DescribeGlossary(string? group, string template)
    {
        if (!model.Settings.GlossaryOn) return L.T("词库已关闭，转录不使用词条。");
        var merged = model.Glossary.ActiveTerms(template, group).Count;
        if (merged == 0) return L.T("暂无可用词条");
        if (group == null) return L.F("全局词库 · {0} 条", merged);
        return model.Glossary.TermsIn(group).Any(t => t.Enabled)
            ? L.F("项目 + 全局 · {0} 条，同名词以项目为准", merged)
            : L.F("仅全局词库 · {0} 条，这个分组暂无词条", merged);
    }

    private void Light(bool on)
    {
        drop.Background = on ? Theme.PrimarySoft : Theme.Surface;
        outline.Stroke = on ? Theme.Primary : Theme.Line;
    }

    private void Hover(DragEventArgs e, bool on)
    {
        var ok = !Busy && Dropped(e) != null;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        Light(ok && on);
    }

    /// The one media file being dropped, or null.
    private static string? Dropped(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && File.Exists(files[0])
        && Kinds.Contains(Path.GetExtension(files[0]).ToLowerInvariant()) ? files[0] : null;

    internal void ChooseFile(string path)
    {
        chosen = path;
        chosenRemote = false;
        sourceIcon.Text = "\uE8A5";
        HideStatus();
        UpdateSource();
    }

    /// Parses the pasted link into the source row. A link that is not http(s) leaves the old source.
    internal bool ParseLink()
    {
        var text = link.Text.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            ShowStatus(() => L.T("请输入有效的视频链接"));
            return false;
        }
        chosen = text;
        chosenRemote = true;
        sourceIcon.Text = "\uE71B";
        // The row is the one place the source lives; the field clears so it is not shown twice.
        link.Clear();
        HideStatus();
        UpdateSource();
        return true;
    }

    /// Return to both source choices; a link goes back into the field for editing.
    private void ReplaceSource()
    {
        var previousLink = chosenRemote ? chosen : null;
        ClearSource();
        if (previousLink != null && !Busy && ImportedId == null)
        {
            link.Text = previousLink;
            link.Focus();
            link.SelectAll();
        }
    }

    private void ClearSource()
    {
        if (Busy || ImportedId != null) return;
        chosen = null;
        chosenRemote = false;
        if (link.Text.Trim().Length > 0) link.Clear();
        HideStatus();
        UpdateSource();
    }

    /// One compact row once a source is chosen; until then, the drop card and the link field.
    private void UpdateSource()
    {
        sourceName.Text = chosen == null ? "" : chosenRemote ? chosen : Path.GetFileName(chosen);
        sourceName.ToolTip = chosen;
        var hasSource = chosen != null;
        sourceRow.Visibility = hasSource ? Visibility.Visible : Visibility.Collapsed;
        pick.Visibility = hasSource ? Visibility.Collapsed : Visibility.Visible;
        start.IsEnabled = hasSource && ModelPicker.Choice != null && GroupPicker.SelectedIndex >= 0 && !Busy && ImportedId == null;
    }

    private void ShowStatus(Func<string> text)
    {
        UiText.Set(status, "Text", text);
        status.Visibility = Visibility.Visible;
    }

    private void HideStatus()
    {
        status.Visibility = Visibility.Collapsed;
    }

    /// Asks for a media file and chooses it. False when the dialog was cancelled.
    private bool PickFile()
    {
        var picker = new OpenFileDialog
        {
            Filter = L.T("音视频文件") + "|" + string.Join(";", Kinds.Select(k => "*" + k)) + "|" + L.T("所有文件") + "|*.*"
        };
        if (picker.ShowDialog(this) != true) return false;
        ChooseFile(picker.FileName);
        return true;
    }

    private static string RouteDescription(AppModel.CloudAsrRoute? cloud) => cloud switch
    {
        { Backend: AsrBackends.Soniox } => SonioxFileUi.Route(),
        not null => L.F("云识别：{0}。音频将发送到此服务。", cloud.Destination),
        _ => L.T("在本机识别，不上传音频。"),
    };

    private void PreviewRoute()
    {
        var choice = ModelPicker.Choice;
        var route = choice == AppModel.LegacyImportAsrChoice
            ? AppModel.DescribeLegacyImportAsr(model.Settings.RemoteAsr)
            : AppSettings.AsrChoiceRemoteBackend(choice) is { } backend
                ? AppModel.DescribeCloudAsrRoute(model.Settings, backend, AppSettings.AsrChoiceOpenAiPreset(choice)) : null;
        UiText.Set(routeHint, "Text", () => choice == null
            ? model.RetiredAsrHintMessage(model.ImportAsrChoice, AsrScene.Transcribe) ?? L.T(AsrChoicePicker.ModelLibraryHint)
            : RouteDescription(route));
        UpdateSource();
    }

    private const string FfmpegTitle = "下载 FFmpeg？";
    private const string FfmpegApprove = "下载并继续";
    private static string FfmpegMessage(long bytes) => L.F("Windows 无法解码此文件。需下载约 {0} MB 的 ffmpeg 组件来提取音轨。", (long)Math.Ceiling(bytes / 1_000_000.0));

    internal static Window PreviewFfmpegConsent(long bytes) => Dialog.ForSnapshot(L.T(FfmpegTitle), FfmpegMessage(bytes), L.T(FfmpegApprove), false);

    /// Runs one import with the group, model and switches as they are now. `confirmation` answers the
    /// cloud upload question; `recognize` replaces the decoder for snapshots; `audioCopyFailed` is
    /// told when the optional local audio copy cannot be opened, written or closed.
    internal async Task Run(string input, bool remote, Func<string, bool>? confirmation = null,
        Func<AppModel.MediaRecognitionRoute, string, IProgress<double>, CancellationToken, string?, Task<Session>>? recognize = null,
        Action? audioCopyFailed = null)
    {
        if (cancellation != null || ImportedId != null) return;
        chosen = input;
        chosenRemote = remote;
        UpdateSource();
        if (GroupPicker.SelectedIndex < 0) return; // After a stale choice, even 未分组 must be explicit.
        var group = GroupId;
        if (group != null && !model.Store.HasActiveGroup(group))
        {
            RejectGroup(archived: model.Store.HasGroup(group));
            return;
        }
        if (ModelPicker.Choice is not { } choice || !model.IsAsrChoiceReady(choice, AsrScene.Transcribe))
        {
            ModelPicker.Refresh(model, model.ImportAsrChoice, AsrScene.Transcribe,
                explicitChoice: model.Settings.AsrTranscribeChoice != null, includeLegacy: true);
            PreviewRoute();
            ShowStatus(() => L.T("请选择一个已就绪的识别模型。"));
            return;
        }
        // Fixed for this import: the model's route and terms, the group, the template and the two choices.
        var route = model.CaptureMediaRecognitionRoute(choice, project: group);
        var templateId = model.TemplateFor(null).Id;
        var choices = new AppSettings.ImportChoices(includeInTodos.IsChecked == true, keepAudio.IsChecked == true);
        UiText.Set(routeHint, "Text", () => RouteDescription(route.Cloud));
        if (route.Cloud is { } cloud)
        {
            var message = route.IsSonioxFile ? SonioxFileUi.Confirm()
                : L.F("录音和此服务支持的热词将发送到 {0}。识别模型：{1}。", cloud.Destination, cloud.ModelLabel);
            if (!(confirmation?.Invoke(message) ?? Dialog.Confirm(this, L.T("发送音频进行云识别？"), message, L.T("发送并识别")))) return;
        }

        SessionStore.MediaImportTarget target;
        try { target = model.Store.BeginMediaImport(group); }
        catch (ImportGroupMissingException) { RejectGroup(archived: false); return; }
        catch (GroupArchivedException) { RejectGroup(archived: true); return; }

        cancellation = new();
        var token = cancellation.Token;
        var keep = choices.KeepAudio;
        file.IsEnabled = link.IsEnabled = parse.IsEnabled = keepAudio.IsEnabled = includeInTodos.IsEnabled
            = ModelPicker.IsEnabled = GroupPicker.IsEnabled = replace.IsEnabled = forget.IsEnabled = start.IsEnabled = false;
        status.Visibility = Visibility.Collapsed;
        drop.AllowDrop = false;
        Light(false);
        UiText.Set(cancel, "Content", () => L.T("取消"));
        progress.IsIndeterminate = true;
        progress.Visibility = Visibility.Visible;
        progress.Value = 0;
        var audioFailed = false;
        var copyFailed = false;
        // A temporary WAV the archive is made from. If the folder cannot take one, transcribing still
        // goes ahead; the meeting just says lines cannot be replayed.
        var audioWork = keep ? TempWavPath() : null;
        var sonioxArchive = route.IsSonioxFile && recognize == null && audioWork != null ? Path.ChangeExtension(audioWork, ".archive") : null;
        var tempWav = sonioxArchive == null ? audioWork : null;
        if (keep && audioWork == null) audioFailed = true;
        string? directory = null;
        try
        {
            using var weights = model.ReserveImportWeights(route);
            var path = input;
            string? title = null;
            if (remote)
            {
                UiText.Set(status, "Text", () => L.T("正在下载音轨，首次使用会下载 yt-dlp…"));
                status.Visibility = Visibility.Visible;
                directory = Path.Combine(Path.GetTempPath(), "HuiYi-import-" + Guid.NewGuid().ToString("N"));
                var downloaded = await VideoDownload.Download(input, directory, token);
                path = downloaded.Path;
                title = downloaded.Title;
            }
            ShowStatus(() => route.IsSonioxFile ? SonioxFileUi.Stage(new(SonioxFileStage.Preparing)) : L.T("正在识别音轨…"));
            progress.IsIndeterminate = route.IsSonioxFile;
            var reporter = new Progress<double>(value => progress.Value = value);
            var stages = new Progress<MediaExtractionStage>(stage =>
            {
                if (cancellation?.Token != token || saving) return;
                progress.IsIndeterminate = route.IsSonioxFile || stage == MediaExtractionStage.Extracting;
                UiText.Set(status, "Text", () => L.T(stage switch
                {
                    MediaExtractionStage.Downloading => "正在下载 ffmpeg…",
                    MediaExtractionStage.Extracting => "正在提取音轨…",
                    _ => route.IsSonioxFile ? "正在准备整份音轨…" : "正在识别音轨…",
                }));
            });
            var extractor = new WindowsMediaAudioExtractor((bytes, ct) => Dispatcher.InvokeAsync(() =>
                Dialog.Confirm(this, L.T(FfmpegTitle), FfmpegMessage(bytes), L.T(FfmpegApprove)),
                System.Windows.Threading.DispatcherPriority.Normal, ct).Task, stages, padForVad: !route.IsSonioxFile);
            var fileStages = new Progress<SonioxFileProgress>(stage =>
            {
                if (cancellation?.Token != token || saving) return;
                progress.IsIndeterminate = true;
                ShowStatus(() => SonioxFileUi.Stage(stage));
            });
            var session = await (recognize == null ? model.TranscribeMedia(route, path, reporter, token, tempWav, extractor: extractor,
                    audioCopyFailed: () => copyFailed = true, fileProgress: fileStages, sonioxArchiveFolder: sonioxArchive)
                : recognize(route, path, reporter, token, tempWav));
            // The copy is optional: a fault there leaves no file and the meeting is still made.
            if (copyFailed)
            {
                audioFailed = true;
                audioCopyFailed?.Invoke();
            }
            if (title != null) session.Title = title;
            session.TemplateId = templateId;
            session.IncludeInTodoCenter = choices.IncludeInTodoCenter;
            token.ThrowIfCancellationRequested();
            // Publishing the meeting is the last cancellation boundary; commit and archiving cannot be interrupted.
            saving = true;
            cancel.IsEnabled = false;
            UiText.Set(cancel, "Content", () => L.T("关闭"));
            UiText.Set(status, "Text", () => L.T("正在保存会议记录…"));
            progress.IsIndeterminate = true;
            var (id, archived) = await Task.Run(() => target.Save(session));
            ImportedId = id;
            if (audioWork != null && !copyFailed)
            {
                UiText.Set(status, "Text", () => L.T("正在保存本地音频…"));
                var audio = sonioxArchive == null ? tempWav : AudioArchive.FindAudioFile(sonioxArchive);
                audioFailed = audio == null || !File.Exists(audio) || !await SaveAudio(id, audio, preEncoded: sonioxArchive != null);
            }
            var remembered = model.Settings.TryRememberImportChoices(choices);
            if (!remembered)
            {
                // The saved file is what a restart will read: show those values, never the failed ones.
                includeInTodos.IsChecked = model.Settings.ImportIncludeInTodoCenter;
                keepAudio.IsChecked = model.Settings.ImportKeepAudio;
            }
            if (archived || audioFailed || !remembered)
                ShowStatus(() =>
                {
                    var warning = audioFailed ? L.T(remembered ? "会议已保存。本地音频未能保存，不能点句回听。"
                        : "会议已保存。本地音频未能保存，不能点句回听；下次导入的两项选择也未能保存。")
                        : !remembered ? L.T("会议已保存，下次导入的两项选择未能保存。") : "";
                    if (!archived) return warning;
                    var notice = L.T("转录期间分组已归档，本条会议已保存到原分组的「已归档」。");
                    return warning.Length == 0 ? notice : notice + "\n" + warning;
                });
            else
                HideStatus();
        }
        catch (OperationCanceledException) { ShowStatus(() => L.T("已取消导入")); }
        catch (ImportGroupMissingException) { RejectGroup(archived: false); }
        catch (SonioxFileException error)
        {
            Log.Debug($"soniox async: import failed ({error.Failure}, status={error.Status})");
            ShowStatus(() => SonioxFileUi.Failure(error));
        }
        catch (ModelsNotReadyException) { ShowStatus(() => L.T("导入失败") + " · " + L.T("请先完成识别模型下载")); }
        catch (MediaImportException known)
        {
            Log.Debug($"import: failed {known.Failure}");
            ShowStatus(() => L.T("导入失败") + " · " + known.Localized);
        }
        catch (Exception error)
        {
            Log.Debug($"import: failed {error.GetType().Name}");
            // Decoder failures may include a private file path. Keep that out of the debug log.
            ShowStatus(() => L.T("导入失败") + " · " + error.Message);
        }
        finally
        {
            cancellation.Dispose(); cancellation = null;
            saving = false;
            // The temporary WAV only feeds the archive; it is never the meeting's own copy.
            if (tempWav != null) { try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            if (sonioxArchive != null) { try { Directory.Delete(sonioxArchive, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            if (directory != null) { try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            var retry = ImportedId == null;
            file.IsEnabled = link.IsEnabled = keepAudio.IsEnabled = includeInTodos.IsEnabled
                = ModelPicker.IsEnabled = GroupPicker.IsEnabled = replace.IsEnabled = forget.IsEnabled = retry;
            parse.IsEnabled = retry && link.Text.Trim().Length > 0;
            drop.AllowDrop = retry;
            Light(false);
            progress.IsIndeterminate = false;
            progress.Visibility = Visibility.Collapsed;
            cancel.IsEnabled = true;
            UiText.Set(cancel, "Content", () => L.T(retry ? "取消" : "关闭"));
            UpdateSource();
            // Only a clean save closes: a warning stays on screen until the user closes the window.
            if (ImportedId != null && status.Visibility != Visibility.Visible) Close();
        }
    }

    /// The audio tap opens the temporary file itself, and reports failures on that actual handle.
    private static string? TempWavPath()
    {
        try { return Path.Combine(Path.GetTempPath(), $"HuiYi-import-audio-{Guid.NewGuid():N}.wav"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Debug($"import: temporary audio unavailable ({e.GetType().Name})");
            return null;
        }
    }

    private async Task<bool> SaveAudio(string id, string source, bool preEncoded)
    {
        try
        {
            Func<string, string?[], string?> create = WindowsAudioArchive.CompressToLocalArchive;
            if (preEncoded)
                create = (staging, _) =>
                {
                    var staged = Path.Combine(staging, Path.GetFileName(source));
                    File.Move(source, staged);
                    return staged;
                };
            var archived = await Task.Run(() => model.Store.WriteRecordingArchive(id, [source], create));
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
