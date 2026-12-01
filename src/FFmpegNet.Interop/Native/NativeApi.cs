using System.Runtime.InteropServices;

namespace FFmpegNet.Interop.Native;

/// <summary>
/// Raw bindings to libav*/libsw* exports, resolved by name at runtime.
/// </summary>
/// <remarks>
/// <para>
/// Delegates are used instead of <c>[DllImport]</c> on purpose: the DLL file name carries the ABI major
/// version (<c>avcodec-63.dll</c>), and a DllImport is bound to one exact name. Resolving exports through
/// <see cref="NativeLibrary.TryGetExport"/> keeps one assembly working across FFmpeg 7.1 / 8.x / 9.x builds.
/// The cost is one indirect call, which is noise next to the actual codec work.
/// </para>
/// <para>
/// This type is public for advanced scenarios (custom filters, custom IO, codec enumeration). Normal code
/// should use the higher level wrappers in the <c>FFmpegNet</c> namespace.
/// </para>
/// </remarks>
public static unsafe class NativeApi
{
    private static readonly object Gate = new();
    private static bool _resolved;
    private static readonly List<string> _missing = [];

    /// <summary>Names of exports that were not found in the loaded build (diagnostics).</summary>
    public static IReadOnlyList<string> MissingExports => _missing;

    /// <summary>True after a successful <see cref="Resolve"/>.</summary>
    public static bool IsResolved => _resolved;

    /// <summary>
    /// Resolves every export used by this library. Called by <c>FFmpegRuntime.Initialize</c>.
    /// </summary>
    /// <exception cref="EntryPointNotFoundException">
    /// The loaded build is missing a required export (typically a very old or a stripped build).
    /// </exception>
    public static void Resolve()
    {
        lock (Gate)
        {
            if (_resolved)
            {
                return;
            }

            if (!NativeLibraries.IsLoaded)
            {
                NativeLibraries.Load();
            }

            _missing.Clear();

            // ---- libavutil -------------------------------------------------------------
            Bind(NativeLibraries.AvUtil, "avutil_version", ref avutil_version);
            Bind(NativeLibraries.AvUtil, "av_version_info", ref av_version_info);
            Bind(NativeLibraries.AvUtil, "av_log_set_level", ref av_log_set_level);
            Bind(NativeLibraries.AvUtil, "av_log_set_callback", ref av_log_set_callback);
            Bind(NativeLibraries.AvUtil, "av_log_set_flags", ref av_log_set_flags);
            Bind(NativeLibraries.AvUtil, "av_log_format_line2", ref av_log_format_line2);
            Bind(NativeLibraries.AvUtil, "av_strerror", ref av_strerror);
            Bind(NativeLibraries.AvUtil, "av_malloc", ref av_malloc);
            Bind(NativeLibraries.AvUtil, "av_free", ref av_free);
            Bind(NativeLibraries.AvUtil, "av_frame_alloc", ref av_frame_alloc);
            Bind(NativeLibraries.AvUtil, "av_frame_free", ref av_frame_free);
            Bind(NativeLibraries.AvUtil, "av_frame_unref", ref av_frame_unref);
            Bind(NativeLibraries.AvUtil, "av_frame_ref", ref av_frame_ref);
            Bind(NativeLibraries.AvUtil, "av_frame_clone", ref av_frame_clone);
            Bind(NativeLibraries.AvUtil, "av_frame_get_buffer", ref av_frame_get_buffer);
            Bind(NativeLibraries.AvUtil, "av_frame_make_writable", ref av_frame_make_writable);
            Bind(NativeLibraries.AvUtil, "av_frame_copy", ref av_frame_copy);
            Bind(NativeLibraries.AvUtil, "av_frame_copy_props", ref av_frame_copy_props);
            Bind(NativeLibraries.AvUtil, "av_dict_get", ref av_dict_get);
            Bind(NativeLibraries.AvUtil, "av_dict_set", ref av_dict_set);
            Bind(NativeLibraries.AvUtil, "av_dict_count", ref av_dict_count);
            Bind(NativeLibraries.AvUtil, "av_dict_free", ref av_dict_free);
            Bind(NativeLibraries.AvUtil, "av_channel_layout_default", ref av_channel_layout_default);
            Bind(NativeLibraries.AvUtil, "av_channel_layout_from_string", ref av_channel_layout_from_string);
            Bind(NativeLibraries.AvUtil, "av_channel_layout_uninit", ref av_channel_layout_uninit);
            Bind(NativeLibraries.AvUtil, "av_channel_layout_describe", ref av_channel_layout_describe);
            Bind(NativeLibraries.AvUtil, "av_channel_layout_copy", ref av_channel_layout_copy);
            Bind(NativeLibraries.AvUtil, "av_get_bytes_per_sample", ref av_get_bytes_per_sample);
            Bind(NativeLibraries.AvUtil, "av_samples_get_buffer_size", ref av_samples_get_buffer_size);
            Bind(NativeLibraries.AvUtil, "av_image_get_buffer_size", ref av_image_get_buffer_size);
            Bind(NativeLibraries.AvUtil, "av_image_fill_arrays", ref av_image_fill_arrays);
            Bind(NativeLibraries.AvUtil, "av_image_alloc", ref av_image_alloc);
            Bind(NativeLibraries.AvUtil, "av_opt_set", ref av_opt_set);
            Bind(NativeLibraries.AvUtil, "av_opt_set_int", ref av_opt_set_int);
            Bind(NativeLibraries.AvUtil, "av_opt_set_q", ref av_opt_set_q);
            Bind(NativeLibraries.AvUtil, "av_opt_set_chlayout", ref av_opt_set_chlayout);
            Bind(NativeLibraries.AvUtil, "av_opt_set_dict", ref av_opt_set_dict);
            Bind(NativeLibraries.AvUtil, "av_opt_get_int", ref av_opt_get_int);
            Bind(NativeLibraries.AvUtil, "av_opt_get_q", ref av_opt_get_q);
            Bind(NativeLibraries.AvUtil, "av_opt_get_chlayout", ref av_opt_get_chlayout);
            Bind(NativeLibraries.AvUtil, "av_rescale_q", ref av_rescale_q);
            Bind(NativeLibraries.AvUtil, "av_rescale_q_rnd", ref av_rescale_q_rnd);
            Bind(NativeLibraries.AvUtil, "av_compare_ts", ref av_compare_ts);
            Bind(NativeLibraries.AvUtil, "av_get_sample_fmt_name", ref av_get_sample_fmt_name);
            Bind(NativeLibraries.AvUtil, "av_get_pix_fmt_name", ref av_get_pix_fmt_name);

            // ---- libavcodec ------------------------------------------------------------
            Bind(NativeLibraries.AvCodec, "avcodec_version", ref avcodec_version);
            Bind(NativeLibraries.AvCodec, "avcodec_get_name", ref avcodec_get_name);
            Bind(NativeLibraries.AvCodec, "avcodec_find_decoder", ref avcodec_find_decoder);
            Bind(NativeLibraries.AvCodec, "avcodec_find_decoder_by_name", ref avcodec_find_decoder_by_name);
            Bind(NativeLibraries.AvCodec, "avcodec_find_encoder", ref avcodec_find_encoder);
            Bind(NativeLibraries.AvCodec, "avcodec_find_encoder_by_name", ref avcodec_find_encoder_by_name);
            Bind(NativeLibraries.AvCodec, "av_codec_iterate", ref av_codec_iterate);
            Bind(NativeLibraries.AvCodec, "avcodec_alloc_context3", ref avcodec_alloc_context3);
            Bind(NativeLibraries.AvCodec, "avcodec_free_context", ref avcodec_free_context);
            Bind(NativeLibraries.AvCodec, "avcodec_open2", ref avcodec_open2);
            Bind(NativeLibraries.AvCodec, "avcodec_parameters_to_context", ref avcodec_parameters_to_context);
            Bind(NativeLibraries.AvCodec, "avcodec_parameters_from_context", ref avcodec_parameters_from_context);
            Bind(NativeLibraries.AvCodec, "avcodec_parameters_alloc", ref avcodec_parameters_alloc);
            Bind(NativeLibraries.AvCodec, "avcodec_parameters_free", ref avcodec_parameters_free);
            Bind(NativeLibraries.AvCodec, "avcodec_parameters_copy", ref avcodec_parameters_copy);
            Bind(NativeLibraries.AvCodec, "avcodec_send_packet", ref avcodec_send_packet);
            Bind(NativeLibraries.AvCodec, "avcodec_receive_frame", ref avcodec_receive_frame);
            Bind(NativeLibraries.AvCodec, "avcodec_send_frame", ref avcodec_send_frame);
            Bind(NativeLibraries.AvCodec, "avcodec_receive_packet", ref avcodec_receive_packet);
            Bind(NativeLibraries.AvCodec, "avcodec_flush_buffers", ref avcodec_flush_buffers);
            Bind(NativeLibraries.AvCodec, "av_packet_alloc", ref av_packet_alloc);
            Bind(NativeLibraries.AvCodec, "av_packet_free", ref av_packet_free);
            Bind(NativeLibraries.AvCodec, "av_packet_unref", ref av_packet_unref);
            Bind(NativeLibraries.AvCodec, "av_packet_ref", ref av_packet_ref);
            Bind(NativeLibraries.AvCodec, "av_packet_clone", ref av_packet_clone);
            Bind(NativeLibraries.AvCodec, "av_packet_from_data", ref av_packet_from_data);
            Bind(NativeLibraries.AvCodec, "av_packet_rescale_ts", ref av_packet_rescale_ts);

            // ---- libavformat -----------------------------------------------------------
            Bind(NativeLibraries.AvFormat, "avformat_version", ref avformat_version);
            Bind(NativeLibraries.AvFormat, "avformat_open_input", ref avformat_open_input);
            Bind(NativeLibraries.AvFormat, "avformat_close_input", ref avformat_close_input);
            Bind(NativeLibraries.AvFormat, "avformat_free_context", ref avformat_free_context);
            Bind(NativeLibraries.AvFormat, "avformat_alloc_context", ref avformat_alloc_context);
            Bind(NativeLibraries.AvFormat, "avformat_find_stream_info", ref avformat_find_stream_info);
            Bind(NativeLibraries.AvFormat, "av_find_best_stream", ref av_find_best_stream);
            Bind(NativeLibraries.AvFormat, "av_read_frame", ref av_read_frame);
            Bind(NativeLibraries.AvFormat, "av_seek_frame", ref av_seek_frame);
            Bind(NativeLibraries.AvFormat, "avformat_flush", ref avformat_flush);
            Bind(NativeLibraries.AvFormat, "avformat_alloc_output_context2", ref avformat_alloc_output_context2);
            Bind(NativeLibraries.AvFormat, "avformat_new_stream", ref avformat_new_stream);
            Bind(NativeLibraries.AvFormat, "avformat_write_header", ref avformat_write_header);
            Bind(NativeLibraries.AvFormat, "av_interleaved_write_frame", ref av_interleaved_write_frame);
            Bind(NativeLibraries.AvFormat, "av_write_frame", ref av_write_frame);
            Bind(NativeLibraries.AvFormat, "av_write_trailer", ref av_write_trailer);
            Bind(NativeLibraries.AvFormat, "avio_open", ref avio_open);
            Bind(NativeLibraries.AvFormat, "avio_open2", ref avio_open2);
            Bind(NativeLibraries.AvFormat, "avio_closep", ref avio_closep);
            Bind(NativeLibraries.AvFormat, "avio_alloc_context", ref avio_alloc_context);
            Bind(NativeLibraries.AvFormat, "avio_context_free", ref avio_context_free);
            Bind(NativeLibraries.AvFormat, "avio_flush", ref avio_flush);
            Bind(NativeLibraries.AvFormat, "av_sdp_create", ref av_sdp_create);
            Bind(NativeLibraries.AvFormat, "av_find_input_format", ref av_find_input_format);
            Bind(NativeLibraries.AvFormat, "av_dump_format", ref av_dump_format);
            Bind(NativeLibraries.AvFormat, "avformat_network_init", ref avformat_network_init);

            // ---- libswscale ------------------------------------------------------------
            Bind(NativeLibraries.SwScale, "swscale_version", ref swscale_version);
            Bind(NativeLibraries.SwScale, "sws_getContext", ref sws_getContext);
            Bind(NativeLibraries.SwScale, "sws_freeContext", ref sws_freeContext);
            Bind(NativeLibraries.SwScale, "sws_scale", ref sws_scale);
            Bind(NativeLibraries.SwScale, "sws_scale_frame", ref sws_scale_frame);

            // ---- libswresample ---------------------------------------------------------
            Bind(NativeLibraries.SwResample, "swresample_version", ref swresample_version);
            Bind(NativeLibraries.SwResample, "swr_alloc", ref swr_alloc);
            Bind(NativeLibraries.SwResample, "swr_alloc_set_opts2", ref swr_alloc_set_opts2);
            Bind(NativeLibraries.SwResample, "swr_init", ref swr_init);
            Bind(NativeLibraries.SwResample, "swr_free", ref swr_free);
            Bind(NativeLibraries.SwResample, "swr_convert", ref swr_convert);
            Bind(NativeLibraries.SwResample, "swr_get_delay", ref swr_get_delay);
            Bind(NativeLibraries.SwResample, "swr_close", ref swr_close);

            // ---- libavfilter -----------------------------------------------------------
            Bind(NativeLibraries.AvFilter, "avfilter_version", ref avfilter_version);
            Bind(NativeLibraries.AvFilter, "avfilter_get_by_name", ref avfilter_get_by_name);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_alloc", ref avfilter_graph_alloc);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_free", ref avfilter_graph_free);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_create_filter", ref avfilter_graph_create_filter);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_parse_ptr", ref avfilter_graph_parse_ptr);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_parse2", ref avfilter_graph_parse2);
            Bind(NativeLibraries.AvFilter, "avfilter_link", ref avfilter_link);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_config", ref avfilter_graph_config);
            Bind(NativeLibraries.AvFilter, "av_buffersrc_add_frame_flags", ref av_buffersrc_add_frame_flags);
            Bind(NativeLibraries.AvFilter, "av_buffersink_get_frame", ref av_buffersink_get_frame);
            Bind(NativeLibraries.AvFilter, "avfilter_inout_alloc", ref avfilter_inout_alloc);
            Bind(NativeLibraries.AvFilter, "avfilter_inout_free", ref avfilter_inout_free);
            Bind(NativeLibraries.AvFilter, "avfilter_graph_alloc_filter", ref avfilter_graph_alloc_filter);
            Bind(NativeLibraries.AvFilter, "avfilter_init_str", ref avfilter_init_str);
            Bind(NativeLibraries.AvFilter, "av_filter_iterate", ref av_filter_iterate);

            if (_missing.Count > 0)
            {
                throw new EntryPointNotFoundException(
                    "The loaded FFmpeg build is missing required exports: " + string.Join(", ", _missing) +
                    ". Build FFmpeg with --enable-shared and the standard codecs, or point " +
                    "FFMPEG_NATIVE_DIR at a complete build.");
            }

            _resolved = true;
        }
    }

    private static void Bind<T>(IntPtr library, string name, ref T field) where T : Delegate
    {
        if (NativeLibrary.TryGetExport(library, name, out IntPtr address))
        {
            field = Marshal.GetDelegateForFunctionPointer<T>(address);
        }
        else
        {
            _missing.Add(name);
        }
    }

    /// <summary>Keeps a delegate alive for as long as native code may call it back.</summary>
    private static readonly List<Delegate> CallbackRoots = [];

    /// <summary>Registers a callback delegate so the GC never collects the native thunk.</summary>
    public static void KeepAlive(Delegate callback)
    {
        lock (CallbackRoots)
        {
            CallbackRoots.Add(callback);
        }
    }

    // =================================================================================
    // libavutil
    // =================================================================================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint d_avutil_version();
    public static d_avutil_version avutil_version = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_version_info();
    public static d_av_version_info av_version_info = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_log_set_level(int level);
    public static d_av_log_set_level av_log_set_level = null!;

    /// <summary>void (*av_log_callback)(void *avcl, int level, const char *fmt, va_list vl)</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void d_av_log_callback(IntPtr avcl, int level, IntPtr fmt, IntPtr vl);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void d_av_log_set_callback(d_av_log_callback callback);
    public static d_av_log_set_callback av_log_set_callback = null!;

    /// <summary>The currently installed log callback, kept rooted so the GC cannot collect the thunk.</summary>
    public static d_av_log_callback? CurrentLogCallback;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_log_set_flags(int flags);
    public static d_av_log_set_flags av_log_set_flags = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_log_format_line2(IntPtr ptr, int level, IntPtr fmt, IntPtr vl, byte* line, int lineSize, int* printPrefix);
    public static d_av_log_format_line2 av_log_format_line2 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_strerror(int errnum, byte* errbuf, nuint errbufSize);
    public static d_av_strerror av_strerror = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_malloc(nuint size);
    public static d_av_malloc av_malloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_free(IntPtr ptr);
    public static d_av_free av_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_frame_alloc();
    public static d_av_frame_alloc av_frame_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_frame_free(IntPtr* frame);
    public static d_av_frame_free av_frame_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_frame_unref(IntPtr frame);
    public static d_av_frame_unref av_frame_unref = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_frame_ref(IntPtr dst, IntPtr src);
    public static d_av_frame_ref av_frame_ref = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_frame_clone(IntPtr src);
    public static d_av_frame_clone av_frame_clone = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_frame_get_buffer(IntPtr frame, int align);
    public static d_av_frame_get_buffer av_frame_get_buffer = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_frame_make_writable(IntPtr frame);
    public static d_av_frame_make_writable av_frame_make_writable = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_frame_copy(IntPtr dst, IntPtr src);
    public static d_av_frame_copy av_frame_copy = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_frame_copy_props(IntPtr dst, IntPtr src);
    public static d_av_frame_copy_props av_frame_copy_props = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr d_av_dict_get(IntPtr dict, byte* key, IntPtr prev, int flags);
    public static d_av_dict_get av_dict_get = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_dict_set(IntPtr* dict, byte* key, byte* value, int flags);
    public static d_av_dict_set av_dict_set = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_dict_count(IntPtr dict);
    public static d_av_dict_count av_dict_count = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_dict_free(IntPtr* dict);
    public static d_av_dict_free av_dict_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_channel_layout_default(IntPtr layout, int channels);
    public static d_av_channel_layout_default av_channel_layout_default = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_channel_layout_from_string(IntPtr layout, byte* str);
    public static d_av_channel_layout_from_string av_channel_layout_from_string = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_channel_layout_uninit(IntPtr layout);
    public static d_av_channel_layout_uninit av_channel_layout_uninit = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_channel_layout_describe(IntPtr layout, byte* buf, nuint bufSize);
    public static d_av_channel_layout_describe av_channel_layout_describe = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_channel_layout_copy(IntPtr dst, IntPtr src);
    public static d_av_channel_layout_copy av_channel_layout_copy = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_get_bytes_per_sample(int sampleFmt);
    public static d_av_get_bytes_per_sample av_get_bytes_per_sample = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_samples_get_buffer_size(int* linesize, int nbChannels, int nbSamples, int sampleFmt, int align);
    public static d_av_samples_get_buffer_size av_samples_get_buffer_size = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_image_get_buffer_size(int pixFmt, int width, int height, int align);
    public static d_av_image_get_buffer_size av_image_get_buffer_size = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_image_fill_arrays(IntPtr* dstData, int* dstLinesize, byte* src, int pixFmt, int width, int height, int align);
    public static d_av_image_fill_arrays av_image_fill_arrays = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_image_alloc(IntPtr* pointers, int* linesizes, int width, int height, int pixFmt, int align);
    public static d_av_image_alloc av_image_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_set(IntPtr obj, byte* name, byte* value, int searchFlags);
    public static d_av_opt_set av_opt_set = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_set_int(IntPtr obj, byte* name, long value, int searchFlags);
    public static d_av_opt_set_int av_opt_set_int = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_set_q(IntPtr obj, byte* name, AVRational value, int searchFlags);
    public static d_av_opt_set_q av_opt_set_q = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_set_chlayout(IntPtr obj, byte* name, IntPtr layout, int searchFlags);
    public static d_av_opt_set_chlayout av_opt_set_chlayout = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_set_dict(IntPtr obj, IntPtr* options);
    public static d_av_opt_set_dict av_opt_set_dict = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_get_int(IntPtr obj, byte* name, int searchFlags, long* value);
    public static d_av_opt_get_int av_opt_get_int = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_get_q(IntPtr obj, byte* name, int searchFlags, AVRational* value);
    public static d_av_opt_get_q av_opt_get_q = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_opt_get_chlayout(IntPtr obj, byte* name, int searchFlags, IntPtr layout);
    public static d_av_opt_get_chlayout av_opt_get_chlayout = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate long d_av_rescale_q(long a, AVRational bq, AVRational cq);
    public static d_av_rescale_q av_rescale_q = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate long d_av_rescale_q_rnd(long a, AVRational bq, AVRational cq, int rnd);
    public static d_av_rescale_q_rnd av_rescale_q_rnd = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_compare_ts(long tsA, AVRational tbA, long tsB, AVRational tbB);
    public static d_av_compare_ts av_compare_ts = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_get_sample_fmt_name(int sampleFmt);
    public static d_av_get_sample_fmt_name av_get_sample_fmt_name = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_get_pix_fmt_name(int pixFmt);
    public static d_av_get_pix_fmt_name av_get_pix_fmt_name = null!;

    // =================================================================================
    // libavcodec
    // =================================================================================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint d_avcodec_version();
    public static d_avcodec_version avcodec_version = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_get_name(int codecId);
    public static d_avcodec_get_name avcodec_get_name = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_find_decoder(int codecId);
    public static d_avcodec_find_decoder avcodec_find_decoder = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_find_decoder_by_name(byte* name);
    public static d_avcodec_find_decoder_by_name avcodec_find_decoder_by_name = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_find_encoder(int codecId);
    public static d_avcodec_find_encoder avcodec_find_encoder = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_find_encoder_by_name(byte* name);
    public static d_avcodec_find_encoder_by_name avcodec_find_encoder_by_name = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_codec_iterate(IntPtr* opaque);
    public static d_av_codec_iterate av_codec_iterate = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_alloc_context3(IntPtr codec);
    public static d_avcodec_alloc_context3 avcodec_alloc_context3 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avcodec_free_context(IntPtr* ctx);
    public static d_avcodec_free_context avcodec_free_context = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_open2(IntPtr ctx, IntPtr codec, IntPtr* options);
    public static d_avcodec_open2 avcodec_open2 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_parameters_to_context(IntPtr ctx, IntPtr par);
    public static d_avcodec_parameters_to_context avcodec_parameters_to_context = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_parameters_from_context(IntPtr par, IntPtr ctx);
    public static d_avcodec_parameters_from_context avcodec_parameters_from_context = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avcodec_parameters_alloc();
    public static d_avcodec_parameters_alloc avcodec_parameters_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avcodec_parameters_free(IntPtr* par);
    public static d_avcodec_parameters_free avcodec_parameters_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_parameters_copy(IntPtr dst, IntPtr src);
    public static d_avcodec_parameters_copy avcodec_parameters_copy = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_send_packet(IntPtr ctx, IntPtr packet);
    public static d_avcodec_send_packet avcodec_send_packet = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_receive_frame(IntPtr ctx, IntPtr frame);
    public static d_avcodec_receive_frame avcodec_receive_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_send_frame(IntPtr ctx, IntPtr frame);
    public static d_avcodec_send_frame avcodec_send_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avcodec_receive_packet(IntPtr ctx, IntPtr packet);
    public static d_avcodec_receive_packet avcodec_receive_packet = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avcodec_flush_buffers(IntPtr ctx);
    public static d_avcodec_flush_buffers avcodec_flush_buffers = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_packet_alloc();
    public static d_av_packet_alloc av_packet_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_packet_free(IntPtr* packet);
    public static d_av_packet_free av_packet_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_packet_unref(IntPtr packet);
    public static d_av_packet_unref av_packet_unref = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_packet_ref(IntPtr dst, IntPtr src);
    public static d_av_packet_ref av_packet_ref = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_packet_clone(IntPtr src);
    public static d_av_packet_clone av_packet_clone = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_packet_from_data(IntPtr packet, byte* data, int size);
    public static d_av_packet_from_data av_packet_from_data = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_packet_rescale_ts(IntPtr packet, AVRational src, AVRational dst);
    public static d_av_packet_rescale_ts av_packet_rescale_ts = null!;

    // =================================================================================
    // libavformat
    // =================================================================================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint d_avformat_version();
    public static d_avformat_version avformat_version = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avformat_open_input(IntPtr* ctx, byte* url, IntPtr inputFormat, IntPtr* options);
    public static d_avformat_open_input avformat_open_input = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avformat_close_input(IntPtr* ctx);
    public static d_avformat_close_input avformat_close_input = null!;

    /// <summary>int (*av_interrupt_callback)(void *opaque) 鈥?return non-zero to abort blocking I/O.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_interrupt_callback(IntPtr opaque);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avformat_free_context(IntPtr ctx);
    public static d_avformat_free_context avformat_free_context = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avformat_alloc_context();
    public static d_avformat_alloc_context avformat_alloc_context = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avformat_find_stream_info(IntPtr ctx, IntPtr* options);
    public static d_avformat_find_stream_info avformat_find_stream_info = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_find_best_stream(IntPtr ctx, int type, int wantedStreamNumber, int relatedStream, IntPtr* decoderRet, int flags);
    public static d_av_find_best_stream av_find_best_stream = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_read_frame(IntPtr ctx, IntPtr packet);
    public static d_av_read_frame av_read_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_seek_frame(IntPtr ctx, int streamIndex, long timestamp, int flags);
    public static d_av_seek_frame av_seek_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avformat_flush(IntPtr ctx);
    public static d_avformat_flush avformat_flush = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avformat_alloc_output_context2(IntPtr* ctx, IntPtr outputFormat, byte* formatName, byte* filename);
    public static d_avformat_alloc_output_context2 avformat_alloc_output_context2 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avformat_new_stream(IntPtr ctx, IntPtr codec);
    public static d_avformat_new_stream avformat_new_stream = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avformat_write_header(IntPtr ctx, IntPtr* options);
    public static d_avformat_write_header avformat_write_header = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_interleaved_write_frame(IntPtr ctx, IntPtr packet);
    public static d_av_interleaved_write_frame av_interleaved_write_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_write_frame(IntPtr ctx, IntPtr packet);
    public static d_av_write_frame av_write_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_write_trailer(IntPtr ctx);
    public static d_av_write_trailer av_write_trailer = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avio_open(IntPtr* io, byte* url, int flags);
    public static d_avio_open avio_open = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avio_open2(IntPtr* io, byte* url, int flags, IntPtr interruptCallback, IntPtr* options);
    public static d_avio_open2 avio_open2 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avio_closep(IntPtr* io);
    public static d_avio_closep avio_closep = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr d_avio_alloc_context(byte* buffer, int bufferSize, int writeFlag, IntPtr opaque, IntPtr readPacket, IntPtr writePacket, IntPtr seek);
    public static d_avio_alloc_context avio_alloc_context = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avio_context_free(IntPtr* io);
    public static d_avio_context_free avio_context_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avio_flush(IntPtr io);
    public static d_avio_flush avio_flush = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_av_sdp_create(IntPtr* contexts, int contextCount, byte* buffer, int size);
    public static d_av_sdp_create av_sdp_create = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_find_input_format(byte* shortName);
    public static d_av_find_input_format av_find_input_format = null!;



    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_av_dump_format(IntPtr ctx, int index, byte* url, int isOutput);
    public static d_av_dump_format av_dump_format = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avformat_network_init();
    public static d_avformat_network_init avformat_network_init = null!;

    // =================================================================================
    // libswscale
    // =================================================================================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint d_swscale_version();
    public static d_swscale_version swscale_version = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr d_sws_getContext(int srcW, int srcH, int srcFormat, int dstW, int dstH, int dstFormat, int flags, IntPtr srcFilter, IntPtr dstFilter, double* param);
    public static d_sws_getContext sws_getContext = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_sws_freeContext(IntPtr ctx);
    public static d_sws_freeContext sws_freeContext = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_sws_scale(IntPtr ctx, IntPtr* srcSlice, int* srcStride, int srcSliceY, int srcSliceH, IntPtr* dst, int* dstStride);
    public static d_sws_scale sws_scale = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_sws_scale_frame(IntPtr ctx, IntPtr dst, IntPtr src);
    public static d_sws_scale_frame sws_scale_frame = null!;

    // =================================================================================
    // libswresample
    // =================================================================================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint d_swresample_version();
    public static d_swresample_version swresample_version = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_swr_alloc();
    public static d_swr_alloc swr_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_swr_alloc_set_opts2(IntPtr* ctx, IntPtr outLayout, int outSampleFmt, int outSampleRate,
                                              IntPtr inLayout, int inSampleFmt, int inSampleRate, int logOffset, IntPtr logCtx);
    public static d_swr_alloc_set_opts2 swr_alloc_set_opts2 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_swr_init(IntPtr ctx);
    public static d_swr_init swr_init = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_swr_free(IntPtr* ctx);
    public static d_swr_free swr_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_swr_convert(IntPtr ctx, IntPtr* output, int outCount, IntPtr* input, int inCount);
    public static d_swr_convert swr_convert = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate long d_swr_get_delay(IntPtr ctx, long baseValue);
    public static d_swr_get_delay swr_get_delay = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_swr_close(IntPtr ctx);
    public static d_swr_close swr_close = null!;

    // =================================================================================
    // libavfilter
    // =================================================================================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate uint d_avfilter_version();
    public static d_avfilter_version avfilter_version = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avfilter_get_by_name(byte* name);
    public static d_avfilter_get_by_name avfilter_get_by_name = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avfilter_graph_alloc();
    public static d_avfilter_graph_alloc avfilter_graph_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avfilter_graph_free(IntPtr* graph);
    public static d_avfilter_graph_free avfilter_graph_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avfilter_graph_create_filter(IntPtr* filterCtx, IntPtr filter, byte* name, byte* args, IntPtr opaque, IntPtr graph);
    public static d_avfilter_graph_create_filter avfilter_graph_create_filter = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avfilter_graph_parse_ptr(IntPtr graph, byte* filters, IntPtr* inputs, IntPtr* outputs, IntPtr logCtx);
    public static d_avfilter_graph_parse_ptr avfilter_graph_parse_ptr = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avfilter_graph_parse2(IntPtr graph, byte* filters, IntPtr* inputs, IntPtr* outputs);
    public static d_avfilter_graph_parse2 avfilter_graph_parse2 = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int d_avfilter_link(IntPtr source, uint sourcePad, IntPtr destination, uint destinationPad);
    public static d_avfilter_link avfilter_link = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avfilter_graph_config(IntPtr graph, IntPtr logCtx);
    public static d_avfilter_graph_config avfilter_graph_config = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_buffersrc_add_frame_flags(IntPtr ctx, IntPtr frame, int flags);
    public static d_av_buffersrc_add_frame_flags av_buffersrc_add_frame_flags = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_av_buffersink_get_frame(IntPtr ctx, IntPtr frame);
    public static d_av_buffersink_get_frame av_buffersink_get_frame = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avfilter_inout_alloc();
    public static d_avfilter_inout_alloc avfilter_inout_alloc = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void d_avfilter_inout_free(IntPtr* inout);
    public static d_avfilter_inout_free avfilter_inout_free = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_avfilter_graph_alloc_filter(IntPtr graph, IntPtr filter, byte* name);
    public static d_avfilter_graph_alloc_filter avfilter_graph_alloc_filter = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int d_avfilter_init_str(IntPtr ctx, byte* args);
    public static d_avfilter_init_str avfilter_init_str = null!;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate IntPtr d_av_filter_iterate(IntPtr* opaque);
    public static d_av_filter_iterate av_filter_iterate = null!;
}
