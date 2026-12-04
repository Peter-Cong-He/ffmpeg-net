# FFmpegNet — .NET 10 直接调用 FFmpeg 原生库

[![ci](https://github.com/Peter-Cong-He/ffmpeg-net/actions/workflows/ci.yml/badge.svg)](https://github.com/Peter-Cong-He/ffmpeg-net/actions/workflows/ci.yml)
[![license: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/)
[![platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20Linux%20arm64-lightgrey)](docs/FFmpeg-Net-集成说明书.md)

**镜像**：GitHub <https://github.com/Peter-Cong-He/ffmpeg-net> ｜ Gitee <https://gitee.com/hecong250/ffmpeg-net>

不启动 `ffmpeg.exe`，在进程内用 P/Invoke 直接调用 `libavcodec` / `libavformat` / `libswscale` / `libswresample` / `libavfilter`：逐帧拿 YUV/PCM、精确控制时间戳、自定义 IO、可取消、可并发。

- **零 NuGet 依赖**：只有 .NET 10 + FFmpeg 共享库。
- **ABI 自动生成**：偏移表从 FFmpeg 头文件生成（`tools/gen_abi.py`），不是手抄的魔法数字。
- **版本自适应**：同一份程序集同时支持 `avcodec-63.dll`（FFmpeg 9.x）与 `avcodec-61.dll`（7.x），已在两套 DLL 上跑通全部测试。
- **启动自检**：偏移不匹配时立刻抛异常，而不是几分钟后内存损坏。
- **线程安全**：每个原生对象一个 `SafeHandle` + 一把锁，文档写清哪些能跨线程。
- **完整流水线**：解封装 → 解码 → 缩放/重采样/滤镜 → 编码 → 封装 → 转码 → 批量并行。
- **自定义 IO**：`Demuxer.Open(Stream)` / `Muxer.Create(Stream, format)` 直接读内存流、写 `MemoryStream`，不落临时文件。
- **设备 H.264 现成封装**：`H264StreamTranscoder.ToMemoryStream(mp4)` 输出 360×640 / 25fps / baseline 3.0 / Annex B 裸流。
- **RTP 推流**：`RtpPublisher.Publish(...)` 按 PTS 实时节奏推送，自动生成 SDP，支持音视频双端口或 PS over RTP，写失败自动重连。
- **按对端 SDP 推流**：`SdpRtpPublisher.Publish(input, peerSdp)` 解析对端 SDP 的地址/端口/PT/编码（含 H.264 `profile-level-id`、Opus/PCMU 采样率），先转码成它要求的格式再按该 PT 推送；`Inspect(sdp)` 可先干跑确认。

## 快速开始

```powershell
# 0) 克隆
git clone https://github.com/Peter-Cong-He/ffmpeg-net.git
cd ffmpeg-net

# 1) 取共享库（官方 prebuilt，含头文件；默认解析当前可用的最新 9.x，并按平台自动选择）
./scripts/fetch-ffmpeg.ps1                 # 当前平台（Windows -> win64，Linux 按 uname -m 判断）
./scripts/fetch-ffmpeg.ps1 -Os linux-amd64 # Linux x86_64   -> third_party/ffmpeg-9.1-linux64
./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 # Linux ARM64    -> third_party/ffmpeg-9.1-linuxarm64
./scripts/fetch-ffmpeg.ps1 -All            # 三种目标一次拉齐（缺失的会跳过并告警）
./scripts/fetch-ffmpeg.ps1 -List           # 看看当前 release 到底有哪些版本/目标/大小/GPL 或 LGPL
./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 -Variant lgpl    # 换成 LGPL 变体（不含 x264/x265）
./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 -DryRun          # 只解析并打印，不下载
./scripts/fetch-ffmpeg.ps1 -Version 8.1 -Tag autobuild-2026-11-30-12-34  # 固定到某次构建

# 2) 编译（-m:1 是必须的，见说明书 4.2）
./scripts/build.ps1

# 3) 跑测试（29 个用例，含并发、内存、Stream 自定义 IO 与 RTP）
./scripts/test.ps1
```

> 若系统禁止运行未签名脚本（`UnauthorizedAccess` / `PSSecurityException`），用
> `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1` 运行，或先
> `Set-ExecutionPolicy -Scope Process Bypass`。

> **IDE 要求**：请用 **Visual Studio 2026（MSBuild 18+）** 打开。VS 2022 会报
> `error : 找不到指定的 SDK"Microsoft.NET.Sdk"` —— 真正原因是 .NET 10 SDK 要求 MSBuild ≥ 18.0，
> 而 VS 2022 只有 17.x。排查与修复见[说明书第 18 章](docs/FFmpeg-Net-集成说明书.md#18-在-visual-studio-中打开工程排错)。

```csharp
using FFmpegNet;
using FFmpegNet.Interop;

FFmpegRuntime.Initialize(new FFmpegOptions { NativeDirectory = @"D:\ffmpeg\bin" });

// 探测
MediaInfo info = MediaInfo.Probe(@"sample.mp4");
Console.WriteLine($"{info.Duration} {info.Video?.CodecName} {info.Video?.Width}x{info.Video?.Height}");

// 逐帧解码
using var demuxer = Demuxer.Open(@"sample.mp4");
using var decoder = Decoder.Create(demuxer.Info.Video!);
using var packet = new Packet();
while (demuxer.TryReadPacket(packet))
{
    if (packet.StreamIndex != demuxer.Info.Video!.Index) continue;
    decoder.Decode(packet, frame =>
        Console.WriteLine($"{frame.Width}x{frame.Height} pts={frame.Pts} t={frame.PresentationTime}"));
}

// 转码
TranscodeResult result = Transcoder.Transcode(@"sample.mp4", @"out.mp4",
    new TranscodeOptions { Width = 640, Height = 360, Crf = 28, Preset = "veryfast" });
Console.WriteLine(result);

// MP4 上传流 -> 内存里的 H.264 裸流（Annex B，不落盘，参数对齐 ffmpeg 命令行）
using Stream mp4 = File.OpenRead(@"sample.mp4");
using MemoryStream h264 = H264StreamTranscoder.ToMemoryStream(mp4);
Console.WriteLine($"{h264.Length} bytes, position={h264.Position}");

// RTP 推流（实时节奏 + SDP；音视频各一个端口）
RtpPublishResult pushed = RtpPublisher.Publish(@"sample.mp4", new RtpOptions
{
    Host = "192.168.1.20",
    VideoPort = 5004,
    AudioPort = 5006,
    SdpFile = @"stream.sdp",
    Width = 1280,
    Height = 720,
    FrameRate = 25,
    Preset = "veryfast",
    Tune = "zerolatency",
});
Console.WriteLine(pushed);
```

示例命令行：

```powershell
$env:FFMPEG_NATIVE_DIR = "third_party\ffmpeg-9.1-win64\ffmpeg-n9.1-latest-win64-gpl-shared-9.1\bin"
dotnet samples\FFmpegNet.Demo\bin\Debug\net10.0\FFmpegNet.Demo.dll info
dotnet ...\FFmpegNet.Demo.dll probe   assets\sample-720p.mp4
dotnet ...\FFmpegNet.Demo.dll frame   assets\sample-720p.mp4 out.jpg 0.5
dotnet ...\FFmpegNet.Demo.dll decode  assets\sample-720p.mp4 60
dotnet samples\FFmpegNet.Demo\bin\Debug\net10.0\FFmpegNet.Demo.dll transcode assets\sample-720p.mp4 out.mp4 640 360 30
dotnet ...\FFmpegNet.Demo.dll h264      assets\sample-720p.mp4 360_640.264 360 640
dotnet ...\FFmpegNet.Demo.dll rtp       assets\sample-720p.mp4 127.0.0.1 5004 5006 stream.sdp
dotnet ...\FFmpegNet.Demo.dll batch   in\ out\ 4
dotnet ...\FFmpegNet.DirectoryToH264.dll assets --out out\h264
dotnet ...\FFmpegNet.DirectoryToH264.dll assets\sample-720p.mp4
```

单文件或目录转 H.264（每个文件的结果写入 `MemoryStream`）的完整示例见
[samples/FFmpegNet.DirectoryToH264](samples/FFmpegNet.DirectoryToH264/README.md)。

## 文档

完整的调用方式、参数含义、时间戳/格式细节、线程安全设计与 30 条踩坑清单：

- [docs/FFmpeg-Net-集成说明书.md](docs/FFmpeg-Net-集成说明书.md)

## 已验证版本

| FFmpeg | lavu | lavc | lavf | lavfi | ABI profile | 测试 |
|--------|------|------|------|-------|-------------|------|
| n9.1（当前 `latest` 构建） | 61 | 63 | 63 | 12 | `61.63` | 29/29 |
| n9.0.2-dev（初始验证版本） | 61 | 63 | 63 | 12 | `61.63` | 29/29 |
| 7.1.1（conda-forge） | 59 | 61 | 61 | 10 | `59.61` | 19/19 |

9.0 与 9.1 共用同一张 ABI 表：同主版本内 FFmpeg 只往结构体尾部追加字段，我们用到的偏移逐字段一致，
只有 `AVCodecContext`/`AVFormatContext` 的尾部大小各增长 8 字节（本库从不自行分配这两个结构体，因此无影响）。
9.x 的枚举/偏移由 `tools/gen_abi.py` 从 9.1 头文件生成，9.0 与 9.1 的 DLL 都跑通了完整测试。

上表是在 Windows x64 上实测的结果。Linux 复用同一张表（同主版本），代码已做平台适配，但**尚未在 Linux 实机验证**——
部署到 Linux/ARM64 前请按[说明书第 20 章](docs/FFmpeg-Net-集成说明书.md#20-linux--arm64-移植与部署)跑一遍自检与测试。

## 平台支持

| 平台 | 状态 | 说明 |
|------|------|------|
| Windows x64 | ✅ 完整验证 | DLL 在 `bin/`；`./scripts/fetch-ffmpeg.ps1` |
| Linux arm64 | ⚠️ 已适配，未实机验证 | `.so` 在 `lib/`；`./scripts/fetch-ffmpeg.ps1 -Os linux-arm64` |
| Linux x64 | ⚠️ 同上 | `.so` 在 `lib/`；`./scripts/fetch-ffmpeg.ps1 -Os linux-amd64` |
| Alpine / musl | ❌ 未支持 | 预编译包是 glibc，需自行编译 musl 版 |

Linux 上注意三点：`export LD_LIBRARY_PATH=<ffmpeg>/lib`；AArch64 上日志桥接会自动关闭（`va_list` 是结构体，
见说明书 20.3）；发行版自带的 FFmpeg 6.x（lavc 60）不在 ABI 表内，会抛 `FFmpegUnsupportedVersionException`。

## 获取 FFmpeg 依赖

`third_party/` 不入库（体积 + 许可原因），依赖按需拉取：

| 目标 | 命令 | 落到 | 包内布局 |
|------|------|------|---------|
| Windows x64 | `./scripts/fetch-ffmpeg.ps1 -Os win64` | `third_party/ffmpeg-9.1-win64` | `bin/*.dll` |
| Linux x86_64 | `./scripts/fetch-ffmpeg.ps1 -Os linux-amd64` | `third_party/ffmpeg-9.1-linux64` | `lib/libav*.so*` |
| Linux ARM64 | `./scripts/fetch-ffmpeg.ps1 -Os linux-arm64` | `third_party/ffmpeg-9.1-linuxarm64` | `lib/libav*.so*` |
| 三个都要 | `./scripts/fetch-ffmpeg.ps1 -All` | 上面三个目录 | — |

- **别名**：`linux-amd64` = `linux-x64` = `linux64` = `amd64`；`linux-arm64` = `arm64` = `aarch64`。
- **版本**：`-Version 9.1`（默认）/ `8.1` / `master`；`-Tag <autobuild-...>` 可固定到某次构建。
- **许可**：`-Variant gpl`（默认，含 x264/x265）/ `-Variant lgpl`。
- **先看有什么**：`-List` 会打印版本 × 目标 × 大小 × 变体；`-DryRun` 只解析不下载。
- 包名通过 GitHub API 解析，不拼死文件名——release 的 `latest` 会轮换旧版本（9.0 就是这样消失的）。

新增版本：把该版本 `include/` 放进 `third_party/`，在 `tools/gen_abi.py` 的 `PROFILES` 里登记（`include` 支持多个候选目录），
`python tools/gen_abi.py`，无需改 C# 代码。

## 目录

```
src/FFmpegNet.Interop   原生互操作层（动态解析 + ABI 表 + SafeHandle）
src/FFmpegNet           高层封装（Demuxer/Decoder/Encoder/Scaler/Resampler/Filter/Muxer/Transcoder）
samples/FFmpegNet.Demo  命令行示例
samples/FFmpegNet.DirectoryToH264  目录 MP4 → 内存 H.264 示例
tests/FFmpegNet.Tests   自包含测试运行器（无 xunit 依赖）
tools/gen_abi.py        从头文件生成 ABI 表与枚举
tools/abi/*.json        生成结果（可审计）
scripts/                build / test / fetch-ffmpeg
third_party/ffmpeg-src  FFmpeg 源码（git clone --depth 1）
docs/                   集成说明书
```

## 许可证

本仓库的代码使用 **MIT**（见 [LICENSE](LICENSE)）。

仓库**不包含** FFmpeg 的源码、二进制或头文件——它们由 `scripts/fetch-ffmpeg.ps1` 在本地获取，按 FFmpeg 自己的协议授权
（主体 LGPL 2.1+；启用 `--enable-gpl` 的构建，例如带 x264/x265 的，整体为 GPL）。因此**你选择的 FFmpeg 构建**会决定
最终产品的许可：商用闭源请用 LGPL 构建或改用 BSD/硬件编码器，详见[说明书第 16 章](docs/FFmpeg-Net-集成说明书.md#16-许可证与合规)。

## 贡献

环境要求、硬性规则（生成文件不可手改、ABI 变更需双版本验证）见 [CONTRIBUTING.md](CONTRIBUTING.md)。
