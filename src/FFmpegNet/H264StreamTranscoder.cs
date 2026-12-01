using FFmpegNet.Interop;

namespace FFmpegNet;

/// <summary>
/// Settings for <see cref="H264StreamTranscoder"/>. The defaults reproduce this ffmpeg command line:
/// <code>
/// ffmpeg -i 演示.mp4 -vcodec h264 -r 25 -vf scale=360:640 -aspect 9:16 -maxrate 700k -profile:v baseline
///        -level:v 3.0 -g 25 -keyint_min 30 -y -max_muxing_queue_size 2000 -bufsize 800k
///        -pix_fmt yuv420p 360_640.264
/// </code>
/// </summary>
/// <remarks>
/// <para>
/// <c>-vcodec h264</c> names the codec, not the encoder: FFmpeg resolves it to the default H.264 encoder
/// (<c>libx264</c> in a GPL build), which is what <see cref="Encoder"/> defaults to here.
/// </para>
/// <para>
/// <c>-maxrate</c> only caps the VBV/HRD buffer. The average bit rate stays at the encoder default
/// (200 kbit/s for libx264) unless <see cref="BitRate"/> is set, exactly like the ffmpeg command line.
/// </para>
/// <para>
/// <c>-max_muxing_queue_size</c> only affects the interleaving queue of multi-stream output; a raw H.264
/// elementary stream has a single track, so there is nothing to tune. <c>-y</c> is meaningless for a fresh
/// <see cref="MemoryStream"/>.
/// </para>
/// </remarks>
public sealed class H264StreamOptions
{
    /// <summary>Output width in pixels. Default 360.</summary>
    public int Width { get; set; } = 360;

    /// <summary>Output height in pixels. Default 640 (portrait 9:16).</summary>
    public int Height { get; set; } = 640;

    /// <summary>Output frame rate (<c>-r</c>); the <c>fps</c> filter drops/duplicates frames. Default 25.</summary>
    public int FrameRate { get; set; } = 25;

    /// <summary>
    /// Display aspect ratio (<c>-aspect</c>). The encoder stores the derived sample aspect ratio; 9:16 on a
    /// 360x640 frame gives SAR 1:1. Set to <c>default</c> to leave the aspect ratio alone.
    /// </summary>
    public AVRational AspectRatio { get; set; } = new(9, 16);

    /// <summary>Maximum bit rate in bit/s (<c>-maxrate</c>). Default 700000.</summary>
    public long MaxRate { get; set; } = 700_000;

    /// <summary>VBV/HRD buffer size in bits (<c>-bufsize</c>). Default 800000.</summary>
    public long BufferSize { get; set; } = 800_000;

    /// <summary>H.264 profile (<c>-profile:v</c>). Default <c>baseline</c> (constrained baseline for level 3.0).</summary>
    public string Profile { get; set; } = "baseline";

    /// <summary>H.264 level id (<c>-level:v</c>). Default 30 = level 3.0.</summary>
    public int Level { get; set; } = 30;

    /// <summary>GOP size in frames (<c>-g</c>). Default 25 (one IDR per second at 25 fps).</summary>
    public int GopSize { get; set; } = 25;

    /// <summary>Minimum distance between IDR frames (<c>-keyint_min</c>). Default 30.</summary>
    public int KeyframeMin { get; set; } = 30;

    /// <summary>Pixel format (<c>-pix_fmt</c>). Default <see cref="AVPixelFormat.YUV420P"/>.</summary>
    public AVPixelFormat PixelFormat { get; set; } = AVPixelFormat.YUV420P;

    /// <summary>Encoder implementation. Default <c>libx264</c>.</summary>
    public string Encoder { get; set; } = "libx264";

    /// <summary>Encoder preset (null = x264's <c>medium</c>, the ffmpeg default).</summary>
    public string? Preset { get; set; }

    /// <summary>Encoder tune (null = none).</summary>
    public string? Tune { get; set; }

    /// <summary>Average bit rate in bit/s; null keeps the encoder default (200 kbit/s for libx264).</summary>
    public long? BitRate { get; set; }

    /// <summary>Threads per encoder context (0 = FFmpeg default).</summary>
    public int ThreadCount { get; set; }

    /// <summary>Cancels the transcode.</summary>
    public CancellationToken CancellationToken { get; set; }
}

/// <summary>What <see cref="H264StreamTranscoder"/> produced.</summary>
public sealed class H264StreamResult
{
    /// <summary>Number of encoded video frames.</summary>
    public long VideoFrames { get; init; }

    /// <summary>Size of the produced Annex B stream in bytes.</summary>
    public long OutputBytes { get; init; }

    /// <summary>Input duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Wall clock time spent.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>Average bit rate of the produced stream in bit/s.</summary>
    public double AverageBitRate => Duration.TotalSeconds > 0 ? OutputBytes * 8 / Duration.TotalSeconds : 0;

    /// <inheritdoc />
    public override string ToString()
        => $"{VideoFrames} frames, {OutputBytes / 1024.0:F0} KB, {Duration.TotalSeconds:F2}s, " +
           $"{AverageBitRate / 1000:F0} kbit/s avg, {Elapsed.TotalMilliseconds:F0} ms";
}

/// <summary>
/// Converts an in-memory MP4 (or any other container) into a raw H.264 Annex B elementary stream, without a
/// temporary file.
/// </summary>
/// <remarks>
/// <para>
/// The output is what <c>ffmpeg ... out.264</c> produces: start-code separated NAL units with SPS/PPS in-band
/// (no container, no timestamps). That is the format expected by many devices, GB28181/RTSP packetisers and
/// hardware decoders.
/// </para>
/// <para>
/// The input stream must be seekable (MP4 keeps its <c>moov</c> index at the end). ASP.NET Core's
/// <c>IFormFile.OpenReadStream()</c> and <see cref="MemoryStream"/> qualify; a network body does not — copy it
/// into a <see cref="MemoryStream"/> first.
/// </para>
/// </remarks>
public static class H264StreamTranscoder
{
    /// <summary>Transcodes a container stream into a raw H.264 Annex B stream.</summary>
    /// <param name="input">Seekable input container (e.g. an MP4 upload).</param>
    /// <param name="output">Destination stream; not disposed by this method.</param>
    /// <param name="options">Conversion settings (defaults match the ffmpeg command line above).</param>
    /// <param name="progress">Optional progress in the range 0..1.</param>
    public static H264StreamResult Transcode(
        Stream input, Stream output, H264StreamOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        options ??= new H264StreamOptions();

        var transcode = new TranscodeOptions
        {
            VideoCodec = options.Encoder,
            AudioCodec = null, // raw .264 has no audio track
            Width = options.Width,
            Height = options.Height,
            FrameRate = options.FrameRate,
            AspectRatio = options.AspectRatio.den > 0 ? options.AspectRatio : null,
            VideoMaxRate = options.MaxRate > 0 ? options.MaxRate : null,
            VideoBufferSize = options.BufferSize > 0 ? options.BufferSize : null,
            VideoProfile = options.Profile,
            VideoLevel = options.Level > 0 ? options.Level : null,
            VideoGopSize = options.GopSize > 0 ? options.GopSize : null,
            KeyframeMin = options.KeyframeMin > 0 ? options.KeyframeMin : null,
            VideoPixelFormat = options.PixelFormat,
            VideoBitRate = options.BitRate,
            Preset = options.Preset,
            Tune = options.Tune,
            ThreadCount = options.ThreadCount,
            Format = "h264",
            CancellationToken = options.CancellationToken,
        };

        TranscodeResult result = Transcoder.Transcode(input, output, transcode, progress);

        return new H264StreamResult
        {
            VideoFrames = result.VideoFrames,
            OutputBytes = result.OutputBytes,
            Duration = result.Duration,
            Elapsed = result.Elapsed,
        };
    }

    /// <summary>
    /// Transcodes an in-memory container into a new <see cref="MemoryStream"/> holding raw H.264 Annex B.
    /// </summary>
    /// <param name="input">Seekable input container (e.g. an MP4 upload).</param>
    /// <param name="options">Conversion settings (defaults match the ffmpeg command line above).</param>
    /// <param name="progress">Optional progress in the range 0..1.</param>
    /// <returns>
    /// A <see cref="MemoryStream"/> positioned at 0, ready to be read, copied to a socket or returned from an
    /// action. The caller owns and disposes it.
    /// </returns>
    public static MemoryStream ToMemoryStream(
        Stream input, H264StreamOptions? options = null, IProgress<double>? progress = null)
    {
        var output = new MemoryStream();
        try
        {
            Transcode(input, output, options, progress);
            output.Position = 0;
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }
}
