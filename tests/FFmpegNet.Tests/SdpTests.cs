using System.Net;
using System.Net.Sockets;
using FFmpegNet.Interop;

namespace FFmpegNet.Tests;

/// <summary>
/// SDP-driven RTP publishing: parsing, mapping to encoder settings, and real packets on a UDP socket.
/// </summary>
internal static class SdpTests
{
    private const string VideoAndAudioSdp = """
        v=0
        o=- 4611731400430051336 2 IN IP4 127.0.0.1
        s=-
        t=0 0
        a=group:BUNDLE 0 1
        m=video 46000 RTP/AVP 96 97
        c=IN IP4 127.0.0.1
        b=AS:3000
        a=rtpmap:96 H264/90000
        a=fmtp:96 packetization-mode=1;profile-level-id=42e01f;sprop-parameter-sets=Z0LAHtoCgPaEAAAAwAQAAAMDKPFCqg==,aM4yA
        a=rtpmap:97 VP8/90000
        a=mid:0
        a=recvonly
        m=audio 46002 RTP/AVP 111
        c=IN IP4 127.0.0.1
        a=rtpmap:111 opus/48000/2
        a=fmtp:111 minptime=10;useinbandfec=1
        a=mid:1
        a=recvonly
        """;

    public static void Register()
    {
        TestHarness.Add("sdp/parses media sections, payloads and fmtp", ParsesSections);
        TestHarness.Add("sdp/maps the offer to encoder settings", MapsToPlan);
        TestHarness.Add("sdp/rejects wildcard c= without RemoteHost", RejectsWildcardHost);
        TestHarness.Add("sdp/reports unsupported encodings", ReportsUnsupported);
        TestHarness.Add("sdp/pushes H.264 RTP with the offered payload type", PushesVideo);
        TestHarness.Add("sdp/pushes PCMU audio with payload type 0", PushesPcmuAudio);
    }

    private static void ParsesSections()
    {
        SdpDocument document = SdpDocument.Parse(VideoAndAudioSdp);

        Assert.Equal(2, document.Media.Count, "media section count");
        Assert.True(document.SessionConnection is null, "this SDP has no session-level c= line");
        Assert.Equal("127.0.0.1", document.Media[0].ConnectionAddress ?? "", "video connection address");

        SdpMediaDescription video = document.Media[0];
        Assert.True(video.IsVideo, "first section is video");
        Assert.Equal(46000, video.Port, "video port");
        Assert.Equal(96, video.PayloadType, "video payload type");
        Assert.Equal("H264", video.EncodingName, "video encoding");
        Assert.Equal(90_000, video.RtpMap?.ClockRate ?? 0, "video clock rate");
        Assert.Equal(SdpDirection.RecvOnly, video.Direction, "video direction");
        Assert.Equal("0", video.Mid, "video mid");
        Assert.Equal("42e01f", video.FormatParameters["profile-level-id"], "profile-level-id");

        SdpMediaDescription audio = document.Media[1];
        Assert.True(audio.IsAudio, "second section is audio");
        Assert.Equal(46002, audio.Port, "audio port");
        Assert.Equal(111, audio.PayloadType, "audio payload type");
        Assert.Equal("opus", audio.EncodingName, "audio encoding");
        Assert.Equal(48_000, audio.RtpMap?.ClockRate ?? 0, "audio clock rate");
        Assert.Equal(2, audio.RtpMap?.Channels ?? 0, "audio channels");
        Assert.Equal("10", audio.FormatParameters["minptime"], "audio fmtp");
    }

    private static void MapsToPlan()
    {
        SdpPlan plan = SdpRtpPublisher.Inspect(VideoAndAudioSdp);

        Assert.Equal("127.0.0.1", plan.Host, "destination host");
        Assert.Equal(46000, plan.RtpOptions.VideoPort, "video port");
        Assert.Equal(96, plan.RtpOptions.PayloadType ?? -1, "video payload type");
        Assert.Equal("libx264", plan.RtpOptions.VideoCodec, "video encoder");
        Assert.Equal("baseline", plan.RtpOptions.VideoProfile, "H.264 profile from profile-level-id");
        Assert.Equal(31, plan.RtpOptions.VideoLevel, "H.264 level from profile-level-id");

        Assert.Equal(46002, plan.RtpOptions.AudioPort, "audio port");
        Assert.Equal(111, plan.RtpOptions.AudioPayloadType ?? -1, "audio payload type");
        Assert.Equal("libopus", plan.RtpOptions.AudioCodec, "audio encoder");
        Assert.Equal(48_000, plan.RtpOptions.AudioSampleRate ?? 0, "opus sample rate");
        Assert.Equal(2, plan.RtpOptions.AudioChannels ?? 0, "opus channels");
        Assert.Equal((AVSampleFormat?)AVSampleFormat.S16, plan.RtpOptions.AudioSampleFormat, "opus input format");

        Assert.True(plan.Warnings.Any(w => w.Contains("sprop-parameter-sets", StringComparison.OrdinalIgnoreCase)),
            "expected a warning about the peer's sprop-parameter-sets");
    }

    private static void RejectsWildcardHost()
    {
        string sdp = VideoAndAudioSdp.Replace("c=IN IP4 127.0.0.1", "c=IN IP4 0.0.0.0", StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() => SdpRtpPublisher.Inspect(sdp),
            "0.0.0.0 must be rejected without RemoteHost");

        SdpPlan plan = SdpRtpPublisher.Inspect(sdp, new SdpPublishOptions { RemoteHost = "192.0.2.5" });
        Assert.Equal("192.0.2.5", plan.Host, "RemoteHost override");
    }

    private static void ReportsUnsupported()
    {
        const string g729 = """
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=-
            t=0 0
            m=audio 5004 RTP/AVP 18
            c=IN IP4 127.0.0.1
            a=rtpmap:18 G729/8000
            """;

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            () => SdpRtpPublisher.Inspect(g729), "G.729-only offer");

        Assert.True(error.Message.Contains("Supported encodings", StringComparison.Ordinal),
            "the error should list what can be sent: " + error.Message);
    }

    private static void PushesVideo()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        string sdp = $"""
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=-
            t=0 0
            m=video {port} RTP/AVP 102
            c=IN IP4 127.0.0.1
            a=rtpmap:102 H264/90000
            a=recvonly
            """;

        var options = new SdpPublishOptions
        {
            Media = SdpMediaKind.Video,
            Width = 320,
            Height = 180,
            FrameRate = 10,
            Crf = 40,
            Preset = "ultrafast",
            Tune = "zerolatency",
            PayloadSize = 1200,
        };

        Task<SdpPublishResult> publish = Task.Run(() => SdpRtpPublisher.Publish(SampleVideo, sdp, options));
        List<byte[]> packets = ReceiveRtp(receiver, count: 12, timeout: TimeSpan.FromSeconds(25));
        SdpPublishResult result = publish.GetAwaiter().GetResult();

        Assert.True(packets.Count >= 12, $"expected at least 12 RTP packets, received {packets.Count}");
        Assert.Equal(102, result.Video?.PayloadType ?? -1, "chosen payload type");

        foreach (byte[] packet in packets)
        {
            Assert.True(packet.Length >= 13, "RTP header + payload");
            Assert.Equal(2, packet[0] >> 6, "RTP version");
            Assert.Equal(102, packet[1] & 0x7F, "RTP payload type");

            int nalType = packet[12] & 0x1F;
            Assert.True(nalType is 1 or 5 or 6 or 7 or 8 or 9 or 24 or 28,
                $"unexpected H.264 NAL type {nalType} in an RTP payload");
        }
    }

    private static void PushesPcmuAudio()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        string sdp = $"""
            v=0
            o=- 1 1 IN IP4 127.0.0.1
            s=-
            t=0 0
            m=audio {port} RTP/AVP 0
            c=IN IP4 127.0.0.1
            a=rtpmap:0 PCMU/8000
            a=recvonly
            """;

        var options = new SdpPublishOptions
        {
            Media = SdpMediaKind.Audio,
            AudioBitRate = 64_000,
        };

        Task<SdpPublishResult> publish = Task.Run(() => SdpRtpPublisher.Publish(SampleVideo, sdp, options));
        List<byte[]> packets = ReceiveRtp(receiver, count: 10, timeout: TimeSpan.FromSeconds(25));
        SdpPublishResult result = publish.GetAwaiter().GetResult();

        Assert.True(packets.Count >= 10, $"expected at least 10 RTP packets, received {packets.Count}");
        Assert.Equal("PCMU", result.Audio?.EncodingName ?? "", "audio encoding");

        foreach (byte[] packet in packets)
        {
            Assert.Equal(2, packet[0] >> 6, "RTP version");
            Assert.Equal(0, packet[1] & 0x7F, "PCMU payload type");
            Assert.True(packet.Length > 12, "PCMU payload should not be empty");
        }
    }

    private static string SampleVideo => TestEnvironment.Asset("sample-720p.mp4");

    private static List<byte[]> ReceiveRtp(UdpClient receiver, int count, TimeSpan timeout)
    {
        var packets = new List<byte[]>();
        DateTime deadline = DateTime.UtcNow + timeout;
        var remote = new IPEndPoint(IPAddress.Any, 0);

        while (packets.Count < count && DateTime.UtcNow < deadline)
        {
            try
            {
                packets.Add(receiver.Receive(ref remote));
            }
            catch (SocketException)
            {
                // Receive timeout: keep waiting until the deadline.
            }
        }

        return packets;
    }
}
