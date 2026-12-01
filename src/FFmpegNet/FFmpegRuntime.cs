using System.Runtime.CompilerServices;
using FFmpegNet.Interop;
using FFmpegNet.Interop.Native;

namespace FFmpegNet;

/// <summary>Options for <see cref="FFmpegRuntime.Initialize"/>.</summary>
public sealed class FFmpegOptions
{
    /// <summary>
    /// Directory containing the FFmpeg DLLs. Defaults to the <c>FFMPEG_NATIVE_DIR</c> environment
    /// variable and then the application directory.
    /// </summary>
    public string? NativeDirectory { get; set; }

    /// <summary>Minimum level forwarded to <see cref="FFmpegRuntime.LogReceived"/>.</summary>
    public LogLevel LogLevel { get; set; } = LogLevel.Warning;

    /// <summary>
    /// Run the ABI self test at startup. It validates that the struct offsets generated from the headers match
    /// the loaded binaries by allocating a real frame and checking the values the library writes back.
    /// Keep this on: it turns a silent memory corruption into a clear exception.
    /// </summary>
    public bool RunSelfTest { get; set; } = true;
}

/// <summary>Information about the loaded FFmpeg build.</summary>
public sealed class FFmpegBuildInfo
{
    /// <summary>Version string such as <c>n9.0.2-963-g4d831360c9-20261125</c>.</summary>
    public string Version { get; init; } = "";

    /// <summary>libavutil major version.</summary>
    public int AvUtilMajor { get; init; }

    /// <summary>libavcodec major version.</summary>
    public int AvCodecMajor { get; init; }

    /// <summary>libavformat major version.</summary>
    public int AvFormatMajor { get; init; }

    /// <summary>libavfilter major version.</summary>
    public int AvFilterMajor { get; init; }

    /// <summary>Name of the ABI profile the offsets were generated from, e.g. <c>9.0</c>.</summary>
    public string AbiProfile { get; init; } = "";

    /// <summary>Directory the DLLs were loaded from.</summary>
    public string NativeDirectory { get; init; } = "";

    /// <summary>DLL file names that were loaded.</summary>
    public IReadOnlyList<string> Libraries { get; init; } = [];

    /// <inheritdoc />
    public override string ToString()
        => $"{Version} (lavu {AvUtilMajor}, lavc {AvCodecMajor}, lavf {AvFormatMajor}, lavfi {AvFilterMajor}, ABI {AbiProfile})";
}

/// <summary>A log record forwarded from FFmpeg.</summary>
public readonly struct FFmpegLogMessage
{
    /// <summary>Creates a log message.</summary>
    public FFmpegLogMessage(LogLevel level, string message)
    {
        Level = level;
        Message = message;
    }

    /// <summary>Severity.</summary>
    public LogLevel Level { get; }

    /// <summary>Formatted text (already prefixed by FFmpeg with the component name).</summary>
    public string Message { get; }

    /// <inheritdoc />
    public override string ToString() => $"[{Level}] {Message}";
}

/// <summary>
/// Process-wide entry point: loads the native libraries, verifies the ABI and bridges FFmpeg's log system.
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="Initialize"/> once before using any other type. The call is idempotent and thread safe;
/// later calls with different options are ignored (the native libraries cannot be unloaded safely).
/// </para>
/// <para>
/// <b>Why an explicit initialization?</b> A P/Invoke layer that resolves exports at runtime cannot fail lazily
/// in a predictable way: a missing export would otherwise surface as an <c>EntryPointNotFoundException</c> deep
/// inside a decode loop. Initializing up front turns configuration problems into one clear exception with a
/// message that says which DLL is missing or which FFmpeg version is unsupported.
/// </para>
/// </remarks>
public static class FFmpegRuntime
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static FFmpegOptions _options = new();
    private static FFmpegBuildInfo? _build;

    /// <summary>Raised for every FFmpeg log record at or above the configured level.</summary>
    /// <remarks>
    /// The handler can be called from any thread, including FFmpeg's internal worker threads. Keep it fast and
    /// never throw: an exception escaping a native callback terminates the process.
    /// </remarks>
    public static event Action<FFmpegLogMessage>? LogReceived;

    /// <summary>True after a successful <see cref="Initialize"/>.</summary>
    public static bool IsInitialized => _initialized;

    /// <summary>The loaded build information.</summary>
    public static FFmpegBuildInfo Build => _build ?? throw new InvalidOperationException("FFmpegRuntime.Initialize() has not been called.");

    /// <summary>The options the runtime was initialized with.</summary>
    public static FFmpegOptions Options => _options;

    /// <summary>Loads FFmpeg and validates the ABI.</summary>
    /// <param name="options">Optional configuration; defaults are fine for most callers.</param>
    /// <exception cref="DllNotFoundException">The FFmpeg DLLs were not found.</exception>
    /// <exception cref="EntryPointNotFoundException">The build is missing a required export.</exception>
    /// <exception cref="FFmpegUnsupportedVersionException">The build's ABI has no generated offset table.</exception>
    public static void Initialize(FFmpegOptions? options = null)
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            _options = options ?? new FFmpegOptions();

            NativeLibraries.Load(_options.NativeDirectory);
            NativeApi.Resolve();

            int lavu = (int)(NativeApi.avutil_version() >> 16);
            int lavc = (int)(NativeApi.avcodec_version() >> 16);
            int lavf = (int)(NativeApi.avformat_version() >> 16);
            int lavfi = (int)(NativeApi.avfilter_version() >> 16);

            if (!Abi.Select(lavu, lavc, lavf, lavfi))
            {
                throw new FFmpegUnsupportedVersionException(
                    $"FFmpeg lavu {lavu} / lavc {lavc} / lavf {lavf} / lavfi {lavfi} has no generated ABI table. " +
                    "Regenerate it with tools/gen_abi.py against the matching headers (see docs).");
            }

            var libraries = NativeLibraries.LoadedFiles
                .Select(pair => Path.GetFileName(pair.Value))
                .ToList();

            _build = new FFmpegBuildInfo
            {
                Version = Utf8.From(NativeApi.av_version_info()) ?? "unknown",
                AvUtilMajor = lavu,
                AvCodecMajor = lavc,
                AvFormatMajor = lavf,
                AvFilterMajor = lavfi,
                AbiProfile = $"{lavu}.{lavc}",
                NativeDirectory = NativeLibraries.Directory,
                Libraries = libraries,
            };

            InstallLogBridge(_options.LogLevel);
            _ = NativeApi.avformat_network_init();

            if (_options.RunSelfTest)
            {
                AbiSelfTest.RunOrThrow(_build);
            }

            _initialized = true;
        }
    }

    /// <summary>Changes the log level at runtime (no re-initialization needed).</summary>
    public static void SetLogLevel(LogLevel level)
    {
        EnsureInitialized();
        NativeApi.av_log_set_level((int)level);
    }

    /// <summary>Forces initialization if the caller forgot, so simple use cases work.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EnsureInitialized()
    {
        if (!_initialized)
        {
            Initialize();
        }
    }

    private static void InstallLogBridge(LogLevel level)
    {
        NativeApi.av_log_set_level((int)level);
        // AV_LOG_SKIP_REPEATED keeps a broken decoder from flooding the log.
        NativeApi.av_log_set_flags(1);

        var callback = new NativeApi.d_av_log_callback(OnNativeLog);
        NativeApi.CurrentLogCallback = callback;
        NativeApi.av_log_set_callback(callback);
    }

    private static unsafe void OnNativeLog(nint avcl, int level, nint fmt, nint vl)
    {
        try
        {
            Action<FFmpegLogMessage>? handler = LogReceived;
            if (handler is null || level > (int)_options.LogLevel)
            {
                return;
            }

            if (fmt == 0)
            {
                return;
            }

            byte* buffer = stackalloc byte[1024];
            int printPrefix = 1;
            int written = NativeApi.av_log_format_line2(avcl, level, fmt, vl, buffer, 1024, &printPrefix);
            if (written <= 0)
            {
                return;
            }

            string text = Utf8.From(new ReadOnlySpan<byte>(buffer, Math.Min(written, 1023))).TrimEnd();
            handler(new FFmpegLogMessage((LogLevel)level, text));
        }
        catch
        {
            // Never let a managed exception unwind into native code.
        }
    }
}

/// <summary>Thrown when the loaded FFmpeg build has no generated ABI table.</summary>
public sealed class FFmpegUnsupportedVersionException : Exception
{
    /// <summary>Creates the exception.</summary>
    public FFmpegUnsupportedVersionException(string message)
        : base(message)
    {
    }
}
