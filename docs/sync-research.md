# 会译（HuiYi）Windows ↔ Android 完全免费跨端数据共享方案调研

> 调研日期：2026-11-30  
> 适用范围：`HuiYi.Core`、`HuiYi`（Windows）、`HuiYi.Android`（Android）  
> 核心目标：**开发者零服务器成本、用户零订阅费、国内网络稳定直连、严格遵守本地隐私与密钥安全红线**

---

## 1. 背景与硬性约束

会译已同时提供 Windows 桌面端与 Android 手机端，且底层共用 `HuiYi.Core`。实现双端数据共享时，必须严格遵守项目既有原则（参见 `AGENTS.md`）：

1. **完全免费**：无官方中心化同步服务器，开发者不承担带宽/存储账单，用户不花订阅费。
2. **隐私红线**：
   - API Key 仅存在本机硬件加密存储（Windows DPAPI / Android Keystore），**默认绝不上传或明文同步**。
   - 会议录音（临时音频）与 `debug.log` 绝不上传。
3. **格式兼容**：单场会议的 `session.json` 保持与 Cicada 格式兼容（camelCase、无小数秒的 ISO-8601 UTC 时间）。
4. **国内网络可用**：不能强依赖需要代理的境外服务（如 Google Drive、GitHub API）。

---

## 2. 现有本地数据资产盘点

会译的数据全部为轻量级纯文本 JSON（不含模型与临时音频，一名重度用户一年 500 场会议压缩后总计仅 **10–15 MB**）：

| 数据文件 | 源码位置 | 典型单份体量 | 同步范围与合并粒度 |
|---|---|---|---|
| `Sessions/<id>/session.json` | `src/HuiYi.Core/Sessions.cs` | 1 小时会议约 30–100 KB（gzip 后 10–30 KB） | **仅同步已结束会议**；正在录制中的 `LiveId` 绝不参与上传；按单场会议粒度增量同步 |
| `Sessions/organization.json` | `src/HuiYi.Core/SessionOrganization.cs` | < 5 KB | 按分组 `Id` + 会议归档状态条目级合并 |
| `glossary.json` | `src/HuiYi.Core/Glossary.cs` | 几 KB – 几十 KB | 按词条 `Id`（`GlossaryTerm.Id`）及分组作用域条目级合并 |
| `templates.json` | `src/HuiYi.Core/NoteTemplates.cs` | 几 KB | 按用户自定义模板 `Id` 条目级合并（内置只读模板不同步） |
| `settings.json` | `src/HuiYi.Core/Settings.cs` | ~2 KB | **拆分为「跨端通用偏好」与「设备私有设置」**（见下表） |
| `keys/<service id>.key` | `src/HuiYi.Platform.Windows/` & `src/HuiYi.Android/` | < 1 KB | **默认不同步**；仅支持局域网扫码一次性离线导入，或开启端到端加密（E2EE）后由用户显式勾选 |
| 离线模型 / 临时录音 / `debug.log` | `ModelStore` / 临时目录 | 160–375 MB+ | **永不同步**（各端按需从镜像下载） |

### `settings.json` 字段拆分建议

- **可跨端同步（用户偏好）**：`Target`、`TranslationOn`、`MachineTranslator`、`SpeakerVoices`、`RedoSpeakers`、`SpeakerDisplay`、`SpeakerNameKeywords`、`LiveNotes`、`GlossaryOn`、`GlossaryAiCheck`、`DefaultTemplateId`、`NotesLanguage`、`Providers`（仅服务名称、Endpoint、模型名等非密钥元数据，不含 Key）。
- **严格保留在单设备（设备私有）**：`ListenMic`、`ListenMicId`、`HideFromCaptures`、`Display`、`SubtitleFontSize`、`SpeakEnabled`、`SpeakKey`、`SpeakTarget`、`Voices`、`SpeakMonitor`、`SpeakRouteMic`、`SpeakMicId`、`SpeakSavedMicId`、`FollowMeetingApps`、`LaunchAtLogin`、`AsrModel`、`AsrLanguage`、`TrayClickStarts`、`OnboardingDone`。

---

## 3. 六种「完全免费」跨端同步方案横向对比

| 方案 | 开发者成本 | 用户成本 | 国内直连 | 跨网络同步 | 上手门槛 | 隐私可控度 | 综合推荐度 |
|---|---|---|---|---|---|---|---|
| **1. WebDAV（坚果云 / NAS / Alist・OpenList / Nextcloud）** | 0 | 0 | ✅ 极佳 | ✅ 支持 | ⭐⭐ 中（填地址+应用密码） | ⭐⭐⭐（加 E2EE 达 ⭐⭐⭐⭐⭐） | **★★★★★ 首选主力** |
| **2. 局域网直连（mDNS / UDP 发现 + 扫码配对 + 本地 HTTP 增量）** | 0 | 0 | ✅ 纯内网 | ❌ 需同 Wi-Fi（或用户自用 Tailscale） | ⭐ 极低（扫码即用） | ⭐⭐⭐⭐⭐ 不出内网 | **★★★★★ 绝佳搭档** |
| **3. S3 兼容对象存储（Cloudflare R2 / 阿里云 OSS / 腾讯云 COS / MinIO）** | 0 | 0（R2 永久免费 10 GB + 无限出站） | 🟡 R2 需绑卡且国内偶有波动；OSS/COS 极稳 | ✅ 支持 | ⭐⭐⭐ 偏高（填 Endpoint / AK / SK） | ⭐⭐⭐（加 E2EE 达 ⭐⭐⭐⭐⭐） | **★★★★☆ 极客进阶** |
| **4. 个人网盘 OAuth（OneDrive AppFolder / Google Drive）** | 0（需长期维护开发者应用审核） | 0（5 GB / 15 GB 免费） | ❌ Google 不通；OneDrive 偶有波动 | ✅ 支持 | ⭐ 极低（一键登录） | ⭐⭐⭐ | **★★★☆☆ 适合海外用户** |
| **5. GitHub 私有仓库（Contents API / Gist）** | 0 | 0（无限私有库） | ❌ 国内直连不稳定 | ✅ 支持 | ⭐⭐⭐ 需建库 + PAT | ⭐⭐⭐ | **★★☆☆☆ 仅限程序员** |
| **6. 外部目录托管（Syncthing / 网盘同步盘）** | 0 | 0 | ✅ | ✅ | ⭐⭐⭐⭐ 需装第三方软件；Android 11+ SAF 权限与性能差 | ⭐⭐⭐⭐⭐ | **★★☆☆☆ Android 体验差** |

### 主流免费存储配额与实测限制核查（2026）

1. **坚果云免费版 WebDAV**（国内最普及）：
   - 上传流量：**1 GB / 月**；下载流量：**3 GB / 月**。
   - 频率限制：**每 30 分钟最多 600 次请求**（超限返回 `503`）。
   - 目录限制：单次目录请求文件/文件夹总数上限 **750 个**，单文件上限 500 MB。
   - **对会译的启示**：流量完全够用（百场会议不足 5 MB），但**绝不能使用 `PROPFIND` 全目录扫描**，必须改为单清单驱动架构（见第 5 节）。
2. **Cloudflare R2 永久免费额度（Standard 存储）**：
   - 存储：**10 GB / 月**。
   - 写入/列举（Class A）：**100 万次 / 月**；读取（Class B）：**1,000 万次 / 月**。
   - 出站流量（Egress）：**永久免费、不限流量**（需绑卡开通，超出免费额才按量计费）。
   - 同时一套 S3 签名客户端可无缝兼容阿里云 OSS、腾讯云 COS、MinIO、RustFS、Backblaze B2。

---

## 4. 推荐总体架构：`ISyncTransport` 抽象 + 双核心通道

在 `HuiYi.Core` 中构建零第三方重型依赖的同步层（Windows 与 Android 100% 复用代码），将「同步算法」与「传输通道」解耦：

```text
HuiYi.Core/Sync/
├── SyncEngine.cs            # 增量比对、条目级合并、墓碑清理、冲突处理
├── SyncManifest.cs          # manifest.json 清单模型与状态追踪
├── SyncCrypto.cs            # 可选端到端加密（AES-256-GCM + PBKDF2-SHA256）
├── ISyncTransport.cs        # 统一读写接口（Get / Put / Delete / TestConnection）
├── WebDavTransport.cs       # 阶段一：纯 HttpClient 实现 WebDAV（零 NuGet 依赖）
├── LanSyncTransport.cs      # 阶段二：局域网扫码配对 + 轻量本地 HTTP 同步
└── S3Transport.cs           # 阶段三：AWS SigV4（兼容 R2 / OSS / COS / MinIO）
```

### 为什么「WebDAV + 局域网直连」组合最契合会译？

- **WebDAV 解决跨网络、随时随地自动同步**：兼容坚果云、飞牛/群晖/极空间 NAS、Alist/OpenList、123 云盘、Nextcloud；配置页可内置「坚果云 / 飞牛 NAS / 群晖 / 自定义」预设，降低用户填写门槛。
- **局域网直连解决零账号、极致隐私与快速配对**：
  - 电脑端生成二维码（包含局域网 IP、端口、一次性配对令牌/指纹），手机扫码建立信任；同一 Wi-Fi 下毫秒级双向增量同步，数据完全不出局域网。
  - **额外价值**：可顺带提供「**电脑配置一键扫码同步到手机**」，通过局域网加密通道把已配好的 AI 服务与 Key 一次性传给手机，彻底省去手机端手输 API Key 的痛点。

---

## 5. 关键技术设计与避坑指南

### 5.1 单清单架构（彻底规避坚果云频控与 750 文件上限）

远端目录布局采用「**1 个总清单 + 按年月分桶 + gzip 压缩**」：

```text
/HuiYiSync/
├── manifest.json                  # 全局清单（所有实体 id、updatedAt、sha256、deleted）
├── meta/
│   ├── organization.json.gz       # 分组与归档
│   ├── glossary.json.gz           # 词库
│   ├── templates.json.gz          # 自定义模板
│   └── settings.json.gz           # 跨端通用偏好（已剥离设备私有字段）
└── sessions/
    ├── 2026-11/<syncId>.json.gz
    └── 2026-12/<syncId>.json.gz
```

每次同步流程：
1. 客户端先执行 **1 次 `GET manifest.json`**，与本地 `sync-state.json` 对比。
2. 若远端和本地均无变更，直接结束——**总请求数仅 1 次**，永不触发坚果云 600 次/30 分钟限流。
3. 若有新增/修改，仅拉取或上传差异文件，合并完成后写回新版 `manifest.json`（使用 `ETag` / `If-Match` 做乐观锁，避免两台设备同时写清单产生竞态）。
4. 按 `yyyy-MM` 分桶存放会议文件，彻底避开单目录 750 文件上限。

### 5.2 Session ID 防撞与删除同步（Tombstone）

- **现状风险**：`Sessions.cs` 当前以本地时间 `yyyyMMdd-HHmmss` 生成会议目录 ID，双端跨时区或同一秒开会存在撞 ID 风险；且 `SessionPackage.ImportFromStream` 会重新生成新 ID，不能直接用于去重。
- **改进设计**：
  - 本地维护 sidecar 状态文件（不破坏 `session.json` 对 Cicada 的兼容性），为每场会议分配稳定全局 `syncId`（如 `yyyyMMdd-HHmmss-<6位随机>` 或 UUID），新会议创建时可直接带上短随机后缀。
  - 删除会议/词条/模板时，在 `manifest.json` 中写入**软删除墓碑（`deleted: true, updatedAt: ...`）**保留 90 天，防止 A 端删除后被 B 端重新推回。

### 5.3 合并策略（杜绝双端互相覆盖丢数据）

| 资产类型 | 合并策略 | 说明 |
|---|---|---|
| 单场会议（`session.json`） | 按单场会议 `updatedAt` 合并；如两端都修改了同一场已完成会议的元数据（标题、发言人姓名、纪要），优先按字段取较新时间戳 | 录制中的 `LiveId` 不进入同步队列，待 `End()` 完成后入队 |
| 词库（`glossary.json`） | 按 `GlossaryTerm.Id` 条目级三路合并 + 软删除墓碑 | 手机新增词条 A + 电脑新增词条 B → 合并后同时保留 A 和 B |
| 自定义模板（`templates.json`） | 按 `NoteTemplate.Id` 条目级三路合并 + 软删除墓碑 | 同上 |
| 分组与归档（`organization.json`） | 按 `Group.Id` 及 `sessionId` 条目级合并 | 同上 |
| 跨端偏好（`settings.json`） | 按字段最后修改时间合并，严格过滤设备私有字段 | 电脑的麦克风 ID、Windows 语音不会污染手机 |

### 5.4 可选端到端加密（E2EE）

- 用户在设置中可选输入一个「同步加密口令」（存本机 DPAPI / Android Keystore，绝不上传）。
- 密钥派生：`PBKDF2-HMAC-SHA256`（至少 200,000 次迭代 + 远端保存的随机 16 字节 `salt`）。
- 加密格式：每个同步对象先 gzip 压缩，再用 `AES-256-GCM`（每次写入随机 12 字节 nonce）加密，确保云盘/对象存储服务商无法读取任何会议内容，且具备防篡改完整性校验。
- 远端保存一份极小的 `keycheck.enc` 用于新设备接入时立即校验口令是否正确，避免错误口令写坏数据。

---

## 6. 建议分阶段实施路线

1. **P1（基础内核 + WebDAV + E2EE）**
   - 在 `HuiYi.Core` 实现 `SyncEngine`、`SyncManifest`、`SyncCrypto`、`WebDavTransport`（内置坚果云 / 群晖 / 飞牛 / 自定义预设）。
   - Windows 与 Android 设置页新增「跨端同步」区块，支持「测试连接 / 立即同步 / 会议结束后自动同步」。
   - 配套完整单元测试（双端并发合并、墓碑删除、断网重试、E2EE 错口令拦截、设备私有字段隔离）。
2. **P2（局域网扫码直连 + 一键同步 AI Key）**
   - 实现 `LanSyncTransport`：Windows 端二维码配对 + 局域网轻量同步服务；Android 端扫码直连。
   - 支持局域网一次性加密同步 AI 服务配置与 API Key，解决手机端手动粘贴 Key 的痛点。
3. **P3（按需扩展 S3 / Cloudflare R2）**
   - 复用 `ISyncTransport` 新增 `S3Transport`，覆盖使用 R2 免费额度或国内 OSS/COS/MinIO 的进阶用户。
