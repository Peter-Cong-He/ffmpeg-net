using System.Globalization;
using FFmpegNet.Interop;

namespace FFmpegNet;

/// <summary>Options for <see cref="SdpRtpPublisher"/>.</summary>
public sealed class SdpPublishOptions
{
    /// <summary>
    /// Overrides the destination address from the SDP's <c>c=</c> line. Required when the SDP says
    /// <c>0.0.0.0</c>/<c>::</c> (common in answers, meaning "send back to me") and you know the peer address.
    /// </summary>
    public string? RemoteHost { get; set; }

    /// <summary>Which sections to send. Default <see cref="SdpMediaKind.Both"/> (whatever the SDP offers).</summary>
    public SdpMediaKind Media { get; set; } = SdpMediaKind.Both;

    /// <summary>Pace packets to wall clock time. Default true; keep it on for live RTP.</summary>
    public bool Pace { get; set; } = true;

    /// <summary>Maximum RTP payload per packet. Default 1316 (MTU 1500 minus IP/UDP/RTP headers).</summary>
    public int PayloadSize { get; set; } = 1316;

    /// <summary>Video bit rate; null lets the encoder decide (H.264 defaults to 2.5 Mbit/s).</summary>
    public long? VideoBitRate { get; set; } = 2_500_000;

    /// <summary>Audio bit rate; ignored for PCMU/PCMA (fixed 64 kbit/s).</summary>
    public long? AudioBitRate { get; set; } = 128_000;

    /// <summary>Optional output size; the SDP cannot express this, so it stays a local decision.</summary>
    public int? Width { get; set; }

    /// <summary>Optional output height.</summary>
    public int? Height { get; set; }

    /// <summary>Optional output frame rate.</summary>
    public int? FrameRate { get; set; }

    /// <summary>x264/x265 CRF; null uses the bit rate instead.</summary>
    public int? Crf { get; set; }

    /// <summary>Encoder preset; <c>veryfast</c> is a good live default.</summary>
    public string? Preset { get; set; } = "veryfast";

    /// <summary>Encoder tune; <c>zerolatency</c> is a good live default.</summary>
    public string? Tune { get; set; } = "zerolatency";

    /// <summary>Threads per codec context (0 = FFmpeg default).</summary>
    public int ThreadCount { get; set; }

    /// <summary>Abort when no packet was written for this long.</summary>
    public TimeSpan? SendTimeout { get; set; }

    /// <summary>Reopen the RTP output after a failed write. Default true.</summary>
    public bool Reconnect { get; set; } = true;

    /// <summary>Extra protocol AVOptions for the RTP muxer (e.g. <c>localaddr</c>).</summary>
    public Dictionary<string, string>? ProtocolOptions { get; set; }

    /// <summary>Cancels the publish loop.</summary>
    public CancellationToken CancellationToken { get; set; }
}

/// <summary>What <see cref="SdpRtpPublisher"/> did: the parsed SDP, the chosen sections and the result.</summary>
public sealed class SdpPublishResult
{
    /// <summary>The parsed offer/answer.</summary>
    public required SdpDocument Sdp { get; init; }

    /// <summary>The video section that was sent, or null.</summary>
    public SdpMediaDescription? Video { get; init; }

    /// <summary>The audio section that was sent, or null.</summary>
    public SdpMediaDescription? Audio { get; init; }

    /// <summary>Underlying publish result (frame counts, generated SDP, reconnects).</summary>
    public required RtpPublishResult Rtp { get; init; }

    /// <summary>Non-fatal observations: unsupported encodings, packetization-mode mismatch, ...</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <inheritdoc />
    public override string ToString()
    {
        string video = Video is null ? "no video" : $"video pt={Video.PayloadType} {Video.EncodingName}";
        string audio = Audio is null ? "no audio" : $"audio pt={Audio.PayloadType} {Audio.EncodingName}";
        return $"{video}, {audio}, {Rtp.VideoFrames} frames, {Rtp.AudioPackets} audio packets";
    }
}

/// <summary>
/// Sends audio and/or video to the destination described by a peer's SDP: it transcodes the input to the codec
/// and payload type the SDP asks for, then pushes RTP with that exact payload type.
/// </summary>
/// <remarks>
/// <para>
/// Typical flow: signalling exchanges SDP (offer/answer, WebRTC-style or SIP/RTSP-style), the server hands you
/// its SDP, and you push your media to the address/port/payload it advertised.
/// </para>
/// <para>
/// What the SDP controls: destination address (<c>c=</c>), ports (<c>m=</c>), payload type and codec
/// (<c>a=rtpmap</c>), H.264 profile/level (<c>profile-level-id</c>), audio sample rate and channels.
/// What it does not control: resolution, frame rate, bit rate 鈥?those stay local (<see cref="SdpPublishOptions"/>),
/// because SDP only describes how the stream is packetized, not how it is encoded.
/// </para>
/// <para>
/// Only the first sendable section of each kind is used. Encodings this build cannot produce are reported in
/// <see cref="SdpPublishResult.Warnings"/> together with the supported list.
/// </para>
/// </remarks>
public static class SdpRtpPublisher
{
    /// <summary>Transcodes <paramref name="input"/> and pushes it to the peer described by <paramref name="sdp"/>.</summary>
    /// <param name="input">Input path/URL; anything <see cref="Demuxer"/> can open.</param>
    /// <param name="sdp">The peer's SDP text.</param>
    /// <param name="options">Local encoding choices and overrides.</param>
    /// <param name="progress">Optional progress in the range 0..1.</param>
    public static SdpPublishResult Publish(
        string input, string sdp, SdpPublishOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        SdpDocument document = SdpDocument.Parse(sdp);
        SdpPlan plan = SdpPlan.Create(document, options ?? new SdpPublishOptions());

        RtpPublishResult result = RtpPublisher.Publish(input, plan.ToRtpOptions(), progress);
        return plan.Wrap(result);
    }

    /// <summary>Transcodes an in-memory container and pushes it to the peer described by <paramref name="sdp"/>.</summary>
    public static SdpPublishResult Publish(
        Stream input, string sdp, SdpPublishOptions? options = null, IProgress<double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        SdpDocument document = SdpDocument.Parse(sdp);
        SdpPlan plan = SdpPlan.Create(document, options ?? new SdpPublishOptions());

        RtpPublishResult result = RtpPublisher.Publish(input, plan.ToRtpOptions(), progress);
        return plan.Wrap(result);
    }

    /// <summary>Parses <paramref name="sdp"/> and reports what would be sent, without pushing anything.</summary>
    public static SdpPlan Inspect(string sdp, SdpPublishOptions? options = null)
    {
        SdpDocument document = SdpDocument.Parse(sdp);
        return SdpPlan.Create(document, options ?? new SdpPublishOptions());
    }
}

/// <summary>The concrete sending plan derived from an SDP (codecs, payload types, destination).</summary>
public sealed class SdpPlan
{
    private SdpPlan(
        SdpDocument document,
        SdpMediaDescription? video,
        SdpMediaDescription? audio,
        string host,
        RtpOptions rtpOptions,
        IReadOnlyList<string> warnings)
    {
        Document = document;
        Video = video;
        Audio = audio;
        Host = host;
        RtpOptions = rtpOptions;
        Warnings = warnings;
    }

    /// <summary>Parsed SDP.</summary>
    public SdpDocument Document { get; }

    /// <summary>Video section to send, or null.</summary>
    public SdpMediaDescription? Video { get; }

    /// <summary>Audio section to send, or null.</summary>
    public SdpMediaDescription? Audio { get; }

    /// <summary>Resolved destination address.</summary>
    public string Host { get; }

    /// <summary>The RTP options this plan maps to (useful for inspection and tests).</summary>
    public RtpOptions RtpOptions { get; }

    /// <summary>Non-fatal observations.</summary>
    public IReadOnlyList<string> Warnings { get; }

    internal SdpPublishResult Wrap(RtpPublishResult result) => new()
    {
        Sdp = Document,
        Video = Video,
        Audio = Audio,
        Rtp = result,
        Warnings = Warnings,
    };

    internal RtpOptions ToRtpOptions() => RtpOptions;

    internal static SdpPlan Create(SdpDocument document, SdpPublishOptions options)
    {
        var warnings = new List<string>();

        SdpMediaDescription? video = options.Media.HasFlag(SdpMediaKind.Video)
            ? document.Media.FirstOrDefault(m => m.IsVideo && m.CanSend)
            : null;

        SdpMediaDescription? audio = options.Media.HasFlag(SdpMediaKind.Audio)
            ? document.Media.FirstOrDefault(m => m.IsAudio && m.CanSend)
            : null;

        if (video is null && audio is null)
        {
            throw new InvalidOperationException(
                "The SDP offers no sendable audio/video section for the requested media kinds. " +
                "Sections found: " + string.Join("; ", document.Media.Select(m => m.ToString())) +
                ". Supported encodings: " + string.Join(", ", SdpCodecMap.SupportedEncodings) + ".");
        }

        if (video is null && options.Media.HasFlag(SdpMediaKind.Video) && document.Media.Any(m => m.IsVideo))
        {
            warnings.Add("No sendable video section: the offered video payloads are unsupported, rejected (port 0) " +
                         "or the section is sendonly/inactive.");
        }

        if (audio is null && options.Media.HasFlag(SdpMediaKind.Audio) && document.Media.Any(m => m.IsAudio))
        {
            warnings.Add("No sendable audio section: the offered audio payloads are unsupported, rejected (port 0) " +
                         "or the section is sendonly/inactive.");
        }

        string host = ResolveHost(document, video ?? audio, options);
        var rtp = new RtpOptions
        {
            Host = host,
            VideoPort = video?.Port ?? 5004,
            AudioPort = audio?.Port ?? 5006,
            PayloadType = video?.PayloadType,
            AudioPayloadType = audio?.PayloadType,
            VideoCodec = video is null ? null : SdpCodecMap.TryGetEncoder(video.EncodingName, out string venc, out _) ? venc : null,
            AudioCodec = audio is null ? null : SdpCodecMap.TryGetEncoder(audio.EncodingName, out string aenc, out _) ? aenc : null,
            Pace = options.Pace,
            PayloadSize = options.PayloadSize,
            VideoBitRate = options.VideoBitRate,
            AudioBitRate = options.AudioBitRate,
            Width = options.Width,
            Height = options.Height,
            FrameRate = options.FrameRate,
            Crf = options.Crf,
            Preset = options.Preset,
            Tune = options.Tune,
            ThreadCount = options.ThreadCount,
            SendTimeout = options.SendTimeout,
            Reconnect = options.Reconnect,
            ProtocolOptions = options.ProtocolOptions,
            CancellationToken = options.CancellationToken,
        };

        if (video is not null)
        {
            ApplyVideo(video, rtp, options, warnings);
        }

        if (audio is not null)
        {
            ApplyAudio(audio, rtp, warnings);
        }

        return new SdpPlan(document, video, audio, host, rtp, warnings);
    }

    private static string ResolveHost(SdpDocument document, SdpMediaDescription? section, SdpPublishOptions options)
    {
        string? candidate = options.RemoteHost ?? section?.ConnectionAddress ?? document.SessionConnection;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new InvalidOperationException(
                "The SDP has no usable c= connection address; pass SdpPublishOptions.RemoteHost.");
        }

        string host = candidate.Trim();
        if (host is "0.0.0.0" or "::" or "0:0:0:0:0:0:0:0")
        {
            throw new InvalidOperationException(
                $"The SDP advertises '{host}', which means 'send back to the peer'. Pass " +
                "SdpPublishOptions.RemoteHost with the address you actually received the SDP from.");
        }

        return host;
    }

    private static void ApplyVideo(
        SdpMediaDescription video, RtpOptions rtp, SdpPublishOptions options, List<string> warnings)
    {
        if (!SdpCodecMap.TryGetEncoder(video.EncodingName, out string encoder, out _))
        {
            return;
        }

        rtp.VideoPixelFormat = encoder switch
        {
            "libvpx" => AVPixelFormat.YUV420P,
            "libvpx-vp9" => AVPixelFormat.YUV420P,
            "libx265" => AVPixelFormat.YUV420P,
            _ => AVPixelFormat.YUV420P,
        };

        if (!video.EncodingName.Equals("H264", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // profile-level-id is 6 hex digits: profile_idc, constraint flags, level_idc.
        if (video.FormatParameters.TryGetValue("profile-level-id", out string? profileLevelId) &&
            profileLevelId.Length >= 6 &&
            int.TryParse(profileLevelId[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int profileIdc))
        {
            string? profile = profileIdc switch
            {
                0x42 => "baseline",
                0x4D => "main",
                0x58 => "extended",
                0x64 => "high",
                0x6E => "high10",
                _ => null,
            };

            if (profile is not null)
            {
                rtp.VideoProfile = profile;
            }
            else
            {
                warnings.Add($"Unrecognised H.264 profile_idc 0x{profileIdc:X2}; using the encoder default.");
            }

            if (int.TryParse(profileLevelId[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int level) &&
                level > 0)
            {
                rtp.VideoLevel = level;
            }
        }

        if (video.FormatParameters.TryGetValue("packetization-mode", out string? mode) && mode.Trim() == "0")
        {
            warnings.Add("The peer asks for H.264 packetization-mode=0 (single NAL). FFmpeg always emits " +
                         "mode 1 (FU-A); most receivers accept it, but a strict peer may not.");
        }

        if (video.FormatParameters.TryGetValue("sprop-parameter-sets", out string? sprop) &&
            !string.IsNullOrWhiteSpace(sprop))
        {
            warnings.Add("The peer's fmtp carries sprop-parameter-sets; this sender emits the SPS/PPS of its own " +
                         "encoder (announced in the generated SDP and in-band on key frames).");
        }

        if (options.Crf is null && options.VideoBitRate is null)
        {
            warnings.Add("No VideoBitRate/Crf given: the encoder default is used, which may be too high for the peer.");
        }
    }

    private static void ApplyAudio(SdpMediaDescription audio, RtpOptions rtp, List<string> warnings)
    {
        if (!SdpCodecMap.TryGetEncoder(audio.EncodingName, out string encoder, out _))
        {
            return;
        }

        int clockRate = audio.RtpMap?.ClockRate ?? 8000;
        int channels = audio.RtpMap?.Channels ?? 1;

        switch (encoder)
        {
            case "pcm_mulaw":
            case "pcm_alaw":
                // RFC 3551: 8 kHz, mono, 8-bit companded; the encoders take signed 16-bit input.
                rtp.AudioSampleRate = 8000;
                rtp.AudioChannels = 1;
                rtp.AudioSampleFormat = AVSampleFormat.S16;
                rtp.AudioBitRate = 64_000;
                if (clockRate != 8000)
                {
                    warnings.Add($"{audio.EncodingName} is specified at {clockRate} Hz, which is non-standard; using 8000.");
                }

                break;

            case "libopus":
                // RFC 7587: 48 kHz clock; the encoder only accepts 48 kHz.
                rtp.AudioSampleRate = 48_000;
                rtp.AudioChannels = channels >= 2 ? 2 : 1;
                rtp.AudioSampleFormat = AVSampleFormat.S16;
                if (clockRate != 48_000)
                {
                    warnings.Add($"Opus is specified at {clockRate} Hz; the RTP clock must be 48000, using 48000.");
                }

                break;

            case "g722":
                // G.722 is a 16 kHz codec, but RFC 3551 keeps its RTP clock at 8000 Hz. FFmpeg's RTP muxer
                // special-cases exactly that, so the encoder rate and the advertised clock may differ.
                rtp.AudioSampleRate = 16_000;
                rtp.AudioChannels = 1;
                rtp.AudioSampleFormat = AVSampleFormat.S16;
                rtp.AudioBitRate = 64_000;
                break;

            case "aac":
                rtp.AudioSampleRate = clockRate;
                rtp.AudioChannels = Math.Max(channels, 1);
                rtp.AudioSampleFormat = AVSampleFormat.FLTP;
                break;

            default:
                rtp.AudioSampleRate = clockRate;
                rtp.AudioChannels = Math.Max(channels, 1);
                break;
        }
    }
}
