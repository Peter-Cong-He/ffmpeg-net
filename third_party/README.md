# third_party — 本地依赖目录（不提交到 Git）

这个目录里的内容**全部被 `.gitignore` 忽略**，只保留本说明文件。原因有三：

1. **体积**：FFmpeg 源码约 115 MB，9.0 共享库解压后约 216 MB，其中 `avcodec-63.dll` 单个就 116 MB，
   超过 GitHub 的 100 MB 单文件硬限制。
2. **许可**：预编译包是 GPL 构建（含 x264/x265）。把它放进 MIT 仓库会让整个仓库的许可变得含混；
   由使用者自行下载更清晰。
3. **可复现**：这些都可以用脚本一条命令拿回来。

## 目录约定

```
third_party/
├─ ffmpeg-src/                     FFmpeg 源码（git clone --depth 1）
├─ ffmpeg-9.0-win64/…/include      ABI 生成用的头文件
├─ ffmpeg-9.0-win64/…/bin          avcodec-63.dll 等运行时
├─ ffmpeg-7.1.1-win64/             第二套共享库，用于验证版本自适应
└─ downloads/                      下载的压缩包缓存（也忽略）
```

## 重新准备

```powershell
# 1) 源码（只用于查头文件/对照实现）
git clone --depth 1 https://github.com/FFmpeg/FFmpeg.git third_party/ffmpeg-src

# 2) 预编译共享库（含头文件）；需要 Python 或可用的系统 TLS
./scripts/fetch-ffmpeg.ps1 -Version 9.0

# 3) 生成 ABI 表（放在 src/FFmpegNet.Interop/Abi.g.cs，这个是提交的）
python tools/gen_abi.py
```

`tools/gen_abi.py` 里的 `PROFILES` 记录了每个版本的头文件路径；换了版本或换了目录，改那里即可。

## 只用预编译库、不拉源码可以吗

可以。`gen_abi.py` 只需要各版本 `include/` 下的头文件，而官方 prebuilt 包自带 `include/`。
`ffmpeg-src` 只是方便对照实现和打补丁时用的。
