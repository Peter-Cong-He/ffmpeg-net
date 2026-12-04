using System.Diagnostics;
using FFmpegNet;
using FFmpegNet.Interop;

namespace FFmpegNet.Demo;

/// <summary>
/// Small command line front end that exercises every layer of the binding.
/// </summary>
/// <remarks>
/// Usage:
///   FFmpegNet.Demo info
///   FFmpegNet.Demo probe    &lt;file&gt;
///   FFmpegNet.Demo frame    &lt;file&gt; &lt;out.jpg&gt; [seconds]
///   FFmpegNet.Demo decode   &lt;file&gt; [maxFrames]
///   FFmpegNet.Demo transcode &lt;in&gt; &lt;out&gt; [width] [height] [crf]
///   FFmpegNet.Demo h264     &lt;in.mp4&gt; &lt;out.264&gt; [width] [height]
///   FFmpegNet.Demo rtp      &lt;in&gt; &lt;host&gt; &lt;port&gt; [audioPort] [sdpFile]
///   FFmpegNet.Demo batch    &lt;inputDir&gt; &lt;outputDir&gt; [parallelism]
/// </remarks>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        try
        {
            FFmpegRuntime.Initialize(new FFmpegOptions
            {
                NativeDirectory = Environment.GetEnvironmentVariable("FFMPEG_NATIVE_DIR"),
                LogLevel = LogLevel.Warning,
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Could not initialize FFmpeg: " + ex.Message);
            Console.Error.WriteLine("Set FFMPEG_NATIVE_DIR to the folder that contains avcodec-*.dll.");
            return 2;
        }

        FFmpegRuntime.LogReceived += message =>
        {
            if (message.Level <= LogLevel.Warning)
            {
                Console.Error.WriteLine("  [ffmpeg] " + message.Message);
            }
        };

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "info" => Info(),
                "probe" => Probe(Require(args, 1)),
                "frame" => ExtractFrame(Require(args, 1), Require(args, 2), args.Length > 3 ? double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 0),
                "decode" => Decode(Require(args, 1), args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 30),
                "transcode" => Transcode(Require(args, 1), Require(args, 2), args),
                "h264" => H264(Require(args, 1), Require(args, 2), args),
                "rtp" => Rtp(Require(args, 1), Require(args, 2), int.Parse(Require(args, 3), System.Globalization.CultureInfo.InvariantCulture), args),
                "pushsdp" => PushToSdp(Require(args, 1), Require(args, 2), args),
                "batch" => Batch(Require(args, 1), Require(args, 2), args.Length > 3 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 0),
                _ => Unknown(args[0]),
            };
        }
        catch (FFmpegException ex)
        {
            Console.Error.WriteLine("FFmpeg error: " + ex.Message);
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 4;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("FFmpegNet demo");
        Console.WriteLine("  info                                     show build and codec availability");
        Console.WriteLine("  probe    <file>                          print container/stream information");
        Console.WriteLine("  frame    <file> <out.jpg> [seconds]      decode one frame and save it as JPEG");
        Console.WriteLine("  decode   <file> [maxFrames]              decode video frames and print timing");
        Console.WriteLine("  transcode <in> <out> [w] [h] [crf]       full decode -> scale -> encode -> mux");
        Console.WriteLine("  h264     <in.mp4> <out.264> [w] [h]      stream -> raw H.264 Annex B (MemoryStream)");
        Console.WriteLine("  rtp      <in> <host> <port> [aPort] [sdp] push as paced RTP and write SDP");
        Console.WriteLine("  pushsdp  <in> <sdpFile> [video|audio]  push to the destination a peer SDP describes");
        Console.WriteLine("  batch    <inputDir> <outputDir> [par]    transcode every file in a folder");
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine("Unknown command: " + command);
        PrintUsage();
        return 1;
    }

    private static string Require(string[] args, int index)
    {
        if (args.Length <= index)
        {
            throw new ArgumentException("Missing argument " + index + " for command '" + args[0] + "'.");
        }

        return args[index];
    }

    private static int Info()
    {
        Console.WriteLine("FFmpeg build : " + FFmpegRuntime.Build);
        Console.WriteLine("native dir   : " + FFmpegRuntime.Build.NativeDirectory);
        Console.WriteLine("libraries    : " + string.Join(", ", FFmpegRuntime.Build.Libraries));
        Console.WriteLine();

        Console.WriteLine("encoder availability:");
        foreach (string name in new[] { "libx264", "libx265", "h264_nvenc", "mpeg4", "mjpeg", "ffv1", "aac", "libmp3lame", "libopus", "pcm_s16le" })
        {
            Console.WriteLine($"  {name,-12} {(CodecRegistry.HasEncoder(name) ? "yes" : "no")}");
        }

        Console.WriteLine();
        Console.WriteLine("filter availability:");
        foreach (string name in new[] { "scale", "fps", "format", "hflip", "transpose", "drawtext", "overlay", "aresample", "volume" })
        {
            Console.WriteLine($"  {name,-12} {(CodecRegistry.HasFilter(name) ? "yes" : "no")}");
        }

        return 0;
    }

    private static int Probe(string path)
    {
        var watch = Stopwatch.StartNew();
        MediaInfo info = MediaInfo.Probe(path);
        watch.Stop();

        Console.WriteLine($"file      : {info.Path}");
        Console.WriteLine($"container : {info.FormatLongName} ({info.FormatName})");
        Console.WriteLine($"duration  : {info.Duration}");
        Console.WriteLine($"bit rate  : {info.BitRate / 1000} kbit/s");

        if (info.Metadata.Count > 0)
        {
            Console.WriteLine("metadata  :");
            foreach ((string key, string value) in info.Metadata)
            {
                Console.WriteLine($"  {key} = {value}");
            }
        }

        Console.WriteLine("streams   :");
        foreach (MediaStreamInfo stream in info.Streams)
        {
            Console.WriteLine("  " + stream);
            if (stream.Extradata is { Length: > 0 } extra)
            {
                Console.WriteLine($"      extradata: {extra.Length} bytes");
            }
        }

        Console.WriteLine($"probe took {watch.ElapsedMilliseconds} ms");
        return 0;
    }

    private static int Decode(string path, int maxFrames)
    {
        using var demuxer = Demuxer.Open(path);
        MediaStreamInfo? video = demuxer.Info.Video;
        if (video is null)
        {
            Console.Error.WriteLine("No video stream in " + path);
            return 3;
        }

        using var decoder = Decoder.Create(video);
        using var packet = new Packet();

        var watch = Stopwatch.StartNew();
        int frames = 0;
        double firstPts = double.NaN;
        double lastPts = double.NaN;

        while (demuxer.TryReadPacket(packet) && frames < maxFrames)
        {
            if (packet.StreamIndex != video.Index)
            {
                continue;
            }

            decoder.Decode(packet, frame =>
            {
                if (frames >= maxFrames)
                {
                    return;
                }

                frames++;
                if (double.IsNaN(firstPts))
                {
                    firstPts = frame.PresentationTime?.TotalSeconds ?? 0;
                }

                lastPts = frame.PresentationTime?.TotalSeconds ?? lastPts;
                if (frames <= 3 || frames % 10 == 0)
                {
                    Console.WriteLine($"  frame {frames,4}: {frame.Width}x{frame.Height} {frame.PixelFormat} " +
                                      $"pts={frame.Pts} t={(frame.PresentationTime?.TotalSeconds ?? 0):F3}s key={frame.IsKeyFrame}");
                }
            });
        }

        watch.Stop();
        Console.WriteLine($"decoded {frames} frames in {watch.ElapsedMilliseconds} ms " +
                          $"({frames / Math.Max(watch.Elapsed.TotalSeconds, 0.001):F1} fps), " +
                          $"first={firstPts:F3}s last={lastPts:F3}s");
        return frames > 0 ? 0 : 3;
    }

    private static int ExtractFrame(string path, string outputPath, double seconds)
    {
        using var demuxer = Demuxer.Open(path);
        MediaStreamInfo? video = demuxer.Info.Video ?? throw new InvalidOperationException("no video stream");

        if (seconds > 0)
        {
            demuxer.Seek(TimeSpan.FromSeconds(seconds), video.Index);
        }

        using var decoder = Decoder.Create(video);
        using var packet = new Packet();
        Frame? captured = null;

        while (captured is null && demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != video.Index)
            {
                continue;
            }

            decoder.Decode(packet, frame =>
            {
                if (captured is not null)
                {
                    return;
                }

                double timestamp = frame.PresentationTime?.TotalSeconds ?? 0;
                if (timestamp + 0.001 >= seconds)
                {
                    captured = frame.Clone();
                }
            });
        }

        if (captured is null)
        {
            Console.Error.WriteLine("Could not decode a frame at " + seconds + "s");
            return 3;
        }

        using (captured)
        using (var encoder = VideoEncoder.Create(new VideoEncoderOptions
        {
            CodecName = "mjpeg",
            Width = captured.Width,
            Height = captured.Height,
            PixelFormat = AVPixelFormat.YUVJ420P,
            FrameRate = new AVRational(1, 1),
            TimeBase = new AVRational(1, 1),
        }))
        using (VideoScaler scaler = VideoScaler.Create(
            captured.Width, captured.Height, captured.PixelFormat,
            captured.Width, captured.Height, AVPixelFormat.YUVJ420P))
        {
            using Frame converted = scaler.Convert(captured);
            converted.Pts = 0;

            byte[]? jpeg = null;
            encoder.Encode(converted, packet =>
            {
                if (jpeg is null && packet.Size > 0)
                {
                    jpeg = packet.ToArray();
                }
            });

            if (jpeg is null)
            {
                Console.Error.WriteLine("The MJPEG encoder produced no data.");
                return 3;
            }

            File.WriteAllBytes(outputPath, jpeg);
            Console.WriteLine($"wrote {outputPath} ({jpeg.Length / 1024} KB, {captured.Width}x{captured.Height})");
        }

        return 0;
    }

    private static int Transcode(string input, string output, string[] args)
    {
        var options = new TranscodeOptions
        {
            Crf = args.Length > 5 ? int.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture) : 28,
            Preset = "veryfast",
            Width = args.Length > 3 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : null,
            Height = args.Length > 4 ? int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : null,
        };

        var progress = new Progress<double>(value =>
            Console.Write($"\r  progress {value * 100,5:F1}%   "));

        TranscodeResult result = Transcoder.Transcode(input, output, options, progress);
        Console.WriteLine();
        Console.WriteLine(result);
        return 0;
    }

    private static int H264(string input, string output, string[] args)
    {
        // Simulate the real scenario: the MP4 arrives as a Stream (upload, HTTP body, message queue, ...).
        byte[] source = File.ReadAllBytes(input);
        using var inputStream = new MemoryStream(source, writable: false);

        var options = new H264StreamOptions();
        if (args.Length > 3)
        {
            options.Width = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
        }

        if (args.Length > 4)
        {
            options.Height = int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture);
        }

        Console.WriteLine($"input     : {source.Length / 1024} KB MP4 stream");
        Console.WriteLine($"settings  : {options.Width}x{options.Height} @ {options.FrameRate} fps, " +
                          $"profile {options.Profile}, level {options.Level / 10.0:F1}, maxrate {options.MaxRate / 1000}k, " +
                          $"bufsize {options.BufferSize / 1000}k, g={options.GopSize}, keyint_min={options.KeyframeMin}");

        // This is the whole conversion: input Stream -> raw H.264 Annex B in a MemoryStream.
        using MemoryStream h264 = H264StreamTranscoder.ToMemoryStream(inputStream, options);
        Console.WriteLine($"result    : {h264.Length / 1024} KB, position {h264.Position}");

        // The demo persists the buffer so an external tool can inspect it; an application would just return it.
        File.WriteAllBytes(output, h264.ToArray());

        h264.Position = 0;
        MediaInfo info = MediaInfo.Probe(h264);
        MediaStreamInfo? video = info.Video;
        if (video is not null)
        {
            Console.WriteLine($"probe     : {info.FormatName}, {video.CodecName} {video.Width}x{video.Height} " +
                              $"{video.PixelFormat}, profile {video.Profile}, level {video.Level}, " +
                              $"SAR {video.SampleAspectRatio}, {video.FrameRate} fps");
        }

        Console.WriteLine($"wrote     : {output}");
        return 0;
    }

    private static int PushToSdp(string input, string sdpPath, string[] args)
    {
        SdpMediaKind kind = args.Length > 3 && args[3].Equals("audio", StringComparison.OrdinalIgnoreCase)
            ? SdpMediaKind.Audio
            : args.Length > 3 && args[3].Equals("video", StringComparison.OrdinalIgnoreCase)
                ? SdpMediaKind.Video
                : SdpMediaKind.Both;

        string sdp = File.ReadAllText(sdpPath);
        var publishOptions = new SdpPublishOptions
        {
            Media = kind,
            Crf = 28,
            Preset = "veryfast",
            Tune = "zerolatency",
        };

        SdpPlan plan = SdpRtpPublisher.Inspect(sdp, publishOptions);
        Console.WriteLine($"input  : {input}");
        Console.WriteLine($"sdp    : {sdpPath}");
        Console.WriteLine($"target : {plan.Host}");
        Console.WriteLine($"video  : {(plan.Video is null ? "-" : $"pt={plan.Video.PayloadType} {plan.Video.EncodingName}/{plan.Video.RtpMap?.ClockRate} port={plan.Video.Port} -> {plan.RtpOptions.VideoCodec}")}");
        Console.WriteLine($"audio  : {(plan.Audio is null ? "-" : $"pt={plan.Audio.PayloadType} {plan.Audio.EncodingName}/{plan.Audio.RtpMap?.ClockRate} ch={plan.Audio.RtpMap?.Channels} port={plan.Audio.Port} -> {plan.RtpOptions.AudioCodec}")}");
        foreach (string warning in plan.Warnings)
        {
            Console.WriteLine("  warning: " + warning);
        }

        var progress = new Progress<double>(value => Console.Write($"\r  progress {value * 100,5:F1}%   "));
        var watch = Stopwatch.StartNew();
        SdpPublishResult result = SdpRtpPublisher.Publish(input, sdp, publishOptions, progress);
        watch.Stop();

        Console.WriteLine();
        Console.WriteLine(result);
        Console.WriteLine($"elapsed: {watch.Elapsed.TotalSeconds:F2}s");
        return 0;
    }

    private static int Rtp(string input, string host, int port, string[] args)
    {
        int audioPort = args.Length > 4
            ? int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture)
            : port + 2;
        string? sdpFile = args.Length > 5 ? args[5] : null;

        var options = new RtpOptions
        {
            Host = host,
            VideoPort = port,
            AudioPort = audioPort,
            Crf = 28,
            Preset = "veryfast",
            Tune = "zerolatency",
            SdpFile = sdpFile,
        };

        Console.WriteLine($"input  : {input}");
        Console.WriteLine($"output : rtp://{host}:{port} (video) + rtp://{host}:{audioPort} (audio)");
        Console.WriteLine($"sdp    : {sdpFile ?? "(not written; pass a path as the last argument)"}");

        var progress = new Progress<double>(value => Console.Write($"\r  progress {value * 100,5:F1}%   "));
        var watch = Stopwatch.StartNew();
        RtpPublishResult result = RtpPublisher.Publish(input, options, progress);
        watch.Stop();

        Console.WriteLine();
        Console.WriteLine(result);
        Console.WriteLine($"elapsed: {watch.Elapsed.TotalSeconds:F2}s");

        if (result.VideoSdp is { Length: > 0 } sdp)
        {
            Console.WriteLine("---- SDP (video) ----");
            Console.WriteLine(sdp);
            Console.WriteLine("play it with:");
            Console.WriteLine($"  ffplay -protocol_whitelist file,udp,rtp {(sdpFile ?? "stream.sdp")}");
        }

        return 0;
    }

    private static int Batch(string inputDirectory, string outputDirectory, int parallelism)
    {
        if (!Directory.Exists(inputDirectory))
        {
            Console.Error.WriteLine("Input directory does not exist: " + inputDirectory);
            return 3;
        }

        Directory.CreateDirectory(outputDirectory);

        var jobs = Directory.GetFiles(inputDirectory)
            .Where(file => file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".mov", StringComparison.OrdinalIgnoreCase))
            .Select(file => (file, Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(file) + ".mp4")))
            .ToArray();

        if (jobs.Length == 0)
        {
            Console.Error.WriteLine("No mp4/mkv/mov files found in " + inputDirectory);
            return 3;
        }

        Console.WriteLine($"transcoding {jobs.Length} file(s), parallelism {(parallelism > 0 ? parallelism : Environment.ProcessorCount)}");
        var watch = Stopwatch.StartNew();

        IReadOnlyList<TranscodeResult> results = BatchTranscoder.RunAsync(
            jobs,
            new TranscodeOptions { Crf = 28, Preset = "veryfast" },
            parallelism,
            result => Console.WriteLine("  done " + result)).GetAwaiter().GetResult();

        watch.Stop();
        Console.WriteLine($"{results.Count} file(s) in {watch.Elapsed.TotalSeconds:F1}s");
        return 0;
    }
}
