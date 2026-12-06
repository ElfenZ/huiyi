# Windows 同声传译云端音色克隆（我的声音）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 为 Windows 端会译同声传译接入硅基流动（SiliconFlow）、阿里云百炼（DashScope）、MiniMax 三家云端跨语种零样本音色克隆与流式播报，失败自动回退至原有 Ming / Windows 语音。

**Architecture:** 在 `HuiYi.Core` 中实现与 UI 解耦的 `VoiceClone.cs`（平台预设、配置模型、Key 复用/独立解析器、三家复刻与 24 kHz 16-bit 单声道 PCM 流式客户端）并经由 `AiClient` 统一走 `Priority.Speak` 门控；在 `HuiYi.Platform.Windows` 中新增 `VoiceSampleRecorder` 采集真实麦克风 24 kHz WAV 样本并扩展 `SpeakEngine` 优先播报克隆音色；在 `HuiYi` WPF 设置页「同声传译 › 播报声音」集成录制/导入/粘贴 `voice_id` 与试听 UI，并同步补齐 5 语种本地化与 README。

**Tech Stack:** .NET 8 / C# 12、WPF、NAudio (`WasapiCapture` / `WasapiOut` / `BufferedWaveProvider`)、DPAPI (`AIKey`)、xUnit。

**Spec:** `docs/superpowers/specs/2026-12-06-windows-voice-clone-design.md`

## Global Constraints

- 仅限 Windows 端实现，不引入本地离线声音克隆模型，不改动 Android 端。
- API Key 仅通过 `AIKey` 存在 `%APPDATA%\HuiYi\keys\voice-clone-<provider>.key`（DPAPI 加密），绝不写入 `settings.json`、日志或导出。
- 任何云端 AI / 语音合成调用均经过 `AiClient` 门控，绝不在请求体中包含 `max_tokens` 或 `max_completion_tokens`。
- `debug.log` 绝不记录逐字稿、合成文本或 API Key。
- 所有新增 UI 文案接入 `HuiYi.Localization.L`、`{local:Loc}` / `UiText.Set`，补齐 `Strings.resx`、`Strings.zh-TW.resx`、`Strings.en.resx`、`Strings.ja.resx`、`Strings.ko.resx`。
- 提交信息遵循 Conventional Commits，且冒号后主题**完全使用中文、不混英文**。

## Review Focus

1. **MiniMax SSE `status == 2` 重复全量尾包**：收到增量包（`status == 1`）后必须忽略 `status == 2` 的全量重复音频，仅在未收到增量包时兜底输出一次，避免每句话播报两遍。
2. **原始 PCM 流奇数拆包对齐**：硅基流动返回裸 PCM 字节流时，网络分片若为奇数字节必须缓存 1 字节余数拼入下一片，确保始终按 2 字节（16-bit）对齐输出，防止产生白噪。
3. **MiniMax HTTP 200 业务错误拦截**：即使 HTTP 状态码为 200，只要响应 JSON 中 `base_resp.status_code != 0` 必须抛出明确异常，防止静默失败。
4. **DashScope WAV URL 兜底与 RIFF 头剥离**：若百炼返回 `output.audio.url` 而非流式 `output.audio.data`，下载后必须定位 RIFF `data` 块剥离 WAV 头再输出 PCM，避免开头爆音。
5. **多平台 Key / 音色隔离与复用回退**：每个平台独立保存 `voice_id`、模型与独立 Key；优先独立 Key，未设时自动复用「AI 服务」中同 `Preset` 的 Key 与 BaseUrl，且序列化 `AppSettings` 不含任何 Key。

---

### Task 1: 核心音色克隆配置、Key 解析与三家协议客户端（`HuiYi.Core`）

**Files:**
- Create: `src/HuiYi.Core/VoiceClone.cs`
- Modify: `src/HuiYi.Core/Settings.cs:65-80`
- Modify: `src/HuiYi.Core/Ai.cs:334-376`
- Test: `tests/HuiYi.Tests/VoiceCloneTests.cs`

**Interfaces:**
- Consumes: `AIKey` (`src/HuiYi.Core/Ai.cs`), `AiProvider` / `ProviderPreset` (`src/HuiYi.Core/Providers.cs`), `AiClient.Acquire` / `Release` / `Http` (`src/HuiYi.Core/Ai.cs`)
- Produces:
  - `VoiceCloneProvider` (`SiliconFlow`, `Bailian`, `MiniMax`, `All`, `Find(string id)`, `KeyId(string provider)`)
  - `VoiceCloneSettings` (`Enabled`, `Provider`, `Models`, `VoiceIds`, `ModelFor(string)`, `VoiceIdFor(string)`, `SetModel(string, string)`, `SetVoiceId(string, string)`) on `AppSettings.VoiceClone`
  - `VoiceCloneResolvedCredentials(string Key, string BaseUrl, bool ReusedFromAi)` via `VoiceCloneClient.ResolveCredentials(AppSettings settings, string provider)`
  - `VoiceCloneClient` (`EnrollAsync`, `SynthesizeAsync`, `StripWavHeader`, `MapDashScopeLanguage`)
  - `AiClient.CanUseVoiceClone`, `AiClient.EnrollVoiceAsync(string provider, byte[] audioBytes, string fileName, string? sampleText, CancellationToken ct)`, `AiClient.CloneSpeech(string text, string language, CancellationToken ct)`

- [ ] **Step 1: 编写覆盖全部核心行为与 Review Focus 的失败单元测试**

在 `tests/HuiYi.Tests/VoiceCloneTests.cs` 中创建以下测试：
- `ResolveCredentialsPrefersStandaloneKeyAndFallsBackToMatchingAiProvider`：验证独立 Key 优先于 AI 服务复用、删除独立 Key 后自动复用同 `Preset` 服务 Key 与自定义 `BaseUrl`、以及 `AppSettings` JSON 序列化不含 Key。
- `SiliconFlowEnrollAndStreamPcmHandlesOddByteSplit`：Mock `POST /v1/uploads/audio/voice` 返回 `{"uri":"speech:u:1"}`，Mock `POST /v1/audio/speech` 分片返回 `[3 bytes, 3 bytes]` 裸 PCM，断言请求无 `max_tokens`、最终合并输出 6 字节且每次 yield 均为偶数长度。
- `BailianEnrollAndStreamSseAndUrlWavFallback`：验证 `qwen-voice-enrollment` 传 Base64 Data URI 解析 `output.voice`；验证 `X-DashScope-SSE: enable` 流式解析 `output.audio.data`；以及无流式数据时下载 `output.audio.url` 并剥离 44 字节 WAV 头输出纯 PCM。
- `MiniMaxEnrollTwoStepAndStreamDeduplicatesStatus2Tail`：验证两步复刻（`/v1/files/upload` → `/v1/voice_clone`）；验证 `/v1/t2a_v2` 收到 `status=1` 增量包后丢弃 `status=2` 重复全量尾包；验证无增量包时兜底输出 `status=2`；验证 HTTP 200 且 `base_resp.status_code != 0` 抛出异常。

- [ ] **Step 2: 运行测试确认编译/断言失败**

Run: `dotnet test tests/HuiYi.Tests --filter FullyQualifiedName~VoiceCloneTests`
Expected: FAIL（`VoiceCloneProvider` / `VoiceCloneClient` 尚未定义）。

- [ ] **Step 3: 实现 `src/HuiYi.Core/VoiceClone.cs`、更新 `Settings.cs` 与 `Ai.cs`**

1. 在 `src/HuiYi.Core/VoiceClone.cs` 中实现：
   - `VoiceCloneProviderInfo` 与 `VoiceCloneProvider`（定义 `siliconflow` / `bailian` / `minimax`，模型列表分别对应 `["FunAudioLLM/CosyVoice2-0.5B", "IndexTeam/IndexTTS-2"]`、`["qwen3-tts-vc"]`、`["speech-2.8-turbo", "speech-2.8-hd"]`，以及 `DefaultSampleText` 示范朗读句）。
   - `VoiceCloneSettings`（可安全 JSON 序列化，保存 `Enabled`、`Provider`、`Models`、`VoiceIds`）。
   - `VoiceCloneClient(HttpClient http)`：实现三家 `EnrollAsync`、`SynthesizeAsync`、`ResolveCredentials`、`StripWavHeader`、`MapDashScopeLanguage` 与 `EvenAlign`（保留 1 字节奇余数）。日志仅记录 `provider` 与状态码，绝不记录 `text`、`sampleText` 或 `apiKey`。
2. 在 `src/HuiYi.Core/Settings.cs` 中添加 `public VoiceCloneSettings VoiceClone { get; set; } = new();`。
3. 在 `src/HuiYi.Core/Ai.cs` 中通过内部 `VoiceCloneClient(Http)` 暴露 `CanUseVoiceClone`、`EnrollVoiceAsync(...)`、`CloneSpeech(string text, string language, CancellationToken ct)`，统一走 `Acquire(Priority.Speak, ...)` 与 `Release()`。

- [ ] **Step 4: 运行测试验证全部通过**

Run: `dotnet test tests/HuiYi.Tests --filter FullyQualifiedName~VoiceCloneTests`
Expected: PASS（全部 `VoiceCloneTests` 通过）。

- [ ] **Step 5: 提交 Task 1**

```powershell
git add src/HuiYi.Core/VoiceClone.cs src/HuiYi.Core/Settings.cs src/HuiYi.Core/Ai.cs tests/HuiYi.Tests/VoiceCloneTests.cs
git commit -m 'feat: 核心层接入硅基流动、阿里云百炼与迷你麦克斯云端音色克隆协议'
```

---

### Task 2: Windows 麦克风样本录制器与 `SpeakEngine` 克隆播报回退链路（`HuiYi.Platform.Windows`）

**Files:**
- Create: `src/HuiYi.Platform.Windows/Speak/VoiceSampleRecorder.cs`
- Modify: `src/HuiYi.Platform.Windows/Speak/SpeakEngine.cs:272-310`
- Test: `tests/HuiYi.Tests/VoiceCloneTests.cs`（补充 `WavEncoder` 单元测试）

**Interfaces:**
- Consumes: `AiClient.CanUseVoiceClone`, `AiClient.CloneSpeech`, `Resampler` (`src/HuiYi.Core/Audio/Capture.cs`), `SpeakEngine.PlayStream`
- Produces:
  - `WavEncoder.EncodePcm16Mono(ReadOnlySpan<float> samples, int sampleRate = 24000)` -> `byte[]`（置于 `HuiYi.Core/VoiceClone.cs` 或共享音频工具类，便于纯 Core 单元测试）
  - `VoiceSampleRecorder` (`Start()`, `StopAndBuildWav()`, `ElapsedSeconds`, `AutoStopped`, `Failed`, `MinSeconds = 3`, `MaxSeconds = 30`, `SampleRate = 24000`)
  - `SpeakEngine.SayIntoRoom(string text, string language, bool intoRoom = true)`：若启用且配置完整，优先流式播报 `ai.CloneSpeech`，异常时记录简短错误并自动回退至 Ming / Windows 语音。
  - `SpeakEngine.PreviewClonedVoiceAsync(string text, string language, CancellationToken ct = default)`：专供设置页「试听我的声音」，直接向本机扬声器播报并在失败时向上抛出明确错误供 UI 展示。

- [ ] **Step 1: 为 `WavEncoder.EncodePcm16Mono` 编写失败测试**

在 `tests/HuiYi.Tests/VoiceCloneTests.cs` 中添加 `WavEncoderWritesValid24kMonoPcm16HeaderAndClampsSamples`，断言：
- 生成 44 字节 RIFF/WAVE 头 + `samples.Length * 2` 字节数据；
- 采样率字段为 `24000`，声道为 `1`，位深为 `16`；
- 超范围浮点样本 `1.5f` / `-1.5f` 被安全钳位为 `32767` / `-32768`；
- 传入 `VoiceCloneClient.StripWavHeader` 可精确还原 PCM 负载字节。

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/HuiYi.Tests --filter WavEncoderWritesValid24kMonoPcm16HeaderAndClampsSamples`
Expected: FAIL（`WavEncoder` 尚未定义）。

- [ ] **Step 3: 实现 `WavEncoder`、`VoiceSampleRecorder` 并接入 `SpeakEngine`**

1. 在 `src/HuiYi.Core/VoiceClone.cs` 实现 `WavEncoder.EncodePcm16Mono(ReadOnlySpan<float> samples, int sampleRate = 24000)`。
2. 在 `src/HuiYi.Platform.Windows/Speak/VoiceSampleRecorder.cs` 实现 `VoiceSampleRecorder(Func<string?> pickMicId)`：通过 `WasapiCapture` 捕获真实麦克风（排除 `CABLE Output`），经 `Resampler(format.SampleRate, 24000)` 缓冲至内存，每 200ms 触发 `ElapsedChanged`，满 30 秒自动触发 `AutoStopped`，`StopAndBuildWav()` 返回 `(byte[] Wav, double Seconds)` 且释放采集设备不留临时文件。
3. 更新 `src/HuiYi.Platform.Windows/Speak/SpeakEngine.cs`：
   - `SayIntoRoom` 最前段检查 `settings.VoiceClone.Enabled && ai?.CanUseVoiceClone == true`，调用 `PlayStream(ai.CloneSpeech(text, language), Outputs(intoRoom))`；捕获异常记 `Log.Debug($"speak: voice-clone failed {e.GetType().Name}, falling back")` 后无缝继续走 Ming / Windows 语音。
   - 新增 `PreviewClonedVoiceAsync(string text, string language, CancellationToken ct = default)`，直连 `ai.CloneSpeech` 并通过 `Outputs(intoRoom: false)` 播报到扬声器。

- [ ] **Step 4: 编译验证整个解决方案并运行单元测试**

Run: `dotnet build HuiYi.sln -c Release --nologo; dotnet test tests/HuiYi.Tests -c Release --nologo`
Expected: 0 warnings, 0 errors，全部测试通过。

- [ ] **Step 5: 提交 Task 2**

```powershell
git add src/HuiYi.Core/VoiceClone.cs src/HuiYi.Platform.Windows/Speak/VoiceSampleRecorder.cs src/HuiYi.Platform.Windows/Speak/SpeakEngine.cs tests/HuiYi.Tests/VoiceCloneTests.cs
git commit -m 'feat: 桌面端支持麦克风录制音色样本并在同声传译中优先流式播报克隆声音'
```

---

### Task 3: Windows 设置页「我的声音」UI、五语种本地化与文档更新（`HuiYi`）

**Files:**
- Modify: `src/HuiYi/SettingsWindow.xaml:267-286`
- Modify: `src/HuiYi/SettingsWindow.xaml.cs`（加载、渲染、Key 保存/清除、录制复刻、导入音频复刻、直接粘贴 `voice_id`、试听与关闭窗口释放录音器）
- Modify: `src/HuiYi.Core/Localization/Strings.resx`, `Strings.zh-TW.resx`, `Strings.en.resx`, `Strings.ja.resx`, `Strings.ko.resx`
- Modify: `README.md`

**Interfaces:**
- Consumes: `VoiceCloneProvider`, `VoiceCloneSettings`, `VoiceCloneClient.ResolveCredentials`, `AiClient.EnrollVoiceAsync`, `VoiceSampleRecorder`, `SpeakEngine.PreviewClonedVoiceAsync`
- Produces: 设置页「同声传译 › 播报声音」完整「我的声音（云端音色克隆）」配置面板与全部 5 语种文案。

- [ ] **Step 1: 在 `SettingsWindow.xaml` 新增「我的声音（云端音色克隆）」卡片区**

在「播报声音」面板内添加：
- 开关 `CloneVoiceOn`（`优先用我的声音播报（云端跨语种音色克隆）`）
- 展开区 `CloneVoicePanel`：
  - 平台下拉 `CloneProviderBox`（硅基流动 / 阿里云百炼 / MiniMax）+ 模型下拉 `CloneModelBox`
  - 密钥状态行 `CloneKeyStatusText`（显示「已复用 AI 服务中的 XX Key」/「已保存独立 Key」/「未配置 Key」）+ 「获取 Key ↗」链接 + 可展开/直接输入的 `CloneKeyBox`（`PasswordBox`）与「保存」「清除」按钮
  - 音色 ID 行：`CloneVoiceIdBox`（可自动回填或手工粘贴已有 `voice_id`）+ 「🎙 录制复刻」按钮 `CloneRecordBtn` + 「导入音频」按钮 `CloneImportBtn` + 「▶ 试听」按钮 `CloneTryBtn`
  - 示范文本提示区 `ClonePromptBox`（默认填入约 10–12 秒中文示范句，可编辑，硅基流动导入音频时直接用作参考文本）与实时状态/计时提示 `CloneStatusText`
- 保留原 Windows 兜底语音下拉区，文案在开启「我的声音」时自动标明为「云端不可用时的兜底语音」。

- [ ] **Step 2: 在 `SettingsWindow.xaml.cs` 实现完整交互逻辑**

- `RenderVoiceClone()`：同步平台、模型、各平台独立 `voice_id`、Key 复用/独立状态及按钮可用性。
- Key 管理：点击保存写入 `AIKey.Save(VoiceCloneProvider.KeyId(provider), key)` 并立即清空 `PasswordBox`；点击清除调用 `AIKey.Remove(...)` 后自动回显是否复用 AI 服务 Key。
- 录制复刻：点「🎙 录制复刻」开始使用 `VoiceSampleRecorder(model.Routing.MyMicId)` 录音并每秒更新计时，再次点击（或 30 秒自动停止）检查 >= 3 秒后调用 `model.Ai.EnrollVoiceAsync(...)`，成功后自动写入 `VoiceIds[provider]` 并保存设置。窗口 `Closing` 时确保停止并释放录音器。
- 导入音频复刻：通过 `OpenFileDialog` 选 `.wav;.mp3;.m4a`（校验 <= 10 MB），校验硅基流动有参考文本后调用 `EnrollVoiceAsync`。
- 试听我的声音：先确保引擎就绪并调用 `model.Speak!.PreviewClonedVoiceAsync(sample, lang)`，失败时在 `CloneStatusText` 展示清晰错误（如缺少 Key、缺少音色、网络/鉴权失败）。

- [ ] **Step 3: 同步补齐 5 份 `.resx` 本地化文件并更新 `README.md`**

为所有新增 UI 文案在 `Strings.resx`、`Strings.zh-TW.resx`、`Strings.en.resx`、`Strings.ja.resx`、`Strings.ko.resx` 中补全翻译，并在 `README.md` 同声传译说明中补充 Windows 云端「我的声音」音色克隆支持。

- [ ] **Step 4: 全量构建、测试与离屏 UI 截图核验**

Run:
```powershell
dotnet build HuiYi.sln -c Release --nologo
dotnet test tests/HuiYi.Tests -c Release --nologo
dotnet run --project src/HuiYi -- --snapshot C:\Users\23290\.gemini\antigravity-cli\brain\55f9a932-78e1-4524-aeab-24823ae40ead\scratch\snap-voice-clone
```
Expected: 0 warnings, 0 errors，全部测试通过；检查渲染出的 `settings*.png` 截图确认布局整洁、无截断重叠。

- [ ] **Step 5: 提交 Task 3**

```powershell
git add src/HuiYi/SettingsWindow.xaml src/HuiYi/SettingsWindow.xaml.cs src/HuiYi.Core/Localization/Strings*.resx README.md
git commit -m 'feat: 设置页新增同声传译我的声音录制复刻与三平台音色管理界面'
```

---

### Task 4: Windows 与 Android 设置页新增 GitHub 仓库直达链接

**Files:**
- Modify: `src/HuiYi/SettingsWindow.xaml:483-493`
- Modify: `src/HuiYi/SettingsWindow.xaml.cs`（新增 `OpenGitHub_Click` 调用 `Native.Open(ReleaseCheck.RepoUrl)`）
- Modify: `src/HuiYi.Android/Resources/layout/fragment_settings.xml:1440-1448`
- Modify: `src/HuiYi.Android/UI/SettingsFragment.cs`（绑定 `settingsRowGitHub` / `settingsGitHubTitle` / `settingsGitHubSub`，点击用系统浏览器打开 `ReleaseCheck.RepoUrl`）
- Modify: `src/HuiYi.Core/Localization/Strings*.resx`（补齐 `GitHub 开源仓库` / `GitHub 开源仓库 ↗` 5 语种文案）

**Interfaces:**
- Consumes: `ReleaseCheck.RepoUrl` (`src/HuiYi.Core/ReleaseCheck.cs:21`)、`Native.Open` (`src/HuiYi`)
- Produces: Windows 设置 › 系统 › 版本与更新与 Android 设置 › 版本与更新下方均提供一键打开 GitHub 仓库入口。

- [ ] **Step 1: Windows 设置页「版本与更新」卡片添加「GitHub 开源仓库 ↗」链接按钮**

在 `src/HuiYi/SettingsWindow.xaml` 的 `UpdateText` 下方加入 `Button`（`Style="{StaticResource GhostBtn}"`，`Content="{local:Loc Key='GitHub 开源仓库 ↗'}"`，`Click="OpenGitHub_Click"`），在 `SettingsWindow.xaml.cs` 中实现 `Native.Open(ReleaseCheck.RepoUrl)`。

- [ ] **Step 2: Android 设置页「版本与更新」下方添加「GitHub 开源仓库」可点击行**

在 `src/HuiYi.Android/Resources/layout/fragment_settings.xml` 的 `settingsRowUpdate` 下方加入分隔线与 `settingsRowGitHub`（主标题 `settingsGitHubTitle`、副标题 `github.com/LingyiChen-AI/huiyi`、右箭头 `ic_chevron_right`），在 `SettingsFragment.cs` 绑定本地化文案与 `Intent(Intent.ActionView, Android.Net.Uri.Parse(ReleaseCheck.RepoUrl))` 点击打开（捕获 `ActivityNotFoundException` 防无浏览器崩溃）。

- [ ] **Step 3: 补齐 5 语种 `.resx` 文案并验证双端编译**

Run:
```powershell
dotnet build HuiYi.sln -c Release --nologo
dotnet test tests/HuiYi.Tests -c Release --nologo
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -c Debug --nologo -m:1 "-p:RuntimeIdentifier=android-arm64" "-p:AndroidSdkDirectory=D:\dev\android-sdk" "-p:JavaSdkDirectory=D:\dev\jdk"
```
Expected: 0 warnings, 0 errors，全部单元测试通过。

- [ ] **Step 4: 提交 Task 4**

```powershell
git add src/HuiYi/SettingsWindow.xaml src/HuiYi/SettingsWindow.xaml.cs src/HuiYi.Android/Resources/layout/fragment_settings.xml src/HuiYi.Android/UI/SettingsFragment.cs src/HuiYi.Core/Localization/Strings*.resx
git commit -m 'feat: 桌面端与安卓端设置页新增开源仓库直达链接'
```
