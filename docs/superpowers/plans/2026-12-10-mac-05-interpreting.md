# 苹果电脑版 05：同声传译

设计见 `docs/superpowers/specs/2026-12-10-mac-app-design.md` §4.3。用户要求先于 04 做。

## 目标

与 Windows 端同一套同传：按住按键说话 → 识别 → 翻译（没译好不说）→ 我的声音 / Ming / 系统语音 → 虚拟麦克风（BlackHole 2ch），可同时在耳机里放一遍；实时面板里的状态条和「打字转译」；设置里的同传页；引导页的虚拟麦克风一步。

## Step 1：`SpeakEngine` 移进 Core

- `src/HuiYi.Core/Speak/SpeakEngine.cs`（命名空间仍是 `HuiYi.Speak`），平台部分抽成接口 `ISpeakPlatform`：
  - `VirtualMicInstalled`、`MissingVirtualMic`（提示文案，各平台说自己的虚拟麦克风）；
  - `OpenMic(id)` → Core 的 `IAudioSource`（16 kHz 单声道）；
  - `PlayStream(pcm24k, intoRoom, monitor, ct)`、`PlayWav(wav, intoRoom, monitor)`；
  - `Synthesize(text, language, preferredVoice)` → WAV（null：系统里没有这种语言的声音）、`HasVoice(language, preferredVoice)`、`MissingVoice(language)`。
- 构造函数在最后加可选参数 `ISpeakPlatform? platform`：现有调用与 `PlayStreamOverride` 测试不变；两条 `SpeakEngine` 测试与 `ResolveTarget`、`MingVoice` 测试去掉 `#if WINDOWS`，在 Mac 上也跑。
- Windows：`WindowsSpeakPlatform`（NAudio、VB-CABLE、WinRT 语音，`Voices` 静态类留在 Windows 平台层）。行为、文案一字不改。

## Step 2：Mac 平台层

Swift（`HuiYiMacSpeak.swift`）+ C#（`HuiYi.Platform.Mac/Speak/`）：

| 能力 | 实现 |
|---|---|
| 流式播放到指定设备 | 每个输出一个 `AVAudioEngine` + `AVAudioPlayerNode`，`outputNode.audioUnit` 设 `kAudioOutputUnitProperty_CurrentDevice`；24 kHz int16 推入，WAV 整段播放 |
| 虚拟麦克风 | 按设备 UID / 名称找 BlackHole 2ch（输入与输出两端） |
| 系统麦克风切换 | `kAudioHardwarePropertyDefaultInputDevice` 切到 BlackHole，记住原来的，关同传或退出时切回（与 Windows `MicRouting` 同义） |
| 系统语音 | `AVSpeechSynthesizer.write` → PCM → WAV；列出 `AVSpeechSynthesisVoice`（按语言、优先高品质） |
| 按住说话 | 只听的 `CGEventTap`（flagsChanged），右 Option / 右 Command；授权是「输入监控」（`CGPreflightListenEventAccess` / `CGRequestListenEventAccess`），第一次打开同传时申请 |
| 我的声音录样本 | `MacVoiceSampleRecorder`：`MacMicSource` 录 16 kHz，停止时插值成 24 kHz WAV，3～30 秒、满 30 秒自动停（与 Windows 的 `VoiceSampleRecorder` 同一套接口；Windows 那份仍留在 Windows 平台层，没有移进 Core） |

`SpeakKey` 加 `RightCommand`；Mac 上 `RightCtrl`（默认值，Mac 笔记本没有右 Control）按右 Option 处理。

## Step 3：`MacAppModel` 接线

`Speak`、`SpeakChanged`、`ApplySpeakKey`、`BeginHoldSpeak` / `EndHoldSpeak`、播报时静音自己的麦克风与系统声音（`muteMic` / `mutePc`，防止把自己的播报录成对方）、`Spoke` 进逐字稿、关同传或退出时恢复麦克风。

## Step 4：界面

- 设置：同传页（按键说话、虚拟麦克风、播报声音含「我的声音」），tab 号 2 恢复。
- 实时面板：状态条（录音中 / 正在翻译 / 正在播报）+ 打字转译。
- 菜单栏：同传开关。
- 引导：第 5 步「同声传译（可跳过）」（BlackHole：官网下载或复制 `brew install blackhole-2ch`，窗口回到前台时重新检测；打开同传开关）。
- 实时面板的打字转译直接在面板里输入：点输入框时面板临时接管键盘（`AllowKey`），发送或按 Esc 后交还（Windows 另开一个小窗）。
- 五种语言的文案。

## Step 5：验证

Mac 单测（含移进 Core 的同传测试）、Windows 交叉编译、`--snapshot` 新增同传页与面板状态、真机：装 BlackHole，在会议软件里选 BlackHole 作麦克风，按住右 Option 说一句中文，对方听到英文。

开发开关：`scripts/mac-app.sh --background --say "Hi" [--say-language en] [--into-room]` 让同传的声音说一句（默认放到自己的扬声器，`--into-room` 送进 BlackHole），日志里看 `speak: voiced by …`；`--show interpreting` 直接打开设置的同传页。
