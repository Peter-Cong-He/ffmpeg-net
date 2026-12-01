using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

// =====================================================================================
// Safe handles: every native object is owned by exactly one managed wrapper, and the
// release happens deterministically on Dispose (with a finalizer fallback).
// =====================================================================================

/// <summary>Owns an <c>AVFrame*</c> and frees it with <c>av_frame_free</c>.</summary>
internal sealed class FrameHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public FrameHandle()
        : base(ownsHandle: true)
    {
    }

    public FrameHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override unsafe bool ReleaseHandle()
    {
        nint pointer = handle;
        NativeApi.av_frame_free(&pointer);
        return true;
    }
}

/// <summary>Owns an <c>AVPacket*</c> and frees it with <c>av_packet_free</c>.</summary>
internal sealed class PacketHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public PacketHandle()
        : base(ownsHandle: true)
    {
    }

    public PacketHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override unsafe bool ReleaseHandle()
    {
        nint pointer = handle;
        NativeApi.av_packet_free(&pointer);
        return true;
    }
}

/// <summary>Owns an <c>AVCodecContext*</c> and frees it with <c>avcodec_free_context</c>.</summary>
internal sealed class CodecContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public CodecContextHandle()
        : base(ownsHandle: true)
    {
    }

    public CodecContextHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override unsafe bool ReleaseHandle()
    {
        nint pointer = handle;
        NativeApi.avcodec_free_context(&pointer);
        return true;
    }
}

/// <summary>Owns an input <c>AVFormatContext*</c> and closes it with <c>avformat_close_input</c>.</summary>
internal sealed class InputFormatContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public InputFormatContextHandle()
        : base(ownsHandle: true)
    {
    }

    public InputFormatContextHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override unsafe bool ReleaseHandle()
    {
        nint pointer = handle;
        NativeApi.avformat_close_input(&pointer);
        return true;
    }
}

/// <summary>Owns an output <c>AVFormatContext*</c> and frees it with <c>avformat_free_context</c>.</summary>
internal sealed class OutputFormatContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public OutputFormatContextHandle()
        : base(ownsHandle: true)
    {
    }

    public OutputFormatContextHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override bool ReleaseHandle()
    {
        NativeApi.avformat_free_context(handle);
        return true;
    }
}

/// <summary>Owns an <c>SwsContext*</c>.</summary>
internal sealed class SwsContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SwsContextHandle()
        : base(ownsHandle: true)
    {
    }

    public SwsContextHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override bool ReleaseHandle()
    {
        NativeApi.sws_freeContext(handle);
        return true;
    }
}

/// <summary>Owns a <c>SwrContext*</c>.</summary>
internal sealed class SwrContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SwrContextHandle()
        : base(ownsHandle: true)
    {
    }

    public SwrContextHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override unsafe bool ReleaseHandle()
    {
        nint pointer = handle;
        NativeApi.swr_free(&pointer);
        return true;
    }
}

/// <summary>Owns an <c>AVFilterGraph*</c>.</summary>
internal sealed class FilterGraphHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public FilterGraphHandle()
        : base(ownsHandle: true)
    {
    }

    public FilterGraphHandle(nint pointer)
        : base(ownsHandle: true)
    {
        SetHandle(pointer);
    }

    protected override unsafe bool ReleaseHandle()
    {
        nint pointer = handle;
        NativeApi.avfilter_graph_free(&pointer);
        return true;
    }
}

// =====================================================================================
// Frame / Packet wrappers
// =====================================================================================

/// <summary>
/// A decoded (or to-be-encoded) audio/video frame, wrapping <c>AVFrame</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership.</b> A <see cref="Frame"/> owns one <c>AVFrame</c> struct. Its pixel/audio buffers are reference
/// counted by FFmpeg: <see cref="Clone"/> produces an independent wrapper that shares the same buffers through
/// <c>av_frame_ref</c>, which is safe to hand to another thread without copying.
/// </para>
/// <para>
/// <b>Threading.</b> One <see cref="Frame"/> must not be used by two threads at the same time — the properties
/// lock internally so individual reads are consistent, but a sequence such as "read width, then read data" is
/// not atomic. The supported patterns are: transfer ownership to the consumer thread, or call
/// <see cref="Clone"/> and give each thread its own wrapper.
/// </para>
/// <para>
/// <b>Reuse.</b> Decoders write into a frame you pass in; call <see cref="Reset"/> to drop the previous buffers
/// and reuse the wrapper, which avoids one allocation per frame in hot loops.
/// </para>
/// </remarks>
public sealed class Frame : IDisposable
{
    private readonly object _gate = new();
    private FrameHandle _handle;
    private bool _disposed;

    /// <summary>Allocates an empty frame.</summary>
    public Frame()
    {
        FFmpegRuntime.EnsureInitialized();
        nint pointer = NativeApi.av_frame_alloc();
        if (pointer == 0)
        {
            throw new OutOfMemoryException("av_frame_alloc returned NULL.");
        }

        _handle = new FrameHandle(pointer);
    }

    /// <summary>Takes ownership of an existing native frame (advanced use).</summary>
    public Frame(nint nativePointer, bool ownsHandle = true)
    {
        FFmpegRuntime.EnsureInitialized();
        _handle = ownsHandle ? new FrameHandle(nativePointer) : new FrameHandle(nativePointer);
    }

    /// <summary>The raw <c>AVFrame*</c>. Throws when disposed.</summary>
    public nint NativePointer
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _handle.DangerousGetHandle();
            }
        }
    }

    /// <summary>True when the frame carries video data.</summary>
    public bool IsVideo => NativeFormat >= 0 && Width > 0 && Height > 0;

    /// <summary>Frame width in pixels (video).</summary>
    public int Width
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_width(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_width(PointerUnlocked, value); } }
    }

    /// <summary>Frame height in pixels (video).</summary>
    public int Height
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_height(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_height(PointerUnlocked, value); } }
    }

    /// <summary>Pixel or sample format, depending on the media type.</summary>
    public int NativeFormat
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_format(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_format(PointerUnlocked, value); } }
    }

    /// <summary>Pixel format for video frames.</summary>
    public AVPixelFormat PixelFormat
    {
        get => (AVPixelFormat)NativeFormat;
        set => NativeFormat = (int)value;
    }

    /// <summary>Sample format for audio frames.</summary>
    public AVSampleFormat SampleFormat
    {
        get => (AVSampleFormat)NativeFormat;
        set => NativeFormat = (int)value;
    }

    /// <summary>Presentation timestamp in <see cref="TimeBase"/> units, or <see cref="NoPts"/> when unknown.</summary>
    public long Pts
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_pts(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_pts(PointerUnlocked, value); } }
    }

    /// <summary>Decode timestamp (informational).</summary>
    public long PacketDts
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_pkt_dts(PointerUnlocked); } }
    }

    /// <summary>Time base of <see cref="Pts"/>.</summary>
    public AVRational TimeBase
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_time_base(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_time_base(PointerUnlocked, value); } }
    }

    /// <summary>Presentation time, or null when the frame has no timestamp.</summary>
    public TimeSpan? PresentationTime
    {
        get
        {
            long pts = Pts;
            if (pts == NoPts)
            {
                return null;
            }

            AVRational tb = TimeBase;
            return tb.den == 0 ? null : TimeSpan.FromSeconds(pts * tb.ToDouble());
        }
    }

    /// <summary>True when this frame is a key frame.</summary>
    public bool IsKeyFrame
    {
        get
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                return (AbiAccess.AVFrame_flags(PointerUnlocked) & InteropFlags.FrameKey) != 0;
            }
        }
        set
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                int flags = AbiAccess.AVFrame_flags(PointerUnlocked);
                AbiAccess.AVFrame_flags(PointerUnlocked,
                    value ? flags | InteropFlags.FrameKey : flags & ~InteropFlags.FrameKey);
            }
        }
    }

    /// <summary>Number of audio samples in the frame.</summary>
    public int SampleCount
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_nb_samples(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_nb_samples(PointerUnlocked, value); } }
    }

    /// <summary>Audio sample rate in Hz.</summary>
    public int SampleRate
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_sample_rate(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_sample_rate(PointerUnlocked, value); } }
    }

    /// <summary>Audio channel layout (channel count lives in <see cref="AVChannelLayout.nb_channels"/>).</summary>
    public AVChannelLayout ChannelLayout
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVFrame_ch_layout(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVFrame_ch_layout(PointerUnlocked, value); } }
    }

    /// <summary>Number of audio channels.</summary>
    public int ChannelCount => ChannelLayout.nb_channels;

    /// <summary>Packed or planar sample layout.</summary>
    public bool IsPlanar => SampleFormat is AVSampleFormat.U8P or AVSampleFormat.S16P or AVSampleFormat.S32P
        or AVSampleFormat.FLTP or AVSampleFormat.DBLP or AVSampleFormat.S64P;

    /// <summary>Pointer to a data plane (video) or audio channel.</summary>
    public nint GetDataPointer(int plane)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (plane < 0 || plane > 7)
            {
                throw new ArgumentOutOfRangeException(nameof(plane));
            }

            // Packed audio keeps every channel in plane 0; planar audio and video use one entry per plane.
            if (!IsVideo && !IsPlanar && plane > 0)
            {
                return 0;
            }

            return AbiAccess.AVFrame_data(PointerUnlocked, plane);
        }
    }

    /// <summary>Row size in bytes for a video plane (may be larger than width * bytes per pixel).</summary>
    public int GetLineSize(int plane)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return AbiAccess.AVFrame_linesize(PointerUnlocked, plane);
        }
    }

    /// <summary>
    /// A view over one plane of video data, or over the whole audio buffer when <paramref name="plane"/> is 0.
    /// </summary>
    /// <remarks>The span is only valid while the frame is alive and not re-used; do not store it.</remarks>
    public unsafe Span<byte> GetPlaneSpan(int plane = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            nint data = AbiAccess.AVFrame_data(PointerUnlocked, plane);
            if (data == 0)
            {
                return Span<byte>.Empty;
            }

            int lineSize = AbiAccess.AVFrame_linesize(PointerUnlocked, plane);
            if (IsVideo)
            {
                // Chroma planes are smaller than the luma plane for subsampled formats; using the frame height
                // for them would expose memory past the allocation.
                int rows = PixelFormats.GetPlaneHeight(PixelFormat, plane, Height);
                return new Span<byte>((void*)data, Math.Abs(lineSize) * rows);
            }

            int bytesPerSample = NativeApi.av_get_bytes_per_sample(NativeFormat);
            int samples = SampleCount;
            int channels = IsPlanar ? 1 : Math.Max(1, ChannelCount);
            return new Span<byte>((void*)data, samples * bytesPerSample * channels);
        }
    }

    /// <summary>Drops the frame's buffers so the wrapper can be reused by a decoder.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            NativeApi.av_frame_unref(PointerUnlocked);
        }
    }

    /// <summary>Makes the frame writable (copies the buffers when they are shared).</summary>
    public void MakeWritable()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            FFmpegError.ThrowIfFailed(NativeApi.av_frame_make_writable(PointerUnlocked), "av_frame_make_writable");
        }
    }

    /// <summary>Allocates the frame's buffers for the current width/height/format.</summary>
    public void AllocateBuffer(int alignment = 32)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            FFmpegError.ThrowIfFailed(NativeApi.av_frame_get_buffer(PointerUnlocked, alignment), "av_frame_get_buffer");
        }
    }

    /// <summary>Creates a new wrapper that shares this frame's buffers (reference counted, no copy).</summary>
    public Frame Clone()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            nint clone = NativeApi.av_frame_clone(PointerUnlocked);
            if (clone == 0)
            {
                throw new OutOfMemoryException("av_frame_clone returned NULL.");
            }

            return new Frame(clone);
        }
    }

    /// <summary>Copies the frame properties (not the pixel data) from another frame.</summary>
    public void CopyPropertiesFrom(Frame source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            ThrowIfDisposed();
            FFmpegError.ThrowIfFailed(
                NativeApi.av_frame_copy_props(PointerUnlocked, source.NativePointer),
                "av_frame_copy_props");
        }
    }

    /// <summary>Copies pixel data from another frame with identical dimensions and format.</summary>
    public void CopyDataFrom(Frame source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            ThrowIfDisposed();
            FFmpegError.ThrowIfFailed(NativeApi.av_frame_copy(PointerUnlocked, source.NativePointer), "av_frame_copy");
        }
    }

    /// <summary>The value FFmpeg uses for "no timestamp" (<c>AV_NOPTS_VALUE</c>).</summary>
    public const long NoPts = long.MinValue;

    private nint PointerUnlocked => _handle.DangerousGetHandle();

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _handle.Dispose();
        }
    }

    /// <inheritdoc />
    public override string ToString()
    {
        if (_disposed)
        {
            return "Frame (disposed)";
        }

        return IsVideo
            ? $"{Width}x{Height} {PixelFormat} pts={Pts}"
            : $"{SampleCount} samples {SampleFormat} {ChannelCount}ch {SampleRate}Hz pts={Pts}";
    }
}

/// <summary>
/// A compressed packet (one access unit) produced by a demuxer or an encoder.
/// </summary>
/// <remarks>
/// Ownership and threading follow <see cref="Frame"/>: one wrapper is used by one thread at a time,
/// <see cref="Clone"/> shares the payload through <c>av_packet_ref</c>.
/// </remarks>
public sealed class Packet : IDisposable
{
    private readonly object _gate = new();
    private PacketHandle _handle;
    private bool _disposed;

    /// <summary>Allocates an empty packet.</summary>
    public Packet()
    {
        FFmpegRuntime.EnsureInitialized();
        nint pointer = NativeApi.av_packet_alloc();
        if (pointer == 0)
        {
            throw new OutOfMemoryException("av_packet_alloc returned NULL.");
        }

        _handle = new PacketHandle(pointer);
    }

    /// <summary>Takes ownership of an existing native packet (advanced use).</summary>
    public Packet(nint nativePointer)
    {
        FFmpegRuntime.EnsureInitialized();
        _handle = new PacketHandle(nativePointer);
    }

    /// <summary>The raw <c>AVPacket*</c>.</summary>
    public nint NativePointer
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _handle.DangerousGetHandle();
            }
        }
    }

    /// <summary>Payload size in bytes.</summary>
    public int Size
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_size(PointerUnlocked); } }
    }

    /// <summary>Pointer to the payload.</summary>
    public nint Data
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_data(PointerUnlocked); } }
    }

    /// <summary>Index of the stream this packet belongs to.</summary>
    public int StreamIndex
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_stream_index(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVPacket_stream_index(PointerUnlocked, value); } }
    }

    /// <summary>Presentation timestamp in the stream time base.</summary>
    public long Pts
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_pts(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVPacket_pts(PointerUnlocked, value); } }
    }

    /// <summary>Decode timestamp in the stream time base.</summary>
    public long Dts
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_dts(PointerUnlocked); } }
        set { lock (_gate) { ThrowIfDisposed(); AbiAccess.AVPacket_dts(PointerUnlocked, value); } }
    }

    /// <summary>Packet duration in the stream time base.</summary>
    public long Duration
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_duration(PointerUnlocked); } }
    }

    /// <summary>Raw packet flags (<c>AV_PKT_FLAG_*</c>).</summary>
    public int Flags
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_flags(PointerUnlocked); } }
    }

    /// <summary>True when the packet is marked as a key frame.</summary>
    public bool IsKeyFrame => (Flags & InteropFlags.PacketKey) != 0;

    /// <summary>Position in the input file in bytes, or -1.</summary>
    public long Position
    {
        get { lock (_gate) { ThrowIfDisposed(); return AbiAccess.AVPacket_pos(PointerUnlocked); } }
    }

    /// <summary>A copy of the payload.</summary>
    public unsafe byte[] ToArray()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int size = AbiAccess.AVPacket_size(PointerUnlocked);
            nint data = AbiAccess.AVPacket_data(PointerUnlocked);
            if (size <= 0 || data == 0)
            {
                return [];
            }

            var copy = new byte[size];
            new ReadOnlySpan<byte>((void*)data, size).CopyTo(copy);
            return copy;
        }
    }

    /// <summary>Releases the payload reference, keeping the wrapper for reuse.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            NativeApi.av_packet_unref(PointerUnlocked);
        }
    }

    /// <summary>Creates a new packet that shares the payload (reference counted).</summary>
    public Packet Clone()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            nint clone = NativeApi.av_packet_clone(PointerUnlocked);
            if (clone == 0)
            {
                throw new OutOfMemoryException("av_packet_clone returned NULL.");
            }

            return new Packet(clone);
        }
    }

    /// <summary>Rescales timestamps from one time base to another.</summary>
    public void RescaleTimestamps(AVRational source, AVRational destination)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            NativeApi.av_packet_rescale_ts(PointerUnlocked, source, destination);
        }
    }

    private nint PointerUnlocked => _handle.DangerousGetHandle();

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _handle.Dispose();
        }
    }

    /// <inheritdoc />
    public override string ToString()
        => _disposed ? "Packet (disposed)" : $"Packet stream={StreamIndex} size={Size} pts={Pts} key={IsKeyFrame}";
}
