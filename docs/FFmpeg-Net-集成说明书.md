# .NET 10 直接调用 FFmpeg 集成说明书

> 适用版本：.NET 10（`net10.0`）+ FFmpeg 9.x / 8.x / 7.x 共享库（Windows x64 已验证 9.1、9.0 与 7.1.1）
> 交付物：`FFmpegNet.Interop`（原生互操作层）+ `FFmpegNet`（高层封装）+ 测试套件 + 示例程序

---

## 目录

1. [为什么不要用 Process 调 ffmpeg.exe](#1-为什么不要用-process-调-ffmpegexe)
2. [本方案做了什么](#2-本方案做了什么)
3. [仓库结构](#3-仓库结构)
4. [环境准备与构建](#4-环境准备与构建)
5. [五分钟上手](#5-五分钟上手)
6. [架构：三层设计](#6-架构三层设计)
7. [参数手册](#7-参数手册)
8. [时间戳与时基](#8-时间戳与时基)
9. [像素格式、采样格式与声道布局](#9-像素格式采样格式与声道布局)
10. [线程安全与并发](#10-线程安全与并发)
11. [内存与资源管理](#11-内存与资源管理)
12. [错误处理与诊断](#12-错误处理与诊断)
13. [常见坑清单](#13-常见坑清单)
14. [版本兼容与升级](#14-版本兼容与升级)
15. [性能优化](#15-性能优化)
16. [许可证与合规](#16-许可证与合规)
17. [API 速查](#17-api-速查)
18. [在 Visual Studio 中打开工程（排错）](#18-在-visual-studio-中打开工程排错)
19. [RTP 推流](#19-rtp-推流)
20. [Linux / ARM64 移植与部署](#20-linux--arm64-移植与部署)
21. [按对端 SDP 推送 RTP](#21-按对端-sdp-推送-rtp)

---

## 1. 为什么不要用 Process 调 ffmpeg.exe

`Process.Start("ffmpeg.exe", args)` 上手最快，但一旦进入生产环境，限制会在下面这些地方逐一暴露：

| # | 限制 | 具体表现 |
|---|------|----------|
| 1 | **拿不到帧级数据** | 想要 YUV 帧做图像识别、想要 PCM 做语音识别，只能输出 rawvideo/wav 到磁盘或管道，多一次序列化 + 一次 IO |
| 2 | **进程启动开销** | 每次调用 30–120 ms，且无法复用解码器状态；批量任务里这部分开销可观 |
| 3 | **状态不可共享** | 无法增量喂数据：直播流、摄像头、内存里的 MP4、加密流都很难处理 |
| 4 | **时间戳与 seek 不可控** | 只能按秒 seek，拿不到逐帧 pts/dts，做不了精确剪辑、帧级对齐 |
| 5 | **错误只有文本** | stderr 里的一段话，无法区分 EOF / EAGAIN / 参数错误 / 编码器缺失，重试策略只能靠字符串匹配 |
| 6 | **管道死锁** | stdout/stderr 不持续读取，进程写满管道缓冲区后阻塞，表现为"卡住不动" |
| 7 | **无法嵌入单进程** | 服务端多租户、Unity、需要随宿主进程控制生命周期/权限的场景不适用 |
| 8 | **无法自定义 IO** | 自定义 AVIO（内存流、网络流、解密流）无法接入 |
| 9 | **并发成本高** | 每个并发任务一个进程，句柄/内存/上下文切换开销大 |
| 10 | **部署脆** | 依赖 exe 路径、工作目录、编码器是否编译进去；Windows 上还常有杀软拦截子进程 |

直接调用 `libav*` 的代价也要说清楚：**ABI 绑定**（版本变了偏移就变）、**崩溃即进程崩溃**（没有隔离）、**非托管内存要自己管**、**流水线要自己搭**。本方案把前三项的成本降到最低，第四项提供可复用的实现。

---

## 2. 本方案做了什么

- **拉取 FFmpeg 源码**：`third_party/ffmpeg-src`（master，构建于 2026-11-25，libavcodec 63）。
- **ABI 自动生成**：`tools/gen_abi.py` 直接解析 FFmpeg 头文件，算出 `AVFrame`、`AVPacket`、`AVCodecContext`、`AVFormatContext`、`AVStream`、`AVCodecParameters`、`AVFilter` 等 14 个结构体的字段偏移与大小，生成 `Abi.g.cs`，并从 `pixfmt.h` / `samplefmt.h` / `codec_id.h` 生成 800+ 枚举值。
- **零 DllImport**：所有导出都在运行时用 `NativeLibrary.TryGetExport` 解析，因此 `avcodec-63.dll`、`avcodec-61.dll`、`avcodec.dll` 都能适配，不需要为每个 FFmpeg 版本编译一份绑定。
- **启动自检**：分配真实 `AVFrame` 并通过偏移写入宽高/格式，让 FFmpeg 自己填缓冲区再读回校验；偏移不对就立刻抛出 `FFmpegAbiMismatchException`，而不是几分钟后内存损坏。
- **线程安全封装**：每个原生对象一个 `SafeHandle` + 一个内部锁；文档明确"哪些能跨线程、哪些不能"。
- **完整流水线**：解封装、解码、缩放、重采样、滤镜、编码、封装、转码、批量并行转码。
- **自定义 IO**：`Demuxer.Open(Stream)` / `Muxer.Create(Stream, format)` 通过 `avio_alloc_context` 直接读写托管流，配合 `H264StreamTranscoder` 可以把内存里的 MP4 转成 H.264 裸流写回 `MemoryStream`，全程不落临时文件。
- **RTP 推流**：`Muxer.Create(url, format, MuxerOptions)` + `GetSdp()` 提供低层能力；`RtpPublisher` 在其上补了按 PTS 节流（`-re` 等价）、SDP、音视频双端口 / PS over RTP、写失败重连。
- **可运行验证**：28 个测试覆盖探测/解码/时间戳/缩放/重采样/滤镜/编码/封装/转码/Stream 自定义 IO/RTP 推流/取消/释放/并发/内存，在 **FFmpeg 9.1 与 9.0 上均 28/28 通过**（7.1.1 的 19 项基线用例在 2026-11-25 验证通过，新增的 Stream 与 RTP 用例未在该环境复跑）。

---

## 3. 仓库结构

```
ffmpeg-net/
├─ FFmpegNet.sln
├─ global.json                        # 固定 .NET SDK 10.0.401
├─ Directory.Build.props              # net10.0 / unsafe / 文档生成
├─ NuGet.config                       # 清空包源：本方案零 NuGet 依赖
├─ src/
│  ├─ FFmpegNet.Interop/              # 原生互操作层
│  │  ├─ Native/NativeLibraries.cs    # DLL 定位、按依赖顺序加载
│  │  ├─ Native/NativeApi.cs          # 100+ 导出的委托声明与绑定
│  │  ├─ Abi.g.cs                     # 自动生成：偏移表 + 强类型访问器
│  │  ├─ Enums.g.cs                   # 自动生成：AVPixelFormat / AVCodecID ...
│  │  ├─ AVRational.cs, AVChannelLayout.cs, FFmpegError.cs, FFmpegException.cs
│  │  └─ InteropFlags.cs, Utf8.cs
│  └─ FFmpegNet/                      # 高层封装
│     ├─ FFmpegRuntime.cs             # 初始化、版本、日志桥接
│     ├─ AbiSelfTest.cs               # 启动 ABI 自检
│     ├─ NativeObjects.cs             # Frame / Packet / SafeHandle
│     ├─ MediaInfo.cs, Demuxer.cs     # 探测与解封装
│     ├─ Codecs.cs                    # Decoder + CodecRegistry
│     ├─ VideoEncoder.cs, AudioEncoder.cs
│     ├─ Processing.cs                # VideoScaler / AudioResampler
│     ├─ FilterGraph.cs               # libavfilter 封装
│     ├─ Muxer.cs                     # 封装输出（文件或 Stream / MemoryStream）
│     ├─ Transcoder.cs                # 转码流水线 + 批量并行（文件或流）
│     ├─ StreamIo.cs                  # 自定义 AVIO：托管 Stream <-> AVIOContext
│     ├─ H264StreamTranscoder.cs      # Stream -> H.264 Annex B（设备参数封装）
│     ├─ Rtp.cs                       # RTP 推流：PTS 节流、SDP、双端口/PS、重连
│     └─ PixelFormats.cs              # 平面几何辅助
├─ samples/FFmpegNet.Demo/            # 命令行示例：info/probe/frame/decode/transcode/batch
├─ tests/FFmpegNet.Tests/             # 自包含测试运行器（无 xunit 依赖）
├─ tools/
│  ├─ gen_abi.py                      # 从源码头文件生成 ABI 表与枚举
│  ├─ download_ffmpeg.py              # 用 Python TLS 栈下载（绕开损坏的 Schannel）
│  └─ abi/abi-9.x.json, abi-7.1.json  # 生成结果，可审计
├─ scripts/                           # build.ps1 / test.ps1 / fetch-ffmpeg.ps1
├─ assets/                            # 测试素材（testsrc2 720p30 + sine 48k）
├─ docs/                              # 本文档
└─ third_party/
   ├─ ffmpeg-src/                     # FFmpeg 源码（git clone，master）
   ├─ ffmpeg-9.1-win64/.../           # 预编译共享库 + 头文件（libavcodec 63）
   └─ ffmpeg-7.1.1-win64/             # 第二套共享库（libavcodec 61），用于验证版本自适应
```

---

## 4. 环境准备与构建

### 4.1 必需

| 项 | 要求 | 说明 |
|----|------|------|
| .NET SDK | 10.0.4xx | `global.json` 固定 `10.0.401` |
| 平台 | Windows x64 | 加载逻辑针对 `avcodec-63.dll` 命名；Linux/macOS 需改 `NativeLibraries` 的扩展名探测 |
| FFmpeg | **shared** 构建 | 必须有 `avcodec-*.dll`、`avformat-*.dll`、`avutil-*.dll`、`swscale-*.dll`、`swresample-*.dll`、`avfilter-*.dll`；静态 `ffmpeg.exe` 无法 P/Invoke |
| 头文件 | 与 DLL 同版本 | 生成 ABI 表用；官方 shared 包自带 `include/` |

### 4.2 步骤

```powershell
# 1) 拉取 FFmpeg 源码（浅克隆即可，约 93 MB）
git clone --depth 1 https://github.com/FFmpeg/FFmpeg.git third_party/ffmpeg-src

# 2) 获取共享库（含头文件）；资产名由脚本通过 GitHub API 解析（release "latest" 会轮换旧版本），
#    不指定 -Version 时取当前可用的最新 9.x
./scripts/fetch-ffmpeg.ps1

# 3) 需要新版本时重新生成 ABI 表（见第 14 章）
python tools/gen_abi.py

# 4) 编译（注意 -m:1，见下方说明）
./scripts/build.ps1 -Configuration Debug

# 5) 跑测试
./scripts/test.ps1
```

> **为什么构建脚本要加 `-m:1 -nodeReuse:false -p:UseSharedCompilation=false`？**
> MSBuild 默认会派生工作节点进程，节点间用命名管道通信。在限制命名管道的环境（容器、沙箱、部分 CI）里节点连不上，构建会以 `0 个错误` 的诡异方式失败，日志里只有 `MSB4276` / `_GetProjectReferenceTargetFrameworkProperties 失败`。单节点 + 进程内编译可以稳定通过。

> **脚本被执行策略拦截**（`PSSecurityException` / `UnauthorizedAccess`）时，用
> `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build.ps1`，或先 `Set-ExecutionPolicy -Scope Process Bypass`。

### 4.3 让程序找到 DLL

三选一（优先级从高到低）：

```csharp
FFmpegRuntime.Initialize(new FFmpegOptions { NativeDirectory = @"D:\ffmpeg\bin" });
```

```powershell
$env:FFMPEG_NATIVE_DIR = "D:\ffmpeg\bin"
```

或把 DLL 放到程序输出目录 / `runtimes\win-x64\native\` 下（自动探测）。

---

## 5. 五分钟上手

### 5.1 初始化（进程内一次）

```csharp
using FFmpegNet;
using FFmpegNet.Interop;

FFmpegRuntime.Initialize(new FFmpegOptions
{
    NativeDirectory = @"E:\ffmpeg\bin",   // 不填则读 FFMPEG_NATIVE_DIR / 程序目录
    LogLevel = LogLevel.Warning,          // 转发给 LogReceived 的最低级别
    RunSelfTest = true,                   // 强烈建议保留
});

Console.WriteLine(FFmpegRuntime.Build);
// n9.1-7-gb19b76de55-20261130 (lavu 61, lavc 63, lavf 63, lavfi 12, ABI 61.63)

FFmpegRuntime.LogReceived += m => Console.WriteLine($"[{m.Level}] {m.Message}");
```

初始化做四件事：加载 DLL → 解析导出 → 选择 ABI 表 → 自检 + 安装日志回调。重复调用是空操作。

### 5.2 探测媒体信息

```csharp
MediaInfo info = MediaInfo.Probe(@"assets\sample-720p.mp4");
Console.WriteLine($"{info.FormatLongName} {info.Duration} {info.BitRate / 1000} kbit/s");

foreach (MediaStreamInfo s in info.Streams)
    Console.WriteLine(s);   // #0 video h264 1280x720 YUV420P 30/1 fps @1/15360
```

### 5.3 逐帧解码

```csharp
using var demuxer = Demuxer.Open(@"assets\sample-720p.mp4");
MediaStreamInfo stream = demuxer.Info.Video!;
using var decoder = Decoder.Create(stream);

using var packet = new Packet();
using var frame  = new Frame();

while (demuxer.TryReadPacket(packet))
{
    if (packet.StreamIndex != stream.Index) continue;

    decoder.Decode(packet, f =>
    {
        Console.WriteLine($"{f.Width}x{f.Height} {f.PixelFormat} pts={f.Pts} t={f.PresentationTime}");
        // f.GetPlaneSpan(0) 可直接拿到 Y 平面（或 R/G/B 的 BGRA 数据）
    });
}

decoder.Drain(f => Console.WriteLine("flush 出来的延迟帧"));   // 别忘了解码器里缓存的帧
```

### 5.4 一行转码

```csharp
TranscodeResult result = Transcoder.Transcode(
    @"assets\sample-720p.mp4",
    @"out\360p.mp4",
    new TranscodeOptions { Width = 640, Height = 360, Crf = 28, Preset = "veryfast" });

Console.WriteLine(result);
// ... -> 360p.mp4: 2.0s in 0.14s (60 video frames, 95 audio packets, 0.07 MB)
```

---

## 6. 架构：三层设计

```
┌──────────────────────────────────────────────────────────────┐
│ 应用代码                                                      │
├──────────────────────────────────────────────────────────────┤
│ FFmpegNet：Demuxer / Decoder / Encoder / Scaler / Filter /    │
│            Muxer / Transcoder / BatchTranscoder               │
│ 职责：对象生命周期、锁、时间戳规范化、流水线编排、异常          │
├──────────────────────────────────────────────────────────────┤
│ FFmpegNet.Interop：NativeApi（委托）、Abi/AbiAccess（偏移）、 │
│            Frame/Packet 的 SafeHandle、错误码、日志桥接        │
│ 职责：只做"把 C 调用变成类型安全的 .NET 调用"                  │
├──────────────────────────────────────────────────────────────┤
│ libavutil / libavcodec / libavformat / libswscale / ...       │
└──────────────────────────────────────────────────────────────┘
```

### 6.1 为什么不用 `[DllImport]`

`[DllImport("avcodec-63")]` 会把**文件名**写死。FFmpeg 的 DLL 名带 ABI 主版本号，7.1 是 `avcodec-61`，9.0 是 `avcodec-63`，自编译可能是 `avcodec.dll`。要支持多版本只能：

- 每个版本编译一份绑定（矩阵爆炸），或
- 用 `NativeLibrary.SetDllImportResolver` 动态改名（仍受限于 DllImport 的静态声明），或
- **全部走委托**（本方案）。

```csharp
// 运行时绑定，名字写在字符串里，缺了就报出具体缺哪个
Bind(NativeLibraries.AvCodec, "avcodec_send_packet", ref avcodec_send_packet);
```

代价是每次调用多一次间接跳转（纳秒级），相对解码/编码的毫秒级开销可以忽略。

### 6.2 为什么偏移表要从头文件生成

P/Invoke 最容易埋雷的地方是结构体布局。`AVFrame.width` 在第 104 字节、`AVStream.codecpar` 在第 16 字节——这些是 **ABI**，随主版本变化，猜错不会报错，只会静默读错字段、写坏内存。

`tools/gen_abi.py` 做的事：

1. 去掉注释、`#define`、`attribute_deprecated` 等干扰；
2. 展开 `union`（成员重叠）、`struct`（顺序排列）、位域、嵌套结构体、函数指针、数组；
3. 按 x86-64 对齐规则算偏移与总大小（MinGW 与 MSVC 对这批类型规则一致）；
4. 生成 C# 常量与访问器：

```csharp
public static int AVFrame_width(nint p) => *(int*)((byte*)p + Abi.AVFrame__width);
public static void AVFrame_width(nint p, int value) => *(int*)((byte*)p + Abi.AVFrame__width) = value;
```

生成结果同时落盘为 JSON（`tools/abi/abi-9.x.json`），可人工审计，也能在 code review 里看到版本差异。

### 6.3 自检怎么保证偏移是对的

`AbiSelfTest` 用真实调用验证，而不是"看起来对"：

```csharp
// 1) 分配真实 AVFrame
// 2) 通过生成的偏移写入 width=320, height=240, format=YUV420P
// 3) 调用 av_frame_get_buffer —— 偏移错时会失败
// 4) 读回 width/height/format/linesize/data[0] 校验
// 5) av_frame_clone 后再校验（顺带验证引用计数）
// 6) 用 av_strerror 校验 EOF/EXIT/EINVAL 常量
```

`AVCodecContext` 的偏移另有一条更硬的证据链：测试把 `bit_rate`、`threads`、`flags` 写入后用 FFmpeg 自己的 `av_opt_get_int` 读回，两者必须一致——这证明我们的偏移和 FFmpeg 内部用的是同一块内存。

---

## 7. 参数手册

> 约定：`TimeSpan` 用于对外接口，`AVRational`/`long` 用于与 FFmpeg 交互；`null` 表示"不设置/使用默认"。

### 7.1 `FFmpegOptions` / `FFmpegRuntime`

| 成员 | 类型 | 默认 | 含义与注意 |
|------|------|------|-----------|
| `NativeDirectory` | `string?` | null | DLL 所在目录。null 时依次尝试 `FFMPEG_NATIVE_DIR`、程序目录、`runtimes/win-x64/native` |
| `LogLevel` | `LogLevel` | `Warning` | 转发给 `LogReceived` 的最低级别；`Quiet` 关闭 |
| `RunSelfTest` | `bool` | `true` | 启动自检。生产也建议开：耗时不到 1 ms，能挡住版本错配 |
| `FFmpegRuntime.Build` | `FFmpegBuildInfo` | — | `Version`、各库主版本、`AbiProfile`、`NativeDirectory`、`Libraries` |
| `FFmpegRuntime.LogReceived` | `event Action<FFmpegLogMessage>` | — | **可能在 FFmpeg 的内部线程上触发**，处理器要短小且绝不抛异常 |
| `FFmpegRuntime.SetLogLevel` | 方法 | — | 运行时调整级别，无需重新初始化 |

`LogLevel` 取值：`Quiet(-8)`、`Panic(0)`、`Fatal(8)`、`Error(16)`、`Warning(24)`、`Info(32)`、`Verbose(40)`、`Debug(48)`、`Trace(56)`。

### 7.2 `DemuxOptions` / `Demuxer`

| 成员 | 类型 | 默认 | 含义与注意 |
|------|------|------|-----------|
| `FormatName` | `string?` | null | 强制输入格式（`h264`、`mpegts`…），跳过探测。裸流/无扩展名时有用 |
| `Options` | `Dictionary<string,string>?` | null | 传给 demuxer / protocol 的 AVOption，如 `rtsp_transport=udp`、`timeout=5000000` |
| `OpenTimeout` | `TimeSpan?` | null | 打开与探测的超时，通过 interrupt callback 实现 |
| `ReadTimeout` | `TimeSpan?` | null | 单次 `TryReadPacket` 的超时 |
| `CancellationToken` | `CancellationToken` | 默认 | 取消阻塞 IO；触发时抛 `OperationCanceledException` |

`Demuxer` 成员：

| 成员 | 含义 |
|------|------|
| `Info` | 打开时解析出的 `MediaInfo`（之后不再变化，可跨线程读） |
| `NativePointer` | 原始 `AVFormatContext*`，只读用途 |
| `Open(Stream, DemuxOptions?)` | 从托管流打开（上传、内存缓冲）；流必须可 Seek，详见第 18 章 |
| `TryReadPacket(Packet)` | 读一个包，返回 false = EOF；**复用传入的 Packet** |
| `ReadTimeout` | 运行期可改 |
| `Seek(TimeSpan, int streamIndex = -1)` | 定位到目标时间之前的关键帧；`-1` 用全局时基。**seek 后必须 `Decoder.Flush()`** |

> 为什么要自己管 timeout：`avformat_open_input` 打开一个不响应的 RTSP/HTTP 源会**永久阻塞**，没有 interrupt callback 时 .NET 侧无法取消。本库把回调的委托与 `GCHandle` 生命周期都封装好了。

### 7.3 `DecoderOptions` / `Decoder`

| 成员 | 类型 | 默认 | 含义 |
|------|------|------|------|
| `DecoderName` | `string?` | null | 指定解码器实现，如 `h264_cuvid`（NVDEC）、`h264_qsv` |
| `ThreadCount` | `int` | 0 | 传 0 由 FFmpeg 决定（通常 = CPU 核数）；1 = 单线程；解码多路时**每路设 1** 再把并发交给上层更可控 |
| `CodecFlags` | `int` | 0 | 透传给 `AVCodecContext.flags` |

`Decoder` 关键成员：

| 成员 | 含义 |
|------|------|
| `Stream` / `CodecName` / `TimeBase` / `IsVideo` | 元信息 |
| `TrySendPacket(Packet?)` | 推包；`null` = 冲刷（flush）；返回 false 表示要先取帧（EAGAIN） |
| `TryReceiveFrame(Frame)` | 取帧到传入的 Frame；返回 false = 需要更多输入或已结束 |
| `Decode(Packet, Action<Frame>)` | 内部把 send/receive 循环跑完的便捷方法 |
| `Drain(Action<Frame>)` | 冲刷 + 取完剩余帧（B 帧延迟帧） |
| `Flush()` | 丢弃解码器内部状态（seek 之后调用） |

`Decoder` 会自动把 `frame.TimeBase` 归一化成流的时基（见第 8 章），因为多数解码器不会填这个字段。

### 7.4 `VideoEncoderOptions` / `VideoEncoder`

| 成员 | 类型 | 默认 | 含义与注意 |
|------|------|------|-----------|
| `CodecName` | `string` | `libx264` | `libx265` / `h264_nvenc` / `mpeg4` / `mjpeg` / `ffv1`… |
| `Width` / `Height` | `int` | 必填 | 4:2:0 编码要求偶数；奇数会被编码器拒绝或自动对齐 |
| `PixelFormat` | `AVPixelFormat` | `YUV420P` | **输入帧必须先转成这个格式**，否则 `avcodec_send_frame` 返回 EINVAL |
| `FrameRate` | `AVRational` | 25/1 | 写进容器轨头，也参与码率控制 |
| `TimeBase` | `AVRational` | 0/0 | 0/0 时自动取 `1/FrameRate`；想沿用流时基就显式传 `stream.TimeBase` |
| `BitRate` | `long` | 0 | 目标码率；设了 `Crf` 就忽略 |
| `Crf` | `int?` | null | x264/x265 恒定质量：18≈视觉无损、23 默认、28 偏小 |
| `Preset` | `string?` | null | `ultrafast`…`veryslow`，直接决定编码速度/压缩率 |
| `Profile` | `string?` | null | `baseline`/`main`/`high`，兼容老设备时用；容器/编码器要求整数 profile，本库按编码器换算 |
| `Level` | `int` | 0 | 级别 id，如 `30` = H.264 level 3.0（`-level:v`）；0 = 由编码器决定 |
| `MaxRate` | `long` | 0 | VBV/HRD 最大码率（`-maxrate`）；只封顶，平均码率仍由 `BitRate`/CRF 决定 |
| `BufferSize` | `long` | 0 | VBV/HRD 缓冲位数（`-bufsize`） |
| `KeyframeMin` | `int` | 0 | 关键帧最小间隔（`-keyint_min`）；0 = 编码器默认 |
| `SampleAspectRatio` | `AVRational` | 0/0 | 写进码流的 SAR；`-aspect` 是显示宽高比，用 `TranscodeOptions.AspectRatio` 自动换算 |
| `Tune` | `string?` | null | `zerolatency`（直播）/`film`/`animation` |
| `GopSize` | `int` | 0 | 关键帧间隔；0 = 编码器默认（常 250） |
| `MaxBFrames` | `int` | -1 | -1 默认，0 关闭（降低延迟） |
| `ThreadCount` | `int` | 0 | 0 = 自动（x264 默认按核数切片） |
| `GlobalHeader` | `bool` | true | MP4/MOV 必须把 SPS/PPS 放进容器；裸流/TS 要设 false |
| `ExtraOptions` | `Dictionary<string,string>?` | null | 透传任意 AVOption（如 `x264-params=keyint=60:min-keyint=60`） |

### 7.5 `AudioEncoderOptions` / `AudioEncoder`

| 成员 | 类型 | 默认 | 含义与注意 |
|------|------|------|-----------|
| `CodecName` | `string` | `aac` | `libmp3lame` / `libopus` / `pcm_s16le` |
| `SampleRate` | `int` | 48000 | 输出采样率 |
| `Channels` | `int` | 2 | 只在未指定 `ChannelLayout` 时生效 |
| `ChannelLayout` | `AVChannelLayout?` | null | 优先于 `Channels`；用 `AVChannelLayout.Default(2)` 或 `FromString("5.1")` |
| `SampleFormat` | `AVSampleFormat` | `FLTP` | AAC/MP3/Opus 都用 planar float；PCM 常用 `S16` |
| `BitRate` | `long` | 128000 | 目标码率 |
| `FrameSize` | `int` | 0 | 0 = 用编码器默认（AAC 1024、MP3 1152、Opus 960@48k） |
| `GlobalHeader` | `bool` | true | 同视频 |
| `ExtraOptions` | 字典 | null | 透传 |

`AudioEncoder` 会**自动重分块**：输入帧样本数任意，内部缓冲到 `FrameSize` 再送编码器，`Flush` 时用静音补齐最后一帧。时间戳由样本计数生成，不受输入 pts 影响（音频按样本数计时才是最准的）。

### 7.6 `VideoScaler`

```csharp
using VideoScaler scaler = VideoScaler.Create(
    sourceWidth, sourceHeight, sourceFormat,
    width, height, AVPixelFormat.BGRA,
    InteropFlags.SwsBicubic);

using Frame dst = scaler.Convert(src);              // 返回新帧
scaler.Convert(src, preallocatedDst);               // 写入已有帧（零分配）
byte[] bgra = scaler.ConvertToBgra(src, out int stride);
```

| 参数 | 含义 |
|------|------|
| `flags` | `SwsFastBilinear(1<<0)`、`SwsBilinear(1<<1)`、`SwsBicubic(1<<2)`、`SwsPoint(1<<4)`、`SwsArea(1<<5)`、`SwsLanczos(1<<9)`、`SwsAccurateRound(1<<18)` |
| 选型 | 缩小时 `Bicubic` 通用；大幅缩小用 `Area`；画质优先 `Lanczos`；`Point` 适合像素画/遮罩 |

**一个 scaler 只对应一组（源宽高格式 → 目标宽高格式）**，尺寸变了必须重建。

### 7.7 `AudioResampler`

```csharp
using var resampler = AudioResampler.Create(
    inRate, inFormat, inLayout,
    outRate, outFormat, outLayout);

using Frame pcm = resampler.Convert(decodedFrame);
Frame? tail = resampler.Drain();     // 冲刷内部延迟线
```

| 成员 | 含义 |
|------|------|
| `GetOutputSampleCount(n)` | 输入 n 个样本最多能出多少（已含余量） |
| `Drain()` | 取出重采样器内部缓冲的尾部样本，**结束时必须调用**，否则尾部几十毫秒丢失 |

### 7.8 `FilterGraph`

```csharp
using var graph = FilterGraph.CreateVideo(
    width, height, format, timeBase, frameRate,
    "scale=640:360,fps=15");            // 任何 -vf 语法

foreach (Frame outFrame in graph.Process(frame)) { /* ... */ }

graph.SendFrame(null);                  // 冲刷
while (graph.ReceiveFrame() is { } tail) { tail.Dispose(); }
```

内部把 `buffer`（源）、滤镜链、`buffersink`（汇）连起来。源参数按 `video_size=WxH:pix_fmt=N:time_base=a/b:frame_rate=a/b` 生成，音频用 `sample_rate/sample_fmt/channel_layout/time_base`。

> 实现注记：建图用的是 `avfilter_graph_parse2` + `avfilter_link`，而不是更常见的 `avfilter_graph_parse_ptr`。后者要手工构造 `AVFilterInOut` 链表并在解析时转移所有权，参数稍有偏差就是**堆损坏**而不是错误码（本项目实测踩过）；`parse2` 只返回未连接的端，显式 link，失败路径干净。

### 7.9 `Muxer`

```csharp
using var muxer = Muxer.Create(@"out.mp4", "mp4");
MuxerStream track = muxer.AddVideoStream(videoEncoder);
muxer.WriteHeader(new Dictionary<string,string> { ["title"] = "demo" });

muxer.WritePacket(track, packet);   // 内部 clone，调用后 packet 仍可复用
muxer.WriteTrailer();
```

| 成员 | 含义与注意 |
|------|-----------|
| `FormatName` | 实际容器名（`avformat_alloc_output_context2` 决定） |
| `Create(Stream, formatName)` | 写入托管流（如 `MemoryStream`）；流无扩展名，**必须**显式给容器名。MP4 需要流可 Seek，裸 h264 只需可写 |
| `Create(url, formatName, MuxerOptions)` | URL 输出（`rtp://`、`udp://`、`srt://`）并传入协议/封装 AVOption（`pkt_size`、`ttl`、`payload_type`） |
| `GetSdp()` | 写出包头后生成 SDP（`av_sdp_create`）；RTP/RTSP 用，H.264 需要编码器开了 `GlobalHeader` 才有 `sprop-parameter-sets` |
| `RequiresGlobalHeader` | 容器是否要求把 SPS/PPS 放进容器（MP4=true，裸 h264=false）。`VideoPipeline` 用它设置编码器的 `GlobalHeader` |
| `AddVideoStream` / `AddAudioStream` | 从已打开的编码器复制 `codecpar`，并设轨头帧率 |
| `WriteHeader(metadata?)` | 必须在写包前调用；之后会回读容器可能改写过的 `TimeBase` |
| `WritePacket(stream, packet)` | 自动把包时间戳从编码器时基换算到容器时基，再交给 `av_interleaved_write_frame` 做交织 |
| `WriteTrailer` | 写索引/收尾并关闭文件；**不调用会得到无法播放的文件**（Dispose 会尽力补一次） |

### 7.10 `TranscodeOptions` / `Transcoder` / `BatchTranscoder`

| 成员 | 类型 | 默认 | 含义 |
|------|------|------|------|
| `VideoCodec` / `AudioCodec` | `string?` | `libx264` / `aac` | 设为 null 则丢弃对应流（纯音频/纯视频输出） |
| `Width` / `Height` | `int?` | null | 缩放目标；null 保持源尺寸 |
| `VideoBitRate` / `AudioBitRate` | `long?` | null | 码率；有 `Crf` 时视频码率被忽略 |
| `Crf` / `Preset` / `Tune` | | null | 透传编码器 |
| `VideoProfile` / `VideoLevel` | `string?` / `int?` | null | profile 名（`baseline`…）与级别 id（30 = 3.0） |
| `VideoMaxRate` / `VideoBufferSize` | `long?` | null | VBV/HRD 封顶与缓冲（`-maxrate` / `-bufsize`） |
| `VideoGopSize` / `KeyframeMin` | `int?` | null | `-g` 与 `-keyint_min` |
| `AspectRatio` | `AVRational?` | null | 显示宽高比（`-aspect`），自动换算成编码器 SAR |
| `VideoPixelFormat` | `AVPixelFormat?` | null | 强制编码器输入格式（默认由编码器建议，通常 yuv420p） |
| `FrameRate` | `int?` | null | 强制帧率，等价于插入 `fps=N` 滤镜；编码器时基同步变成 1/N |
| `Filter` | `string?` | null | 追加任意滤镜，如 `hflip,eq=brightness=0.05` |
| `Format` | `string?` | null | 容器名；文件输出时 null 由扩展名推断，**Stream 输出时必填** |
| `ThreadCount` | `int` | 0 | 每个编解码上下文的线程数 |
| `CancellationToken` | | 默认 | 取消整个转码 |

`Transcoder.Transcode(string, string, ...)` 处理文件路径；`Transcoder.Transcode(Stream, Stream, ...)` 处理内存流，参数相同，结果里 `Input`/`Output` 记为 `<stream>`、`OutputBytes` 取输出流长度（可 Seek 时）。

`TranscodeResult`：`Input`、`Output`、`Elapsed`、`Duration`、`VideoFrames`、`AudioPackets`、`OutputBytes`、`OutputInfo`（输出文件回读的 `MediaInfo`）。

`BatchTranscoder.RunAsync(jobs, options, maxDegreeOfParallelism, onCompleted, ct)`：每个任务独立 demux/decode/encode/mux，只共享一个 `SemaphoreSlim` 限流。

### 7.11 `Frame` / `Packet`

`Frame` 是解码/编码的数据单元：

| 成员 | 说明 |
|------|------|
| `Width` / `Height` / `PixelFormat` | 视频 |
| `SampleRate` / `SampleFormat` / `SampleCount` / `ChannelLayout` / `ChannelCount` / `IsPlanar` | 音频 |
| `Pts` / `TimeBase` / `PresentationTime` / `PacketDts` / `IsKeyFrame` | 时间与标记 |
| `GetDataPointer(plane)` | 平面/声道指针 |
| `GetLineSize(plane)` | 行字节数（**可能大于 width×bpp**，也可能为负表示翻转） |
| `GetPlaneSpan(plane)` | 该平面的 `Span<byte>`，按 `PixelFormats` 计算真实高度 |
| `AllocateBuffer(align=32)` | 按当前宽高/格式分配缓冲区 |
| `Clone()` | `av_frame_ref`：共享底层缓冲，不拷贝像素 |
| `Reset()` | `av_frame_unref`：**会把 format/宽高/采样数全部清空** |
| `MakeWritable()` | 缓冲区被共享时先拷贝，避免改到别人的数据 |
| `NoPts` | `AV_NOPTS_VALUE`（`long.MinValue`） |

`Packet`：`Size`、`Data`、`StreamIndex`、`Pts`、`Dts`、`Duration`、`Flags`、`IsKeyFrame`、`Position`、`ToArray()`、`Reset()`、`Clone()`、`RescaleTimestamps(src, dst)`。

---

## 8. 时间戳与时基

这是 FFmpeg 里最容易出错、也最容易被忽视的部分。记住一句话：**时间戳是"多少个时基单位"，不是秒。**

### 8.1 `AVRational`

- **时基（time base）**：`{1, 1000}` 表示 1 个 tick = 1 ms。
- **帧率（frame rate）**：`{30, 1}` 表示 30 帧/秒。两者互为倒数关系：`tb = {fps.den, fps.num}`。

```csharp
double seconds = pts * tb.num / tb.den;                       // 读
long   pts    = (long)(seconds * tb.den / tb.num);            // 写（会引入误差）
long   pts2   = NativeApi.av_rescale_q(pts, fromTb, toTb);    // 正确做法
```

**永远不要用 double 中转时间戳**：一小时的 90 kHz 时间戳有 3.2 亿个 tick，double 只有 53 位尾数，来回转换必然丢精度，表现为音画不同步、seek 落点漂移。

### 8.2 一条时间戳要经过的几个时基

```
容器包(packet)  ── 时基 = AVStream.time_base
   │ 解码
   ▼
解码帧(frame)   ── 时基 = 流时基（本库强制归一化，否则常是 1/1000000）
   │ 缩放/滤镜（不改变 pts 的值）
   ▼
编码帧(frame)   ── 时基 = 编码器 TimeBase（本库默认沿用流时基）
   │ 编码
   ▼
编码包(packet)  ── 时基 = 编码器 TimeBase
   │ Muxer.WritePacket 自动换算
   ▼
输出包(packet)  ── 时基 = 容器给该流分配的时基
```

`Muxer` 在 `WriteHeader` 后会把容器实际使用的时基读回 `MuxerStream.TimeBase`，写包时自动 `av_packet_rescale_ts(EncoderTimeBase → TimeBase)`，调用方不需要手工换算。

### 8.3 DTS 与 PTS

- **PTS**：显示时间。**DTS**：解码时间。有 B 帧时 `DTS ≤ PTS`，顺序可能与显示顺序不同。
- 拿到解码帧后**按 PTS 排序再处理**，不要假设解码输出就是显示顺序。
- 编码器输出的包 **dts 必须单调不减**，`av_interleaved_write_frame` 依赖这一点。

### 8.4 音频不要用帧 pts

音频按样本计数最可靠：`AudioEncoder` 内部维护 `_nextPts`，每送一个 `FrameSize` 就 `+= FrameSize`，时基是 `1/SampleRate`。解码出来的音频 pts 常有空洞/重复，直接用会导致咔哒声。

### 8.5 Seek 的正确姿势

```csharp
demuxer.Seek(TimeSpan.FromSeconds(10), videoStreamIndex);
decoder.Flush();                        // 丢弃解码器内部缓存的帧
// 然后继续读包解码，丢弃 pts < 目标时间的帧
```

`Seek` 用的是 `AVSEEK_FLAG_BACKWARD`：会落在目标时间**之前**的关键帧，所以解码后要跳过一批帧。想要精确到帧，就循环解码直到 `frame.PresentationTime >= target`。

---

## 9. 像素格式、采样格式与声道布局

### 9.1 `AVPixelFormat`

| 格式 | 用途 |
|------|------|
| `YUV420P` | 最通用的 8-bit 4:2:0，H.264/H.265/VP9 默认输入 |
| `YUVJ420P` | full-range 4:2:0（JPEG/MJPEG 用），已标记废弃但 MJPEG 仍需要 |
| `NV12` / `P21` | 硬件编解码/GPU 纹理交换常用 |
| `BGRA` / `RGBA` | 交给 WPF/System.Drawing/SKImage 显示或保存 |
| `GRAY8` | 灰度、算法输入 |
| `YUV420P10LE` | 10-bit HDR |

要点：

- **`linesize` 不等于 `width × 每像素字节`**。解码器为了 SIMD 对齐会补到 32/64 字节倍数。逐行拷贝必须用 `linesize`。
- `linesize` 可能是**负数**（垂直翻转），取长度用 `Math.Abs`。
- 平面数量与高度用 `PixelFormats.GetPlaneCount/GetPlaneHeight` 算，4:2:0 的色度平面只有一半高度，按 `linesize × height` 读会越界。

### 9.2 `AVSampleFormat`

- **packed**：`U8`、`S16`、`S32`、`FLT`、`DBL`、`S64` —— 交错存放（LRLRLR）。
- **planar**：`U8P`、`S16P`、`S32P`、`FLTP`、`DBLP`、`S64P` —— 每个声道一块（LLLL…RRRR…）。
- AAC/MP3/Opus 编码器只吃 **`FLTP`**；声卡/裸 PCM 常用 `S16`。格式不匹配就用 `AudioResampler` 转。

### 9.3 `AVChannelLayout`（FFmpeg 6.0 的分水岭）

老代码里的 `uint64_t channel_layout` 位掩码在 6.0 被替换成结构体：

```c
typedef struct AVChannelLayout {
    enum AVChannelOrder order;   // 0=UNSPEC 1=NATIVE 2=CUSTOM 3=AMBISONIC
    int nb_channels;
    union { uint64_t mask; AVChannelCustom *map; } u;
    void *opaque;
} AVChannelLayout;              // 24 字节
```

**所有权陷阱**：`order == CUSTOM` 时 `u` 是**指针**，指向 FFmpeg 分配的自定义声道表。

- 按值拷贝结构体会得到两个持有同一指针的副本，各自 `av_channel_layout_uninit` → **双重释放**。
- 本库的 `ChannelLayouts.InitializeNative` 只按 `nb_channels` 重建（native 顺序），CUSTOM 时用 `Describe()` 文本重新解析，从根上避免别名。
- 自己写代码时要遵守：要么 `av_channel_layout_copy`，要么只在 native 顺序下按值传递。

---

## 10. 线程安全与并发

### 10.1 FFmpeg 的线程事实清单

| 对象 | 能并发用吗 | 说明 |
|------|-----------|------|
| `AVCodecContext` | ❌ | 文档明确"不能多线程同时使用"；内部可以有工作线程（那是它自己的事） |
| `AVFormatContext` | ❌ | 读写都改内部状态（缓冲区、索引） |
| `SwsContext` / `SwrContext` | ❌ | 内部有滤波系数与延迟线 |
| `AVFilterGraph` | ❌ | 每个滤镜有帧队列 |
| `AVFrame` 引用计数 | ✅ | `av_frame_ref/clone` 内部原子；但**字段读写不是原子的** |
| `AVFrame` 字段 | ❌ | 并发读写同一帧 = 数据竞争 |
| `AVDictionary` | ❌ | 无锁 |
| `av_log` 回调 | ✅（需自行保证） | 可能被任意线程调用 |

### 10.2 本库给出的保证

1. **每个封装对象一把锁**：`Decoder`、`Encoder`、`Demuxer`、`Muxer`、`VideoScaler`、`AudioResampler`、`FilterGraph`、`Frame`、`Packet` 的公开方法都在内部 `lock` 中执行，所以**同一个实例被多线程调用不会崩**，但会串行化。
2. **`SafeHandle` 管生命周期**：`Dispose` 是幂等的；`ReleaseHandle` 在终结器线程也能安全释放；释放后再用抛 `ObjectDisposedException`。
3. **不共享就不加锁**：不同实例之间没有共享状态（除了进程级的日志级别与 `avformat_network_init`）。

### 10.3 四种并发模式

**模式 A：每任务一套流水线（推荐，线性扩展）**

```csharp
await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4 },
    (file, ct) => ValueTask.FromResult(
        Transcoder.Transcode(file, Out(file), new TranscodeOptions { ThreadCount = 1 })));
```

单任务内 `ThreadCount = 1`（避免 N 个任务 × M 个内部线程把 CPU 挤爆），并行度交给外层。

**模式 B：流水线（stage 之间用 Channel 传帧，所有权转移）**

```csharp
var channel = Channel.CreateBounded<Frame>(new BoundedChannelOptions(8)
{
    FullMode = BoundedChannelFullMode.Wait,
    SingleReader = true,
    SingleWriter = true,
});

// 解码线程：产出帧并"交出所有权"，之后不再碰这个 Frame
var producer = Task.Run(() => decoder.Drain(f => channel.Writer.TryWrite(f)));

// 编码线程：消费帧，用完 Dispose
await foreach (Frame frame in channel.Reader.ReadAllAsync())
{
    using (frame)
        encoder.Encode(frame, p => muxer.WritePacket(track, p));
}
```

规则只有一条：**一个 `Frame` 在同一时刻只属于一个线程**。要广播给多个消费者就 `Clone()`（引用计数 +1，不拷贝像素）。

**模式 C：共享只读数据**

`MediaInfo`、`MediaStreamInfo`、`FFmpegBuildInfo` 都是不可变快照，可以随便跨线程读。

**模式 D：共享一个 `Demuxer`（能跑但不推荐）**

内部锁会串行化，多个线程交错拿到包，**顺序没有保证**。真想并行解码同一个文件，每个 worker 自己 `Demuxer.Open` + `Seek` 到自己的区间更简单也更快。

### 10.4 反模式

| 反模式 | 后果 |
|--------|------|
| 多线程共用 `Decoder` | 锁保证不崩，但帧会串（A 线程的包解出 B 线程的帧） |
| 多线程写同一个 `Muxer` | 交织队列被打乱，输出文件损坏 |
| 把 `Frame` 塞进队列后继续用它 | 数据竞争，随机花屏 |
| 在 `LogReceived` 里做 IO/加锁等待 | 阻塞 FFmpeg 内部线程，可能死锁 |
| 锁内回调用户代码 | 用户代码再调本库 → 锁顺序反转 → 死锁 |
| `Task.Run` 里 `using` 外层作用域的对象 | 对象可能在任务执行前就被释放 |

### 10.5 回调的线程与生命周期

- 日志回调委托被静态字段 root，永不回收；回调里**只做格式化和转发**，异常必须吞掉（抛进 native 就是进程崩溃）。
- interrupt callback 的委托是静态的，`opaque` 用 `GCHandle` 保活，`Dispose` 时释放。这是取消网络 IO 的唯一正确方式。

### 10.6 并发测试证据

```
PASS  concurrency/parallel decoders are independent      66 ms   # 8 线程各解码整片，帧数完全一致
PASS  concurrency/shared demuxer serializes reads         7 ms   # 4 线程共享 1 个 demuxer，包不丢不重
PASS  memory/repeated decode stays bounded              363 ms   # 20 轮解码，托管内存增长 < 32 MB
```

---

## 11. 内存与资源管理

### 11.1 谁分配谁释放

| 资源 | 分配 | 释放 | 本库的封装 |
|------|------|------|-----------|
| `AVFrame` | `av_frame_alloc` | `av_frame_free` | `FrameHandle` |
| `AVPacket` | `av_packet_alloc` | `av_packet_free` | `PacketHandle` |
| `AVCodecContext` | `avcodec_alloc_context3` | `avcodec_free_context` | `CodecContextHandle` |
| 输入 `AVFormatContext` | `avformat_alloc_context` | `avformat_close_input` | `InputFormatContextHandle` |
| 输出 `AVFormatContext` | `avformat_alloc_output_context2` | `avformat_free_context` | `OutputFormatContextHandle` |
| `SwsContext` / `SwrContext` / `AVFilterGraph` | `sws_getContext` / `swr_alloc` / `avfilter_graph_alloc` | 对应 free | 各自 Handle |
| `extradata` | `av_malloc` | `avcodec_free_context` 一并释放 | `Decoder.ConfigureContext` |
| 字符串 | `av_malloc` | `av_free` | `FilterGraph` 内部 |

### 11.2 Dispose 顺序

原生对象之间有依赖：**先释放下游，再释放上游**。

```csharp
using var demuxer = Demuxer.Open(...);
using var decoder = Decoder.Create(...);   // 依赖 demuxer 提供的参数（已复制，不持引用）
using var scaler  = VideoScaler.Create(...);
using var encoder = VideoEncoder.Create(...);
using var muxer   = Muxer.Create(...);     // muxer 引用 encoder 的 codecpar（已复制）
```

`using` 的逆序释放恰好是正确顺序。`Muxer` 的 `Dispose` 会在没写 trailer 时尽力补写一次。

### 11.3 减少分配的三板斧

1. **复用 `Frame`/`Packet`**：解码循环里 `decoder.TryReceiveFrame(frame)` 会先 `av_frame_unref` 再填充，一个 `Frame` 可以用到底（注意 unref 会清空格式字段，重新分配缓冲区前要重设）。
2. **`scaler.Convert(src, dst)`**：写入预分配的 `dst`，避免每帧 `av_frame_get_buffer`。
3. **`Frame.Clone()` 而不是拷贝**：同进程内传帧用引用计数，`av_frame_ref` 是 O(1)。

### 11.4 泄漏排查

- 托管侧：`GC.GetTotalMemory(true)` 稳定，但**非托管内存不计入**，不能只看它。
- 非托管侧：任务管理器看进程工作集；或用 `Process.GetCurrentProcess().WorkingSet64` 做长跑对比（测试里就是这么做的：20 轮解码增长 < 256 MB）。
- 结构性排查：所有 `av_*alloc` 都必须有配对的 free；本库用 `SafeHandle` 强制配对，自己写代码时照着做。

---

## 12. 错误处理与诊断

### 12.1 错误码约定

FFmpeg 的所有函数返回 `int`：`>= 0` 成功（有些函数返回字节数/帧数），`< 0` 失败。负数不是 Win32 错误码，而是：

- `-errno`（`-11` = EAGAIN，`-22` = EINVAL，`-2` = ENOENT…）
- 四字符 tag：`AVERROR_EOF`、`AVERROR_EXIT`、`AVERROR_DECODER_NOT_FOUND`…

```csharp
try { MediaInfo.Probe(path); }
catch (FFmpegException ex)
{
    Console.WriteLine($"{ex.Operation} 失败: {ex.ErrorCode} / {ex.Message}");
    if (ex.ErrorCode == FFmpegError.NoSuchFile) { /* 文件不存在 */ }
}
```

`FFmpegError` 提供：`EndOfFile`、`TryAgain`、`InvalidArgument`、`OutOfMemory`、`NoSuchFile`、`IOError`、`ExitRequested`、`InvalidData`、`DecoderNotFound`、`EncoderNotFound`、`OptionNotFound`、`ProtocolNotFound`、`StreamNotFound`、`BitstreamFilterNotFound`，以及 `Text(code)`（走 `av_strerror`）、`Tag(...)`、`IsError/IsEOF/IsTryAgain`。

### 12.2 流控不等于错误

`AVERROR(EAGAIN)` 在 send/receive API 里是**正常流控**：解码器要你先取帧，编码器要你先取包。本库的 `Decode/Encode` 已经把循环写好；自己写循环时不要把 EAGAIN 当异常。

### 12.3 日志

```csharp
FFmpegRuntime.SetLogLevel(LogLevel.Debug);
FFmpegRuntime.LogReceived += m => logger.LogDebug("[ffmpeg/{Level}] {Message}", m.Level, m.Message);
```

日志能定位绝大多数问题（"Invalid data found when processing input"、"Decoder (codec h264) not found"、"Could not find codec parameters"）。生产建议 `Warning`，排障临时开 `Debug`。

### 12.4 常见错误码对照

| 码 | 常量 | 常见原因 |
|----|------|---------|
| -541478725 | `AVERROR_EOF` | 正常结束；不要当异常 |
| -11 | `EAGAIN` | 流控，继续收/发 |
| -2 | `ENOENT` | 路径错、盘符不存在 |
| -22 | `EINVAL` | 参数非法：宽高为奇数、像素格式不匹配、`nb_samples=0` |
| -1414092869 | `AVERROR_EXIT` | interrupt callback 返回 1（取消/超时） |
| -1414549496 | `AVERROR_OPTION_NOT_FOUND` | AVOption 名字写错，或没加 `AV_OPT_SEARCH_CHILDREN` |
| -1414549490 | `AVERROR_DECODER_NOT_FOUND` | 该 build 没编进这个解码器 |
| -1094995529 | `AVERROR_INVALIDDATA` | 码流损坏 / 不是该格式 |

---

## 13. 常见坑清单

1. **忘记 flush**：解码器/B 帧/编码器都会缓存数据，不 `Drain`/`Flush` 就丢尾部若干帧。
2. **把 EAGAIN 当错误**：send/receive 的常规流控。见 12.2。
3. **`av_frame_unref` 后继续用格式字段**：unref 会把 `format`、宽高、`nb_samples`、`ch_layout` 全部清零，重新分配缓冲区前必须重设。
4. **`av_frame_get_buffer` 前没设格式**：宽/高/格式/采样数任一为空 → EINVAL。
5. **`linesize` 当 `width×bpp` 用**：越界或图像错位。
6. **色度平面按整幅高度读**：4:2:0 只有一半高度。
7. **`extradata` 没按 64 字节 padding 分配**：`avcodec_open2` 之后某些 bitstream reader 会读越过末尾 → 随机崩溃。
8. **MP4 里没设 `AV_CODEC_FLAG_GLOBAL_HEADER`**：SPS/PPS 写进码流，播放器黑屏。
9. **时间戳用 double 中转**：精度丢失，长片音画不同步。
10. **帧 pts 直接用解码器给的 `frame.time_base`**：多数解码器不填（留 1/1000000），本库已归一化；自己写代码要显式设。
11. **seek 后不 flush 解码器**：会先吐出 seek 之前缓存的帧。
12. **seek 后期望精确落点**：`AVSEEK_FLAG_BACKWARD` 落在前一个关键帧，要自行丢帧。
13. **编码器像素格式不匹配**：`avcodec_send_frame` 返回 EINVAL，先过 `VideoScaler`。
14. **音频帧样本数不等于 `frame_size`**：AAC 要求 1024；本库 `AudioEncoder` 自动重分块。
15. **`AVChannelLayout` 按值拷贝后各自 uninit**：CUSTOM 布局下双重释放。见 9.3。
16. **`av_dict_set` 后忘记 `av_dict_free`**：泄漏。
17. **`avformat_open_input` 失败后还去 free context**：失败时 FFmpeg 已经释放，重复释放崩溃。
18. **`av_interleaved_write_frame` 后继续用同一个 packet**：它接管了引用并 unref；本库内部 clone 规避。
19. **输出流的 `time_base` 用编码器的**：容器可能改写，必须写包头后回读。
20. **忘记 `av_write_trailer`**：文件没有索引，播放器打不开或时长错误。
21. **多线程共享一个 `AVCodecContext`**：随机崩溃/花屏。见第 10 章。
22. **`LogReceived` 里抛异常**：异常穿过 native 栈 → 进程终止。
23. **DLL 顺序/目录问题**：Windows 按模块名解析依赖，必须先加载 `avutil`。本库按依赖顺序加载并 `SetDllDirectory`。
24. **DLL 位数不匹配**：x64 进程只能加载 x64 DLL；`BadImageFormatException`。
25. **`ffmpeg.exe` 静态构建**：没有导出符号，无法 P/Invoke；必须 shared。
26. **路径含中文/空格**：FFmpeg 只认 UTF-8；本库统一 `Utf8.Z()`，自己传字符串要注意。
27. **在 `finally` 里 `Dispose` 顺序颠倒**：先释放下游（encoder/muxer）再释放上游（demuxer/decoder）。
28. **`Frame.Clone()` 后忘记 Dispose 两侧**：引用计数不归零，帧缓冲不释放。
29. **滤镜图不做 flush**：`fps`/`tpad` 等滤镜会缓存帧。
30. **AVOption 找不到**：编码器私有选项要 `AV_OPT_SEARCH_CHILDREN`（=1），名字用 `threads` 不是 `thread_count`。

---

## 14. 版本兼容与升级

### 14.1 已验证矩阵

| FFmpeg | lavu | lavc | lavf | lavfi | ABI profile | 测试结果 |
|--------|------|------|------|-------|-------------|----------|
| n9.1（当前 latest 构建） | 61 | 63 | 63 | 12 | `61.63` | 28/28 |
| n9.0.2-dev (master 2026-11-25) | 61 | 63 | 63 | 12 | `61.63` | 28/28 |
| 7.1.1 (conda-forge) | 59 | 61 | 61 | 10 | `59.61` | 19/19（基线；新增 Stream 用例未在该环境复跑） |

9.0 与 9.1 复用同一张表：两者我们读写的字段偏移逐项相同，只有 `AVCodecContext`（864→872）与
`AVFormatContext`（480→488）的尾部各增长 8 字节。这两个结构体只由 FFmpeg 分配、本库只持有指针，
所以尾部增长没有影响；`Abi` 里的 `*__SizeOf` 仅供诊断输出使用。

### 14.2 新增一个版本

```powershell
# 1) 把该版本的头文件放到 third_party/ffmpeg-<ver>-win64/include
#    （官方 shared 包自带；或从对应 tag 的源码树取）
# 2) 在 tools/gen_abi.py 的 PROFILES 里加一项；include 是候选目录列表，取第一个存在的
#    "8.1": { "include": [".../ffmpeg-8.1-win64/include"],
#             "libs": { "avutil": 60, "avcodec": 62, "avformat": 62, "avfilter": 11 } }
# 3) 重新生成
python tools/gen_abi.py
# 4) 用新 DLL 跑测试（不需要改任何 C# 代码）
$env:FFMPEG_NATIVE_DIR = "third_party\ffmpeg-8.1-win64\bin"
./scripts/test.ps1
```

若某个字段在新版本被删除，生成器会在 JSON 里写 `-1` 并在控制台 `WARNING`；`AbiAccess` 对应访问器读到的仍是旧偏移，此时应在封装层改用新 API（例如 `avcodec_get_supported_config` 替代直接读 `pix_fmts`）。

### 14.3 为什么"主版本相同就不用重生成"

FFmpeg 在同一 `LIBAVCODEC_VERSION_MAJOR` 内保证 **ABI 兼容**（只会往结构体尾部追加字段），所以 9.1 与 9.0 共用同一张表，不需要重新生成；跨主版本必须重新生成。判断方法：`tools/gen_abi.py --dump 9.x` 与已提交的 `tools/abi/abi-9.x.json` 对比，字段偏移一致即兼容。

### 14.4 未验证版本的行为

`Abi.Select` 找不到匹配的 `(lavu, lavc, lavf, lavfi)` 组合会抛 `FFmpegUnsupportedVersionException`，而不是"猜一个表继续跑"——宁可在启动时失败，也不要在生产里静默写坏内存。

---

## 15. 性能优化

本机（Windows 11，E: 盘 SSD，720p 测试片）实测：

| 场景 | 耗时 | 说明 |
|------|------|------|
| 解码 60 帧 720p H.264 | ~48 ms | ≈ 1250 fps |
| 解码 + 缩放 640×360 + 编码 x264 ultrafast | ~136 ms/2 s 素材 | ≈ 15× 实时 |
| 8 线程各自解码整片 | ~66 ms | 近似线性 |
| probe 一个 MP4 | ~23 ms | 含 `find_stream_info` |

优化建议：

1. **线程数分层**：单任务内让 FFmpeg 用多线程（`ThreadCount=0`）适合单文件离线转码；多任务并行时把 `ThreadCount=1`，避免 `N×M` 线程争抢。
2. **减少格式转换**：解码输出 `YUV420P` 直接喂 x264 可以跳过 `sws_scale`；只有需要缩放/加滤镜时才转换。
3. **复用上下文**：`VideoScaler`、`AudioResampler`、`FilterGraph`、`Frame`、`Packet` 都可跨帧复用，别在循环里 new。
4. **零拷贝传帧**：跨线程用 `Clone()`（引用计数），不要 `byte[]` 拷贝。
5. **选对预设**：`ultrafast` 比 `medium` 快 5–10 倍，码率高 30–50%；直播/预览用 `veryfast` + `zerolatency`。
6. **硬件加速**：`CodecName = "h264_nvenc"` / `"h264_qsv"` / `"h264_amf"`；解码用 `DecoderName = "h264_cuvid"`。注意硬件路径对像素格式/帧上传有额外要求（需要 `hw_frames_ctx`），本库当前只覆盖软件帧路径。
7. **避免每帧分配**：用 `scaler.Convert(src, dst)` + 复用 `dst`。
8. **批量并行**：`BatchTranscoder` 默认并行度 = CPU 核数，I/O 密集（网络源）可调低，CPU 密集（编码）保持核数。

---

## 16. 许可证与合规

- FFmpeg 主体是 **LGPL 2.1+**；启用 `--enable-gpl`（含 x264/x265）后整体变为 **GPL**。
- 本方案通过**动态链接**调用 `av*.dll`，属于 LGPL 允许的"使用库"方式；但如果你的 build 是 GPL（例如带 libx264），**你的整个应用需要满足 GPL**。
- 商用闭源建议：使用 LGPL 构建（`--enable-shared --disable-gpl`），编码用 `mpeg4`/`mjpeg`/`libopenh264`（BSD）或系统自带硬件编码器；或者购买商业授权（如 x264 的商业许可）。
- 专利：H.264/H.265/AV1 有独立专利池，与 FFmpeg 许可无关，商用前需自行评估（AV1 目前免专利费）。
- 分发时随包附带 FFmpeg 的 LICENSE 与所用 build 的配置（`ffmpeg -version` 输出）。

---

## 17. API 速查

```csharp
// 运行时
FFmpegRuntime.Initialize(new FFmpegOptions { NativeDirectory = "...", LogLevel = LogLevel.Warning });
FFmpegRuntime.Build;                       // 版本信息
FFmpegRuntime.LogReceived += m => ...;     // 日志
FFmpegRuntime.SetLogLevel(LogLevel.Debug);

// 探测
MediaInfo info = MediaInfo.Probe(path);
MediaInfo fromStream = MediaInfo.Probe(stream);   // 可 Seek 的 Stream
info.Video / info.Audio / info.Streams / info.Duration / info.BitRate / info.Metadata;

// 解封装
using var demuxer = Demuxer.Open(path, new DemuxOptions { ReadTimeout = TimeSpan.FromSeconds(5) });
using var streamDemuxer = Demuxer.Open(stream);   // 不落盘
while (demuxer.TryReadPacket(packet)) { if (packet.StreamIndex == stream.Index) { ... } }
demuxer.Seek(TimeSpan.FromSeconds(10), stream.Index);

// 解码
using var decoder = Decoder.Create(stream, new DecoderOptions { ThreadCount = 1 });
decoder.Decode(packet, frame => { ... });
decoder.Drain(frame => { ... });
decoder.Flush();

// 缩放 / 重采样 / 滤镜
using var scaler = VideoScaler.Create(sw, sh, sf, w, h, AVPixelFormat.BGRA, InteropFlags.SwsBicubic);
using Frame dst = scaler.Convert(src);
using var resampler = AudioResampler.Create(inRate, inFmt, inLayout, outRate, outFmt, outLayout);
using Frame pcm = resampler.Convert(audioFrame);
using var graph = FilterGraph.CreateVideo(w, h, fmt, tb, fps, "scale=640:360,fps=15");
foreach (Frame f in graph.Process(frame)) { ... }

// 编码
using var encoder = VideoEncoder.Create(new VideoEncoderOptions { CodecName = "libx264", Width = w, Height = h, Crf = 23 });
encoder.Encode(frame, p => muxer.WritePacket(track, p));
encoder.Flush(p => muxer.WritePacket(track, p));

// 封装
using var muxer = Muxer.Create(outPath, "mp4");
using var streamMuxer = Muxer.Create(outputStream, "h264");   // 流输出必须显式给容器名
using var rtpMuxer = Muxer.Create("rtp://192.168.1.20:5004", "rtp", new MuxerOptions
{
    ProtocolOptions = new Dictionary<string, string> { ["pkt_size"] = "1316", ["ttl"] = "16" },
    FormatOptions = new Dictionary<string, string> { ["payload_type"] = "96" },
});
MuxerStream track = muxer.AddVideoStream(encoder);
muxer.WriteHeader();
muxer.WritePacket(track, packet);
muxer.WriteTrailer();
string? sdp = rtpMuxer.GetSdp();               // 写头之后才有 payload type / sprop

// 转码 / 批量
TranscodeResult r = Transcoder.Transcode(inPath, outPath, new TranscodeOptions { Width = 640, Height = 360 });
TranscodeResult fromMemory = Transcoder.Transcode(inStream, outStream, new TranscodeOptions { Format = "h264", AudioCodec = null });
await BatchTranscoder.RunAsync(jobs, options, maxDegreeOfParallelism: 4);

// 内存 MP4 -> H.264 Annex B（参数对齐 ffmpeg 命令行）
using MemoryStream annexB = H264StreamTranscoder.ToMemoryStream(mp4Stream, new H264StreamOptions
{
    Width = 360, Height = 640, FrameRate = 25,
    AspectRatio = new AVRational(9, 16),
    MaxRate = 700_000, BufferSize = 800_000,
    Profile = "baseline", Level = 30, GopSize = 25, KeyframeMin = 30,
});

// RTP 推流（PTS 实时节奏 + SDP + 可选双端口/PS）
RtpPublishResult pushed = RtpPublisher.Publish(inPath, new RtpOptions
{
    Host = "192.168.1.20", VideoPort = 5004, AudioPort = 5006,
    SdpFile = "stream.sdp", Width = 1280, Height = 720, FrameRate = 25,
    Preset = "veryfast", Tune = "zerolatency",
});
// pushed.VideoSdp / pushed.AudioSdp / pushed.Elapsed / pushed.Reconnects

// 自己已有编码循环时：RtpSender（AddVideoStream/AddAudioStream + WriteHeader/WritePacket）
using var sender = new RtpSender(new RtpOptions { Host = "192.168.1.20", VideoPort = 5004, AudioCodec = null });

// 数据
frame.Width/Height/PixelFormat/Pts/TimeBase/PresentationTime/IsKeyFrame
frame.GetDataPointer(plane) / GetLineSize(plane) / GetPlaneSpan(plane) / Clone() / Reset()
packet.Size/Data/Pts/Dts/StreamIndex/IsKeyFrame/ToArray()/Clone()/RescaleTimestamps()

// 辅助
CodecRegistry.HasEncoder("libx264") / ListEncoders() / ListDecoders() / HasFilter("scale")
PixelFormats.GetPlaneCount(fmt) / GetPlaneHeight(fmt, plane, h) / SuggestEncoderFormat(codec)
FFmpegError.Text(code) / FFmpegError.IsError(code)
AVChannelLayout.Default(2) / FromString("5.1") / Describe()
```

---

## 18. 在 Visual Studio 中打开工程（排错）

### 18.1 症状

用 **Visual Studio 2022** 打开 `FFmpegNet.sln` 或任一 `.csproj`，解决方案资源管理器里工程显示为不可用，错误列表只有一行：

```
error : 找不到指定的 SDK"Microsoft.NET.Sdk"。
error MSB4236: 找不到指定的 SDK"Microsoft.NET.Sdk"。
```

展开详细日志才会看到真正的原因：

```
Version 10.0.401 of the .NET SDK requires at least version 18.0.0 of MSBuild.
The current available version of MSBuild is 17.14.40.60911.
Change the .NET SDK specified in global.json to an older version that requires
the MSBuild version currently available.
```

### 18.2 原因

**.NET 10 的 SDK 要求 MSBuild ≥ 18.0，而 VS 2022 自带的是 MSBuild 17.x。**

| IDE | MSBuild | 打开本工程 |
|-----|---------|-----------|
| Visual Studio 2022 17.14 | 17.14.40 | ❌ 报上面的错 |
| Visual Studio 2026 18.10 | 18.10.1 | ✅ 正常 |

错误信息把"MSBuild 版本不够"说成了"找不到 SDK"，很容易误判成工程文件或 SDK 装坏了。

本机踩到的具体诱因是 **`.sln` 的默认打开程序关联到了旧版 VS**：

```text
.sln    -> C:\Tools\Microsoft Visual Studio\2022\Professional\Common7\IDE\devenv.exe   ← 双击 sln 启动的是这个
.csproj -> D:\Program Files\Microsoft Visual Studio\18\Professional\Common7\IDE\devenv.exe
```

双击 `.sln` 实际启动的是 VS 2022，于是必然报错；而 `dotnet build` 用的是 SDK 自带的 MSBuild 18，所以命令行一切正常。判断刚才那次打开用的是哪个 IDE，可以看 `.vs\<解决方案>\v17` 还是 `v18` 目录的写入时间（`v17` = VS 2022 会话）。

### 18.3 修复

1. **用 VS 2026 打开**：右键 `FFmpegNet.sln` → 打开方式 → 选择
   `D:\Program Files\Microsoft Visual Studio\18\Professional\Common7\IDE\devenv.exe` → 勾选"始终使用此应用"。
2. 或在 VS 2026 内 `文件 → 打开 → 项目/解决方案` 手动选择 `.sln`。
3. 确认 IDE 版本：`帮助 → 关于` 应显示 **18.x**。
4. 若确认是 VS 2026 仍然报同一错误（少见），依次尝试：
   - 关闭 VS，删除 `.vs`、`obj`、`bin` 后重开（缓存里可能保留着旧 SDK 的评估结果）；
   - 运行 Visual Studio Installer → **修复**；仓库根的 `.vsconfig` 已列出所需组件，VS 打开解决方案时也会提示安装缺失组件；
   - 把 VS 更新到与 SDK 同期的版本（SDK 10.0.4xx 一般配 VS 18.10 及以上）。

### 18.4 命令行自检

```powershell
dotnet --version             # 应为 10.0.4xx
dotnet build FFmpegNet.sln   # 这条能过，说明 SDK 与工程都没问题，问题只在 IDE 一侧
```

### 18.5 必须用 VS 2022 怎么办

只能把目标框架降到 `net9.0`（本机已装 SDK 9.0.313）：把 `Directory.Build.props` 里的
`<TargetFramework>net10.0</TargetFramework>` 改成 `net9.0`。本库代码没有使用 .NET 10 独有 API，改完可直接编译；
代价是失去 .NET 10 运行时特性，且与本文档其余部分的 `net10.0` 说明不一致。

---

## 19. RTP 推流

### 19.1 为什么需要单独一层

`Muxer.Create("rtp://…", "rtp")` 已经能把包发出去，但直播场景还差四件事：按 PTS 节流（等价 `-re`）、SDP、音视频布局、写失败恢复。`RtpPublisher` 就是在 `Muxer` 之上补这四件事的封装；`Muxer` 本身新增了 `MuxerOptions`（协议/封装 AVOption）与 `GetSdp()`。

### 19.2 三种布局

| Transport | 端口 | 适用 |
|---|---|---|
| `Rtp` + 只有视频 | `VideoPort` | 单路 H.264（`AudioCodec = null`） |
| `Rtp` + 音视频 | `VideoPort` + `AudioPort` | 两个独立 RTP 会话，各一份 SDP（H.264 + AAC） |
| `MpegTsOverRtp` | `VideoPort` | 音视频打成 MPEG-PS 走一个 RTP 会话，GB28181 风格；不生成 SDP |

### 19.3 最快上手

```csharp
RtpPublishResult result = RtpPublisher.Publish(@"in.mp4", new RtpOptions
{
    Host = "192.168.1.20",
    VideoPort = 5004,
    AudioPort = 5006,
    SdpFile = @"stream.sdp",
    Width = 1280, Height = 720, FrameRate = 25,
    Preset = "veryfast", Tune = "zerolatency",
});
```

`Publish` 是同步的；`Pace = true`（默认）时会一直阻塞到最后一帧的发时间。取消用 `RtpOptions.CancellationToken`，节流 sleep 里也会检查。输入还支持 `Stream` 重载（与 `Demuxer.Open(Stream)` 一样要求可 Seek）。

### 19.4 参数

| 成员 | 默认 | 含义 |
|------|------|------|
| `Host` / `VideoPort` / `AudioPort` | `127.0.0.1` / 5004 / 5006 | 目标地址与端口 |
| `Transport` | `Rtp` | `Rtp`（每流一个会话）或 `MpegTsOverRtp`（PS over RTP） |
| `PayloadSize` | 1316 | RTP 协议 `pkt_size`，避免 IP 分片 |
| `Ttl` | null | 组播 TTL |
| `PayloadType` / `AudioPayloadType` | null | RTP 负载类型；null 由 FFmpeg 选（H.264=96、AAC=97） |
| `Pace` | true | 按 PTS 实时发送 |
| `SdpFile` / `AudioSdpFile` | null | SDP 落盘路径；双端口时音频默认 `<SdpFile>.audio.sdp` |
| `Reconnect` / `MaxReconnectAttempts` | true / 3 | 写失败时重建输出并重试 |
| `SendTimeout` | null | 超过该时长没有任何包成功写出时中止（`TimeoutException`）；null 关闭 |
| `ProtocolOptions` | null | 额外协议 AVOption（`localaddr`、`buffer_size`、SRT 的 `timeout`…） |
| `VideoCodec` / `AudioCodec` | `libx264` / `aac` | 设为 null 丢弃对应流 |
| `Width` / `Height` / `FrameRate` / `Crf` / `Preset` / `Tune` / `VideoBitRate` / `AudioBitRate` / `ThreadCount` | — | 与 `TranscodeOptions` 同义 |

### 19.5 实时节流

- 所有流共享一个 `Stopwatch`：首个包的 PTS 作为原点，之后每包按 `(pts - origin)` 等到墙钟时间；音频/视频用同一时钟，接收端按 RTP 时间戳对齐
- 实测 2.00s / 50 帧：`Pace=true` 用时 1.97–2.01s；`Pace=false` 仅 0.15s
- 缺 PTS（`NoPts`）的包不节流；负偏移不等待（B 帧乱序不会卡住）
- sleep 精度 1ms，最后 1ms 自旋；取消 token 在等待循环中生效

### 19.6 SDP

- `Muxer.GetSdp()` 在 `WriteHeader` 之后调用 `av_sdp_create`；`RtpPublisher` 自动生成，**不设置 `SdpFile` 也照样返回**（`RtpPublishResult.VideoSdp` / `AudioSdp`），设置路径时才额外落盘
- `SdpFile` 只是文件路径，不是 SDP 内容；把 SDP 字符串赋给它会被当成路径。SDP 是 muxer 的**输出**，不能反向注入一段自定义 SDP；需要改 `s=`/`c=` 等字段时，对返回的字符串做替换后再用于信令
- H.264：`a=fmtp:96 packetization-mode=1; sprop-parameter-sets=…; profile-level-id=…`。`RtpPublisher` 会把编码器的 `GlobalHeader` 设为 true，保证 extradata 存在
- AAC：`a=rtpmap:97 MPEG4-GENERIC/48000/2` + `a=fmtp:97 … config=…`
- 双端口时视频 SDP 写 `SdpFile`，音频写 `AudioSdpFile`（默认派生 `<name>.audio.sdp`）；只有音频时 `SdpFile` 就是音频 SDP
- 播放：`ffplay -protocol_whitelist file,udp,rtp stream.sdp`
- `s=` 目前是 `No Name`：`av_sdp_create` 从 `AVFormatContext.metadata.title` 取，本库还没有设置容器 metadata 的 API

### 19.7 重连与超时

- `WritePacket` 抛 `FFmpegException` 时：关闭旧 muxer → 重建 → 重新 `AddStream` / `WriteHeader`（SDP 重新生成）→ 重试同一个包；连续失败超过 `MaxReconnectAttempts` 才把异常抛出
- 重连后 SSRC/序号重置，接收端需要重新同步；时间戳继续递增
- 无接收端的 UDP 推送不会报错（内核丢弃），所以 UDP 上“断线”通常不可见；重连主要覆盖 socket/协议错误，以及将来接 RTSP/SRT 时的断链
- 发送超时：`SendTimeout` 是**停滞看门狗**而不是 socket 超时——UDP 无连接、没有“发送完成”可等，`av_interleaved_write_frame` 阻塞在 native 里时 .NET 侧无法抢占。看门狗每 200ms 检查“上次成功写包”的时间，超时后取消整条流水线并抛 `TimeoutException`；等 native 调用返回后立刻生效。要注意它统计的是**包间隔**，`SendTimeout` 必须大于正常帧间隔（25fps 约 40ms）
- 需要连接级超时请走 SRT/TCP，并通过 `ProtocolOptions` 传协议自己的 `timeout`；UDP 侧靠 `Pace` + `PayloadSize` 控制突发
- 不做 RTCP/SR/PLI/NACK/FEC/重传；需要反馈或可靠性请用 RTSP/SRT

### 19.8 低层 API

```csharp
using var muxer = Muxer.Create("rtp://127.0.0.1:5004", "rtp", new MuxerOptions
{
    ProtocolOptions = new Dictionary<string, string> { ["pkt_size"] = "1316" },
    FormatOptions = new Dictionary<string, string> { ["payload_type"] = "96" },
});

MuxerStream track = muxer.AddVideoStream(encoder);   // encoder.GlobalHeader = true（SDP 需要）
muxer.WriteHeader();
string? sdp = muxer.GetSdp();
// 每帧 muxer.WritePacket(track, packet)；需要节奏就自己按 PTS sleep
```

`ProtocolOptions` 交给 `avio_open2`，`FormatOptions` 交给 `avformat_write_header`；`pkt_size`/`ttl` 是 rtp 协议的选项，`payload_type` 是 rtp 封装器的选项。

已经有自己的采集/编码循环时，可以直接用 `RtpSender`（`RtpPublisher` 内部就是它）：

```csharp
using var sender = new RtpSender(new RtpOptions
{
    Host = "192.168.1.20", VideoPort = 5004, AudioCodec = null,
    SdpFile = "stream.sdp",
});

using var encoder = VideoEncoder.Create(new VideoEncoderOptions
{
    CodecName = "libx264", Width = w, Height = h, FrameRate = new AVRational(25, 1),
    GlobalHeader = sender.RequiresGlobalHeader,   // RTP 需要 extradata 才能生成 SDP
});

MuxerStream track = sender.AddVideoStream(encoder);
sender.WriteHeader();

// 每帧：内部按 PTS 节流，并处理写失败重连
sender.WritePacket(track, packet);

sender.WriteTrailer();
string? sdp = sender.VideoSdp;
```

### 19.9 实测与测试

| 用例 | 结果 |
|---|---|
| 视频 RTP + SDP + 节流 | 50 帧 / 216 包 / 2.0s；SDP 含 `sprop-parameter-sets` |
| 音视频双端口 | 视频 216 包 + 音频 94 包；两份 SDP |
| PS over RTP（Pace=false） | 50 帧 + 95 音频包 / 278 包 / 0.14s |
| `payload_type=100`、`pkt_size=1000` | RTP 头 PT=100，最大包 1000 字节，SDP `RTP/AVP 100` |
| 停滞看门狗（`SendTimeout=1ms`） | 立即抛 `TimeoutException`，不会拖满整段 |

对应测试：`rtp/publishes video with SDP and pacing`、`rtp/publishes audio and video on two ports`、`rtp/multiplexes audio+video into PS over RTP`、`rtp/payload type and packet size reach the protocol`、`rtp/send timeout aborts a stalled output`、`rtp/publishes from a Stream and returns the SDP text`。

### 19.10 限制

- 每个 RTP 会话只承载一路编码流（FFmpeg rtp muxer 的限制）；音视频请用双端口或 `MpegTsOverRtp`
- 高层只封装 `rtp://` 目标；`rtsp://`、`srt://` 可以用低层 `Muxer.Create(url, "rtsp"/"mpegts", …)` 尝试，未做高层封装与验证
- 输入仍受 `Demuxer` 限制：一路 best 视频 + 一路 best 音频；字幕/多轨不处理
- 实时输入（RTSP/摄像头）本身有抖动；`Pace` 只保证不早于 PTS 发送，不补发、不重排

---

## 20. Linux / ARM64 移植与部署

### 20.1 支持矩阵

| 平台 | 状态 | 备注 |
|------|------|------|
| Windows x64 | ✅ 完整验证 | 29 项测试 + CI；DLL 在 `bin/` |
| Linux arm64 (glibc) | ⚠️ 代码已适配，**未在实机跑过** | `.so` 在 `lib/`；日志桥接会自动关闭（见 20.3） |
| Linux x64 (glibc) | ⚠️ 同上 | 与 arm64 共用同一套加载逻辑 |
| Alpine / musl | ❌ 未验证 | 需要 musl 版 FFmpeg，预编译包是 glibc |

ABI 表是**按主版本**而不是按平台选择的（`lavu 61 / lavc 63 / lavf 63 / lavfi 12`），所以 Linux 上的 FFmpeg 9.1
复用同一张 `61.63` 表。是否真的兼容由启动自检 + 测试给出结论（见 20.4）。

### 20.2 加载器在 Linux 上的行为

`NativeLibraries` 已不再假设 Windows 的文件名：

- **文件名解析**：`libavcodec.so.63.1.100` → 库名 `avcodec`、主版本 `63`；`libavcodec.so.63` 是同一主版本的符号链接，
  优先选名字最短的那个；`libavcodec.so`（无主版本）作为兜底。
- **候选目录**：显式传入的目录 → `FFMPEG_NATIVE_DIR` → 程序目录 → `runtimes/<rid>/native` → 上面每个目录下的 `lib/`
  → `/usr/local/lib`、`/usr/lib`、`/usr/lib/<triplet>`（如 `aarch64-linux-gnu`）、`/opt/ffmpeg/lib`。
- **依赖顺序**：`avutil → swscale → swresample → avcodec → avformat → avfilter`。
- **失败提示**：`dlopen` 失败时异常里会给出 `ldd <path>` 的建议——Linux 上“库找不到”十有八九是**它依赖的库**
  找不到（SONAME 解析失败），而不是 FFmpeg 本身缺失。

> **SONAME 与 LD_LIBRARY_PATH**：Windows 靠“同名模块已加载”命中依赖，Linux 靠 `DT_NEEDED` 的 SONAME 在
> `LD_LIBRARY_PATH`/RPATH 里查找。按顺序 `dlopen` 绝对路径在正常构建（带 SONAME）上可行；若你的构建没带 SONAME，
> 或进程里已经加载了另一份同名库，就必须让 `LD_LIBRARY_PATH` 指向同一个目录。

### 20.3 AArch64 的 `va_list`：日志桥接为什么会被自动关闭

`av_log_set_callback` 的回调最后一个参数是 `va_list`。它的类型随 ABI 变化：

| 平台 | `va_list` 的实际类型 | 能否当作指针转发 |
|------|---------------------|------------------|
| Windows（x64 / arm64） | `char*` | ✅ |
| Linux x86-64 | `__va_list_tag[1]`（数组退化为指针） | ✅ |
| **Linux AArch64** | **32 字节结构体，按值传递** | ❌ |

在 Linux arm64 上把它声明成 `IntPtr` 只能传过去 8 字节，`av_log_format_line2` 会读到无效内容。因此本库在这类平台上
**跳过 `av_log_set_callback`，保留 FFmpeg 的默认处理器**（写 stderr），并通过两个属性明示：

```csharp
FFmpegRuntime.LogBridgeEnabled      // false
FFmpegRuntime.LogBridgeDisabledReason
// "va_list is a struct (not a pointer) on this ABI; FFmpeg's default stderr logging is used instead"
```

想强制关掉（例如在高并发服务里避免回调开销）：`new FFmpegOptions { EnableLogBridge = false }`。
想在 arm64 上仍然拿到结构化日志，可以给进程挂一个 stderr 管道读取器，或者接受“只调级别不接回调”的方式：

```csharp
FFmpegRuntime.SetLogLevel(LogLevel.Warning);   // 默认处理器仍会打印到 stderr
```

### 20.4 ABI 是否跨平台一致

已核对：本库读写的 15 个结构体里**没有位域**（唯一带位域的 `AVIndexEntry` 只以指针出现）、**没有 `long` 字段**
（不受 LLP64 / LP64 差异影响），指针与 `int64_t` 都是 8 字节，`AVRational` 都是 4 字节对齐。因此 GCC 与 MSVC
生成的布局在这批字段上应当一致。但这属于“推理”，发布前请用下面两条实测确认：

```bash
# 1) 用该机器的头文件重新推导偏移，与仓库里的表逐字段比对
python tools/gen_abi.py --dump 9.x > /tmp/abi-linux.json
diff <(python -m json.tool /tmp/abi-linux.json) <(python -m json.tool tools/abi/abi-9.x.json)

# 2) 跑测试：启动自检会分配真实 AVFrame 写宽高再读回，探针/解码用例会验证 AVFormatContext/AVStream/AVCodecParameters
dotnet build FFmpegNet.sln -c Release
./scripts/test.ps1 -SkipBuild -Configuration Release
```

第 2 步全绿，就等于在这台机器的 ABI 上验证通过。若第 1 步出现差异，请在 `tools/gen_abi.py` 的 `PROFILES` 里
为该平台单独登记（必要时增加 profile 维度），不要沿用 Windows 的表。

### 20.5 准备依赖

```bash
# Windows 风格脚本在 Linux 上用 pwsh 执行；-Os 不指定时会按 uname -m 自动判断
pwsh ./scripts/fetch-ffmpeg.ps1 -Os linux-arm64      # ARM64服务器
pwsh ./scripts/fetch-ffmpeg.ps1 -Os linux-amd64      # x86_64 服务器
pwsh ./scripts/fetch-ffmpeg.ps1 -All                 # 三种目标一次拉齐（缺失的跳过）
pwsh ./scripts/fetch-ffmpeg.ps1 -List                # 先看 release 里有哪些版本/目标/大小
pwsh ./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 -Variant lgpl   # LGPL 变体（不含 x264/x265）
```

别名：`linux-amd64` = `linux-x64` = `linux64`；`linux-arm64` = `arm64` = `aarch64`。
换版本用 `-Version 8.1`，固定到某次构建用 `-Tag autobuild-...`，只想确认要下什么用 `-DryRun`。

解压后的布局是 `bin/`（ffmpeg/ffprobe 可执行）、`lib/`（`libavcodec.so.63` 等）、`include/`（头文件）。
把 `FFMPEG_NATIVE_DIR` 指向包根目录或 `lib/` 都可以，加载器会把 `lib/` 也纳入探测。

```bash
export LD_LIBRARY_PATH=/opt/ffmpeg/lib:$LD_LIBRARY_PATH
```

如果不想依赖环境变量，编译 FFmpeg 时加 rpath：

```bash
./configure --enable-shared --disable-static --extra-ldflags="-Wl,-rpath,'\$\$ORIGIN'"
```

### 20.6 构建与发布

```bash
dotnet publish src/FFmpegNet/FFmpegNet.csproj -c Release -r linux-arm64 --self-contained false
```

- **framework-dependent**（上面这条）体积小，服务器需装 ASP.NET/运行时；
- **self-contained** 去掉 `--self-contained false`，但要确保 FFmpeg 仍是 arm64 构建。

systemd 单元里必须显式给库路径，否则“手工能跑、服务起不来”：

```ini
[Service]
Environment=LD_LIBRARY_PATH=/opt/ffmpeg/lib
WorkingDirectory=/opt/ffmpegnet
ExecStart=/opt/ffmpegnet/FFmpegNet.Demo
```

容器：基础镜像用 `debian:bookworm-slim` 这类 glibc 镜像；Alpine 需要 musl 版 FFmpeg 或 `gcompat`。

### 20.7 常见错误对照

| 现象 | 原因 | 处理 |
|------|------|------|
| `DllNotFoundException: ...libavcodec.so.63` | 目录里没有 `.so`，或只放了 Windows 的 `.dll` | `-Os linuxarm64` 重新下载；确认 `lib/` 里有 `libavcodec.so*` |
| `Failed to load .../libavcodec.so.63`（内层提示 ldd） | 依赖库（如 `libx264.so`、`libz.so`）解析不到 | `ldd libavcodec.so.63` 看 `not found`，补齐或设置 `LD_LIBRARY_PATH` |
| `FFmpegUnsupportedVersionException` | 用的是发行版自带的 FFmpeg（如 Ubuntu 24.04 的 6.1，lavc 60） | 换 9.x 共享库，或为该版本生成 ABI 表 |
| 首次打日志就崩溃（旧版本） | `va_list` 被当成指针 | 本版本已自动关闭日志桥接；确认 `LogBridgeEnabled` |
| `LogReceived` 收不到任何消息 | 日志桥接在该平台被禁用 | 读 stderr，或接受默认处理器输出 |
| 段错误但无堆栈 | 偏移不匹配 / 混用了两个 FFmpeg 版本 | 开 `RunSelfTest`，确认 `FFmpegRuntime.Build` 与 `abi-*.json` 一致 |

---

## 21. 按对端 SDP 推送 RTP

### 21.1 场景与数据流

信令（SIP / WebRTC 的 offer-answer / RTSP DESCRIBE / 私有协商）拿到对端的 SDP 后，本端要按它要求的
**地址、端口、payload type、编码**发送媒体。整条链路是"先转换、再推送"：

```
输入（文件 / RTSP / 内存流）
   → Demuxer → Decoder → Scaler / Resampler        ← 转成对端要的分辨率、采样率、声道
   → Encoder（按 SDP 的编码选 libx264 / libopus / pcm_mulaw …）
   → RTP muxer（payload_type 强制为对端 SDP 里的 PT，按 PTS 节流）
   → UDP
```

对应 API：

```csharp
using FFmpegNet;

// 1) 只看不改：解析 SDP，确认要发什么（不产生任何网络流量）
SdpPlan plan = SdpRtpPublisher.Inspect(peerSdp);
Console.WriteLine($"{plan.Host}: video={plan.Video?.PayloadType} audio={plan.Audio?.PayloadType}");
foreach (string w in plan.Warnings) Console.WriteLine("  warning: " + w);

// 2) 真正推送
SdpPublishResult result = SdpRtpPublisher.Publish(
    @"input.mp4",
    peerSdp,
    new SdpPublishOptions
    {
        Media = SdpMediaKind.Both,   // 或 Video / Audio
        Crf = 28,
        Preset = "veryfast",
        Tune = "zerolatency",        // 直播必加，避免 B 帧堆积
        SendTimeout = TimeSpan.FromSeconds(10),
    },
    progress: new Progress<double>(p => Console.Write($"\r{p:P0}")));

Console.WriteLine(result);   // "video pt=102 H264, audio pt=111 opus, 60 frames, 95 audio packets"
```

命令行等价物（示例程序的 `pushsdp` 子命令）：

```powershell
dotnet samples\FFmpegNet.Demo\bin\Debug\net10.0\FFmpegNet.Demo.dll pushsdp input.mp4 peer.sdp video
```

### 21.2 SDP 的每一项如何影响编码/发送

| SDP 内容 | 作用 | 说明 |
|----------|------|------|
| `c=IN IP4 <addr>` | 目标地址 | 为 `0.0.0.0`/`::` 时必须用 `RemoteHost` 覆盖（SDP 里这样写表示"回发给我"） |
| `m=video <port>` / `m=audio <port>` | 目标端口 | `port=0` 表示对端拒绝该媒体，自动跳过 |
| `m=` 里的 payload 列表 | 候选 PT | 按顺序选**第一个本端能产出的编码** |
| `a=rtpmap:<pt> H264/90000` | 编码 + RTP 时钟 | 决定用哪个编码器、时间戳单位 |
| `a=fmtp:<pt> profile-level-id=42e01f` | H.264 profile/level | `0x42`→baseline，`0x4D`→main，`0x64`→high；`0x1f`→level 3.1 |
| `a=fmtp:<pt> packetization-mode=0` | 打包模式 | 只告警：FFmpeg 固定发 mode 1（FU-A） |
| `a=fmtp:<pt> sprop-parameter-sets=…` | 对端的 SPS/PPS | 只告警：本端发自己编码器的参数集（生成的 SDP 里也会声明） |
| `a=rtpmap:<pt> opus/48000/2` | 音频参数 | 强制 48 kHz、立体声，输入用 `S16` |
| `PCMU` / `PCMA` | G.711 | 强制 8 kHz 单声道、`S16` 输入、64 kbit/s |
| `a=recvonly` / `a=sendonly` / `a=inactive` | 方向 | `sendonly`（对端只发）与 `inactive` 不会被推送 |

支持的编码（`SdpCodecMap.SupportedEncodings`，需你的 FFmpeg 构建含对应编码器）：

| SDP 编码名 | 使用的编码器 | 备注 |
|-----------|-------------|------|
| H264 | `libx264` | 按 profile-level-id 设 profile/level |
| H265 / HEVC | `libx265` | |
| VP8 / VP9 | `libvpx` / `libvpx-vp9` | |
| AV1 | `libsvtav1` | 需要构建内含 SVT-AV1 |
| opus | `libopus` | 48 kHz |
| PCMU / PCMA | `pcm_mulaw` / `pcm_alaw` | 8 kHz mono |
| G722 | `g722` | 编码器 16 kHz，RTP 时钟仍为 8000（FFmpeg 内部处理） |
| AAC / MPEG4-GENERIC | `aac` | |

### 21.3 不在 SDP 里、要你本地决定的

SDP 只描述"怎么打包"，不描述"怎么编码"。以下仍是本地参数（`SdpPublishOptions`）：
分辨率、帧率、码率/CRF、preset、线程数、发送超时、是否节流。

```csharp
new SdpPublishOptions
{
    Width = 1280, Height = 720,     // 不填就用源尺寸
    FrameRate = 25,
    VideoBitRate = 2_500_000,       // 与 Crf 二选一
    PayloadSize = 1200,             // 分片大小，留出 IP/UDP/RTP 头
    Pace = true,                    // 按 PTS 节流（等价 ffmpeg -re）
}
```

### 21.4 限制与注意

1. **音视频必须走不同端口**：实现里每路媒体一个 RTP muxer，端口取自各自的 `m=` 行。若对端把音视频写在
   同一个端口（同一个 `m=` 里的多 PT 不算，指两个 `m=` 同端口），当前不支持。
2. **只支持 RTP/AVP（明文 UDP）**：不支持 `RTP/SAVP`（SRTP 加密）、`UDP/TLS/RTP/SAVPF`（WebRTC 的 DTLS-SRTP）。
   对端是浏览器/WebRTC 场景，需要额外的 DTLS-SRTP 栈，本库不提供。
3. **packetization-mode=0 不支持**：FFmpeg 的 RTP muxer 只做 FU-A 分片；对端若不接受会丢大帧。
4. **sprop-parameter-sets 不保证一致**：本端发送自己的 SPS/PPS（在关键帧带内 + 生成的 SDP 里），
   接收端必须能接受带内参数集。对端若强制要求它给的 sprop，需要二次编码对齐（本库未做）。
5. **B 帧会抬高端到端延迟**：`Tune = "zerolatency"` 且 `MaxBFrames = 0` 更稳。
6. **一次推送一个方向**：`a=sendonly`/`a=inactive` 的对端段不会被推送。

### 21.5 排错

| 现象 | 原因与处理 |
|------|-----------|
| `SDP advertises '0.0.0.0'` | 传 `RemoteHost`，填你实际收到该 SDP 的对端地址 |
| `no sendable audio/video section` | 对端给的编码本端不支持（错误信息会列出支持列表）；或该段 `port=0`/`sendonly` |
| `FFmpegUnsupportedVersionException` | FFmpeg 版本不在 ABI 表内，见第 14 章 |
| 对端收不到包 | 地址是内网/`127.0.0.1`、防火墙挡 UDP、NAT 未打通；先用 `ffplay -protocol_whitelist file,udp,rtp x.sdp` 本机验证 |
| 有包但花屏 | profile/level 与对端不符、缺 SPS/PPS、MTU 分片丢包（调小 `PayloadSize`） |
| 音画不同步 | 两路端口各自节流，网络抖动会累积；对端若支持 RTCP，需要额外实现 NTP 对齐（本库未做） |
