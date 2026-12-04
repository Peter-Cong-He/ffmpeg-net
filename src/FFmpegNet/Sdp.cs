using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace FFmpegNet;

/// <summary>Which media sections of an SDP to send.</summary>
[Flags]
public enum SdpMediaKind
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Video sections only.</summary>
    Video = 1,

    /// <summary>Audio sections only.</summary>
    Audio = 2,

    /// <summary>Both audio and video (default).</summary>
    Both = Video | Audio,
}

/// <summary>Direction attribute of an SDP media section.</summary>
public enum SdpDirection
{
    /// <summary>No direction attribute: send and receive.</summary>
    SendRecv,

    /// <summary><c>a=sendonly</c> 鈥?the peer only sends, so we may not push to it.</summary>
    SendOnly,

    /// <summary><c>a=recvonly</c> 鈥?the peer only receives, which is what a sender wants.</summary>
    RecvOnly,

    /// <summary><c>a=inactive</c>.</summary>
    Inactive,
}

/// <summary>One <c>a=rtpmap</c> entry.</summary>
public sealed class SdpRtpMap
{
    /// <summary>Encoding name as written, e.g. <c>H264</c>, <c>opus</c>, <c>PCMU</c>.</summary>
    public required string Encoding { get; init; }

    /// <summary>RTP clock rate in Hz (90000 for video, 48000 for Opus, 8000 for PCMU).</summary>
    public required int ClockRate { get; init; }

    /// <summary>Channel count for audio (default 1 when the rtpmap omits it).</summary>
    public int Channels { get; init; } = 1;

    /// <inheritdoc />
    public override string ToString() => $"{Encoding}/{ClockRate}" + (Channels > 1 ? "/" + Channels : "");
}

/// <summary>
/// One <c>m=</c> section of an SDP, resolved to the payload type this library will actually send.
/// </summary>
public sealed class SdpMediaDescription
{
    /// <summary>Media name from <c>m=</c>: <c>audio</c>, <c>video</c>, ...</summary>
    public required string Media { get; init; }

    /// <summary>Destination port from <c>m=</c>. 0 means the peer rejected this section.</summary>
    public required int Port { get; init; }

    /// <summary>Transport profile from <c>m=</c>, e.g. <c>RTP/AVP</c>.</summary>
    public required string Protocol { get; init; }

    /// <summary>All payload types listed in <c>m=</c>, in preference order.</summary>
    public required IReadOnlyList<int> Formats { get; init; }

    /// <summary>Connection address for this section (its own <c>c=</c> or the session-level one).</summary>
    public string? ConnectionAddress { get; init; }

    /// <summary>Direction attribute.</summary>
    public SdpDirection Direction { get; init; } = SdpDirection.SendRecv;

    /// <summary><c>a=mid</c> value, when present.</summary>
    public string? Mid { get; init; }

    /// <summary><c>a=control</c> value, when present.</summary>
    public string? Control { get; init; }

    /// <summary>The payload type chosen for sending, or -1 when no listed payload is supported.</summary>
    public int PayloadType { get; init; } = -1;

    /// <summary>The <c>a=rtpmap</c> of <see cref="PayloadType"/>, if any.</summary>
    public SdpRtpMap? RtpMap { get; init; }

    /// <summary>Parsed <c>a=fmtp</c> parameters of <see cref="PayloadType"/>.</summary>
    public IReadOnlyDictionary<string, string> FormatParameters { get; init; } = new Dictionary<string, string>();

    /// <summary>True for a <c>m=video</c> section.</summary>
    public bool IsVideo => Media.Equals("video", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a <c>m=audio</c> section.</summary>
    public bool IsAudio => Media.Equals("audio", StringComparison.OrdinalIgnoreCase);

    /// <summary>Encoding name of the chosen payload, e.g. <c>H264</c>.</summary>
    public string EncodingName => RtpMap?.Encoding ?? "";

    /// <summary>True when this section can be pushed to (port, payload and direction all allow it).</summary>
    public bool CanSend => Port > 0 && PayloadType >= 0 && Direction is SdpDirection.SendRecv or SdpDirection.RecvOnly;

    /// <inheritdoc />
    public override string ToString()
        => $"{Media} port={Port} {Protocol} pt={PayloadType} {EncodingName}/{RtpMap?.ClockRate} " +
           $"{(RtpMap?.Channels > 1 ? RtpMap.Channels + "ch " : "")}{Direction}";
}

/// <summary>A parsed SDP offer/answer.</summary>
public sealed class SdpDocument
{
    private SdpDocument(string? connection, IReadOnlyList<SdpMediaDescription> media)
    {
        SessionConnection = connection;
        Media = media;
    }

    /// <summary>Session-level <c>c=</c> address, used by sections without their own.</summary>
    public string? SessionConnection { get; }

    /// <summary>All media sections in document order.</summary>
    public IReadOnlyList<SdpMediaDescription> Media { get; }

    /// <summary>First section that is sendable and matches <paramref name="kind"/>.</summary>
    public SdpMediaDescription? Find(SdpMediaKind kind)
        => Media.FirstOrDefault(m => m.CanSend && (
            (kind.HasFlag(SdpMediaKind.Video) && m.IsVideo) ||
            (kind.HasFlag(SdpMediaKind.Audio) && m.IsAudio)));

    /// <summary>Parses SDP text (tolerates CRLF, bare LF, a BOM and unknown attributes).</summary>
    /// <exception cref="FormatException">The text is not SDP at all (no <c>v=</c> line or no <c>m=</c> section).</exception>
    public static SdpDocument Parse(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        string normalized = text.TrimStart('\uFEFF');
        string[] lines = normalized.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        string? sessionConnection = null;
        var sessionAttributes = new List<KeyValuePair<string, string>>();
        bool sawVersion = false;

        var builders = new List<MediaBuilder>();
        MediaBuilder? current = null;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length < 2 || line[1] != '=')
            {
                continue;
            }

            char type = char.ToLowerInvariant(line[0]);
            string value = line[2..].Trim();

            switch (type)
            {
                case 'v':
                    sawVersion = true;
                    break;

                case 'c':
                    string? address = ParseConnectionAddress(value);
                    if (current is null)
                    {
                        sessionConnection = address;
                    }
                    else
                    {
                        current.Connection = address;
                    }

                    break;

                case 'm':
                    current = ParseMediaLine(value);
                    builders.Add(current);
                    break;

                case 'a':
                    if (current is null)
                    {
                        AddAttribute(sessionAttributes, value);
                    }
                    else
                    {
                        AddAttribute(current.Attributes, value);
                    }

                    break;
            }
        }

        if (!sawVersion || builders.Count == 0)
        {
            throw new FormatException("The text does not look like an SDP: a v= line and at least one m= section are required.");
        }

        var media = builders.Select(builder => builder.Build(sessionConnection)).ToArray();
        return new SdpDocument(sessionConnection, media);
    }

    private static MediaBuilder ParseMediaLine(string value)
    {
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            throw new FormatException($"Malformed m= line: '{value}'");
        }

        string media = parts[0];
        string portText = parts[1];

        // "5004/2" means an RTP/RTCP port pair; only the RTP port matters here.
        int slash = portText.IndexOf('/');
        string rtpPortText = slash > 0 ? portText[..slash] : portText;
        if (!int.TryParse(rtpPortText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
        {
            throw new FormatException($"Malformed port in m= line: '{portText}'");
        }

        var formats = new List<int>();
        foreach (string token in parts.Skip(3))
        {
            if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int payload))
            {
                formats.Add(payload);
            }
        }

        return new MediaBuilder(media, port, parts[2], formats);
    }

    private static string? ParseConnectionAddress(string value)
    {
        // "IN IP4 192.0.2.10" / "IN IP6 2001:db8::1" (optionally with "/ttl/count").
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return null;
        }

        string address = parts[2];
        int slash = address.IndexOf('/');
        return slash > 0 ? address[..slash] : address;
    }

    /// <summary>
    /// Appends an attribute. A list, not a dictionary: SDP repeats keys (one `a=rtpmap` and one `a=fmtp`
    /// per payload type), and a dictionary would silently keep only the last payload's mapping.
    /// </summary>
    private static void AddAttribute(List<KeyValuePair<string, string>> attributes, string value)
    {
        int colon = value.IndexOf(':');
        string key = colon < 0 ? value : value[..colon];
        string rest = colon < 0 ? "" : value[(colon + 1)..];
        attributes.Add(new KeyValuePair<string, string>(key, rest));
    }

    private sealed class MediaBuilder
    {
        private readonly List<int> _formats;

        public MediaBuilder(string media, int port, string protocol, List<int> formats)
        {
            Media = media;
            Port = port;
            Protocol = protocol;
            _formats = formats;
        }

        public string Media { get; }
        public int Port { get; }
        public string Protocol { get; }
        public string? Connection { get; set; }
        public List<KeyValuePair<string, string>> Attributes { get; } = new();

        public SdpMediaDescription Build(string? sessionConnection)
        {
            var rtpMaps = new Dictionary<int, SdpRtpMap>();
            var formatParameters = new Dictionary<int, Dictionary<string, string>>();

            foreach ((string key, string value) in Attributes)
            {
                if (key.Equals("rtpmap", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseRtpMap(value, out int payload, out SdpRtpMap? map))
                    {
                        rtpMaps[payload] = map;
                    }
                }
                else if (key.Equals("fmtp", StringComparison.OrdinalIgnoreCase))
                {
                    int space = value.IndexOf(' ');
                    if (space <= 0)
                    {
                        continue;
                    }

                    if (!int.TryParse(value[..space], NumberStyles.Integer, CultureInfo.InvariantCulture, out int payload))
                    {
                        continue;
                    }

                    formatParameters[payload] = ParseParameters(value[(space + 1)..]);
                }
            }

            bool Has(string name) => Attributes.Any(a => a.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
            string? Lookup(string name) => Attributes
                .Where(a => a.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Value)
                .FirstOrDefault();

            SdpDirection direction = Has("recvonly") ? SdpDirection.RecvOnly
                : Has("sendonly") ? SdpDirection.SendOnly
                : Has("inactive") ? SdpDirection.Inactive
                : SdpDirection.SendRecv;

            // Choose the first payload in the m= line that this library knows how to send.
            int chosen = -1;
            SdpRtpMap? chosenMap = null;
            foreach (int payload in _formats)
            {
                SdpRtpMap? map = rtpMaps.TryGetValue(payload, out SdpRtpMap? explicitMap)
                    ? explicitMap
                    : StaticPayload(payload);

                if (map is not null && SdpCodecMap.TryGetEncoder(map.Encoding, out _, out _))
                {
                    chosen = payload;
                    chosenMap = map;
                    break;
                }
            }

            return new SdpMediaDescription
            {
                Media = Media,
                Port = Port,
                Protocol = Protocol,
                Formats = _formats,
                ConnectionAddress = Connection ?? sessionConnection,
                Direction = direction,
                Mid = Lookup("mid"),
                Control = Lookup("control"),
                PayloadType = chosen,
                RtpMap = chosenMap,
                FormatParameters = chosen >= 0 && formatParameters.TryGetValue(chosen, out var parameters)
                    ? parameters
                    : new Dictionary<string, string>(),
            };
        }

        private static bool TryParseRtpMap(string value, out int payload, [NotNullWhen(true)] out SdpRtpMap? map)
        {
            payload = -1;
            map = null;

            int space = value.IndexOf(' ');
            if (space <= 0)
            {
                return false;
            }

            if (!int.TryParse(value[..space], NumberStyles.Integer, CultureInfo.InvariantCulture, out payload))
            {
                return false;
            }

            string[] fields = value[(space + 1)..].Trim().Split('/');
            if (fields.Length < 2 ||
                !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int clock))
            {
                return false;
            }

            int channels = fields.Length > 2 &&
                           int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedChannels)
                ? parsedChannels
                : 1;

            map = new SdpRtpMap { Encoding = fields[0], ClockRate = clock, Channels = Math.Max(channels, 1) };
            return true;
        }

        private static Dictionary<string, string> ParseParameters(string value)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string token in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = token.IndexOf('=');
                if (equals > 0)
                {
                    result[token[..equals].Trim()] = token[(equals + 1)..].Trim();
                }
                else
                {
                    result[token.Trim()] = "";
                }
            }

            return result;
        }

        /// <summary>RFC 3551 static payload types, used when the SDP omits their rtpmap.</summary>
        private static SdpRtpMap? StaticPayload(int payload) => payload switch
        {
            0 => new SdpRtpMap { Encoding = "PCMU", ClockRate = 8000, Channels = 1 },
            3 => new SdpRtpMap { Encoding = "GSM", ClockRate = 8000, Channels = 1 },
            8 => new SdpRtpMap { Encoding = "PCMA", ClockRate = 8000, Channels = 1 },
            9 => new SdpRtpMap { Encoding = "G722", ClockRate = 8000, Channels = 1 },
            18 => new SdpRtpMap { Encoding = "G729", ClockRate = 8000, Channels = 1 },
            _ => null,
        };
    }
}

/// <summary>Maps SDP encoding names onto FFmpeg encoders and the parameters a sender needs.</summary>
public static class SdpCodecMap
{
    /// <summary>Encoder names for the encodings this library can send over RTP.</summary>
    private static readonly Dictionary<string, string> Encoders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["H264"] = "libx264",
        ["H265"] = "libx265",
        ["HEVC"] = "libx265",
        ["VP8"] = "libvpx",
        ["VP9"] = "libvpx-vp9",
        ["AV1"] = "libsvtav1",
        ["opus"] = "libopus",
        ["PCMU"] = "pcm_mulaw",
        ["PCMA"] = "pcm_alaw",
        ["G722"] = "g722",
        ["AAC"] = "aac",
        ["MPEG4-GENERIC"] = "aac",
    };

    /// <summary>True when <paramref name="encoding"/> can be produced by this build's encoders.</summary>
    public static bool TryGetEncoder(string encoding, out string encoder, out SdpMediaKind kind)
    {
        encoder = "";
        kind = SdpMediaKind.None;

        if (!Encoders.TryGetValue(encoding.Trim(), out string? name))
        {
            return false;
        }

        encoder = name;
        kind = name is "pcm_mulaw" or "pcm_alaw" or "g722" or "libopus" or "aac"
            ? SdpMediaKind.Audio
            : SdpMediaKind.Video;
        return true;
    }

    /// <summary>All encoding names that can be sent.</summary>
    public static IReadOnlyCollection<string> SupportedEncodings => Encoders.Keys;
}
