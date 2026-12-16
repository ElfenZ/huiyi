# EchoAec：用回环轨消除麦克风轨里的外放回声

## 产品形态：huiyi_aec.dll

Windows 的「降低外放回声」不再启动 `EchoAec.exe` 子进程：`tools/EchoAec/build.py` 产出原生 DLL `huiyi_aec.dll`，随会译放在 `HuiYi.exe` 同目录，由 `src/HuiYi.Platform.Windows/ArchiveEchoCancellation.cs` 通过 P/Invoke 直接调用。安装包与便携 zip 只带这个 DLL，不带 `EchoAec.exe`。

DLL 只导出一个 C 入口，x64，无异常越过边界，每次调用自行创建 `EchoCanceller3`，不依赖可变的全局状态，可并发调用：

```c
// mode: 0 = linear，1 = full；三块缓冲长度相同（samples > 0），16 kHz 单声道 PCM16，互不重叠。
// 返回：0 成功；1 参数无效；2 初始化失败；3 处理失败。
int __cdecl huiyi_aec_process(int32_t mode, const int16_t* render, const int16_t* mic, int32_t samples, int16_t* clean);
```

两种模式共用 `Aec3.cpp` 的 `EchoCanceller3` 封装和 `EchoCore.cpp` 的整轨处理：按模式裁去固定算法延迟（`linear` 64 样本 / 4 ms，`full` 128 样本 / 8 ms），两轨补零冲出尾部有效样本，再裁回原始长度和起点，输出严格等长。C 入口之外不导出 WebRTC 内部符号（`huiyi_aec.def` 限定导出表，上游 `meson.build` 中使静态库标为 `dllexport` 的两个宏在构建时移除）。

DLL 与 `EchoAec.exe` 静态链接 MSVC 运行库（`/MT`），不依赖 `VCRUNTIME140.dll`、`VCRUNTIME140_1.dll`、`MSVCP140.dll` 或 UCRT 的 `api-ms-win-crt-*` 转发 DLL；PE 依赖表只有 `WINMM.dll` 和 `KERNEL32.dll`，目标机器无需另装 Visual C++ 运行库。产品层在 DLL 缺失、加载失败或返回非零时退回原始两轨直接相加，录音不丢。

## 单独生成去回声轨（命令行薄封装）

`EchoAec.exe` 保留为同一核心 `echo_aec_process_buffer` 的薄封装，给自测和本机对照用，不进安装包。等 EchoProbe 保存完成，再在 `huiyi` 目录的 PowerShell 中运行：

```powershell
& '.\artifacts\EchoAec\EchoAec.exe' 'D:\我的取样目录' --mode full
```

省略 `--mode` 等同于 `--mode linear`，与原版逐样本一致；产品归档固定用 `--mode full`。`full` 额外使用 AEC3 的非线性残余回声抑制和内置舒适噪声，不开启独立降噪、自动增益或高通模块。两次处理须使用各自的取样副本，或先另存上一次输出。

目录内须有 `render.wav` 和 `mic.wav`。两轨应来自同一时间线，等长、非空、16 kHz 单声道 PCM16。程序原样读取两轨，新建同目录的 `clean-mic.wav`，不运行识别或对照。用本地非同步目录；程序拒绝网络盘、链接和云端占位文件。运行不连网、不使用系统 AEC、不开麦、不播放，也不需要 .NET 运行时或任何外部 MSVC 运行库。

已有 `clean-mic.wav` 时返回错误。正常失败会删除本次临时文件；最后一步在同目录无覆盖改名，两个进程争用目标名时不会把对方的结果覆盖。强制结束进程或断电后，若留有 `clean-mic.wav.<PID>.tmp`，确认进程已停止后可删除。

## 用 EchoCompare 做正式三组对照

无需先单独运行 EchoAec。按 [EchoCompare 用法](../EchoCompare/README.md)，使用带正式 `diagnostic.json` 的 EchoProbe 取样目录，并用 `--aec` 指定旧版已验证的线性产物 `EchoAec-verified-linear.exe`。新版 `EchoAec.exe` 的 SHA-256 不在现版 EchoCompare 的允许列表中，`full` 目前只能单独运行：

```powershell
& '.\artifacts\EchoCompare\build\bin\EchoCompare\release_win-x64\EchoCompare.exe' 'D:\我的取样目录' --aec '.\artifacts\EchoAec\EchoAec-verified-linear.exe'
```

仅在指定 `--aec` 且通过校验时，EchoCompare 才会把本次验证过的双轨复制到新建的私有结果目录，在其 `aec` 子目录自动运行 EchoAec，并用新生成的 `aec/clean-mic.wav` 跑 `clean-dual`。省略 `--aec` 只跑 `raw-dual` 和 `raw-mix`。无论是否指定 `--aec`，EchoCompare 都不读取或改写取样目录根部已有的 `clean-mic.wav`。

## 处理与时间轴

核心每次送进成对的 160 样本（10 ms），先送回环参考，再处理麦克风。`Aec3.cpp` 直接构造 `webrtc::EchoCanceller3`，使用同一套内部延迟估计和自适应减法器。`linear` 取 `export_linear_aec_output`；`full` 取 `ProcessCapture` 的完整麦克风输出。

`linear` 的 `BlockFramer` 延迟为 64 样本（4 ms）；`full` 的残余抑制合成滤波器另加 64 样本，共 128 样本（8 ms）。`EchoCore.cpp` 的 `echo_aec_process_buffer` 按模式裁头，给两轨补零以冲出有效尾样本，再裁到原始长度和起点；命令行和 DLL 走同一个函数。终端打印补偿、补零、裁尾的样本数和本次写盘耗时。固定算法延迟与扬声器到麦克风的声学延迟不同；工具不会拉伸录音、校正两设备时钟漂移或修复丢块。

产品层 `ArchiveEchoCancellation` 用 `full` 模式。真实样本（185 s，16 kHz 单声道 PCM16，2,960,000 样本）经 DLL 路径产出的归档混音，与参考 `clean-mix.wav` 逐样本一致（0 差异，文件字节相同）。

## 合成自测

运行 `py -3.14 -B tools/EchoAec/selftest.py`。每个场景先跑 `EchoAec.exe` 再用同一输入直接调用 `huiyi_aec.dll`，逐样本断言两者一致；测试文件仅在 `artifacts/EchoDeps` 下临时生成并在结束时删除。

| 场景 | Windows x64 实测 |
| --- | --- |
| 已知延迟、仅远端 | 输入相关峰恢复 960 样本（60 ms）；跳过前 3 秒后，ERLE 64.67 dB |
| 仅近端 | 增益 +0.00 dB，零延迟相关系数 1.00000 |
| 双讲 | 预先让滤波器学习 4 秒。`linear` 近端增益约 0 dB，相关系数 0.99565，参考误差降低 17.51 dB；`full` 近端增益 −9.34 dB，相关系数 0.70540，参考误差反而增加 0.48 dB |
| 时间轴 | 两种模式下 1、32、33、96、97、159、160、161 样本的短文件都保留末样本位置，输出严格等长 |
| DLL 参数与并发 | 无效模式、空指针、非正长度均返回 1 且不改输出缓冲；4 个线程同时调用 full 模式，结果与顺序调用一致 |
| 异常 | 缺轨、错误采样率、双声道、异长、空轨、截断、目标已存在、无参数和 UNC 路径均拒绝；处理期间抢占输出名会保留占位文件和原双轨，删除本次半成品 |

ERLE 用仅远端段的输入与输出平方和之比计算。这里的回声由固定线性滤波器生成，无房间噪声和扬声器失真；64.67 dB 不能外推到真实会议。双讲结果也不代表从首帧就双讲或回声路径突变时的表现。是否进入实时阶段，仍以真实双轨的听感、近端词错率和重复句变化为准。

双模式自测记录见 `artifacts/EchoDeps/selftest-modes.log`；接入 DLL 后的自测记录见 `artifacts/EchoDeps/selftest-dll.log`。早期 EchoCompare 联跑见 `artifacts/EchoDeps/integration.log`，它早于当前 `--aec` 流程。

真实样本的离线测量脚本为 `tools/EchoAec/analyze_1216.py`，使用本机已安装的 NumPy，读取 `artifacts/EchoAnalysis-1216` 副本并要求 `artifacts/EchoAnalysis-1216-full` 尚不存在。测量记录见 `artifacts/EchoDeps/analysis-1216.log`。`full` 在仅远端段比 `linear` 再降 12.02 dB；在有参考的拼接双讲里，`full` 虽然压掉更多与回声成分同形的残留，但参考信噪比比 `linear` 低 2.97 dB，听感上本人声音会被轻微压低。命令行 `EchoAec.exe` 默认用 `linear`（与旧版逐样本一致）；产品归档 `ArchiveEchoCancellation` 用 `full`。

## 来源、重建与许可

```powershell
py -3.14 -B tools/EchoAec/build.py
```

用本机已有的 Python 和 Visual Studio 2022 C++ x64 Build Tools、Windows SDK、随 VS 的 Ninja。实测为 MSVC 19.44 / SDK 10.0.26100.0 / Ninja 1.12.1。脚本把下载、构建中间文件、临时目录、Meson 与 NuGet 缓存位置限定在 `artifacts/EchoDeps`；本项目实际不使用 NuGet 包。缺少固定归档时才下载，校验后才解包，Meson 以 `--wrap-mode=nodownload` 构建。输出到 `artifacts/EchoAec/huiyi_aec.dll`（产品）和 `artifacts/EchoAec/EchoAec.exe`（薄封装）。官方源码只加本工具的 Meson 目标，并在解包后移除上游 `meson.build` 中 `-DWEBRTC_LIBRARY_IMPL`、`-DWEBRTC_ENABLE_SYMBOL_EXPORT` 两行（上游 `rtc_export.h` 说明静态构建时 `RTC_EXPORT` 应为空，否则 DLL 导出表会带出 WebRTC 内部符号）；在 MSVC 上用 C++20、`/MT` 编译 APM、Abseil 和本工具，以支持上游使用的指定初始化器，并让产物不依赖外部 MSVC 运行库 DLL（静态链接 CRT 与 UCRT）。

| 固定输入 | SHA-256 |
| --- | --- |
| [freedesktop 官方 webrtc-audio-processing 2.1 源码包](https://www.freedesktop.org/software/pulseaudio/webrtc-audio-processing/webrtc-audio-processing-2.1.tar.xz) | `ae9302824b2038d394f10213cab05312c564a038434269f11dbf68f511f9f9fe` |
| [Abseil 20240722.0](https://github.com/abseil/abseil-cpp/releases/download/20240722.0/abseil-cpp-20240722.0.tar.gz) | `f50e5ac311a81382da7fa75b97310e4b9006474f9560ac46f54a9967f07d4ae3` |
| [Meson WrapDB Abseil 20240722.0-3 构建补丁](https://wrapdb.mesonbuild.com/v2/abseil-cpp_20240722.0-3/get_patch) | `12dd8df1488a314c53e3751abd2750cf233b830651d168b6a9f15e7d0cf71f7b` |
| [Meson 1.9.2 wheel](https://pypi.org/project/meson/1.9.2/#files)，仅构建用 | `1a284dc1912929098a6462401af58dc49ae3f324e94814a38a8f1020cee07cba` |

官方源码包的 604,192 字节与 SHA-512 均和 [Gentoo 固定版本 Manifest](https://github.com/gentoo/gentoo/blob/0ea1a3a24469a4dad3145ee2a04a68374be6761a/media-libs/webrtc-audio-processing/Manifest) 一致。两项 Abseil 哈希来自该源码包的 `subprojects/abseil-cpp.wrap`。Meson 哈希与 PyPI 元数据一致。未使用 SoundFlow 或预编译 APM DLL。

AEC3 源码证据在解包目录 `webrtc/modules/audio_processing/aec3/echo_canceller3.cc`：`ProcessCaptureFrameContent` 将 `BlockProcessor` 的线性输出交给 `linear_output_framer_`；`echo_remover.cc` 中 `FormLinearFilterOutput` 取自 AEC3 自适应减法器；`block_framer.cc` 用 `kBlockSize` 个零启动。`artifacts/EchoDeps/pe-inspection.txt` 记录两个产物的 x64 PE 与依赖：DLL 导出表只有 `huiyi_aec_process`；系统依赖只有 `WINMM.dll` 和 `KERNEL32.dll`（`/MT` 静态链接运行库）。本次交付的 `huiyi_aec.dll`（532,992 字节）SHA-256 为 `f47a8bca7b25521936a1698ff0920a735ba32c4e3063b0ad7031b9d6b8616a36`，薄封装 `EchoAec.exe`（661,504 字节）为 `7184fc99a5d684f60872700f2e62fb80e37a200e0fb1abb90c18c144066be70b`；保留给 EchoCompare 的旧版静态产物 `EchoAec-verified-linear.exe` SHA-256 为 `9ba5fa9927976b132354af9db05401181e834bb3c69f6b592c16afabe73a246f`。

本地 NOTICE：官方源码的 `COPYING` 与 `webrtc/LICENSE` 是 BSD 3-Clause 条款，另有 `webrtc/PATENTS`；二进制再分发须保留版权、条件和免责声明。Abseil `LICENSE` 是 Apache-2.0；AEC3 实际链接了 `webrtc/common_audio/third_party/ooura` 的 Ooura FFT（宽松许可，要求提及该包）。完整声明已并入仓库根 `NOTICE`。源码树还含 `webrtc/third_party/pffft/LICENSE`、`webrtc/third_party/rnnoise/COPYING`；Meson 构建工具附有 Apache-2.0 `COPYING`；这些未进入当前链接产物。原文均保留在隔离依赖目录。正式分发前仍需在干净机器验证安装与更新。
