using System.Text;
using FFmpegNet.Interop.Native;

namespace FFmpegNet.Interop;

/// <summary>
/// FFmpeg error codes and helpers.
/// </summary>
/// <remarks>
/// <para>
/// Every libav* function returns a negative value on failure (0 or a positive value on success). The value is
/// <b>not</b> a Win32 error and <b>not</b> a managed exception code: it is a negated errno (-11 for EAGAIN,
/// -22 for EINVAL, ...) or a four character tag such as <c>AVERROR_EOF</c>. Always format it with
/// <see cref="Text"/> (which calls <c>av_strerror</c>) instead of guessing from the number.
/// </para>
/// <para>
/// The four character constants below are computed exactly like FFmpeg's <c>FFERRTAG(a,b,c,d)</c> macro and are
/// asserted against <c>av_strerror</c> by <c>FFmpegRuntime</c>'s self test, so a wrong guess cannot slip through.
/// </para>
/// </remarks>
public static unsafe class FFmpegError
{
    /// <summary>End of file/stream: <c>AVERROR_EOF</c>.</summary>
    public static readonly int EndOfFile = Tag('E', 'O', 'F', ' ');

    /// <summary>The operation must be retried with more input/output: <c>AVERROR(EAGAIN)</c>.</summary>
    public const int TryAgain = -11;

    /// <summary>Invalid argument: <c>AVERROR(EINVAL)</c>.</summary>
    public const int InvalidArgument = -22;

    /// <summary>Out of memory: <c>AVERROR(ENOMEM)</c>.</summary>
    public const int OutOfMemory = -12;

    /// <summary>No such file or directory: <c>AVERROR(ENOENT)</c>.</summary>
    public const int NoSuchFile = -2;

    /// <summary>I/O error: <c>AVERROR(EIO)</c>.</summary>
    public const int IOError = -5;

    /// <summary>The user requested exit (interrupt callback): <c>AVERROR_EXIT</c>.</summary>
    public static readonly int ExitRequested = Tag('E', 'X', 'I', 'T');

    /// <summary>Invalid data found while parsing: <c>AVERROR_INVALIDDATA</c>.</summary>
    public static readonly int InvalidData = Tag('I', 'N', 'D', 'A');

    /// <summary>Bitstream filter not found: <c>AVERROR_BSF_NOT_FOUND</c>.</summary>
    public static readonly int BitstreamFilterNotFound = Tag(0xF8, 'B', 'S', 'F');

    /// <summary>Decoder not found: <c>AVERROR_DECODER_NOT_FOUND</c>.</summary>
    public static readonly int DecoderNotFound = Tag(0xF8, 'D', 'E', 'C');

    /// <summary>Encoder not found: <c>AVERROR_ENCODER_NOT_FOUND</c>.</summary>
    public static readonly int EncoderNotFound = Tag(0xF8, 'E', 'N', 'C');

    /// <summary>Internal bug: <c>AVERROR_BUG</c>.</summary>
    public static readonly int Bug = Tag('B', 'U', 'G', '!');

    /// <summary>Protocol not found: <c>AVERROR_PROTOCOL_NOT_FOUND</c>.</summary>
    public static readonly int ProtocolNotFound = Tag(0xF8, 'P', 'R', 'O');

    /// <summary>Stream not found: <c>AVERROR_STREAM_NOT_FOUND</c>.</summary>
    public static readonly int StreamNotFound = Tag(0xF8, 'S', 'T', 'R');

    /// <summary>Option not found: <c>AVERROR_OPTION_NOT_FOUND</c>.</summary>
    public static readonly int OptionNotFound = Tag(0xF8, 'O', 'P', 'T');

    /// <summary>True when the code means "end of stream" rather than a failure.</summary>
    public static bool IsEndOfFile(int code) => code == EndOfFile;

    /// <summary>True when the code means "retry later" (send/receive API flow control).</summary>
    public static bool IsTryAgain(int code) => code == TryAgain;

    /// <summary>True for any real failure.</summary>
    public static bool IsError(int code) => code < 0 && code != EndOfFile && code != TryAgain;

    /// <summary>Builds a four character tag the same way FFmpeg's <c>FFERRTAG</c> macro does.</summary>
    public static int Tag(char a, char b, char c, char d)
        => unchecked(-(int)((uint)a | (uint)b << 8 | (uint)c << 16 | (uint)d << 24));

    /// <summary>Builds a tag whose first byte is not printable (FFmpeg uses 0xF8 for "not found" errors).</summary>
    public static int Tag(byte a, char b, char c, char d)
        => unchecked(-(int)((uint)a | (uint)b << 8 | (uint)c << 16 | (uint)d << 24));

    /// <summary>
    /// Formats an FFmpeg error code using <c>av_strerror</c>, falling back to a plain number when the native
    /// libraries are not loaded yet.
    /// </summary>
    public static string Text(int code)
    {
        if (code >= 0)
        {
            return "success (" + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";
        }

        if (!NativeApi.IsResolved)
        {
            return "error " + code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var buffer = new byte[256];
        fixed (byte* p = buffer)
        {
            int result = NativeApi.av_strerror(code, p, (nuint)buffer.Length);
            if (result >= 0)
            {
                return Utf8.From(buffer) ?? ("error " + code);
            }
        }

        return "unknown error " + code.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Throws <see cref="FFmpegException"/> when <paramref name="code"/> is a real failure.</summary>
    public static void ThrowIfFailed(int code, string operation)
    {
        if (code < 0 && code != EndOfFile && code != TryAgain)
        {
            throw new FFmpegException(code, operation);
        }
    }
}
