using System.Runtime.InteropServices;
using FFmpegNet.Interop.Native;

namespace FFmpegNet.Interop;

/// <summary>
/// FFmpeg's channel layout descriptor (<c>AVChannelLayout</c>, 24 bytes on x64).
/// </summary>
/// <remarks>
/// <para>
/// Since FFmpeg 6.0 this struct replaced the plain <c>uint64_t channel_layout</c> mask, because the mask cannot
/// describe more than 63 channels or custom layouts. The layout is a tagged union: for the common
/// "native" orders (mono, stereo, 5.1, ...) <see cref="nb_channels"/> plus <see cref="order"/> is enough, and
/// <see cref="mask"/> carries the bit mask; for custom layouts <see cref="mask"/> is a pointer to an array of
/// <c>AVChannelCustom</c>, which must be freed with <c>av_channel_layout_uninit</c>.
/// </para>
/// <para>
/// Because the native API takes <c>AVChannelLayout*</c> and sometimes frees it, the safe pattern is: copy the
/// layout out with <c>av_channel_layout_copy</c> when you need to keep it, and call
/// <c>av_channel_layout_uninit</c> on your copy when done.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct AVChannelLayout
{
    /// <summary><c>AVChannelOrder</c>: 0 = unspecified, 1 = native, 2 = custom, 3 = ambisonic, 4 = unspecified.</summary>
    public int order;

    /// <summary>Number of channels.</summary>
    public int nb_channels;

    /// <summary>Union: the 64-bit speaker mask (native order) or a pointer to custom channel data.</summary>
    public ulong mask;

    /// <summary>Opaque user data (rarely used).</summary>
    public IntPtr opaque;

    /// <summary>Builds the default layout for a channel count (1 = mono, 2 = stereo, 6 = 5.1, ...).</summary>
    public static unsafe AVChannelLayout Default(int channels)
    {
        AVChannelLayout layout = default;
        NativeApi.av_channel_layout_default((IntPtr)(&layout), channels);
        return layout;
    }

    /// <summary>Parses a layout from a name or description, e.g. <c>stereo</c>, <c>5.1</c>, <c>2c</c>.</summary>
    public static unsafe AVChannelLayout FromString(string description)
    {
        AVChannelLayout layout = default;
        byte[] text = Utf8.Z(description);
        fixed (byte* p = text)
        {
            int result = NativeApi.av_channel_layout_from_string((IntPtr)(&layout), p);
            if (result < 0)
            {
                throw new FFmpegException(result, "av_channel_layout_from_string", description);
            }
        }

        return layout;
    }

    /// <summary>Returns a human readable description such as <c>stereo</c> or <c>5.1(side)</c>.</summary>
    public readonly unsafe string Describe()
    {
        if (!NativeApi.IsResolved)
        {
            return nb_channels + " channels";
        }

        var buffer = new byte[128];
        fixed (byte* p = buffer)
        {
            AVChannelLayout self = this;
            int result = NativeApi.av_channel_layout_describe((IntPtr)(&self), p, (nuint)buffer.Length);
            if (result >= 0)
            {
                return Utf8.From(buffer) ?? (nb_channels + " channels");
            }
        }

        return nb_channels + " channels";
    }

    /// <summary>Number of channels.</summary>
    public readonly int Count => nb_channels;

    /// <inheritdoc />
    public override readonly string ToString() => Describe();
}
