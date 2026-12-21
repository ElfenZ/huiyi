# EchoCompare：外放回声离线对照

选择 EchoProbe 保存完成的本地取样目录。目录须有 `diagnostic.json`、`render.wav`、`mic.wav`；等 EchoProbe 发布正式清单后再运行。EchoCompare 检查 `captureComplete` 和 `screeningPassed` 都是布尔 `true`，并核对 `timeline.samplesPerTrack` 和 `renderSha256`、`micSha256`。哈希覆盖完整 WAV 文件。清单缺失、不完整、未过初筛或与音轨不符，都不出对照结果。各轨须为 16 kHz、单声道 PCM16 WAV，最多 300 秒；工具不会重新对齐或修补丢块。

在 `huiyi` 目录用 PowerShell 运行。要比较三组，指定本机已验证的 EchoAec：

```powershell
& '.\artifacts\EchoCompare\build\bin\EchoCompare\release_win-x64\EchoCompare.exe' 'D:\取样目录' --aec '.\artifacts\EchoAec\EchoAec.exe' --mixes --transcripts
```

- 省略 `--aec` 只跑前两组。取样目录里已有的 `clean-mic.wav` 不会被读取或改写。
- `--mixes` 另存 `raw-mix.wav`；有第三组时另存 `clean-mix.wav`，供人工试听。工具不会播放。
- `--transcripts` 另存 `transcripts.json`，可按时间和音轨查看保留的原文与被文本过滤挡掉的原文。默认不写正文。
- `--fixture` 仅供合成自测，允许没有清单的裸 WAV。有清单时仍须通过相同的完整性检查。终端、统计和逐字稿均标为非实录，不用于实录结论。

| 组 | 输入与识别路径 |
| --- | --- |
| `raw-dual` | `render` 与 `mic` 进入会译 `ListenEngine` 双路，含终稿文本判回声。 |
| `raw-mix` | 两轨逐样本相加，按产品归档做 ±0.98 限幅和 PCM16 量化，再用同一引擎单路识别。该组不能区分来源，也不判文本回声。 |
| `clean-dual` | `render` 与本次 AEC3 生成的 `clean-mic` 进入同一双路路径。`clean-mix.wav` 只作听感对照。 |

启用 AEC3 时，工具只启动与已验证 Windows x64 构建 SHA-256 一致的 `EchoAec.exe`。它把本次验证过的 WAV 原字节副本放入私有结果目录的 `aec` 子目录，检查退出码、输出格式和等长，再用新轨识别。处理后清理原轨副本，保留 `aec/clean-mic.wav` 与 `stats.json` 里的输入、输出、程序 SHA-256 及 64 样本补偿记录。64 样本是 AEC3 已补偿的 4 毫秒算法延迟，工具不会再补一次。更换 AEC 构建须重新核验后更新本工具的程序哈希。

### 初筛失败：只做诊断

录制完整但初筛失败时，可在相同命令中加 `--diagnostic-only`。该模式要求 `synthetic: false`、`captureComplete: true`、`screeningPassed: false` 且正常录完，仍核对两轨样本数和完整 WAV 哈希；不能与 `--fixture` 同用。它在取样目录新建 `DiagnosticOnly-*` 私有目录，写 `diagnostic-only.json`，不会写正式对照的 `stats.json`。标记 `failed-screening-diagnostic-not-acceptance` 表示仅用于离线排错，不能用于验收。

报告保留原初筛失败原因，并按清单中的仅远端、仅本人、双讲等时间窗列出各组终稿和文本过滤的段 ID。识别连续运行，跨窗的段可在相邻窗口同时出现，不能将各窗段数加总。沿段 ID 查看音轨来源和时间；`--transcripts` 另存私有正文供本人核对。没有人工参考或独立近端轨时，只能看到识别线索，无法把所有漏识别或回声逐条坐实。

### 看结果与删除

`stats.json` 无正文。`segments` 给出起止秒数、来源和字数。`removedByTextFilter` 来自独立麦克风识别与双路终稿之差，可用私有逐字稿核对被挡掉的是本人发言还是扬声器重声。`duplicateCandidates` 扫描保留终稿，按两段起点时间分为近同步 `0–1` 秒、跨秒 `>1–7` 秒，并分别统计同路与跨路。每对给出段 ID、起点差、音频间隔和字符编辑距离；两段都至少 4 字且归一化相似度至少 0.65 才列入。归一化时只保留字母和数字并忽略大小写。

`comparisons` 的字符编辑距离衡量各组文本差异，两组皆空时编辑距离及比例为 `null`。它不是有人工参考稿的 CER/WER。**初筛通过不代表样本有有效双讲。** 先核对仅本人和双讲段的近端发言及原音，再结合误删和重声判断；不能按重复候选数判优。

每次运行在取样目录新建一个 `EchoCompare-日期时间-随机串` 子目录，用本机 NTFS/ReFS 权限限制为当前 Windows 用户。整个运行成功后才发布对应报告；若中断后留下没有报告的私有工作目录，可删除。送块或排空卡住 30 秒时识别进程退出。原 WAV 和正式会话不改。用非同步的本地取样目录，核验后删除终端打印的**完整结果子目录**：

```powershell
Remove-Item -LiteralPath '终端打印的完整结果目录' -Recurse
```

### 离线重建与自测

使用本机 .NET SDK 8 或更高版本、NuGet 缓存，以及会译已有并验证过的 SenseVoice 和 Silero VAD。构建不配置远程包源，不下载模型。以下自测另需 Python 3.11+、已验证的 EchoAec 和现有 Windows TTS 合成 WAV：

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
dotnet restore tools/EchoCompare/EchoCompare.csproj --artifacts-path artifacts/EchoCompare/build --configfile tools/EchoCompare/NuGet.Config -p:NuGetAudit=false
dotnet build tools/EchoCompare/EchoCompare.csproj --artifacts-path artifacts/EchoCompare/build --no-restore -c Release
python -B tools/EchoCompare/make-smoke-fixtures.py
```

自测在 `artifacts/EchoCompare/review-smoke-*` 新建合成样本，用实际 EchoAec 和本机模型跑通三组；核对清单失败、轨长、哈希、时长上限、私有 staging、旧轨不被使用，以及两组静音时差异为 `null`。不联网，不打开录音或播放设备。

工具复用 Core 的 VAD、强制切段和双路终稿回声判断。100 ms 文件块按样本时间推进，读取到 EOF 后排空识别；不含现场采集、补静音、实时草稿、发言人切分、术语修正或正式会话合句。
