# EchoProbe · 外放回声采样

双击 `huiyi/artifacts/EchoProbe/EchoProbe.exe`。Windows x64 自包含包，分发时请保留整个目录，无需安装其他软件。采样不经过会译，也不跟随会译的静音按钮。

1. 优先保留窗口选中的 Realtek 扬声器和麦克风阵列；也可手选。点击「播放中文试听」，约 7 秒，只播放、不录音、不保存。只有声音确实来自所选外放喇叭、音量和平时开会相近，才勾选确认。若听不到或声音来自耳机、显示器，换端点重试，不必先录三分钟。更换播放端点或麦克风后须重新试听。工具不会改变 Windows 默认设备或音量。
2. 默认使用内置离线普通话。关掉通知和其他播放应用，试听结束后勾选同意，再点击「开始采集」。工具先确认本机保存目录可写且仅授予当前用户访问权限，检查失败不开设备。全程 3 分 05 秒：准备 5 秒、仅远端 60 秒、仅本人 40 秒、双讲 60 秒、安静 20 秒。本人请用开会音量循环朗读窗口里的中文，内容与播放不同。按听到的实际外放声音配合阶段提示，可随时提前停止。
3. 打开采样目录。`captureComplete` 和 `screeningPassed` 均为 `true` 时，再回听两轨：仅本人段要只有本人说话，同时说话段要两人确实同时出声。自动初筛只检查校时和信号；人工确认后，才把同一目录的一对 WAV 用于对照。手动模式请播放本机非敏感人声，确认播放器用的也是刚才试听的扬声器。真实会议须取得相关方同意。

音频只写入 `%LOCALAPPDATA%\HuiYiEchoProbe\<唯一目录>`。工具拒绝重定向、重解析点及不可信的上级目录，不上传，也不自动删除。请勿把目录加入同步；完成对照后可手动删除整次采样目录，不要未经同意分享音频或端点诊断。

## 文件与可比性

- `render.wav`、`mic.wav`：同一起点、等长、16 kHz 单声道 PCM16。缺口补零只为保持样本位置，对照时必须同时看诊断。两轨各自的 WASAPI 静音包保留原有时标。
- `diagnostic.json`：含端点、共同时间轴、各段信号和缺口、仅远端段的延迟、相关峰、变化趋势及抖动。`timeline.samplesPerTrack` 是任一轨的完整样本数。`captureComplete` 表示自然录完且未报错；`screeningPassed` 仅表示自动初筛通过，旧字段 `comparable` 保留同义。`renderSha256`、`micSha256` 对应两份完整 WAV 文件，含文件头。清单在其他文件写完后原子发布，缺少清单的目录不可用于对照。
- `plannedPhases` 是屏幕提示的计划时间。`playbackTiming` 同时保留内置播放器的操作记录及回环轨中观测到的声音区间，不能将播放器请求或音源读取时间当成实际听到声音的边界。缺失、重叠或无法校时的样本区段以 `gaps` 记录；仅本人和安静阶段可能没有回环包，仍标为无观测。
- `render-packets.csv`、`mic-packets.csv`：原始包到达 QPC、首帧 WASAPI QPC、设备帧位置、块大小与标志。到达 QPC 只用于观察送达滞后；设备帧位置与首帧 QPC 用于各连续区间的采样速率估计。报告中的声学延迟趋势也不是设备时钟漂移。

只列出 Windows 元数据显示为实体控制器的端点。不能确认的驱动和标成线路输入的设备不会作为麦克风工作；本工具不自动换到另一只话筒。录制前插好设备，录制中不要切换。Windows 或驱动自身的增强处理不由本工具改变。

## 不接触音频设备的自测

在仓库 `huiyi` 根目录用 PowerShell 运行：

```powershell
$p = Start-Process .\artifacts\EchoProbe\EchoProbe.exe -ArgumentList '--self-test' -NoNewWindow -Wait -PassThru
$p.ExitCode  # 0 表示通过
```

自测写入 `%LOCALAPPDATA%\HuiYiEchoProbe\selftest-<唯一目录>`，命令会打印路径。它从发布目录用实际播放加载器读取两段普通话 WAV，验证格式、时长、数字电平；还检查 Realtek 优选、私有目录、双轨格式与哈希、校时和缺口，以及启动取消和释放顺序。自测不打开音频设备，不能代替外放实录。

## 从缓存重建

```powershell
$project = '.\tools\EchoProbe\EchoProbe.csproj'
dotnet restore $project --source "$env:USERPROFILE\.nuget\packages" -p:SelfContained=true -p:PublishSingleFile=true
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet publish $project -c Release --no-restore --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o .\artifacts\EchoProbe
```

发布目录包含 `SpeakerPreview.wav` 和 `CalibrationSpeech.wav`。更新素材时，`Make-CalibrationSpeech.ps1` 读取对应的 `*.zh-CN.txt`，用 Windows 本机中文桌面语音合成，只写 WAV，不播放。本版使用 Microsoft Huihui Desktop；运行已构建的工具不要求系统安装此语音。
