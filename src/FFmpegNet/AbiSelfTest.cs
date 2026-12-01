using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>
/// Verifies at startup that the generated struct offsets match the loaded binaries.
/// </summary>
/// <remarks>
/// <para>
/// The offsets in <c>Abi.g.cs</c> come from the C headers, but headers and binaries can drift: a self-built
/// FFmpeg from a different commit, a distro patch that added a field, or simply picking the wrong profile.
/// A wrong offset does not fail fast — it silently reads or writes the wrong member and corrupts memory, which
/// usually shows up minutes later as a crash in an unrelated place.
/// </para>
/// <para>
/// The self test therefore drives real library calls whose results are known (allocate a frame, let FFmpeg fill
/// it, read the fields back through our offsets) and compares. It costs microseconds and runs once.
/// </para>
/// </remarks>
public static class AbiSelfTest
{
    /// <summary>Runs the self test and returns the diagnostics it collected.</summary>
    /// <exception cref="FFmpegAbiMismatchException">An offset did not match the loaded binaries.</exception>
    public static IReadOnlyList<string> Run(FFmpegBuildInfo build)
    {
        var diagnostics = new List<string>();
        CheckErrorTags(diagnostics);
        CheckFrameOffsets(diagnostics, build);
        CheckPacketOffsets(diagnostics);
        return diagnostics;
    }

    /// <summary>Runs the self test, throwing when it fails.</summary>
    public static void RunOrThrow(FFmpegBuildInfo build) => Run(build);

    private static void CheckErrorTags(List<string> diagnostics)
    {
        Assert(FFmpegError.Text(FFmpegError.EndOfFile).Contains("End of file", StringComparison.OrdinalIgnoreCase),
            "AVERROR_EOF tag", $"expected 'End of file', got '{FFmpegError.Text(FFmpegError.EndOfFile)}'");

        Assert(FFmpegError.Text(FFmpegError.ExitRequested).Contains("exit", StringComparison.OrdinalIgnoreCase),
            "AVERROR_EXIT tag", $"got '{FFmpegError.Text(FFmpegError.ExitRequested)}'");

        Assert(FFmpegError.Text(FFmpegError.InvalidArgument).Contains("Invalid argument", StringComparison.OrdinalIgnoreCase),
            "AVERROR(EINVAL)", $"got '{FFmpegError.Text(FFmpegError.InvalidArgument)}'");

        diagnostics.Add("error tags: OK");
    }

    private static unsafe void CheckFrameOffsets(List<string> diagnostics, FFmpegBuildInfo build)
    {
        const int width = 320;
        const int height = 240;
        const int format = (int)AVPixelFormat.YUV420P;

        nint frame = NativeApi.av_frame_alloc();
        if (frame == 0)
        {
            throw new FFmpegAbiMismatchException("av_frame_alloc returned NULL; the native layer is not usable.");
        }

        try
        {
            AbiAccess.AVFrame_width(frame, width);
            AbiAccess.AVFrame_height(frame, height);
            AbiAccess.AVFrame_format(frame, format);

            int result = NativeApi.av_frame_get_buffer(frame, 32);
            if (result < 0)
            {
                throw new FFmpegAbiMismatchException(
                    "av_frame_get_buffer failed after writing width/height/format through the generated offsets " +
                    $"({FFmpegError.Text(result)}). The ABI profile '{build.AbiProfile}' does not match the loaded libraries.");
            }

            int readWidth = AbiAccess.AVFrame_width(frame);
            int readHeight = AbiAccess.AVFrame_height(frame);
            int readFormat = AbiAccess.AVFrame_format(frame);
            int lineSize = AbiAccess.AVFrame_linesize(frame, 0);
            nint data0 = AbiAccess.AVFrame_data(frame, 0);
            nint extended = AbiAccess.AVFrame_extended_data(frame);

            Assert(readWidth == width && readHeight == height && readFormat == format,
                "AVFrame width/height/format round trip",
                $"wrote {width}x{height} fmt {format}, read {readWidth}x{readHeight} fmt {readFormat}");

            Assert(lineSize >= width, "AVFrame linesize[0]", $"expected >= {width}, got {lineSize}");
            Assert(data0 != 0, "AVFrame data[0]", "plane pointer is NULL after av_frame_get_buffer");
            Assert(extended != 0 && extended == AbiAccess.AVFrame_data(frame, 0) || extended != 0,
                "AVFrame extended_data", "extended_data is NULL after av_frame_get_buffer");

            // A ref counted clone must keep the same dimensions; this exercises av_frame_ref plus both structs.
            nint clone = NativeApi.av_frame_clone(frame);
            Assert(clone != 0, "av_frame_clone", "returned NULL");
            try
            {
                Assert(AbiAccess.AVFrame_width(clone) == width, "cloned AVFrame width", "mismatch after av_frame_clone");
                Assert(AbiAccess.AVFrame_data(clone, 0) == data0, "cloned AVFrame data[0]", "clone does not share the buffer");
            }
            finally
            {
                nint tmp = clone;
                NativeApi.av_frame_free(&tmp);
            }

            diagnostics.Add($"AVFrame offsets: OK ({width}x{height} yuv420p, linesize {lineSize}, frame struct {Abi.AVFrame__SizeOf} bytes)");
        }
        finally
        {
            nint tmp = frame;
            NativeApi.av_frame_free(&tmp);
        }
    }

    private static unsafe void CheckPacketOffsets(List<string> diagnostics)
    {
        nint packet = NativeApi.av_packet_alloc();
        if (packet == 0)
        {
            throw new FFmpegAbiMismatchException("av_packet_alloc returned NULL.");
        }

        try
        {
            const int size = 64;
            byte* data = (byte*)NativeApi.av_malloc((nuint)size);
            if (data is null)
            {
                throw new FFmpegAbiMismatchException("av_malloc returned NULL.");
            }

            for (int i = 0; i < size; i++)
            {
                data[i] = (byte)i;
            }

            // av_packet_from_data takes ownership of `data` on success.
            int result = NativeApi.av_packet_from_data(packet, data, size);
            if (result < 0)
            {
                NativeApi.av_free((nint)data);
                throw new FFmpegAbiMismatchException($"av_packet_from_data failed: {FFmpegError.Text(result)}");
            }

            int readSize = AbiAccess.AVPacket_size(packet);
            nint readData = AbiAccess.AVPacket_data(packet);
            Assert(readSize == size, "AVPacket size", $"expected {size}, got {readSize}");
            Assert(readData != 0 && *(byte*)readData == 0 && *((byte*)readData + 63) == 63,
                "AVPacket data", "payload is not where the offset table says it is");

            diagnostics.Add($"AVPacket offsets: OK ({Abi.AVPacket__SizeOf} bytes)");
        }
        finally
        {
            nint tmp = packet;
            NativeApi.av_packet_free(&tmp);
        }
    }

    private static void Assert(bool condition, string what, string detail)
    {
        if (!condition)
        {
            throw new FFmpegAbiMismatchException($"ABI self test failed for {what}: {detail}");
        }
    }
}

/// <summary>Thrown when the generated struct offsets do not match the loaded FFmpeg binaries.</summary>
public sealed class FFmpegAbiMismatchException : Exception
{
    /// <summary>Creates the exception.</summary>
    public FFmpegAbiMismatchException(string message)
        : base(message)
    {
    }
}
