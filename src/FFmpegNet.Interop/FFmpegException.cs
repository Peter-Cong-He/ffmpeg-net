namespace FFmpegNet.Interop;

/// <summary>
/// Raised when a libav* call returns a negative error code.
/// </summary>
/// <remarks>
/// The message carries three things that matter when debugging: what we were doing, FFmpeg's own description
/// of the error (via <c>av_strerror</c>) and the numeric code, because the same text can come from several
/// codes and bug reports need the number.
/// </remarks>
public sealed class FFmpegException : Exception
{
    /// <summary>Creates an exception for an FFmpeg error code.</summary>
    /// <param name="errorCode">The negative code returned by FFmpeg.</param>
    /// <param name="operation">The operation that failed, e.g. <c>avformat_open_input</c>.</param>
    /// <param name="detail">Optional extra context (file name, codec, ...).</param>
    public FFmpegException(int errorCode, string operation, string? detail = null)
        : base(BuildMessage(errorCode, operation, detail))
    {
        ErrorCode = errorCode;
        Operation = operation;
    }

    /// <summary>The negative FFmpeg error code.</summary>
    public int ErrorCode { get; }

    /// <summary>The operation that failed.</summary>
    public string Operation { get; }

    private static string BuildMessage(int errorCode, string operation, string? detail)
    {
        string text = FFmpegError.Text(errorCode);
        string suffix = string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")";
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{operation} failed{suffix}: {text} [{(errorCode)}]");
    }
}
