using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet.Tests;

/// <summary>All tests, registered explicitly (no reflection, no test framework dependency).</summary>
internal static class Tests
{
    public static void Register()
    {
        SdpTests.Register();
        TestHarness.Add("runtime/initializes and reports build", RuntimeInitializes);
        TestHarness.Add("runtime/error tags match av_strerror", ErrorTagsMatchNative);
        TestHarness.Add("runtime/log bridge matches the platform va_list ABI", LogBridgeCapability);
        TestHarness.Add("probe/reads container and stream parameters", ProbeReadsStreams);
        TestHarness.Add("decode/video geometry matches stream", DecodeVideo);
        TestHarness.Add("decode/frame timestamps use the stream time base", DecodeTimestamps);
        TestHarness.Add("decode/audio sample count matches duration", DecodeAudio);
        TestHarness.Add("scale/converts 720p yuv420p to 360p bgra", ScaleFrame);
        TestHarness.Add("resample/converts 48k stereo to 44.1k mono s16", ResampleFrame);
        TestHarness.Add("filter/create graph only", CreateGraphOnly);
        TestHarness.Add("filter/scale and fps chain", ApplyFilterGraph);
        TestHarness.Add("encode/mux then decode back", EncodeAndMux);
        TestHarness.Add("encode/rate control, level and aspect reach AVOptions", EncoderRateControlCrossCheck);
        TestHarness.Add("stream/mux and demux through a MemoryStream", StreamMuxDemuxRoundTrip);
        TestHarness.Add("stream/transcodes MP4 stream to H.264 Annex B", StreamTranscodeToH264);
        TestHarness.Add("rtp/publishes video with SDP and pacing", RtpPublishesVideo);
        TestHarness.Add("rtp/publishes audio and video on two ports", RtpPublishesAudioVideo);
        TestHarness.Add("rtp/multiplexes audio+video into PS over RTP", RtpPublishesMpegTs);
        TestHarness.Add("rtp/payload type and packet size reach the protocol", RtpPayloadOptions);
        TestHarness.Add("rtp/send timeout aborts a stalled output", RtpSendTimeout);
        TestHarness.Add("rtp/publishes from a Stream and returns the SDP text", RtpPublishesFromStream);
        TestHarness.Add("transcode/produces playable output", TranscodeFile);
        TestHarness.Add("encoder/configuration visible to AVOptions", EncoderOptionsCrossCheck);
        TestHarness.Add("concurrency/parallel decoders are independent", ParallelDecoders);
        TestHarness.Add("concurrency/shared demuxer serializes reads", SharedDemuxer);
        TestHarness.Add("lifetime/dispose is idempotent, use-after-dispose throws", DisposeSemantics);
        TestHarness.Add("errors/missing file reports ENOENT", MissingFileReportsNoEnt);
        TestHarness.Add("cancellation/pre-cancelled token aborts open", PreCancelledToken);
        TestHarness.Add("memory/repeated decode stays bounded", RepeatedDecodeIsBounded);
    }

    private static string SampleVideo => TestEnvironment.Asset("sample-720p.mp4");

    private static string SampleAudio => TestEnvironment.Asset("sample-audio.wav");

    // ------------------------------------------------------------------------------------------
    private static void RuntimeInitializes()
    {
        Assert.True(FFmpegRuntime.IsInitialized, "runtime should be initialized");
        FFmpegBuildInfo build = FFmpegRuntime.Build;
        Assert.False(string.IsNullOrWhiteSpace(build.Version), "version string should not be empty");
        Assert.True(build.AvCodecMajor >= 61, $"unexpected lavc major {build.AvCodecMajor}");
        Assert.True(build.Libraries.Count >= 6, $"expected at least 6 DLLs, got {build.Libraries.Count}");
        Assert.True(build.AbiProfile.Length > 0, "ABI profile should be reported");
        Assert.True(Abi.AVCodecContext__SizeOf > 500, "AVCodecContext size should be populated, got " + Abi.AVCodecContext__SizeOf);
        Assert.True(Abi.AVFrame__width > 0 && Abi.AVFrame__data == 0, "AVFrame offsets should be populated");
    }

    private static void LogBridgeCapability()
    {
        // Mirrors FFmpegRuntime's rule: a va_list can be forwarded as a pointer everywhere except
        // AArch64 Linux, where it is a 32-byte struct passed by value.
        bool vaListIsPointer = OperatingSystem.IsWindows()
            || !(OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64);

        Assert.Equal(vaListIsPointer, FFmpegRuntime.LogBridgeEnabled, "log bridge enabled state");
        if (vaListIsPointer)
        {
            Assert.True(FFmpegRuntime.LogBridgeDisabledReason is null,
                "reason should be null when the bridge is active, got: " + FFmpegRuntime.LogBridgeDisabledReason);
        }
        else
        {
            Assert.NotNull(FFmpegRuntime.LogBridgeDisabledReason, "a disabled bridge must explain itself");
        }
    }

    private static void ErrorTagsMatchNative()
    {
        Assert.True(FFmpegError.Text(FFmpegError.EndOfFile).Contains("End of file", StringComparison.OrdinalIgnoreCase),
            "AVERROR_EOF text: " + FFmpegError.Text(FFmpegError.EndOfFile));
        Assert.True(FFmpegError.Text(FFmpegError.ExitRequested).Contains("exit", StringComparison.OrdinalIgnoreCase),
            "AVERROR_EXIT text: " + FFmpegError.Text(FFmpegError.ExitRequested));
        Assert.True(FFmpegError.Text(FFmpegError.DecoderNotFound).Contains("Decoder not found", StringComparison.OrdinalIgnoreCase),
            "AVERROR_DECODER_NOT_FOUND text: " + FFmpegError.Text(FFmpegError.DecoderNotFound));
        Assert.Equal("Invalid argument", FFmpegError.Text(FFmpegError.InvalidArgument), "EINVAL text");
    }

    private static void ProbeReadsStreams()
    {
        MediaInfo info = MediaInfo.Probe(SampleVideo);

        Assert.True(info.FormatName.Contains("mp4", StringComparison.OrdinalIgnoreCase), "container: " + info.FormatName);
        Assert.InRange(info.Duration.TotalSeconds, 1.7, 2.3, "duration");
        Assert.Equal(2, info.Streams.Count, "stream count");

        MediaStreamInfo video = info.Video ?? throw new TestFailure("no video stream");
        Assert.Equal(1280, video.Width, "video width");
        Assert.Equal(720, video.Height, "video height");
        Assert.Equal("h264", video.CodecName, "video codec");
        Assert.Equal(AVPixelFormat.YUV420P, video.PixelFormat, "pixel format");
        Assert.NotNull(video.Extradata, "h264-in-mp4 must carry extradata");

        MediaStreamInfo audio = info.Audio ?? throw new TestFailure("no audio stream");
        Assert.Equal(48_000, audio.SampleRate, "audio sample rate");
        Assert.Equal(2, audio.ChannelLayout.nb_channels, "audio channels");
        Assert.Equal("aac", audio.CodecName, "audio codec");

        MediaInfo wav = MediaInfo.Probe(SampleAudio);
        Assert.True(wav.FormatName.Contains("wav", StringComparison.OrdinalIgnoreCase), "wav container: " + wav.FormatName);
        Assert.True(wav.Video is null, "wav should not have a video stream");
    }

    private static void DecodeVideo()
    {
        int frames = 0;
        int width = 0;
        int height = 0;
        int minLineSize = int.MaxValue;

        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Video ?? throw new TestFailure("no video stream");
        using var decoder = Decoder.Create(stream);
        using var packet = new Packet();
        using var frame = new Frame();

        while (demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != stream.Index)
            {
                continue;
            }

            decoder.Decode(packet, decoded =>
            {
                frames++;
                width = decoded.Width;
                height = decoded.Height;
                minLineSize = Math.Min(minLineSize, decoded.GetLineSize(0));
                Assert.Equal(AVPixelFormat.YUV420P, decoded.PixelFormat, "decoded pixel format");
            });
        }

        decoder.Drain(decoded => frames++);

        Assert.InRange(frames, 55, 66, "decoded frame count");
        Assert.Equal(1280, width, "frame width");
        Assert.Equal(720, height, "frame height");
        Assert.True(minLineSize >= 1280, "linesize should be at least the width, got " + minLineSize);
    }

    private static void DecodeTimestamps()
    {
        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Video ?? throw new TestFailure("no video stream");
        using var decoder = Decoder.Create(stream);
        using var packet = new Packet();

        var times = new List<double>();
        while (times.Count < 5 && demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != stream.Index)
            {
                continue;
            }

            decoder.Decode(packet, frame =>
            {
                if (frame.PresentationTime is TimeSpan time && times.Count < 5)
                {
                    times.Add(time.TotalSeconds);
                }
            });
        }

        Assert.True(times.Count >= 3, "expected at least three timed frames, got " + times.Count);
        for (int i = 1; i < times.Count; i++)
        {
            double delta = times[i] - times[i - 1];
            Assert.InRange(delta, 0.02, 0.05, $"frame interval {i} (30 fps => 0.033s)");
        }
    }
    private static void DecodeAudio()
    {
        long samples = 0;
        int rate = 0;
        int channels = 0;

        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Audio ?? throw new TestFailure("no audio stream");
        using var decoder = Decoder.Create(stream);
        using var packet = new Packet();

        while (demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != stream.Index)
            {
                continue;
            }

            decoder.Decode(packet, frame =>
            {
                samples += frame.SampleCount;
                rate = frame.SampleRate;
                channels = frame.ChannelCount;
            });
        }

        decoder.Drain(frame => samples += frame.SampleCount);

        Assert.InRange(samples, 94_000, 98_000, "total audio samples for 2s at 48kHz");
        Assert.Equal(48_000, rate, "frame sample rate");
        Assert.Equal(2, channels, "frame channels");
    }

    private static void ScaleFrame()
    {
        using Frame source = DecodeFirstVideoFrame();

        using VideoScaler scaler = VideoScaler.Create(
            source.Width, source.Height, source.PixelFormat,
            640, 360, AVPixelFormat.BGRA);

        byte[] pixels = scaler.ConvertToBgra(source, out int stride);
        Assert.Equal(640, scaler.Width, "scaler width");
        Assert.Equal(360, scaler.Height, "scaler height");
        Assert.True(stride >= 640 * 4, $"stride {stride} should fit 640 BGRA pixels");
        Assert.Equal(stride * 360, pixels.Length, "buffer size");

        int min = 255;
        int max = 0;
        for (int i = 0; i < pixels.Length; i += 101)
        {
            min = Math.Min(min, pixels[i]);
            max = Math.Max(max, pixels[i]);
        }

        Assert.True(max - min > 10, "the converted image should not be a flat colour");

        using Frame converted = scaler.Convert(source);
        Assert.Equal(640, converted.Width, "converted frame width");
        Assert.Equal(360, converted.Height, "converted frame height");
        Assert.Equal(AVPixelFormat.BGRA, converted.PixelFormat, "converted frame format");
        Assert.True(converted.GetDataPointer(0) != 0, "converted frame data");
    }

    private static void ResampleFrame()
    {
        using Frame source = DecodeFirstAudioFrame();
        Assert.Equal(48_000, source.SampleRate, "source rate");
        Assert.Equal(2, source.ChannelCount, "source channels");

        using AudioResampler resampler = AudioResampler.Create(
            source.SampleRate, source.SampleFormat, source.ChannelLayout,
            44_100, AVSampleFormat.S16, AVChannelLayout.Default(1));

        using Frame output = resampler.Convert(source);

        Assert.Equal(44_100, output.SampleRate, "output rate");
        Assert.Equal(1, output.ChannelCount, "output channels");
        Assert.Equal(AVSampleFormat.S16, output.SampleFormat, "output format");
        Assert.True(output.SampleCount > 0, "resampler produced no samples");

        double ratio = (double)output.SampleCount / source.SampleCount;
        Assert.InRange(ratio, 0.85, 1.0, "resampled length for 48k -> 44.1k");
    }

    private static void CreateGraphOnly()
    {
        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Video ?? throw new TestFailure("no video stream");
        using FilterGraph graph = FilterGraph.CreateVideo(
            stream.Width, stream.Height, stream.PixelFormat, stream.TimeBase, stream.FrameRate,
            "scale=640:360");
        Assert.NotNull(graph, "graph should be created");
    }
    private static void ApplyFilterGraph()
    {
        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Video ?? throw new TestFailure("no video stream");
        using var decoder = Decoder.Create(stream);
        using var packet = new Packet();

        using FilterGraph graph = FilterGraph.CreateVideo(
            stream.Width, stream.Height, stream.PixelFormat, stream.TimeBase, stream.FrameRate,
            "scale=640:360,fps=15");

        int inputFrames = 0;
        int outputFrames = 0;

        while (demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != stream.Index)
            {
                continue;
            }

            decoder.Decode(packet, frame =>
            {
                inputFrames++;
                foreach (Frame filtered in graph.Process(frame))
                {
                    using (filtered)
                    {
                        outputFrames++;
                        Assert.Equal(640, filtered.Width, "filtered width");
                        Assert.Equal(360, filtered.Height, "filtered height");
                    }
                }
            });
        }

        decoder.Drain(frame =>
        {
            inputFrames++;
            foreach (Frame filtered in graph.Process(frame))
            {
                using (filtered)
                {
                    outputFrames++;
                }
            }
        });

        graph.SendFrame(null);
        while (graph.ReceiveFrame() is { } tail)
        {
            tail.Dispose();
            outputFrames++;
        }

        Assert.True(outputFrames > 10, $"filter produced only {outputFrames} frames from {inputFrames} inputs");
        Assert.True(outputFrames <= inputFrames, "fps filter should not produce more frames than it consumed");
    }

    private static void EncodeAndMux()
    {
        string output = TestEnvironment.Output("encode-only.mp4");
        File.Delete(output);

        const int width = 1280;
        const int height = 720;
        const int frameCount = 60;
        const int fps = 30;

        using (var encoder = VideoEncoder.Create(new VideoEncoderOptions
        {
            CodecName = "libx264",
            Width = width,
            Height = height,
            PixelFormat = AVPixelFormat.YUV420P,
            FrameRate = new AVRational(fps, 1),
            Crf = 30,
            Preset = "ultrafast",
        }))
        using (var muxer = Muxer.Create(output, "mp4"))
        {
            MuxerStream track = muxer.AddVideoStream(encoder);
            muxer.WriteHeader();

            using Frame frame = CreateTestFrame(width, height);
            for (int i = 0; i < frameCount; i++)
            {
                frame.Pts = i;
                frame.TimeBase = encoder.TimeBase;
                encoder.Encode(frame, packet => muxer.WritePacket(track, packet));
            }

            encoder.Flush(packet => muxer.WritePacket(track, packet));
            muxer.WriteTrailer();
        }

        MediaInfo info = MediaInfo.Probe(output);
        Assert.NotNull(info.Video, "output should have a video stream");
        Assert.Equal(width, info.Video!.Width, "encoded width");
        Assert.Equal(height, info.Video.Height, "encoded height");
        Assert.InRange(info.Duration.TotalSeconds, 1.5, 2.5, "encoded duration");

        int decoded = 0;
        using (var demuxer = Demuxer.Open(output))
        using (var decoder = Decoder.Create(demuxer.Info.Video!))
        using (var packet = new Packet())
        {
            while (demuxer.TryReadPacket(packet))
            {
                if (packet.StreamIndex == demuxer.Info.Video!.Index)
                {
                    decoder.Decode(packet, _ => decoded++);
                }
            }

            decoder.Drain(_ => decoded++);
        }

        Assert.InRange(decoded, frameCount - 3, frameCount + 3, "frames after round trip");
    }

    private static unsafe void EncoderRateControlCrossCheck()
    {
        using var encoder = VideoEncoder.Create(new VideoEncoderOptions
        {
            CodecName = "libx264",
            Width = 360,
            Height = 640,
            PixelFormat = AVPixelFormat.YUV420P,
            FrameRate = new AVRational(25, 1),
            TimeBase = new AVRational(1, 25),
            Profile = "baseline",
            Level = 30,
            MaxRate = 700_000,
            BufferSize = 800_000,
            GopSize = 25,
            KeyframeMin = 30,
            SampleAspectRatio = new AVRational(1, 1),
            GlobalHeader = false,
        });

        nint context = encoder.NativePointer;

        Assert.Equal(66, AbiAccess.AVCodecContext_profile(context), "profile should be H.264 baseline");
        Assert.Equal(30, AbiAccess.AVCodecContext_level(context), "level should be 3.0");
        Assert.Equal(700_000L, AbiAccess.AVCodecContext_rc_max_rate(context), "maxrate offset");
        Assert.Equal(800_000, AbiAccess.AVCodecContext_rc_buffer_size(context), "bufsize offset");
        Assert.Equal(25, AbiAccess.AVCodecContext_gop_size(context), "gop offset");

        // keyint_min and aspect have no generated accessor (they are not in the ABI subset), so prove them the
        // way FFmpeg itself sees them: through the AVOption layer.
        byte[] keyintKey = Utf8.Z("keyint_min");
        fixed (byte* key = keyintKey)
        {
            long value = 0;
            Assert.Equal(0, NativeApi.av_opt_get_int(context, key, 0, &value), "av_opt_get_int(keyint_min)");
            Assert.Equal(30L, value, "keyint_min value");
        }

        byte[] aspectKey = Utf8.Z("aspect");
        fixed (byte* key = aspectKey)
        {
            AVRational value = default;
            Assert.Equal(0, NativeApi.av_opt_get_q(context, key, 0, &value), "av_opt_get_q(aspect)");
            Assert.Equal(1, value.num, "aspect numerator");
            Assert.Equal(1, value.den, "aspect denominator");
        }

        int flags = AbiAccess.AVCodecContext_flags(context);
        Assert.True((flags & InteropFlags.CodecGlobalHeader) == 0, "raw H.264 keeps SPS/PPS in-band");
    }

    private static void StreamMuxDemuxRoundTrip()
    {
        const int width = 320;
        const int height = 240;
        const int frameCount = 30;
        const int fps = 30;

        using var buffer = new MemoryStream();

        using (var encoder = VideoEncoder.Create(new VideoEncoderOptions
        {
            CodecName = "libx264",
            Width = width,
            Height = height,
            PixelFormat = AVPixelFormat.YUV420P,
            FrameRate = new AVRational(fps, 1),
            Crf = 30,
            Preset = "ultrafast",
        }))
        using (var muxer = Muxer.Create(buffer, "mp4"))
        {
            Assert.True(muxer.RequiresGlobalHeader, "MP4 should ask the encoder for a global header");

            MuxerStream track = muxer.AddVideoStream(encoder);
            muxer.WriteHeader();

            using Frame frame = CreateTestFrame(width, height);
            for (int i = 0; i < frameCount; i++)
            {
                frame.Pts = i;
                frame.TimeBase = encoder.TimeBase;
                encoder.Encode(frame, packet => muxer.WritePacket(track, packet));
            }

            encoder.Flush(packet => muxer.WritePacket(track, packet));
            muxer.WriteTrailer();
        }

        Assert.True(buffer.Length > 0, "the muxer wrote nothing into the MemoryStream");

        buffer.Position = 0;
        int decoded = 0;

        using (var demuxer = Demuxer.Open(buffer))
        {
            Assert.True(demuxer.Info.FormatName.Contains("mp4", StringComparison.OrdinalIgnoreCase),
                "container: " + demuxer.Info.FormatName);

            MediaStreamInfo video = demuxer.Info.Video ?? throw new TestFailure("no video stream in the memory buffer");
            Assert.Equal(width, video.Width, "width from the in-memory container");
            Assert.Equal(height, video.Height, "height from the in-memory container");

            using var decoder = Decoder.Create(video);
            using var packet = new Packet();
            while (demuxer.TryReadPacket(packet))
            {
                if (packet.StreamIndex == video.Index)
                {
                    decoder.Decode(packet, _ => decoded++);
                }
            }

            decoder.Drain(_ => decoded++);
        }

        Assert.InRange(decoded, frameCount - 2, frameCount + 2, "frames after the in-memory round trip");
    }

    private static void StreamTranscodeToH264()
    {
        // Simulate the upload case: the MP4 is already in memory and exposed as a plain Stream.
        byte[] source = File.ReadAllBytes(SampleVideo);
        using var input = new MemoryStream(source, writable: false);

        using MemoryStream output = H264StreamTranscoder.ToMemoryStream(input);

        Assert.True(output.Length > 0, "the transcode produced no bytes");
        Assert.Equal(0L, output.Position, "ToMemoryStream should rewind the result for the caller");

        byte[] head = new byte[8];
        _ = output.Read(head, 0, head.Length);
        Assert.Equal(0, head[0], "Annex B start code byte 0");
        Assert.Equal(0, head[1], "Annex B start code byte 1");
        Assert.Equal(0, head[2], "Annex B start code byte 2");
        Assert.Equal(1, head[3], "Annex B start code byte 3");
        Assert.Equal(7, head[4] & 0x1F, "the first NAL unit should be an SPS (type 7)");

        output.Position = 0;
        MediaInfo info = MediaInfo.Probe(output);
        Assert.True(info.FormatName.Contains("h264", StringComparison.OrdinalIgnoreCase),
            "container: " + info.FormatName);
        Assert.True(info.Audio is null, "a raw .264 stream must not contain audio");

        MediaStreamInfo video = info.Video ?? throw new TestFailure("no video stream in the H.264 output");
        Assert.Equal("h264", video.CodecName, "codec");
        Assert.Equal(360, video.Width, "output width");
        Assert.Equal(640, video.Height, "output height");
        Assert.Equal(AVPixelFormat.YUV420P, video.PixelFormat, "pixel format");
        Assert.Equal(25, video.FrameRate.num, "frame rate numerator");
        Assert.Equal(1, video.FrameRate.den, "frame rate denominator");
        Assert.Equal(30, video.Level, "H.264 level should be 3.0");
        Assert.Equal(66, video.Profile & 0xFF, "H.264 profile should be baseline");
        Assert.Equal(1, video.SampleAspectRatio.num, "sample aspect ratio numerator");
        Assert.Equal(1, video.SampleAspectRatio.den, "sample aspect ratio denominator");

        output.Position = 0;
        int frames = 0;
        using (var demuxer = Demuxer.Open(output))
        using (var decoder = Decoder.Create(demuxer.Info.Video!))
        using (var packet = new Packet())
        {
            while (demuxer.TryReadPacket(packet))
            {
                if (packet.StreamIndex == demuxer.Info.Video!.Index)
                {
                    decoder.Decode(packet, _ => frames++);
                }
            }

            decoder.Drain(_ => frames++);
        }

        Assert.InRange(frames, 48, 52, "decoded frames of the two second clip converted to 25 fps");
    }

    private static void RtpPublishesVideo()
    {
        const int port = 15104;
        using var capture = new UdpCapture(port);

        string sdpPath = TestEnvironment.Output("rtp-video.sdp");
        File.Delete(sdpPath);

        var watch = Stopwatch.StartNew();
        RtpPublishResult result = RtpPublisher.Publish(SampleVideo, new RtpOptions
        {
            Host = "127.0.0.1",
            VideoPort = port,
            VideoCodec = "libx264",
            AudioCodec = null,
            Width = 320,
            Height = 240,
            FrameRate = 25,
            Crf = 30,
            Preset = "ultrafast",
            SdpFile = sdpPath,
        });
        watch.Stop();

        Thread.Sleep(300);

        Assert.True(capture.Count > 0, "the receiver got no RTP datagrams");
        Assert.InRange(watch.Elapsed.TotalSeconds, 1.5, 8.0, "pacing should stretch a 2s clip to about 2s");
        Assert.InRange(result.VideoFrames, 48, 52, "video frames");
        Assert.NotNull(result.VideoSdp, "video SDP");
        Assert.True(result.VideoSdp!.Contains("m=video", StringComparison.Ordinal),
            "SDP should contain a video media line: " + result.VideoSdp);
        Assert.True(result.VideoSdp.Contains("H264/90000", StringComparison.Ordinal), "SDP rtpmap");
        Assert.True(result.VideoSdp.Contains("sprop-parameter-sets=", StringComparison.Ordinal),
            "SDP should carry the H.264 parameter sets");
        Assert.True(File.Exists(sdpPath), "the SDP file should have been written");
        Assert.True(capture.MaxSize <= 1316, "pkt_size should cap datagrams, saw " + capture.MaxSize);
    }

    private static void RtpPublishesAudioVideo()
    {
        const int videoPort = 15106;
        const int audioPort = 15108;
        using var video = new UdpCapture(videoPort);
        using var audio = new UdpCapture(audioPort);

        string videoSdpPath = TestEnvironment.Output("rtp-av.sdp");
        string audioSdpPath = TestEnvironment.Output("rtp-av.audio.sdp");
        File.Delete(videoSdpPath);
        File.Delete(audioSdpPath);

        RtpPublishResult result = RtpPublisher.Publish(SampleVideo, new RtpOptions
        {
            Host = "127.0.0.1",
            VideoPort = videoPort,
            AudioPort = audioPort,
            Pace = false,
            Width = 320,
            Height = 240,
            FrameRate = 25,
            Crf = 30,
            Preset = "ultrafast",
            SdpFile = videoSdpPath,
        });

        Thread.Sleep(300);

        Assert.True(video.Count > 0, "the video port got no RTP datagrams");
        Assert.True(audio.Count > 0, "the audio port got no RTP datagrams");
        Assert.True(result.AudioPackets > 0, "audio packets");
        Assert.NotNull(result.VideoSdp, "video SDP");
        Assert.NotNull(result.AudioSdp, "audio SDP");
        Assert.True(result.AudioSdp!.Contains("MPEG4-GENERIC", StringComparison.Ordinal),
            "audio SDP should describe AAC: " + result.AudioSdp);
        Assert.True(File.Exists(videoSdpPath), "video SDP file");
        Assert.True(File.Exists(audioSdpPath), "audio SDP file should use the derived name");
    }

    private static void RtpPublishesMpegTs()
    {
        const int port = 15110;
        using var capture = new UdpCapture(port);

        RtpPublishResult result = RtpPublisher.Publish(SampleVideo, new RtpOptions
        {
            Host = "127.0.0.1",
            VideoPort = port,
            Transport = RtpTransport.MpegTsOverRtp,
            Pace = false,
            Width = 320,
            Height = 240,
            FrameRate = 25,
            Crf = 30,
            Preset = "ultrafast",
        });

        Thread.Sleep(300);

        Assert.True(capture.Count > 0, "the receiver got no RTP datagrams");
        Assert.True(result.VideoFrames > 0, "video frames");
        Assert.True(result.AudioPackets > 0, "audio packets should share the PS/RTP session");
        Assert.True(result.VideoSdp is null, "PS over RTP does not get a generated SDP");
    }

    private static void RtpPayloadOptions()
    {
        const int port = 15112;
        using var capture = new UdpCapture(port);

        RtpPublishResult result = RtpPublisher.Publish(SampleVideo, new RtpOptions
        {
            Host = "127.0.0.1",
            VideoPort = port,
            VideoCodec = "libx264",
            AudioCodec = null,
            PayloadSize = 1000,
            PayloadType = 100,
            Pace = false,
            Width = 320,
            Height = 240,
            FrameRate = 25,
            Crf = 30,
            Preset = "ultrafast",
        });

        Thread.Sleep(300);

        byte[]? first = capture.First;
        Assert.NotNull(first, "the receiver got no RTP datagram");
        Assert.True(first!.Length >= 12, "RTP header is too short");
        Assert.Equal(2, first[0] >> 6, "RTP version");
        Assert.Equal(100, first[1] & 0x7F, "payload_type from the muxer option");
        Assert.True(capture.MaxSize <= 1000, "pkt_size from the protocol option, saw " + capture.MaxSize);
        Assert.NotNull(result.VideoSdp, "video SDP");
        Assert.True(result.VideoSdp!.Contains("RTP/AVP 100", StringComparison.Ordinal),
            "SDP should use the configured payload type: " + result.VideoSdp);
    }

    private static void RtpSendTimeout()
    {
        const int port = 15114;
        using var capture = new UdpCapture(port);

        var watch = Stopwatch.StartNew();
        Assert.Throws<TimeoutException>(() => RtpPublisher.Publish(SampleVideo, new RtpOptions
        {
            Host = "127.0.0.1",
            VideoPort = port,
            VideoCodec = "libx264",
            AudioCodec = null,
            Width = 320,
            Height = 240,
            FrameRate = 25,
            Crf = 30,
            Preset = "ultrafast",
            Pace = true,
            SendTimeout = TimeSpan.FromMilliseconds(1),
        }), "a 1 ms stall timeout should abort the publish");
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2),
            "the stall watchdog should stop the publish quickly, took " + watch.Elapsed);
    }

    private static void RtpPublishesFromStream()
    {
        const int port = 15116;
        using var capture = new UdpCapture(port);

        byte[] source = File.ReadAllBytes(SampleVideo);
        using var input = new MemoryStream(source, writable: false);

        RtpPublishResult result = RtpPublisher.Publish(input, new RtpOptions
        {
            Host = "127.0.0.1",
            VideoPort = port,
            VideoCodec = "libx264",
            AudioCodec = null,
            Pace = false,
            Width = 320,
            Height = 240,
            FrameRate = 25,
            Crf = 30,
            Preset = "ultrafast",
            // No SdpFile: the SDP must still come back in the result.
        });

        Thread.Sleep(300);

        Assert.True(capture.Count > 0, "the Stream input produced no RTP datagrams");
        Assert.True(input.Position > 0, "the stream should have been consumed");
        Assert.NotNull(result.VideoSdp, "SDP should be returned without a SdpFile");
        Assert.True(result.VideoSdp!.Contains("m=video", StringComparison.Ordinal),
            "SDP media line: " + result.VideoSdp);
    }

    private static void TranscodeFile()
    {
        string output = TestEnvironment.Output("transcoded.mp4");
        File.Delete(output);

        TranscodeResult result = Transcoder.Transcode(SampleVideo, output, new TranscodeOptions
        {
            Width = 640,
            Height = 360,
            Crf = 30,
            Preset = "ultrafast",
            AudioBitRate = 96_000,
        });

        Assert.True(File.Exists(output), "output file should exist");
        Assert.True(result.OutputBytes > 0, "output should not be empty");
        Assert.InRange(result.Duration.TotalSeconds, 1.7, 2.3, "input duration");
        Assert.InRange(result.VideoFrames, 55, 66, "encoded frames");
        Assert.True(result.AudioPackets > 0, "audio packets");

        MediaInfo info = result.OutputInfo ?? MediaInfo.Probe(output);
        Assert.NotNull(info.Video, "transcoded video stream");
        Assert.Equal(640, info.Video!.Width, "transcoded width");
        Assert.Equal(360, info.Video.Height, "transcoded height");
        Assert.NotNull(info.Audio, "transcoded audio stream");
        Assert.Equal(48_000, info.Audio!.SampleRate, "transcoded audio rate");
        Assert.InRange(info.Duration.TotalSeconds, 1.7, 2.4, "transcoded duration");
    }

    private static unsafe void EncoderOptionsCrossCheck()
    {
        using var encoder = VideoEncoder.Create(new VideoEncoderOptions
        {
            CodecName = "libx264",
            Width = 320,
            Height = 240,
            PixelFormat = AVPixelFormat.YUV420P,
            FrameRate = new AVRational(25, 1),
            BitRate = 2_000_000,
            ThreadCount = 3,
            Preset = "ultrafast",
        });

        nint context = encoder.NativePointer;

        // "b", "threads" and "flags" are AVCodecContext AVOptions (libavcodec/options_table.h), so reading them
        // back through av_opt_get_int proves our generated offsets point at the same fields FFmpeg uses.
        byte[] bitRateKey = Utf8.Z("b");
        byte[] threadsKey = Utf8.Z("threads");
        byte[] flagsKey = Utf8.Z("flags");

        fixed (byte* b = bitRateKey)
        fixed (byte* t = threadsKey)
        fixed (byte* f = flagsKey)
        {
            long optionBitRate = 0;
            long optionThreads = 0;
            long optionFlags = 0;

            Assert.Equal(0, NativeApi.av_opt_get_int(context, b, 0, &optionBitRate), "av_opt_get_int(b)");
            Assert.Equal(0, NativeApi.av_opt_get_int(context, t, 0, &optionThreads), "av_opt_get_int(threads)");
            Assert.Equal(0, NativeApi.av_opt_get_int(context, f, 0, &optionFlags), "av_opt_get_int(flags)");

            Assert.Equal(2_000_000L, optionBitRate, "bit rate seen by FFmpeg");
            Assert.Equal(optionBitRate, AbiAccess.AVCodecContext_bit_rate(context), "bit_rate offset");
            Assert.Equal((int)optionThreads, AbiAccess.AVCodecContext_thread_count(context), "thread_count offset");
            Assert.Equal((int)optionFlags, AbiAccess.AVCodecContext_flags(context), "flags offset");
            Assert.Equal(3, AbiAccess.AVCodecContext_thread_count(context), "thread_count value");

            int flags = AbiAccess.AVCodecContext_flags(context);
            Assert.True((flags & InteropFlags.CodecGlobalHeader) != 0, "global header flag should be set");
            Assert.Equal(320, AbiAccess.AVCodecContext_width(context), "width offset");
            Assert.Equal(240, AbiAccess.AVCodecContext_height(context), "height offset");
            Assert.Equal((int)AVPixelFormat.YUV420P, AbiAccess.AVCodecContext_pix_fmt(context), "pix_fmt offset");
        }
    }
    private static void ParallelDecoders()
    {
        const int workers = 8;
        int[] counts = new int[workers];

        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, index =>
        {
            using var demuxer = Demuxer.Open(SampleVideo);
            MediaStreamInfo stream = demuxer.Info.Video!;
            using var decoder = Decoder.Create(stream);
            using var packet = new Packet();

            int frames = 0;
            while (demuxer.TryReadPacket(packet))
            {
                if (packet.StreamIndex == stream.Index)
                {
                    decoder.Decode(packet, _ => Interlocked.Increment(ref frames));
                }
            }

            decoder.Drain(_ => Interlocked.Increment(ref frames));
            counts[index] = frames;
        });

        int expected = counts[0];
        Assert.True(expected > 50, "each worker should decode the whole clip, got " + expected);
        for (int i = 1; i < counts.Length; i++)
        {
            Assert.Equal(expected, counts[i], $"worker {i} decoded a different number of frames");
        }
    }

    private static void SharedDemuxer()
    {
        using var demuxer = Demuxer.Open(SampleVideo);
        const int workers = 4;
        int total = 0;

        Parallel.For(0, workers, _ =>
        {
            using var packet = new Packet();
            int mine = 0;
            while (demuxer.TryReadPacket(packet))
            {
                mine++;
            }

            Interlocked.Add(ref total, mine);
        });

        using var single = Demuxer.Open(SampleVideo);
        using var probePacket = new Packet();
        int expected = 0;
        while (single.TryReadPacket(probePacket))
        {
            expected++;
        }

        Assert.True(expected > 0, "the reference read produced no packets");
        Assert.Equal(expected, total, "shared reads must return every packet exactly once");
    }

    private static void DisposeSemantics()
    {
        var frame = new Frame();
        frame.Dispose();
        frame.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = frame.Width, "reading a disposed frame");

        var packet = new Packet();
        packet.Dispose();
        packet.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = packet.Size, "reading a disposed packet");

        var demuxer = Demuxer.Open(SampleVideo);
        demuxer.Dispose();
        demuxer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = demuxer.NativePointer, "touching a disposed demuxer");
    }

    private static void MissingFileReportsNoEnt()
    {
        string missing = TestEnvironment.Output("does-not-exist-" + Guid.NewGuid().ToString("N") + ".mp4");
        FFmpegException error = Assert.Throws<FFmpegException>(() => MediaInfo.Probe(missing), "probing a missing file");
        Assert.Equal(FFmpegError.NoSuchFile, error.ErrorCode, "error code should be ENOENT");
        Assert.True(error.Message.Contains("No such file", StringComparison.OrdinalIgnoreCase),
            "message should mention the missing file: " + error.Message);
    }

    private static void PreCancelledToken()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => Demuxer.Open(SampleVideo, new DemuxOptions { CancellationToken = source.Token }),
            "opening with a cancelled token");
    }

    private static void RepeatedDecodeIsBounded()
    {
        long baseline = 0;
        long processBaseline = 0;

        for (int iteration = 0; iteration < 20; iteration++)
        {
            using var demuxer = Demuxer.Open(SampleVideo);
            MediaStreamInfo stream = demuxer.Info.Video!;
            using var decoder = Decoder.Create(stream);
            using var packet = new Packet();
            int frames = 0;

            while (demuxer.TryReadPacket(packet) && frames < 20)
            {
                if (packet.StreamIndex == stream.Index)
                {
                    decoder.Decode(packet, _ => frames++);
                }
            }

            if (iteration == 2)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                baseline = GC.GetTotalMemory(true);
                processBaseline = Process.GetCurrentProcess().WorkingSet64;
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long managed = GC.GetTotalMemory(true);
        long working = Process.GetCurrentProcess().WorkingSet64;

        Assert.True(managed - baseline < 32 * 1024 * 1024,
            $"managed memory grew by {(managed - baseline) / 1024 / 1024} MB over 18 decode passes");
        Assert.True(working - processBaseline < 256 * 1024 * 1024,
            $"working set grew by {(working - processBaseline) / 1024 / 1024} MB over 18 decode passes");
    }

    // ------------------------------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------------------------------

    private static Frame DecodeFirstVideoFrame()
    {
        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Video ?? throw new TestFailure("no video stream");
        using var decoder = Decoder.Create(stream);
        using var packet = new Packet();

        while (demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != stream.Index)
            {
                continue;
            }

            Frame? captured = null;
            decoder.Decode(packet, frame => captured ??= frame.Clone());
            if (captured is not null)
            {
                return captured;
            }
        }

        throw new TestFailure("no video frame could be decoded");
    }

    private static Frame DecodeFirstAudioFrame()
    {
        using var demuxer = Demuxer.Open(SampleVideo);
        MediaStreamInfo stream = demuxer.Info.Audio ?? throw new TestFailure("no audio stream");
        using var decoder = Decoder.Create(stream);
        using var packet = new Packet();

        while (demuxer.TryReadPacket(packet))
        {
            if (packet.StreamIndex != stream.Index)
            {
                continue;
            }

            Frame? captured = null;
            decoder.Decode(packet, frame => captured ??= frame.Clone());
            if (captured is not null)
            {
                return captured;
            }
        }

        throw new TestFailure("no audio frame could be decoded");
    }

    private static Frame CreateTestFrame(int width, int height)
    {
        var frame = new Frame
        {
            Width = width,
            Height = height,
            PixelFormat = AVPixelFormat.YUV420P,
            TimeBase = new AVRational(1, 30),
        };

        frame.AllocateBuffer();
        frame.MakeWritable();

        unsafe
        {
            Span<byte> luma = frame.GetPlaneSpan(0);
            for (int y = 0; y < height; y++)
            {
                Span<byte> row = luma.Slice(y * Math.Abs(frame.GetLineSize(0)), width);
                for (int x = 0; x < width; x++)
                {
                    row[x] = (byte)((x * 255 / width + y * 255 / height) / 2);
                }
            }

            Span<byte> chromaU = frame.GetPlaneSpan(1);
            chromaU.Fill(96);
            Span<byte> chromaV = frame.GetPlaneSpan(2);
            chromaV.Fill(160);
        }

        return frame;
    }

    /// <summary>Receives UDP datagrams on a loopback port in the background so a publish can be measured.</summary>
    private sealed class UdpCapture : IDisposable
    {
        private readonly UdpClient _client;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly List<byte[]> _packets = [];

        public UdpCapture(int port)
        {
            _client = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        UdpReceiveResult result = await _client.ReceiveAsync(_cts.Token);
                        lock (_packets)
                        {
                            _packets.Add(result.Buffer);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (SocketException)
                {
                }
            });
        }

        public int Count
        {
            get { lock (_packets) { return _packets.Count; } }
        }

        public int MaxSize
        {
            get { lock (_packets) { return _packets.Count == 0 ? 0 : _packets.Max(packet => packet.Length); } }
        }

        public byte[]? First
        {
            get { lock (_packets) { return _packets.Count == 0 ? null : _packets[0]; } }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _loop.GetAwaiter().GetResult();
            }
            catch
            {
            }

            _client.Dispose();
            _cts.Dispose();
        }
    }
}
