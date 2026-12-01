# NOTICE

FFmpegNet is licensed under the MIT License (see [LICENSE](LICENSE)).

## FFmpeg

This repository contains **only original .NET code**. It does not distribute
FFmpeg source code, binaries, headers, or any FFmpeg-derived artifact; those are
obtained locally by the user via `scripts/fetch-ffmpeg.ps1` or their own build.
FFmpeg is licensed separately by the FFmpeg project:

- FFmpeg core: **LGPL 2.1 or later** (dynamic linking is the usual way to use it
  from a proprietary application).
- Builds configured with `--enable-gpl` (for example those bundling x264/x265)
  are **GPL**; linking such a build pulls the GPL obligations into your product.

The prebuilt Windows builds referenced by the scripts are third-party GPL
builds, which is one more reason they are not committed here.

## Patents

H.264 / H.265 / AV1 are covered by patent pools independent of any software
license. Evaluate them separately before shipping a commercial product.

## Trademarks

FFmpeg is a trademark of Fabrice Bellard, originator of the FFmpeg project.
This project is not affiliated with or endorsed by the FFmpeg project.
