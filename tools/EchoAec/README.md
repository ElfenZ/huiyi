# EchoAec：用回环轨消除麦克风轨里的外放回声

## 单独生成去回声轨

只需要一条去回声轨时，等 EchoProbe 保存完成，再在 `huiyi` 目录的 PowerShell 中运行：

```powershell
& '.\artifacts\EchoAec\EchoAec.exe' 'D:\我的取样目录'
```

目录内须有 `render.wav` 和 `mic.wav`。两轨应来自同一时间线，等长、非空、16 kHz 单声道 PCM16。程序原样读取两轨，新建同目录的 `clean-mic.wav`，不运行识别或对照。用本地非同步目录；程序拒绝网络盘、链接和云端占位文件。运行不连网、不使用系统 AEC、不开麦、不播放，也不需要 .NET 运行时。

已有 `clean-mic.wav` 时返回错误。正常失败会删除本次临时文件；最后一步在同目录无覆盖改名，两个进程争用目标名时不会把对方的结果覆盖。强制结束进程或断电后，若留有 `clean-mic.wav.<PID>.tmp`，确认进程已停止后可删除。

## 用 EchoCompare 做正式三组对照

无需先单独运行 EchoAec。按 [EchoCompare 用法](../EchoCompare/README.md)，使用带正式 `diagnostic.json` 的 EchoProbe 取样目录，并用 `--aec` 指定已验证的 `EchoAec.exe`：

```powershell
& '.\artifacts\EchoCompare\build\bin\EchoCompare\release_win-x64\EchoCompare.exe' 'D:\我的取样目录' --aec '.\artifacts\EchoAec\EchoAec.exe'
```

仅在指定 `--aec` 且通过校验时，EchoCompare 才会把本次验证过的双轨复制到新建的私有结果目录，在其 `aec` 子目录自动运行 EchoAec，并用新生成的 `aec/clean-mic.wav` 跑 `clean-dual`。省略 `--aec` 只跑 `raw-dual` 和 `raw-mix`。无论是否指定 `--aec`，EchoCompare 都不读取或改写取样目录根部已有的 `clean-mic.wav`。

## 处理与时间轴

程序每次送进成对的 160 样本（10 ms），先送回环参考，再处理麦克风。`Aec3.cpp` 直接构造 `webrtc::EchoCanceller3`，用其内部延迟估计及自适应减法器，取 `export_linear_aec_output` 提供的线性消回声输出。输出没有经过 AEC3 的非线性残余抑制器，也没有独立 NS 或 AGC。保留线性输出是有意选择：同一合成双讲样本上，默认全输出的近端衰减是 9.34 dB。

这条线性路径的 `BlockFramer` 延迟为 64 样本，即 4 ms。程序裁去前 64 个输出样本，末尾给两轨补零以冲出有效尾样本，再丢弃超出输入长度的输出。输出样本数和起点与输入相同。终端打印补零数、裁尾数和本次处理写盘耗时。4 ms 是固定算法延迟，与扬声器到麦克风的声学延迟不同；工具不会拉伸录音、校正两设备时钟漂移或修复丢块。

## 合成自测

运行 `py -3.14 -B tools/EchoAec/selftest.py`。测试文件仅在 `artifacts/EchoDeps` 下临时生成并在结束时删除。

| 场景 | Windows x64 实测 |
| --- | --- |
| 已知延迟、仅远端 | 输入相关峰恢复 960 样本（60 ms）；跳过前 3 秒后，ERLE 64.67 dB |
| 仅近端 | 增益 +0.00 dB，零延迟相关系数 1.00000 |
| 双讲 | 预先让滤波器学习 4 秒；双讲期间近端增益约 0 dB、与近端参考的相关系数 0.99565、相对原麦克风的参考误差降低 17.51 dB |
| 时间轴 | 1、64、96、97、159、160、161 样本的短文件都保留末样本位置，输出严格等长 |
| 异常 | 缺轨、错误采样率、双声道、异长、空轨、截断、目标已存在、无参数和 UNC 路径均拒绝；处理期间抢占输出名会保留占位文件和原双轨，删除本次半成品 |

ERLE 用仅远端段的输入与输出平方和之比计算。这里的回声由固定线性滤波器生成，无房间噪声和扬声器失真；64.67 dB 不能外推到真实会议。双讲结果也不代表从首帧就双讲或回声路径突变时的表现。是否进入实时阶段，仍以真实双轨的听感、近端词错率和重复句变化为准。

早期兼容性联跑使用了 944,311 样本的合成语音双轨：EchoAec 输出同样长度，当时的 EchoCompare 跑完三组。这份记录早于当前 `--aec` 流程。原始记录见 `artifacts/EchoDeps/selftest.log` 与 `artifacts/EchoDeps/integration.log`。

## 来源、重建与许可

```powershell
py -3.14 -B tools/EchoAec/build.py
```

用本机已有的 Python 和 Visual Studio 2022 C++ x64 Build Tools、Windows SDK、随 VS 的 Ninja。实测为 MSVC 19.44 / SDK 10.0.26100.0 / Ninja 1.12.1。脚本把下载、构建中间文件、临时目录、Meson 与 NuGet 缓存位置限定在 `artifacts/EchoDeps`；本项目实际不使用 NuGet 包。缺少固定归档时才下载，校验后才解包，Meson 以 `--wrap-mode=nodownload` 构建。官方源码只加本工具的 Meson 目标；在 MSVC 上用 C++20 编译 APM 和 Abseil，以支持上游使用的指定初始化器。

| 固定输入 | SHA-256 |
| --- | --- |
| [freedesktop 官方 webrtc-audio-processing 2.1 源码包](https://www.freedesktop.org/software/pulseaudio/webrtc-audio-processing/webrtc-audio-processing-2.1.tar.xz) | `ae9302824b2038d394f10213cab05312c564a038434269f11dbf68f511f9f9fe` |
| [Abseil 20240722.0](https://github.com/abseil/abseil-cpp/releases/download/20240722.0/abseil-cpp-20240722.0.tar.gz) | `f50e5ac311a81382da7fa75b97310e4b9006474f9560ac46f54a9967f07d4ae3` |
| [Meson WrapDB Abseil 20240722.0-3 构建补丁](https://wrapdb.mesonbuild.com/v2/abseil-cpp_20240722.0-3/get_patch) | `12dd8df1488a314c53e3751abd2750cf233b830651d168b6a9f15e7d0cf71f7b` |
| [Meson 1.9.2 wheel](https://pypi.org/project/meson/1.9.2/#files)，仅构建用 | `1a284dc1912929098a6462401af58dc49ae3f324e94814a38a8f1020cee07cba` |

官方源码包的 604,192 字节与 SHA-512 均和 [Gentoo 固定版本 Manifest](https://github.com/gentoo/gentoo/blob/0ea1a3a24469a4dad3145ee2a04a68374be6761a/media-libs/webrtc-audio-processing/Manifest) 一致。两项 Abseil 哈希来自该源码包的 `subprojects/abseil-cpp.wrap`。Meson 哈希与 PyPI 元数据一致。未使用 SoundFlow 或预编译 APM DLL。

AEC3 源码证据在解包目录 `webrtc/modules/audio_processing/aec3/echo_canceller3.cc`：`ProcessCaptureFrameContent` 将 `BlockProcessor` 的线性输出交给 `linear_output_framer_`；`echo_remover.cc` 中 `FormLinearFilterOutput` 取自 AEC3 自适应减法器；`block_framer.cc` 用 `kBlockSize` 个零启动。`artifacts/EchoDeps/pe-inspection.txt` 记录 x64 PE 与系统依赖 `WINMM.dll`、`KERNEL32.dll`。本次交付是单个 680,448 字节的静态链接 EXE，SHA-256 为 `9ba5fa9927976b132354af9db05401181e834bb3c69f6b592c16afabe73a246f`。

本地 NOTICE：官方源码的 `COPYING` 与 `webrtc/LICENSE` 是 BSD 3-Clause 条款，另有 `webrtc/PATENTS`；二进制再分发须保留版权、条件和免责声明。Abseil `LICENSE` 是 Apache-2.0。源码树还含 `webrtc/third_party/pffft/LICENSE`、`webrtc/third_party/rnnoise/COPYING`；Meson 构建工具附有 Apache-2.0 `COPYING`。原文均保留在隔离依赖目录。此 EXE 仅供第一阶段本机对比；正式分发前还需按实际链接对象核对第三方 NOTICE 和工具链条款，并在干净机器验证安装与更新。
