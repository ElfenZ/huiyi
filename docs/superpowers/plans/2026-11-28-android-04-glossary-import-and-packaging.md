# 会译 Android 端实施计划（四）：P4 词库管理、本地音视频导入与打包验收

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 补齐安卓端词库完整管理、本地音视频文件离线转写导入、本地 APK 打包脚本（含 16 KB 页对齐检查）与文档更新，完成 Windows + Android 全量端到端回归验收。

**Architecture:** 词库 UI 复用 `HuiYi.Core.Glossary`（含内嵌 `pinyin.txt` 同音/近音纠错、模板作用域、TSV 导入导出与 `GlossaryAiCheck`）；本地音视频导入新增 `AndroidMediaDecoder`（`MediaExtractor` + `MediaCodec` + `Resampler` 输出 `IAudioSource`），接入 `MediaImport.Recognize` 并托管在 `MeetingForegroundService` 后台 `mediaProcessing`/`dataSync` 通道以保证长音频切后台不中断。

**Tech Stack:** .NET 10 Android (API 36), `Android.Media.MediaExtractor`, `Android.Media.MediaCodec`, `HuiYi.Core` (`Glossary`, `MediaImport`, `Resampler`), PowerShell 打包脚本。

**Spec:** [2026-11-28-android-app-design.md](file:///D:/codes/huiyi/docs/superpowers/specs/2026-11-28-android-app-design.md)

## Global Constraints

- 沿用前 3 份计划全部全局约束（包名 `io.github.lingyichen.huiyi`、色板、5 语言 `.resx` 同步、隐私边界、纯中文 Conventional Commits）。
- 词库导入导出严格兼容桌面端 TSV 格式（`正确写法<TAB>常被听成|…<TAB>译法<TAB>说明`），便于团队跨端共用。
- 本地音视频导入无需播放文件、必须支持随时取消、完成后保存到「未分组」且支持发言人区分/纪要/导出。
- 必须保持 `README.md` 与用户可见变更同步（遵循 `AGENTS.md`）。

## Review Focus

- **高采样率/立体声/含视频轨的 MP4/M4A/OPUS 文件**：`AndroidMediaDecoder` 必须仅选择第一个 `audio/*` 轨道、正确处理 `MediaCodec` 输出格式变化（`InfoOutputFormatChanged` 获取实际通道数与采样率）再喂给 `Resampler`，防止音调变快/变慢或声道混叠（由 Task 2 覆盖并实测）。
- **无音轨的视频或损坏媒体文件**：`AndroidMediaDecoder` 必须抛出清晰中文异常（`文件没有可识别的音轨`）并确保释放 `MediaExtractor`、`MediaCodec` 与 `ParcelFileDescriptor` 不泄漏句柄（由 Task 2 覆盖）。
- **正在录音时点击「导入音视频」**：为避免与实时会议争抢 ONNX 识别器与 `MeetingForegroundService`，录音中点击导入必须友好提示“请先结束当前会议再导入音视频”，禁止并发崩溃（由 Task 2 覆盖）。
- **词库 TSV 含 BOM、CRLF、空行或非法列数**：复用 `Glossary` 导入逻辑并安全处理 UTF-8 流，不破坏已有词条（由 Task 1 覆盖）。
- **Release APK 的 16 KB ELF 页对齐与双 ABI 产物**：`scripts/package-android.ps1` 产出 `arm64-v8a` Release APK 后必须自动校验内含 `.so` 的对齐属性与签名/体积，同时保留 `HuiYi.sln` Windows 全量构建与单测绿灯（由 Task 3 覆盖）。

---

## File Structure

- Create: `src/HuiYi.Android/Resources/layout/activity_glossary.xml` + `Resources/layout/item_glossary_term.xml`
- Create: `src/HuiYi.Android/UI/GlossaryActivity.cs` — 完整词库管理页（分组筛选、模板作用域设置、增删改词条、试一试测试框、TSV 导入导出、词库总开关与 AI 疑似纠错开关）。
- Modify: `src/HuiYi.Android/UI/SettingsFragment.cs` — 接通词库入口跳转 `GlossaryActivity`。
- Create: `src/HuiYi.Android/Platform/AndroidMediaDecoder.cs` — 基于 `MediaExtractor` + `MediaCodec` + `Resampler` 的 `IAudioSource` 与时长读取器。
- Modify: `src/HuiYi.Android/UI/RecordsFragment.cs` — 接通顶栏「导入音视频」入口（SAF 选 `audio/*` 与 `video/*`，托管至 `MeetingForegroundService.RunBackgroundTask`，显示进度弹窗与取消按钮，导入完毕自动刷新列表并可直达详情页）。
- Modify: `src/HuiYi.Android/AndroidManifest.xml` — 注册 `GlossaryActivity`。
- Create: `scripts/package-android.ps1` — 本地一键构建安卓 `arm64-v8a` Release APK 与 `x86_64` 调试 APK 并输出到 `artifacts/`。
- Modify: `README.md` — 补充安卓端定位、支持能力、客观边界与本地构建说明。

---

### Task 1: `GlossaryActivity` 完整词库管理与详情页双向联动

**Files:**
- Create: `src/HuiYi.Android/Resources/layout/activity_glossary.xml`
- Create: `src/HuiYi.Android/Resources/layout/item_glossary_term.xml`
- Create: `src/HuiYi.Android/UI/GlossaryActivity.cs`
- Modify: `src/HuiYi.Android/UI/SettingsFragment.cs`
- Modify: `src/HuiYi.Android/AndroidManifest.xml`

**Interfaces:**
- Consumes: `Glossary`（`Terms` / `Groups` / `Save` / `Learn` / `Remove` / `TemplatesOf` / `SetTemplates` / `FixWithDetails` / `Export` / `Import`）、`GlossaryTerm`、`AndroidAppModel.Templates`、`AndroidExportHelper`
- Produces:
  - `GlossaryActivity`（完整词库管理页，与计划三 `SessionDetailActivity` 的「改正并加入词库」和术语「加入词库」共享同一持久化 `Glossary` 实例）

- [ ] **Step 1: 实现 `GlossaryActivity`**

  - 顶栏开关：词库纠错开关（`Settings.GlossaryOn`）、AI 疑似纠错开关（`Settings.GlossaryAiCheck`）、菜单（导入 TSV via SAF、导出 TSV via `AndroidExportHelper`）。
  - 分组筛选芯片栏（全部 / 通用 / 自定义分组），长按或点设置图标为指定分组配置模板作用域（`Glossary.SetTemplates`，多选 `Model.Templates`）。
  - 词条列表（`RecyclerView`）+ 悬浮「＋」按钮：新增/编辑弹窗支持正确写法、常被听成（多分隔符解析 `GlossaryTerm.ParseList`）、译法（`GlossaryTerm.ParseTranslations`）、分组、说明、仅精确匹配开关、启用开关。
  - 底部折叠/可展开「试一试」验证卡片：输入任意句子，实时调用 `Glossary.FixWithDetails` 显示改后结果与命中词条明细。

- [ ] **Step 2: 接通 `SettingsFragment` 入口并在模拟器验证全流程**

Run: `dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64`
Expected: 0 错误；在模拟器可新增词条、用「试一试」命中同音替换、导入导出 TSV、从会议详情长按纠错入库并批量修正当前会议。

- [ ] **Step 3: 提交**

```powershell
git add src/HuiYi.Android
git commit -m "feat: 实现安卓端词库管理与试一试及文件导入导出"
```

---

### Task 2: `AndroidMediaDecoder` 与本地音视频离线导入

**Files:**
- Create: `src/HuiYi.Android/Platform/AndroidMediaDecoder.cs`
- Modify: `src/HuiYi.Android/UI/RecordsFragment.cs`

**Interfaces:**
- Consumes: `MediaImport.Recognize(title, duration, source, recognizer, models, distinguishVoices, progress, token)`、`IFiniteAudioSource`、`Resampler`、`MeetingForegroundService.RunBackgroundTask`、`AndroidAppModel.EnsureEnginesAsync`、`SessionStore.Import`
- Produces:
  - `public sealed class AndroidMediaDecoder`：`public static (string Title, double Duration, IFiniteAudioSource Source) Open(Context context, Android.Net.Uri uri)`

- [ ] **Step 1: 实现 `AndroidMediaDecoder`（`MediaExtractor` + `MediaCodec` + `Resampler`）**

  - 通过 `ContentResolver.Query` 读取 `OpenableColumns.DisplayName` 去除后缀作为默认标题；`OpenFileDescriptor(uri, "r")` 交给 `MediaExtractor.SetDataSource(fd.FileDescriptor)`。
  - 遍历轨道选第一个 `mime.StartsWith("audio/")`；找不到轨道或 `KEY_DURATION <= 0` 时释放资源并抛 `InvalidOperationException(L.T("文件没有可识别的音轨"))`。
  - 实现内部 `AndroidMediaFileSource : IAudioSource`（`CanWait => true`）：后台线程循环喂给 `MediaCodec` 并在输出侧处理 `MediaCodec.InfoOutputFormatChanged`（读取真实 `SampleRate` 与 `ChannelCount` 重建 `Resampler`），将 PCM16 输出转单声道 `float[]` 经 `Resampler.Process` 推送 `Samples`；结尾补 2 秒静音触发尾句结束并派发 `Finished`；`Stop()`/`Dispose()` 干净释放 `MediaCodec`、`MediaExtractor`、`ParcelFileDescriptor`。

- [ ] **Step 2: 在 `RecordsFragment` 接通「导入音视频」入口并托管到前台服务**

  - 若 `Model.IsListening || MeetingForegroundService.IsBusy`，提示先结束当前任务。
  - 检查 `EnsureEnginesAsync()` 就绪后，通过 SAF（`Intent.ActionOpenDocument`，MIME `audio/*` 与 `video/*`）选择文件；调用 `MeetingForegroundService.RunBackgroundTask` 驱动 `MediaImport.Recognize` 并展示实时百分比进度弹窗 + 「取消」按钮；完成后调用 `Store.Import(session)` 并提示/跳转 `SessionDetailActivity`。

- [ ] **Step 3: 在 `HuiYi_API36` 模拟器用真实音频文件实测导入**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
# 推一段测试 wav/mp3/mp4 音频到模拟器 /sdcard/Download/ 后在 App 内点击「导入音视频」验证
adb push <test-clip> /sdcard/Download/test-meeting.wav
```
Expected: 进度条平滑推进至 100%，未分组出现对应会议记录，逐字稿内容准确且自动分配发言人，中途点取消可立即中止不留脏记录。

- [ ] **Step 4: 提交**

```powershell
git add src/HuiYi.Android/Platform/AndroidMediaDecoder.cs src/HuiYi.Android/UI/RecordsFragment.cs
git commit -m "feat: 实现安卓端本地音视频解码与离线导入转写"
```

---

### Task 3: 本地打包脚本、文档同步与双端全量验收

**Files:**
- Create: `scripts/package-android.ps1`
- Modify: `README.md`

**Interfaces:**
- Consumes: `src/HuiYi.Android/HuiYi.Android.csproj`、`HuiYi.sln`、`tests/HuiYi.Tests`
- Produces:
  - `artifacts/HuiYi-Android-arm64.apk`（真机发布包）与 `artifacts/HuiYi-Android-x64.apk`（模拟器测试包）

- [ ] **Step 1: 编写 `scripts/package-android.ps1` 与更新 `README.md`**

  - `scripts/package-android.ps1`：分别以 `-c Release -p:AndroidPackageFormat=apk -p:RuntimeIdentifier=android-arm64` 和 `android-x64` 发布 APK，复制到 `artifacts/`，并检查 `lib/arm64-v8a/libonnxruntime.so` 与 `libsherpa-onnx-c-api.so` 存在（及验证 zip 对齐/16 KB 页对齐状态）。
  - `README.md`：新增「Android 端」小节，说明定位（线下会议录音、本机识别与分人、AI 纪要、词库、本地音视频导入、与桌面端 `session.json` 互通）、系统级限制（不支持线上会议内录与同声传译）以及开发构建命令。

- [ ] **Step 2: 执行双端全量回归验证**

Run:
```powershell
dotnet build HuiYi.sln
dotnet test tests/HuiYi.Tests
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/package-android.ps1
```
Expected:
- Windows `HuiYi.sln` 编译 0 错误；
- `tests/HuiYi.Tests` 全部现有 + 新增跨平台测试 100% PASS（含 `LocalizationTests`）；
- `artifacts/HuiYi-Android-arm64.apk` 与 `artifacts/HuiYi-Android-x64.apk` 成功产出且可在 `HuiYi_API36` 模拟器安装运行；
- 最终检查 `git status` 干净，无敏感文件或临时构建产物入库。

- [ ] **Step 3: 提交**

```powershell
git add scripts/package-android.ps1 README.md
git commit -m "build: 添加安卓端本地打包脚本并更新说明文档"
```
