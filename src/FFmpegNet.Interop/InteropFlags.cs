namespace FFmpegNet.Interop;

/// <summary>libavutil log levels (<c>AV_LOG_*</c>).</summary>
public enum LogLevel
{
    /// <summary>Only panics.</summary>
    Panic = 0,

    /// <summary>Fatal errors.</summary>
    Fatal = 8,

    /// <summary>Errors.</summary>
    Error = 16,

    /// <summary>Warnings.</summary>
    Warning = 24,

    /// <summary>Informational messages (FFmpeg's default).</summary>
    Info = 32,

    /// <summary>Verbose messages.</summary>
    Verbose = 40,

    /// <summary>Debug messages.</summary>
    Debug = 48,

    /// <summary>Trace messages.</summary>
    Trace = 56,

    /// <summary>Suppress everything.</summary>
    Quiet = -8,
}

/// <summary>Flag values from the public FFmpeg headers.</summary>
/// <remarks>
/// These are API constants, not ABI: the numbers are stable across releases and are copied from the headers
/// (the generator only handles struct offsets and enums, flags are plain <c>#define</c>s).
/// </remarks>
public static class InteropFlags
{
    /// <summary><c>AV_PKT_FLAG_KEY</c>: the packet contains a key frame.</summary>
    public const int PacketKey = 0x0001;

    /// <summary><c>AV_PKT_FLAG_CORRUPT</c>: the packet is corrupt.</summary>
    public const int PacketCorrupt = 0x0002;

    /// <summary><c>AV_PKT_FLAG_DISCARD</c>: the packet can be discarded.</summary>
    public const int PacketDiscard = 0x0004;

    /// <summary><c>AV_PKT_FLAG_TRUSTED</c>: the packet comes from a trusted source.</summary>
    public const int PacketTrusted = 0x0008;

    /// <summary><c>AV_FRAME_FLAG_KEY</c>: the frame is a key frame (replaces the removed <c>key_frame</c>).</summary>
    public const int FrameKey = 1 << 1;

    /// <summary><c>AV_FRAME_FLAG_CORRUPT</c>.</summary>
    public const int FrameCorrupt = 1 << 0;

    /// <summary><c>AV_FRAME_FLAG_DISCARD</c>.</summary>
    public const int FrameDiscard = 1 << 2;

    /// <summary><c>AV_FRAME_FLAG_INTERLACED</c>.</summary>
    public const int FrameInterlaced = 1 << 3;

    /// <summary><c>AV_CODEC_FLAG_GLOBAL_HEADER</c>: put codec extradata in the container, not in-band.</summary>
    public const int CodecGlobalHeader = 1 << 22;

    /// <summary><c>AV_CODEC_FLAG_LOOP_FILTER</c>: loop filter (H.263/MPEG-4).</summary>
    public const int CodecLoopFilter = 1 << 11;

    /// <summary><c>AV_CODEC_FLAG_LOW_DELAY</c>.</summary>
    public const int CodecLowDelay = 1 << 19;

    /// <summary><c>AV_CODEC_FLAG_BITEXACT</c>: deterministic output, no build/version strings.</summary>
    public const int CodecBitExact = 1 << 23;

    /// <summary><c>AVFMT_NOFILE</c>: the muxer does not use <c>AVFormatContext.pb</c>.</summary>
    public const int FormatNoFile = 0x0001;

    /// <summary><c>AVFMT_GLOBALHEADER</c>: the container wants a global header.</summary>
    public const int FormatGlobalHeader = 0x0040;

    /// <summary><c>AVFMT_NOTIMESTAMPS</c>: the container stores no timestamps.</summary>
    public const int FormatNoTimestamps = 0x0080;

    /// <summary><c>AVFMT_FLAG_CUSTOM_IO</c>: we own the <c>AVIOContext</c>.</summary>
    public const int FormatCustomIO = 0x0080;

    /// <summary><c>AVFMT_FLAG_NOBUFFER</c>.</summary>
    public const int FormatNoBuffer = 0x0040;

    /// <summary><c>AVSEEK_FLAG_BACKWARD</c>: seek to the closest keyframe before the target.</summary>
    public const int SeekBackward = 1;

    /// <summary><c>AVSEEK_FLAG_BYTE</c>: the timestamp is a byte offset.</summary>
    public const int SeekByte = 2;

    /// <summary><c>AVSEEK_FLAG_ANY</c>: allow seeking to non-keyframes.</summary>
    public const int SeekAny = 4;

    /// <summary><c>AVSEEK_FLAG_FRAME</c>: the timestamp is a frame number.</summary>
    public const int SeekFrame = 8;

    /// <summary><c>AVIO_FLAG_READ</c>.</summary>
    public const int IORead = 1;

    /// <summary><c>AVIO_FLAG_WRITE</c>.</summary>
    public const int IOWrite = 2;

    /// <summary><c>AVIO_FLAG_READWRITE</c>.</summary>
    public const int IOReadWrite = 3;

    /// <summary><c>AV_BUFFERSRC_FLAG_PUSH</c>: push immediately instead of waiting for more frames.</summary>
    public const int BufferSrcPush = 4;

    /// <summary><c>AV_BUFFERSRC_FLAG_KEEP_REF</c>: keep a reference to the submitted frame.</summary>
    public const int BufferSrcKeepRef = 8;

    /// <summary><c>SWS_FAST_BILINEAR</c>.</summary>
    public const int SwsFastBilinear = 1 << 0;

    /// <summary><c>SWS_BILINEAR</c>.</summary>
    public const int SwsBilinear = 1 << 1;

    /// <summary><c>SWS_BICUBIC</c> (a good default for downscaling).</summary>
    public const int SwsBicubic = 1 << 2;

    /// <summary><c>SWS_POINT</c> (nearest neighbour).</summary>
    public const int SwsPoint = 1 << 4;

    /// <summary><c>SWS_AREA</c> (best for heavy downscaling).</summary>
    public const int SwsArea = 1 << 5;

    /// <summary><c>SWS_LANCZOS</c> (best quality, slow).</summary>
    public const int SwsLanczos = 1 << 9;

    /// <summary><c>SWS_SPLINE</c>.</summary>
    public const int SwsSpline = 1 << 10;

    /// <summary><c>SWS_ACCURATE_RND</c>.</summary>
    public const int SwsAccurateRound = 1 << 18;

    /// <summary><c>SWS_FULL_CHR_H_INT</c>: full chroma interpolation.</summary>
    public const int SwsFullChromaInt = 1 << 13;

    /// <summary><c>SWR_FLAG_RESAMPLE</c>: resample even when the rate matches.</summary>
    public const int SwrForceResample = 1;
}
