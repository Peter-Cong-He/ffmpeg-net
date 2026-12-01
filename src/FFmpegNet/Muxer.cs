using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>One track of an output container.</summary>
public sealed class MuxerStream
{
    internal MuxerStream(int index, AVMediaType type, AVRational timeBase, AVRational encoderTimeBase)
    {
        Index = index;
        Type = type;
        TimeBase = timeBase;
        EncoderTimeBase = encoderTimeBase;
    }

    /// <summary>Stream index inside the output container.</summary>
    public int Index { get; internal set; }

    /// <summary>Media type.</summary>
    public AVMediaType Type { get; }

    /// <summary>Time base the container uses for this stream (may be changed by <c>avformat_write_header</c>).</summary>
    public AVRational TimeBase { get; internal set; }

    /// <summary>Time base of the packets produced by the encoder.</summary>
    public AVRational EncoderTimeBase { get; }
}

/// <summary>Low-level options applied while opening an output.</summary>
/// <remarks>
/// These are the AVOptions that the higher level API does not model: protocol options go to
/// <c>avio_open2</c> (RTP/UDP: <c>pkt_size</c>, <c>ttl</c>, <c>localaddr</c>, ...), muxer options go to
/// <c>avformat_write_header</c> (RTP: <c>payload_type</c>).
/// </remarks>
public sealed class MuxerOptions
{
    /// <summary>Protocol/AVIO options passed to <c>avio_open2</c>.</summary>
    public Dictionary<string, string>? ProtocolOptions { get; set; }

    /// <summary>Muxer options passed to <c>avformat_write_header</c>.</summary>
    public Dictionary<string, string>? FormatOptions { get; set; }
}

/// <summary>
/// Writes packets into a container.
/// </summary>
/// <remarks>
/// <para>
/// The muxer owns the output file and the interleaving queue: packets can be written in any order and
/// <c>av_interleaved_write_frame</c> buffers them until every stream has data for the current time window.
/// That is why every packet must carry the correct stream index and timestamps in the stream's time base.
/// </para>
/// <para>
/// <b>Threading.</b> Not thread safe. A muxer is a single writer; concurrent producers must funnel packets through
/// one thread (or a channel with a single consumer).
/// </para>
/// </remarks>
public sealed unsafe class Muxer : IDisposable, IPacketSink
{
    private readonly object _gate = new();
    private OutputFormatContextHandle _handle;
    private nint _ioContext;
    private StreamIoContext? _streamIo;
    private readonly IReadOnlyDictionary<string, string>? _formatOptions;
    private bool _disposed;
    private bool _headerWritten;
    private bool _trailerWritten;

    private Muxer(OutputFormatContextHandle handle, nint ioContext, StreamIoContext? streamIo, string formatName,
        bool requiresGlobalHeader, IReadOnlyDictionary<string, string>? formatOptions)
    {
        _handle = handle;
        _ioContext = ioContext;
        _streamIo = streamIo;
        FormatName = formatName;
        RequiresGlobalHeader = requiresGlobalHeader;
        _formatOptions = formatOptions;
    }

    /// <summary>Output container format (e.g. <c>mp4</c>, <c>matroska</c>).</summary>
    public string FormatName { get; }

    /// <summary>
    /// True when the container wants codec headers (SPS/PPS, AudioSpecificConfig) in the container instead of
    /// in-band. MP4/MOV set this; raw streams such as <c>h264</c> do not, so encoders must leave
    /// <c>AV_CODEC_FLAG_GLOBAL_HEADER</c> clear for them.
    /// </summary>
    public bool RequiresGlobalHeader { get; }

    /// <summary>Streams that were added, in container order.</summary>
    public IReadOnlyList<MuxerStream> Streams => _streams;
    private readonly List<MuxerStream> _streams = [];

    /// <summary>The raw <c>AVFormatContext*</c> (advanced use; do not free).</summary>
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

    /// <summary>Creates an output container that writes to a file or URL.</summary>
    /// <param name="path">Output file path or URL (e.g. <c>rtp://239.0.0.1:5004?pkt_size=1316</c>).</param>
    /// <param name="formatName">Container name (e.g. <c>mp4</c>); null lets FFmpeg guess from the extension.</param>
    /// <param name="options">Optional protocol/muxer AVOptions (RTP: <c>pkt_size</c>, <c>ttl</c>, <c>payload_type</c>).</param>
    public static unsafe Muxer Create(string path, string? formatName = null, MuxerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return CreateCore(path, null, formatName, options);
    }

    /// <summary>Creates an output container that writes into a managed <see cref="Stream"/>.</summary>
    /// <param name="stream">Destination stream (a <see cref="MemoryStream"/> is the usual choice).</param>
    /// <param name="formatName">
    /// Container name such as <c>h264</c> or <c>mp4</c>. Required: a stream has no file extension to guess from.
    /// </param>
    /// <remarks>
    /// The muxer does not take ownership of the stream: it stays open and the caller decides when to dispose it.
    /// Formats that rewrite their header (MP4/MOV) need <see cref="Stream.CanSeek"/>; raw formats such as
    /// <c>h264</c> only need <see cref="Stream.CanWrite"/>.
    /// </remarks>
    public static Muxer Create(Stream stream, string formatName)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(formatName);
        if (!stream.CanWrite)
        {
            throw new ArgumentException("The output stream must be writable.", nameof(stream));
        }

        return CreateCore(null, stream, formatName, null);
    }

    private static unsafe Muxer CreateCore(string? path, Stream? stream, string? formatName, MuxerOptions? options)
    {
        FFmpegRuntime.EnsureInitialized();

        nint context = 0;
        byte[] pathBytes = path is null ? [] : Utf8.Z(path);
        byte[] formatBytes = formatName is null ? [] : Utf8.Z(formatName);

        fixed (byte* pathPtr = pathBytes)
        fixed (byte* formatPtr = formatBytes)
        {
            int result = NativeApi.avformat_alloc_output_context2(
                &context, 0, formatBytes.Length > 0 ? formatPtr : null, pathBytes.Length > 0 ? pathPtr : null);

            if (result < 0 || context == 0)
            {
                throw new FFmpegException(result < 0 ? result : FFmpegError.InvalidArgument,
                    "avformat_alloc_output_context2", path ?? formatName ?? "");
            }
        }

        StreamIoContext? streamIo = null;
        try
        {
            nint outputFormat = AbiAccess.AVFormatContext_oformat(context);
            string name = Utf8.From(AbiAccess.AVOutputFormat_name(outputFormat)) ?? "unknown";
            int formatFlags = AbiAccess.AVOutputFormat_flags(outputFormat);

            nint ioContext = 0;
            if ((formatFlags & InteropFlags.FormatNoFile) == 0)
            {
                if (stream is not null)
                {
                    streamIo = StreamIoContext.CreateWrite(stream);
                    ioContext = streamIo.NativePointer;

                    // Tell libavformat that it does not own the AVIOContext: freeing the context must not
                    // close (and thereby free) our custom I/O.
                    AbiAccess.AVFormatContext_flags(context,
                        AbiAccess.AVFormatContext_flags(context) | InteropFlags.FormatCustomIO);
                }
                else
                {
                    nint protocolDict = 0;
                    try
                    {
                        if (options?.ProtocolOptions is { Count: > 0 } protocolOptions)
                        {
                            foreach ((string key, string value) in protocolOptions)
                            {
                                SetDictionaryEntry(ref protocolDict, key, value);
                            }
                        }

                        int openResult;
                        fixed (byte* pathPtr = pathBytes)
                        {
                            nint dict = protocolDict;
                            openResult = NativeApi.avio_open2(
                                &ioContext, pathPtr, InteropFlags.IOWrite, 0,
                                dict == 0 ? null : &dict);
                            protocolDict = dict;
                        }

                        if (openResult < 0)
                        {
                            throw new FFmpegException(openResult, "avio_open2", path!);
                        }
                    }
                    finally
                    {
                        if (protocolDict != 0)
                        {
                            nint tmp = protocolDict;
                            NativeApi.av_dict_free(&tmp);
                        }
                    }
                }

                AbiAccess.AVFormatContext_pb(context, ioContext);
            }

            IReadOnlyDictionary<string, string>? formatOptions =
                options?.FormatOptions is { Count: > 0 } format
                    ? new Dictionary<string, string>(format)
                    : null;

            return new Muxer(
                new OutputFormatContextHandle(context),
                ioContext,
                streamIo,
                name,
                (formatFlags & InteropFlags.FormatGlobalHeader) != 0,
                formatOptions);
        }
        catch
        {
            if (streamIo is not null)
            {
                AbiAccess.AVFormatContext_pb(context, 0);
                streamIo.Dispose();
            }

            NativeApi.avformat_free_context(context);
            throw;
        }
    }

    /// <summary>Adds a video track whose codec parameters come from an opened encoder.</summary>
    public MuxerStream AddVideoStream(VideoEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        lock (_gate)
        {
            ThrowIfDisposed();
            nint stream = AddStream(encoder.NativePointer);
            AbiAccess.AVStream_avg_frame_rate(stream, encoder.FrameRate);
            AbiAccess.AVStream_r_frame_rate(stream, encoder.FrameRate);
            var result = new MuxerStream(AbiAccess.AVStream_index(stream), AVMediaType.VIDEO, encoder.TimeBase, encoder.TimeBase);
            _streams.Add(result);
            return result;
        }
    }

    /// <summary>Adds an audio track whose codec parameters come from an opened encoder.</summary>
    public MuxerStream AddAudioStream(AudioEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        lock (_gate)
        {
            ThrowIfDisposed();
            nint stream = AddStream(encoder.NativePointer);
            var result = new MuxerStream(AbiAccess.AVStream_index(stream), AVMediaType.AUDIO, encoder.TimeBase, encoder.TimeBase);
            _streams.Add(result);
            return result;
        }
    }

    private nint AddStream(nint encoderContext)
    {
        nint stream = NativeApi.avformat_new_stream(_handle.DangerousGetHandle(), 0);
        if (stream == 0)
        {
            throw new OutOfMemoryException("avformat_new_stream returned NULL.");
        }

        nint parameters = AbiAccess.AVStream_codecpar(stream);
        int result = NativeApi.avcodec_parameters_from_context(parameters, encoderContext);
        if (result < 0)
        {
            throw new FFmpegException(result, "avcodec_parameters_from_context");
        }

        return stream;
    }

    /// <summary>Writes the container header; call once after all streams are added.</summary>
    public void WriteHeader(IReadOnlyDictionary<string, string>? metadata = null)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_headerWritten)
            {
                throw new InvalidOperationException("WriteHeader was already called.");
            }

            nint dict = 0;
            try
            {
                if (_formatOptions is not null)
                {
                    foreach ((string key, string value) in _formatOptions)
                    {
                        SetDictionaryEntry(ref dict, key, value);
                    }
                }

                if (metadata is not null)
                {
                    foreach ((string key, string value) in metadata)
                    {
                        SetDictionaryEntry(ref dict, key, value);
                    }
                }

                int result = NativeApi.avformat_write_header(_handle.DangerousGetHandle(), dict == 0 ? null : &dict);
                if (result < 0)
                {
                    throw new FFmpegException(result, "avformat_write_header");
                }

                _headerWritten = true;

                // The muxer may impose its own time base on each stream.
                nint context = _handle.DangerousGetHandle();
                uint streamCount = AbiAccess.AVFormatContext_nb_streams(context);
                nint streamsPointer = AbiAccess.AVFormatContext_streams(context);
                foreach (MuxerStream stream in _streams)
                {
                    if (stream.Index < streamCount)
                    {
                        nint native = ((nint*)streamsPointer)[stream.Index];
                        AVRational timeBase = AbiAccess.AVStream_time_base(native);
                        if (timeBase.den != 0)
                        {
                            stream.TimeBase = timeBase;
                        }
                    }
                }
            }
            finally
            {
                if (dict != 0)
                {
                    nint tmp = dict;
                    NativeApi.av_dict_free(&tmp);
                }
            }
        }
    }

    /// <summary>
    /// Builds an SDP description for the streams of this output (RTP/RTSP use).
    /// </summary>
    /// <returns>The SDP text, or null when the muxer cannot describe itself.</returns>
    /// <remarks>
    /// Requires <see cref="WriteHeader"/> first: the RTP muxer assigns payload types (and reads the codec
    /// extradata) while writing the header. H.264/H.265 SDP needs the encoder to have produced global headers
    /// (<see cref="VideoEncoderOptions.GlobalHeader"/> = true) so that <c>sprop-parameter-sets</c> can be filled.
    /// </remarks>
    public unsafe string? GetSdp(int bufferSize = 8192)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_headerWritten)
            {
                throw new InvalidOperationException("WriteHeader must be called before GetSdp.");
            }

            if (bufferSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bufferSize));
            }

            var buffer = new byte[bufferSize];
            nint context = _handle.DangerousGetHandle();
            nint* contexts = stackalloc nint[1];
            contexts[0] = context;

            fixed (byte* p = buffer)
            {
                int result = NativeApi.av_sdp_create(contexts, 1, p, bufferSize);
                if (result < 0)
                {
                    throw new FFmpegException(result, "av_sdp_create");
                }
            }

            string sdp = Utf8.From(buffer);
            return sdp.Length == 0 ? null : sdp;
        }
    }

    private static unsafe void SetDictionaryEntry(ref nint dictionary, string key, string value)
    {
        byte[] keyBytes = Utf8.Z(key);
        byte[] valueBytes = Utf8.Z(value);
        fixed (byte* k = keyBytes)
        fixed (byte* v = valueBytes)
        {
            nint local = dictionary;
            int result = NativeApi.av_dict_set(&local, k, v, 0);
            dictionary = local;
            if (result < 0)
            {
                throw new FFmpegException(result, "av_dict_set", key);
            }
        }
    }

    /// <summary>Writes one packet to the container.</summary>
    /// <remarks>
    /// The packet is cloned before being handed to FFmpeg (which takes ownership of the reference), so the caller
    /// can keep reusing its <see cref="Packet"/> instance.
    /// </remarks>
    public void WritePacket(MuxerStream stream, Packet packet)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(packet);

        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_headerWritten)
            {
                throw new InvalidOperationException("WriteHeader must be called before WritePacket.");
            }

            Packet? pending = null;
            try
            {
                bool needsRescale = stream.TimeBase != stream.EncoderTimeBase
                    && stream.TimeBase.den != 0 && stream.EncoderTimeBase.den != 0;

                pending = needsRescale ? packet.Clone() : null;
                Packet target = pending ?? packet;
                if (needsRescale)
                {
                    target.RescaleTimestamps(stream.EncoderTimeBase, stream.TimeBase);
                }
                else if (ReferenceEquals(target, packet))
                {
                    // FFmpeg takes ownership of the packet reference, so hand it a clone in all cases.
                    pending = packet.Clone();
                    target = pending;
                }

                target.StreamIndex = stream.Index;

                int result = NativeApi.av_interleaved_write_frame(_handle.DangerousGetHandle(), target.NativePointer);
                if (result < 0)
                {
                    throw new FFmpegException(result, "av_interleaved_write_frame", $"stream {stream.Index}");
                }
            }
            finally
            {
                pending?.Dispose();
            }
        }
    }

    /// <summary>Writes the container trailer and closes the file.</summary>
    public void WriteTrailer()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_headerWritten || _trailerWritten)
            {
                return;
            }

            int result = NativeApi.av_write_trailer(_handle.DangerousGetHandle());
            _trailerWritten = true;

            CloseIo();

            if (result < 0)
            {
                throw new FFmpegException(result, "av_write_trailer");
            }
        }
    }

    private void CloseIo()
    {
        if (_ioContext != 0)
        {
            nint io = _ioContext;
            _ioContext = 0;
            AbiAccess.AVFormatContext_pb(_handle.DangerousGetHandle(), 0);

            if (_streamIo is not null)
            {
                // Custom I/O: flush what is left in the AVIO buffer, then free the context (and its buffer).
                StreamIoContext streamIo = _streamIo;
                _streamIo = null;
                streamIo.Flush();
                streamIo.Dispose();
            }
            else
            {
                _ = NativeApi.avio_closep(&io);
            }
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
            if (_headerWritten && !_trailerWritten)
            {
                // Best effort: without a trailer most containers are unplayable.
                _ = NativeApi.av_write_trailer(_handle.DangerousGetHandle());
            }

            CloseIo();
            _handle.Dispose();
        }
    }
}
