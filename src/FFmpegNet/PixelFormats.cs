using FFmpegNet.Interop;

namespace FFmpegNet;

/// <summary>
/// Plane geometry helpers for the pixel formats this library produces and consumes.
/// </summary>
/// <remarks>
/// <para>
/// FFmpeg describes pixel formats down to the bit level (log2 chroma subsampling, component counts, bit depth).
/// This helper covers the formats a decoder or the <c>scale</c> filter realistically hands to application code;
/// anything else falls back to "one plane, full size", which is correct for every packed RGB/YUV format and is
/// the safe assumption when the caller only reads plane 0.
/// </para>
/// <para>
/// Getting the number of rows wrong is a classic out-of-bounds bug: for 4:2:0 the chroma planes are half the
/// height, so <c>linesize * height</c> would read past the allocation.
/// </para>
/// </remarks>
public static class PixelFormats
{
    /// <summary>Number of data planes; 1 for packed formats.</summary>
    public static int GetPlaneCount(AVPixelFormat format) => format switch
    {
        AVPixelFormat.YUV420P or AVPixelFormat.YUVJ420P => 3,
        AVPixelFormat.YUV422P or AVPixelFormat.YUVJ422P => 3,
        AVPixelFormat.YUV444P or AVPixelFormat.YUVJ444P => 3,
        AVPixelFormat.YUV420P10LE or AVPixelFormat.YUV420P10BE => 3,
        AVPixelFormat.YUV422P10LE or AVPixelFormat.YUV422P10BE => 3,
        AVPixelFormat.YUV444P10LE or AVPixelFormat.YUV444P10BE => 3,
        AVPixelFormat.YUVA420P => 4,
        AVPixelFormat.NV12 or AVPixelFormat.NV21 => 2,
        AVPixelFormat.GBRP or AVPixelFormat.GBRP10LE or AVPixelFormat.GBRP10BE => 3,
        AVPixelFormat.GRAY8 or AVPixelFormat.GRAY16LE or AVPixelFormat.GRAY16BE => 1,
        AVPixelFormat.RGB24 or AVPixelFormat.BGR24 => 1,
        AVPixelFormat.RGBA or AVPixelFormat.BGRA or AVPixelFormat.ARGB or AVPixelFormat.ABGR => 1,
        AVPixelFormat.RGB0 or AVPixelFormat.RGB48LE or AVPixelFormat.RGB48BE => 1,
        _ => 1,
    };

    /// <summary>Bytes per sample for one component (1 for 8-bit, 2 for 10/16-bit).</summary>
    public static int GetBytesPerComponent(AVPixelFormat format) => format switch
    {
        AVPixelFormat.YUV420P10LE or AVPixelFormat.YUV420P10BE
            or AVPixelFormat.YUV422P10LE or AVPixelFormat.YUV422P10BE
            or AVPixelFormat.YUV444P10LE or AVPixelFormat.YUV444P10BE
            or AVPixelFormat.GBRP10LE or AVPixelFormat.GBRP10BE
            or AVPixelFormat.GRAY16LE or AVPixelFormat.GRAY16BE
            or AVPixelFormat.RGB48LE or AVPixelFormat.RGB48BE => 2,
        _ => 1,
    };

    /// <summary>Height in pixels of a plane.</summary>
    public static int GetPlaneHeight(AVPixelFormat format, int plane, int height)
    {
        if (plane <= 0)
        {
            return height;
        }

        return format switch
        {
            // 4:2:0: chroma planes are half height.
            AVPixelFormat.YUV420P or AVPixelFormat.YUVJ420P or AVPixelFormat.NV12 or AVPixelFormat.NV21 => (height + 1) / 2,
            // 4:2:2: chroma planes keep the full height.
            AVPixelFormat.YUV422P or AVPixelFormat.YUVJ422P => height,
            // 4:2:0 with alpha: the alpha plane is full resolution, chroma is half.
            AVPixelFormat.YUVA420P => plane == 3 ? height : (height + 1) / 2,
            _ => height,
        };
    }

    /// <summary>Width in pixels of a plane.</summary>
    public static int GetPlaneWidth(AVPixelFormat format, int plane, int width)
    {
        if (plane <= 0)
        {
            return width;
        }

        return format switch
        {
            AVPixelFormat.YUV420P or AVPixelFormat.YUVJ420P or AVPixelFormat.YUV422P or AVPixelFormat.YUVJ422P => (width + 1) / 2,
            AVPixelFormat.YUV420P10LE or AVPixelFormat.YUV420P10BE
                or AVPixelFormat.YUV422P10LE or AVPixelFormat.YUV422P10BE => (width + 1) / 2,
            AVPixelFormat.NV12 or AVPixelFormat.NV21 => (width + 1) / 2,
            AVPixelFormat.YUVA420P => plane == 3 ? width : (width + 1) / 2,
            _ => width,
        };
    }

    /// <summary>True when the format stores chroma at half resolution in both directions.</summary>
    public static bool IsYuv420(AVPixelFormat format)
        => format is AVPixelFormat.YUV420P or AVPixelFormat.YUVJ420P or AVPixelFormat.NV12
            or AVPixelFormat.NV21 or AVPixelFormat.YUVA420P or AVPixelFormat.YUV420P10LE or AVPixelFormat.YUV420P10BE;

    /// <summary>True when the format is one of the 8-bit YUV 4:2:0 formats most encoders expect.</summary>
    public static bool IsYuv420P8(AVPixelFormat format)
        => format is AVPixelFormat.YUV420P or AVPixelFormat.YUVJ420P;

    /// <summary>Suggested default pixel format for an encoder of the given codec.</summary>
    public static AVPixelFormat SuggestEncoderFormat(string codecName) => codecName switch
    {
        "libx264" or "libx265" or "libvpx-vp9" or "libvpx" or "libaom-av1" or "libsvtav1" => AVPixelFormat.YUV420P,
        "mjpeg" or "mjpegb" => AVPixelFormat.YUVJ420P,
        "ffv1" or "huffyuv" or "utvideo" => AVPixelFormat.YUV420P,
        _ => AVPixelFormat.YUV420P,
    };
}
