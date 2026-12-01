#!/usr/bin/env python3
"""Development probe: load the FFmpeg DLLs with ctypes and print facts we rely on.

Used while building the .NET binding to confirm DLL loading, versions, error-tag
constants and which encoders/filters the build actually ships.
"""
import ctypes as C
import os
import sys

INC_BIN = sys.argv[1] if len(sys.argv) > 1 else os.path.join(
    os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
    "third_party", "ffmpeg-9.0-win64",
    "ffmpeg-n9.0-latest-win64-gpl-shared-9.0", "bin")


def load(name):
    return C.WinDLL(os.path.join(INC_BIN, name))


def main() -> int:
    avutil = load("avutil-61.dll")
    avcodec = load("avcodec-63.dll")
    avformat = load("avformat-63.dll")
    avfilter = load("avfilter-12.dll")
    swscale = load("swscale-10.dll")
    swresample = load("swresample-7.dll")

    for lib, fn in [(avutil, "avutil_version"), (avcodec, "avcodec_version"),
                    (avformat, "avformat_version"), (avfilter, "avfilter_version"),
                    (swscale, "swscale_version"), (swresample, "swresample_version")]:
        f = getattr(lib, fn)
        f.restype = C.c_uint
        v = f()
        print(f"{fn:22s} {v}  major={v >> 16} minor={(v >> 8) & 0xff} micro={v & 0xff}")

    avutil.av_version_info.restype = C.c_char_p
    print("av_version_info       ", avutil.av_version_info().decode())

    avutil.av_strerror.argtypes = [C.c_int, C.c_char_p, C.c_size_t]
    avutil.av_strerror.restype = C.c_int

    def tag(a, b, c, d):
        return -C.c_int((a) | (b << 8) | (c << 16) | (d << 24)).value

    candidates = {
        "FFERRTAG(0xF8,'E','O','F')": tag(0xF8, ord('E'), ord('O'), ord('F')),
        "-541478725 (remembered value)": -541478725,
        "EAGAIN(-11)": -11,
        "EINVAL(-22)": -22,
        "FFERRTAG('E','X','I','T')": tag(ord('E'), ord('X'), ord('I'), ord('T')),
        "FFERRTAG('B','U','F','S')": tag(ord('B'), ord('U'), ord('F'), ord('S')),
    }
    buf = C.create_string_buffer(256)
    for label, code in candidates.items():
        avutil.av_strerror(code, buf, 256)
        print(f"av_strerror({code:12d}) [{label:32s}] -> {buf.value.decode(errors='replace')}")

    avcodec.avcodec_find_encoder_by_name.restype = C.c_void_p
    avcodec.avcodec_find_encoder_by_name.argtypes = [C.c_char_p]
    for name in [b"libx264", b"libx265", b"mpeg4", b"mjpeg", b"ffv1", b"libvpx-vp9",
                 b"aac", b"libmp3lame", b"libopus", b"pcm_s16le", b"h264_nvenc"]:
        print(f"encoder {name.decode():12s} -> {'yes' if avcodec.avcodec_find_encoder_by_name(name) else 'no'}")

    avcodec.avcodec_find_decoder_by_name.restype = C.c_void_p
    avcodec.avcodec_find_decoder_by_name.argtypes = [C.c_char_p]
    for name in [b"h264", b"hevc", b"aac", b"vp9", b"av1"]:
        print(f"decoder {name.decode():12s} -> {'yes' if avcodec.avcodec_find_decoder_by_name(name) else 'no'}")

    avfilter.avfilter_get_by_name.restype = C.c_void_p
    avfilter.avfilter_get_by_name.argtypes = [C.c_char_p]
    for name in [b"buffer", b"buffersink", b"scale", b"fps", b"format", b"aresample",
                 b"hue", b"drawtext", b"transpose", b"overlay"]:
        print(f"filter  {name.decode():12s} -> {'yes' if avfilter.avfilter_get_by_name(name) else 'no'}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
