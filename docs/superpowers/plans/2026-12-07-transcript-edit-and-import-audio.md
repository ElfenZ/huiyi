# Issue #21：逐字稿单句编辑与音视频导入保留音频回听实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 Windows 与 Android 双端实现逐字稿单句编辑/删除，以及导入本地/网络音视频时自动保存本机音频以支持点击逐字稿定位回听。

**Architecture:** 在 `HuiYi.Core` 中扩展 `SessionStore`（单句文本更新与删除）和 `MediaImport.Recognize`（识别流式旁路写 WAV 确保时间轴 1:1 对齐）；在 Windows 端串联 `MediaImportWindow` + `WindowsAudioArchive` 压缩归档 `audio.m4a`，并为 `MainWindow` 逐字稿行添加 `▶` 回听提示与 `LineEditWindow` 编辑/删除交互；在 Android 端串联 `RecordsFragment` 音视频导入留存音频与 `SessionDetailActivity` 逐字稿编辑/删除对话框，最后统一补齐 5 语种 `.resx` 与 `README.md`。

**Tech Stack:** .NET 8 / WPF / .NET 10 Android / NAudio / Media Foundation / xUnit。

**Spec:** `docs/superpowers/specs/2026-12-07-transcript-edit-and-import-audio-design.md`

## Global Constraints

- `session.json` 必须保持与 Cicada 兼容格式（camelCase，无多余破坏字段）。
- 本地留存音频永不参与云同步，且取消/失败时不得在磁盘遗留临时 WAV 文件。
- `debug.log` 绝不记录逐字稿文本、译文或私有文件路径。
- 所有新增 UI 文案必须走 `HuiYi.Localization.L`、`{local:Loc}` / `UiText.Set`，同步补齐 5 份 `.resx`（`zh-CN`、`zh-TW`、`en`、`ja`、`ko`）。
- 提交信息遵循 Conventional Commits，且冒号后主题**完全使用中文、不混英文**。

## Review Focus

1. **导入取消/异常后的临时文件清理**：无论是 Windows 还是 Android，在 `MediaImport.Recognize` 中途取消或抛出异常时，必须先释放 `Pcm16WavWriter` 再删除临时 WAV 文件，避免句柄占用导致清理失败或残留大文件。
2. **编辑原文后清除过期的词库高亮区间 `Fixes`**：`LineFix` 记录的是旧原文字符范围/词，编辑 `Src` 后若不清空 `Fixes`，会导致高亮错位甚至索引越界；编辑文本为空白时必须拒绝保存（或提示改用删除）。
3. **删除最后一句或正在搜索高亮的句子**：删除逐字稿后需正确持久化并刷新详情、搜索计数与发言人汇总，不因空列表或失效行 ID 崩溃。
4. **Windows 导入压缩后 `HasAudio` 一致性**：`CompressToLocalArchive` 成功才将 `HasAudio` 设为 `true`，若压缩失败仅记脱敏日志并保持 `HasAudio = false`，不影响已识别逐字稿的导入成功。
5. **Android `MediaPlayer` 生命周期与详情刷新**：导入新音频后点逐字稿定位回听、或编辑/删除逐字稿后，均需保持音频播放条正常且不泄漏 `AlertDialog` / `MediaPlayer`。

---

### Task 1: 核心层逐字稿编辑/删除与导入旁路录存 WAV（`HuiYi.Core`）

**Files:**
- Modify: `src/HuiYi.Core/Sessions.cs`（新增 `UpdateLineText`、`DeleteLine`）
- Modify: `src/HuiYi.Core/Speech/MediaImport.cs`（为 `Recognize` 增加可选 `string? saveAudioWavPath = null` 参数）
- Test: `tests/HuiYi.Tests/TranscriptEditAndImportAudioTests.cs`

**Interfaces:**
- Produces:
  - `SessionStore.UpdateLineText(string id, string lineId, string src, string? dst = null)` -> `bool`（拒绝空白 `src`；若原文或译文有实际变更则更新 `line.Src`、当 `dst != null` 时更新 `line.Dst`（空白则置 `null`）、原文改变时将 `line.Fixes = null`、持久化 `SaveNow(id)` 并返回 `true`）
  - `SessionStore.DeleteLine(string id, string lineId)` -> `bool`（删除匹配 `lineId` 的行、`SaveNow(id)` 并返回 `true`）
  - `MediaImport.Recognize(..., string? saveAudioWavPath = null)`：当 `saveAudioWavPath` 非空时通过 `Pcm16WavWriter(saveAudioWavPath, 16000)` 同步写入 `engine.Audio` 流出的样本，且在 `finally` 中安全释放 writer；若识别失败或被取消则在释放后自动删除未完成的 `saveAudioWavPath`。

- [ ] **Step 1: 编写失败测试** in `tests/HuiYi.Tests/TranscriptEditAndImportAudioTests.cs`
  - `UpdateLineTextPersistsChangesClearsStaleFixesAndRejectsBlankSrc`
  - `DeleteLineRemovesTargetLineAndPersists`
  - `MediaImportRecognizeWritesAlignedWavWhenRequestedAndCleansUpOnFailure`（验证写入合法 16 kHz mono PCM16 WAV 及取消/失败时自动清理临时 WAV）
- [ ] **Step 2: 运行测试确认 RED**
  Run: `dotnet test tests/HuiYi.Tests --filter FullyQualifiedName~TranscriptEditAndImportAudioTests`
- [ ] **Step 3: 实现 `Sessions.cs` 与 `MediaImport.cs`**
- [ ] **Step 4: 运行全量单元测试确认 GREEN**
  Run: `dotnet test tests/HuiYi.Tests -c Release --nologo`
- [ ] **Step 5: 提交 Task 1**
  `feat: 核心层支持逐字稿单句编辑删除与导入音轨旁路留存`

---

### Task 2: Windows 导入音视频保留本机音频与逐字稿回听标识（`HuiYi.Platform.Windows` + `HuiYi`）

**Files:**
- Modify: `src/HuiYi.Platform.Windows/Speech/WindowsMediaImport.cs`（透传可选 `string? saveAudioWavPath = null`）
- Modify: `src/HuiYi/MediaImportWindow.cs`（新增默认勾选的「保留本地音频，支持点击逐字稿回听」复选框；导入后压缩归档为 `audio.m4a` 并 `SetHasAudio(id, true)`，取消/失败清理临时文件）
- Modify: `src/HuiYi/MainWindow.xaml`、`src/HuiYi/MainWindow.xaml.cs`、`src/HuiYi/ViewModels.cs`（若 `LineVM` 在此文件：为有本机音频的逐字稿行在时间戳旁显示清晰 `▶` 回听图标，点击即定位播报；在「导入失败/保留音频失败」时保证导入本身仍成功）

**Interfaces:**
- Consumes: `MediaImport.Recognize(..., saveAudioWavPath)`, `WindowsAudioArchive.CompressToLocalArchive`, `SessionStore.SetHasAudio`
- Produces: Windows 导入本地音视频与网络视频链接均可保留压缩本机音频并在会议记录逐字稿中清晰展示 `▶` 回听入口。

- [ ] **Step 1: 扩展 `WindowsMediaImport.Recognize` 透传 `saveAudioWavPath`**
- [ ] **Step 2: 更新 `MediaImportWindow.cs` 添加「保留本地音频」勾选框与压缩归档流程**
- [ ] **Step 3: 更新 `MainWindow.xaml` / `MainWindow.xaml.cs`（及 `LineVM`）在有本地音频时展示清晰 `▶` 回听图标**
- [ ] **Step 4: 验证构建与测试**
  Run: `dotnet build HuiYi.sln -c Release --nologo; dotnet test tests/HuiYi.Tests -c Release --nologo`
- [ ] **Step 5: 提交 Task 2**
  `feat: 桌面端导入音视频支持保留本机压缩音频并优化逐字稿回听入口`

---

### Task 3: Windows 逐字稿单句编辑与删除界面（`HuiYi`）

**Files:**
- Create: `src/HuiYi/LineEditWindow.cs`（紧凑模态编辑窗口，支持编辑原文、可选译文、`Ctrl+Enter` 保存、`Esc` 取消、删除此句确认）
- Modify: `src/HuiYi/AppModel.cs`（新增 `UpdateLineText`、`DeleteLine` 封装并触发 `LineChanged` / `Sync.RequestAutoSync`）
- Modify: `src/HuiYi/MainWindow.xaml`、`src/HuiYi/MainWindow.xaml.cs`（逐字稿行悬停显示 `✎` 编辑按钮；原文右键菜单新增「编辑此句」「删除此句」；保存/删除后即时刷新详情与搜索状态）

**Interfaces:**
- Consumes: `SessionStore.UpdateLineText`, `SessionStore.DeleteLine`
- Produces: Windows 端完整的逐字稿单句编辑与删除体验。

- [ ] **Step 1: 创建 `src/HuiYi/LineEditWindow.cs`**
- [ ] **Step 2: 在 `AppModel.cs` 新增 `UpdateLineText` 与 `DeleteLine`**
- [ ] **Step 3: 在 `MainWindow.xaml` 与 `MainWindow.xaml.cs` 接入 `✎` 悬停按钮与右键菜单**
- [ ] **Step 4: 验证构建、测试与离屏 UI 截图**
  Run:
  ```powershell
  dotnet build HuiYi.sln -c Release --nologo
  dotnet test tests/HuiYi.Tests -c Release --nologo
  dotnet run --project src/HuiYi -- --snapshot C:\Users\23290\.gemini\antigravity-cli\brain\55f9a932-78e1-4524-aeab-24823ae40ead\scratch\snap-issue21
  ```
- [ ] **Step 5: 提交 Task 3**
  `feat: 桌面端会议记录支持编辑单句逐字稿与删除误识别句子`

---

### Task 4: Android 端导入音频留存、逐字稿编辑删除、5 语种本地化与 README

**Files:**
- Modify: `src/HuiYi.Android/Core/AndroidAppModel.cs`（新增 `UpdateLineText`、`DeleteLine` 并触发同步）
- Modify: `src/HuiYi.Android/UI/RecordsFragment.cs`（导入音视频时通过 `saveAudioWavPath` 留存本机 `audio.wav` 并 `SetHasAudio(importedId, true)`，取消/失败清理临时文件）
- Modify: `src/HuiYi.Android/UI/SessionDetailActivity.cs`（逐字稿每句新增编辑入口与长按菜单，弹出编辑原文/译文与删除对话框）
- Modify: `src/HuiYi.Core/Localization/Strings.resx`, `Strings.zh-TW.resx`, `Strings.en.resx`, `Strings.ja.resx`, `Strings.ko.resx`（补齐 Tasks 2–4 所有新增文案）
- Modify: `README.md`（补充逐字稿编辑与导入音视频保留音频点句回听说明）

**Interfaces:**
- Consumes: `SessionStore.UpdateLineText`, `SessionStore.DeleteLine`, `MediaImport.Recognize(..., saveAudioWavPath)`
- Produces: 双端完整对齐的逐字稿编辑/删除 + 导入音频回听功能与 5 语种本地化。

- [ ] **Step 1: 更新 `AndroidAppModel.cs` 与 `RecordsFragment.cs`（导入音频留存）**
- [ ] **Step 2: 更新 `SessionDetailActivity.cs`（逐字稿编辑/删除对话框与列表刷新）**
- [ ] **Step 3: 同步补齐 5 份 `.resx` 文件并更新 `README.md`**
- [ ] **Step 4: 全量构建与测试验证（Windows Release + 单元测试 + Android arm64）**
  Run:
  ```powershell
  dotnet build HuiYi.sln -c Release --nologo
  dotnet test tests/HuiYi.Tests -c Release --nologo
  dotnet build src/HuiYi.Android/HuiYi.Android.csproj -c Debug --nologo -m:1 "-p:RuntimeIdentifier=android-arm64" "-p:AndroidSdkDirectory=D:\dev\android-sdk" "-p:JavaSdkDirectory=D:\dev\jdk"
  ```
- [ ] **Step 5: 提交 Task 4**
  `feat: 安卓端支持导入音视频留存回听与逐字稿编辑并补齐多语言文案`
