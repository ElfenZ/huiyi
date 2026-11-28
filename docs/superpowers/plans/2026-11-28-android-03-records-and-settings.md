# 会译 Android 端实施计划（三）：P2 会议库与详情导出 + P3 全量设置与模板中心

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 完成会议库管理（分组/归档/搜索/会话包导入）、会议详情（卡片纪要/双语逐字稿/发言人改名合并/Word+Markdown+TXT+ZIP 导出）以及完整设置体系（AI 服务含 Ollama 与硬件密钥库、5 种界面语言即时切换、翻译与录制选项、15 套内置 + 自定义纪要模板中心）。

**Architecture:** 全部业务逻辑直接复用 `HuiYi.Core` 中的 `SessionStore`（含 `SessionOrganization`、`SessionSearch`、`SessionPackage`）、`WordExport`、`TranscriptExport`、`Providers`、`AiClient`、`MachineTranslators`、`NoteTemplates` 与 `HuiYi.Localization.L`。Android 端使用原生 `RecyclerView`、`MaterialCardView`、SAF（`ActionOpenDocument`）与 `FileProvider` + `Intent.ActionSend` 实现零权限外部存储兼容。

**Tech Stack:** .NET 10 Android (API 36), AndroidX `RecyclerView` / `FileProvider` / `AppCompatActivity`, `DocumentFormat.OpenXml` (via `HuiYi.Core`), `AndroidKeyStore`。

**Spec:** [2026-11-28-android-app-design.md](file:///D:/codes/huiyi/docs/superpowers/specs/2026-11-28-android-app-design.md)

## Global Constraints

- 沿用计划（一）（二）全部全局约束（会译色板、`发言人`/`逐字稿` 术语、5 语言 `.resx` 同步并通过 `LocalizationTests`、纯中文 Conventional Commits）。
- API Key 仅经 `AndroidKeyStore` 密文保存，UI 仅显示 `AIKey.Masked(key)`；绝不写入 `settings.json`、`debug.log` 或导出文件。
- `SessionPackage` 导出 `.zip` 仅包含标准 `session.json`；导入始终生成新 ID 另存为新副本，绝不覆盖已有会议。
- 界面语言切换（`L.SetLanguage`）必须立即刷新当前已打开的 Activity/Fragment 全部文案，且不改变会议时间戳与纪要输出语言。

## Review Focus

- **删除含会议的自定义分组 / 归档正在录制的会议**：必须复用 `SessionStore` 校验并给出清晰中文提示（空组才可删、录制中不可删/归档），不得抛未捕获异常导致闪退（由 Task 1 覆盖）。
- **把两个不同发言人改成同一个名字**：必须触发 `AndroidAppModel.RenameVoice` 的同名自动合并（`SpeakerLabels.MergeVoice`），使纪要和逐字稿立即同步重算编号（由 Task 2 覆盖）。
- **无 API Key 或 Ollama 无 Key 场景**：选「本地 Ollama」时允许留空 Key 并正常请求 `GET /models` 与 `Check()`（支持 `http://192.168.x.x:11434` 自动补 `/v1`）；未配 AI 时纪要页与重新生成按钮给出清晰引导而非报错崩溃（由 Task 3 覆盖）。
- **导出文件名含非法字符或超长中文标题**：生成临时导出文件前必须清洗文件名（替换 `/ \ : * ? " < > |` 并截断长度），通过 `FileProvider` 授权 `GrantReadUriPermission` 调起系统分享，避免 `FileUriExposedException`（由 Task 2 覆盖）。
- **删除当前默认自定义模板**：删除后必须复用 `SaveTemplates()` 自动回退 `Settings.DefaultTemplateId = NoteTemplates.DefaultId`（`"general"`），防止新会议找不到模板（由 Task 4 覆盖）。

---

## File Structure

- Create: `src/HuiYi.Android/UI/RecordsFragment.cs` + `Resources/layout/fragment_records.xml` + `Resources/layout/item_session_card.xml` — Tab 2 会议库（搜索、范围切换、分组胶囊筛选与分组管理、会议列表与操作菜单、导入会话包 `.zip`/`.json`）。
- Create: `src/HuiYi.Android/UI/SessionDetailActivity.cs` + `Resources/layout/activity_session_detail.xml` + `Resources/layout/item_detail_line.xml` — 会议详情（标题编辑、发言人管理栏、切模板与重新生成、卡片式纪要含鱼骨图/待办表格/术语卡片、双语逐字稿含搜索高亮与长按菜单、导出 Word/MD/TXT/ZIP 分享）。
- Create: `src/HuiYi.Android/UI/SettingsFragment.cs` + `Resources/layout/fragment_settings.xml` — Tab 3 设置首页（入口导航 + 语言/翻译源/实时纪要/发言人/静音结束/电池优化白名单/导出日志）。
- Create: `src/HuiYi.Android/UI/AiProvidersActivity.cs` + `Resources/layout/activity_ai_providers.xml` — AI 服务列表与编辑弹窗（全部 `Providers.cs` 预设含 Ollama、拉取模型、测试连接、掩码 Key）。
- Create: `src/HuiYi.Android/UI/TemplatesActivity.cs` + `Resources/layout/activity_templates.xml` — 纪要模板中心（15 套内置模板只读预览与复制 + 自定义模板增删改章节 + 设为默认）。
- Create: `src/HuiYi.Android/Platform/AndroidExportHelper.cs` — 安全文件名清洗、写入 `CacheDir/exports/`、`FileProvider.GetUriForFile` + `Intent.CreateChooser` 分享与临时文件清理。
- Modify: `src/HuiYi.Android/MainActivity.cs`、`src/HuiYi.Android/AndroidManifest.xml` — 接入 `RecordsFragment`、`SettingsFragment` 与各子 Activity；订阅 `L.Changed` 实现界面语言即时刷新。

---

### Task 1: `RecordsFragment` 会议库（分组、归档、搜索、导入会话包）

**Files:**
- Create: `src/HuiYi.Android/Resources/layout/fragment_records.xml`
- Create: `src/HuiYi.Android/Resources/layout/item_session_card.xml`
- Create: `src/HuiYi.Android/UI/RecordsFragment.cs`
- Modify: `src/HuiYi.Android/MainActivity.cs`

**Interfaces:**
- Consumes: `SessionStore`（`All`, `Groups`, `GroupOf`, `IsArchived`, `CreateGroup`, `RenameGroup`, `DeleteGroup`, `MoveToGroup`, `SetArchived`, `Delete`）、`SessionSearch.Matches`、`SessionPackage.ImportFromStream`
- Produces:
  - `RecordsFragment`（点击记录跳转 `SessionDetailActivity`，传参 `ExtraSessionId` 与可选 `ExtraSearchQuery`）
  - 顶栏预留「导入音视频」回调位（计划四 Task 2 接入）与本任务即刻可用的「导入会话包」按钮

- [ ] **Step 1: 实现 `RecordsFragment` 搜索、范围筛选、分组管理与会话列表**

  - 顶部搜索栏输入时实时调用 `SessionSearch` 匹配标题/纪要/原文/译文，支持切换范围：`未归档` / `全部` / `已归档`。
  - 横向分组芯片栏：`全部`、`未分组`、所有自定义分组、`＋ 新建分组`；长按自定义分组弹出菜单（改名、删除空分组，含会议时提示先移出或删除）。
  - `RecyclerView` 会议卡片展示 `DisplayTitle`、本地日期与时长、发言人数、纪要摘要前两行及分组标签；右侧 `⋯` 菜单支持移动分组（含子选项新建分组）、归档/恢复、删除（带二次确认，录制中会议禁止删除/归档）。
  - 顶栏「导入会话」通过 SAF `Intent.ActionOpenDocument` 选择 `.zip` 或 `.json`，调用 `SessionPackage.ImportFromStream` 导入至未分组并提示成功。

- [ ] **Step 2: 编译并在模拟器验证分组/归档/搜索与会话包导入**

Run: `dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64`
Expected: 0 错误；在模拟器可建组、移组、归档、搜索并导入一份 `.zip`/`session.json` 生成新副本。

- [ ] **Step 3: 提交**

```powershell
git add src/HuiYi.Android
git commit -m "feat: 实现安卓端会议库分组归档搜索与会话包导入"
```

---

### Task 2: `SessionDetailActivity` 会议详情与多格式导出分享

**Files:**
- Create: `src/HuiYi.Android/Platform/AndroidExportHelper.cs`
- Create: `src/HuiYi.Android/Resources/layout/activity_session_detail.xml`
- Create: `src/HuiYi.Android/Resources/layout/item_detail_line.xml`
- Create: `src/HuiYi.Android/UI/SessionDetailActivity.cs`
- Modify: `src/HuiYi.Android/AndroidManifest.xml`

**Interfaces:**
- Consumes: `AndroidAppModel`、`SpeakerLabels`、`WordExport.Create`、`TranscriptExport.Markdown`、`SessionPackage.ExportZip`、`NotesEngine.Generate`
- Produces:
  - `AndroidExportHelper.ShareBytes(Context, string fileName, byte[] data, string mimeType)`
  - `SessionDetailActivity`（预留逐字稿长按「改正并加入词库」与纪要术语「加入词库」动作，调用 `Glossary` 立即生效并在计划四补全词库页联动）

- [ ] **Step 1: 实现 `AndroidExportHelper`**

  - 清洗文件名（去除 Windows/Android 非法字符、空名回退 `meeting`、限制 60 字符），写入 `CacheDir/exports/<fileName>`，使用 `AndroidX.Core.Content.FileProvider.GetUriForFile(ctx, ctx.PackageName + ".fileprovider", file)` 发起带 `ActivityFlags.GrantReadUriPermission` 的 `Intent.ActionSend` 分享面板（支持 Word `application/vnd.openxmlformats-officedocument.wordprocessingml.document`、Markdown `text/markdown`、纯文本 `text/plain`、会话包 `application/zip`）。

- [ ] **Step 2: 实现 `SessionDetailActivity`**

  - 顶栏：点击标题弹框改名（`Store.Rename`）；右侧按钮：选择模板并重新生成纪要（`Store.SetTemplate` + `Notes.Generate`）、导出菜单（Word / Markdown / 纯文本 / 会话包 `.zip`）。
  - 发言人横条：单行横向芯片展示全部 `SpeakerLabels.VoiceNumbers`，点击弹窗改名并调用 `Model.RenameVoice`（同名自动合并并刷新纪要与逐字稿）。
  - 「纪要」页签：按会译卡片风格渲染 `SpeakerLabels.WithNames(notes, names)`：概要卡片、议题时间线（含真实钟点与鱼骨图原因分支）、决策与自定义分节卡片、待办表格（事项/负责人/截止时间）、人名与术语卡片（每条带「加入词库」按钮）。
  - 「逐字稿」页签：`RecyclerView` 双语对照展示，支持从搜索词自动定位高亮与上下跳转；被词库纠错的词带虚线下划线并可点看原识别词；长按任意行支持「复制原文/译文」与「改正并加入词库」（调用 `Glossary` + `Model.CorrectMeeting`）。

- [ ] **Step 3: 模拟器验证导出 `.docx` / `.md` / `.zip` 及与 Windows 端兼容**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
```
并在模拟器导出 `.zip` 后通过 `adb pull` 拉回本地，用 `HuiYi.Tests` 验证可被 `SessionPackage.ReadZip` 与 `SessionStore` 无损反序列化。

- [ ] **Step 4: 提交**

```powershell
git add src/HuiYi.Android
git commit -m "feat: 实现安卓端会议详情卡片纪要与多格式导出分享"
```

---

### Task 3: `SettingsFragment` 与 `AiProvidersActivity`（AI 服务 + 语言/翻译 + 隐私合规）

**Files:**
- Create: `src/HuiYi.Android/Resources/layout/fragment_settings.xml`
- Create: `src/HuiYi.Android/Resources/layout/activity_ai_providers.xml`
- Create: `src/HuiYi.Android/UI/SettingsFragment.cs`
- Create: `src/HuiYi.Android/UI/AiProvidersActivity.cs`
- Modify: `src/HuiYi.Android/MainActivity.cs`
- Modify: `src/HuiYi.Android/AndroidManifest.xml`

**Interfaces:**
- Consumes: `AppSettings`、`Providers.All`、`AiClient`（`ListModels`、`Check`、`Refresh`、`State`、`CheckError`）、`AIKey`、`MachineTranslators`、`Languages`、`L`、`AndroidExportHelper`
- Produces:
  - 完整设置页与 AI 服务管理页；界面语言切换立即触发 `L.SetLanguage` 并刷新所有页面文案

- [ ] **Step 1: 实现 `AiProvidersActivity`**

  - 展示已配置的 `Settings.Providers` 列表（单选激活、编辑、删除、新增）。
  - 新增/编辑弹窗：选择 `Providers.All` 全部平台预设（自动填充 Base URL、默认模型、Key 可选标记如本地 Ollama）、API Key 输入框（已有 Key 显示 `AIKey.Masked`，不回显明文；保存走 `AIKey.Save` 存入 `AndroidKeyStore`）、「获取模型列表」按钮（调用 `AiClient.ListModels` 弹出可搜索选择列表）、「保存并验证」按钮（保存设置与密文 Key，调用 `Ai.Check()` 展示结果与响应耗时）。

- [ ] **Step 2: 实现 `SettingsFragment` 全量设置与系统快捷入口**

  - **入口卡片**：AI 服务（显示当前 `Ai.Describe` 与状态）、纪要模板中心（跳转 `TemplatesActivity`）、词库管理（预留跳转计划四 `GlossaryActivity`）。
  - **语言与字幕**：界面语言（自动/简中/繁中/English/日本語/한국어，切换后调用 `L.SetLanguage` 并即时刷新 UI）、字幕目标语言、纪要输出语言、翻译源（自动 / 5 个免费源 / AI 大模型）。
  - **会议与纪要**：实时整理纪要开关、区分发言人开关、会后全量校对开关、静音自动结束（关闭/提示/自动结束 + 分钟数）。
  - **模型与系统**：模型状态与重新下载入口、电池优化白名单快捷入口（发起 `Settings.ActionRequestIgnoreBatteryOptimizations` 或系统电池设置页，帮助国产 ROM 防杀后台）、导出脱敏 `debug.log` 按钮。

- [ ] **Step 3: 模拟器验证 AI 配置、Ollama LAN 地址、语言即时切换与隐私审计**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
# 验证存储的 settings.json 和 debug.log 中不包含明文 API Key：
adb shell "run-as io.github.lingyichen.huiyi cat files/HuiYi/settings.json"
```
Expected: `settings.json` 中无任何 API Key 字段，`files/HuiYi/keys/<id>.key` 为加密二进制；切换 5 种界面语言后所有导航与设置文案即时更新。

- [ ] **Step 4: 提交**

```powershell
git add src/HuiYi.Android
git commit -m "feat: 实现安卓端大模型服务配置与多语言及系统设置"
```

---

### Task 4: `TemplatesActivity` 纪要模板中心

**Files:**
- Create: `src/HuiYi.Android/Resources/layout/activity_templates.xml`
- Create: `src/HuiYi.Android/UI/TemplatesActivity.cs`
- Modify: `src/HuiYi.Android/AndroidManifest.xml`
- Modify: `src/HuiYi.Android/UI/SettingsFragment.cs`

**Interfaces:**
- Consumes: `NoteTemplates.BuiltIn`、`AndroidAppModel.MyTemplates`、`AndroidAppModel.Templates`、`AndroidAppModel.SaveTemplates()`、`AppSettings.DefaultTemplateId`
- Produces:
  - 完整的内置 + 自定义模板管理中心

- [ ] **Step 1: 实现 `TemplatesActivity`**

  - 按分类分组展示 15 套内置模板与「我的模板」，高亮当前默认模板。
  - 点击内置模板可查看结构详情（焦点说明、议题/鱼骨图/术语开关、全部章节列表）、点「设为默认」或「复制并自定义」（调用 `t.CopyAsMine(name)` 进入编辑）。
  - 自定义模板支持新建、编辑名称/描述/关注点/议题与鱼骨图开关、增删改排序 `TemplateSection`（标题/说明/样式/负责人/截止日期开关）、删除（删除后调用 `SaveTemplates()` 自动校验默认模板回退）。

- [ ] **Step 2: 编译并在模拟器验证内置模板浏览与自定义模板 CRUD**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
dotnet test tests/HuiYi.Tests --filter "FullyQualifiedName~LocalizationTests"
```
Expected: 编译 0 错误，`LocalizationTests` 全部通过；模拟器中可复制内置模板、编辑章节、设为默认并在会议页签生效。

- [ ] **Step 3: 提交**

```powershell
git add src/HuiYi.Android src/HuiYi.Core/Localization
git commit -m "feat: 实现安卓端纪要模板中心与自定义模板编辑"
```
