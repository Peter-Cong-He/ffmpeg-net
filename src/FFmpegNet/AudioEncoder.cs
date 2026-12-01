using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>Options for <see cref="AudioEncoder"/>.</summary>
public sealed class AudioEncoderOptions
{
    /// <summary>Encoder name: <c>aac</c>, <c>libmp3lame</c>, <c>libopus</c>, <c>pcm_s16le</c>, ...</summary>
    public string CodecName { get; set; } = "aac";

    /// <summary>Output sample rate in Hz (44100, 48000, ...).</summary>
    public int SampleRate { get; set; } = 48_000;

    /// <summary>Output channel count; ignored when <see cref="ChannelLayout"/> is set.</summary>
    public int Channels { get; set; } = 2;

    /// <summary>Output channel layout; takes precedence over <see cref="Channels"/>.</summary>
    public AVChannelLayout? ChannelLayout { get; set; }

    /// <summary>Sample format the encoder expects (AAC/MP3/Opus use planar float, <c>FLTP</c>).</summary>
    public AVSampleFormat SampleFormat { get; set; } = AVSampleFormat.FLTP;

    /// <summary>Target bit rate in bit/s.</summary>
    public long BitRate { get; set; } = 128_000;

    /// <summary>Samples per encoded frame, when the encoder allows overriding it.</summary>
    public int FrameSize { get; set; }

    /// <summary>Write codec headers into the container (required by MP4/MOV).</summary>
    public bool GlobalHeader { get; set; } = true;

    /// <summary>Extra AVOptions passed verbatim to the encoder.</summary>
    public Dictionary<string, string>? ExtraOptions { get; set; }
}

/// <summary>
/// Encodes audio frames into packets, buffering input so every frame has exactly the encoder's frame size.
/// </summary>
/// <remarks>
/// <para>
/// Audio encoders work on fixed-size blocks (AAC: 1024 samples, MP3: 1152, Opus: 960 at 48 kHz). Decoded audio
/// arrives in whatever block size the decoder chose, so the encoder must re-block it 閳?that is what this class
/// does, and why <see cref="Encode"/> may emit zero, one or several packets for one input frame.
/// </para>
/// <para>
/// <b>Threading.</b> One encoder per thread; state (rate control, overlap buffers) is per instance.
/// </para>
/// </remarks>
public sealed unsafe class AudioEncoder : IDisposable
{
    private readonly object _gate = new();
    private CodecContextHandle _handle;
    private bool _disposed;
    private bool _flushSent;

    private Frame? _pending;
    private bool _pendingNeedsBuffer = true;
    private int _bufferedSamples;
    private long _nextPts;

    private AudioEncoder(CodecContextHandle handle, string codecName)
    {
        _handle = handle;
        CodecName = codecName;
    }

    /// <summary>Encoder implementation name.</summary>
    public string CodecName { get; }

    /// <summary>Sample rate after opening.</summary>
    public int SampleRate { get; private set; }

    /// <summary>Channel layout after opening.</summary>
    public AVChannelLayout ChannelLayout { get; private set; }

    /// <summary>Sample format after opening.</summary>
    public AVSampleFormat SampleFormat { get; private set; }

    /// <summary>Samples per encoded frame (1024 for AAC).</summary>
    public int FrameSize { get; private set; }

    /// <summary>Time base for input frames and output packets (1/sample rate).</summary>
    public AVRational TimeBase { get; private set; }

    /// <summary>Number of channels.</summary>
    public int ChannelCount => ChannelLayout.nb_channels;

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

    /// <summary>Opens an audio encoder.</summary>
    public static AudioEncoder Create(AudioEncoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        FFmpegRuntime.EnsureInitialized();

        if (options.SampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SampleRate must be positive.");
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

        var timeBase = new AVRational(1, options.SampleRate);
        AVChannelLayout layout = options.ChannelLayout ?? AVChannelLayout.Default(options.Channels);

        try
        {
            AbiAccess.AVCodecContext_sample_rate(context, options.SampleRate);
            AbiAccess.AVCodecContext_sample_fmt(context, (int)options.SampleFormat);
            AbiAccess.AVCodecContext_time_base(context, timeBase);
            AbiAccess.AVCodecContext_bit_rate(context, options.BitRate);
            ChannelLayouts.InitializeNative(context + Abi.AVCodecContext__ch_layout, layout);

            int flags = AbiAccess.AVCodecContext_flags(context);
            if (options.GlobalHeader)
            {
                flags |= InteropFlags.CodecGlobalHeader;
            }

            AbiAccess.AVCodecContext_flags(context, flags);

            if (options.FrameSize > 0)
            {
                VideoEncoder.SetIntOption(context, "frame_size", options.FrameSize);
            }

            if (options.ExtraOptions is { Count: > 0 })
            {
                foreach ((string key, string value) in options.ExtraOptions)
                {
                    VideoEncoder.SetStringOption(context, key, value);
                }
            }

            int result = NativeApi.avcodec_open2(context, codec, null);
            if (result < 0)
            {
                throw new FFmpegException(result, "avcodec_open2", options.CodecName);
            }

            var encoder = new AudioEncoder(new CodecContextHandle(context), Utf8.From(AbiAccess.AVCodec_name(codec)) ?? options.CodecName)
            {
                SampleRate = AbiAccess.AVCodecContext_sample_rate(context),
                SampleFormat = (AVSampleFormat)AbiAccess.AVCodecContext_sample_fmt(context),
                ChannelLayout = AbiAccess.AVCodecContext_ch_layout(context),
                FrameSize = AbiAccess.AVCodecContext_frame_size(context),
                TimeBase = timeBase,
            };

            if (encoder.FrameSize <= 0)
            {
                // PCM encoders have no fixed frame size: one input frame maps to one packet.
                encoder.FrameSize = 1024;
            }

            return encoder;
        }
        catch
        {
            nint tmp = context;
            NativeApi.avcodec_free_context(&tmp);
            throw;
        }
    }

    /// <summary>Encodes an audio frame, invoking <paramref name="onPacket"/> for each packet produced.</summary>
    /// <remarks>The input frame must already match the encoder's sample rate, format and layout.</remarks>
    public void Encode(Frame frame, Action<Packet> onPacket)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(onPacket);

        lock (_gate)
        {
            ThrowIfDisposed();
            EnsureCompatible(frame);

            int offset = 0;
            using var packet = new Packet();

            while (offset < frame.SampleCount)
            {
                Frame pending = EnsurePendingFrame();
                int space = FrameSize - _bufferedSamples;
                int count = Math.Min(space, frame.SampleCount - offset);
                CopySamples(frame, offset, pending, _bufferedSamples, count);
                _bufferedSamples += count;
                offset += count;

                if (_bufferedSamples == FrameSize)
                {
                    SendPending(packet, onPacket);
                }
            }
        }
    }

    /// <summary>Pads and encodes the last partial frame, then flushes the encoder.</summary>
    public void Flush(Action<Packet> onPacket)
    {
        ArgumentNullException.ThrowIfNull(onPacket);

        lock (_gate)
        {
            ThrowIfDisposed();
            using var packet = new Packet();

            if (_bufferedSamples > 0 && _pending is not null)
            {
                // Encoders require a full frame; pad the tail with silence so the duration stays exact.
                int remaining = FrameSize - _bufferedSamples;
                int bytesPerSample = NativeApi.av_get_bytes_per_sample((int)SampleFormat);
                bool planar = IsPlanar(SampleFormat);
                int channels = ChannelCount;

                unsafe
                {
                    if (planar)
                    {
                        for (int channel = 0; channel < channels; channel++)
                        {
                            nint target = _pending.GetDataPointer(channel) + (nint)(_bufferedSamples * bytesPerSample);
                            new Span<byte>((void*)target, remaining * bytesPerSample).Clear();
                        }
                    }
                    else
                    {
                        nint target = _pending.GetDataPointer(0) + (nint)(_bufferedSamples * channels * bytesPerSample);
                        new Span<byte>((void*)target, remaining * channels * bytesPerSample).Clear();
                    }
                }

                _bufferedSamples = FrameSize;
                SendPending(packet, onPacket);
            }

            if (!_flushSent)
            {
                _flushSent = true;
                _ = TrySendFrame(0);
                while (TryReceivePacket(packet))
                {
                    onPacket(packet);
                }
            }
        }
    }

    private void SendPending(Packet packet, Action<Packet> onPacket)
    {
        Frame pending = _pending!;
        pending.Pts = _nextPts;
        _nextPts += FrameSize;

        while (!TrySendFrame(pending.NativePointer))
        {
            if (!TryReceivePacket(packet))
            {
                break;
            }

            onPacket(packet);
        }

        while (TryReceivePacket(packet))
        {
            onPacket(packet);
        }

        _bufferedSamples = 0;
        pending.Reset();

        // av_frame_unref dropped the sample buffer; the next Encode call must allocate a fresh one because
        // the encoder may still reference the old one (it holds its own reference until the next send).
        _pendingNeedsBuffer = true;
    }

    private Frame EnsurePendingFrame()
    {
        _pending ??= new Frame();

        if (_pendingNeedsBuffer)
        {
            // av_frame_unref (called after every send) resets format, layout and sample count, so the whole
            // description has to be written again before allocating the next buffer.
            _pending.SampleFormat = SampleFormat;
            _pending.SampleRate = SampleRate;
            _pending.ChannelLayout = ChannelLayout;
            _pending.SampleCount = FrameSize;
            _pending.AllocateBuffer();
            _pendingNeedsBuffer = false;
        }

        return _pending;
    }

    private void EnsureCompatible(Frame frame)
    {
        if (frame.SampleRate != SampleRate || frame.SampleFormat != SampleFormat || frame.ChannelCount != ChannelCount)
        {
            throw new ArgumentException(
                $"Frame format ({frame.SampleRate} Hz, {frame.SampleFormat}, {frame.ChannelCount}ch) does not match the " +
                $"encoder ({SampleRate} Hz, {SampleFormat}, {ChannelCount}ch). Run the frame through an AudioResampler first.",
                nameof(frame));
        }
    }

    private unsafe void CopySamples(Frame source, int sourceOffset, Frame target, int targetOffset, int count)
    {
        int bytesPerSample = NativeApi.av_get_bytes_per_sample((int)SampleFormat);
        int channels = ChannelCount;
        bool planar = IsPlanar(SampleFormat);

        if (planar)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                byte* from = (byte*)source.GetDataPointer(channel) + (sourceOffset * bytesPerSample);
                byte* to = (byte*)target.GetDataPointer(channel) + (targetOffset * bytesPerSample);
                Buffer.MemoryCopy(from, to, count * bytesPerSample, count * bytesPerSample);
            }
        }
        else
        {
            byte* from = (byte*)source.GetDataPointer(0) + (sourceOffset * channels * bytesPerSample);
            byte* to = (byte*)target.GetDataPointer(0) + (targetOffset * channels * bytesPerSample);
            Buffer.MemoryCopy(from, to, count * channels * bytesPerSample, count * channels * bytesPerSample);
        }
    }

    private static bool IsPlanar(AVSampleFormat format)
        => format is AVSampleFormat.U8P or AVSampleFormat.S16P or AVSampleFormat.S32P
            or AVSampleFormat.FLTP or AVSampleFormat.DBLP or AVSampleFormat.S64P;

    private bool TrySendFrame(nint frame)
    {
        int result = NativeApi.avcodec_send_frame(_handle.DangerousGetHandle(), frame);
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

    private bool TryReceivePacket(Packet packet)
    {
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
            _pending?.Dispose();
            _handle.Dispose();
        }
    }
}
