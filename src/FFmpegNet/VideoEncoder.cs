using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>Options for <see cref="VideoEncoder"/>.</summary>
public sealed class VideoEncoderOptions
{
    /// <summary>Encoder name: <c>libx264</c>, <c>libx265</c>, <c>h264_nvenc</c>, <c>mpeg4</c>, <c>mjpeg</c>, ...</summary>
    public string CodecName { get; set; } = "libx264";

    /// <summary>Frame width in pixels. Must be even for 4:2:0 codecs.</summary>
    public int Width { get; set; }

    /// <summary>Frame height in pixels. Must be even for 4:2:0 codecs.</summary>
    public int Height { get; set; }

    /// <summary>Pixel format handed to the encoder; callers must convert frames to this format first.</summary>
    public AVPixelFormat PixelFormat { get; set; } = AVPixelFormat.YUV420P;

    /// <summary>Nominal frame rate (used for rate control and the container track header).</summary>
    public AVRational FrameRate { get; set; } = new(25, 1);

    /// <summary>Time base for input frame timestamps; defaults to 1/FrameRate when left at 0/0.</summary>
    public AVRational TimeBase { get; set; }

    /// <summary>Target bit rate in bit/s. Ignored when <see cref="Crf"/> is set.</summary>
    public long BitRate { get; set; }

    /// <summary>Constant quality mode (x264/x265 <c>crf</c>). 18 is visually lossless, 23 is the default, 28 is small.</summary>
    public int? Crf { get; set; }

    /// <summary>Encoder preset such as <c>ultrafast</c>, <c>veryfast</c>, <c>medium</c>, <c>slow</c>.</summary>
    public string? Preset { get; set; }

    /// <summary>Encoder profile (e.g. <c>high</c>, <c>main</c>, <c>baseline</c>).</summary>
    public string? Profile { get; set; }

    /// <summary>Tune setting (e.g. <c>zerolatency</c>, <c>film</c>, <c>animation</c>).</summary>
    public string? Tune { get; set; }

    /// <summary>GOP size in frames (0 = encoder default, usually 250).</summary>
    public int GopSize { get; set; }

    /// <summary>Minimum distance between key frames (ffmpeg <c>-keyint_min</c>); 0 = encoder default.</summary>
    public int KeyframeMin { get; set; }

    /// <summary>
    /// Codec level id (ffmpeg <c>-level:v</c>), e.g. 30 for H.264 level 3.0. 0 lets the encoder choose.
    /// </summary>
    public int Level { get; set; }

    /// <summary>
    /// Maximum bit rate in bit/s for VBV/HRD buffering (ffmpeg <c>-maxrate</c>). 0 = unset.
    /// </summary>
    /// <remarks>
    /// <c>-maxrate</c> alone only caps the instantaneous rate: the encoder still targets <see cref="BitRate"/>
    /// (or its own default of 200 kbit/s) on average, exactly like the ffmpeg command line.
    /// </remarks>
    public long MaxRate { get; set; }

    /// <summary>Rate control buffer size in bits (ffmpeg <c>-bufsize</c>). 0 = unset.</summary>
    public long BufferSize { get; set; }

    /// <summary>
    /// Sample aspect ratio written into the bitstream (ffmpeg <c>-aspect</c> sets the display ratio; convert it
    /// with <see cref="TranscodeOptions.AspectRatio"/>). 0/0 = unset.
    /// </summary>
    public AVRational SampleAspectRatio { get; set; }

    /// <summary>Maximum number of B frames (-1 = encoder default, 0 = disable).</summary>
    public int MaxBFrames { get; set; } = -1;

    /// <summary>Internal codec threads (0 = automatic).</summary>
    public int ThreadCount { get; set; }

    /// <summary>Write codec headers into the container instead of the bitstream (required by MP4/MOV).</summary>
    public bool GlobalHeader { get; set; } = true;

    /// <summary>Extra AVOptions passed verbatim to the encoder.</summary>
    public Dictionary<string, string>? ExtraOptions { get; set; }
}

/// <summary>
/// Encodes video frames into packets.
/// </summary>
/// <remarks>
/// <para>
/// Frames must already match <see cref="PixelFormat"/>, <see cref="Width"/> and <see cref="Height"/>; use
/// <see cref="VideoScaler"/> to convert/scale. Timestamps are expressed in <see cref="TimeBase"/>.
/// </para>
/// <para>
/// <b>Threading.</b> Same rule as decoding: one encoder per thread, calls serialized by an internal lock.
/// Encoders keep state (rate control, reference frames), so interleaving two files through one instance
/// produces corrupt output rather than an error.
/// </para>
/// </remarks>
public sealed unsafe class VideoEncoder : IDisposable
{
    private readonly object _gate = new();
    private CodecContextHandle _handle;
    private bool _disposed;
    private bool _flushSent;

    private VideoEncoder(CodecContextHandle handle, string codecName)
    {
        _handle = handle;
        CodecName = codecName;
    }

    /// <summary>Encoder implementation name.</summary>
    public string CodecName { get; }

    /// <summary>Actual width after opening (encoders may align it).</summary>
    public int Width { get; private set; }

    /// <summary>Actual height after opening.</summary>
    public int Height { get; private set; }

    /// <summary>Actual pixel format after opening.</summary>
    public AVPixelFormat PixelFormat { get; private set; }

    /// <summary>Time base for input frames and output packets.</summary>
    public AVRational TimeBase { get; private set; }

    /// <summary>Nominal frame rate written to the container track header.</summary>
    public AVRational FrameRate { get; private set; }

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

    /// <summary>Opens a video encoder.</summary>
    public static VideoEncoder Create(VideoEncoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        FFmpegRuntime.EnsureInitialized();

        if (options.Width <= 0 || options.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Width and Height must be positive.");
        }

        nint codec = CodecRegistry.FindEncoder(options.CodecName);
        if (codec == 0)
        {
            throw new FFmpegException(FFmpegError.EncoderNotFound, "avcodec_find_encoder_by_name", options.CodecName);
        }

        nint context = NativeApi.avcodec_alloc_context3(codec);
        if (context == 0)
        {
            throw new OutOfMemoryException("avcodec_alloc_context3 returned NULL.");
        }

        AVRational timeBase = options.TimeBase.den == 0
            ? (options.FrameRate.den == 0 ? new AVRational(1, 25) : new AVRational(options.FrameRate.den, options.FrameRate.num))
            : options.TimeBase;

        try
        {
            AbiAccess.AVCodecContext_width(context, options.Width);
            AbiAccess.AVCodecContext_height(context, options.Height);
            AbiAccess.AVCodecContext_pix_fmt(context, (int)options.PixelFormat);
            AbiAccess.AVCodecContext_time_base(context, timeBase);
            AbiAccess.AVCodecContext_framerate(context, options.FrameRate);

            if (options.BitRate > 0 && options.Crf is null)
            {
                AbiAccess.AVCodecContext_bit_rate(context, options.BitRate);
            }

            if (options.GopSize > 0)
            {
                AbiAccess.AVCodecContext_gop_size(context, options.GopSize);
            }

            if (options.Level > 0)
            {
                AbiAccess.AVCodecContext_level(context, options.Level);
            }

            if (options.MaxRate > 0)
            {
                AbiAccess.AVCodecContext_rc_max_rate(context, options.MaxRate);
            }

            if (options.BufferSize > 0)
            {
                if (options.BufferSize > int.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(options), "BufferSize does not fit in an int.");
                }

                AbiAccess.AVCodecContext_rc_buffer_size(context, (int)options.BufferSize);
            }

            if (options.KeyframeMin > 0)
            {
                SetIntOption(context, "keyint_min", options.KeyframeMin);
            }

            if (options.SampleAspectRatio.den > 0 && options.SampleAspectRatio.num > 0)
            {
                SetRationalOption(context, "aspect", options.SampleAspectRatio);
            }

            if (options.MaxBFrames >= 0)
            {
                AbiAccess.AVCodecContext_max_b_frames(context, options.MaxBFrames);
            }

            int flags = AbiAccess.AVCodecContext_flags(context);
            if (options.GlobalHeader)
            {
                flags |= InteropFlags.CodecGlobalHeader;
            }

            AbiAccess.AVCodecContext_flags(context, flags);

            if (options.ThreadCount != 0)
            {
                SetIntOption(context, "threads", options.ThreadCount);
            }

            if (options.Crf is int crf)
            {
                SetIntOption(context, "crf", crf);
            }

            if (options.Preset is { Length: > 0 } preset)
            {
                SetStringOption(context, "preset", preset);
            }

            if (options.Profile is { Length: > 0 } profile)
            {
                ApplyProfile(context, options.CodecName, profile);
            }

            if (options.Tune is { Length: > 0 } tune)
            {
                SetStringOption(context, "tune", tune);
            }

            if (options.ExtraOptions is { Count: > 0 })
            {
                foreach ((string key, string value) in options.ExtraOptions)
                {
                    SetStringOption(context, key, value);
                }
            }

            int result = NativeApi.avcodec_open2(context, codec, null);
            if (result < 0)
            {
                throw new FFmpegException(result, "avcodec_open2", options.CodecName);
            }

            string actualName = Utf8.From(AbiAccess.AVCodec_name(codec)) ?? options.CodecName;
            var encoder = new VideoEncoder(new CodecContextHandle(context), actualName)
            {
                Width = AbiAccess.AVCodecContext_width(context),
                Height = AbiAccess.AVCodecContext_height(context),
                PixelFormat = (AVPixelFormat)AbiAccess.AVCodecContext_pix_fmt(context),
                TimeBase = timeBase,
                FrameRate = options.FrameRate,
            };

            return encoder;
        }
        catch
        {
            nint tmp = context;
            NativeApi.avcodec_free_context(&tmp);
            throw;
        }
    }

    internal static unsafe void SetIntOption(nint context, string name, long value)
    {
        byte[] key = Utf8.Z(name);
        fixed (byte* k = key)
        {
            // AV_OPT_SEARCH_CHILDREN (1 << 0): encoder specific options such as crf/preset live in the
            // codec's private AVClass, not in the AVCodecContext class itself.
            int result = NativeApi.av_opt_set_int(context, k, value, 1);
            if (result < 0)
            {
                throw new FFmpegException(result, "av_opt_set_int", name);
            }
        }
    }

    internal static unsafe void SetStringOption(nint context, string name, string value)
    {
        byte[] key = Utf8.Z(name);
        byte[] val = Utf8.Z(value);
        fixed (byte* k = key)
        fixed (byte* v = val)
        {
            int result = NativeApi.av_opt_set(context, k, v, 1);
            if (result < 0)
            {
                throw new FFmpegException(result, "av_opt_set", name + "=" + value);
            }
        }
    }

    internal static unsafe void SetRationalOption(nint context, string name, AVRational value)
    {
        byte[] key = Utf8.Z(name);
        fixed (byte* k = key)
        {
            int result = NativeApi.av_opt_set_q(context, k, value, 1);
            if (result < 0)
            {
                throw new FFmpegException(result, "av_opt_set_q", name + "=" + value);
            }
        }
    }

    /// <summary>
    /// Writes <see cref="VideoEncoderOptions.Profile"/> into <c>AVCodecContext.profile</c>.
    /// </summary>
    /// <remarks>
    /// The generic <c>av_opt_set(ctx, "profile", "baseline")</c> route does not work: libavcodec's
    /// <c>profile</c> option is an <c>int</c> whose <c>avctx.profile</c> unit only registers a couple of
    /// constants, so the name fails to parse. Profiles are codec specific ids, so map the common H.264/H.265
    /// names here and pass numeric ids straight through. For other codecs the value is forwarded as a string to
    /// let the codec's private options handle it.
    /// </remarks>
    private static void ApplyProfile(nint context, string codecName, string profile)
    {
        string value = profile.Trim();
        if (int.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int numeric))
        {
            AbiAccess.AVCodecContext_profile(context, numeric);
            return;
        }

        string key = value.ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
        bool isH265 = codecName.Contains("265", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("hevc", StringComparison.OrdinalIgnoreCase);
        bool isH264 = codecName.Contains("264", StringComparison.OrdinalIgnoreCase);

        if (isH265)
        {
            AbiAccess.AVCodecContext_profile(context, key switch
            {
                "main" => 1,
                "main10" => 2,
                "mainstill" or "main-still" or "mainstillpicture" or "main-still-picture" => 3,
                "rext" or "range-extensions" => 4,
                _ => throw UnknownProfile(value, codecName),
            });
            return;
        }

        if (isH264)
        {
            AbiAccess.AVCodecContext_profile(context, key switch
            {
                "baseline" or "constrained-baseline" => 66,
                "main" => 77,
                "extended" => 88,
                "high" => 100,
                "high10" => 110,
                "high422" => 122,
                "high444" or "high444p" or "high444-predictive" => 244,
                _ => throw UnknownProfile(value, codecName),
            });
            return;
        }

        SetStringOption(context, "profile", value);
    }

    private static ArgumentException UnknownProfile(string profile, string codecName)
        => new($"Unknown profile '{profile}' for encoder '{codecName}'. Pass a numeric profile id or one of the " +
               "H.264/H.265 profile names (baseline, main, high, ...).", nameof(VideoEncoderOptions.Profile));

    /// <summary>Sends a frame. Returns false when the encoder wants packets drained first.</summary>
    public bool TrySendFrame(Frame? frame)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (frame is null)
            {
                if (_flushSent)
                {
                    return false;
                }

                _flushSent = true;
            }

            int result = NativeApi.avcodec_send_frame(_handle.DangerousGetHandle(), frame is null ? 0 : frame.NativePointer);
            if (result >= 0)
            {
                return true;
            }

            if (result == FFmpegError.TryAgain || result == FFmpegError.EndOfFile)
            {
                return false;
            }

            throw new FFmpegException(result, "avcodec_send_frame");
        }
    }

    /// <summary>Pulls one encoded packet. Returns false when none is ready.</summary>
    public bool TryReceivePacket(Packet packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        lock (_gate)
        {
            ThrowIfDisposed();
            packet.Reset();
            int result = NativeApi.avcodec_receive_packet(_handle.DangerousGetHandle(), packet.NativePointer);
            if (result >= 0)
            {
                return true;
            }

            if (result == FFmpegError.TryAgain || result == FFmpegError.EndOfFile)
            {
                return false;
            }

            throw new FFmpegException(result, "avcodec_receive_packet");
        }
    }

    /// <summary>Encodes one frame, invoking <paramref name="onPacket"/> for each packet produced.</summary>
    public void Encode(Frame frame, Action<Packet> onPacket)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(onPacket);

        using var packet = new Packet();
        while (!TrySendFrame(frame))
        {
            if (!TryReceivePacket(packet))
            {
                break;
            }

            onPacket(packet);
        }

        Drain(onPacket, packet);
    }

    /// <summary>Flushes delayed packets at end of stream.</summary>
    public void Flush(Action<Packet> onPacket)
    {
        ArgumentNullException.ThrowIfNull(onPacket);
        using var packet = new Packet();
        TrySendFrame(null);
        Drain(onPacket, packet);
    }

    private void Drain(Action<Packet> onPacket, Packet packet)
    {
        while (TryReceivePacket(packet))
        {
            onPacket(packet);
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
