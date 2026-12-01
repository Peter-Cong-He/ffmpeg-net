# 参与贡献

欢迎 issue 与 PR。这个项目有几条和普通 .NET 库不一样的约束，提交前请先看一遍。

## 环境

| 依赖 | 版本 |
|------|------|
| .NET SDK | 10.0.1xx 及以上（`global.json` 用 `rollForward: latestFeature`） |
| Visual Studio | **2026（MSBuild 18+）**；VS 2022 打开会报"找不到指定的 SDK"，见说明书第 18 章 |
| FFmpeg | **shared** 构建（`--enable-shared`），静态 `ffmpeg.exe` 无法 P/Invoke |
| Python | 3.8+，仅用于 `tools/gen_abi.py` 和 `tools/download_ffmpeg.py` |

准备依赖与跑测试：

```powershell
git clone --depth 1 https://github.com/FFmpeg/FFmpeg.git third_party/ffmpeg-src
./scripts/fetch-ffmpeg.ps1          # 默认取当前 latest 的 9.x 共享库（脚本通过 API 解析资产名）
python tools/gen_abi.py
./scripts/build.ps1
./scripts/test.ps1
```

## 硬性规则

1. **不要提交 `third_party/` 下的任何文件。** 它被 `.gitignore` 忽略；需要时用脚本重新下载。
2. **`Abi.g.cs` / `Enums.g.cs` 是生成文件，不要手改。** 结构体偏移必须来自真实头文件。
   改了 `tools/gen_abi.py` 或新增版本支持时，重新生成并附上 `tools/abi/*.json` 的差异。
3. **新增 FFmpeg 导出时**，在 `NativeApi.cs` 里加委托 + `Bind(...)`，并在
   `docs` 或代码注释里说明它属于哪个库、哪个版本起可用。
4. **任何直接读写 `AVFrame`/`AVPacket`/`AVCodecContext` 字段的代码都要走 `AbiAccess`**，
   不要写死偏移，也不要 `Marshal.PtrToStructure`。
5. **原生对象一律用 `SafeHandle`**，并且保持"每对象一把锁"的既有约定。
6. **不要新增只在 Windows 存在的 P/Invoke**。确实需要时（像 `SetDllDirectoryW`）必须用
   `OperatingSystem.IsWindows()` 包起来，否则 Linux/macOS 上会在第一次调用时抛 `DllNotFoundException`。
7. **库文件名的假设只能出现在 `NativeLibraries` 里**。新增代码不要判断 `.dll` / `.so`，用
   `OperatingSystem.IsWindows()` 或让加载器给出路径。

## 提交前自检

```powershell
./scripts/build.ps1                  # 0 warning 0 error
./scripts/test.ps1                   # 22 个用例全绿
./scripts/test.ps1 -NativeDir third_party/ffmpeg-7.1.1-win64/bin   # 至少再验一个主版本
```

如果改动涉及 ABI 或编码参数，请**同时**在 FFmpeg 9.x 与 7.x 两套 DLL 上跑一遍测试——只在一个版本上通过不算通过。

## 代码风格

- 跟随现有风格：文件级 `namespace X;`、`nint`/`nuint` 优先于 `IntPtr`、公共 API 必须写 XML 文档注释。
- 异常一律用 `FFmpegException(code, operation, detail)`，不要吞掉负返回值。
- 注释解释"为什么"，不要复述"做了什么"。

## PR 描述建议包含

- 解决什么问题（附复现方式）
- 改了哪些层（Interop / 封装 / 生成器 / 文档）
- 在哪些 FFmpeg 版本、哪些机器上验证过
- 是否影响 ABI 表（附 JSON 差异）
