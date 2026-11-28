# 会译 Android 端实施计划（二）：P1 模型引导与线下会议核心闭环

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 打通安卓端核心线下会议闭环：首次启动下载校验本机模型 → 后台前台服务麦克风采集 → 深色实时面板（双语字幕、逐字稿/纪要切换、实时多人发言人区分与改名）→ 结束会议无缝切换后台处理完成全量 `MeetingRedo` 与 AI 纪要生成。

**Architecture:** 复用 `HuiYi.Core` 中的 `ModelStore`、`Recognizer`、`ListenEngine`、`Voiceprints`、`SpeakerTagger`、`MeetingController`、`MeetingRedo`、`NotesEngine`、`TranslationService`。Android 平台侧新增 `AndroidMicSource`（`AudioRecord` 16kHz PCM16）与 `MeetingForegroundService`（录制期用 `microphone` 前台服务 + `WakeLock`，停录立即释放麦克风并切换 `mediaProcessing`/`dataSync` 前台服务保护会后 `MeetingRedo` 与最终纪要不被 Android 15/16 锁屏掐断），前端由 `SetupActivity` 与 `LiveFragment` 承载。

**Tech Stack:** .NET 10 Android (API 36), `Android.Media.AudioRecord`, `Android.App.Service` (Foreground Service `microphone|dataSync|mediaProcessing`), `PowerManager.WakeLock`, AndroidX `RecyclerView`, `org.k2fsa.sherpa.onnx` 2.0.1。

**Spec:** [2026-11-28-android-app-design.md](file:///D:/codes/huiyi/docs/superpowers/specs/2026-11-28-android-app-design.md)

## Global Constraints

- 沿用计划（一）全部全局约束（包名 `io.github.lingyichen.huiyi`、色板、文案 5 语言同步、隐私边界、`session.json` 兼容、纯中文 Conventional Commits）。
- 模型永不内置于 APK，必须走 `ModelStore.Download` 下载并严格通过固定 SHA-256 校验（约 269 MB）。
- Android 端 `Recognizer` 与 `Voiceprints` 默认 `NumThreads = 2`，`ListenEngine` 局部识别刷新间隔默认 `800ms`。
- 停录后**必须立刻释放 `AudioRecord`**（使 Android 状态栏绿色麦克风指示灯立即熄灭），再由 `mediaProcessing`/`dataSync` 前台服务托管 `MeetingRedo` 与最终 `NotesEngine.Finish`。
- 仅在冷启动且无活跃录制/后处理时清理 `Paths.Recordings` 中残留的孤立 `.wav` 文件。

## Review Focus

- **用户拒绝录音权限或通知权限**：点击「开始会议」未获 `RECORD_AUDIO` 权限时必须弹出清晰说明并引导前往系统设置，不得崩溃或启动空前台服务（由 Task 2 & Task 3 验证）。
- **会议中来电或第三方通话抢占麦克风**：`AudioRecordingCallback.IsClientSilenced` 触发时必须在实时面板与通知栏给出“麦克风被系统静音”提示，恢复后自动消除（由 Task 2 覆盖）。
- **锁屏状态下点击通知栏「结束会议」**：必须先释放 `AudioRecord`、切换通知为后处理状态并完成 `MeetingRedo` + `Notes.Finish`，禁止直接 `StopSelf()` 导致进程被冻死（由 Task 2 实现并实测）。
- **模型下载中途切网/取消/重试**：`SetupActivity` 取消下载必须干净取消 `CancellationToken`，再次点击继续时复用已下载校验通过的 `.ok` 文件而不重复下载（由 Task 1 覆盖）。
- **低内存系统回调 `OnTrimMemory`**：录制中/后处理中/导入中收到内存警告时**绝对不能**释放正在使用的 ONNX 模型；仅在完全空闲态释放，下次开会无缝重新加载（由 Task 4 覆盖）。

---

## File Structure

- Create: `src/HuiYi.Android/UI/SetupActivity.cs` + `Resources/layout/activity_setup.xml` — 3 步首次引导向导（欢迎与隐私 → 模型下载校验 → 可选 AI 配置/直接开始）。
- Create: `src/HuiYi.Android/Platform/AndroidMicSource.cs` — `IAudioSource` 实现（`AudioRecord` 16kHz 单声道 + `AudioRecordingCallback.IsClientSilenced` 监听）。
- Create: `src/HuiYi.Android/Platform/MeetingForegroundService.cs` — 前台服务（管理录制期 `microphone`、通知栏快捷停止、后处理期 `mediaProcessing`/`dataSync` 切换、`PARTIAL_WAKE_LOCK` 以及供计划四复用的导入任务托管接口）。
- Create: `src/HuiYi.Android/UI/LiveFragment.cs` + `Resources/layout/fragment_live.xml` + `Resources/layout/item_live_line.xml` — 会议页签（未开会浅色准备态 + 开会中深色 `#1B1E2B` 实时面板、逐字稿/纪要双子页签、双语 `RecyclerView`、点击发言人胶囊改名、底部草稿条、静音超时提示）。
- Modify: `src/HuiYi.Android/Core/AndroidAppModel.cs` — 完整接入 `Recognizer(Models, threads: 2)`、`Voiceprints(Models, threads: 2)`、`ListenEngine(rec, Models, TimeSpan.FromMilliseconds(800))`、`MeetingController`、`StartListening`/`StopListening`、`RenameVoice`、`OnTrimMemory` 空闲卸载与孤立录音清理。
- Modify: `src/HuiYi.Android/MainActivity.cs` — 启动检查 `!Settings.OnboardingDone || !Models.Ready` 时拉起 `SetupActivity`；绑定 `LiveFragment`；通知权限（API 33+）与麦克风权限申请。
- Modify: `src/HuiYi.Core/Localization/Strings*.resx`（若新增少量安卓专属提示文案，同步 5 种语言并通过 `LocalizationTests`）。

---

### Task 1: 首次引导向导（`SetupActivity`）与模型下载校验

**Files:**
- Create: `src/HuiYi.Android/Resources/layout/activity_setup.xml`
- Create: `src/HuiYi.Android/UI/SetupActivity.cs`
- Modify: `src/HuiYi.Android/MainActivity.cs`
- Modify: `src/HuiYi.Android/AndroidManifest.xml`

**Interfaces:**
- Consumes: `HuiYiApplication.CurrentModel.Models` (`ModelStore.Ready`, `ModelStore.Download`, `ModelStore.TotalBytes`), `Settings.OnboardingDone`, `Providers.All`, `AiClient.Check`
- Produces:
  - `SetupActivity`：完成模型下载与 SHA-256 校验，保存 `Settings.OnboardingDone = true` 后返回 `MainActivity`

- [ ] **Step 1: 创建 `activity_setup.xml` 与 `SetupActivity.cs`（3 页步进式向导）**

  - 第 1 页（欢迎与隐私）：会译图标、`Brand.Name`、`Brand.Tagline`、隐私说明（识别与声纹全在本机完成，录音不上传）、「下一步」按钮。
  - 第 2 页（本机模型下载）：展示总大小（~269 MB）、进度条、已下载/总字节、`开始下载`/`取消`/`重试` 按钮；调用 `Models.Download(progress, cts.Token)`；若 `Models.Ready` 已为真则显示就绪并允许直接下一步。
  - 第 3 页（可选 AI 服务）：说明不接大模型也能正常用字幕/翻译/记录，提供快速选平台 + 填 API Key + 验证保存，或点「稍后设置，立即开始」直接完成引导（置 `Settings.OnboardingDone = true; Settings.Save();`）。

- [ ] **Step 2: 在 `MainActivity.OnCreate` 接入首次引导跳转**

  - 若 `!Model.Settings.OnboardingDone || !Model.Models.Ready`，启动 `SetupActivity` 并在返回后刷新界面状态。

- [ ] **Step 3: 模拟器实测验证模型下载、取消续传与 SHA-256 校验**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
adb shell am start -n io.github.lingyichen.huiyi/.MainActivity
```
Expected: 首次启动自动进入 `SetupActivity`，完整下载 `sense-voice/model.int8.onnx`、`tokens.txt`、`silero_vad.onnx`、`3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx` 到 `NoBackupFilesDir/HuiYi/models` 并生成 `.ok` 文件；点「稍后设置」进入主界面后重启不再弹出向导。

- [ ] **Step 4: 提交**

```powershell
git add src/HuiYi.Android
git commit -m "feat: 实现安卓端首次引导向导与离线模型下载校验"
```

---

### Task 2: `AndroidMicSource` 与双阶段 `MeetingForegroundService`

**Files:**
- Create: `src/HuiYi.Android/Platform/AndroidMicSource.cs`
- Create: `src/HuiYi.Android/Platform/MeetingForegroundService.cs`
- Modify: `src/HuiYi.Android/AndroidManifest.xml`

**Interfaces:**
- Consumes: `IAudioSource`, `Recognizer.SampleRate` (`16000`), `AndroidAppModel`
- Produces:
  - `public sealed class AndroidMicSource : IAudioSource` — 额外公开 `public event Action<bool>? SilencedChanged;`
  - `public sealed class MeetingForegroundService : Android.App.Service`
    - `public static void StartRecording(Context context)`
    - `public static void RequestStopRecording(Context context)`
    - `public static void RunBackgroundTask(Context context, string title, Func<IProgress<double>, CancellationToken, Task> work, Action? onCancel = null)`（供会后处理与计划四本地音视频导入复用）
    - `public static bool IsBusy { get; }`

- [ ] **Step 1: 实现 `AndroidMicSource`**

  - `Start()` 构建 `AudioRecord`（`16000 Hz`、`ChannelIn.Mono`、`Encoding.Pcm16bit`，buffer 取 `Math.Max(minBuf * 2, 1600 * 2 * 4)`），优先 `AudioSource.VoiceRecognition`，初始化失败则降级 `AudioSource.Mic`。
  - API 29+ 通过 `AudioManager.RegisterAudioRecordingCallback` 监听 `IsClientSilenced` 并触发 `SilencedChanged`。
  - 独立采集线程每读 1600 个 `short`（100ms）归一化 `/ 32768f` 为 `float[]` 触发 `Samples`；`Stop()`/`Dispose()` 立即停录并释放 `AudioRecord` 与回调。

- [ ] **Step 2: 实现 `MeetingForegroundService`（录制 → 后处理无缝切换）**

  - 创建低打扰通知渠道 `huiyi_meeting_channel`（`NotificationImportance.Low`）。
  - 收到 `ActionStartRecording`：调用 `StartForeground(NotificationId, notif, ForegroundService.TypeMicrophone)`，获取 `PARTIAL_WAKE_LOCK`，启动 `AndroidAppModel.StartListeningInternal(new SteadySource(mic))`；每秒更新通知时长；提供通知栏「结束会议」`PendingIntent`（`ActionStopRecording`）。
  - 收到 `ActionStopRecording`：
    1. 立即执行 `Meeting.Stop()`（立刻释放 `AudioRecord`，关闭系统绿点）。
    2. 检查是否有后台 `MeetingRedo` 或 `NotesEngine` 收尾任务进行中；若有，立即调用 `StartForeground(NotificationId, postNotif, PostProcessFgsType)`（API 35+ 用 `ForegroundService.TypeMediaProcessing`，API 29–34 用 `ForegroundService.TypeDataSync`）更新通知为「正在校对发言人与生成纪要…」，等待后处理全部完成后释放 `WakeLock` 并 `StopSelf()`。
  - 实现 `RunBackgroundTask` 入口，使用同样的 `PostProcessFgsType` 显示进度条与「取消」按钮，为计划四本地音视频导入做好托管底座。

- [ ] **Step 3: 注册 Service 并验证前台服务编译与通知行为**

Run: `dotnet build src/HuiYi.Android/HuiYi.Android.csproj -f net10.0-android -p:RuntimeIdentifier=android-x64`
Expected: 0 错误；在 `AndroidManifest.xml` 中 `MeetingForegroundService` 明确声明 `android:foregroundServiceType="microphone|dataSync|mediaProcessing"` 且 `android:exported="false"`。

- [ ] **Step 4: 提交**

```powershell
git add src/HuiYi.Android/Platform src/HuiYi.Android/AndroidManifest.xml
git commit -m "feat: 实现安卓麦克风采集与录制后处理双阶段前台服务"
```

---

### Task 3: `AndroidAppModel` 完整引擎编排与空闲内存回收

**Files:**
- Modify: `src/HuiYi.Core/MeetingController.cs`（暴露只读状态 `bool IsRedoing { get; }` 或 `Task RedoIdle` 供前台服务精准等待会后校对完成）
- Modify: `src/HuiYi.Core/Notes.cs`（暴露 `Task WaitIdleAsync()` 或 `bool IsBusy` 供前台服务等待最终纪要写完）
- Modify: `src/HuiYi.Android/Core/AndroidAppModel.cs`
- Modify: `src/HuiYi.Android/HuiYiApplication.cs`
- Test: `tests/HuiYi.Tests/CrossPlatformCoreTests.cs`

**Interfaces:**
- Consumes: `MeetingController`、`NotesEngine`、`AndroidMicSource`、`MeetingForegroundService`
- Produces:
  - `MeetingController.WaitPostProcessAsync(CancellationToken ct = default)`（等待当前场次 `MeetingRedo` 队列结束）
  - `NotesEngine.WaitIdleAsync(CancellationToken ct = default)`（等待当前最终纪要生成结束）
  - `AndroidAppModel.EnsureEnginesAsync()`、`AndroidAppModel.StartMeeting(Context)`、`AndroidAppModel.StopMeeting(Context)`、`AndroidAppModel.RenameVoice(string sessionId, int voice, string name)`、`AndroidAppModel.CorrectMeeting(string sessionId, string heard, string right)`、`AndroidAppModel.ReleaseIdleModels()`、`AndroidAppModel.WaitAllPostProcessingAsync()`

- [ ] **Step 1: 为 `MeetingController` 和 `NotesEngine` 的后处理等待能力写单测**

在 `tests/HuiYi.Tests/CrossPlatformCoreTests.cs` 增加断言：`MeetingController.WaitPostProcessAsync()` 在无 Redo 时立即完成；触发 Redo 时阻塞至 Redo 回调结束并触发 `Redone` 后返回。

- [ ] **Step 2: 运行测试确认失败后实现等待信号与 `AndroidAppModel` 全量接线**

  - `MeetingController` 用 `TaskCompletionSource` / `SemaphoreSlim` 追踪正在运行的 `RedoSpeakers`，提供 `WaitPostProcessAsync()`。
  - `NotesEngine` 追踪进行中的生成任务，提供 `WaitIdleAsync()`。
  - `AndroidAppModel.Load()` 使用 `new Recognizer(Models, threads: 2)`、`new Voiceprints(Models, threads: 2)`、`new ListenEngine(rec, Models, TimeSpan.FromMilliseconds(800))`；连接 `Glossary.FixWithDetails`、`CheckLine`、`TurnFinder`、`SpeakerTagger`、`SpeakerNamer`、`MeetingRedo`。
  - `AndroidAppModel.ReleaseIdleModels()`：仅在 `!IsListening && !MeetingForegroundService.IsBusy` 时在锁内释放 `Recognizer` 与 `Voiceprints` 并置空，供 `HuiYiApplication.OnTrimMemory(TrimMemory.RunningLow / UiHidden)` 调用。
  - 冷启动时仅在 `!MeetingForegroundService.IsBusy` 时清理 `Paths.Recordings` 中的历史孤立 `.wav`。

- [ ] **Step 3: 运行核心单测与 Android 编译**

Run:
```powershell
dotnet test tests/HuiYi.Tests
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -f net10.0-android -p:RuntimeIdentifier=android-x64
```
Expected: 全部 PASS，0 错误。

- [ ] **Step 4: 提交**

```powershell
git add src/HuiYi.Core/MeetingController.cs src/HuiYi.Core/Notes.cs src/HuiYi.Android/Core/AndroidAppModel.cs src/HuiYi.Android/HuiYiApplication.cs tests/HuiYi.Tests/CrossPlatformCoreTests.cs
git commit -m "feat: 完成安卓端引擎协调与后处理等待及空闲内存回收"
```

---

### Task 4: `LiveFragment` 实时会议面板与 `HuiYi_API36` 端到端实测

**Files:**
- Create: `src/HuiYi.Android/Resources/layout/fragment_live.xml`
- Create: `src/HuiYi.Android/Resources/layout/item_live_line.xml`
- Create: `src/HuiYi.Android/UI/LiveFragment.cs`
- Modify: `src/HuiYi.Android/MainActivity.cs`

**Interfaces:**
- Consumes: `AndroidAppModel` 事件（`StateChanged`、`Subtitle`、`LineChanged`、`NotesChanged`、`Toast`、`EndPending`、`MicSilencedChanged`）、`MeetingForegroundService`
- Produces:
  - 完整的 Tab 1「会议」交互（准备态 + 深色实时面板态）

- [ ] **Step 1: 构建准备态与深色实时面板态布局及 `LiveFragment`**

  - **准备态**（浅底 `#F5F6FA`）：当前默认纪要模板下拉选择、实时翻译开关、模型就绪状态卡片（缺失时提供跳转下载按钮）、醒目大按钮「开始会议」（`#4F5BD5`，点击先查 `RECORD_AUDIO` 与 API 33+ `POST_NOTIFICATIONS` 权限，再启动 `MeetingForegroundService.StartRecording`）。
  - **开会中态**（深底 `#1B1E2B`，状态栏切深色适配）：
    - 顶栏：绿色呼吸点（`#22B07D`）+ 实时计时 + 麦克风被静音告警徽标 + 翻译开关 + 「结束」按钮。
    - 子页签：「逐字稿」 / 「纪要」。
    - 逐字稿区：`RecyclerView` 展示当前 `Session.Lines`，每行显示真实钟点、可点击改名/合并的发言人彩色胶囊、原文（词库纠错片段标虚线下划线）、译文；接近底部时自动跟随滚动。
    - 纪要区：展示 `NotesEngine` 实时产出的摘要、议题、结论、待办（未配 AI 时给出轻量提示引导去设置）。
    - 底部草稿条：展示 `Subtitle.Partial` 与 `Subtitle.PartialTranslation`。
    - 监听 `EndPending`：静音超时触发底部横幅/弹窗，提供「继续记录」（`KeepGoing()`）和「立即结束」（`StopMeeting()`）。

- [ ] **Step 2: 在 `HuiYi_API36` 模拟器执行完整 P1 端到端实测**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
adb shell am start -n io.github.lingyichen.huiyi/.MainActivity
```
验证项：
1. 点击「开始会议」→ 弹出权限授权 → 进入深色实时面板，下拉通知栏可见录制时长与「结束会议」按钮；
2. 息屏/切后台保持录制不中断，确认 `recordings/<id>.wav` 与 `Sessions/<id>/session.json` 实时落盘；
3. 开启翻译源后说话或通过音频喂入验证实时原文、实时译文、发言人标签与点击改名生效；
4. 点击通知栏「结束会议」→ 麦克风立即释放 → 通知切换后处理状态 → 完成后自动消失，检查 `debug.log` 不含任何逐字稿/译文。

- [ ] **Step 3: 提交**

```powershell
git add src/HuiYi.Android
git commit -m "feat: 实现安卓端实时会议面板与双语字幕及发言人实时改名"
```
