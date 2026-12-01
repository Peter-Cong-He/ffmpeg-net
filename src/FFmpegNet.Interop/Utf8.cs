using System.Runtime.InteropServices;
using System.Text;

namespace FFmpegNet.Interop;

/// <summary>
/// UTF-8 helpers for passing strings to FFmpeg and reading them back.
/// </summary>
/// <remarks>
/// FFmpeg is strictly UTF-8. Passing a .NET <c>string</c> straight to a <c>char*</c> parameter relies on
/// platform marshalling; doing it explicitly keeps the encoding, the buffer lifetime and the null terminator
/// obvious, and avoids surprises on paths with non-ASCII characters.
/// </remarks>
public static unsafe class Utf8
{
    /// <summary>Encodes a string as a null terminated UTF-8 byte array.</summary>
    public static byte[] Z(string value)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        var buffer = new byte[count + 1];
        Encoding.UTF8.GetBytes(value, buffer);
        buffer[count] = 0;
        return buffer;
    }

    /// <summary>Reads a null terminated UTF-8 string, or null for a null pointer.</summary>
    public static string? From(IntPtr pointer) => pointer == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pointer);

    /// <summary>Reads a null terminated UTF-8 byte pointer.</summary>
    public static string? From(byte* pointer) => pointer is null ? null : Marshal.PtrToStringUTF8((IntPtr)pointer);

    /// <summary>Copies a native UTF-8 buffer into a managed string.</summary>
    public static string From(ReadOnlySpan<byte> buffer)
    {
        int length = buffer.IndexOf((byte)0);
        return Encoding.UTF8.GetString(length < 0 ? buffer : buffer[..length]);
    }
}
