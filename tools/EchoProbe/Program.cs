using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace EchoProbe;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--self-test"])
        {
            AttachConsole(uint.MaxValue);
            try { return SelfTest.Run(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
        if (args.Length != 0)
        {
            AttachConsole(uint.MaxValue);
            Console.Error.WriteLine("Usage: EchoProbe.exe [--self-test]");
            return 2;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new ProbeWindow());
        return 0;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint processId);
}

internal sealed class ProbeWindow : Form
{
    private static class DesktopType
    {
        public const float Body = 15;
        public const float Detail = 13;
        public const float Heading = 18;
        public const float Title = 22;
    }

    private readonly string speech = Path.Combine(AppContext.BaseDirectory, GuidePlayback.CalibrationFile);
    private readonly string previewSpeech = Path.Combine(AppContext.BaseDirectory, GuidePlayback.PreviewFile);
    private readonly ComboBox speakers = Picker("系统播放端点");
    private readonly ComboBox mics = Picker("实体麦克风端点");
    private readonly ComboBox source = Picker("远端材料");
    private readonly Button refresh = ActionButton("刷新设备");
    private readonly Button preview = ActionButton("播放中文试听");
    private readonly CheckBox speakerConfirmed = new() { Text = "我确认声音从所选外放扬声器传出，音量和平时开会相近", AutoSize = true };
    private readonly Label previewStatus = TextLabel("试听只播放，不录音、不保存。没从所选喇叭听到，就换播放端点重试。", DesktopType.Detail);
    private readonly Button start = ActionButton("开始采集");
    private readonly Button stop = ActionButton("提前停止");
    private readonly Button open = ActionButton("打开采样目录");
    private readonly CheckBox consent = new() { Text = "我同意录制这两路声音", AutoSize = true, Margin = new(0, 8, 0, 8) };
    private readonly Label deviceState = TextLabel("", DesktopType.Detail);
    private readonly Label phase = TextLabel("尚未采集", DesktopType.Heading);
    private readonly Label instructions = TextLabel("先选设备和材料，再确认开始。", DesktopType.Body);
    private readonly Label readAloud = TextLabel(Guide.ReadAloud, DesktopType.Detail);
    private readonly Label result = TextLabel("", DesktopType.Detail);
    private readonly ProgressBar progress = new() { Dock = DockStyle.Top, Height = 12, Maximum = Guide.Duration };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 125 };
    private CaptureStop? cancellation;
    private PlaybackWorker? previewWorker;
    private bool previewCompleted;
    private long currentOrigin;
    private bool closing;
    private string? lastFolder;

    public ProbeWindow()
    {
        Text = "会译 · 外放回声采样";
        Font = new("Microsoft YaHei UI", DesktopType.Detail, GraphicsUnit.Pixel);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        var availableHeight = Screen.PrimaryScreen?.WorkingArea.Height ?? 820;
        ClientSize = new(780, Math.Clamp(availableHeight - 60, 515, 760));
        MinimumSize = new(570, 560);
        BackColor = ColorTranslator.FromHtml("#F5F6FA");
        ForeColor = ColorTranslator.FromHtml("#1E2235");
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var rows = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new(24, 20, 24, 20) };
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroll.Controls.Add(rows);
        Controls.Add(scroll);
        Add(TextLabel("外放回声采样", DesktopType.Title));
        Add(TextLabel("同时保存系统播放和实体麦克风。最长 3 分 05 秒，可随时停止。", DesktopType.Body));
        Add(TextLabel("本工具不受会译的静音控制。请关掉通知和无关声音，只使用非敏感材料。文件保存在本机 %LOCALAPPDATA%\\HuiYiEchoProbe 的私有新目录，请勿同步该目录。", DesktopType.Detail));
        Add(TextLabel("播放端点 · 选实际外放的扬声器，不选耳机或显示器 HDMI", DesktopType.Detail));
        Add(speakers);
        Add(TextLabel("实体麦克风端点", DesktopType.Detail));
        Add(mics);
        Add(Buttons(refresh));
        Add(deviceState);
        Add(Buttons(preview));
        Add(speakerConfirmed);
        Add(previewStatus);
        Add(TextLabel("正式采集的远端材料", DesktopType.Detail));
        source.Items.AddRange(["内置普通话人声（离线播放）", "手动播放本机非敏感人声"]);
        source.SelectedIndex = 0;
        Add(source);
        Add(consent);
        Add(Buttons(start, stop, open));
        Add(phase);
        Add(progress);
        Add(instructions);
        Add(readAloud);
        Add(result);
        scroll.ClientSizeChanged += (_, _) => ResizeLabels();
        Shown += (_, _) => { ResizeLabels(); RefreshDevices(); if (preview.Enabled) preview.Focus(); else speakers.Focus(); };
        timer.Tick += (_, _) => ShowProgress();
        refresh.Click += (_, _) => RefreshDevices();
        speakers.SelectedIndexChanged += (_, _) => ResetPreview();
        mics.SelectedIndexChanged += (_, _) => ResetPreview();
        source.SelectedIndexChanged += (_, _) => ResetConsent();
        speakerConfirmed.CheckedChanged += (_, _) =>
        {
            if (!speakerConfirmed.Checked) consent.Checked = false;
            UpdateControls();
        };
        preview.Click += async (_, _) => await PreviewAsync();
        consent.CheckedChanged += (_, _) => UpdateControls();
        start.Click += async (_, _) => await StartAsync();
        stop.Click += (_, _) => RequestStop();
        open.Click += (_, _) => OpenFolder();
        FormClosing += (_, e) =>
        {
            if (cancellation is null && previewWorker is null) return;
            e.Cancel = true;
            closing = true;
            if (previewWorker is { } audition) audition.RequestStop();
            else RequestStop();
        };
        FormClosed += (_, _) => timer.Dispose();
        UpdateControls();

        void Add(Control control) => rows.Controls.Add(control);
        void ResizeLabels()
        {
            foreach (var label in rows.Controls.OfType<Label>())
                label.MaximumSize = new Size(Math.Max(240, scroll.ClientSize.Width - 66), 0);
        }
    }

    private void RefreshDevices()
    {
        var selectedSpeaker = (speakers.SelectedItem as Endpoint)?.Id;
        var selectedMic = (mics.SelectedItem as Endpoint)?.Id;
        try
        {
            SetEndpoints(speakers, Devices.List(DataFlow.Render), DataFlow.Render, selectedSpeaker);
            SetEndpoints(mics, Devices.List(DataFlow.Capture), DataFlow.Capture, selectedMic);
            deviceState.Text = speakers.Items.Count == 0 || mics.Items.Count == 0
                ? "找不到实体播放或麦克风端点。请在 Windows 声音设置中启用设备，再刷新。"
                : speakers.SelectedItem is null || mics.SelectedItem is null
                    ? "请手动选择外放扬声器和实体麦克风，再试听。"
                    : "优先选择 Realtek 扬声器和麦克风阵列，可手动更换。";
        }
        catch (Exception ex)
        {
            speakers.Items.Clear();
            mics.Items.Clear();
            deviceState.Text = $"无法读取 Windows 音频设备：{ex.Message}";
        }
        ResetPreview();
    }

    private static void SetEndpoints(ComboBox box, Endpoint[] endpoints, DataFlow flow, string? selected)
    {
        box.Items.Clear();
        box.Items.AddRange(endpoints);
        box.SelectedIndex = Devices.Pick(endpoints, flow, selected);
    }

    private void ResetPreview()
    {
        previewCompleted = false;
        speakerConfirmed.Checked = false;
        previewStatus.Text = "试听只播放，不录音、不保存。没从所选喇叭听到，就换播放端点重试。";
        ResetConsent();
    }

    private void ResetConsent()
    {
        consent.Checked = false;
        if (cancellation is null)
            instructions.Text = source.SelectedIndex == 0
                ? "工具按阶段播放普通话。仅本人和同时说话时，请朗读下方文字。"
                : "请备好本机人声材料，合计播放约 2 分钟。按屏幕提示播放、暂停和朗读。";
        UpdateControls();
    }

    private void UpdateControls()
    {
        var idle = cancellation is null && previewWorker is null;
        var endpointsSelected = speakers.SelectedItem is Endpoint && mics.SelectedItem is Endpoint;
        speakers.Enabled = mics.Enabled = source.Enabled = refresh.Enabled = idle;
        preview.Enabled = previewWorker is { IsStopping: false } || idle && endpointsSelected;
        preview.Text = previewWorker is null ? "播放中文试听" : "停止试听";
        speakerConfirmed.Enabled = idle && previewCompleted;
        consent.Enabled = speakerConfirmed.Enabled && speakerConfirmed.Checked;
        start.Enabled = consent.Enabled && consent.Checked && endpointsSelected;
        stop.Enabled = cancellation is { IsRequested: false };
        open.Enabled = idle && lastFolder is not null;
    }

    private async Task PreviewAsync()
    {
        if (previewWorker is { } running)
        {
            running.RequestStop();
            UpdateControls();
            return;
        }
        if (cancellation is not null || speakers.SelectedItem is not Endpoint render || mics.SelectedItem is not Endpoint) return;
        ResetPreview();
        try
        {
            var player = GuidePlayback.StartPreview(render, previewSpeech);
            previewWorker = player;
            previewStatus.Text = "正在试听。请听声音来自哪里；此时不会开启采集。";
            UpdateControls();
            await Task.WhenAny(player.Completion, player.StopSignal).WaitAsync(TimeSpan.FromSeconds(16));
            await player.Completion.WaitAsync(TimeSpan.FromMilliseconds(750));
            if (player.Error is { } error) throw error;
            previewCompleted = !player.IsStopping;
            previewStatus.Text = previewCompleted
                ? "试听结束。只在确实从所选喇叭听到、音量合适时勾选确认。"
                : "试听已停止。请重新试听并确认。";
        }
        catch (TimeoutException)
        {
            previewWorker?.RequestStop();
            previewStatus.Text = "试听未完成，不能开始采集。请稍候再试；若仍占用，请重开工具。";
        }
        catch (Exception ex)
        {
            previewStatus.Text = $"试听未完成：{ex.Message}";
        }
        finally
        {
            previewWorker = null;
            UpdateControls();
            if (closing) Close();
            else if (speakerConfirmed.Enabled) speakerConfirmed.Focus();
        }
    }

    private async Task StartAsync()
    {
        if (!start.Enabled || speakers.SelectedItem is not Endpoint render || mics.SelectedItem is not Endpoint mic) return;
        var builtIn = source.SelectedIndex == 0;
        if (builtIn && !File.Exists(speech))
        {
            result.Text = "内置人声文件缺失。请使用完整工具目录，或改选手动播放。";
            consent.Checked = false;
            return;
        }
        using var stopSignal = new CaptureStop();
        cancellation = stopSignal;
        Interlocked.Exchange(ref currentOrigin, 0);
        lastFolder = null;
        progress.Value = 0;
        result.Text = "";
        phase.Text = "正在检查本机保存位置…";
        instructions.Text = "目录确认可写且仅当前用户可访问后，才会开启采集。";
        UpdateControls();
        stop.Focus();
        timer.Start();
        try
        {
            using var output = await Task.Run(() => PrivateOutputDirectory.Prepare());
            if (!stopSignal.IsRequested) phase.Text = "正在打开确认的设备…";
            var run = await Task.Run(() => CaptureSession.Run(render, mic, stopSignal,
                origin => Interlocked.Exchange(ref currentOrigin, origin), builtIn ? speech : null));
            timer.Stop();
            phase.Text = "采集已停止，正在保存并检查…";
            instructions.Text = "采集已关闭。";
            stop.Enabled = false;
            var saved = await Task.Run(() => Output.Save(output, run, Guide.Phases));
            lastFolder = saved.Directory;
            phase.Text = saved.Diagnostic.Comparable ? "采样已保存 · 自动初筛通过" : "采样已保存 · 自动初筛未通过";
            instructions.Text = saved.Diagnostic.Comparable
                ? $"仅远端段回声延迟 {saved.Diagnostic.Delay.InitialLagMs:F1} ms。请回听：仅本人段只有本人发声，同时说话段两人确实同时出声。"
                : saved.Diagnostic.Reasons[0] + (saved.Diagnostic.Reasons.Count > 1 ? " 其余原因见 diagnostic.json。" : "");
            result.Text = saved.Directory;
        }
        catch (Exception ex)
        {
            phase.Text = "本次未完成 · 不可用于对照";
            instructions.Text = ex.Message;
        }
        finally
        {
            timer.Stop();
            cancellation = null;
            // Do not refresh the source help here: keep the outcome visible until the next choice.
            consent.Checked = false;
            UpdateControls();
            if (closing) Close();
            else if (open.Enabled) open.Focus();
        }
    }

    private void ShowProgress()
    {
        if (cancellation is not { IsRequested: false }) return;
        var origin = Interlocked.Read(ref currentOrigin);
        if (origin == 0) return;
        var elapsed = Math.Clamp((int)ProbeClock.Seconds(ProbeClock.Now - origin), 0, Guide.Duration);
        progress.Value = elapsed;
        var segment = Guide.Phases.Last(p => p.Start <= elapsed);
        phase.Text = $"采集中 · {segment.Title} · 本段剩余 {Math.Max(0, segment.End - elapsed)} 秒";
        instructions.Text = source.SelectedIndex != 0 ? segment.Instruction : segment.Id switch
        {
            "prepare" => "保持安静，接下来扬声器会自动播放。",
            "far" => "计划播放段：听到扬声器开始播放后，本人保持安静。",
            "near" => "计划仅本人段：确认扬声器安静后朗读。",
            "double" => "计划同时说话段：听到扬声器播放时，继续朗读。",
            _ => "计划安静段：保持安静。",
        };
    }

    private void RequestStop()
    {
        cancellation?.Request();
        phase.Text = "正在停止并释放音频设备…";
        stop.Enabled = false;
    }

    private void OpenFolder()
    {
        if (lastFolder is null) return;
        try { Process.Start(new ProcessStartInfo(lastFolder) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法打开采样目录"); }
    }

    private static ComboBox Picker(string label) => new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = label, Margin = new(0, 0, 0, 6), DropDownWidth = 540 };
    private static Button ActionButton(string title) => new() { Text = title, AutoSize = true, MinimumSize = new(96, 34), UseVisualStyleBackColor = true };
    private static FlowLayoutPanel Buttons(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = new(0, 0, 0, 5) };
        panel.Controls.AddRange(controls);
        return panel;
    }
    private static Label TextLabel(string text, float size) => new()
    {
        Text = text, AutoSize = true, Font = new("Microsoft YaHei UI", size, size >= DesktopType.Heading ? FontStyle.Bold : FontStyle.Regular,
            GraphicsUnit.Pixel), Margin = new(0, 2, 0, 6), UseMnemonic = false,
    };
}
