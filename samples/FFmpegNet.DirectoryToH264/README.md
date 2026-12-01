# FFmpegNet.DirectoryToH264

输入既可以是**一个 MP4 文件**，也可以是**一个目录**；每个文件都会转成 H.264（Annex B 裸流），转换结果**只写进 `MemoryStream`**；转换本身不产生临时文件（`--out` 只是可选的检查副本）。

示例覆盖三件事：

1. 引用 `FFmpegNet` 项目并使用进程内 FFmpeg（不启动 `ffmpeg.exe`）。
2. 接收单个文件或遍历目录、读取 MP4、按源分辨率/帧率转码。
3. 把 `Transcoder.Transcode(Stream, Stream, ...)` 的输出写进 `MemoryStream`，并交给调用方。

## 运行

```powershell
# 1) 编译
dotnet build samples\FFmpegNet.DirectoryToH264\FFmpegNet.DirectoryToH264.csproj

# 2a) 转换单个 MP4，把文件路径作为第一个参数
dotnet run --project samples\FFmpegNet.DirectoryToH264 --no-build -- assets\sample-720p.mp4

# 2b) 转换整个目录下的 MP4（--no-build 避免 dotnet run 再触发一次 MSBuild）
dotnet run --project samples\FFmpegNet.DirectoryToH264 --no-build -- assets
```

如果没有设置 `FFMPEG_NATIVE_DIR`，示例会自动从仓库的 `third_party\ffmpeg-*-win64\` 里找 DLL。
在别的机器/项目里运行时，显式指定：

```powershell
$env:FFMPEG_NATIVE_DIR = "D:\ffmpeg\bin"
dotnet run --project samples\FFmpegNet.DirectoryToH264 --no-build -- D:\videos
```

或：

```powershell
dotnet run --project samples\FFmpegNet.DirectoryToH264 --no-build -- D:\videos --native D:\ffmpeg\bin
```

输出示例（`assets\sample-720p.mp4`）：

```
FFmpeg   : n9.0.2-963-g4d831360c9-20261125 (lavu 61, lavc 63, lavf 63, lavfi 12, ABI 61.63)
native   : ...\third_party\ffmpeg-9.0-win64\...\bin
input    : ...\assets\sample-720p.mp4 (file)
settings : libx264 source size @ source fps, CRF 23, preset veryfast, yuv420p
files    : 1 MP4 file(s)

[1/1] sample-720p.mp4
  source : h264 1280x720, 30 fps, 2.00 s
  memory : 60 frames -> 667.9 KB H.264 Annex B (126 ms)
  verify : h264: h264 1280x720 YUV420P; first NAL SPS (7)

1 converted, 0 failed; 667.9 KB of H.264 produced in 0.2 s.
```

### 在 IDE 里调试

IDE 的“命令行参数”里只填**程序参数**，不要带 `dotnet run`、dll/exe 路径。第一个参数必须是 MP4 文件或目录：

- Visual Studio：右键项目 → 属性 → 调试 → 命令行参数填 `assets\sample-720p.mp4`（或 `assets`）；工作目录设为仓库根目录。
  如果工作目录保持默认的项目目录，则填 `..\..\assets\sample-720p.mp4`（或 `..\..\assets`）。
- VS Code：`launch.json` 里写 `"args": ["assets"]`、`"cwd": "${workspaceFolder}"`。
- 终端：`dotnet run` 的 `--` 后面才是程序参数：

  ```powershell
  dotnet run --project samples\FFmpegNet.DirectoryToH264 --no-build -- assets\sample-720p.mp4
  ```

只填 `--width 360 --height 640` 这类选项、不写输入文件/目录，就会得到 `Missing <inputPath>.`。

项目里已经带了 [Properties/launchSettings.json](Properties/launchSettings.json)，F5 的默认参数就是：

```text
assets\sample-720p.mp4 --width 360 --height 640
```

工作目录指向仓库根目录。要换文件，只改第一个参数即可；例如 `D:\videos\演示.mp4 --width 360 --height 640`。

### 常用参数

| 参数 | 说明 |
|------|------|
| `--out <dir>` | 额外把内存里的流保存成 `.264`，仅用于人工检查；转换本身仍然是内存流 |
| `-r`, `--recursive` | 递归子目录（仅目录输入时有效） |
| `--width` / `--height` | 输出尺寸，默认保持源尺寸（奇数会向下取偶） |
| `--fps` | 输出帧率，默认取源帧率四舍五入 |
| `--crf` | x264 质量，0–51，默认 23（越小越清晰、文件越大） |
| `--preset` | x264 预设，默认 `veryfast` |
| `--tune` | 可选，例如 `zerolatency` |
| `--native` | FFmpeg DLL 目录 |

例如缩到 640×360、15 fps、并落一份文件检查：

```powershell
dotnet run --project samples\FFmpegNet.DirectoryToH264 --no-build -- assets `
    --width 640 --height 360 --fps 15 --crf 26 --out out\h264
```

## 关键代码

`H264DirectoryConverter.Convert` 做了三步：

```csharp
// 1) 先探测源文件，拿到宽高/帧率，也顺便确认它有视频流
MediaInfo sourceInfo = MediaInfo.Probe(path);
MediaStreamInfo sourceVideo = sourceInfo.Video
    ?? throw new InvalidDataException($"No video stream found in '{path}'.");

//    默认沿用源宽高/帧率；4:2:0 要求偶数，宽高向下取偶
(int width, int height) = ResolveSize(sourceVideo, options);
int frameRate = ResolveFrameRate(sourceVideo, options);

// 2) 输出目标就是 MemoryStream；Format 必须写，因为流没有扩展名可推断容器
var h264 = new MemoryStream();
using FileStream input = File.OpenRead(path);

TranscodeResult stats = Transcoder.Transcode(input, h264, new TranscodeOptions
{
    VideoCodec = "libx264",
    AudioCodec = null,          // 裸 .264 没有音轨，等价于 ffmpeg -an
    Format = "h264",            // 关键：输出 Annex B 裸流
    Width = width,
    Height = height,
    FrameRate = frameRate,
    Crf = 23,
    Preset = "veryfast",
    VideoPixelFormat = AVPixelFormat.YUV420P,
});

// 3) muxer 写完时 Position 在末尾，回到 0 才能直接读
h264.Position = 0;
```

转换完成后，`ConvertedVideo.H264` 就是可读的 `MemoryStream`：

```csharp
using ConvertedVideo video = H264DirectoryConverter.Convert(@"in\a.mp4");

// 直接消费，例如上传、写 socket、算哈希
byte[] bytes = video.H264.ToArray();

// 或交给别的 API 读（不需要先复制）
video.H264.Position = 0;
await video.H264.CopyToAsync(someUploadStream);
```

`Convert` 内部用 `try/catch` 保证失败时释放 `MemoryStream`；成功时所有权交给调用方，`ConvertedVideo.Dispose()` 会释放它。

## 输出是什么

- 内容是 **H.264 Annex B 裸流**：`00 00 01` / `00 00 00 01` 分隔的 NAL，SPS/PPS 在流内，和 `ffmpeg -i in.mp4 -an -c:v libx264 -f h264 out.264` 一致。
- **没有容器、没有音轨、没有时间戳**。播放器/解码器需要自己按帧率解释节奏；需要音视频或封装信息时，把 `Format` 改成 `"mp4"`（此时输出就是一个 MP4 容器的内存流）。
- 输入 `Stream` 必须可 Seek（MP4 的 `moov` 可能在文件末尾）。示例用 `FileStream`；网络请求体要先复制到 `MemoryStream`/临时文件。
- `MemoryStream` 会随视频长度线性占用内存。目录很大时不要把所有结果同时留住：示例是“转一个、用/存一个、释放一个”。
- 探测输出时看到的帧率来自 FFmpeg 裸 H.264 解复用器的默认值（通常是 25 fps），不代表码流真实帧率；宽高、编码、像素格式是可靠的。

## 不想自己拼 `TranscodeOptions`？

库里有现成的一行封装（默认输出 360×640 / 25 fps / baseline / Annex B）：

```csharp
using var mp4 = File.OpenRead(@"a.mp4");
using MemoryStream h264 = H264StreamTranscoder.ToMemoryStream(mp4);
```

需要自定义尺寸、码率、profile 时，用 `H264StreamOptions`；需要 CRF 或任意 `TranscodeOptions` 时，就像本示例这样直接调 `Transcoder.Transcode`。

## 验证产物

`--out` 保存出的 `.264` 可直接播放：

```powershell
ffplay out\h264\sample-720p.264
```

或看编码信息：

```powershell
ffprobe -v error -select_streams v:0 `
    -show_entries stream=codec_name,width,height,pix_fmt,profile,level `
    -of default=noprint_wrappers=1 out\h264\sample-720p.264
```
