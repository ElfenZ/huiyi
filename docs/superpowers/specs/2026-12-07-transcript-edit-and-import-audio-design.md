# Issue #21：逐字稿单句编辑与音视频导入保留音频回听设计文档

## 意图与背景

响应 GitHub Issue #21（`建议跟Cicada一样，可以编辑逐字稿` / `导入的网络或者本地视频，把音频跟录音一样，保存下来，点击逐字稿定位到指定位置`）：
1. 用户识别完会议或音视频后，希望像 Cicada 一样直接修改单句逐字稿中的错别字（及对应译文）或删除误识别的杂音句，以便重新整理纪要或导出时内容更准确。
2. 用户导入本地音视频或 B 站/YouTube 等网络视频链接后，希望音频能像普通会议录音一样压缩保存在本机，点击任意一句逐字稿即可直接定位到该句原声位置回听。

## 目标、非目标与反目标

- **目标**：
  - **核心层（`HuiYi.Core`）**：
    - `SessionStore` 新增 `UpdateLineText(sessionId, lineId, src, dst)` 与 `DeleteLine(sessionId, lineId)`，保持 `session.json` 100% 兼容 Cicada 格式；修改原文时清除过期词库高亮区间 `Fixes`，保存并触发同步变更事件。
    - `MediaImport.Recognize` 增加可选 `saveAudioWavPath` 参数，在识别流经 `ListenEngine.Audio` 时同步将精确对齐时间轴的 16 kHz 单声道 PCM16 写入 WAV，避免二次解码和时间戳漂移。
  - **Windows 端（`HuiYi` / `HuiYi.Platform.Windows`）**：
    - 「导入音视频」窗口新增默认勾选的「保留本地音频，支持点击逐字稿回听」复选框；勾选时将识别出的 WAV 交给 `WindowsAudioArchive.CompressToLocalArchive` 压成 48 kbps AAC `audio.m4a`（失败兜底 `audio.wav`）并设置 `HasAudio = true`，取消或失败时清理临时文件。
    - 会议记录逐字稿在有本机音频时于时间戳旁展示直观的 `▶` 回听图标，点击即可精准跳转到该句位置播报；不影响原文拖选复制。
    - 每句逐字稿支持悬停 `✎` 编辑按钮及右键「编辑此句」打开编辑窗，支持修改原文、译文（如有）及删除此句（`Ctrl+Enter` 保存、`Esc` 取消），修改后立即生效并同步触发云同步。
  - **Android 端（`HuiYi.Android`）**：
    - 导入本地音视频时自动通过 `saveAudioWavPath` 保留本机 `audio.wav` 并设置 `HasAudio = true`，完成后在会议详情页直接支持点击逐字稿定位回听。
    - 会议详情页每句逐字稿支持编辑原文/译文与删除该句（长按该句或点击编辑入口弹出编辑框），保存后立即刷新并触发云同步。
- **非目标**：
  - 不把本地留存音频上传到 WebDAV/S3 云同步（维持「录音仅存本机、永不云同步」原则）。
  - 不新增复杂的多轨音频波形编辑器。
- **反目标**：
  - 绝不向 `debug.log` 打印逐字稿原文、译文或私有本地文件路径。
  - 绝不破坏 `session.json` 的 camelCase / Cicada 兼容结构。
  - 绝不在导入取消或失败后在临时目录或会议目录遗留孤立临时 WAV 文件。

## 方案对比与选定

- **导入音频保存方案**：
  - **方案 A（已选定）**：在 `MediaImport.Recognize` 识别 `ListenEngine.Audio` 时顺手流式写入 16 kHz 单声道 WAV，再交给平台归档（Windows 复用 `WindowsAudioArchive.CompressToLocalArchive` 压成 `audio.m4a`，Android 直接移为 `audio.wav`）。*优点*：一次解码完成、与逐字稿 `T`/`End` 时间戳 100% 严丝合缝、通吃本地文件/yt-dlp 网络链接/Android SAF。
  - **方案 B（未采用）**：识别后再二次调用 MediaFoundation/FFmpeg 重新解码原视频。*缺点*：耗双倍时间、不同封装格式易出现时间偏移或编解码器兼容错误。
- **默认保留策略**：Windows 导入弹窗提供默认勾选的「保留本地音频，支持点击逐字稿回听」复选框；Android 导入默认保留；两边均复用现有的「删除本机录音」与按期自动清理策略。
