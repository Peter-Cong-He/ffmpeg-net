using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>
/// Pixel format conversion and scaling through <c>libswscale</c>.
/// </summary>
/// <remarks>
/// <para>
/// An <c>SwsContext</c> caches filter coefficients and internal tables for one exact
/// (source size/format 鈫?destination size/format) tuple. Reusing an instance across frames of the same
/// dimensions is much faster than creating one per frame; it must not be used with different dimensions, and it
/// must not be used from two threads at once (the context mutates internal state).
/// </para>
/// <para>
/// Choose the scaler for the direction: <see cref="InteropFlags.SwsBicubic"/> is a good general default,
/// <see cref="InteropFlags.SwsArea"/> is better for heavy downscaling, <see cref="InteropFlags.SwsLanczos"/>
/// costs more but keeps detail when downscaling a lot.
/// </para>
/// </remarks>
public sealed unsafe class VideoScaler : IDisposable
{
    private readonly object _gate = new();
    private SwsContextHandle _handle;
    private bool _disposed;

    private VideoScaler(SwsContextHandle handle, int sourceWidth, int sourceHeight, AVPixelFormat sourceFormat,
        int width, int height, AVPixelFormat format)
    {
        _handle = handle;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        SourceFormat = sourceFormat;
        Width = width;
        Height = height;
        Format = format;
    }

    /// <summary>Source width the scaler was built for.</summary>
    public int SourceWidth { get; }

    /// <summary>Source height.</summary>
    public int SourceHeight { get; }

    /// <summary>Source pixel format.</summary>
    public AVPixelFormat SourceFormat { get; }

    /// <summary>Destination width.</summary>
    public int Width { get; }

    /// <summary>Destination height.</summary>
    public int Height { get; }

    /// <summary>Destination pixel format.</summary>
    public AVPixelFormat Format { get; }

    /// <summary>Creates a scaler.</summary>
    /// <param name="sourceWidth">Input width.</param>
    /// <param name="sourceHeight">Input height.</param>
    /// <param name="sourceFormat">Input pixel format.</param>
    /// <param name="width">Output width.</param>
    /// <param name="height">Output height.</param>
    /// <param name="format">Output pixel format.</param>
    /// <param name="flags">SWS_* flags; <see cref="InteropFlags.SwsBicubic"/> is a good default.</param>
    public static VideoScaler Create(
        int sourceWidth, int sourceHeight, AVPixelFormat sourceFormat,
        int width, int height, AVPixelFormat format,
        int flags = InteropFlags.SwsBicubic)
    {
        FFmpegRuntime.EnsureInitialized();

        if (sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceWidth), "Dimensions must be positive.");
        }

        nint context = NativeApi.sws_getContext(
            sourceWidth, sourceHeight, (int)sourceFormat,
            width, height, (int)format,
            flags, 0, 0, null);

        if (context == 0)
        {
            throw new FFmpegException(
                FFmpegError.InvalidArgument,
                "sws_getContext",
                $"{sourceWidth}x{sourceHeight} {sourceFormat} -> {width}x{height} {format}");
        }

        return new VideoScaler(new SwsContextHandle(context), sourceWidth, sourceHeight, sourceFormat, width, height, format);
    }

    /// <summary>Converts <paramref name="source"/> into a new frame (caller owns it).</summary>
    public Frame Convert(Frame source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            ThrowIfDisposed();
            var destination = new Frame
            {
                Width = Width,
                Height = Height,
                PixelFormat = Format,
            };

            destination.AllocateBuffer();
            Convert(source, destination);
            return destination;
        }
    }

    /// <summary>Converts <paramref name="source"/> into an already allocated <paramref name="destination"/>.</summary>
    public unsafe void Convert(Frame source, Frame destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        lock (_gate)
        {
            ThrowIfDisposed();
            if (destination.Width != Width || destination.Height != Height || destination.PixelFormat != Format)
            {
                throw new ArgumentException(
                    $"Destination frame is {destination.Width}x{destination.Height} {destination.PixelFormat}, " +
                    $"scaler produces {Width}x{Height} {Format}.", nameof(destination));
            }

            IntPtr* sourceData = stackalloc IntPtr[4];
            int* sourceStride = stackalloc int[4];
            IntPtr* destinationData = stackalloc IntPtr[4];
            int* destinationStride = stackalloc int[4];

            for (int plane = 0; plane < 4; plane++)
            {
                sourceData[plane] = source.GetDataPointer(plane);
                sourceStride[plane] = source.GetLineSize(plane);
                destinationData[plane] = destination.GetDataPointer(plane);
                destinationStride[plane] = destination.GetLineSize(plane);
            }

            int rows = NativeApi.sws_scale(
                _handle.DangerousGetHandle(),
                sourceData, sourceStride,
                0, source.Height,
                destinationData, destinationStride);

            if (rows < 0)
            {
                throw new FFmpegException(rows, "sws_scale");
            }

            // swscale does not set timestamps; carry them over so muxing keeps correct timing.
            destination.Pts = source.Pts;
            destination.TimeBase = source.TimeBase;
            destination.IsKeyFrame = source.IsKeyFrame;
        }
    }

    /// <summary>Converts a frame to a managed BGRA buffer (ready for WPF/System.Drawing/PNG encoders).</summary>
    public byte[] ConvertToBgra(Frame source, out int stride)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            ThrowIfDisposed();
            using var converted = Convert(source);
            stride = Math.Abs(converted.GetLineSize(0));
            nint data = converted.GetDataPointer(0);
            var buffer = new byte[stride * Height];
            unsafe
            {
                new ReadOnlySpan<byte>((void*)data, buffer.Length).CopyTo(buffer);
            }

            return buffer;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _handle.Dispose();
        }
    }
}

/// <summary>
/// Sample rate / channel layout / sample format conversion through <c>libswresample</c>.
/// </summary>
/// <remarks>
/// <para>
/// The resampler keeps an internal delay line, so output timestamps are not simply scaled input timestamps: the
/// produced sample count differs from <c>input * ratio</c> by the buffered amount.
/// </para>
/// <para>
/// Threading: one instance per thread, calls serialized (the context is stateful).
/// </para>
/// </remarks>
public sealed unsafe class AudioResampler : IDisposable
{
    private readonly object _gate = new();
    private SwrContextHandle _handle;
    private bool _disposed;

    private AudioResampler(SwrContextHandle handle, int inputRate, AVSampleFormat inputFormat, AVChannelLayout inputLayout,
        int outputRate, AVSampleFormat outputFormat, AVChannelLayout outputLayout)
    {
        _handle = handle;
        InputRate = inputRate;
        InputFormat = inputFormat;
        InputLayout = inputLayout;
        OutputRate = outputRate;
        OutputFormat = outputFormat;
        OutputLayout = outputLayout;
    }

    /// <summary>Input sample rate in Hz.</summary>
    public int InputRate { get; }

    /// <summary>Input sample format.</summary>
    public AVSampleFormat InputFormat { get; }

    /// <summary>Input channel layout.</summary>
    public AVChannelLayout InputLayout { get; }

    /// <summary>Output sample rate in Hz.</summary>
    public int OutputRate { get; }

    /// <summary>Output sample format.</summary>
    public AVSampleFormat OutputFormat { get; }

    /// <summary>Output channel layout.</summary>
    public AVChannelLayout OutputLayout { get; }

    /// <summary>Creates a resampler.</summary>
    public static unsafe AudioResampler Create(
        int inputRate, AVSampleFormat inputFormat, AVChannelLayout inputLayout,
        int outputRate, AVSampleFormat outputFormat, AVChannelLayout outputLayout)
    {
        FFmpegRuntime.EnsureInitialized();
        if (inputRate <= 0 || outputRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputRate), "Sample rates must be positive.");
        }

        AVChannelLayout inLayout = inputLayout;
        AVChannelLayout outLayout = outputLayout;
        if (inLayout.nb_channels <= 0)
        {
            inLayout = AVChannelLayout.Default(2);
        }

        if (outLayout.nb_channels <= 0)
        {
            outLayout = AVChannelLayout.Default(2);
        }

        nint context = NativeApi.swr_alloc();
        if (context == 0)
        {
            throw new OutOfMemoryException("swr_alloc returned NULL.");
        }

        try
        {
            nint local = context;
            int result = NativeApi.swr_alloc_set_opts2(
                &local,
                (nint)(&outLayout), (int)outputFormat, outputRate,
                (nint)(&inLayout), (int)inputFormat, inputRate,
                0, 0);

            if (result < 0)
            {
                throw new FFmpegException(result, "swr_alloc_set_opts2");
            }

            result = NativeApi.swr_init(local);
            if (result < 0)
            {
                throw new FFmpegException(result, "swr_init");
            }

            return new AudioResampler(new SwrContextHandle(local), inputRate, inputFormat, inLayout,
                outputRate, outputFormat, outLayout);
        }
        catch
        {
            nint tmp = context;
            NativeApi.swr_free(&tmp);
            throw;
        }
    }

    /// <summary>Number of output samples an input of <paramref name="inputSamples"/> can produce (upper bound).</summary>
    public int GetOutputSampleCount(int inputSamples)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            long estimate = (long)inputSamples * OutputRate / InputRate + 256;
            return (int)Math.Min(estimate, int.MaxValue);
        }
    }

    /// <summary>Converts one audio frame into a newly allocated frame (caller owns it).</summary>
    public unsafe Frame Convert(Frame input)
    {
        ArgumentNullException.ThrowIfNull(input);
        lock (_gate)
        {
            ThrowIfDisposed();
            int capacity = GetOutputSampleCountUnlocked(input.SampleCount);
            var output = new Frame
            {
                SampleFormat = OutputFormat,
                SampleRate = OutputRate,
                ChannelLayout = OutputLayout,
                SampleCount = capacity,
            };

            output.AllocateBuffer();

            nint inputPlanes = AbiAccess.AVFrame_extended_data(input.NativePointer);
            if (inputPlanes == 0)
            {
                inputPlanes = input.NativePointer + Abi.AVFrame__data;
            }

            nint outputPlanes = AbiAccess.AVFrame_extended_data(output.NativePointer);
            if (outputPlanes == 0)
            {
                outputPlanes = output.NativePointer + Abi.AVFrame__data;
            }

            int produced = NativeApi.swr_convert(
                _handle.DangerousGetHandle(),
                (nint*)outputPlanes, capacity,
                (nint*)inputPlanes, input.SampleCount);

            if (produced < 0)
            {
                output.Dispose();
                throw new FFmpegException(produced, "swr_convert");
            }

            output.SampleCount = produced;
            output.TimeBase = new AVRational(1, OutputRate);
            output.Pts = input.Pts == Frame.NoPts
                ? Frame.NoPts
                : NativeApi.av_rescale_q(input.Pts, new AVRational(1, InputRate), new AVRational(1, OutputRate));

            return output;
        }
    }

    /// <summary>Drains samples buffered inside the resampler at end of stream.</summary>
    public unsafe Frame? Drain()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int capacity = GetOutputSampleCountUnlocked(OutputRate / 10);
            var output = new Frame
            {
                SampleFormat = OutputFormat,
                SampleRate = OutputRate,
                ChannelLayout = OutputLayout,
                SampleCount = capacity,
            };

            output.AllocateBuffer();

            nint outputPlanes = AbiAccess.AVFrame_extended_data(output.NativePointer);
            if (outputPlanes == 0)
            {
                outputPlanes = output.NativePointer + Abi.AVFrame__data;
            }

            int produced = NativeApi.swr_convert(_handle.DangerousGetHandle(), (nint*)outputPlanes, capacity, null, 0);
            if (produced <= 0)
            {
                output.Dispose();
                return null;
            }

            output.SampleCount = produced;
            output.TimeBase = new AVRational(1, OutputRate);
            return output;
        }
    }

    private int GetOutputSampleCountUnlocked(int inputSamples)
        => (int)Math.Min((long)inputSamples * OutputRate / InputRate + 256, int.MaxValue);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _handle.Dispose();
        }
    }
}
