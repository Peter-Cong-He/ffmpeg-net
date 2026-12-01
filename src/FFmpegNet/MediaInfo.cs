using System.Globalization;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>Describes one stream inside a media file.</summary>
public sealed class MediaStreamInfo
{
    /// <summary>Stream index in the container.</summary>
    public required int Index { get; init; }

    /// <summary>Media type (video, audio, subtitle, ...).</summary>
    public required AVMediaType Type { get; init; }

    /// <summary>Codec identifier (<c>AV_CODEC_ID_*</c>).</summary>
    public required AVCodecID CodecId { get; init; }

    /// <summary>Codec name such as <c>h264</c> or <c>aac</c>.</summary>
    public required string CodecName { get; init; }

    /// <summary>Container time base for this stream's timestamps.</summary>
    public required AVRational TimeBase { get; init; }

    /// <summary>Video width in pixels (0 for audio).</summary>
    public int Width { get; init; }

    /// <summary>Video height in pixels (0 for audio).</summary>
    public int Height { get; init; }

    /// <summary>Pixel format (video only).</summary>
    public AVPixelFormat PixelFormat { get; init; }

    /// <summary>Audio sample rate in Hz (0 for video).</summary>
    public int SampleRate { get; init; }

    /// <summary>Audio channel layout (audio only).</summary>
    public AVChannelLayout ChannelLayout { get; init; }

    /// <summary>Audio sample format (audio only).</summary>
    public AVSampleFormat SampleFormat { get; init; }

    /// <summary>Average frame rate (video) or 0/0 when unknown.</summary>
    public AVRational FrameRate { get; init; }

    /// <summary>Sample aspect ratio (video), 0/1 when unspecified.</summary>
    public AVRational SampleAspectRatio { get; init; }

    /// <summary>Codec profile id (<c>AV_PROFILE_*</c>, e.g. 66 = H.264 Baseline); 0 when unknown.</summary>
    public int Profile { get; init; }

    /// <summary>Codec level id (e.g. 30 = H.264 level 3.0); 0 when unknown.</summary>
    public int Level { get; init; }

    /// <summary>Declared bit rate in bit/s, or 0 when unknown.</summary>
    public long BitRate { get; init; }

    /// <summary>Stream duration, or null when the container does not store one.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Frame count when the container stores it, otherwise 0.</summary>
    public long FrameCount { get; init; }

    /// <summary>Stream metadata (language, title, ...).</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>Codec configuration record (SPS/PPS, AudioSpecificConfig, ...) as stored in the container.</summary>
    /// <remarks>
    /// A decoder cannot be opened for formats like H.264-in-MP4 without this blob: the container keeps the
    /// parameter sets out of band instead of in the bitstream. It is copied out while probing so that a
    /// <see cref="Decoder"/> can be created after the file has been closed.
    /// </remarks>
    public byte[]? Extradata { get; init; }

    /// <summary>Short language code from metadata, if present.</summary>
    public string? Language => Metadata.TryGetValue("language", out string? value) ? value : null;

    /// <inheritdoc />
    public override string ToString()
        => Type switch
        {
            AVMediaType.VIDEO => string.Create(
                CultureInfo.InvariantCulture,
                $"#{Index} video {CodecName} {Width}x{Height} {PixelFormat} {FrameRate} fps @{TimeBase}"),
            AVMediaType.AUDIO => string.Create(
                CultureInfo.InvariantCulture,
                $"#{Index} audio {CodecName} {SampleRate} Hz {ChannelLayout.Describe()} {SampleFormat}"),
            _ => $"#{Index} {Type} {CodecName}",
        };
}

/// <summary>Everything a probe (<see cref="MediaInfo.Probe(string, DemuxOptions)"/>) learned about a file.</summary>
public sealed class MediaInfo
{
    /// <summary>Input path or URL.</summary>
    public required string Path { get; init; }

    /// <summary>Container short name, e.g. <c>mov,mp4,m4a,3gp,3g2,mj2</c>.</summary>
    public required string FormatName { get; init; }

    /// <summary>Container long name, e.g. <c>QuickTime / MOV</c>.</summary>
    public required string FormatLongName { get; init; }

    /// <summary>Total duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Overall bit rate in bit/s.</summary>
    public long BitRate { get; init; }

    /// <summary>Container metadata.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>All streams in container order.</summary>
    public required IReadOnlyList<MediaStreamInfo> Streams { get; init; }

    /// <summary>The "best" video stream, if any.</summary>
    public MediaStreamInfo? Video { get; init; }

    /// <summary>The "best" audio stream, if any.</summary>
    public MediaStreamInfo? Audio { get; init; }

    /// <summary>
    /// Opens the file just long enough to read its headers and stream parameters, then closes it.
    /// </summary>
    /// <param name="path">File path or URL understood by FFmpeg.</param>
    /// <param name="options">Optional demuxer options (timeouts, protocol options, ...).</param>
    public static MediaInfo Probe(string path, DemuxOptions? options = null)
    {
        using var demuxer = Demuxer.Open(path, options);
        return demuxer.Info;
    }

    /// <summary>
    /// Opens a container that lives in a managed <see cref="Stream"/> just long enough to read its headers and
    /// stream parameters, then closes it. The stream is not disposed and its position advances.
    /// </summary>
    /// <param name="stream">Seekable stream positioned at the first byte of the container.</param>
    /// <param name="options">Optional demuxer options.</param>
    public static MediaInfo Probe(Stream stream, DemuxOptions? options = null)
    {
        using var demuxer = Demuxer.Open(stream, options);
        return demuxer.Info;
    }

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Path}: {FormatLongName} {Duration.TotalSeconds:F2}s, {Streams.Count} stream(s)");
}
