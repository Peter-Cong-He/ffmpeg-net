using FFmpegNet.Interop;

namespace FFmpegNet.DirectoryToH264;

/// <summary>Settings for <see cref="H264DirectoryConverter.Convert"/>.</summary>
public sealed class H264ConversionOptions
{
    /// <summary>Output width. Null keeps the source width.</summary>
    public int? Width { get; set; }

    /// <summary>Output height. Null keeps the source height.</summary>
    public int? Height { get; set; }

    /// <summary>Output frame rate. Null uses the source frame rate rounded to a whole number.</summary>
    public int? FrameRate { get; set; }

    /// <summary>x264 constant rate factor (0-51; lower means better quality). Default 23.</summary>
    public int Crf { get; set; } = 23;

    /// <summary>x264 speed preset. Default <c>veryfast</c>.</summary>
    public string Preset { get; set; } = "veryfast";

    /// <summary>Optional x264 tune, for example <c>zerolatency</c>.</summary>
    public string? Tune { get; set; }
}

/// <summary>
/// One MP4 that was converted into a raw H.264 Annex B elementary stream held in a
/// <see cref="MemoryStream"/>.
/// </summary>
/// <remarks>
/// The caller owns the stream: dispose this object (or <see cref="H264"/>) when the bytes have been consumed.
/// Nothing is written to disk by the conversion.
/// </remarks>
public sealed class ConvertedVideo : IDisposable
{
    /// <summary>Full path of the MP4 that was read.</summary>
    public required string SourcePath { get; init; }

    /// <summary>What probing found in the source file.</summary>
    public required MediaInfo SourceInfo { get; init; }

    /// <summary>The source video stream (never null; files without video are rejected).</summary>
    public required MediaStreamInfo SourceVideo { get; init; }

    /// <summary>Raw H.264 Annex B data, positioned at 0 and ready to be read.</summary>
    public required MemoryStream H264 { get; init; }

    /// <summary>Frame count, duration and timing of the conversion.</summary>
    public required TranscodeResult Stats { get; init; }

    /// <summary>Number of bytes in <see cref="H264"/>.</summary>
    public long Length => H264.Length;

    /// <inheritdoc />
    public void Dispose() => H264.Dispose();
}

/// <summary>
/// Converts MP4 files from a directory into raw H.264 Annex B streams that live only in memory.
/// </summary>
/// <remarks>
/// <para>
/// This is the "files arrive on disk, bytes must be uploaded/streamed from memory" shape: the input is a
/// <see cref="FileStream"/>, the output is a <see cref="MemoryStream"/>, and FFmpeg reads and writes both
/// through custom <c>AVIOContext</c> callbacks. No temporary file is involved.
/// </para>
/// <para>
/// The output is what <c>ffmpeg -i in.mp4 -an -c:v libx264 -f h264 out.264</c> produces: start-code separated
/// NAL units with SPS/PPS in-band. It is not an MP4: there is no container and no audio track. If you need an
/// MP4 instead, set <see cref="TranscodeOptions.Format"/> to <c>mp4</c>.
/// </para>
/// </remarks>
public static class H264DirectoryConverter
{
    /// <summary>Finds the MP4 files in a directory.</summary>
    /// <param name="directory">Directory to scan.</param>
    /// <param name="recursive">Also scan subdirectories.</param>
    /// <returns>Full paths, sorted case-insensitively.</returns>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    public static IReadOnlyList<string> FindMp4Files(string directory, bool recursive = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException("Input directory does not exist: " + directory);
        }

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
        };

        // Enumerate all names instead of "*.mp4": the filter is case-insensitive on every platform, so
        // ".MP4" is picked up as well (Windows globs already are, Linux globs are not).
        return Directory.EnumerateFiles(directory, "*", enumerationOptions)
            .Where(path => path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Converts one MP4 file into a raw H.264 Annex B stream in a <see cref="MemoryStream"/>.</summary>
    /// <param name="path">MP4 file to read. It must contain a video stream.</param>
    /// <param name="options">Conversion settings; null uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the transcoding loop.</param>
    /// <returns>The converted stream and its statistics. The caller disposes it.</returns>
    /// <exception cref="InvalidDataException">The file has no video stream.</exception>
    /// <exception cref="FFmpegException">FFmpeg failed to demux, decode, encode or mux.</exception>
    public static ConvertedVideo Convert(
        string path,
        H264ConversionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        options ??= new H264ConversionOptions();
        Validate(options);

        MediaInfo sourceInfo = MediaInfo.Probe(path);
        MediaStreamInfo sourceVideo = sourceInfo.Video
            ?? throw new InvalidDataException($"No video stream found in '{path}'.");

        (int width, int height) = ResolveSize(sourceVideo, options);
        int frameRate = ResolveFrameRate(sourceVideo, options);

        // This is the destination the whole pipeline writes into. It stays in memory and is returned to the
        // caller; if anything below throws, it is disposed here so a failed file cannot leak the buffer.
        var h264 = new MemoryStream();

        try
        {
            using FileStream input = File.OpenRead(path);

            var transcodeOptions = new TranscodeOptions
            {
                VideoCodec = "libx264",

                // A raw .264 elementary stream cannot carry audio, exactly like `ffmpeg ... -an out.264`.
                AudioCodec = null,

                // Required for Stream output: there is no file extension from which to infer the container.
                Format = "h264",

                Width = width,
                Height = height,
                FrameRate = frameRate,
                Crf = options.Crf,
                Preset = options.Preset,
                Tune = options.Tune,
                VideoPixelFormat = AVPixelFormat.YUV420P,
                CancellationToken = cancellationToken,
            };

            TranscodeResult stats = Transcoder.Transcode(input, h264, transcodeOptions);

            // Rewind so the caller can read the stream immediately, without knowing that the muxer left the
            // position at the end.
            h264.Position = 0;

            return new ConvertedVideo
            {
                SourcePath = Path.GetFullPath(path),
                SourceInfo = sourceInfo,
                SourceVideo = sourceVideo,
                H264 = h264,
                Stats = stats,
            };
        }
        catch
        {
            h264.Dispose();
            throw;
        }
    }

    /// <summary>Probes a converted H.264 stream without disturbing its current position.</summary>
    /// <param name="h264">Stream returned by <see cref="Convert"/>.</param>
    public static MediaInfo ProbeOutput(MemoryStream h264)
    {
        ArgumentNullException.ThrowIfNull(h264);

        long position = h264.Position;
        try
        {
            h264.Position = 0;
            return MediaInfo.Probe(h264);
        }
        finally
        {
            h264.Position = position;
        }
    }

    private static void Validate(H264ConversionOptions options)
    {
        if (options.Width is < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options.Width), "Width must be at least 2.");
        }

        if (options.Height is < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options.Height), "Height must be at least 2.");
        }

        if (options.FrameRate is < 1 or > 240)
        {
            throw new ArgumentOutOfRangeException(nameof(options.FrameRate), "FrameRate must be between 1 and 240.");
        }

        if (options.Crf is < 0 or > 51)
        {
            throw new ArgumentOutOfRangeException(nameof(options.Crf), "Crf must be between 0 and 51.");
        }

        if (string.IsNullOrWhiteSpace(options.Preset))
        {
            throw new ArgumentException("Preset cannot be empty.", nameof(options.Preset));
        }
    }

    private static (int Width, int Height) ResolveSize(MediaStreamInfo video, H264ConversionOptions options)
    {
        int width = options.Width ?? video.Width;
        int height = options.Height ?? video.Height;

        // 4:2:0 chroma is subsampled by two in both directions, so both dimensions must be even. The source
        // is usually already even; explicit odd values from the command line are rounded down.
        width &= ~1;
        height &= ~1;

        if (width < 2 || height < 2)
        {
            throw new InvalidOperationException(
                $"Cannot encode a {width}x{height} frame; check the --width/--height options.");
        }

        return (width, height);
    }

    private static int ResolveFrameRate(MediaStreamInfo video, H264ConversionOptions options)
    {
        if (options.FrameRate is int requested)
        {
            return requested;
        }

        double sourceRate = video.FrameRate.ToDouble();
        if (sourceRate <= 0 || double.IsNaN(sourceRate) || double.IsInfinity(sourceRate))
        {
            return 25;
        }

        return Math.Clamp((int)Math.Round(sourceRate), 1, 240);
    }
}
