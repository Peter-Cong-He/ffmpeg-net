# third_party — 本地依赖目录（不提交到 Git）

这个目录里的内容**全部被 `.gitignore` 忽略**，只保留本说明文件。原因有三：

1. **体积**：FFmpeg 源码约 115 MB，9.x 共享库解压后约 216 MB，其中 `avcodec-63.dll` 单个就 116 MB，
   超过 GitHub 的 100 MB 单文件硬限制。
2. **许可**：预编译包是 GPL 构建（含 x264/x265）。把它放进 MIT 仓库会让整个仓库的许可变得含混；
   由使用者自行下载更清晰。
3. **可复现**：这些都可以用脚本一条命令拿回来。

## 目录约定

```
third_party/
├─ ffmpeg-src/                     FFmpeg 源码（git clone --depth 1）
├─ ffmpeg-9.1-win64/…/include      ABI 生成用的头文件（当前版本）
├─ ffmpeg-9.1-win64/…/bin          avcodec-63.dll 等运行时（Windows 布局）
├─ ffmpeg-9.1-linuxarm64/…/lib     libavcodec.so.63 等（Linux 布局：lib/ 放共享库，bin/ 放可执行）
├─ ffmpeg-9.0-win64/               初始验证用的 9.0 构建（可选，ABI 表与 9.1 相同）
├─ ffmpeg-7.1.1-win64/             第二套共享库，用于验证版本自适应
└─ downloads/                      下载的压缩包缓存（也忽略）
```

## 重新准备

```powershell
# 1) 源码（只用于查头文件/对照实现）
git clone --depth 1 https://github.com/FFmpeg/FFmpeg.git third_party/ffmpeg-src

# 2) 预编译共享库（含头文件）；需要 Python 或可用的系统 TLS
#    不指定 -Os 时按当前平台自动判断；不指定 -Version 时取 latest 里可用的 9.x
./scripts/fetch-ffmpeg.ps1                  # 当前平台（Windows x64 -> win64）
./scripts/fetch-ffmpeg.ps1 -Os win64        # Windows x64   -> .zip，产物在 bin/
./scripts/fetch-ffmpeg.ps1 -Os linux-amd64  # Linux x86_64  -> .tar.xz，产物在 lib/
./scripts/fetch-ffmpeg.ps1 -Os linux-arm64  # Linux ARM64   -> .tar.xz，产物在 lib/
./scripts/fetch-ffmpeg.ps1 -All             # 三种目标一次拉齐
./scripts/fetch-ffmpeg.ps1 -List            # 列出可用版本 / 目标 / 大小 / gpl|lgpl
./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 -Variant lgpl      # 换 LGPL 变体
./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 -DryRun           # 只解析，不下载
./scripts/fetch-ffmpeg.ps1 -Version 8.1 -Tag autobuild-2026-11-30-12-34   # 固定构建

# 3) 生成 ABI 表（放在 src/FFmpegNet.Interop/Abi.g.cs，这个是提交的）
python tools/gen_abi.py
```

`tools/gen_abi.py` 里的 `PROFILES` 记录了每条 ABI 线可用的头文件目录（列表，取第一个存在的）；
当前 `9.x` 这条线会依次尝试 `ffmpeg-9.1-win64`、`ffmpeg-9.0-win64`，`7.1` 指向 `ffmpeg-7.1.1-win64`。

## 只用预编译库、不拉源码可以吗

可以。`gen_abi.py` 只需要各版本 `include/` 下的头文件，而官方 prebuilt 包自带 `include/`。
`ffmpeg-src` 只是方便对照实现和打补丁时用的。
