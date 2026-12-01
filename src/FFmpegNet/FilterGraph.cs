using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>
/// A libavfilter graph: <c>buffer</c> source 閳?filter chain 閳?<c>buffersink</c>.
/// </summary>
/// <remarks>
/// <para>
/// Filters are described with FFmpeg's own syntax (<c>scale=640:360,fps=15,hue=s=0</c>), which means the whole
/// <c>-vf</c> vocabulary is available without a .NET wrapper per filter. The source and sink are configured with
/// the input's real properties; get them from the decoded frame or the stream info.
/// </para>
/// <para>
/// <b>Threading.</b> A graph is stateful (frame queues inside each filter) and is not thread safe; one graph per
/// pipeline stage. Filters may spawn their own worker threads (e.g. <c>scale</c> with slice threading), which is
/// internal and safe.
/// </para>
/// </remarks>
public sealed unsafe class FilterGraph : IDisposable
{
    private readonly object _gate = new();
    private FilterGraphHandle _handle;
    private nint _sourceContext;
    private nint _sinkContext;
    private bool _disposed;

    private FilterGraph(FilterGraphHandle handle, nint sourceContext, nint sinkContext)
    {
        _handle = handle;
        _sourceContext = sourceContext;
        _sinkContext = sinkContext;
    }

    /// <summary>Creates a video filter graph.</summary>
    /// <param name="width">Input width.</param>
    /// <param name="height">Input height.</param>
    /// <param name="format">Input pixel format.</param>
    /// <param name="timeBase">Input time base.</param>
    /// <param name="frameRate">Input frame rate.</param>
    /// <param name="filters">Filter chain description, e.g. <c>scale=640:-2,fps=15</c>.</param>
    /// <param name="sinkArguments">Optional sink constraints, e.g. <c>pix_fmts=yuv420p</c>.</param>
    public static FilterGraph CreateVideo(
        int width, int height, AVPixelFormat format, AVRational timeBase, AVRational frameRate,
        string filters, string? sinkArguments = null)
    {
        string source = $"video_size={width}x{height}:pix_fmt={(int)format}:time_base={timeBase.num}/{timeBase.den}:frame_rate={frameRate.num}/{frameRate.den}";
        return Create(source, filters, sinkArguments ?? "");
    }

    /// <summary>Creates an audio filter graph.</summary>
    /// <param name="sampleRate">Input sample rate.</param>
    /// <param name="format">Input sample format.</param>
    /// <param name="layout">Input channel layout.</param>
    /// <param name="timeBase">Input time base (usually 1/sampleRate).</param>
    /// <param name="filters">Filter chain description, e.g. <c>volume=0.5,aresample=44100</c>.</param>
    /// <param name="sinkArguments">Optional sink constraints.</param>
    public static FilterGraph CreateAudio(
        int sampleRate, AVSampleFormat format, AVChannelLayout layout, AVRational timeBase,
        string filters, string? sinkArguments = null)
    {
        string channelLayout = layout.Describe();
        string source = $"sample_rate={sampleRate}:sample_fmt={(int)format}:channel_layout={channelLayout}:time_base={timeBase.num}/{timeBase.den}";
        return Create(source, filters, sinkArguments ?? "");
    }

    private static unsafe FilterGraph Create(string sourceArguments, string filters, string sinkArguments)
    {
        FFmpegRuntime.EnsureInitialized();

        nint graph = NativeApi.avfilter_graph_alloc();
        if (graph == 0)
        {
            throw new OutOfMemoryException("avfilter_graph_alloc returned NULL.");
        }

        nint inputFilter = GetFilter("buffer");
        nint outputFilter = GetFilter("buffersink");

        nint source = 0;
        nint sink = 0;
        nint inputs = 0;
        nint outputs = 0;

        try
        {
            // Pin real locals: `fixed (byte* p = Utf8.Z(...))` would pin a temporary that the GC is free
            // to move/reclaim once the expression's value is no longer referenced.
            byte[] sourceNameBytes = Utf8.Z("in");
            byte[] sourceArgsBytes = Utf8.Z(sourceArguments);
            fixed (byte* namePtr = sourceNameBytes)
            fixed (byte* argsPtr = sourceArgsBytes)
            {
                int result = NativeApi.avfilter_graph_create_filter(&source, inputFilter, namePtr, argsPtr, 0, graph);
                if (result < 0)
                {
                    throw new FFmpegException(result, "avfilter_graph_create_filter", "buffer " + sourceArguments);
                }
            }

            byte[] sinkNameBytes = Utf8.Z("out");
            byte[] sinkArgsBytes = Utf8.Z(sinkArguments);
            fixed (byte* namePtr = sinkNameBytes)
            fixed (byte* argsPtr = sinkArgsBytes)
            {
                int result = NativeApi.avfilter_graph_create_filter(&sink, outputFilter, namePtr, argsPtr, 0, graph);
                if (result < 0)
                {
                    throw new FFmpegException(result, "avfilter_graph_create_filter", "buffersink " + sinkArguments);
                }
            }

            nint graphObject = 0;

            byte[] descriptionBytes = Utf8.Z(filters);
            fixed (byte* description = descriptionBytes)
            {
                // parse2 returns the open ends of the parsed chain instead of consuming caller-built
                // AVFilterInOut lists. Those lists have to be linked by hand, but the API is far less
                // error prone: `avfilter_graph_parse_ptr` takes ownership of the caller's lists and its
                // failure mode is a corrupted heap rather than an error code.
                int result = NativeApi.avfilter_graph_parse2(graph, description, &inputs, &outputs);
                if (result < 0)
                {
                    throw new FFmpegException(result, "avfilter_graph_parse2", filters);
                }
            }

            for (nint node = inputs; node != 0; node = AbiAccess.AVFilterInOut_next(node))
            {
                nint context = AbiAccess.AVFilterInOut_filter_ctx(node);
                uint pad = (uint)AbiAccess.AVFilterInOut_pad_idx(node);
                int link = NativeApi.avfilter_link(source, 0, context, pad);
                if (link < 0)
                {
                    throw new FFmpegException(link, "avfilter_link", "buffer -> " + filters);
                }
            }

            for (nint node = outputs; node != 0; node = AbiAccess.AVFilterInOut_next(node))
            {
                nint context = AbiAccess.AVFilterInOut_filter_ctx(node);
                uint pad = (uint)AbiAccess.AVFilterInOut_pad_idx(node);
                int link = NativeApi.avfilter_link(context, pad, sink, 0);
                if (link < 0)
                {
                    throw new FFmpegException(link, "avfilter_link", filters + " -> buffersink");
                }
            }

            if (inputs != 0)
            {
                NativeApi.avfilter_inout_free(&inputs);
            }

            if (outputs != 0)
            {
                NativeApi.avfilter_inout_free(&outputs);
            }

            int configure = NativeApi.avfilter_graph_config(graph, 0);
            if (configure < 0)
            {
                throw new FFmpegException(configure, "avfilter_graph_config", filters);
            }

            graphObject = graph;
            graph = 0; // ownership moved to the handle below
            return new FilterGraph(new FilterGraphHandle(graphObject), source, sink);
        }
        catch
        {
            if (inputs != 0)
            {
                NativeApi.avfilter_inout_free(&inputs);
            }

            if (outputs != 0)
            {
                NativeApi.avfilter_inout_free(&outputs);
            }

            if (graph != 0)
            {
                NativeApi.avfilter_graph_free(&graph);
            }

            throw;
        }
    }

    private static nint GetFilter(string name)
    {
        byte[] bytes = Utf8.Z(name);
        unsafe
        {
            fixed (byte* p = bytes)
            {
                nint filter = NativeApi.avfilter_get_by_name(p);
                if (filter == 0)
                {
                    throw new FFmpegException(FFmpegError.BitstreamFilterNotFound, "avfilter_get_by_name", name);
                }

                return filter;
            }
        }
    }

    /// <summary>Pushes a frame into the graph (null flushes the graph after the last frame).</summary>
    public void SendFrame(Frame? frame)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            int result = NativeApi.av_buffersrc_add_frame_flags(
                _sourceContext,
                frame is null ? 0 : frame.NativePointer,
                InteropFlags.BufferSrcKeepRef);

            if (result < 0 && result != FFmpegError.EndOfFile)
            {
                throw new FFmpegException(result, "av_buffersrc_add_frame_flags");
            }
        }
    }

    /// <summary>Pulls a filtered frame, or null when the graph needs more input.</summary>
    public Frame? ReceiveFrame()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var frame = new Frame();
            int result = NativeApi.av_buffersink_get_frame(_sinkContext, frame.NativePointer);
            if (result >= 0)
            {
                return frame;
            }

            frame.Dispose();
            if (result == FFmpegError.TryAgain || result == FFmpegError.EndOfFile)
            {
                return null;
            }

            throw new FFmpegException(result, "av_buffersink_get_frame");
        }
    }

    /// <summary>Convenience: sends one frame and collects every frame the graph produces.</summary>
    public IReadOnlyList<Frame> Process(Frame frame)
    {
        SendFrame(frame);
        var result = new List<Frame>();
        while (true)
        {
            Frame? output = ReceiveFrame();
            if (output is null)
            {
                break;
            }

            result.Add(output);
        }

        return result;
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
