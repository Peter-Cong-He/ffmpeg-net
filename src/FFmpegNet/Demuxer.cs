using System.Runtime.InteropServices;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>Options for opening an input.</summary>
public sealed class DemuxOptions
{
    /// <summary>Force an input format by name (e.g. <c>h264</c>, <c>mpegts</c>) instead of probing.</summary>
    public string? FormatName { get; set; }

    /// <summary>Extra AVOptions for the demuxer and/or the protocol (e.g. <c>rtsp_transport=udp</c>).</summary>
    public Dictionary<string, string>? Options { get; set; }

    /// <summary>Abort opening when it takes longer than this.</summary>
    public TimeSpan? OpenTimeout { get; set; }

    /// <summary>Abort a single <see cref="Demuxer.TryReadPacket"/> when it blocks longer than this.</summary>
    public TimeSpan? ReadTimeout { get; set; }

    /// <summary>Cancels blocking I/O (open, probe, read) as soon as it is signalled.</summary>
    public CancellationToken CancellationToken { get; set; }
}

/// <summary>
/// Wraps the interrupt callback FFmpeg checks before/while blocking on I/O.
/// </summary>
/// <remarks>
/// This is the only way to cancel <c>avformat_open_input</c> or <c>av_read_frame</c> when the input is a network
/// stream or a dying disk: without it a .NET task cannot be cancelled and the thread leaks. The callback is a
/// plain C function pointer, so the delegate must be rooted for the whole lifetime of the context and the
/// opaque pointer must stay valid 鈥?hence the <see cref="GCHandle"/>.
/// </remarks>
internal sealed class InterruptContext
{
    // Rooted for the process lifetime: FFmpeg stores the raw function pointer.
    private static readonly NativeApi.d_av_interrupt_callback CallbackDelegate = OnInterrupt;
    private static readonly nint CallbackPointer = Marshal.GetFunctionPointerForDelegate(CallbackDelegate);

    private readonly GCHandle _self;
    private long _deadlineTicks;
    private CancellationToken _token;

    public InterruptContext(CancellationToken token = default)
    {
        _token = token;
        _self = GCHandle.Alloc(this);
    }

    public CancellationToken Token
    {
        get => _token;
        set => _token = value;
    }

    /// <summary>Sets a deadline relative to now; pass null to clear.</summary>
    public void SetTimeout(TimeSpan? timeout)
        => _deadlineTicks = timeout is null ? 0 : Environment.TickCount64 + (long)timeout.Value.TotalMilliseconds;

    public void ClearTimeout() => _deadlineTicks = 0;

    /// <summary>Writes the callback struct into <c>AVFormatContext.interrupt_callback</c>.</summary>
    public unsafe void Attach(nint formatContext)
    {
        nint callbacks = formatContext + Abi.AVFormatContext__interrupt_callback;
        *(nint*)callbacks = CallbackPointer;
        *(nint*)(callbacks + 8) = GCHandle.ToIntPtr(_self);
    }

    public void Dispose()
    {
        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    private static int OnInterrupt(nint opaque)
    {
        try
        {
            if (opaque == 0 || GCHandle.FromIntPtr(opaque).Target is not InterruptContext context)
            {
                return 0;
            }

            if (context._token.IsCancellationRequested)
            {
                return 1;
            }

            long deadline = context._deadlineTicks;
            if (deadline != 0 && Environment.TickCount64 > deadline)
            {
                return 1;
            }
        }
        catch
        {
            // A callback must never throw into native code.
        }

        return 0;
    }
}

/// <summary>
/// Reads packets from a container.
/// </summary>
/// <remarks>
/// <para>
/// <b>One demuxer = one reader.</b> The public methods serialize on an internal lock, so sharing an instance
/// between threads is safe but not parallel: reads are sequential, and concurrent callers interleave packets
/// without any ordering guarantee. For real parallelism open one <see cref="Demuxer"/> per worker (a local file
/// seeks cheaply, so per-worker ranges are usually faster than a shared reader).
/// </para>
/// <para>
/// <b>Packets are reused.</b> <see cref="TryReadPacket"/> overwrites the packet you pass in; call
/// <see cref="Packet.Clone"/> or copy the payload if you need to keep it after the next read.
/// </para>
/// </remarks>
public sealed unsafe class Demuxer : IDisposable
{
    private readonly object _gate = new();
    private readonly InterruptContext _interrupt;
    private readonly StreamIoContext? _streamIo;
    private InputFormatContextHandle _handle;
    private bool _disposed;

    private Demuxer(InputFormatContextHandle handle, MediaInfo info, InterruptContext interrupt,
        StreamIoContext? streamIo, TimeSpan? readTimeout)
    {
        _handle = handle;
        Info = info;
        _interrupt = interrupt;
        _streamIo = streamIo;
        _readTimeout = readTimeout;
    }

    /// <summary>What the container says about itself.</summary>
    public MediaInfo Info { get; }

    /// <summary>The raw <c>AVFormatContext*</c> (advanced use; do not free it).</summary>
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

    /// <summary>Opens an input and probes its streams.</summary>
    /// <param name="path">File path or URL.</param>
    /// <param name="options">Optional demuxer options.</param>
    /// <exception cref="FFmpegException">The container could not be opened or probed.</exception>
    public static unsafe Demuxer Open(string path, DemuxOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return OpenCore(path, null, options);
    }

    /// <summary>Opens a container that arrives as a managed <see cref="Stream"/> (upload, memory buffer, ...).</summary>
    /// <param name="stream">
    /// Seekable, readable stream positioned at the first byte of the container. MP4/MOV need seeking because
    /// their <c>moov</c> index is usually at the end; copy a non-seekable stream into a
    /// <see cref="MemoryStream"/> first.
    /// </param>
    /// <param name="options">Optional demuxer options.</param>
    /// <remarks>
    /// FFmpeg reads straight out of the stream through a custom <c>AVIOContext</c>; no temporary file is created.
    /// The stream is not disposed by the demuxer.
    /// </remarks>
    public static Demuxer Open(Stream stream, DemuxOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new ArgumentException("The input stream must be readable.", nameof(stream));
        }

        if (!stream.CanSeek)
        {
            throw new ArgumentException(
                "Container probing requires a seekable stream (MP4/MOV keep their index at the end). " +
                "Copy the stream into a MemoryStream first.",
                nameof(stream));
        }

        return OpenCore(null, stream, options);
    }

    private static unsafe Demuxer OpenCore(string? path, Stream? stream, DemuxOptions? options)
    {
        FFmpegRuntime.EnsureInitialized();

        options ??= new DemuxOptions();
        var interrupt = new InterruptContext(options.CancellationToken);
        interrupt.SetTimeout(options.OpenTimeout);

        nint context = NativeApi.avformat_alloc_context();
        if (context == 0)
        {
            interrupt.Dispose();
            throw new OutOfMemoryException("avformat_alloc_context returned NULL.");
        }

        interrupt.Attach(context);

        StreamIoContext? streamIo = null;
        nint dict = 0;
        byte[] urlBytes = Utf8.Z(path ?? "");
        byte[] formatBytes = options.FormatName is null ? [] : Utf8.Z(options.FormatName);

        try
        {
            if (stream is not null)
            {
                streamIo = StreamIoContext.CreateRead(stream);
                AbiAccess.AVFormatContext_pb(context, streamIo.NativePointer);

                // libavformat must not close the AVIOContext it did not open.
                AbiAccess.AVFormatContext_flags(context,
                    AbiAccess.AVFormatContext_flags(context) | InteropFlags.FormatCustomIO);
            }

            if (options.Options is { Count: > 0 })
            {
                foreach ((string key, string value) in options.Options)
                {
                    byte[] k = Utf8.Z(key);
                    byte[] v = Utf8.Z(value);
                    fixed (byte* kp = k)
                    fixed (byte* vp = v)
                    {
                        int set = NativeApi.av_dict_set(&dict, kp, vp, 0);
                        if (set < 0)
                        {
                            throw new FFmpegException(set, "av_dict_set", key);
                        }
                    }
                }
            }

            nint inputFormat = 0;
            if (formatBytes.Length > 0)
            {
                fixed (byte* fp = formatBytes)
                {
                    inputFormat = NativeApi.av_find_input_format(fp);
                    if (inputFormat == 0)
                    {
                        throw new FFmpegException(
                            FFmpegError.DecoderNotFound, "av_find_input_format", options.FormatName);
                    }
                }
            }

            int result;
            fixed (byte* up = urlBytes)
            {
                nint localContext = context;
                result = NativeApi.avformat_open_input(&localContext, up, inputFormat, &dict);
                context = localContext;
            }

            if (result < 0)
            {
                if (result == FFmpegError.ExitRequested)
                {
                    throw new OperationCanceledException("Opening the input was cancelled.", options.CancellationToken);
                }

                throw new FFmpegException(result, "avformat_open_input", path ?? "<stream>");
            }

            int probe = NativeApi.avformat_find_stream_info(context, null);
            if (probe < 0)
            {
                nint tmp = context;
                NativeApi.avformat_close_input(&tmp);
                context = 0;
                throw new FFmpegException(probe, "avformat_find_stream_info", path ?? "<stream>");
            }

            interrupt.ClearTimeout();
            MediaInfo info = ReadInfo(context, path ?? "<stream>");
            var handle = new InputFormatContextHandle(context);
            context = 0; // ownership moved to the handle
            return new Demuxer(handle, info, interrupt, streamIo, options.ReadTimeout);
        }
        catch
        {
            if (context != 0)
            {
                // Only reached when the failure happened before avformat_open_input took over the context.
                NativeApi.avformat_free_context(context);
            }

            interrupt.Dispose();
            streamIo?.Dispose();
            throw;
        }
        finally
        {
            if (dict != 0)
            {
                NativeApi.av_dict_free(&dict);
            }
        }
    }

    /// <summary>Reads the next packet. Returns false at end of file.</summary>
    /// <exception cref="FFmpegException">A read error occurred.</exception>
    /// <exception cref="OperationCanceledException">The cancellation token or timeout fired.</exception>
    public bool TryReadPacket(Packet packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        lock (_gate)
        {
            ThrowIfDisposed();
            _interrupt.SetTimeout(_readTimeout);
            int result = NativeApi.av_read_frame(_handle.DangerousGetHandle(), packet.NativePointer);
            if (result >= 0)
            {
                _interrupt.ClearTimeout();
                return true;
            }

            _interrupt.ClearTimeout();
            if (result == FFmpegError.EndOfFile)
            {
                return false;
            }

            if (result == FFmpegError.ExitRequested)
            {
                throw new OperationCanceledException("Reading was cancelled.");
            }

            throw new FFmpegException(result, "av_read_frame");
        }
    }

    private TimeSpan? _readTimeout;

    /// <summary>Timeout applied to each <see cref="TryReadPacket"/> call (null = wait forever).</summary>
    public TimeSpan? ReadTimeout
    {
        get => _readTimeout;
        set => _readTimeout = value;
    }

    /// <summary>Seeks to <paramref name="position"/> (keyframe at or before it).</summary>
    /// <param name="position">Target position.</param>
    /// <param name="streamIndex">Stream whose time base to use; -1 means the container's global time base.</param>
    /// <remarks>
    /// Seeking only moves the demuxer. Decoders keep buffered frames, so call <see cref="Decoder.Flush"/> on every
    /// decoder fed from this demuxer after seeking, then discard frames until the timestamps reach the target.
    /// </remarks>
    public void Seek(TimeSpan position, int streamIndex = -1)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            AVRational targetBase = streamIndex < 0
                ? new AVRational(1, 1_000_000)
                : Info.Streams.First(s => s.Index == streamIndex).TimeBase;

            if (targetBase.den == 0)
            {
                targetBase = new AVRational(1, 1_000_000);
            }

            long timestamp = (long)(position.TotalSeconds * 1_000_000);
            timestamp = (long)((double)timestamp * targetBase.num / targetBase.den);

            int result = NativeApi.av_seek_frame(
                _handle.DangerousGetHandle(),
                streamIndex,
                timestamp,
                InteropFlags.SeekBackward);

            if (result < 0)
            {
                throw new FFmpegException(result, "av_seek_frame", position.ToString());
            }

            NativeApi.avformat_flush(_handle.DangerousGetHandle());
        }
    }

    private static unsafe MediaInfo ReadInfo(nint context, string path)
    {
        nint inputFormat = AbiAccess.AVFormatContext_iformat(context);
        string formatName = inputFormat == 0 ? "unknown" : Utf8.From(AbiAccess.AVInputFormat_name(inputFormat)) ?? "unknown";
        string formatLong = inputFormat == 0 ? "unknown" : Utf8.From(AbiAccess.AVInputFormat_long_name(inputFormat)) ?? formatName;

        long duration = AbiAccess.AVFormatContext_duration(context);
        long bitRate = AbiAccess.AVFormatContext_bit_rate(context);
        nint metadataDict = AbiAccess.AVFormatContext_metadata(context);

        uint streamCount = AbiAccess.AVFormatContext_nb_streams(context);
        nint streamsPointer = AbiAccess.AVFormatContext_streams(context);

        var streams = new List<MediaStreamInfo>((int)streamCount);
        for (int i = 0; i < streamCount; i++)
        {
            nint stream = ((nint*)streamsPointer)[i];
            if (stream == 0)
            {
                continue;
            }

            nint parameters = AbiAccess.AVStream_codecpar(stream);
            int codecId = AbiAccess.AVCodecParameters_codec_id(parameters);
            var type = (AVMediaType)AbiAccess.AVCodecParameters_codec_type(parameters);
            AVRational timeBase = AbiAccess.AVStream_time_base(stream);

            long streamDuration = AbiAccess.AVStream_duration(stream);
            TimeSpan? durationSpan = streamDuration > 0 && timeBase.den != 0
                ? TimeSpan.FromSeconds(streamDuration * timeBase.ToDouble())
                : null;

            AVRational frameRate = AbiAccess.AVStream_avg_frame_rate(stream);
            if (frameRate.num <= 0 || frameRate.den <= 0)
            {
                frameRate = AbiAccess.AVStream_r_frame_rate(stream);
            }

            streams.Add(new MediaStreamInfo
            {
                Index = AbiAccess.AVStream_index(stream),
                Type = type,
                CodecId = (AVCodecID)codecId,
                CodecName = Utf8.From(NativeApi.avcodec_get_name(codecId)) ?? "unknown",
                TimeBase = timeBase,
                Width = AbiAccess.AVCodecParameters_width(parameters),
                Height = AbiAccess.AVCodecParameters_height(parameters),
                PixelFormat = (AVPixelFormat)AbiAccess.AVCodecParameters_format(parameters),
                SampleRate = AbiAccess.AVCodecParameters_sample_rate(parameters),
                ChannelLayout = AbiAccess.AVCodecParameters_ch_layout(parameters),
                SampleFormat = (AVSampleFormat)AbiAccess.AVCodecParameters_format(parameters),
                FrameRate = frameRate,
                SampleAspectRatio = AbiAccess.AVCodecParameters_sample_aspect_ratio(parameters),
                Profile = AbiAccess.AVCodecParameters_profile(parameters),
                Level = AbiAccess.AVCodecParameters_level(parameters),
                BitRate = AbiAccess.AVCodecParameters_bit_rate(parameters),
                Extradata = ReadExtradata(parameters),
                Duration = durationSpan,
                FrameCount = AbiAccess.AVStream_nb_frames(stream),
                Metadata = ReadDictionary(AbiAccess.AVStream_metadata(stream)),
            });
        }

        int bestVideo = NativeApi.av_find_best_stream(context, (int)AVMediaType.VIDEO, -1, -1, null, 0);
        int bestAudio = NativeApi.av_find_best_stream(context, (int)AVMediaType.AUDIO, -1, -1, null, 0);

        return new MediaInfo
        {
            Path = path,
            FormatName = formatName,
            FormatLongName = formatLong,
            Duration = duration > 0 ? TimeSpan.FromSeconds((double)duration / 1_000_000) : TimeSpan.Zero,
            BitRate = bitRate,
            Metadata = ReadDictionary(metadataDict),
            Streams = streams,
            Video = bestVideo >= 0 ? streams.FirstOrDefault(s => s.Index == bestVideo) : streams.FirstOrDefault(s => s.Type == AVMediaType.VIDEO),
            Audio = bestAudio >= 0 ? streams.FirstOrDefault(s => s.Index == bestAudio) : streams.FirstOrDefault(s => s.Type == AVMediaType.AUDIO),
        };
    }

    /// <summary>Copies the codec extradata out of a native <c>AVCodecParameters</c>.</summary>
    private static unsafe byte[]? ReadExtradata(nint parameters)
    {
        int size = AbiAccess.AVCodecParameters_extradata_size(parameters);
        nint pointer = AbiAccess.AVCodecParameters_extradata(parameters);
        if (size <= 0 || pointer == 0)
        {
            return null;
        }

        var copy = new byte[size];
        new ReadOnlySpan<byte>((void*)pointer, size).CopyTo(copy);
        return copy;
    }

    /// <summary>Reads an <c>AVDictionary</c> into a managed dictionary.</summary>
    internal static unsafe Dictionary<string, string> ReadDictionary(nint dictionary)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (dictionary == 0)
        {
            return result;
        }

        byte[] emptyKey = [0];
        fixed (byte* key = emptyKey)
        {
            nint previous = 0;
            while (true)
            {
                nint entry = NativeApi.av_dict_get(dictionary, key, previous, 2 /* AV_DICT_IGNORE_SUFFIX */);
                if (entry == 0)
                {
                    break;
                }

                string name = Utf8.From(AbiAccess.AVDictionaryEntry_key(entry)) ?? "";
                string value = Utf8.From(AbiAccess.AVDictionaryEntry_value(entry)) ?? "";
                if (name.Length > 0)
                {
                    result[name] = value;
                }

                previous = entry;
            }
        }

        return result;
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
            // Closing the input context does not free a custom AVIOContext (AVFMT_FLAG_CUSTOM_IO); do it here.
            _streamIo?.Dispose();
            _interrupt.Dispose();
        }
    }
}
