using System.Runtime.InteropServices;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>
/// Bridges a managed <see cref="Stream"/> to an FFmpeg <c>AVIOContext</c> so that containers can be read from and
/// written to memory instead of a file path.
/// </summary>
/// <remarks>
/// <para>
/// <c>avio_alloc_context</c> wants C function pointers plus an opaque pointer. The three delegates are static and
/// rooted for the process lifetime (FFmpeg stores the raw pointers), and the opaque pointer is a
/// <see cref="GCHandle"/> to this instance, which keeps the <see cref="Stream"/> alive while FFmpeg uses it.
/// </para>
/// <para>
/// <b>Seeking.</b> A stream that supports <see cref="Stream.CanSeek"/> gets a seek callback, which MP4/MOV needs
/// (the <c>moov</c> index is usually at the end) and which MP4 output needs (the muxer patches the header after
/// writing). <c>Demuxer.Open(Stream)</c> therefore rejects non-seekable input; a non-seekable output still
/// works for strictly sequential containers such as raw H.264.
/// </para>
/// <para>
/// <b>Ownership.</b> FFmpeg takes ownership of the <c>av_malloc</c>'d buffer; this wrapper frees the context with
/// <c>avio_context_free</c> (which frees the buffer) and never touches the managed stream's lifetime. The caller
/// keeps responsibility for disposing the stream.
/// </para>
/// </remarks>
internal sealed unsafe class StreamIoContext : IDisposable
{
    /// <summary>Size of the AVIO buffer; 32 KB matches FFmpeg's own default for file I/O.</summary>
    private const int DefaultBufferSize = 32 * 1024;

    private const int AVSEEK_SIZE = 0x10000;
    private const int AVSEEK_FORCE = 0x20000;

    private const int EIO = 5;
    private const int ENOSYS = 38;
    private const int EINVAL = 22;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadDelegateSignature(IntPtr opaque, byte* buffer, int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteDelegateSignature(IntPtr opaque, byte* buffer, int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long SeekDelegateSignature(IntPtr opaque, long offset, int whence);

    // Rooted for the process lifetime: FFmpeg keeps the raw function pointers.
    private static readonly ReadDelegateSignature ReadDelegate = OnRead;
    private static readonly WriteDelegateSignature WriteDelegate = OnWrite;
    private static readonly SeekDelegateSignature SeekDelegate = OnSeek;
    private static readonly nint ReadPointer = Marshal.GetFunctionPointerForDelegate(ReadDelegate);
    private static readonly nint WritePointer = Marshal.GetFunctionPointerForDelegate(WriteDelegate);
    private static readonly nint SeekPointer = Marshal.GetFunctionPointerForDelegate(SeekDelegate);

    private readonly Stream _stream;
    private readonly bool _canSeek;
    private readonly GCHandle _self;
    private nint _io;

    private StreamIoContext(Stream stream)
    {
        _stream = stream;
        _canSeek = stream.CanSeek;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>The raw <c>AVIOContext*</c> (do not free).</summary>
    public nint NativePointer => _io;

    /// <summary>Creates an AVIO that pulls bytes from <paramref name="stream"/>.</summary>
    public static StreamIoContext CreateRead(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Create(stream, write: false);
    }

    /// <summary>Creates an AVIO that pushes bytes into <paramref name="stream"/>.</summary>
    public static StreamIoContext CreateWrite(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Create(stream, write: true);
    }

    private static StreamIoContext Create(Stream stream, bool write)
    {
        var context = new StreamIoContext(stream);

        nint buffer = NativeApi.av_malloc(DefaultBufferSize);
        if (buffer == 0)
        {
            context.Dispose();
            throw new OutOfMemoryException("av_malloc returned NULL for the AVIO buffer.");
        }

        nint io = NativeApi.avio_alloc_context(
            (byte*)buffer,
            DefaultBufferSize,
            write ? 1 : 0,
            GCHandle.ToIntPtr(context._self),
            write ? 0 : ReadPointer,
            write ? WritePointer : 0,
            context._canSeek ? SeekPointer : 0);

        if (io == 0)
        {
            // avio_alloc_context did not take ownership on failure.
            NativeApi.av_free(buffer);
            context.Dispose();
            throw new OutOfMemoryException("avio_alloc_context returned NULL.");
        }

        context._io = io;
        return context;
    }

    /// <summary>Flushes buffered output bytes into the stream (write mode).</summary>
    public void Flush()
    {
        if (_io != 0)
        {
            NativeApi.avio_flush(_io);
        }
    }

    private static StreamIoContext? FromOpaque(nint opaque)
        => opaque == 0 ? null : GCHandle.FromIntPtr(opaque).Target as StreamIoContext;

    private static int OnRead(nint opaque, byte* buffer, int size)
    {
        try
        {
            StreamIoContext? context = FromOpaque(opaque);
            if (context is null || size <= 0)
            {
                return 0;
            }

            // A single Stream.Read may return fewer bytes than asked for (network streams, pipes). Fill the
            // whole AVIO buffer so FFmpeg does not mistake a short read for end of file.
            var destination = new Span<byte>(buffer, size);
            int total = 0;
            while (total < size)
            {
                int read = context._stream.Read(destination[total..]);
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            // libavformat only sets AVIOContext.eof_reached for AVERROR_EOF; returning 0 means "zero bytes
            // available right now" and makes readers such as the raw H.264 demuxer retry forever.
            return total > 0 ? total : FFmpegError.EndOfFile;
        }
        catch
        {
            // Never let a managed exception unwind into native code.
            return -EIO;
        }
    }

    private static int OnWrite(nint opaque, byte* buffer, int size)
    {
        try
        {
            StreamIoContext? context = FromOpaque(opaque);
            if (context is null)
            {
                return -EIO;
            }

            if (size > 0)
            {
                context._stream.Write(new ReadOnlySpan<byte>(buffer, size));
            }

            return size;
        }
        catch
        {
            return -EIO;
        }
    }

    private static long OnSeek(nint opaque, long offset, int whence)
    {
        try
        {
            StreamIoContext? context = FromOpaque(opaque);
            if (context is null)
            {
                return -EIO;
            }

            int mode = whence & ~AVSEEK_FORCE;
            if (mode == AVSEEK_SIZE)
            {
                return context._canSeek ? context._stream.Length : -ENOSYS;
            }

            if (!context._canSeek)
            {
                return -ENOSYS;
            }

            SeekOrigin origin = mode switch
            {
                0 => SeekOrigin.Begin,
                1 => SeekOrigin.Current,
                2 => SeekOrigin.End,
                _ => (SeekOrigin)(-1),
            };

            if ((int)origin < 0)
            {
                return -EINVAL;
            }

            context._stream.Seek(offset, origin);
            return context._stream.Position;
        }
        catch
        {
            return -EIO;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_io != 0)
        {
            nint io = _io;
            _io = 0;
            // Frees the AVIOContext and the buffer allocated above.
            NativeApi.avio_context_free(&io);
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }
}
