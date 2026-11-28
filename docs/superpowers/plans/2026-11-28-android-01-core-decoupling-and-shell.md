# 会译 Android 端实施计划（一）：P0 跨平台核心解耦与 Android 工程骨架

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 将 `HuiYi.Core` 解耦为纯跨平台 `net8.0` 核心库并抽出 `HuiYi.Platform.Windows`（保证 Windows 桌面端与全部现有测试零回归），同时搭建可编译并运行于 `HuiYi_API36` 模拟器的 `src/HuiYi.Android`（`net10.0-android`）工程底座。

**Architecture:** 保留 `HuiYi.sln` 纯 Windows 构建（增加 `HuiYi.Platform.Windows` 承载 NAudio/DPAPI/WinRT/Registry），新建 `HuiYi.Android.sln` 编排 `HuiYi.Core` 与 `HuiYi.Android`。通过 6 处最小接缝（纯 C# WAV 读写、`IKeyStore`、平台无关 `MediaImport`、`ActiveMeetingApps` 委托、推理线程/刷新节流参数、`SessionPackage`）彻底隔离平台依赖；Android 端基于纯 `.NET for Android` + AndroidX Material 3，提供 `AndroidPaths`、`AndroidKeyStore` 与 `AndroidAppModel` 基础壳。

**Tech Stack:** .NET 8 SDK (`8.0.428`) + .NET 10 SDK (`10.0.404`), `Microsoft.Android.Sdk` (API 36), `org.k2fsa.sherpa.onnx` 2.0.1 (`android-arm64` + `android-x64`), AndroidX AppCompat/Material/RecyclerView, xUnit。

**Spec:** [2026-11-28-android-app-design.md](file:///D:/codes/huiyi/docs/superpowers/specs/2026-11-28-android-app-design.md)

## Global Constraints

- 永久包名 `ApplicationId = io.github.lingyichen.huiyi`，`TargetSdk = 36`，`MinSdk = 26`，ABI 支持 `android-arm64` 与 `android-x64`。
- `HuiYi.Core` 目标框架必须为纯 `net8.0`，零 Windows/NAudio/DPAPI/WinRT/Registry 依赖。
- `HuiYi.sln` 必须在纯 Windows 环境下零错误编译通过且 `tests/HuiYi.Tests` 全绿（不强依赖 Android 工作负载）。
- API Key 仅密文存放于专用密钥目录（Windows DPAPI / Android `AndroidKeyStore` AES-GCM），绝不入 `settings.json`、日志或导出文件。
- `debug.log` 绝不记录逐字稿原文、译文或 API Key；`session.json` 严格维持 Cicada 兼容（camelCase、无小数秒 ISO-8601 UTC）。
- 会译色板：浅灰底 `#F5F6FA`、主墨色 `#1E2235`、靛蓝 `#4F5BD5`、录制绿 `#22B07D`、次级灰 `#646B80` / `#9AA1B2`、深色实时面板 `#1B1E2B`。
- 任何新增到 `Strings.resx` 的界面文案必须同步补全 `Strings.en/ja/ko/zh-TW.resx` 并保证占位符一致（由 `LocalizationTests` 强制校验）。
- 提交信息遵循 Conventional Commits，主题纯中文，不混英文。

## Review Focus

- **带扩展 RIFF Chunk（如 `LIST`/`JUNK`/`fact`）的 16 kHz WAV 文件**：`RecordingReader` 必须扫描查找真正的 `data` chunk，而不是硬编码跳过 44 字节导致数据错位或抛出异常（由 Task 1 单测锁死）。
- **异常退出时未关闭的 WAV 或损坏文件**：`RecordingReader` 打开非 16 kHz / 非单声道 / 非 PCM16 / 截断头的文件必须抛出 `InvalidDataException` 并正确释放文件句柄（由 Task 1 单测锁死）。
- **导入重复 ID 或损坏的会话包（`.zip` / `session.json`）**：`SessionPackage` 必须始终通过 `SessionStore.Import` 分配新 ID（不覆盖原会议），对缺失 `session.json`、空行或非法 JSON 抛出明确异常且不留下残留目录（由 Task 2 单测锁死）。
- **未注册密钥后端或密钥密文损坏时的 `AIKey` 行为**：读取损坏密文返回 `null` 且不向 `debug.log` 泄露密钥片段；切换 `AIKey.Backend` 时自动清空静态缓存，防止跨测试/跨上下文串值（由 Task 2 单测锁死）。
- **Android 15/16 设备 `AndroidKeyStore` 加密/解密往返与清缓存恢复**：`AndroidKeyStore` 必须为每次写入生成全新 12 字节随机 IV 并在密文前持久化，重启 App 后可无损解回同一明文 Key（由 Task 4 在模拟器实测验证）。

---

## File Structure

- Create: `src/HuiYi.Core/Audio/Pcm16WavWriter.cs` — 纯 C# 16 kHz 单声道 16-bit PCM WAV 写入器（替代 `MeetingController` 中的 `NAudio.Wave.WaveFileWriter`）。
- Create: `src/HuiYi.Core/SessionPackage.cs` — 跨平台会议包导出/导入（`.zip` 内含标准 `session.json`，兼容直接导入裸 `session.json`）。
- Modify: `src/HuiYi.Core/MeetingRedo.cs` — 将 `RecordingReader` 改为纯 C# `FileStream` 解析 WAV `data` chunk，移除 `NAudio` 依赖。
- Modify: `src/HuiYi.Core/MeetingController.cs` — 改用 `Pcm16WavWriter`；注入 `ActiveMeetingApps` 回调替代硬编码 `MicUsers.InCall()`。
- Modify: `src/HuiYi.Core/Ai.cs` — 抽离 `IKeyStore` 接口与 `AIKey.Backend`（移除 `ProtectedData` 直接调用）。
- Modify: `src/HuiYi.Core/Audio/Capture.cs` — 保留 `Resampler`（纯 PCM 转换方法）、`IAudioSource`、新增 `IFiniteAudioSource : IAudioSource { event Action? Finished; }`、`BothEnds`、`SwitchableSource`、`SteadySource`、`EchoCheck`；将 `LoopbackSource`/`MicSource`/`FileSource` 迁入 Windows 平台层（`FileSource` 实现 `IFiniteAudioSource`）。
- Modify: `src/HuiYi.Core/Speech/MediaImport.cs` — 提供平台无关重载 `Recognize(string title, double duration, IFiniteAudioSource source, ...)`。
- Modify: `src/HuiYi.Core/Speech/Recognizer.cs`、`src/HuiYi.Core/Speakers.cs`、`src/HuiYi.Core/Speech/ListenEngine.cs` — 补充可选参数 `threads`（`Voiceprints`）与 `partialEvery`（`ListenEngine`）。
- Create: `src/HuiYi.Platform.Windows/HuiYi.Platform.Windows.csproj` — Windows 平台适配项目（`net8.0-windows10.0.19041.0`），承载 `WindowsPlatform.cs`（`[ModuleInitializer]`）、`DpapiKeyStore.cs`、`Audio/WindowsCapture.cs`、`Speech/WindowsMediaImport.cs`、迁移自 Core 的 `MicUsers.cs`、`Speak/MicRouting.cs`、`Speak/SpeakEngine.cs`、`Speech/VideoDownload.cs`。
- Modify: `src/HuiYi.Core/HuiYi.Core.csproj`、`src/HuiYi/HuiYi.csproj`、`tests/HuiYi.Tests/HuiYi.Tests.csproj`、`tools/HuiYi.Cli/HuiYi.Cli.csproj`、`HuiYi.sln` — `HuiYi.Core` 切为纯 `net8.0`，Windows 各项目引用 `HuiYi.Platform.Windows`。
- Create: `HuiYi.Android.sln`、`src/HuiYi.Android/HuiYi.Android.csproj` 及 Android 清单、主题、网络安全配置、`AndroidPaths.cs`、`AndroidKeyStore.cs`、`AndroidAppModel.cs`、`HuiYiApplication.cs`、`MainActivity.cs`（3 页签占位导航壳）。
- Create: `tests/HuiYi.Tests/CrossPlatformCoreTests.cs` — 覆盖 `Pcm16WavWriter`、`RecordingReader` 扩展 chunk/错误头、`IKeyStore`、`SessionPackage` 跨平台单测。

---

### Task 1: 纯 C# 16kHz PCM16 WAV 读写器（脱离 NAudio）

**Files:**
- Create: `src/HuiYi.Core/Audio/Pcm16WavWriter.cs`
- Modify: `src/HuiYi.Core/MeetingRedo.cs:15-52`
- Modify: `src/HuiYi.Core/MeetingController.cs:1-4,33-36,166-220`
- Test: `tests/HuiYi.Tests/RecordingReaderTests.cs`
- Test: `tests/HuiYi.Tests/CrossPlatformCoreTests.cs`

**Interfaces:**
- Consumes: `Recognizer.SampleRate` (`16000`)
- Produces:
  - `public sealed class HuiYi.Audio.Pcm16WavWriter : IDisposable` — ctor `(string path, int sampleRate = 16000)`, `long DataBytes { get; }`, `void Write(ReadOnlySpan<float> samples)`, `void Dispose()`
  - `public sealed class HuiYi.RecordingReader : IDisposable` — 保持现有公开成员 `ctor(string path)`, `double Seconds`, `float[] Slice(double from, double to)`，零 `NAudio` 依赖

- [ ] **Step 1: 编写失败单测（覆盖 `Pcm16WavWriter`、带扩展 `JUNK` chunk 的 WAV、非 16kHz/截断文件抛 `InvalidDataException`）**

在 `tests/HuiYi.Tests/CrossPlatformCoreTests.cs` 新增测试类 `Pcm16WavTests`：
```csharp
[Fact] public void WriterAndReaderRoundTripSamples() // 写入 3 段 float (0.1f, -0.5f, 0.9f) 并验证 RecordingReader.Seconds 与 Slice 误差 <= 1e-3
[Fact] public void ReaderParsesWavWithExtraJunkChunkBeforeData() // 手工构造含 JUNK chunk 的标准 16kHz mono PCM16 WAV，验证 RecordingReader 准确读取样本而非偏移错位
[Theory] // 非 16kHz、2 声道、截断文件均抛 InvalidDataException 且释放句柄可立即删文件
```

- [ ] **Step 2: 运行新增测试确认编译失败**

Run: `dotnet test tests/HuiYi.Tests --filter "FullyQualifiedName~Pcm16WavTests"`
Expected: FAIL（`Pcm16WavWriter` 尚未定义）

- [ ] **Step 3: 实现 `Pcm16WavWriter` 并重构 `RecordingReader` 与 `MeetingController`**

  - `src/HuiYi.Core/Audio/Pcm16WavWriter.cs`：打开 `FileStream` 写入 44 字节 RIFF/WAVE `fmt `（PCM=1, 1ch, 16000Hz, 16bit）+ `data` 占位头；`Write(ReadOnlySpan<float>)` 将每个样本按 `Math.Clamp(v * 32767f, short.MinValue, short.MaxValue)` 写入小端 16-bit PCM 并累计 `DataBytes`；`Dispose()` 回写偏移 4（`36 + DataBytes`）和偏移 40（`DataBytes`）长度字段后关闭流。
  - `src/HuiYi.Core/MeetingRedo.cs`：`RecordingReader` 改为纯 `FileStream` 解析 RIFF/WAVE 头，循环读取子 chunk 校验 `fmt `（`audioFormat == 1 && channels == 1 && sampleRate == 16000 && bitsPerSample == 16`）并定位 `data` 偏移与字节长度；不合法时关闭流并抛出 `InvalidDataException`；`Slice(double from, double to)` 在 `lock (gate)` 下 `Seek` 到 `dataOffset + a * 2` 读取并按 `/ 32768f` 转 `float[]`。
  - `src/HuiYi.Core/MeetingController.cs`：将 `recording` 数组类型从 `NAudio.Wave.WaveFileWriter?[]` 改为 `HuiYi.Audio.Pcm16WavWriter?[]`，`Record` 直接调用 `writer.Write(chunk)`，`StopRecording` 判空改查 `writer.DataBytes == 0`，移除 `using NAudio.Wave;`。

- [ ] **Step 4: 运行 WAV 相关与全量现有测试确认通过**

Run: `dotnet test tests/HuiYi.Tests --filter "FullyQualifiedName~RecordingReaderTests|FullyQualifiedName~Pcm16WavTests"`
Expected: PASS（含原有 `RecordingReaderTests.SlicesMatchTheWholeFileRead` 与新增全部用例）

- [ ] **Step 5: 提交**

```powershell
git add src/HuiYi.Core/Audio/Pcm16WavWriter.cs src/HuiYi.Core/MeetingRedo.cs src/HuiYi.Core/MeetingController.cs tests/HuiYi.Tests/CrossPlatformCoreTests.cs
git commit -m "refactor: 用纯代码实现录音文件读写并移除录音控制器对音频库的依赖"
```

---

### Task 2: 跨平台核心接缝（`IKeyStore`、`SessionPackage`、节流参数、平台无关 `MediaImport`）

**Files:**
- Modify: `src/HuiYi.Core/Ai.cs:10-68`
- Create: `src/HuiYi.Core/SessionPackage.cs`
- Modify: `src/HuiYi.Core/MeetingController.cs:25-45,350-368`
- Modify: `src/HuiYi.Core/Speech/MediaImport.cs`
- Modify: `src/HuiYi.Core/Speakers.cs:20-32`
- Modify: `src/HuiYi.Core/Speech/ListenEngine.cs:40-78`
- Test: `tests/HuiYi.Tests/CrossPlatformCoreTests.cs`

**Interfaces:**
- Consumes: `SessionStore.Import(Session)`, `SessionStore.Get(string)`, `Json.Options`, `IAudioSource`
- Produces:
  - `public interface HuiYi.IKeyStore { string? Read(string providerId); bool Save(string providerId, string key); void Remove(string providerId); }`
  - `AIKey.Backend`（`public static IKeyStore? Backend { get; set; }`，设置时自动清空 `Cache`）
  - `public static class HuiYi.SessionPackage`：`byte[] ExportZip(Session session)`、`Session ReadZip(Stream zipStream)`、`Session ReadJson(Stream jsonStream)`、`string ImportFromStream(SessionStore store, Stream stream, string fileName)`（识别 `.zip` 或 `.json`，始终通过 `store.Import` 生成新 ID，不覆盖原记录）
  - `MeetingController.ActiveMeetingApps`（`public static Func<Dictionary<string, string>> DefaultMeetingApps = () => new();` 以及实例属性 `public Func<Dictionary<string, string>>? ActiveMeetingApps { get; set; }`）
  - `Voiceprints(ModelStore models, int threads = 4)`
  - `ListenEngine(Recognizer recognizer, ModelStore models, TimeSpan? partialEvery = null)`
  - `public interface HuiYi.Audio.IFiniteAudioSource : IAudioSource { event Action? Finished; }`
  - `MediaImport.Recognize(string title, double duration, IFiniteAudioSource source, Recognizer recognizer, ModelStore models, bool distinguishVoices, IProgress<double>? progress, CancellationToken token)`

- [ ] **Step 1: 编写失败单测（覆盖 `IKeyStore` 切换/缓存失效、`SessionPackage` 导出导入与重复 ID 不覆盖、损坏包拒绝）**

在 `tests/HuiYi.Tests/CrossPlatformCoreTests.cs` 新增 `KeyStoreTests` 与 `SessionPackageTests`：
```csharp
[Fact] public void AIKeyDelegatesToBackendAndClearsCacheOnSwap() // 注入内存 IKeyStore 验证 Save/Read/Remove，替换 Backend 后旧缓存不可见
[Fact] public void SessionPackageZipRoundTripsAndPreservesOriginalOnReimport() // 导出包含 Notes/VoiceNames/Fixes 的 Session 为 .zip，再导入同 store：返回新 Id、原会话未改、内容与字段（含 ISO-8601 UTC 日期）完全一致
[Fact] public void SessionPackageAcceptsBareSessionJsonAndRejectsCorruptArchives() // 支持直接导入裸 session.json；空 zip 或无效 json 抛 InvalidDataException 且不创建新会话目录
```

- [ ] **Step 2: 运行新测试确认失败**

Run: `dotnet test tests/HuiYi.Tests --filter "FullyQualifiedName~KeyStoreTests|FullyQualifiedName~SessionPackageTests"`
Expected: FAIL

- [ ] **Step 3: 实现 5 处核心接缝**

  - `src/HuiYi.Core/Ai.cs`：新增 `IKeyStore` 接口；`AIKey` 增加 `Backend` 属性（setter 内 `lock (Cache) Cache.Clear();`），`Read`/`Save`/`Remove` 委托给 `Backend`（为过渡期保留默认 fallback 直到 Task 3 迁出 `ProtectedData`）。
  - `src/HuiYi.Core/SessionPackage.cs`：用 `System.IO.Compression.ZipArchive` 实现 `ExportZip`（写入单一入口 `session.json`，使用 `Json.Options`）与 `ReadZip` / `ReadJson` / `ImportFromStream`（校验 `EndedAt != null && Lines.Count > 0`，调用 `store.Import` 分配新 ID）。
  - `src/HuiYi.Core/MeetingController.cs`：`TickEnd()` 改为调用 `(ActiveMeetingApps ?? DefaultMeetingApps)()`。
  - `src/HuiYi.Core/Speakers.cs` 与 `src/HuiYi.Core/Speech/ListenEngine.cs`：为 `Voiceprints` 增加 `int threads = 4`，为 `ListenEngine` 增加 `TimeSpan? partialEvery = null`（内部替换静态 `PartialEvery` 常量）。
  - `src/HuiYi.Core/Speech/MediaImport.cs`：在 `Capture.cs` 新增 `IFiniteAudioSource : IAudioSource` 并让 `FileSource` 实现它；`MediaImport` 抽出平台无关核心重载 `Recognize(string title, double duration, IFiniteAudioSource source, ...)`，保留原有 `path` 重载调用它（Task 3 再把 `path` 重载移入 `HuiYi.Platform.Windows`）。

- [ ] **Step 4: 运行全量单测确认通过**

Run: `dotnet test tests/HuiYi.Tests`
Expected: 全部测试 PASS（0 失败）

- [ ] **Step 5: 提交**

```powershell
git add src/HuiYi.Core/Ai.cs src/HuiYi.Core/SessionPackage.cs src/HuiYi.Core/MeetingController.cs src/HuiYi.Core/Speech/MediaImport.cs src/HuiYi.Core/Speakers.cs src/HuiYi.Core/Speech/ListenEngine.cs tests/HuiYi.Tests/CrossPlatformCoreTests.cs
git commit -m "refactor: 抽出密钥存储与会话包及音频解码跨平台接口"
```

---

### Task 3: 拆分纯 `net8.0` `HuiYi.Core` 与 `HuiYi.Platform.Windows`（Windows 零回归）

**Files:**
- Create: `src/HuiYi.Platform.Windows/HuiYi.Platform.Windows.csproj`
- Create: `src/HuiYi.Platform.Windows/WindowsPlatform.cs`（含 `[ModuleInitializer]` 自动注册 `DpapiKeyStore` 与 `MicUsers.InCall`）
- Create: `src/HuiYi.Platform.Windows/DpapiKeyStore.cs`
- Create: `src/HuiYi.Platform.Windows/Audio/WindowsCapture.cs`（迁自 `Capture.cs` 的 `LoopbackSource`、`MicSource`、`FileSource` 与 NAudio `WaveFormat` 扩展）
- Create: `src/HuiYi.Platform.Windows/Speech/WindowsMediaImport.cs`（迁自 `MediaImport.cs` 的 `MediaFoundationReader` 路径重载，保持原类 `MediaImport` 为 `partial` 或静态扩展兼容调用点）
- Move: `src/HuiYi.Core/MicUsers.cs` → `src/HuiYi.Platform.Windows/MicUsers.cs`
- Move: `src/HuiYi.Core/Speak/MicRouting.cs` → `src/HuiYi.Platform.Windows/Speak/MicRouting.cs`
- Move: `src/HuiYi.Core/Speak/SpeakEngine.cs` → `src/HuiYi.Platform.Windows/Speak/SpeakEngine.cs`
- Move: `src/HuiYi.Core/Speech/VideoDownload.cs` → `src/HuiYi.Platform.Windows/Speech/VideoDownload.cs`
- Modify: `src/HuiYi.Core/HuiYi.Core.csproj`（改为 `<TargetFramework>net8.0</TargetFramework>`，移除 `NAudio`、`ProtectedData`、`PlatformTarget`/`RuntimeIdentifier` 锁定）
- Modify: `src/HuiYi.Core/Ai.cs`（移除 `ProtectedData` 引用）
- Modify: `src/HuiYi.Core/Audio/Capture.cs`（移除 `NAudio` 引用，保留纯 C# `Resampler.ToMonoFloat(ReadOnlySpan<byte>, int channels, int bitsPerSample, bool isFloat)` 与全部平台无关源）
- Modify: `src/HuiYi/HuiYi.csproj`、`tests/HuiYi.Tests/HuiYi.Tests.csproj`、`tools/HuiYi.Cli/HuiYi.Cli.csproj`、`HuiYi.sln`

**Interfaces:**
- Consumes: Task 1 与 Task 2 定义的 `IKeyStore`、`MediaImport.Recognize(title, duration, source, ...)`、`MeetingController.DefaultMeetingApps`
- Produces:
  - 纯 `net8.0` 的 `src/HuiYi.Core/HuiYi.Core.csproj`（可直接被 `net10.0-android` 引用）
  - `src/HuiYi.Platform.Windows/HuiYi.Platform.Windows.csproj`（向后兼容全部现有 Windows 命名空间与类型）

- [ ] **Step 1: 创建 `HuiYi.Platform.Windows` 并迁移全部 Windows 专属文件**

  - 创建 `src/HuiYi.Platform.Windows/HuiYi.Platform.Windows.csproj`（`net8.0-windows10.0.19041.0`，引用 `HuiYi.Core`、`NAudio 2.2.1`、`System.Security.Cryptography.ProtectedData 8.0.0`，`RootNamespace=HuiYi`，`InternalsVisibleTo HuiYi.Tests`）。
  - 创建 `DpapiKeyStore.cs`（迁出原 `AIKey` 的 DPAPI 实现，保持 `%APPDATA%\HuiYi\keys\<id>.key` 路径和 `"HuiYi.ai-key"` Entropy 完全不变，确保老用户已存 Key 无缝读取）。
  - 创建 `WindowsPlatform.cs`，添加 `[ModuleInitializer] internal static void Register()`，自动执行 `AIKey.Backend ??= new DpapiKeyStore(); MeetingController.DefaultMeetingApps = MicUsers.InCall;`。
  - 将 `LoopbackSource` / `MicSource` / `FileSource`、`MicUsers`、`MicRouting`、`SpeakEngine`、`VideoDownload`、`MediaFoundation` 解码重载迁移到 `HuiYi.Platform.Windows`（保持原有命名空间）。

- [ ] **Step 2: 清理 `HuiYi.Core` 为纯 `net8.0` 并更新解决方案与项目引用**

  - 修改 `src/HuiYi.Core/HuiYi.Core.csproj`：`<TargetFramework>net8.0</TargetFramework>`，删除 `SupportedOSPlatformVersion`、`PlatformTarget`、`RuntimeIdentifier`、`NAudio`、`ProtectedData`。
  - 在 `HuiYi.sln` 注册 `HuiYi.Platform.Windows`，并在 `src/HuiYi`、`tests/HuiYi.Tests`、`tools/HuiYi.Cli` 增加对 `HuiYi.Platform.Windows` 的 `ProjectReference`（若 `src/HuiYi/MainWindow.Import.cs` 调用 `MediaImport.Recognize(path, ...)`，确保签名兼容无需大改）。

- [ ] **Step 3: 核验 `HuiYi.Core` 零 Windows 依赖并全量验证 Windows 构建与单测**

Run:
```powershell
dotnet build src/HuiYi.Core/HuiYi.Core.csproj
dotnet build HuiYi.sln
dotnet test tests/HuiYi.Tests
```
Expected: 3 条命令全部 0 错误，所有现有及新增单元测试 PASS。

- [ ] **Step 4: 提交**

```powershell
git add HuiYi.sln src/HuiYi.Core src/HuiYi.Platform.Windows src/HuiYi/HuiYi.csproj tests/HuiYi.Tests/HuiYi.Tests.csproj tools/HuiYi.Cli/HuiYi.Cli.csproj
git commit -m "refactor: 拆分纯跨平台核心库与桌面平台适配层"
```

---

### Task 4: 搭建 `src/HuiYi.Android` 工程骨架、底座与模拟器冒烟验证

**Files:**
- Create: `HuiYi.Android.sln`
- Create: `src/HuiYi.Android/HuiYi.Android.csproj`
- Create: `src/HuiYi.Android/AndroidManifest.xml`
- Create: `src/HuiYi.Android/Resources/xml/network_security_config.xml`
- Create: `src/HuiYi.Android/Resources/xml/file_paths.xml`
- Create: `src/HuiYi.Android/Resources/values/colors.xml`
- Create: `src/HuiYi.Android/Resources/values/styles.xml`
- Create: `src/HuiYi.Android/Resources/drawable/ic_huiyi_mark.xml`（会译对话气泡矢量图标）
- Create: `src/HuiYi.Android/Resources/menu/bottom_nav_menu.xml`
- Create: `src/HuiYi.Android/Resources/layout/activity_main.xml`
- Create: `src/HuiYi.Android/Platform/AndroidPaths.cs`
- Create: `src/HuiYi.Android/Platform/AndroidKeyStore.cs`
- Create: `src/HuiYi.Android/Core/AndroidAppModel.cs`
- Create: `src/HuiYi.Android/HuiYiApplication.cs`
- Create: `src/HuiYi.Android/MainActivity.cs`

**Interfaces:**
- Consumes: `HuiYi.Core` 全部引擎类型、`IKeyStore`、`Paths`、`L`
- Produces:
  - `HuiYiApplication.CurrentModel`（`AndroidAppModel` 全局单例）
  - `AndroidKeyStore : IKeyStore`（硬件级 `AndroidKeyStore` AES/GCM/NoPadding + 12 字节随机 IV）
  - `AndroidPaths.Init(Context)`（配置 `Paths.Roaming = FilesDir/HuiYi`、`Paths.Local = NoBackupFilesDir/HuiYi`）
  - `AndroidAppModel`（公开 `Settings`/`Store`/`Ai`/`Models`/`Translator`/`Notes`/`Glossary`/`MyTemplates`/`Templates`/`TemplateFor`/`Ui(Action)`/`SystemLanguages()`/`Events`）
  - `MainActivity`（3 页签底部导航：会议 / 记录 / 设置，使用会译色板与 `L.T` 动态多语言）

- [ ] **Step 1: 创建 `HuiYi.Android.csproj`、`HuiYi.Android.sln` 与 Android 配置文件**

  - `HuiYi.Android.csproj`：`TargetFramework=net10.0-android`、`ApplicationId=io.github.lingyichen.huiyi`、`SupportedOSPlatformVersion=26.0`、`RuntimeIdentifiers=android-arm64;android-x64`（Debug 默认可按目标设备编译加速）、`ApplicationTitle=会译`、`ApplicationVersion=1`、`ApplicationDisplayVersion=0.4.0`；引用 `..\HuiYi.Core\HuiYi.Core.csproj` 及兼容 API 36 的 `Xamarin.AndroidX.AppCompat`、`Xamarin.Google.Android.Material`、`Xamarin.AndroidX.RecyclerView`、`Xamarin.AndroidX.Fragment`、`Xamarin.AndroidX.Core`。
  - `AndroidManifest.xml`：声明 `INTERNET`、`RECORD_AUDIO`、`FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_MICROPHONE`、`FOREGROUND_SERVICE_DATA_SYNC`、`FOREGROUND_SERVICE_MEDIA_PROCESSING`、`POST_NOTIFICATIONS`、`WAKE_LOCK`、`REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`；配置 `android:networkSecurityConfig="@xml/network_security_config"`、`FileProvider`（`authorities="${applicationId}.fileprovider"`）。
  - `network_security_config.xml`：`<base-config cleartextTrafficPermitted="true" />`。
  - `colors.xml` / `styles.xml`：精确定义会译色板（`#F5F6FA`、`#1E2235`、`#4F5BD5`、`#22B07D`、`#646B80`、`#9AA1B2`、`#1B1E2B`）与 Material 3 Light 主题。

- [ ] **Step 2: 实现 `AndroidPaths`、`AndroidKeyStore`、`AndroidAppModel` 与 `HuiYiApplication`**

  - `AndroidPaths.Init(Context)`：设置 `Paths.Roaming = Path.Combine(ctx.FilesDir!.AbsolutePath, "HuiYi")`、`Paths.Local = Path.Combine(ctx.NoBackupFilesDir!.AbsolutePath, "HuiYi")` 并创建目录。
  - `AndroidKeyStore : IKeyStore`：通过 `Java.Security.KeyStore.GetInstance("AndroidKeyStore")` 生成/获取对称密钥别名 `huiyi_ai_key_v1`（`KeyProperties.KeyAlgorithmAes` + `BlockModeGcm` + `EncryptionPaddingNone`），加密时由 `Cipher.GetInstance("AES/GCM/NoPadding")` 自动生成 12 字节 IV，按 `[12B IV][ciphertext+tag]` 写入 `Path.Combine(Paths.Roaming, "keys", id + ".key")`；解密失败捕获异常记脱敏日志并返回 `null`。
  - `HuiYiApplication.OnCreate()`：调用 `AndroidPaths.Init(this)`、`AIKey.Backend = new AndroidKeyStore()`，初始化 `AndroidAppModel` 单例；`OnTrimMemory` 预留空闲模型释放钩子。

- [ ] **Step 3: 实现 `MainActivity` 3 页签导航壳并验证编译打包与模拟器启动**

  - `MainActivity` 加载 `activity_main.xml`（顶部工具栏 + `FrameLayout` 容器 + 3 项 `BottomNavigationView`：会议 / 记录 / 设置），启动时对 `AndroidKeyStore` 执行一次无副作用自检（或通过 `adb logcat` 观察初始化日志，不打印任何明文密钥）。

- [ ] **Step 4: 编译 Android 项目并在 `HuiYi_API36` 模拟器实测安装启动**

Run:
```powershell
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -f net10.0-android -p:RuntimeIdentifier=android-x64
# 若模拟器在线，直接安装启动验证无崩溃：
dotnet build src/HuiYi.Android/HuiYi.Android.csproj -t:Install -f net10.0-android -p:RuntimeIdentifier=android-x64
adb shell monkey -p io.github.lingyichen.huiyi -c android.intent.category.LAUNCHER 1
```
Expected: 编译 0 错误；应用在模拟器正常启动展示底部 3 页签，无未捕获异常，`adb logcat` 中可见 `HuiYi` 正常初始化日志。

- [ ] **Step 5: 提交**

```powershell
git add HuiYi.Android.sln src/HuiYi.Android
git commit -m "feat: 搭建安卓端工程骨架与密钥存储及主导航框架"
```
