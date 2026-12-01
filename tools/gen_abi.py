#!/usr/bin/env python3
"""Generate C# ABI offset tables + accessors directly from FFmpeg C headers.

Why this exists
---------------
A .NET P/Invoke layer against libav* must know the exact byte offset of every
field it touches (AVFrame.width, AVPacket.data, AVStream.codecpar, ...).  Those
offsets are ABI, not API: they change between FFmpeg major versions and cannot
be guessed.  Hand-written offsets are the #1 source of "works on my build,
crashes on yours" bugs.

This script parses the real headers (the ones shipped with the DLLs), applies
the x86-64 SysV/MS-ABI layout rules that MinGW and MSVC both use for these
types, and emits:

  * tools/abi/<profile>.json          - machine readable offsets (for auditing)
  * src/FFmpegNet.Interop/Abi.g.cs    - C# offset table + typed accessors

Usage:
  python tools/gen_abi.py               # regenerate everything
  python tools/gen_abi.py --dump 9.0    # print computed offsets for one profile
"""
from __future__ import annotations

import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_CS = os.path.join(ROOT, "src", "FFmpegNet.Interop", "Abi.g.cs")
OUT_JSON_DIR = os.path.join(ROOT, "tools", "abi")

# --------------------------------------------------------------------------
# Profiles: FFmpeg release line -> include directory + library major versions
# --------------------------------------------------------------------------
# A profile is one ABI line, not one release: FFmpeg keeps the struct layout
# compatible inside a major version (new fields are appended), so 9.0 and 9.1
# share the offsets we use and only differ in the trailing size. Each profile
# therefore accepts several include directories and uses the first one present,
# which lets the table be regenerated from whichever build the user fetched
# (9.1 is the current download, 9.0 was the original one).
PROFILES = {
    "9.x": {
        "include": [
            os.path.join(ROOT, "third_party", "ffmpeg-9.1-win64",
                         "ffmpeg-n9.1-latest-win64-gpl-shared-9.1", "include"),
            os.path.join(ROOT, "third_party", "ffmpeg-9.0-win64",
                         "ffmpeg-n9.0-latest-win64-gpl-shared-9.0", "include"),
        ],
        "libs": {"avutil": 61, "avcodec": 63, "avformat": 63, "avfilter": 12},
    },
    "7.1": {
        "include": [os.path.join(ROOT, "third_party", "ffmpeg-7.1.1-win64", "include")],
        "libs": {"avutil": 59, "avcodec": 61, "avformat": 61, "avfilter": 10},
    },
}

# Header that declares each struct we need, per library.
STRUCT_HEADERS = {
    "AVFrame": ("avutil", "libavutil/frame.h"),
    "AVRational": ("avutil", "libavutil/rational.h"),
    "AVChannelLayout": ("avutil", "libavutil/channel_layout.h"),
    "AVDictionaryEntry": ("avutil", "libavutil/dict.h"),
    "AVPacket": ("avcodec", "libavcodec/packet.h"),
    "AVCodecParameters": ("avcodec", "libavcodec/codec_par.h"),
    "AVCodec": ("avcodec", "libavcodec/codec.h"),
    "AVIOInterruptCB": ("avformat", "libavformat/avio.h"),
    "AVCodecContext": ("avcodec", "libavcodec/avcodec.h"),
    "AVFormatContext": ("avformat", "libavformat/avformat.h"),
    "AVStream": ("avformat", "libavformat/avformat.h"),
    "AVInputFormat": ("avformat", "libavformat/avformat.h"),
    "AVOutputFormat": ("avformat", "libavformat/avformat.h"),
    "AVFilter": ("avfilter", "libavfilter/avfilter.h"),
    "AVFilterInOut": ("avfilter", "libavfilter/avfilter.h"),
}

# Fields we actually touch, with the C type used for the C# accessor.
# name -> C flavour: "ptr" | "int" | "i64" | "u32" | "i16" | "u8" | "struct:AVRational" | "arr:ptr" | "arr:i64" | "arr:int"
FIELDS = {
    "AVRational": [("num", "int"), ("den", "int")],
    "AVChannelLayout": [("order", "int"), ("nb_channels", "int"),
                        ("u.mask", "u64"), ("u.map", "ptr"), ("opaque", "ptr")],
    "AVDictionaryEntry": [("key", "ptr"), ("value", "ptr")],
    "AVFrame": [
        ("data", "arr:ptr"), ("linesize", "arr:int"), ("extended_data", "ptr"),
        ("width", "int"), ("height", "int"), ("nb_samples", "int"), ("format", "int"),
        ("pict_type", "int"), ("sample_aspect_ratio", "struct:AVRational"),
        ("pts", "i64"), ("pkt_dts", "i64"), ("time_base", "struct:AVRational"),
        ("sample_rate", "int"), ("quality", "int"),
        ("ch_layout", "struct:AVChannelLayout"), ("flags", "int"),
        ("color_range", "int"), ("color_primaries", "int"), ("color_trc", "int"),
        ("colorspace", "int"), ("chroma_location", "int"),
        ("best_effort_timestamp", "i64"), ("metadata", "ptr"),
        ("decode_error_flags", "int"), ("duration", "i64"),
    ],
    "AVPacket": [
        ("buf", "ptr"), ("pts", "i64"), ("dts", "i64"), ("data", "ptr"), ("size", "int"),
        ("stream_index", "int"), ("flags", "int"), ("side_data", "ptr"),
        ("side_data_elems", "int"), ("duration", "i64"), ("pos", "i64"),
        ("time_base", "struct:AVRational"),
    ],
    "AVCodecParameters": [
        ("codec_type", "int"), ("codec_id", "int"), ("codec_tag", "u32"),
        ("extradata", "ptr"), ("extradata_size", "int"), ("format", "int"),
        ("width", "int"), ("height", "int"), ("sample_aspect_ratio", "struct:AVRational"),
        ("framerate", "struct:AVRational"), ("field_order", "int"),
        ("color_range", "int"), ("color_primaries", "int"), ("color_trc", "int"),
        ("color_space", "int"), ("chroma_location", "int"),
        ("ch_layout", "struct:AVChannelLayout"),
        ("sample_rate", "int"), ("block_align", "int"), ("bits_per_coded_sample", "int"),
        ("bits_per_raw_sample", "int"), ("bit_rate", "i64"), ("profile", "int"), ("level", "int"),
        ("video_delay", "int"), ("initial_padding", "int"),
        ("trailing_padding", "int"), ("seek_preroll", "int"),
    ],
    "AVCodec": [("name", "ptr"), ("long_name", "ptr"), ("type", "int"), ("id", "int")],
    "AVFormatContext": [
        ("iformat", "ptr"), ("oformat", "ptr"), ("priv_data", "ptr"), ("pb", "ptr"),
        ("ctx_flags", "int"), ("nb_streams", "u32"), ("streams", "ptr"),
        ("metadata", "ptr"), ("start_time", "i64"), ("duration", "i64"),
        ("bit_rate", "i64"), ("flags", "int"), ("interrupt_callback", "ptr"),
    ],
    "AVStream": [
        ("index", "int"), ("id", "int"), ("codecpar", "ptr"), ("priv_data", "ptr"),
        ("time_base", "struct:AVRational"), ("start_time", "i64"), ("duration", "i64"),
        ("nb_frames", "i64"), ("disposition", "int"), ("discard", "int"),
        ("sample_aspect_ratio", "struct:AVRational"), ("metadata", "ptr"),
        ("avg_frame_rate", "struct:AVRational"), ("r_frame_rate", "struct:AVRational"),
        ("event_flags", "int"),
    ],
    "AVInputFormat": [("name", "ptr"), ("long_name", "ptr"), ("flags", "int"),
                      ("extensions", "ptr")],
    "AVOutputFormat": [("name", "ptr"), ("long_name", "ptr"), ("flags", "int"),
                       ("extensions", "ptr"), ("audio_codec", "int"),
                       ("video_codec", "int"), ("subtitle_codec", "int")],
    "AVFilter": [("name", "ptr"), ("description", "ptr"), ("flags", "int")],
    "AVFilterInOut": [("name", "ptr"), ("filter_ctx", "ptr"), ("pad_idx", "int"), ("next", "ptr")],
    "AVIOInterruptCB": [("callback", "ptr"), ("opaque", "ptr")],
    "AVCodecContext": [
        ("codec_type", "int"), ("codec_id", "int"), ("codec_tag", "u32"),
        ("bit_rate", "i64"), ("flags", "int"), ("flags2", "int"),
        ("extradata", "ptr"), ("extradata_size", "int"),
        ("time_base", "struct:AVRational"), ("gop_size", "int"), ("max_b_frames", "int"),
        ("pix_fmt", "int"), ("sample_fmt", "int"), ("sample_rate", "int"),
        ("pkt_timebase", "struct:AVRational"),
        ("ch_layout", "struct:AVChannelLayout"), ("frame_size", "int"),
        ("width", "int"), ("height", "int"), ("profile", "int"), ("level", "int"),
        ("rc_max_rate", "i64"), ("rc_buffer_size", "int"), ("rc_min_rate", "i64"),
        ("thread_count", "int"), ("thread_type", "int"),
        ("framerate", "struct:AVRational"), ("color_range", "int"),
        ("color_primaries", "int"), ("color_trc", "int"), ("colorspace", "int"),
        ("qmin", "int"), ("qmax", "int"),
    ],
}

PRIM = {
    "char": (1, 1), "int8_t": (1, 1), "uint8_t": (1, 1), "signed": (1, 1),
    "short": (2, 2), "int16_t": (2, 2), "uint16_t": (2, 2),
    "int": (4, 4), "unsigned": (4, 4), "unsigned int": (4, 4), "enum": (4, 4),
    "int32_t": (4, 4), "uint32_t": (4, 4), "float": (4, 4), "long": (8, 8),
    "int64_t": (8, 8), "uint64_t": (8, 8), "double": (8, 8), "size_t": (8, 8),
    "intptr_t": (8, 8), "uintptr_t": (8, 8),
}
PTR = (8, 8)


MACROS: dict[str, int] = {}
UNKNOWN_TYPES: set[str] = set()


def strip_comments(text: str) -> str:
    # Capture integer #defines (array sizes live in macros, e.g. AV_NUM_DATA_POINTERS).
    for m in re.finditer(r"^\s*#\s*define\s+([A-Za-z_]\w*)\s+(\d+)\s*$", text, re.M):
        MACROS.setdefault(m.group(1), int(m.group(2)))
    text = re.sub(r"^\s*#.*$", "", text, flags=re.M)  # drop remaining preprocessor lines
    text = re.sub(r"/\*.*?\*/", " ", text, flags=re.S)
    text = re.sub(r"//[^\n]*", " ", text)
    return text


def find_body(text: str, name: str) -> str:
    """Return the brace-balanced body of `struct <name> { ... }` or typedef form."""
    pattern = re.compile(r"(?:typedef\s+)?struct\s+" + re.escape(name) + r"\s*\{")
    m = pattern.search(text)
    if not m:
        raise KeyError(f"struct {name} not found")
    i = m.end() - 1
    depth = 0
    start = i + 1
    while i < len(text):
        c = text[i]
        if c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0:
                return text[start:i]
        i += 1
    raise ValueError(f"unbalanced braces in {name}")


DECL_RE = re.compile(
    r"^(?P<stars>\s*\**)\s*(?P<name>[A-Za-z_]\w*)\s*(?:\[(?P<arr>[^\]]*)\])?\s*(?::\s*(?P<bits>\d+))?$")


ATTR_RE = re.compile(
    r"\b(?:attribute_deprecated|av_deprecated|attribute_packed|av_unused|av_always_inline)\b"
    r"|__attribute__\s*\(\([^)]*\)\)")


def parse_member(raw: str) -> list[dict]:
    """Split `int width, height;` into declarators sharing one base type."""
    raw = ATTR_RE.sub(" ", raw.strip())
    # Function pointer member: `int (*name)(args)` is a machine pointer.
    fp = re.match(r"^(?:const\s+)?[\w\s\*]*?\(\s*\*\s*([A-Za-z_]\w*)\s*\)\s*\(", raw)
    if fp:
        name = fp.group(1)
        return [dict(prefix="", type="void", stars="*", name=name, arr=None, bits=None, fname=name)]
    raw = re.sub(r"\*\s*(?:const|volatile)\b", "*", raw.strip())
    raw = re.sub(r"\s*\*\s*", "*", raw)
    parts, buf, depth = [], [], 0
    for c in raw:
        if c in "([":
            depth += 1
        elif c in ")]":
            depth -= 1
        if c == "," and depth == 0:
            parts.append("".join(buf).strip())
            buf = []
        else:
            buf.append(c)
    parts.append("".join(buf).strip())

    m = MEMBER_RE.match(parts[0])
    if not m:
        raise ValueError(f"cannot parse member: {raw!r}")
    base = dict(prefix=m.group("prefix"), type=m.group("type"),
                stars=m.group("stars"), fname=m.group("fname"))
    out = []
    first = {"stars": m.group("stars"), "name": m.group("name") or m.group("fname"),
             "arr": m.group("arr"), "bits": m.group("bits"), "fname": m.group("fname")}
    out.append(first)
    for p in parts[1:]:
        d = DECL_RE.match(p)
        if not d:
            raise ValueError(f"cannot parse declarator '{p}' in {raw!r}")
        out.append({"stars": d.group("stars"), "name": d.group("name"),
                    "arr": d.group("arr"), "bits": d.group("bits"), "fname": None})
    return [dict(base, **d) for d in out]


def split_members(body: str) -> list[str]:
    """Split a struct body into top-level member declarations."""
    out, buf, depth = [], [], 0
    for c in body:
        if c in "({[":
            depth += 1
        elif c in ")}]":
            depth -= 1
        if c == ";" and depth == 0:
            out.append("".join(buf).strip())
            buf = []
        else:
            buf.append(c)
    tail = "".join(buf).strip()
    if tail:
        out.append(tail)
    return [m for m in out if m]


MEMBER_RE = re.compile(
    r"^(?P<prefix>(?:(?:const|volatile|struct|enum|union|unsigned|signed)\s+)*)"
    r"(?P<type>[A-Za-z_]\w*)"
    r"(?P<stars>\s*\**)\s*"
    r"(?:\(\s*\*\s*(?P<fname>[A-Za-z_]\w*)\s*\)\s*\([^)]*\)"      # function pointer
    r"|(?P<name>[A-Za-z_]\w*)\s*(?:\[(?P<arr>[^\]]*)\])?\s*(?::\s*(?P<bits>\d+))?)$"
)


class Layout:
    """Computes x86-64 offsets for a struct given parsed members."""

    def __init__(self, struct_sizes: dict[str, tuple[int, int]]):
        self.struct_sizes = struct_sizes  # name -> (size, align)

    def size_align(self, ctype: str, prefix: str, stars: int) -> tuple[int, int]:
        if stars > 0:
            return PTR
        base = ctype
        if "enum" in prefix:
            return PRIM["enum"]
        if base in ("struct", "union", "enum"):  # 'struct Foo *x' already handled by stars
            return PTR
        if base in self.struct_sizes:
            return self.struct_sizes[base]
        if base in PRIM:
            return PRIM[base]
        # Unknown types in these public structs are function-pointer typedefs
        # (e.g. av_format_control_message); treat them as a machine pointer and
        # report so the assumption stays visible.
        UNKNOWN_TYPES.add(base)
        return PTR

    def layout(self, members: list[str], prefix_name: str = "") -> tuple[int, int, dict]:
        offset = 0
        align = 1
        fields: dict[str, int] = {}
        bf_unit_start = None
        bf_used = 0
        bf_size = 0

        def close_bitfield():
            nonlocal offset, bf_unit_start, bf_used
            if bf_unit_start is not None:
                offset = bf_unit_start + bf_size
                bf_unit_start, bf_used = None, 0

        for raw in members:
            stripped = raw.strip()
            if not MEMBER_RE.match(stripped) and stripped.startswith(("union", "struct")):
                close_bitfield()
                inner = stripped[stripped.index("{") + 1: stripped.rindex("}")]
                tail = stripped[stripped.rindex("}") + 1:].strip()
                sub_prefix = f"{tail}." if tail else ""
                is_union = stripped.lstrip().startswith("union")
                _, sub_size, sub_align, sub_fields = self._anon(inner, is_union)
                offset = align_up(offset, sub_align)
                for k, v in sub_fields.items():
                    fields[f"{prefix_name}{sub_prefix}{k}"] = offset + v
                offset += sub_size
                align = max(align, sub_align)
                continue

            for decl in parse_member(stripped):
                stars = decl["stars"].count("*")
                ctype = decl["type"]
                size, a = self.size_align(ctype, decl["prefix"], stars)
                align = max(align, a)

                bits = decl["bits"]
                if bits is not None:
                    bits = int(bits)
                    if bf_unit_start is None or bf_used + bits > size * 8:
                        offset = align_up(offset, a)
                        bf_unit_start = offset
                        bf_used = 0
                        bf_size = size
                    name = decl["name"]
                    if name:
                        fields[f"{prefix_name}{name}"] = bf_unit_start  # byte offset of unit
                    bf_used += bits
                    continue

                close_bitfield()
                name = decl["name"]
                arr = decl["arr"]
                offset = align_up(offset, a)
                if arr:
                    expr = arr.strip()
                    if expr == "":
                        count = 0
                    elif expr.lstrip("0x").isdigit():
                        count = int(expr, 0)
                    elif expr in MACROS:
                        count = MACROS[expr]
                    else:
                        raise ValueError(f"unknown array size '{expr}' in {name}")
                    fields[f"{prefix_name}{name}"] = offset
                    offset += size * count
                else:
                    if name:
                        fields[f"{prefix_name}{name}"] = offset
                    offset += size

        close_bitfield()
        size = align_up(offset, align)
        return 0, size, align, fields

    def _anon(self, inner: str, is_union: bool = False):
        members = split_members(inner)
        if is_union:
            # Union members overlap at offset 0; the union is as big as its largest member.
            size = 0
            align = 1
            fields: dict[str, int] = {}
            for raw in members:
                for decl in parse_member(raw.strip()):
                    stars = decl["stars"].count("*")
                    s, a = self.size_align(decl["type"], decl["prefix"], stars)
                    arr = decl["arr"]
                    count = 1
                    if arr:
                        expr = arr.strip()
                        count = MACROS.get(expr, int(expr, 0) if expr.lstrip("0x").isdigit() else 1)
                    size = max(size, s * count)
                    align = max(align, a)
                    if decl["name"]:
                        fields[decl["name"]] = 0
            return 0, align_up(size, align), align, fields
        off, size, align, fields = self.layout(members)
        return 0, size, align, fields


def align_up(v: int, a: int) -> int:
    return (v + a - 1) // a * a


def compute_profile(version: str) -> tuple[dict, dict]:
    prof = PROFILES[version]
    inc = next((path for path in prof["include"] if os.path.isdir(path)), None)
    if inc is None:
        raise SystemExit(
            f"no include dir for FFmpeg {version}; tried:\n  " + "\n  ".join(prof["include"]) +
            "\nRun scripts/fetch-ffmpeg.ps1 first (it brings the headers along).")

    texts = {}

    # Collect integer macros from every header so array sizes like
    # AV_ERROR_MAX_STRING_SIZE resolve no matter which header defines them.
    for dirpath, _, files in os.walk(inc):
        for fn in files:
            if not fn.endswith(".h"):
                continue
            try:
                with open(os.path.join(dirpath, fn), encoding="utf-8", errors="replace") as f:
                    for line in f:
                        m = re.match(r"\s*#\s*define\s+([A-Za-z_]\w*)\s+(\d+)\s*$", line)
                        if m:
                            MACROS.setdefault(m.group(1), int(m.group(2)))
            except OSError:
                pass

    def text_for(rel: str) -> str:
        if rel not in texts:
            with open(os.path.join(inc, rel), "r", encoding="utf-8", errors="replace") as f:
                texts[rel] = strip_comments(f.read())
        return texts[rel]

    # Pre-declare struct sizes in dependency order.
    sizes: dict[str, tuple[int, int]] = {}
    lay = Layout(sizes)

    def add_struct(name: str):
        lib, rel = STRUCT_HEADERS[name]
        body = find_body(text_for(rel), name)
        members = split_members(body)
        _, size, align, fields = lay.layout(members)
        sizes[name] = (size, align)
        return fields

    results = {}
    order = ["AVRational", "AVChannelLayout", "AVDictionaryEntry", "AVIOInterruptCB",
             "AVCodecContext", "AVFrame", "AVPacket",
             "AVCodecParameters", "AVCodec", "AVFormatContext", "AVStream",
             "AVInputFormat", "AVOutputFormat", "AVFilter", "AVFilterInOut"]
    for name in order:
        fields = add_struct(name)
        results[name] = {
            "size": sizes[name][0],
            "align": sizes[name][1],
            "fields": {f: fields.get(f, -1) for f, _ in FIELDS[name]},
        }
    return results, prof["libs"]


CS_TYPE = {
    "int": "int", "i64": "long", "u32": "uint", "u64": "ulong", "i16": "short",
    "u8": "byte", "ptr": "nint",
}


def cs_type(spec: str) -> str:
    if spec.startswith("arr:"):
        return cs_type(spec[4:])
    if spec.startswith("struct:"):
        return spec.split(":", 1)[1]
    return CS_TYPE[spec]


def accessor_body(struct: str, field: str, spec: str, off_expr: str) -> tuple[str, str]:
    """Return (getter expression, setter statement) for one field."""
    t = cs_type(spec)
    if spec.startswith("arr:"):
        elem = cs_type(spec[4:])
        return (f"*({elem}*)((byte*)p + {off_expr} + index * sizeof({elem}))",
                f"*({elem}*)((byte*)p + {off_expr} + index * sizeof({elem})) = value")
    if t in ("nint", "AVRational", "AVChannelLayout"):
        return f"*({t}*)((byte*)p + {off_expr})", f"*({t}*)((byte*)p + {off_expr}) = value"
    return f"*({t}*)((byte*)p + {off_expr})", f"*({t}*)((byte*)p + {off_expr}) = value"


def emit_cs(profiles: dict[str, tuple[dict, dict]]) -> str:
    lines = []
    a = lines.append
    a("// <auto-generated>")
    a("//   Generated by tools/gen_abi.py from the FFmpeg C headers. DO NOT EDIT.")
    a("//   Each offset is the real byte offset of that field in the native struct,")
    a("//   computed with x86-64 alignment rules. Re-run the generator after changing")
    a("//   FFmpeg versions instead of editing numbers by hand.")
    a("// </auto-generated>")
    a("using System;")
    a("")
    a("namespace FFmpegNet.Interop;")
    a("")
    a("/// <summary>Field offsets and struct sizes for the FFmpeg ABI in use.</summary>")
    a("public static class Abi")
    a("{")
    # field declarations
    names = []
    for struct in FIELDS:
        for field, _ in FIELDS[struct]:
            key = f"{struct}__{field}".replace(".", "_")
            names.append((struct, field, key))
    for struct, field, key in names:
        a(f"    public static int {key};")
    a("")
    for struct in FIELDS:
        a(f"    public static int {struct}__SizeOf;")
    a("")
    # selection routine
    a("    /// <summary>Select the ABI table that matches the loaded libraries.</summary>")
    a("    public static bool Select(int lavu, int lavc, int lavf, int lavflt)")
    a("    {")
    for version, (res, libs) in profiles.items():
        cond = " && ".join(f"{k[3:]} == {v}" for k, v in libs.items())
        var = f"p{version.replace('.', '_')}"
        a(f"        if (lavu == {libs['avutil']} && lavc == {libs['avcodec']} && lavf == {libs['avformat']} && lavflt == {libs['avfilter']})")
        a("        {")
        for struct, field, key in names:
            a(f"            {key} = {res[struct]['fields'][field]};")
        for struct in FIELDS:
            a(f"            {struct}__SizeOf = {res[struct]['size']};")
        a("            return true;")
        a("        }")
    a("        return false;")
    a("    }")
    a("}")
    a("")
    a("/// <summary>Typed field accessors; every access is a raw pointer read at the ABI offset.</summary>")
    a("public static unsafe class AbiAccess")
    a("{")
    for struct, fields in FIELDS.items():
        for field, spec in fields:
            key = "Abi." + f"{struct}__{field}".replace(".", "_")
            acc = field.replace(".", "_")
            name = f"{struct}_{acc}"
            t = cs_type(spec)
            if spec.startswith("arr:"):
                a(f"    public static {t} {name}(nint p, int index) => {accessor_body(struct, field, spec, key)[0]};")
                a(f"    public static void {name}(nint p, int index, {t} value) => {accessor_body(struct, field, spec, key)[1]};")
            else:
                get, set_ = accessor_body(struct, field, spec, key)
                a(f"    public static {t} {name}(nint p) => {get};")
                a(f"    public static void {name}(nint p, {t} value) => {set_};")
    a("}")
    return "\n".join(lines) + "\n"


ENUM_SPECS = [
    ("AVMediaType", "libavutil/avutil.h", "AVMEDIA_TYPE_", "AVMediaType"),
    ("AVPixelFormat", "libavutil/pixfmt.h", "AV_PIX_FMT_", "AVPixelFormat"),
    ("AVSampleFormat", "libavutil/samplefmt.h", "AV_SAMPLE_FMT_", "AVSampleFormat"),
    ("AVCodecID", "libavcodec/codec_id.h", "AV_CODEC_ID_", "AVCodecID"),
]


def parse_enum(text: str, name: str, prefix: str) -> list[tuple[str, int]]:
    m = re.search(r"enum\s+" + re.escape(name) + r"\s*\{", text)
    if not m:
        raise KeyError(f"enum {name} not found")
    i = m.end() - 1
    depth, start = 0, m.end()
    while i < len(text):
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                body = text[start:i]
                break
        i += 1
    out: list[tuple[str, int]] = []
    value = 0
    for entry in body.split(","):
        entry = entry.strip()
        if not entry or entry.startswith("#"):
            continue
        if "=" in entry:
            k, v = entry.split("=", 1)
            k, v = k.strip(), v.strip()
            try:
                value = int(v, 0)
            except ValueError:
                continue
            if k.endswith("NB") or not k.startswith(prefix):
                value = value  # still advance
            else:
                out.append((k[len(prefix):], value))
            value += 1
            continue
        k = entry.strip()
        if k.startswith(prefix):
            out.append((k[len(prefix):], value))
        value += 1
    return out


def emit_enums(version: str) -> str:
    inc = next((path for path in PROFILES[version]["include"] if os.path.isdir(path)), None)
    if inc is None:
        raise SystemExit(
            f"no include dir for FFmpeg {version}; tried:\n  " + "\n  ".join(PROFILES[version]["include"]))
    lines = [
        "// <auto-generated>",
        f"//   Generated by tools/gen_abi.py from the FFmpeg {version} headers. DO NOT EDIT.",
        "//   Enum values are part of the FFmpeg API (not ABI) and are stable across",
        "//   releases; the odd 0x7Fxxxxxx / 0x8xxxxxxx values are intentional.",
        "// </auto-generated>",
        "namespace FFmpegNet.Interop;",
        "",
    ]
    for name, rel, prefix, csname in ENUM_SPECS:
        with open(os.path.join(inc, rel), encoding="utf-8", errors="replace") as f:
            text = strip_comments(f.read())
        try:
            entries = parse_enum(text, name, prefix)
        except KeyError as e:
            print(f"  WARNING {e}")
            continue
        lines.append(f"/// <summary>{name} from {rel}</summary>")
        lines.append(f"public enum {csname} : int")
        lines.append("{")
        seen = set()
        for k, v in entries:
            ident = re.sub(r"[^A-Za-z0-9_]", "_", k)
            if ident in seen or not ident:
                continue
            seen.add(ident)
            if ident[0].isdigit():
                ident = "_" + ident
            lines.append(f"    {ident} = {v},")
        lines.append("}")
        lines.append("")
    return "\n".join(lines) + "\n"


def main() -> int:
    if "--dump" in sys.argv:
        version = sys.argv[sys.argv.index("--dump") + 1]
        res, libs = compute_profile(version)
        print(json.dumps({"version": version, "libs": libs, "structs": res}, indent=2))
        return 0

    os.makedirs(OUT_JSON_DIR, exist_ok=True)
    profiles = {}
    for version in PROFILES:
        res, libs = compute_profile(version)
        profiles[version] = (res, libs)
        out = os.path.join(OUT_JSON_DIR, f"abi-{version}.json")
        with open(out, "w", encoding="utf-8") as f:
            json.dump({"version": version, "libs": libs, "structs": res}, f, indent=2)
        missing = [(s, f) for s, d in res.items() for f, o in d["fields"].items() if o < 0]
        print(f"[{version}] {len(res)} structs -> {out}")
        for s, d in res.items():
            print(f"    {s:20s} size={d['size']:4d} align={d['align']}")
        if missing:
            print(f"    WARNING missing fields: {missing}")

    os.makedirs(os.path.dirname(OUT_CS), exist_ok=True)

    # Render before writing: opening the destination first and then failing would leave a
    # truncated file behind (it happened once when the enum profile name went stale).
    abi_source = emit_cs(profiles)
    with open(OUT_CS, "w", encoding="utf-8", newline="\n") as f:
        f.write(abi_source)
    print(f"wrote {OUT_CS}")

    # Enums come from the newest profile in PROFILES (dict order is insertion order).
    enum_profile = next(iter(PROFILES))
    enums_source = emit_enums(enum_profile)
    enums_cs = os.path.join(os.path.dirname(OUT_CS), "Enums.g.cs")
    with open(enums_cs, "w", encoding="utf-8", newline="\n") as f:
        f.write(enums_source)
    print(f"wrote {enums_cs} (enums from FFmpeg {enum_profile})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
