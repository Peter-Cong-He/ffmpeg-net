using System.Diagnostics;
using FFmpegNet.Interop;

namespace FFmpegNet;

/// <summary>
/// Destination used by the transcode pipelines. <see cref="Muxer"/> is the file/stream implementation; the RTP
/// publisher plugs in a sink that paces and fans out to one or two RTP muxers.
/// </summary>
internal interface IPacketSink
{
    /// <summary>Whether the encoders must put SPS/PPS/AudioSpecificConfig into the container.</summary>
    bool RequiresGlobalHeader { get; }

    MuxerStream AddVideoStream(VideoEncoder encoder);

    MuxerStream AddAudioStream(AudioEncoder encoder);

    void WriteHeader(IReadOnlyDictionary<string, string>? metadata);

    void WritePacket(MuxerStream stream, Packet packet);

    void WriteTrailer();
}

/// <summary>Options for the <see cref="Transcoder"/> class.</summary>
public sealed class TranscodeOptions
{
    /// <summary>Video encoder name; null drops the video stream.</summary>
    public string? VideoCodec { get; set; } = "libx264";

    /// <summary>Audio encoder name; null drops the audio stream.</summary>
    public string? AudioCodec { get; set; } = "aac";

    /// <summary>Output width (null keeps the source width).</summary>
    public int? Width { get; set; }

    /// <summary>Output height (null keeps the source height).</summary>
    public int? Height { get; set; }

    /// <summary>Video bit rate in bit/s; ignored when <see cref="Crf"/> is set.</summary>
    public long? VideoBitRate { get; set; }

    /// <summary>Audio bit rate in bit/s.</summary>
    public long? AudioBitRate { get; set; }

    /// <summary>Constant rate factor for x264/x265 (18 = near lossless, 23 = default, 28 = small).</summary>
    public int? Crf { get; set; }

    /// <summary>Encoder preset (<c>ultrafast</c> ... <c>veryslow</c>).</summary>
    public string? Preset { get; set; }

    /// <summary>Encoder tune.</summary>
    public string? Tune { get; set; }

    /// <summary>Encoder profile (e.g. <c>baseline</c>; see <see cref="VideoEncoderOptions.Profile"/>).</summary>
    public string? VideoProfile { get; set; }

    /// <summary>Codec level id, e.g. 30 for H.264 level 3.0 (ffmpeg <c>-level:v</c>).</summary>
    public int? VideoLevel { get; set; }

    /// <summary>Maximum bit rate in bit/s for VBV/HRD (ffmpeg <c>-maxrate</c>).</summary>
    public long? VideoMaxRate { get; set; }

    /// <summary>Rate control buffer size in bits (ffmpeg <c>-bufsize</c>).</summary>
    public long? VideoBufferSize { get; set; }

    /// <summary>GOP size in frames (ffmpeg <c>-g</c>).</summary>
    public int? VideoGopSize { get; set; }

    /// <summary>Minimum distance between key frames (ffmpeg <c>-keyint_min</c>).</summary>
    public int? KeyframeMin { get; set; }

    /// <summary>
    /// Display aspect ratio of the output (ffmpeg <c>-aspect</c>), converted to the encoder's sample aspect
    /// ratio. Example: <c>new AVRational(9, 16)</c> on a 360x640 frame produces SAR 1:1.
    /// </summary>
    public AVRational? AspectRatio { get; set; }

    /// <summary>Pixel format handed to the encoder; default is the encoder's preferred 8-bit 4:2:0 format.</summary>
    public AVPixelFormat? VideoPixelFormat { get; set; }

    /// <summary>Force an output frame rate; frames are dropped/duplicated by the <c>fps</c> filter.</summary>
    public int? FrameRate { get; set; }

    /// <summary>
    /// Force the output audio sample rate. Default keeps the source rate.
    /// </summary>
    /// <remarks>
    /// Needed when the destination dictates it: RTP <c>PCMU</c>/<c>PCMA</c> are 8 kHz mono and Opus is 48 kHz,
    /// regardless of what the input file uses.
    /// </remarks>
    public int? AudioSampleRate { get; set; }

    /// <summary>Force the output channel count. Default keeps the source layout.</summary>
    public int? AudioChannels { get; set; }

    /// <summary>Sample format handed to the audio encoder; default <see cref="AVSampleFormat.FLTP"/>.</summary>
    public AVSampleFormat? AudioSampleFormat { get; set; }

    /// <summary>Extra libavfilter description inserted before scaling, e.g. <c>hflip,eq=brightness=0.05</c>.</summary>
    public string? Filter { get; set; }

    /// <summary>Output container name; null derives it from the file extension. Required when writing to a stream.</summary>
    public string? Format { get; set; }

    /// <summary>Threads per codec context (0 = FFmpeg default).</summary>
    public int ThreadCount { get; set; }

    /// <summary>Applied to every blocking read; cancels the transcode mid-file.</summary>
    public CancellationToken CancellationToken { get; set; }
}

/// <summary>What a transcode produced.</summary>
public sealed class TranscodeResult
{
    /// <summary>Input path, or <c>&lt;stream&gt;</c> for the stream overload.</summary>
    public required string Input { get; init; }

    /// <summary>Output path, or <c>&lt;stream&gt;</c> for the stream overload.</summary>
    public required string Output { get; init; }

    /// <summary>Wall clock time spent.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>Media duration processed.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Number of video frames encoded (0 when the video stream was dropped).</summary>
    public long VideoFrames { get; init; }

    /// <summary>Number of audio packets encoded.</summary>
    public long AudioPackets { get; init; }

    /// <summary>Output size in bytes (file length, or stream length when the stream is seekable).</summary>
    public long OutputBytes { get; init; }

    /// <summary>Output metadata as probed back from disk; null for stream output.</summary>
    public MediaInfo? OutputInfo { get; init; }

    /// <inheritdoc />
    public override string ToString()
        => $"{Input} -> {Output}: {Duration.TotalSeconds:F1}s in {Elapsed.TotalSeconds:F1}s " +
           $"({VideoFrames} video frames, {AudioPackets} audio packets, {OutputBytes / 1024.0 / 1024.0:F2} MB)";
}

/// <summary>
/// Decode → (filter) → scale → encode → mux pipeline for a single file.
/// </summary>
/// <remarks>
/// <para>
/// This is the "manual transcode" that replaces spawning <c>ffmpeg.exe</c>: every stage is a normal .NET object,
/// timestamps stay exact, and errors surface as typed exceptions instead of stderr text.
/// </para>
/// <para>
/// <b>Threading.</b> One transcode uses one thread: contexts are stateful and the stages are inherently
/// sequential per file. For throughput, run several files in parallel (see <see cref="BatchTranscoder"/>) — that
/// scales linearly and avoids the timestamp/ordering hazards of splitting one file across threads.
/// </para>
/// </remarks>
public static class Transcoder
{
    /// <summary>Transcodes one file.</summary>
    /// <param name="input">Input path or URL.</param>
    /// <param name="output">Output path.</param>
    /// <param name="options">Transcode settings.</param>
    /// <param name="progress">Optional progress in the range 0..1 (reported per demuxed packet).</param>
    public static TranscodeResult Transcode(
        string input, string output, TranscodeOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(output);

        options ??= new TranscodeOptions();

        using var demuxer = Demuxer.Open(input, new DemuxOptions { CancellationToken = options.CancellationToken });
        using var muxer = Muxer.Create(output, options.Format);

        return RunCore(input, output, demuxer, muxer, options, progress,
            () => File.Exists(output) ? new FileInfo(output).Length : 0,
            () => TryProbe(output));
    }

    /// <summary>Transcodes a container that arrives as a managed <see cref="Stream"/> into another stream.</summary>
    /// <param name="input">Seekable stream positioned at the first byte of the input container.</param>
    /// <param name="output">Destination stream (not disposed by this method).</param>
    /// <param name="options">
    /// Transcode settings. <see cref="TranscodeOptions.Format"/> is required because a stream has no file
    /// extension to infer the container from (use <c>h264</c> for a raw Annex B elementary stream).
    /// </param>
    /// <param name="progress">Optional progress in the range 0..1.</param>
    /// <remarks>
    /// Everything stays in memory: FFmpeg reads the input through a custom <c>AVIOContext</c> and writes the
    /// output into <paramref name="output"/> through another one. No temporary file is involved.
    /// </remarks>
    public static TranscodeResult Transcode(
        Stream input, Stream output, TranscodeOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        options ??= new TranscodeOptions();
        if (string.IsNullOrWhiteSpace(options.Format))
        {
            throw new ArgumentException(
                "TranscodeOptions.Format is required when writing to a Stream (for example \"h264\" for raw " +
                "Annex B or \"mp4\").", nameof(options));
        }

        if (!output.CanWrite)
        {
            throw new ArgumentException("The output stream must be writable.", nameof(output));
        }

        using var demuxer = Demuxer.Open(input, new DemuxOptions { CancellationToken = options.CancellationToken });
        using var muxer = Muxer.Create(output, options.Format);

        return RunCore("<stream>", "<stream>", demuxer, muxer, options, progress,
            () => output.CanSeek ? output.Length : 0,
            null);
    }

    internal static TranscodeResult RunCore(
        string inputName, string outputName, Demuxer demuxer, IPacketSink sink,
        TranscodeOptions options, IProgress<double>? progress,
        Func<long> outputBytes, Func<MediaInfo?>? outputInfo)
    {
        var stopwatch = Stopwatch.StartNew();
        MediaInfo info = demuxer.Info;

        MediaStreamInfo? videoStream = options.VideoCodec is null ? null : info.Video;
        MediaStreamInfo? audioStream = options.AudioCodec is null ? null : info.Audio;

        if (videoStream is null && audioStream is null)
        {
            throw new InvalidOperationException(
                "Nothing to transcode: the input has no usable stream for the requested codecs.");
        }

        using var video = videoStream is null ? null : new VideoPipeline(videoStream, options, sink);
        using var audio = audioStream is null ? null : new AudioPipeline(audioStream, options, sink);

        sink.WriteHeader(null);

        long totalDurationUs = info.Duration > TimeSpan.Zero ? (long)(info.Duration.TotalSeconds * 1_000_000) : 0;
        using var packet = new Packet();

        while (demuxer.TryReadPacket(packet))
        {
            options.CancellationToken.ThrowIfCancellationRequested();

            if (video is not null && packet.StreamIndex == videoStream!.Index)
            {
                video.Push(packet);
            }
            else if (audio is not null && packet.StreamIndex == audioStream!.Index)
            {
                audio.Push(packet);
            }

            if (progress is not null && totalDurationUs > 0 && packet.Pts != Frame.NoPts)
            {
                MediaStreamInfo? source = packet.StreamIndex == videoStream?.Index
                    ? videoStream
                    : packet.StreamIndex == audioStream?.Index
                        ? audioStream
                        : null;

                double position = source is null ? 0 : packet.Pts * source.TimeBase.ToDouble();
                double ratio = position / info.Duration.TotalSeconds;
                progress.Report(Math.Clamp(ratio, 0, 1));
            }
        }

        video?.Flush();
        audio?.Flush();
        sink.WriteTrailer();
        stopwatch.Stop();

        progress?.Report(1);

        return new TranscodeResult
        {
            Input = inputName,
            Output = outputName,
            Elapsed = stopwatch.Elapsed,
            Duration = info.Duration,
            VideoFrames = video?.FramesEncoded ?? 0,
            AudioPackets = audio?.PacketsEncoded ?? 0,
            OutputBytes = outputBytes(),
            OutputInfo = outputInfo?.Invoke(),
        };
    }

    private static MediaInfo? TryProbe(string path)
    {
        try
        {
            return MediaInfo.Probe(path);
        }
        catch (FFmpegException)
        {
            return null;
        }
    }
}

/// <summary>Video stage of a transcode: decoder → optional filter → scaler → encoder.</summary>
internal sealed class VideoPipeline : IDisposable
{
    private readonly Decoder _decoder;
    private readonly IPacketSink _sink;
    private readonly MuxerStream _output;
    private readonly VideoEncoder _encoder;
    private readonly FilterGraph? _filter;
    private readonly int _targetWidth;
    private readonly int _targetHeight;
    private VideoScaler? _scaler;
    private bool _disposed;

    public VideoPipeline(MediaStreamInfo stream, TranscodeOptions options, IPacketSink sink)
    {
        _sink = sink;
        _decoder = Decoder.Create(stream, new DecoderOptions { ThreadCount = options.ThreadCount });

        _targetWidth = options.Width ?? stream.Width;
        _targetHeight = options.Height ?? stream.Height;

        string codec = options.VideoCodec ?? "libx264";
        AVRational sourceFrameRate = stream.FrameRate.num > 0 && stream.FrameRate.den > 0
            ? stream.FrameRate
            : new AVRational(25, 1);

        AVRational frameRate = options.FrameRate is int fps ? new AVRational(fps, 1) : sourceFrameRate;

        // The fps filter re-stamps frames in a 1/fps time base; the encoder must use the same base or the
        // bitstream timing (VUI) ends up wrong by the ratio between the two.
        AVRational encoderTimeBase = options.FrameRate is int targetFps
            ? new AVRational(1, targetFps)
            : (stream.TimeBase.den != 0 ? stream.TimeBase : new AVRational(sourceFrameRate.den, sourceFrameRate.num));

        string? filters = BuildFilterDescription(options);
        if (filters is not null)
        {
            _filter = FilterGraph.CreateVideo(
                stream.Width, stream.Height, stream.PixelFormat,
                stream.TimeBase.den == 0 ? new AVRational(1, 1000) : stream.TimeBase,
                sourceFrameRate, filters);
        }

        _encoder = VideoEncoder.Create(new VideoEncoderOptions
        {
            CodecName = codec,
            Width = _targetWidth,
            Height = _targetHeight,
            PixelFormat = options.VideoPixelFormat ?? PixelFormats.SuggestEncoderFormat(codec),
            FrameRate = frameRate,
            TimeBase = encoderTimeBase,
            BitRate = options.VideoBitRate ?? 0,
            Crf = options.Crf,
            Preset = options.Preset,
            Tune = options.Tune,
            Profile = options.VideoProfile,
            Level = options.VideoLevel ?? 0,
            MaxRate = options.VideoMaxRate ?? 0,
            BufferSize = options.VideoBufferSize ?? 0,
            GopSize = options.VideoGopSize ?? 0,
            KeyframeMin = options.KeyframeMin ?? 0,
            SampleAspectRatio = options.AspectRatio is AVRational displayAspect
                ? ToSampleAspectRatio(displayAspect, _targetWidth, _targetHeight)
                : default,
            ThreadCount = options.ThreadCount,
            // Raw elementary streams (h264/mpegts) carry SPS/PPS in-band; MP4/MOV need them in the container.
            GlobalHeader = sink.RequiresGlobalHeader,
        });

        _output = sink.AddVideoStream(_encoder);
    }

    /// <summary>Converts a display aspect ratio into the sample (pixel) aspect ratio the encoder stores.</summary>
    private static AVRational ToSampleAspectRatio(AVRational displayAspect, int width, int height)
    {
        long numerator = (long)displayAspect.num * height;
        long denominator = (long)displayAspect.den * width;
        if (numerator <= 0 || denominator <= 0)
        {
            return default;
        }

        long a = numerator;
        long b = denominator;
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return new AVRational((int)(numerator / a), (int)(denominator / a));
    }

    private static string? BuildFilterDescription(TranscodeOptions options)
    {
        var parts = new List<string>();
        if (options.FrameRate is int fps)
        {
            parts.Add("fps=" + fps.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (options.Filter is { Length: > 0 } extra)
        {
            parts.Add(extra);
        }

        return parts.Count == 0 ? null : string.Join(",", parts);
    }

    public long FramesEncoded { get; private set; }

    public void Push(Packet packet)
    {
        _decoder.Decode(packet, ProcessFrame);
    }

    private void ProcessFrame(Frame frame)
    {
        if (_filter is not null)
        {
            foreach (Frame filtered in _filter.Process(frame))
            {
                using (filtered)
                {
                    EncodeFrame(filtered);
                }
            }

            return;
        }

        EncodeFrame(frame);
    }

    private void EncodeFrame(Frame frame)
    {
        Frame target = frame;
        bool scaled = false;

        if (frame.Width != _targetWidth || frame.Height != _targetHeight || frame.PixelFormat != _encoder.PixelFormat)
        {
            _scaler ??= VideoScaler.Create(frame.Width, frame.Height, frame.PixelFormat,
                _targetWidth, _targetHeight, _encoder.PixelFormat);

            target = _scaler.Convert(frame);
            scaled = true;
            target.TimeBase = _encoder.TimeBase;
        }

        try
        {
            _encoder.Encode(target, WritePacket);
            FramesEncoded++;
        }
        finally
        {
            if (scaled)
            {
                target.Dispose();
            }
        }
    }

    private void WritePacket(Packet packet)
        => _sink.WritePacket(_output, packet);

    public void Flush()
    {
        _decoder.Drain(ProcessFrame);

        if (_filter is not null)
        {
            _filter.SendFrame(null);
            while (true)
            {
                Frame? remainder = _filter.ReceiveFrame();
                if (remainder is null)
                {
                    break;
                }

                using (remainder)
                {
                    EncodeFrame(remainder);
                }
            }
        }

        _encoder.Flush(WritePacket);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _scaler?.Dispose();
        _filter?.Dispose();
        _encoder.Dispose();
        _decoder.Dispose();
    }
}

/// <summary>Audio stage of a transcode: decoder → resampler → encoder.</summary>
internal sealed class AudioPipeline : IDisposable
{
    private readonly Decoder _decoder;
    private readonly IPacketSink _sink;
    private readonly MuxerStream _output;
    private readonly AudioEncoder _encoder;
    private readonly MediaStreamInfo _stream;
    private AudioResampler? _resampler;
    private bool _disposed;

    public AudioPipeline(MediaStreamInfo stream, TranscodeOptions options, IPacketSink sink)
    {
        _sink = sink;
        _stream = stream;
        _decoder = Decoder.Create(stream, new DecoderOptions { ThreadCount = options.ThreadCount });

        int sampleRate = options.AudioSampleRate ?? (stream.SampleRate > 0 ? stream.SampleRate : 48_000);
        AVChannelLayout layout = options.AudioChannels is int forcedChannels && forcedChannels > 0
            ? AVChannelLayout.Default(forcedChannels)
            : stream.ChannelLayout.nb_channels > 0
                ? stream.ChannelLayout
                : AVChannelLayout.Default(2);

        _encoder = AudioEncoder.Create(new AudioEncoderOptions
        {
            CodecName = options.AudioCodec ?? "aac",
            SampleRate = sampleRate,
            ChannelLayout = layout,
            SampleFormat = options.AudioSampleFormat ?? AVSampleFormat.FLTP,
            BitRate = options.AudioBitRate ?? 128_000,
        });

        _output = sink.AddAudioStream(_encoder);
    }

    public long PacketsEncoded { get; private set; }

    public void Push(Packet packet)
    {
        _decoder.Decode(packet, ProcessFrame);
    }

    private void ProcessFrame(Frame frame)
    {
        Frame target = frame;
        bool converted = false;

        if (frame.SampleRate != _encoder.SampleRate
            || frame.SampleFormat != _encoder.SampleFormat
            || frame.ChannelCount != _encoder.ChannelCount)
        {
            _resampler ??= AudioResampler.Create(
                frame.SampleRate, frame.SampleFormat, frame.ChannelLayout,
                _encoder.SampleRate, _encoder.SampleFormat, _encoder.ChannelLayout);

            target = _resampler.Convert(frame);
            converted = true;
        }

        try
        {
            if (target.SampleCount > 0)
            {
                _encoder.Encode(target, WritePacket);
            }
        }
        finally
        {
            if (converted)
            {
                target.Dispose();
            }
        }
    }

    private void WritePacket(Packet packet)
    {
        _sink.WritePacket(_output, packet);
        PacketsEncoded++;
    }

    public void Flush()
    {
        _decoder.Drain(ProcessFrame);

        if (_resampler is not null)
        {
            while (true)
            {
                Frame? tail = _resampler.Drain();
                if (tail is null)
                {
                    break;
                }

                using (tail)
                {
                    _encoder.Encode(tail, WritePacket);
                }
            }
        }

        _encoder.Flush(WritePacket);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _resampler?.Dispose();
        _encoder.Dispose();
        _decoder.Dispose();
    }
}

/// <summary>
/// Runs many independent transcodes in parallel.
/// </summary>
/// <remarks>
/// This is the correct way to use multiple cores: FFmpeg contexts are not thread safe, so parallelism comes from
/// independent pipelines, not from sharing one. Each job gets its own demuxer, decoder, encoder and muxer; the
/// only shared state is the <see cref="SemaphoreSlim"/> that caps concurrency.
/// </remarks>
public static class BatchTranscoder
{
    /// <summary>Transcodes independent inputs in parallel.</summary>
    /// <param name="jobs">Input/output pairs.</param>
    /// <param name="options">Options applied to every job (use a fresh copy per job if they differ).</param>
    /// <param name="maxDegreeOfParallelism">How many files to process at once (default: processor count).</param>
    /// <param name="onCompleted">Called for each finished job.</param>
    /// <param name="cancellationToken">Cancels the batch.</param>
    public static async Task<IReadOnlyList<TranscodeResult>> RunAsync(
        IEnumerable<(string Input, string Output)> jobs,
        TranscodeOptions? options = null,
        int maxDegreeOfParallelism = 0,
        Action<TranscodeResult>? onCompleted = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        if (maxDegreeOfParallelism <= 0)
        {
            maxDegreeOfParallelism = Environment.ProcessorCount;
        }

        var results = new List<TranscodeResult>();
        var gate = new SemaphoreSlim(maxDegreeOfParallelism);
        var resultLock = new object();

        var tasks = new List<Task>();
        foreach ((string input, string output) in jobs)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

            tasks.Add(Task.Run(() =>
            {
                try
                {
                    TranscodeOptions perJob = options is null
                        ? new TranscodeOptions { CancellationToken = cancellationToken }
                        : new TranscodeOptions
                        {
                            VideoCodec = options.VideoCodec,
                            AudioCodec = options.AudioCodec,
                            Width = options.Width,
                            Height = options.Height,
                            VideoBitRate = options.VideoBitRate,
                            AudioBitRate = options.AudioBitRate,
                            Crf = options.Crf,
                            Preset = options.Preset,
                            Tune = options.Tune,
                            VideoProfile = options.VideoProfile,
                            VideoLevel = options.VideoLevel,
                            VideoMaxRate = options.VideoMaxRate,
                            VideoBufferSize = options.VideoBufferSize,
                            VideoGopSize = options.VideoGopSize,
                            KeyframeMin = options.KeyframeMin,
                            AspectRatio = options.AspectRatio,
                            VideoPixelFormat = options.VideoPixelFormat,
                            FrameRate = options.FrameRate,
                            Filter = options.Filter,
                            Format = options.Format,
                            ThreadCount = options.ThreadCount,
                            CancellationToken = cancellationToken,
                        };

                    TranscodeResult result = Transcoder.Transcode(input, output, perJob);
                    lock (resultLock)
                    {
                        results.Add(result);
                    }

                    onCompleted?.Invoke(result);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        lock (resultLock)
        {
            return results.ToArray();
        }
    }
}
