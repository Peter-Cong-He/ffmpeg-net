using System.Globalization;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>Lookup helpers for codecs and filters.</summary>
public static unsafe class CodecRegistry
{
    /// <summary>Finds an encoder by codec name (e.g. <c>libx264</c>, <c>aac</c>) or null.</summary>
    public static nint FindEncoder(string name)
    {
        FFmpegRuntime.EnsureInitialized();
        byte[] bytes = Utf8.Z(name);
        fixed (byte* p = bytes)
        {
            return NativeApi.avcodec_find_encoder_by_name(p);
        }
    }

    /// <summary>Finds a decoder by codec name (e.g. <c>h264</c>, <c>aac</c>) or null.</summary>
    public static nint FindDecoder(string name)
    {
        FFmpegRuntime.EnsureInitialized();
        byte[] bytes = Utf8.Z(name);
        fixed (byte* p = bytes)
        {
            return NativeApi.avcodec_find_decoder_by_name(p);
        }
    }

    /// <summary>True when the build contains the named encoder.</summary>
    public static bool HasEncoder(string name) => FindEncoder(name) != 0;

    /// <summary>True when the build contains the named decoder.</summary>
    public static bool HasDecoder(string name) => FindDecoder(name) != 0;

    /// <summary>True when the build contains the named filter.</summary>
    public static bool HasFilter(string name)
    {
        FFmpegRuntime.EnsureInitialized();
        byte[] bytes = Utf8.Z(name);
        fixed (byte* p = bytes)
        {
            return NativeApi.avfilter_get_by_name(p) != 0;
        }
    }

    /// <summary>Names of every encoder compiled into the build.</summary>
    public static IReadOnlyList<string> ListEncoders()
    {
        var names = new List<string>();
        nint opaque = 0;
        while (true)
        {
            nint codec = NativeApi.av_codec_iterate(&opaque);
            if (codec == 0)
            {
                break;
            }

            // Only codecs with a public encoder implementation report a non-NULL encode callback;
            // avcodec_find_encoder does that check for us, so filter through it.
            int id = AbiAccess.AVCodec_id(codec);
            if (NativeApi.avcodec_find_encoder(id) == codec)
            {
                names.Add(Utf8.From(AbiAccess.AVCodec_name(codec)) ?? "?");
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>Names of every decoder compiled into the build.</summary>
    public static IReadOnlyList<string> ListDecoders()
    {
        var names = new List<string>();
        nint opaque = 0;
        while (true)
        {
            nint codec = NativeApi.av_codec_iterate(&opaque);
            if (codec == 0)
            {
                break;
            }

            int id = AbiAccess.AVCodec_id(codec);
            if (NativeApi.avcodec_find_decoder(id) == codec)
            {
                names.Add(Utf8.From(AbiAccess.AVCodec_name(codec)) ?? "?");
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }
}

/// <summary>Options for creating a <see cref="Decoder"/>.</summary>
public sealed class DecoderOptions
{
    /// <summary>Force a specific decoder implementation (e.g. <c>h264_cuvid</c>).</summary>
    public string? DecoderName { get; set; }

    /// <summary>Threads used inside the codec (0 = let FFmpeg decide, 1 = single threaded).</summary>
    public int ThreadCount { get; set; }

    /// <summary>Codec flags such as low delay or fast decode.</summary>
    public int CodecFlags { get; set; }
}

/// <summary>
/// Decodes packets into frames using the modern <c>send_packet</c>/<c>receive_frame</c> API.
/// </summary>
/// <remarks>
/// <para>
/// <b>Threading.</b> A codec context is single-threaded by contract: FFmpeg documents that it must not be used
/// concurrently. This class therefore serializes every call on an internal lock and documents the supported
/// pattern: one decoder per worker thread. Decoding one file with N threads is done by opening N decoders (and
/// ideally N demuxers) rather than by sharing one.
/// </para>
/// <para>
/// <b>Protocol.</b> Push a packet, then pull frames until <c>EAGAIN</c>. A single packet can yield zero frames
/// (B-frames, reordering) or several. When the input ends, send <c>NULL</c> once to flush, then pull until
/// <see cref="FFmpegError.EndOfFile"/>.
/// </para>
/// </remarks>
public sealed unsafe class Decoder : IDisposable
{
    private readonly object _gate = new();
    private CodecContextHandle _handle;
    private bool _disposed;
    private bool _flushSent;

    private Decoder(CodecContextHandle handle, MediaStreamInfo stream, string codecName)
    {
        _handle = handle;
        Stream = stream;
        CodecName = codecName;
    }

    /// <summary>The stream this decoder was configured for.</summary>
    public MediaStreamInfo Stream { get; }

    /// <summary>Name of the decoder implementation in use.</summary>
    public string CodecName { get; }

    /// <summary>Time base of the frames this decoder produces.</summary>
    public AVRational TimeBase => Stream.TimeBase;

    /// <summary>True for a video decoder.</summary>
    public bool IsVideo => Stream.Type == AVMediaType.VIDEO;

    /// <summary>The raw <c>AVCodecContext*</c> (advanced use; do not free).</summary>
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

    /// <summary>Opens a decoder for a probed stream.</summary>
    public static Decoder Create(MediaStreamInfo stream, DecoderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        FFmpegRuntime.EnsureInitialized();

        if (stream.Type is not (AVMediaType.VIDEO or AVMediaType.AUDIO))
        {
            throw new NotSupportedException($"Stream #{stream.Index} is {stream.Type}; only video and audio can be decoded.");
        }

        options ??= new DecoderOptions();

        nint codec;
        if (options.DecoderName is { Length: > 0 } name)
        {
            codec = CodecRegistry.FindDecoder(name);
            if (codec == 0)
            {
                throw new FFmpegException(FFmpegError.DecoderNotFound, "avcodec_find_decoder_by_name", name);
            }
        }
        else
        {
            codec = NativeApi.avcodec_find_decoder((int)stream.CodecId);
            if (codec == 0)
            {
                throw new FFmpegException(FFmpegError.DecoderNotFound, "avcodec_find_decoder", stream.CodecName);
            }
        }

        nint context = NativeApi.avcodec_alloc_context3(codec);
        if (context == 0)
        {
            throw new OutOfMemoryException("avcodec_alloc_context3 returned NULL.");
        }

        try
        {
            ConfigureContext(context, stream, options);
            int result = NativeApi.avcodec_open2(context, codec, null);
            if (result < 0)
            {
                throw new FFmpegException(result, "avcodec_open2", stream.CodecName);
            }

            string actualName = Utf8.From(AbiAccess.AVCodec_name(codec)) ?? stream.CodecName;
            return new Decoder(new CodecContextHandle(context), stream, actualName);
        }
        catch
        {
            nint tmp = context;
            NativeApi.avcodec_free_context(&tmp);
            throw;
        }
    }

    private static unsafe void ConfigureContext(nint context, MediaStreamInfo stream, DecoderOptions options)
    {
        AbiAccess.AVCodecContext_pkt_timebase(context, stream.TimeBase);

        if (stream.Type == AVMediaType.VIDEO)
        {
            if (stream.Width > 0)
            {
                AbiAccess.AVCodecContext_width(context, stream.Width);
            }

            if (stream.Height > 0)
            {
                AbiAccess.AVCodecContext_height(context, stream.Height);
            }

            if (stream.PixelFormat >= 0)
            {
                AbiAccess.AVCodecContext_pix_fmt(context, (int)stream.PixelFormat);
            }
        }
        else
        {
            if (stream.SampleRate > 0)
            {
                AbiAccess.AVCodecContext_sample_rate(context, stream.SampleRate);
            }

            if (stream.SampleFormat >= 0)
            {
                AbiAccess.AVCodecContext_sample_fmt(context, (int)stream.SampleFormat);
            }

            ChannelLayouts.InitializeNative(context + Abi.AVCodecContext__ch_layout, stream.ChannelLayout);
        }

        if (stream.Extradata is { Length: > 0 } extradata)
        {
            // FFmpeg requires extradata to be allocated with av_malloc and zero padded by
            // AV_INPUT_BUFFER_PADDING_SIZE bytes: several bitstream readers peek past the end.
            const int padding = 64;
            nint buffer = NativeApi.av_malloc((nuint)(extradata.Length + padding));
            if (buffer == 0)
            {
                throw new OutOfMemoryException("av_malloc for extradata returned NULL.");
            }

            new Span<byte>((void*)buffer, extradata.Length + padding).Clear();
            extradata.CopyTo(new Span<byte>((void*)buffer, extradata.Length));
            AbiAccess.AVCodecContext_extradata(context, buffer);
            AbiAccess.AVCodecContext_extradata_size(context, extradata.Length);
        }

        if (options.CodecFlags != 0)
        {
            AbiAccess.AVCodecContext_flags(context, options.CodecFlags);
        }

        if (options.ThreadCount != 0)
        {
            byte[] key = Utf8.Z("threads");
            fixed (byte* k = key)
            {
                _ = NativeApi.av_opt_set_int(context, k, options.ThreadCount, 0);
            }
        }
    }

    /// <summary>
    /// Pushes a packet into the decoder. Returns false when the decoder wants frames drained first
    /// (<c>EAGAIN</c>), in which case call <see cref="TryReceiveFrame"/> and retry.
    /// </summary>
    /// <param name="packet">The compressed packet, or null to flush at end of stream.</param>
    public bool TrySendPacket(Packet? packet)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (packet is null)
            {
                if (_flushSent)
                {
                    return false;
                }

                _flushSent = true;
            }

            int result = NativeApi.avcodec_send_packet(
                _handle.DangerousGetHandle(),
                packet is null ? 0 : packet.NativePointer);

            if (result >= 0)
            {
                return true;
            }

            if (result == FFmpegError.TryAgain)
            {
                return false;
            }

            if (result == FFmpegError.EndOfFile)
            {
                return false;
            }

            throw new FFmpegException(result, "avcodec_send_packet");
        }
    }

    /// <summary>
    /// Pulls one decoded frame into <paramref name="frame"/>.
    /// Returns false when no frame is ready (need more packets) or the stream ended.
    /// </summary>
    public bool TryReceiveFrame(Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            ThrowIfDisposed();
            frame.Reset();
            int result = NativeApi.avcodec_receive_frame(_handle.DangerousGetHandle(), frame.NativePointer);
            if (result >= 0)
            {
                // Decoders commonly leave AVFrame.time_base at 1/1000000 (or 0/1), even when pkt_timebase was
                // set, while the pts they emit is in the packet's time base. Restamping with the stream's time
                // base is what makes frame.PresentationTime correct; without it every timestamp is off by
                // three orders of magnitude and seeking/muxing silently produces broken files.
                frame.TimeBase = Stream.TimeBase;
                return true;
            }

            if (result == FFmpegError.TryAgain || result == FFmpegError.EndOfFile)
            {
                return false;
            }

            throw new FFmpegException(result, "avcodec_receive_frame");
        }
    }

    /// <summary>
    /// Decodes one packet and invokes <paramref name="onFrame"/> for every frame it produced.
    /// Handles the send/receive flow-control loop for you.
    /// </summary>
    public void Decode(Packet packet, Action<Frame> onFrame)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(onFrame);

        using var frame = new Frame();
        while (!TrySendPacket(packet))
        {
            if (!TryReceiveFrame(frame))
            {
                break;
            }

            onFrame(frame);
        }

        Drain(onFrame, frame);
    }

    /// <summary>Flushes the decoder after the last packet, invoking <paramref name="onFrame"/> for delayed frames.</summary>
    public void Drain(Action<Frame> onFrame)
    {
        using var frame = new Frame();
        Drain(onFrame, frame);
    }

    private void Drain(Action<Frame> onFrame, Frame frame)
    {
        while (TryReceiveFrame(frame))
        {
            onFrame(frame);
        }
    }

    /// <summary>Drops buffered state (call after seeking).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _flushSent = false;
            NativeApi.avcodec_flush_buffers(_handle.DangerousGetHandle());
        }
    }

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
}

/// <summary>Helpers for building native <c>AVChannelLayout</c> values safely.</summary>
internal static unsafe class ChannelLayouts
{
    /// <summary>
    /// Initializes a native channel layout from a managed copy without aliasing its union pointer.
    /// </summary>
    /// <remarks>
    /// Copying an <c>AVChannelLayout</c> by value is only safe for the native order, where the union holds a mask.
    /// For custom layouts the union is a pointer owned by the source; a value copy would make two owners free the
    /// same allocation. Rebuilding from the channel count (or from the textual description) avoids that.
    /// </remarks>
    public static void InitializeNative(nint target, AVChannelLayout source)
    {
        if (target == 0)
        {
            return;
        }

        const int orderNative = 1;
        const int orderCustom = 2;

        if (source.nb_channels <= 0)
        {
            NativeApi.av_channel_layout_default(target, 2);
            return;
        }

        if (source.order == orderCustom)
        {
            byte[] text = Utf8.Z(source.Describe());
            fixed (byte* p = text)
            {
                if (NativeApi.av_channel_layout_from_string(target, p) >= 0)
                {
                    return;
                }
            }
        }
        else if (source.order == orderNative)
        {
            NativeApi.av_channel_layout_default(target, source.nb_channels);
            return;
        }

        NativeApi.av_channel_layout_default(target, source.nb_channels);
    }
}
