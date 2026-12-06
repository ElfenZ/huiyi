# Windows 同声传译云端音色克隆（我的声音）设计文档

## 意图与背景

Windows 端会译同声传译当前支持蚂蚁百灵 Ming 与 Windows 系统语音播报，无法以用户本人的音色跨语种发言。本功能在 Windows 端接入三家主流云端跨语种零样本声音克隆服务，让用户录制一段 10–15 秒中文样本（或导入本地音频 / 粘贴已有 `voice_id`），在跨国会议中用自己的声音流式播报英、日、韩等多语种译文，同时在云端不可用时无感回退至原有 Ming / Windows 语音。

## 目标、非目标与反目标

- **目标**：
  - 支持 **硅基流动（SiliconFlow）**、**阿里云百炼（DashScope）**、**MiniMax** 三家云端跨语种音色复刻与 24 kHz 16-bit 单声道 PCM 流式合成。
  - Key 支持**自动复用「AI 服务」里已配置的同平台 Key**，也支持**单独填写声音克隆专用 Key**（依然严格只走 `AIKey` DPAPI 加密落盘）。
  - 在「设置 › 同声传译 › 播报声音」中提供：开启开关、平台与模型选择、Key 状态/独立填写、一键麦克风录制示范句并复刻、导入本地 WAV/MP3/M4A 复刻、直接粘贴已有 `voice_id`、按平台保存各自 `voice_id`、以及一键试听。
  - 同声传译播报优先级：启用且配置完整时优先走「我的声音」，任何网络/鉴权/流式异常立即自动回退到 Ming / Windows 系统语音，保证发言不中断。
- **非目标**：
  - 不接入任何本地离线音色克隆模型（体积与 CPU 延迟不可接受）。
  - Android 端完全不做同声传译及音色克隆。
- **反目标**：
  - 绝不将 API Key 写入 `settings.json`、日志或导出文件。
  - 绝不在调试日志中打印逐字稿文本、合成文本或 Key。
  - 绝不在任何请求中发送 `max_tokens` / `max_completion_tokens`。
  - 绝不破坏现有未开启「我的声音」用户的同传行为或 `session.json` 兼容格式。

## 约束条件

- **平台范围**：仅 Windows（`HuiYi.Core`、`HuiYi.Platform.Windows`、`HuiYi`）；`HuiYi.Core` 保持 UI 无关。
- **密钥存储**：独立声音克隆 Key 仅通过 `AIKey` 存在 `%APPDATA%\HuiYi\keys\voice-clone-<provider>.key`（DPAPI 加密）。
- **调用路由**：云端复刻与流式合成均经过 `AiClient`（复用其 `Priority.Speak` 并发门控与生命周期管理）。
- **音频规格**：流式输出统一为 24 kHz、16-bit、单声道 PCM，直接对接 `SpeakEngine.PlayStream`；麦克风录样使用真实麦克风（永不录虚拟麦 `CABLE Output`），重采样输出 24 kHz 16-bit 单声道 WAV。
- **本地化**：所有新增 UI 文案接入 `HuiYi.Localization.L`、`{local:Loc}` / `UiText.Set`，同步补齐 5 种语言资源文件（`zh-CN`、`zh-TW`、`en`、`ja`、`ko`）。

## 方案对比与选定

1. **方案 A（已选定）：独立配置 + 自动复用已有 AI 服务 Key**
   - 选定平台后优先使用声音克隆独立 Key；若未单独填，则自动查找「AI 服务」中对应 `Preset` 且有有效 Key 的服务并复用其 Key 与地域域名（如 `api.minimaxi.com` / `dashscope-intl.aliyuncs.com`）。
   - *优点*：平时用 DeepSeek/Kimi 写纪要的用户也能单独用硅基流动/百炼/MiniMax 克隆声音；已配对应平台的用户零重复配置。
2. **方案 B（未采用）：强绑定当前激活 AI 服务**
   - *缺点*：切换纪要模型会连带破坏同传音色，实用性差。

## 三家平台接口协议

1. **硅基流动（`siliconflow`）**：默认模型 `FunAudioLLM/CosyVoice2-0.5B`（可选 `IndexTeam/IndexTTS-2`）。
   - 复刻：`POST {base}/uploads/audio/voice`（`multipart/form-data`: `model`, `customName`, `text`, `file`）→ 解析 `uri`。
   - 合成：`POST {base}/audio/speech`（JSON: `model`, `input`, `voice`, `response_format: "pcm"`, `sample_rate: 24000`, `stream: true`）→ 原始 24 kHz PCM 字节流（保证 2 字节偶对齐）。
2. **阿里云百炼（`bailian`）**：默认模型 `qwen3-tts-vc`。
   - 复刻：`POST https://{host}/api/v1/services/audio/tts/customization`（JSON: `model: "qwen-voice-enrollment"`, `input: { action: "create", target_model, preferred_name, audio: { data: "data:<mime>;base64,..." } }`）→ 解析 `output.voice`（兼容 `output.voice_id`）。
   - 合成：`POST https://{host}/api/v1/services/aigc/multimodal-generation/generation`（Header `X-DashScope-SSE: enable`，JSON: `model`, `input: { text, voice, language_type }`）→ SSE 解析 `output.audio.data`（Base64 24 kHz PCM）；若未返回流式音频但返回 `output.audio.url`，则下载 WAV 并剥离 WAV 头后输出 PCM。
3. **MiniMax（`minimax`）**：默认模型 `speech-2.8-turbo`（可选 `speech-2.8-hd`）。
   - 复刻：① `POST {base}/files/upload`（`multipart/form-data`: `purpose: "voice_clone"`, `file`）→ 校验 `base_resp.status_code == 0` 取 `file.file_id`；② `POST {base}/voice_clone`（JSON: `file_id`, `voice_id`）→ 校验 `base_resp.status_code == 0` 返回该 `voice_id`。
   - 合成：`POST {base}/t2a_v2`（JSON: `model`, `text`, `stream: true`, `voice_setting: { voice_id, speed: 1.0, vol: 1.0, pitch: 0 }`, `audio_setting: { sample_rate: 24000, format: "pcm", channel: 1 }`, `output_format: "hex"`）→ SSE 逐包校验 `base_resp.status_code == 0`，解析 `data.audio`（Hex → PCM），忽略 `data.status == 2` 的全量重复尾包（仅在未收到增量包时作兜底）。

## 留给实现者决定的细节

- 录制音色时的实时计时显示与 3 秒下限 / 30 秒自动停止提示交互。
- 试听「我的声音」时的按钮禁用/恢复状态与清晰错误反馈文案（如未填 Key、未复刻音色、实名认证或余额提示）。
