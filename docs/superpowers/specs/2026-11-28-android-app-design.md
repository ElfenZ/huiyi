# 会译（HuiYi）Android 端架构改造与完整实现设计文档

- **日期**：2026-11-28
- **目标分支**：`feat/android-app`（基于 `main` / `0.3.11` 新建）
- **应用包名（`ApplicationId`）**：`io.github.lingyichen.huiyi`（永久包名，发布后不可更改）
- **分发形态**：GitHub 侧载 APK（`arm64-v8a` 发布包 + 本地调试 `x86_64`）与本地打包脚本；GitHub Actions 自动发版与应用内检查更新留到发版前独立补充
- **关联需求**：GitHub Issue #9（*“会议中拿着手机去开会的场景比拿着电脑去开会更多”*）

---

## 1. 背景与目标（Intent & Why）

会译（HuiYi）目前是 Windows 专属桌面端 AI 会议助手，核心能力（本机离线语音识别 SenseVoice、Silero VAD、3D-Speaker CAM++ 声纹区分与会后重分、拼音词库纠错、5 种免费翻译源自动降级、OpenAI 兼容大模型编排、15 套纪要模板与长会分块总结、Cicada 兼容 `session.json`、Word/Markdown 导出、5 种界面语言）已经成熟。

大量会议发生在线下会议室或面对面场景，用户带手机开会的频率远高于带电脑。本次改造的目标是：

1. 将现有 `HuiYi.Core` 中的平台无关核心（约 85% 代码）解耦为纯跨平台 `.NET 8` 类库，保持 Windows 桌面端、CLI 工具、现有全部单元测试及发版流水线 **100% 零回归**。
2. 基于 **纯 `.NET for Android`（`net10.0-android` + AndroidX + Material 3）** 构建完整的 Android 客户端 `HuiYi.Android`，让用户在手机上即可完成线下会议全程录音、离线转写、实时翻译、多发言人区分与会后精校、AI 纪要、词库、本地音视频导入以及与 Windows 端互通。

---

## 2. 范围、优先级与非目标

### 2.1 功能范围（按实现优先级 P0 → P4 一次性交付）

| 优先级 | 模块 | 交付内容 |
|---|---|---|
| **P0** | 跨平台核心解耦与工程骨架 | 拆分 `HuiYi.Core`（纯 `net8.0`）与 `HuiYi.Platform.Windows`；Windows `HuiYi.sln` 与全部单测保持绿灯；建立 `src/HuiYi.Android`（`net10.0-android`）并在 `HuiYi_API36` 模拟器编译运行通过 |
| **P1** | 线下会议核心闭环 | 首次引导下载并校验 SenseVoice / Silero VAD / CAM++ 模型；前台服务（`microphone` + `PARTIAL_WAKE_LOCK` + 常驻通知，支持息屏/切后台持续录）采集麦克风；深色实时面板（逐字稿/纪要切换、双语实时字幕、实时多人发言人区分、点名改名）；会后自动 `MeetingRedo` 精校发言人 + AI 模板纪要（含 15 套内置模板与自定义模板） |
| **P2** | 会议库、详情与数据互通 | 按分组/归档范围（未归档/全部/已归档）浏览、搜索（标题/纪要/原文/译文）、新建/改名/删空分组、移动/归档/恢复/删除会议；会议详情（卡片式纪要 + 双语逐字稿、发言人管理/改名/合并、切模板重新生成纪要）；导出 Word（`.docx`）/ Markdown / 纯文本（调 Android 系统分享或 SAF 保存）；与 Windows 端互通的会话包（`.zip` / `session.json`）导入导出 |
| **P3** | 设置、安全与多语言 | OpenAI 兼容 AI 服务管理（沿用全部平台预设含 Ollama，一键拉取模型、连接测试）；API Key 使用 `AndroidKeyStore`（AES-GCM 硬件密钥库）加密存储，绝不写入 `settings.json` 或日志；5 种界面语言即时切换、字幕目标语言、纪要输出语言、翻译源（自动/5 种免费源/AI 大模型）、实时纪要/发言人区分/会后校对开关、电池优化引导入口 |
| **P4** | 词库管理与本地音视频导入 | 完整词库管理（增删改、按分组与模板作用域过滤、试一试测试、TSV 导入导出、词库开关与 AI 疑似纠错开关，逐字稿内长按“改正并加入词库”、纪要术语一键“加入词库”）；导入手机本地音视频文件（SAF 选文件 → Android `MediaExtractor` + `MediaCodec` 解码为 16 kHz 单声道送入 `MediaImport.Recognize` → 保存到未分组并可查看/生成纪要） |

### 2.2 明确非目标（Non-Goals）

- **同声传译**（含虚拟麦克风注入与面对面外放 TTS 播报）：用户已明确本次不做。
- **手机端线上会议内录**（腾讯会议 / 飞书 / 钉钉 / Zoom / Teams / 微信语音）：Android 系统 `AudioPlaybackCapture` 硬编码禁止捕获 `USAGE_VOICE_COMMUNICATION`，且通话时后台录音被系统静音，不做此类受限能力。
- **视频链接导入（`yt-dlp` + `FFmpeg`）**：依赖桌面命令行工具，不在移动端引入几十 MB Python/FFmpeg 运行时。
- **自动检测第三方会议 App 麦克风占用**：Android 隐私机制禁止查询他 App 麦克风状态；保留静音超时自动结束与手动结束。

### 2.3 反目标（Anti-Goals：即便技术跑通也视为失败的情形）

- 破坏 Windows 桌面端编译、单测、打包脚本（`scripts/package.ps1`）或与 Cicada 兼容的 `session.json` 格式。
- API Key 出现在 `settings.json`、日志或导出文件中，或逐字稿/译文出现在 `debug.log` 中。
- ONNX 推理、音频解码、网络请求阻塞主线程导致 ANR 或列表卡顿。
- 手机息屏或切后台时录音静默中断且无提示，或被系统杀进程时丢失已录逐字稿。
- 将大体积模型打包进 APK（必须沿用首次按需下载 + SHA-256 校验规则）。

---

## 3. 约束条件（Constraints）

1. **项目硬规则（来自 `AGENTS.md`）**：
   - API Key 仅密文存放于专用密钥目录（Windows 为 DPAPI，Android 为 `AndroidKeyStore` AES-GCM），永不入设置/日志/导出。
   - 所有大模型请求统一走 `AiClient`（优先级队列、平台 thinking 开关、内容放 system message）；所有平台预设集中在 `Providers.cs`。
   - 模型永不内置，下载后严格按 `ModelStore` 固定 SHA-256 校验。
   - `HuiYi.Core` 保持 UI 无关并在后台线程触发事件；各端 `AppModel` 负责切回各自 UI 线程。
   - `session.json` 严格维持 Cicada 格式兼容（camelCase、无小数秒 ISO-8601 UTC 日期）。
   - `debug.log` 绝不记录逐字稿文本、译文或 API Key。
2. **视觉与文案规范（来自 `AGENTS.md`）**：
   - 沿用会译独立视觉体系：浅灰底 `#F5F6FA`、主墨色 `#1E2235`、靛蓝主操作色 `#4F5BD5`、录制中绿 `#22B07D`、次级灰 `#646B80` / `#9AA1B2`、深色实时面板 `#1B1E2B`。
   - 术语统一：`发言人`（不用说话人）、`实时面板`、`逐字稿`。产品名统一取 `Brand.Name`（中文“会译”，非中文“HuiYi”）。
   - 界面文案全部复用 `HuiYi.Localization.L` 与 `Localization/Strings*.resx`（简中/繁中/英/日/韩），切语言后即时生效；API 标识、AI 提示词、逐字稿与用户自定义内容保持原值。
3. **Android 平台与端侧资源约束**：
   - 目标框架：`net10.0-android`（`TargetSdk = 36`，`MinSdk = 26` / Android 8.0+），永久包名 `io.github.lingyichen.huiyi`。
   - 支持 ABI：`android-arm64`（真机发布主包）与 `android-x64`（`HuiYi_API36` 模拟器调试），直接使用现有 `org.k2fsa.sherpa.onnx` 2.0.1 内置的对应原生运行时；打包后核验 ELF 16 KB 页对齐。
   - 网络安全配置：通过 `network_security_config.xml` 允许局域网明文 HTTP（`cleartextTrafficPermitted="true"`），以支持手机直连电脑局域网 Ollama（如 `http://192.168.x.x:11434`）及自建服务；全部内置云端预设仍严格使用 HTTPS。
   - 端侧推理资源控制：Android 上 SenseVoice 与 CAM++ 默认 `NumThreads = 2`（避免手机过热降频），实时局部识别刷新间隔默认 `800ms`；应用处于非录制、非导入、非会后重分空闲状态收到系统内存警告（`OnTrimMemory`）时释放常驻 ONNX 引擎并在下次使用时按需重新加载。
   - 权限与前台服务：声明 `RECORD_AUDIO`、`INTERNET`、`FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_MICROPHONE`、`FOREGROUND_SERVICE_DATA_SYNC`、`FOREGROUND_SERVICE_MEDIA_PROCESSING`（API 35+）、`POST_NOTIFICATIONS`、`WAKE_LOCK`；监听 `AudioRecordingCallback.IsClientSilenced`，若被来电或系统静音则通过通知/界面提示用户。
4. **本地构建与提交约束**：
   - 本机工具链位于 `D:\dev`（`.NET 8.0.428` + `.NET 10.0.404` + `maui-android` + OpenJDK 17 + Android SDK 36 + `HuiYi_API36` 模拟器）。
   - 提交遵循 Conventional Commits，提交主题纯中文（无英文混排），一次提交只做一件事。

---

## 4. 技术路线对比与选型（Approaches）

在确立复用 `HuiYi.Core` 后，对以下 3 条路线做了对比：

| 方案 | 架构方式 | 主要权衡 | 结论 |
|---|---|---|---|
| **方案 A1（选定）** | 纯 `net8.0` `HuiYi.Core` + `HuiYi.Platform.Windows` + **纯 `.NET for Android`（`net10.0-android` + AndroidX / Material 3）** | 复用 ~85% 核心代码与单测；原生 `RecyclerView` 应对数千行高频刷新双语逐字稿最稳；零 MAUI Handler 抽象层怪癖；APK 小 ~10 MB、冷启动更快、前台服务与 SAF 权限最直接。代价是 UI 仅服务 Android | **选定** |
| 方案 A2（放弃） | 同上核心 + `.NET MAUI`（`net10.0-android`） | 写法接近 WPF XAML 且可复用到未来 iOS，但 MAUI `CollectionView` 高频动态更新与 Android 16 Handler 兼容性风险更高，APK 更大 | 放弃 |
| 方案 B（放弃） | 原生 Kotlin + Jetpack Compose 独立重写 | 移动端体验上限最高、APK 最小，但 ~6,000 行核心逻辑（VAD 切片、稳定草稿、CAM++ 聚类、拼音词库、15 套模板、长会分块纪要）需重写并长期双端对齐，维护成本翻倍 | 放弃 |

用户已明确选定 **方案 A1**。

---

## 5. 架构与解耦设计

### 5.1 工程与解决方案布局

```text
HuiYi.sln                           # 保持现有 Windows 工程 + 新增 HuiYi.Platform.Windows（保证 Windows CI/打包零影响）
HuiYi.Android.sln                   # 包含 HuiYi.Core + HuiYi.Android + HuiYi.Core.Tests（纯跨平台单测）
src/
  HuiYi.Core/                       # TargetFramework = net8.0（零 Windows / NAudio / DPAPI 依赖）
  HuiYi.Platform.Windows/           # TargetFramework = net8.0-windows10.0.19041.0（承载所有 Windows 专属实现）
  HuiYi/                            # 现有 WPF 桌面端（引用 Core + Platform.Windows）
  HuiYi.Android/                    # TargetFramework = net10.0-android（引用 Core + AndroidX/Material3）
tests/
  HuiYi.Tests/                      # 现有全部单测（引用 Core + Platform.Windows，全量通过）
tools/
  HuiYi.Cli/                        # 现有 CLI 工具（引用 Core + Platform.Windows）
```

> **为什么拆出独立的 `HuiYi.Android.sln`**：Windows 的 `dotnet build HuiYi.sln`、`scripts/package.ps1` 与 `.github/workflows/release.yml` 无需在纯 Windows 构建机上安装 Android 工作负载，确保桌面端发版流水线完全不受干扰。

### 5.2 `HuiYi.Core` 精确解耦接缝（6 处最小改动）

1. **密钥存储接缝 `IKeyStore`（[Ai.cs](file:///D:/codes/huiyi/src/HuiYi.Core/Ai.cs)）**：
   - 在 `HuiYi.Core` 中定义 `public interface IKeyStore { string? Read(string providerId); bool Save(string providerId, string key); void Remove(string providerId); }`。
   - `AIKey` 保留所有现有静态 API 签名（`Read` / `Save` / `Remove` / `Masked`）与内存缓存，内部委托给可注入的 `AIKey.Backend`（默认空安全实现，未注册时抛明确异常或返回 `null`）。
   - Windows 端在 `HuiYi.Platform.Windows` 中提供 `DpapiKeyStore`，并通过 `[ModuleInitializer]` 自动注册（确保现有 Windows App、CLI 与 `HuiYi.Tests` 无需修改调用点即可继续使用 DPAPI）。
   - Android 端提供 `AndroidKeyStore`（Android Keystore `AES/GCM/NoPadding` + 随机 12 字节 IV，密文保存至 `<FilesDir>/HuiYi/keys/<id>.key`）。
2. **纯 C# 16kHz 单声道 WAV 读写（[MeetingController.cs](file:///D:/codes/huiyi/src/HuiYi.Core/MeetingController.cs)、[MeetingRedo.cs](file:///D:/codes/huiyi/src/HuiYi.Core/MeetingRedo.cs)）**：
   - 用 ~40 行纯 C# `Pcm16WavWriter`（标准 44 字节 RIFF/WAVE PCM16 头，关闭时回填 chunk size）替换 `MeetingController` 中唯一的 `NAudio.Wave.WaveFileWriter`。
   - 用纯 C# `FileStream` 解析 WAV `data` chunk（兼容标准与含扩展 chunk 的 16 kHz mono 16-bit WAV）替换 `MeetingRedo.cs` 中 `RecordingReader` 对 `NAudio.Wave.WaveFileReader` 的依赖。
3. **音频采集与解码拆分（[Capture.cs](file:///D:/codes/huiyi/src/HuiYi.Core/Audio/Capture.cs)、[MediaImport.cs](file:///D:/codes/huiyi/src/HuiYi.Core/Speech/MediaImport.cs)）**：
   - `Resampler`（去掉 `NAudio.Wave.WaveFormat` 重载，保留纯 `Process(float[])` 与纯 `ToMonoFloat(ReadOnlySpan<byte>, ...)` 辅助）、`IAudioSource`、`BothEnds`、`SwitchableSource`、`SteadySource`、`EchoCheck` 留在 `HuiYi.Core`。
   - `LoopbackSource`、`MicSource`、`FileSource`（依赖 `NAudio` / `MediaFoundationReader`）移入 `HuiYi.Platform.Windows`（保持原命名空间 `HuiYi.Audio` 源码零破坏）。
   - `MediaImport.Recognize` 拆出平台无关核心重载：`Recognize(string title, double duration, IAudioSource source, Recognizer recognizer, ModelStore models, bool distinguishVoices, IProgress<double>? progress, CancellationToken token)`；Windows 侧保留原有 `Recognize(string path, ...)` 便捷包装。
4. **会议软件检测回调（[MeetingController.cs](file:///D:/codes/huiyi/src/HuiYi.Core/MeetingController.cs)、[MicUsers.cs](file:///D:/codes/huiyi/src/HuiYi.Core/MicUsers.cs)）**：
   - `MicUsers.cs` 移入 `HuiYi.Platform.Windows`（保持 `namespace HuiYi`）。
   - `MeetingController` 新增静态/实例回调 `ActiveMeetingApps`（默认返回空字典），Windows 平台模块初始化时绑定为 `MicUsers.InCall`；Android 端保持空字典（仅依靠 `MeetingEndWatch` 静音超时逻辑与手动停止）。
5. **移动端推理节流参数（[Recognizer.cs](file:///D:/codes/huiyi/src/HuiYi.Core/Speech/Recognizer.cs)、[Speakers.cs](file:///D:/codes/huiyi/src/HuiYi.Core/Speakers.cs)、[ListenEngine.cs](file:///D:/codes/huiyi/src/HuiYi.Core/Speech/ListenEngine.cs)）**：
   - `Voiceprints` 构造函数增加可选参数 `int threads = 4`（与 `Recognizer` 一致）。
   - `ListenEngine` 构造函数增加可选参数 `TimeSpan? partialEvery = null`（默认 `600ms`，Android 传 `800ms`）。
6. **Windows 专属模块迁入 `HuiYi.Platform.Windows`**：
   - `Speak/MicRouting.cs`、`Speak/SpeakEngine.cs`、`Speech/VideoDownload.cs` 整体移入 `HuiYi.Platform.Windows`（保留原命名空间与类名，桌面端零改动）。
   - 新增跨平台 `SessionPackage` 工具类到 `HuiYi.Core`：
     - **归档格式**：标准 `.zip` 内仅包含 `session.json`（不携带 `organization.json` 分组/归档状态），同时也支持直接导入裸 `session.json`。
     - **冲突策略**：导入统一通过 `SessionStore.Import` 生成新 ID 另存为新副本，绝不静默覆盖本地已有会议记录。
     - **UI 范围**：本次仅在 Android 端提供完整导入/导出界面，Windows 桌面端 UI（`src/HuiYi`）保持不动以确保零回归风险。

---

## 6. Android 客户端详细设计（`src/HuiYi.Android`）

### 6.1 数据目录与隐私布局

应用启动时（`HuiYiApplication.OnCreate`）第一时间初始化 `Paths` 与 `AIKey.Backend`：

| 数据类型 | Android 存储路径 | 说明 |
|---|---|---|
| `Paths.Roaming`（设置、`Sessions/`、`glossary.json`、`templates.json`、`keys/`） | `<Context.FilesDir>/HuiYi` | 应用私有内部存储，卸载自动清理，系统缓存清理不会误删 |
| `Paths.Local`（`models/`、`recordings/`、`debug.log`） | `<Context.NoBackupFilesDir>/HuiYi` | 避免 270 MB 模型被 Android Auto Backup 上传，且不会被 `CacheDir` 自动清掉 |

### 6.2 核心平台服务

1. **`AndroidMicSource : IAudioSource`**
   - 使用 `AudioRecord` 以 `16000 Hz`、`ChannelIn.Mono`、`Encoding.Pcm16bit` 采集；优先 `AudioSource.VoiceRecognition`（远场/语音优化），创建失败自动降级 `AudioSource.Mic`。
   - 独立高优先级采集线程每 ~100ms（1600 samples）转为 `float[-1, 1]` 推送 `Samples` 事件。
   - API 29+ 注册 `AudioManager.AudioRecordingCallback` 检测 `IsClientSilenced`，若来电/其他通话软件抢占麦克风导致静音，通过事件通知 UI/通知栏。
2. **`MeetingForegroundService`**（兼管录制期与后台后处理期，*[实施方工程决策]*）
   - 在 `AndroidManifest.xml` 中同时声明 `microphone|dataSync|mediaProcessing` 前台服务类型（API 35+ 后台耗时处理优先用 `mediaProcessing`，低版本降级 `dataSync`）。
   - **录制期**：由用户点击“开始会议”时以前台 `microphone` 类型启动，持常驻通知（显示录制时长与“结束会议”按钮）和 `PARTIAL_WAKE_LOCK`；会议音频实时写入 `recordings/<id>.wav` 且 `SessionStore` 每 2 秒落盘 `session.json`。
   - **会后后处理切换**：用户点击停止（含息屏点通知栏“结束会议”）后，**立刻关闭并释放 `AudioRecord`**（让系统绿色麦克风指示灯立即熄灭），随后将前台服务类型切换为 `mediaProcessing` / `dataSync` 并更新通知为“正在校对发言人与生成纪要…”，等待 `MeetingRedo` 与最终 `NotesEngine.Finish`/`Generate` 全部完成后才释放 `WakeLock` 并 `StopSelf()`，防止 Android 15/16 锁屏后冻结进程导致会后校对与纪要静默中断。
   - **本地音视频导入**：长音视频离线转写（`MediaImport.Recognize`）同样托管到该服务的 `mediaProcessing` / `dataSync` 通道，在通知栏显示实时进度并支持取消，确保切后台或息屏不中断。
   - **残留清理**：仅在应用冷启动且当前无活跃录制/后处理任务时清理 `Paths.Recordings` 中上次异常退出残留的孤立 `.wav` 文件。
3. **`AndroidMediaDecoder`**
   - 接收 SAF 返回的 `Android.Net.Uri`（通过 `ContentResolver.OpenFileDescriptor`），用 `MediaExtractor` 找到音轨（读取 `KEY_DURATION`、`KEY_SAMPLE_RATE`、`KEY_CHANNEL_COUNT`），用 `MediaCodec` 解码为 PCM16，经 `HuiYi.Core` 的 `Resampler` 转为 16 kHz 单声道 `float[]` 送入 `MediaImport.Recognize`（支持取消与实时进度回调）。
   - 支持常见本地音频（WAV/MP3/M4A/AAC/OGG/OPUS/FLAC）与视频（MP4/MKV/MOV/WEBM）音轨提取。
4. **`AndroidAppModel`（单例引擎协调器）**
   - 与桌面端 `AppModel` 同构：拥有 `AppSettings`、`SessionStore`、`AiClient`、`ModelStore`、`TranslationService`、`NotesEngine`、`Glossary`、`MyTemplates`、`MeetingController`。
   - 所有后台线程事件通过 `Handler(Looper.MainLooper)` 转发到 UI 线程。
   - 在 `HuiYiApplication.OnTrimMemory` 且未处于录制/导入/Redo 状态时，释放 `Recognizer` 与 `Voiceprints` 回收 ~500 MB 内存；下次开启会议或导入时自动重建。

### 6.3 信息架构与页面交互（Material 3 + 会译视觉体系）

```text
启动入口（MainActivity）
 ├── 首次未完成引导或模型缺失 → SetupActivity（3 步向导：欢迎与隐私 → 模型下载校验 → 可选 AI 配置）
 └── 主界面（3 个底部导航页签，顶部清爽标题栏，严格使用会译色板）
      ├── Tab 1：会议（LiveFragment）
      │    ├── 未开会态：浅底 #F5F6FA，选纪要模板、译文开关、模型状态卡片、居中大按钮「开始会议」(#4F5BD5)
      │    └── 开会中态：深色实时面板 #1B1E2B（与桌面端呼应）
      │         ├── 顶栏：绿色录制呼吸点(#22B07D) + 计时 + 翻译开关 + 「结束」按钮
      │         ├── 子页签切换：「逐字稿」 / 「纪要」
      │         ├── 逐字稿区：RecyclerView 双语流（发言人胶囊可点击改名/合并，词库纠错虚线下划线）
      │         └── 底部草稿条：实时流式原文 + 实时草稿译文
      ├── Tab 2：记录（RecordsFragment）
      │    ├── 顶部搜索栏（同时搜标题/纪要/原文/译文）+ 范围切换（未归档 / 全部 / 已归档）
      │    ├── 分组胶囊筛选栏（全部 / 未分组 / 自定义分组 + 「＋新建分组」，长按分组可改名/删除空组）
      │    ├── 会议列表（RecyclerView）：标题、时间与时长、发言人数、纪要摘要预览；菜单支持移动分组/归档/恢复/删除
      │    ├── 顶栏操作：导入音视频文件（带进度弹窗与取消）、导入会话包（.zip / session.json）
      │    └── 点击进入 SessionDetailActivity：
      │         ├── 顶栏：标题可编辑、切换纪要模板并重新生成、导出菜单（Word .docx / Markdown / 纯文本 / 会话包 .zip，走 FileProvider 调系统分享）
      │         ├── 发言人横条：单行横向芯片，点击改名或自动合并同名发言人
      │         ├── Tab「纪要」：Material 卡片式渲染（概要、议题时间线、鱼骨图、结论、待办表格、人名与术语带一键「加入词库」）
      │         └── Tab「逐字稿」：双语 RecyclerView（支持搜索定位高亮、长按某行「复制」或「改正并加入词库」）
      └── Tab 3：设置（SettingsFragment）
           ├── AI 服务 → AiProvidersActivity（多服务列表、平台预设含 Ollama、拉取模型、连接测试、掩码展示 Key）
           ├── 字幕与语言：界面语言（5 种即时切换）、字幕目标语言、纪要输出语言、翻译源、实时纪要开关、发言人区分/会后校对开关、静音自动结束设置
           ├── 纪要模板中心 → TemplatesActivity（浏览 15 套内置模板、复制/新建/编辑/删除自定义模板、设为默认）
           ├── 词库管理 → GlossaryActivity（分组筛选、作用域模板设置、增删改词条、试一试测试、TSV 导入导出、词库总开关与 AI 核对开关）
           └── 模型与系统：模型校验状态/重新下载、跳转系统电池优化白名单（防国产 ROM 杀后台）、导出调试日志（不含敏感内容）
```

---

## 7. 验证策略与验收标准

1. **Windows 桌面端零回归**：
   - `dotnet build HuiYi.sln` 成功，0 错误。
   - `dotnet test tests/HuiYi.Tests` 全部现有用例 + 新增跨平台核心单测（纯 C# WAV 读写、`IKeyStore` 抽象、`SessionPackage` 导入导出、跨平台 `MediaImport`）全部通过。
2. **Android 端构建与真模拟器实测（`HuiYi_API36`）**：
   - `dotnet build src/HuiYi.Android/HuiYi.Android.csproj -f net10.0-android` 成功，0 错误；确认同时支持 `android-arm64` 与 `android-x64` 打包。
   - 在 `HuiYi_API36` 上安装运行，逐项验证：
     - 首次引导模型下载与 SHA-256 校验通过；
     - 启动前台服务录制（含通知栏状态与锁屏/切后台保持活跃），使用音频导入或模拟器麦克风跑通 SenseVoice 离线识别 + 免费翻译 + CAM++ 发言人区分 + 会后 `MeetingRedo`；
     - 会议记录分组/归档/搜索/改发言人名/词库纠错与试一试/模板切换与自定义模板编辑；
     - 导出 Word（`.docx`）、Markdown 与会话包（`.zip`），并验证导出的 `session.json` 可被 Windows 侧 `SessionStore` 无损读取；
     - 验证 `settings.json` 与 `debug.log` 中不含明文 API Key、逐字稿原文及译文。

---

## 8. 留给实施者决定的细节（Left to the Builder）

- `src/HuiYi.Android/HuiYi.Android.csproj` 中具体选用的 AndroidX / Material NuGet 兼容版本号（匹配 `net10.0-android` / API 36）。
- Android XML 布局文件与 `Resources/values/` 样式资源的具体命名与组织结构。
- `FileProvider` authority 与临时导出目录清理策略。
- 实施计划的颗粒度拆分与每个阶段内的测试文件组织。
