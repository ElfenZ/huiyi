# 会译（HuiYi）macOS 端设计文档

- **日期**：2026-12-10
- **分支**：`twwch/feature/mac`（基于 `main` / `0.6.17`）
- **Bundle ID**：`io.github.lingyichen.huiyi`（与 Android `ApplicationId` 一致，发布后不可更改）
- **最低系统**：macOS 14.2（系统声音采集依赖 Core Audio 进程 tap）；Apple Silicon 与 Intel 同一个通用包
- **前置工作**（已提交）：`HuiYi.Platform.Mac`（系统声音 / 麦克风 / 钥匙串 / 路径，`bf11099`）、测试与 CLI 跨平台（`5590d10`、`bed27e6`）

---

## 1. 背景与目标

会译目前有 Windows 桌面端与 Android 端。用户要一个 Mac 版，**第一版就与 Windows 端功能对齐**：实时字幕与翻译、发言人区分、实时与会后纪要、会议库、导入音视频与视频链接、词库与模板、云同步与配对、开会检测、会中截图、同声传译（含「我的声音」）、自动更新。

技术验证（2026-12-09/10）已确认：

- `HuiYi.Core` 在 macOS 上零改动编译，426 个单测通过；sherpa-onnx 自带 osx-arm64 / osx-x64 原生库，SenseVoice 在 M1 Pro 上 RTF ≈ 0.016。
- 系统声音（进程 tap）+ 麦克风（HAL IOProc）+ 完整 `MeetingController` 管线在真机跑通，分人、回声去重正常。

## 2. 范围

### 2.1 功能范围（与 Windows 对齐）

| 模块 | Windows 现状 | Mac 第一版 |
|---|---|---|
| 菜单栏入口 | 托盘图标 + 右键菜单，单击开面板/开始 | 菜单栏图标（单色模板图，收听中换图）+ 菜单，单击行为一致；无 Dock 图标（`LSUIElement`），打开会议记录等窗口时临时出现在 Dock |
| 实时面板 / 悬浮字幕 | 深色面板，不抢焦点、默认不进录屏 | 同样的两种视图；`NSPanel` 不激活、浮在全屏应用之上、`sharingType = none` 默认不进屏幕共享 |
| 首次引导 | 模型下载 / 试一试 / AI 服务 / 虚拟麦克风 | 同样四步，**加一步「授权」**：系统录音、麦克风（同传时再加辅助功能） |
| 会议记录 | 分组树、搜索、详情、纪要卡片、逐字稿编辑、发言人、导出、合并、追问、待办中心、回听 | 全部对齐；回听用 AVFoundation |
| 设置 | 分页设置 | 全部对齐；Windows 专属项换成 Mac 对应项（见 §5） |
| 模板 / 词库 / 声纹库 / 配对 / 云同步 | 有 | 全部对齐（逻辑都在 Core） |
| 导入音视频 | Media Foundation 解码 | AVFoundation（`AVAssetReader`）解码 |
| 视频链接导入 | yt-dlp + FFmpeg（Windows 版） | yt-dlp macOS 版（官方 `yt-dlp_macos`，固定 SHA-256）+ FFmpeg（引导 `brew install ffmpeg`） |
| 开会检测提醒 | 注册表里的麦克风使用记录 | Core Audio 进程列表（`kAudioProcessPropertyIsRunningInput` + bundle ID），无需授权 |
| 会中截图插图 | Win32 BitBlt 框选 | ScreenCaptureKit 截屏 + 框选覆盖层（需「屏幕录制」授权，首次使用时申请） |
| 本机录音留存 | AAC `.m4a`（Media Foundation） | AAC `.m4a`（`AVAudioFile` / `ExtAudioFile`） |
| 同声传译 | 按住右 Ctrl 说话 → 翻译 → TTS → VB-CABLE | 按住右 Option（可改）说话 → 翻译 → TTS → **BlackHole 2ch**；全局按键用 `CGEventTap`（辅助功能授权）；系统语音用 `AVSpeechSynthesizer`；Ming / 我的声音 走 Core |
| 自动更新 | Velopack（GitHub Releases） | Velopack 的 osx 通道（同一个 GitHub 仓库） |
| 开机启动 | 注册表 Run | `SMAppService.mainApp` |

### 2.2 非目标

- **不打包 BlackHole、FFmpeg、模型**：沿用「从不打包第三方驱动和模型」的硬规则，只引导用户安装、下载后校验。
- **不做 Mac App Store 版**：沙盒不允许进程 tap 之外的部分能力（如向其他 App 的设备路由），只做 Developer ID 签名 + 公证的直接下载版。
- **不把 Windows 端迁到 Avalonia**：Windows 继续用 WPF。共享的是 Core 与（新抽出的）平台无关逻辑，不是界面。

### 2.3 反目标（做出来也算失败）

- 破坏 Windows 端的编译、单测、打包，或 `session.json` 的 Cicada 兼容格式。
- API Key 出现在设置、日志、导出里；逐字稿或译文出现在 `debug.log` 里。
- 面板抢走会议软件的焦点，或在没开「共享中可见」时出现在对方的屏幕共享里。
- 在 UI 线程上等待授权弹窗、推理或网络，导致转圈卡死。
- 把没译好的原文说进会议（`TranslationService.LooksTranslated` 规则在 Mac 上同样生效）。

## 3. 约束

1. **`AGENTS.md` 的硬规则全部适用**（AI 调用走 `AiClient`、不传 `max_tokens`、关 thinking、模型 SHA-256、Core 无 UI、`AppModel` 切 UI 线程、日志不含正文）。Mac 端 key 存登录钥匙串（已实现）。
2. **视觉与文案**：沿用会译自己的配色与术语（`发言人`、`实时面板`、`悬浮字幕`、`逐字稿`、`同声传译`），文案全部走 `L` 与 `Strings*.resx` 五种语言；Mac 新增的文案同样五种语言齐全。遵守 macOS 习惯的地方（菜单栏模板图标、⌘ 快捷键、窗口红绿灯、设置窗口 ⌘,）按 macOS 来。
3. **授权**：每种授权都在**用到它之前、且不在 UI 线程**申请：系统录音和麦克风在引导页或第一次开会前；屏幕录制在第一次截图时；辅助功能在第一次打开同传时。被拒绝时给出「去系统设置打开」的按钮（深链 `x-apple.systempreferences:`）。
4. **签名**：开发期用固定的自签名证书（否则每次重编都要重新授权）；发布用 Developer ID + 公证。需要用户提供 Apple 开发者账号（见 §8）。
5. **工具链**：目标框架仍是 .NET 8；Avalonia 12 的 XAML 生成器需要 .NET 10 SDK 带的 C# 编译器，所以开发机和 Mac CI 装 .NET 10 SDK（同时保留 .NET 8 运行时）。Windows 与 Android 的构建不受影响。
6. **提交**：Conventional Commits，标题纯中文；Mac 版发布前不用 `feat:`（会进 Windows 更新说明），发布那一版起正常使用。

## 4. 架构

```
HuiYi.Core              (net8.0)  不变：引擎、会话、AI、同步……
HuiYi.Platform.Windows  (net8.0-windows)  不变（同传逻辑抽出后只剩 NAudio 播放与 VB-CABLE）
HuiYi.Platform.Mac      (net8.0)  已有：采集 / 钥匙串 / 路径；逐阶段加：窗口、播放、TTS、热键、截图、解码、进程检测
  └─ Native/*.swift → libhuiyi_macaudio.dylib（后续改名 libhuiyi_mac.dylib）
HuiYi.Mac               (net8.0, Avalonia 12)  新增：Mac 应用（菜单栏、所有窗口）
HuiYi.Tests                                   Mac 上跑 Core + Mac 平台 + Mac 应用的视图模型测试
```

### 4.1 `MacAppModel`

照 `AndroidAppModel` 的做法：从 `src/HuiYi/AppModel.cs` 复制出 `MacAppModel`，把 Windows 专属的部分（`Dispatcher`、`WindowsAudioArchive`、`KeyWatch`、`GlobalizationPreferences`、`MicRouting`）换成 Mac 实现，UI 线程切换用 `Avalonia.Threading.Dispatcher.UIThread`。引擎装配、设置、事件保持同名同义，方便以后对照 Windows 端改动同步。

### 4.2 界面

- Avalonia XAML 重写每个窗口，**结构与 Windows 端一一对应**（同名窗口、同样的区块与交互），不追求像素一致，追求「同一个产品」。
- 多语言：移植 `LocExtension` / `UiText` 为 Avalonia 版本（`{l:Loc 文案}` 与代码里的 `UiText.Bind`），切换语言即时生效。
- 主题：`App.axaml` 资源 + `Theme.cs`（同一套颜色常量）。
- 视图逻辑尽量写成可测试的视图模型（不依赖 Avalonia 控件），放进单测。
- 验证：移植 `--snapshot <folder>`，用 Avalonia Headless 把每个窗口离屏渲染成 PNG（无需桌面与授权），供开发和 agent 检查；`--feed <audio>` 用文件代替系统声音。

### 4.3 同声传译的拆分

`SpeakEngine` 里除播放与设备外都与平台无关。第五阶段把它移进 Core：

- Core：`SpeakEngine`（录音缓冲、识别、翻译、「没译好不说」、我的声音 / Ming / 系统语音的优先级）+ 接口 `ISpeakOutput`（播放到虚拟麦克风 / 本机监听、流式 PCM）、`ISystemVoices`（列出与合成系统语音）、`IVirtualMic`（是否安装、设备 ID）。
- Windows：NAudio + VB-CABLE + WinRT 语音实现这些接口；`VoiceClone` 等现有测试必须保持通过（它们已经通过 `PlayStreamOverride` 隔离了播放）。
- Mac：Core Audio 输出（指定 BlackHole 设备）+ `AVSpeechSynthesizer` 实现；按住说话用 `CGEventTap`。

## 5. 平台能力对照与实现位置

| 能力 | Windows | Mac 实现（`HuiYi.Platform.Mac`） | 授权 |
|---|---|---|---|
| 系统声音 | WASAPI loopback | ✅ 进程 tap（已实现） | 系统录音 |
| 麦克风 / 列表 / 卡住检测 | WASAPI | ✅ HAL IOProc（已实现） | 麦克风 |
| key 存储 | DPAPI | ✅ 钥匙串（已实现） | — |
| 面板不抢焦点 | `WS_EX_NOACTIVATE` | Avalonia 窗口换类为 `AvnPanel` 子类 + `.nonactivatingPanel` + `_setPreventsActivation:`、`level = .floating`、`collectionBehavior = canJoinAllSpaces + fullScreenAuxiliary`（已验证，见 §8） | — |
| 不进录屏 | `WDA_EXCLUDEFROMCAPTURE` | `NSWindow.sharingType = .none` | — |
| 开会检测 | 注册表 ConsentStore | Core Audio 进程对象：正在输入的进程的 bundle ID 对照会议软件表 | — |
| 本机录音压缩 / 回听 | Media Foundation / NAudio | `ExtAudioFile` 写 AAC / `AVAudioPlayer` | — |
| 导入解码 | Media Foundation | `AVAssetReader` → 16 kHz 单声道 | — |
| 视频链接 | yt-dlp.exe | `yt-dlp_macos`（固定 SHA-256，下载后 `xattr -d com.apple.quarantine`） | — |
| 截图 | BitBlt | `SCScreenshotManager` + 框选覆盖窗 | 屏幕录制 |
| 系统语音 | WinRT SpeechSynthesizer | `AVSpeechSynthesizer.write` → PCM | — |
| 虚拟麦克风 | VB-CABLE | BlackHole 2ch（引导从官网 / `brew install blackhole-2ch` 安装） | — |
| 同传按键 | `GetAsyncKeyState` 轮询 | `CGEventTap`（flagsChanged / keyDown） | 辅助功能 |
| 开机启动 | 注册表 Run | `SMAppService.mainApp.register()` | — |
| 自动更新 | Velopack win | Velopack osx | — |
| 打开链接 / 文件夹 | `Process.Start` | `open` / `NSWorkspace` | — |

## 6. 阶段划分

每个阶段一份计划（`docs/superpowers/plans/2026-12-10-mac-0N-*.md`），开始该阶段时再写，避免细节过早失效。每阶段结束时：Mac 单测全绿、Windows 交叉编译通过、`--snapshot` 渲染全部窗口、真机跑一遍该阶段的功能。

| 阶段 | 内容 | 预估 |
|---|---|---|
| **01 应用骨架与实时会议闭环** | `HuiYi.Mac` 工程、`MacAppModel`、菜单栏、实时面板与悬浮字幕（不激活 / 不进录屏）、首次引导（授权 + 模型下载 + 试一试 + AI 服务）、开始 / 暂停 / 结束会议、`--snapshot`、开发期打包与自签名脚本 | 1.5–2 周 |
| **02 会议记录与纪要** | 会议记录窗口全部功能（分组、搜索、详情、纪要卡片、逐字稿编辑、发言人、导出、合并、追问、待办中心）、录音留存与回听 | 2 周 |
| **03 设置、模板、词库、同步** | 设置全部分页、模板、词库与候选词、声纹库、云同步、配对二维码、随手记 | 1.5 周 |
| **04 导入、开会检测、截图** | 导入音视频、视频链接、开会检测提醒、会中截图插图 | 1 周 |
| **05 同声传译** | `SpeakEngine` 抽到 Core、Mac 播放 / 系统语音 / BlackHole / 按键、我的声音录样本、引导页虚拟麦克风一步 | 2–3 周 |
| **06 发布** | 正式签名公证、Velopack osx 更新、开机启动、发布 CI（`release.yml` 加 Mac 产物）、README 与官网文案 | 1 周 |

## 7. 验证

- **单测**：Mac 上 `dotnet test tests/HuiYi.Tests`；视图模型与 Mac 平台层的可测部分都进单测。Windows 侧每阶段交叉编译一次（`-p:HuiYiPlatform=windows -p:EnableWindowsTargeting=true`）。
- **离屏截图**：`HuiYi --snapshot <folder>` 渲染所有窗口（含实时面板各状态）为 PNG，逐张检查。
- **真机**：`scripts/mac-app.sh`（打 `.app`、签名、启动）+ `--listen` / `--feed <audio>`；需要人的部分（授权弹窗、真实会议、真实说话、BlackHole 进会议）由用户确认。
- **日志**：`~/Library/Application Support/HuiYi/Local/debug.log`。

## 8. 风险与待定

| 风险 | 影响 | 处理 |
|---|---|---|
| Avalonia 窗口无法变成真正的不激活面板 | 点面板会抢走会议软件焦点 | **已验证可行（2026-12-10，Avalonia 12.2.1）**：窗口打开后在 Swift 里 `object_setClass` 换成 `AvnPanel` 的运行时子类（`canBecomeKeyWindow` 平时为 false，打字时才放开、`canBecomeMainWindow` 恒为 false），加 `.nonactivatingPanel`，再调私有 `_setPreventsActivation:`（只改 styleMask 不会通知窗口服务器，点一下仍会激活本应用）。真机确认：点面板按钮有响应，前台应用不变，键盘输入仍进会议软件；`sharingType = .none` 后窗口服务器报告 sharingState=0 |
| 签名证书 | 没有 Developer ID 就无法公证，用户首次打开被 Gatekeeper 拦 | 06 阶段前需要用户提供 Apple 开发者账号；开发期用自签名证书 |
| coreaudiod 卡住设备 | 麦克风打不开 | 已有检测（`MacCaptureFailure.DeviceStuck`），界面给出重启提示 |
| 回声阈值 | 耳机漏音时偶尔多一句 | Core 的阈值问题，与 Windows 一致，不在 Mac 工作范围内单独处理 |
| macOS 新版本行为变化 | 当前开发机是 macOS 27 | 发布前在 14.x / 15.x 上各验一次（需要用户的旧系统机器或虚拟机） |
