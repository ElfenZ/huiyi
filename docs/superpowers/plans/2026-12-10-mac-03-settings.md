# Mac 第 3 阶段：设置、模板、词库、同步

设计见 `docs/superpowers/specs/2026-12-10-mac-app-design.md` §6。本阶段把 Windows 的设置窗口和它打开的窗口移到 Mac，结构一一对应；同步、密钥、配对码都在 Core，只移界面。

## 范围

| Windows | Mac | 说明 |
|---|---|---|
| `SettingsWindow.xaml(+.cs)` | `SettingsWindow.axaml(+.cs)` | 字幕（收听麦克风、本地/远程识别、模型下载切换删除、精修、翻译、显示、发言人、触发词、声纹库、词库）、AI 服务、会议、云同步、通用 |
| 触发词对话框（设置内联） | `Dialogs/KeywordsWindow.cs` | 卡片式对话框 |
| `TemplateWindow.xaml(+.cs)` | `TemplateWindow.cs` | 模板中心：内置 / 我的、编辑、复制、删除、设为默认 |
| `GlossaryWindow.xaml(+.cs)` | `GlossaryWindow.cs` | 词库：搜索、编辑、分组范围、导入导出 CSV |
| `GlossaryCandidatesWindow` `GroupScopeWindow` | `Dialogs/` 同名 | 候选词、词条适用的分组 |
| `ScratchpadWindow` | `ScratchpadWindow.cs` | 随手记（记录窗口「展开编辑」） |
| `PairingWindow` | `Dialogs/PairingWindow.cs` | 同步配置到手机：二维码 + 配对码 |

不在本阶段（对应设置项先不显示，免得开关存了却不起作用）：同声传译整页（第 5 阶段）；「会议软件挂断后自动结束」与「开会检测提醒」（第 4 阶段，需要会议进程检测）；「登录后自动启动」与「检查更新」（第 6 阶段）。「单击图标直接开始收听」在 Mac 上不适用：单击菜单栏图标打开的是菜单。

Mac 差异：
- 「同时收听麦克风」的设备列表用 `MacAudioDevices.Inputs()`；切换从下一场会议生效。
- 「打开数据文件夹 / 查看运行日志」用 `open`；数据目录 `~/Library/Application Support/HuiYi`。
- 「共享屏幕时隐藏」对应 `NSWindow.sharingType = none`（第 1 阶段已实现；设置改动后由新增的 `App.ApplyCapturable` 对面板和字幕重新应用）。

## 步骤

1. `TemplateWindow`、`GlossaryWindow` + 候选词 + 分组范围；菜单栏「纪要模板」「词库」与记录窗口的工具按钮接上。
2. `ScratchpadWindow`；记录窗口「展开编辑」接上。
3. `SettingsWindow` 各页 + 触发词对话框 + `PairingWindow`；`App.OpenSettings(tab)` 接上；菜单栏「设置」、记录窗口齿轮接上。
4. `--snapshot` 加 settings-*、templates、glossary、scratchpad、pairing；新文案五种语言；Mac 单测、Windows 交叉编译、真机走一遍。
