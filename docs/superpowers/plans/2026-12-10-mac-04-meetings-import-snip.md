# 苹果电脑版 04：开会检测、导入音视频、会中截图、开机自启、自动更新

设计见 `docs/superpowers/specs/2026-12-10-mac-app-design.md`。05（同传）先做完，这一阶段补齐剩下与 Windows 对不上的功能。

## 目标

- 会议软件挂断后自动结束本场记录（`FollowMeetingApps`），会议软件开始通话、会译没在记录时弹提醒（`MeetingDetectPrompt`），与 Windows 同一套 Core 逻辑（`MeetingEndWatch`、`MeetingStartWatch`）。
- 导入本地音视频（选文件、拖进窗口）和视频链接（B 站、YouTube 等），用本地模型识别成一场会议，可保留本地音频回听。
- 「截取画面」：会议记录页和实时面板都能截一块屏幕作为会议插图，开了 AI 识图就自动描述。
- 登录 Mac 后自动启动，在菜单栏待命。

## Step 1：开会检测

- Swift `hy_mic_users`（`HuiYiMacMeetings.swift`）：Core Audio 的进程对象（macOS 14.2+，`kAudioHardwarePropertyProcessObjectList`），列出 `kAudioProcessPropertyIsRunningInput` 为真的进程的 bundle ID（会译自己除外）。不需要任何权限。
- `MacMicUsers`（`HuiYi.Platform.Mac/Meetings/`）：bundle ID 前缀表 → 会议软件名（Zoom、Teams、腾讯会议、飞书、Lark、钉钉、Webex、Slack、Discord、Skype、微信），按前缀匹配，辅助进程（如 `com.electron.lark.helper`）也算。`InCall()` 与 Windows `MicUsers.InCall()` 同形。
- `MacPlatform.Apply` 设 `MeetingController.DefaultMeetingApps = MacMicUsers.InCall`：挂断自动结束由此生效。
- `App.axaml.cs`：每 3 秒在后台跑 `MeetingStartWatch.Tick`，命中就弹 `MeetingPromptWindow`（右上角、不抢焦点的浮动卡片，25 秒无操作自动消失，「暂不需要」/「开始记录」，绝不自动录）。
- 设置「会议」页加两个开关，文案沿用 Windows。

## Step 2：导入音视频

- Swift `hy_media_to_wav16k`（`HuiYiMacMedia.swift`）：`AVAssetReader` 读第一条音轨，直接输出 16 kHz 单声道 16 位 PCM 写成 WAV。视频（mp4、mov、m4v）也能读。
- `MacMediaDecoder`：AVFoundation → `afconvert` → FFmpeg（Homebrew / MacPorts 的路径也找，Finder 打开的 App 没有 shell 的 PATH）。mkv、webm、opus 等需要 FFmpeg，没装时提示 `brew install ffmpeg`。`MacFileSource`（`--feed` 也用它）改走同一条解码。
- `MacMediaImport.Recognize`：先解码一次，时长从 WAV 算，再交给 Core 的 `MediaImport.Recognize`（与 `WindowsMediaImport` 同形）。
- `MacVideoDownload`：用户自己装的 `yt-dlp`，否则下载一次 `yt-dlp_macos` 到 `Local/tools`，按发布页的 `SHA2-256SUMS` 校验。取最好的纯音轨原样保存（B 站、YouTube 一般是 m4a），所以不装 FFmpeg 也能导入大多数链接。B 站 412 重试、错误文案抽到 Core 的 `VideoLinkErrors`，Windows 的 `VideoDownload` 改为转调，行为不变。
- `MediaImportWindow`：照 Windows 一比一移植（拖放区、链接框、保留本地音频、进度、取消）。会议记录页的「导入音视频」按钮启用，导入后选中新会议。

## Step 3：会中截图

- 用系统自带的 `screencapture -i`：拖框选区、空格切换成窗口截图、Esc 取消，和 Mac 的截图习惯一致，不再自己画遮罩层。
- 权限是「屏幕与系统录音」：`CGPreflightScreenCaptureAccess` / `CGRequestScreenCaptureAccess`。第一次由系统弹窗询问；再拒绝时打开系统设置对应页，并提示开好后重新打开会译。
- `MacAppModel.Snip`：截图期间把自己的窗口收起，截完放回；时间点规则与 Windows 相同（直播中取会议已进行的秒数，否则取最后一句）。会议记录页「截取画面」按钮启用；实时面板标题栏随手记旁加截图按钮。

## Step 4：开机自启

- `MacLoginItem`：在 `~/Library/LaunchAgents/io.github.lingyichen.huiyi.login.plist` 写一个登录项，用 `/usr/bin/open -g -a <App> --args --background` 启动。走 LaunchServices，Info.plist 里的 `DOTNET_ROOT` 才生效；`--background` 让它只在菜单栏待命。`AssociatedBundleIdentifiers` 让系统设置「登录项」里显示会译自己的名字。
- 开关读登录项文件本身（用户也可能在系统设置里删掉）；每次启动时如果 App 挪了位置就更新路径。不是从 .app 运行（开发版）时开关置灰。

## Step 5：自动更新（2026-12-10 补做）

- 与 Windows 同一套：Velopack 1.2.161，`src/HuiYi/Updates.cs` 链接进 Mac 工程共用（只依赖 Velopack）；`Program.Main` 先跑 `VelopackApp.Build().Run()`。Mac 的「发现新版本」窗口、菜单栏菜单里的「发现新版本 / 重启并更新到」、设置「通用」页的「检查更新」都照 Windows 移植，启动 30 秒后检查、之后每 6 小时一次，退出时装好已下载的版本。
- 打包改用 `vpk pack`：每个架构一个通道（`osx-arm64` / `osx-x64`），`--plist` 用我们自己的 Info.plist（权限说明、bundle ID），`--packTitle HuiYi` 让包名仍是 `HuiYi.app`，签名仍用 HuiYi Release（vpk 默认开 hardened runtime，带 .NET 需要的默认 entitlements）。dmg 里放的是 vpk 生成的 app；更新清单和完整包随 Release 发布。
- **单文件发布**：`Contents/MacOS` 里的非 Mach-O 文件（.NET 的 dll、deps.json）签名存在扩展属性里，更新包（zip）带不过去，更新后整个包的签名就校验不过。改成 `PublishSingleFile`（原生库仍在旁边），`Contents/MacOS` 只剩 Mach-O；打包脚本发现非 Mach-O 文件直接失败。
- 不需要开发者账号和公证：系统只拦浏览器下载的文件（隔离标记），应用自己下载的更新没有这个标记。
- 验证：本机打 0.6.90、0.6.91 两版，`HUIYI_UPDATE_FEED=<目录>` 指向本地更新源，0.6.90 加 `--update-now` 启动：检查、下载、替换、重启成 0.6.91，`codesign --verify --deep --strict` 通过，证书指纹不变。

## 验证

- `dotnet test tests/HuiYi.Tests`：新增 `MacMicUsers` 匹配、`DefaultMeetingApps` 注册、解码成 16 kHz 单声道 WAV、链接校验、登录项 plist（`plutil -lint`）。
- `huiyi-cli import <文件|链接>`、`huiyi-cli micusers`：真机上 mp4（AVFoundation）、webm（FFmpeg）都识别出了正确的句子；麦克风被占用时进程列表能看到对应 bundle ID。
- 登录项：用同样内容的临时 launch agent `launchctl bootstrap` 一次，App 以 `--background` 启动，没开窗口。
