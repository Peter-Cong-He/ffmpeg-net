using System.Diagnostics;
using System.Globalization;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>How the RTP publisher lays out the streams.</summary>
public enum RtpTransport
{
    /// <summary>
    /// One RTP session per stream: H.264 on <see cref="RtpOptions.VideoPort"/>, AAC on
    /// <see cref="RtpOptions.AudioPort"/>. Each session gets its own SDP.
    /// </summary>
    Rtp,

    /// <summary>
    /// Audio and video multiplexed into one MPEG-PS stream carried by one RTP session on
    /// <see cref="RtpOptions.VideoPort"/> (the shape used by GB28181-style devices).
    /// </summary>
    MpegTsOverRtp,
}

/// <summary>Settings for <see cref="RtpPublisher"/>.</summary>
public sealed class RtpOptions
{
    /// <summary>Destination host or multicast group. Default <c>127.0.0.1</c>.</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>Video (or MPEG-TS) RTP destination port. Default 5004.</summary>
    public int VideoPort { get; set; } = 5004;

    /// <summary>Audio RTP destination port, used by <see cref="RtpTransport.Rtp"/> when audio is enabled. Default 5006.</summary>
    public int AudioPort { get; set; } = 5006;

    /// <summary>Transport layout. Default <see cref="RtpTransport.Rtp"/>.</summary>
    public RtpTransport Transport { get; set; } = RtpTransport.Rtp;

    /// <summary>Maximum RTP payload (UDP <c>pkt_size</c>). Default 1316 (MTU 1500 minus headers).</summary>
    public int PayloadSize { get; set; } = 1316;

    /// <summary>Multicast TTL; null keeps the protocol default.</summary>
    public int? Ttl { get; set; }

    /// <summary>RTP payload type for the video (or single MPEG-TS) session; null lets FFmpeg choose (96 for H.264).</summary>
    public int? PayloadType { get; set; }

    /// <summary>RTP payload type for the audio session; null lets FFmpeg choose.</summary>
    public int? AudioPayloadType { get; set; }

    /// <summary>
    /// Pace packets to wall clock time (equivalent to ffmpeg's <c>-re</c>). Default true: without it a file is
    /// pushed as fast as it is transcoded, which floods UDP sockets.
    /// </summary>
    public bool Pace { get; set; } = true;

    /// <summary>
    /// Optional file path for the SDP. Leave null to keep the SDP in memory only: it is always returned in
    /// <see cref="RtpPublishResult.VideoSdp"/> / <see cref="RtpPublishResult.AudioSdp"/> (and in
    /// <see cref="RtpSender.VideoSdp"/> / <see cref="RtpSender.AudioSdp"/>).
    /// </summary>
    public string? SdpFile { get; set; }

    /// <summary>Optional path for the audio SDP file. Defaults to <c>&lt;SdpFile&gt;.audio.sdp</c> when both sessions exist.</summary>
    public string? AudioSdpFile { get; set; }

    /// <summary>
    /// Abort the publish when no packet could be written for this long. Null (default) disables the watchdog.
    /// </summary>
    /// <remarks>
    /// UDP has no connection and no send completion, so this is a stall detector: it fires when the pipeline stops
    /// producing/writing packets (or a native write returns after the deadline). It cannot preempt a native send
    /// that is blocked inside the OS; the timeout is observed as soon as control returns to .NET.
    /// </remarks>
    public TimeSpan? SendTimeout { get; set; }

    /// <summary>Reopen the RTP output when a write fails. Default true.</summary>
    public bool Reconnect { get; set; } = true;

    /// <summary>Maximum consecutive reopen attempts before a write error is propagated. Default 3.</summary>
    public int MaxReconnectAttempts { get; set; } = 3;

    /// <summary>Extra protocol AVOptions (e.g. <c>localaddr</c>, <c>buffer_size</c>).</summary>
    public Dictionary<string, string>? ProtocolOptions { get; set; }

    /// <summary>Video encoder name. Default <c>libx264</c>; null disables video.</summary>
    public string? VideoCodec { get; set; } = "libx264";

    /// <summary>Audio encoder name. Default <c>aac</c>; null disables audio.</summary>
    public string? AudioCodec { get; set; } = "aac";

    /// <summary>Output width (null keeps the source width).</summary>
    public int? Width { get; set; }

    /// <summary>Output height (null keeps the source height).</summary>
    public int? Height { get; set; }

    /// <summary>Output frame rate (null keeps the source rate).</summary>
    public int? FrameRate { get; set; }

    /// <summary>Encoder profile (e.g. <c>baseline</c>); used when the receiver's SDP pins a profile.</summary>
    public string? VideoProfile { get; set; }

    /// <summary>Encoder level id (e.g. 31 for H.264 level 3.1); 0 leaves the encoder default.</summary>
    public int VideoLevel { get; set; }

    /// <summary>Pixel format handed to the encoder; null lets the encoder choose.</summary>
    public AVPixelFormat? VideoPixelFormat { get; set; }

    /// <summary>Force the audio sample rate (RTP PCMU/PCMA need 8000, Opus needs 48000).</summary>
    public int? AudioSampleRate { get; set; }

    /// <summary>Force the audio channel count (PCMU/PCMA are mono, Opus usually stereo).</summary>
    public int? AudioChannels { get; set; }

    /// <summary>Sample format handed to the audio encoder; null uses the transcoder default (FLTP).</summary>
    public AVSampleFormat? AudioSampleFormat { get; set; }

    /// <summary>Video bit rate in bit/s.</summary>
    public long? VideoBitRate { get; set; }

    /// <summary>Audio bit rate in bit/s.</summary>
    public long? AudioBitRate { get; set; }

    /// <summary>x264/x265 CRF (null keeps the encoder default).</summary>
    public int? Crf { get; set; }

    /// <summary>Encoder preset (null = encoder default).</summary>
    public string? Preset { get; set; }

    /// <summary>Encoder tune; <c>zerolatency</c> is a good choice for live RTP.</summary>
    public string? Tune { get; set; }

    /// <summary>Threads per codec context (0 = FFmpeg default).</summary>
    public int ThreadCount { get; set; }

    /// <summary>Cancels the publish loop, including pacing sleeps.</summary>
    public CancellationToken CancellationToken { get; set; }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Host))
        {
            throw new ArgumentException("Host is required.", nameof(Host));
        }

        ValidatePort(VideoPort, nameof(VideoPort));
        ValidatePort(AudioPort, nameof(AudioPort));

        if (PayloadSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(PayloadSize), "PayloadSize must be positive.");
        }

        if (Ttl is int ttl && (ttl < 0 || ttl > 255))
        {
            throw new ArgumentOutOfRangeException(nameof(Ttl), "TTL must be between 0 and 255.");
        }

        if (PayloadType is int videoPt && (videoPt < 0 || videoPt > 127))
        {
            throw new ArgumentOutOfRangeException(nameof(PayloadType), "Payload type must be between 0 and 127.");
        }

        if (AudioPayloadType is int audioPt && (audioPt < 0 || audioPt > 127))
        {
            throw new ArgumentOutOfRangeException(nameof(AudioPayloadType), "Payload type must be between 0 and 127.");
        }

        if (MaxReconnectAttempts < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxReconnectAttempts));
        }

        if (SendTimeout is TimeSpan timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SendTimeout), "SendTimeout must be positive.");
        }
    }

    /// <summary>Publisher-specific check: an encoder must be selected for at least one media type.</summary>
    internal void ValidatePublisher()
    {
        if (VideoCodec is null && AudioCodec is null)
        {
            throw new ArgumentException("At least one of VideoCodec or AudioCodec must be set.", nameof(VideoCodec));
        }
    }

    private static void ValidatePort(int port, string name)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(name, "Port must be between 1 and 65535.");
        }
    }
}

/// <summary>What an RTP publish produced.</summary>
public sealed class RtpPublishResult
{
    /// <summary>Number of encoded video frames.</summary>
    public long VideoFrames { get; init; }

    /// <summary>Number of encoded audio packets.</summary>
    public long AudioPackets { get; init; }

    /// <summary>Input duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Wall clock time spent, including pacing.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>Generated SDP for the video (or single) session, if any.</summary>
    public string? VideoSdp { get; init; }

    /// <summary>Generated SDP for the audio session, if any.</summary>
    public string? AudioSdp { get; init; }

    /// <summary>How many times a failed output was reopened.</summary>
    public int Reconnects { get; init; }

    /// <inheritdoc />
    public override string ToString()
        => $"{VideoFrames} video frames, {AudioPackets} audio packets, {Duration.TotalSeconds:F2}s " +
           $"pushed in {Elapsed.TotalSeconds:F2}s";
}

/// <summary>
/// Pushes a container (file, URL or in-memory stream) as RTP, transcoding on the fly.
/// </summary>
/// <remarks>
/// <para>
/// This is the layer that turns <see cref="Muxer"/>'s "raw" RTP support into something usable for live output:
/// it paces packets against wall clock time (<c>-re</c>), generates SDP (including
/// <c>sprop-parameter-sets</c>), fans audio and video out to two ports or multiplexes them into PS-over-RTP,
/// and reopens the output after a failed write.
/// </para>
/// <para>
/// <b>Pacing.</b> With <see cref="RtpOptions.Pace"/> on (default), a 10 second clip takes about 10 seconds to
/// push, no matter how fast the machine transcodes it. Turn it off only when the receiver can buffer the burst.
/// </para>
/// <para>
/// <b>Streams.</b> <see cref="RtpTransport.Rtp"/> emits one RTP session per stream and therefore needs two
/// ports for audio+video. <see cref="RtpTransport.MpegTsOverRtp"/> puts both into one MPEG-PS over RTP session
/// on <see cref="RtpOptions.VideoPort"/>.
/// </para>
/// <para>
/// <b>Inputs.</b> The <see cref="Stream"/> overload needs a seekable stream, exactly like
/// <see cref="Demuxer.Open(Stream, DemuxOptions?)"/>.
/// </para>
/// </remarks>
public static class RtpPublisher
{
    /// <summary>Transcodes <paramref name="input"/> and pushes it as RTP.</summary>
    /// <param name="input">Input path or URL (a live RTSP/UDP source works too).</param>
    /// <param name="options">RTP and encoding settings; defaults are video-only H.264 on 127.0.0.1:5004.</param>
    /// <param name="progress">Optional progress in the range 0..1.</param>
    public static RtpPublishResult Publish(
        string input, RtpOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        options ??= new RtpOptions();
        options.Validate();
        options.ValidatePublisher();

        using var demuxer = Demuxer.Open(input, new DemuxOptions { CancellationToken = options.CancellationToken });
        return PublishCore(input, demuxer, options, progress);
    }

    /// <summary>Transcodes an in-memory container and pushes it as RTP.</summary>
    /// <param name="input">Seekable input container (e.g. an upload).</param>
    /// <param name="options">RTP and encoding settings.</param>
    /// <param name="progress">Optional progress in the range 0..1.</param>
    public static RtpPublishResult Publish(
        Stream input, RtpOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= new RtpOptions();
        options.Validate();
        options.ValidatePublisher();

        using var demuxer = Demuxer.Open(input, new DemuxOptions { CancellationToken = options.CancellationToken });
        return PublishCore("<stream>", demuxer, options, progress);
    }

    private static RtpPublishResult PublishCore(
        string inputName, Demuxer demuxer, RtpOptions options, IProgress<double>? progress)
    {
        CancellationTokenSource? stallSource = null;
        CancellationTokenSource? linkedSource = null;
        Timer? watchdog = null;
        int stalled = 0;

        try
        {
            CancellationToken token = options.CancellationToken;
            if (options.SendTimeout is TimeSpan sendTimeout)
            {
                stallSource = new CancellationTokenSource();
                linkedSource = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken, stallSource.Token);
                token = linkedSource.Token;
            }

            using var sink = new RtpSender(options, token);

            if (options.SendTimeout is TimeSpan timeout)
            {
                long timeoutMs = (long)timeout.TotalMilliseconds;
                watchdog = new Timer(_ =>
                {
                    try
                    {
                        if (Volatile.Read(ref stalled) != 0)
                        {
                            return;
                        }

                        if (Environment.TickCount64 - sink.LastActivityTicks > timeoutMs)
                        {
                            Volatile.Write(ref stalled, 1);
                            stallSource!.Cancel();
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }, null, 200, 200);
            }

            var transcode = new TranscodeOptions
            {
                VideoCodec = options.VideoCodec,
                AudioCodec = options.AudioCodec,
                Width = options.Width,
                Height = options.Height,
                FrameRate = options.FrameRate,
                VideoBitRate = options.VideoBitRate,
                AudioBitRate = options.AudioBitRate,
                Crf = options.Crf,
                Preset = options.Preset,
                Tune = options.Tune,
                ThreadCount = options.ThreadCount,
                VideoProfile = options.VideoProfile,
                VideoLevel = options.VideoLevel == 0 ? null : options.VideoLevel,
                VideoPixelFormat = options.VideoPixelFormat,
                AudioSampleRate = options.AudioSampleRate,
                AudioChannels = options.AudioChannels,
                AudioSampleFormat = options.AudioSampleFormat,
                CancellationToken = token,
            };

            TranscodeResult result;
            try
            {
                result = Transcoder.RunCore(
                    inputName, $"rtp://{options.Host}:{options.VideoPort}", demuxer, sink, transcode, progress,
                    () => 0, null);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref stalled) != 0)
            {
                throw new TimeoutException(
                    $"The RTP output wrote no packet for {options.SendTimeout} and was stopped.");
            }

            return new RtpPublishResult
            {
                VideoFrames = result.VideoFrames,
                AudioPackets = result.AudioPackets,
                Duration = result.Duration,
                Elapsed = result.Elapsed,
                VideoSdp = sink.VideoSdp,
                AudioSdp = sink.AudioSdp,
                Reconnects = sink.Reconnects,
            };
        }
        finally
        {
            watchdog?.Dispose();
            linkedSource?.Dispose();
            stallSource?.Dispose();
        }
    }
}

/// <summary>
/// Low-level RTP sender: attach already-opened encoders, write packets with PTS pacing, read the generated SDP.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RtpPublisher"/> creates one of these internally. Use it directly when you already have your own
/// capture/encode loop and only need the RTP side: pacing, SDP, dual-port or PS-over-RTP layout and reconnect.
/// </para>
/// <para>
/// Add at most one video and one audio encoder, call <c>WriteHeader()</c>, then feed encoded packets via
/// <c>WritePacket</c>. Packets must be in the encoder's time base (the same packets <c>VideoEncoder</c>
/// produces); pacing uses their PTS. Calls are serialized by an internal lock.
/// </para>
/// </remarks>
public sealed class RtpSender : IPacketSink, IDisposable
{
    private readonly RtpOptions _options;
    private readonly object _gate = new();
    private readonly RtpPacer? _pacer;
    private readonly CancellationToken _cancellationToken;
    private long _lastActivityTicks = Environment.TickCount64;

    private Muxer? _singleMuxer;
    private Muxer? _videoMuxer;
    private Muxer? _audioMuxer;
    private MuxerStream? _singleVideo;
    private MuxerStream? _singleAudio;
    private MuxerStream? _videoStream;
    private MuxerStream? _audioStream;

    private VideoEncoder? _videoEncoder;
    private AudioEncoder? _audioEncoder;

    private bool _headerWritten;
    private bool _disposed;
    private int _reconnectAttempts;

    public RtpSender(RtpOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _cancellationToken = cancellationToken;
        _pacer = options.Pace ? new RtpPacer() : null;
    }

    /// <summary>Timestamp (ms) of the last successful output activity, used by the stall watchdog.</summary>
    public long LastActivityTicks => Volatile.Read(ref _lastActivityTicks);

    public string? VideoSdp { get; private set; }

    public string? AudioSdp { get; private set; }

    public int Reconnects { get; private set; }

    public bool RequiresGlobalHeader => _options.Transport == RtpTransport.Rtp;

    public string FormatName => _options.Transport == RtpTransport.MpegTsOverRtp ? "rtp_mpegts" : "rtp";

    public MuxerStream AddVideoStream(VideoEncoder encoder)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _videoEncoder = encoder;
            if (_options.Transport == RtpTransport.MpegTsOverRtp)
            {
                _singleMuxer ??= CreateMuxer(_options.VideoPort, _options.PayloadType);
                _singleVideo = _singleMuxer.AddVideoStream(encoder);
                return _singleVideo;
            }

            _videoMuxer ??= CreateMuxer(_options.VideoPort, _options.PayloadType);
            _videoStream = _videoMuxer.AddVideoStream(encoder);
            return _videoStream;
        }
    }

    public MuxerStream AddAudioStream(AudioEncoder encoder)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            _audioEncoder = encoder;
            if (_options.Transport == RtpTransport.MpegTsOverRtp)
            {
                _singleMuxer ??= CreateMuxer(_options.VideoPort, _options.PayloadType);
                _singleAudio = _singleMuxer.AddAudioStream(encoder);
                return _singleAudio;
            }

            _audioMuxer ??= CreateMuxer(_options.AudioPort, _options.AudioPayloadType);
            _audioStream = _audioMuxer.AddAudioStream(encoder);
            return _audioStream;
        }
    }

    /// <summary>Writes the RTP header, generates the SDP and writes the SDP files.</summary>
    public void WriteHeader() => WriteHeader(null);

    public void WriteHeader(IReadOnlyDictionary<string, string>? metadata)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_headerWritten)
            {
                return;
            }

            _singleMuxer?.WriteHeader(metadata);
            _videoMuxer?.WriteHeader(metadata);
            _audioMuxer?.WriteHeader(metadata);
            _headerWritten = true;

            if (_options.Transport == RtpTransport.Rtp)
            {
                VideoSdp = _videoMuxer?.GetSdp();
                AudioSdp = _audioMuxer?.GetSdp();
                WriteSdpFiles();
            }

            Touch();
        }
    }

    public void WritePacket(MuxerStream stream, Packet packet)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_headerWritten)
            {
                throw new InvalidOperationException("WriteHeader must be called before WritePacket.");
            }

            bool audio = stream.Type == AVMediaType.AUDIO;
            Muxer? muxer = audio ? _audioMuxer ?? _singleMuxer : _videoMuxer ?? _singleMuxer;
            MuxerStream? target = audio ? _audioStream ?? _singleAudio : _videoStream ?? _singleVideo;
            if (muxer is null || target is null)
            {
                return;
            }

            _pacer?.Wait(target.EncoderTimeBase, packet.Pts, _cancellationToken);

            try
            {
                muxer.WritePacket(target, packet);
                _reconnectAttempts = 0;
                Touch();
            }
            catch (FFmpegException) when (_options.Reconnect && _reconnectAttempts < _options.MaxReconnectAttempts)
            {
                Reopen();
                Muxer? reopened = audio ? _audioMuxer ?? _singleMuxer : _videoMuxer ?? _singleMuxer;
                MuxerStream? reopenedStream = audio ? _audioStream ?? _singleAudio : _videoStream ?? _singleVideo;
                if (reopened is null || reopenedStream is null)
                {
                    throw;
                }

                reopened.WritePacket(reopenedStream, packet);
                _reconnectAttempts = 0;
                Touch();
            }
        }
    }

    public void WriteTrailer()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _singleMuxer?.WriteTrailer();
            _videoMuxer?.WriteTrailer();
            _audioMuxer?.WriteTrailer();
        }
    }

    private void Reopen()
    {
        Reconnects++;
        _reconnectAttempts++;

        DisposeMuxers();
        OpenEndpoints();
        _headerWritten = false;
        WriteHeader(null);
        Touch();
    }

    private void Touch() => Volatile.Write(ref _lastActivityTicks, Environment.TickCount64);

    private void OpenEndpoints()
    {
        if (_videoEncoder is not null)
        {
            if (_options.Transport == RtpTransport.MpegTsOverRtp)
            {
                _singleMuxer ??= CreateMuxer(_options.VideoPort, _options.PayloadType);
                _singleVideo = _singleMuxer.AddVideoStream(_videoEncoder);
            }
            else
            {
                _videoMuxer ??= CreateMuxer(_options.VideoPort, _options.PayloadType);
                _videoStream = _videoMuxer.AddVideoStream(_videoEncoder);
            }
        }

        if (_audioEncoder is not null)
        {
            if (_options.Transport == RtpTransport.MpegTsOverRtp)
            {
                _singleMuxer ??= CreateMuxer(_options.VideoPort, _options.PayloadType);
                _singleAudio = _singleMuxer.AddAudioStream(_audioEncoder);
            }
            else
            {
                _audioMuxer ??= CreateMuxer(_options.AudioPort, _options.AudioPayloadType);
                _audioStream = _audioMuxer.AddAudioStream(_audioEncoder);
            }
        }
    }

    private Muxer CreateMuxer(int port, int? payloadType)
    {
        var protocolOptions = new Dictionary<string, string>
        {
            ["pkt_size"] = _options.PayloadSize.ToString(CultureInfo.InvariantCulture),
        };

        if (_options.Ttl is int ttl)
        {
            protocolOptions["ttl"] = ttl.ToString(CultureInfo.InvariantCulture);
        }

        if (_options.ProtocolOptions is { Count: > 0 } extra)
        {
            foreach ((string key, string value) in extra)
            {
                protocolOptions[key] = value;
            }
        }

        var muxerOptions = new MuxerOptions
        {
            ProtocolOptions = protocolOptions,
            FormatOptions = payloadType is int pt
                ? new Dictionary<string, string>
                {
                    ["payload_type"] = pt.ToString(CultureInfo.InvariantCulture),
                }
                : null,
        };

        string url = $"rtp://{_options.Host}:{port}";
        return Muxer.Create(url, FormatName, muxerOptions);
    }

    private void WriteSdpFiles()
    {
        string? videoPath = _options.SdpFile;
        string? audioPath = _options.AudioSdpFile;

        if (VideoSdp is not null && !string.IsNullOrWhiteSpace(videoPath))
        {
            File.WriteAllText(videoPath, VideoSdp);
        }

        if (AudioSdp is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(audioPath))
        {
            if (VideoSdp is null)
            {
                // Audio-only publish: the single SdpFile is the audio SDP.
                audioPath = videoPath;
            }
            else if (!string.IsNullOrWhiteSpace(videoPath))
            {
                audioPath = DeriveAudioSdpPath(videoPath);
            }
        }

        if (!string.IsNullOrWhiteSpace(audioPath))
        {
            File.WriteAllText(audioPath, AudioSdp);
        }
    }

    private static string DeriveAudioSdpPath(string videoSdpPath)
    {
        string directory = Path.GetDirectoryName(videoSdpPath) ?? "";
        string name = Path.GetFileNameWithoutExtension(videoSdpPath);
        string extension = Path.GetExtension(videoSdpPath);
        return Path.Combine(directory, name + ".audio" + extension);
    }

    private void DisposeMuxers()
    {
        DisposeMuxer(ref _singleMuxer);
        DisposeMuxer(ref _videoMuxer);
        DisposeMuxer(ref _audioMuxer);
        _singleVideo = null;
        _singleAudio = null;
        _videoStream = null;
        _audioStream = null;
    }

    private static void DisposeMuxer(ref Muxer? muxer)
    {
        if (muxer is null)
        {
            return;
        }

        try
        {
            muxer.Dispose();
        }
        catch
        {
            // A broken socket must not stop the reconnect path.
        }
        finally
        {
            muxer = null;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DisposeMuxers();
        }
    }
}

/// <summary>Sleeps until each packet's presentation time, sharing one wall clock across streams.</summary>
internal sealed class RtpPacer
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private long _originUs = long.MinValue;

    public void Wait(AVRational timeBase, long pts, CancellationToken cancellationToken)
    {
        if (pts == Frame.NoPts || timeBase.num <= 0 || timeBase.den <= 0)
        {
            return;
        }

        long ptsUs = NativeApi.av_rescale_q(pts, timeBase, AVRational.Microseconds);
        long targetUs;
        lock (_gate)
        {
            if (_originUs == long.MinValue)
            {
                _originUs = ptsUs;
            }

            targetUs = ptsUs - _originUs;
        }

        if (targetUs <= 0)
        {
            return;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            double aheadMs = targetUs / 1000.0 - _clock.Elapsed.TotalMilliseconds;
            if (aheadMs <= 0.5)
            {
                return;
            }

            if (aheadMs > 20)
            {
                Thread.Sleep((int)(aheadMs - 1));
            }
            else if (aheadMs > 1)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(256);
            }
        }
    }
}
