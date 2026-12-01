using System.Diagnostics;
using System.Globalization;
using FFmpegNet;
using FFmpegNet.Interop;

namespace FFmpegNet.DirectoryToH264;

/// <summary>
/// Converts an MP4 file, or every MP4 in a directory, into a raw H.264 Annex B stream that is written into a
/// <see cref="MemoryStream"/> and never touches the disk.
/// </summary>
/// <remarks>
/// Usage:
///   FFmpegNet.DirectoryToH264 &lt;inputPath&gt; [--out &lt;dir&gt;] [--recursive]
///                              [--width &lt;px&gt;] [--height &lt;px&gt;] [--fps &lt;n&gt;]
///                              [--crf &lt;n&gt;] [--preset &lt;name&gt;] [--tune &lt;name&gt;]
///                              [--native &lt;dir&gt;]
///
/// &lt;inputPath&gt; is either one .mp4 file or a directory containing .mp4 files.
/// </remarks>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        CommandLine commandLine;
        try
        {
            commandLine = CommandLine.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            PrintUsage();
            return 1;
        }

        // Missing the positional argument is the most common mistake when starting from an IDE. Handle it
        // without throwing so a debugger configured to break on thrown exceptions does not stop here.
        if (commandLine.InputPath.Length == 0)
        {
            Console.Error.WriteLine("Missing <inputPath>.");
            Console.Error.WriteLine();
            PrintUsage();
            return 1;
        }

        // The native DLLs are not copied into the output directory, so locate them explicitly. The library
        // also honours FFMPEG_NATIVE_DIR and the application directory when NativeDirectory is null.
        string? nativeDirectory = ResolveNativeDirectory(commandLine.NativeDirectory);

        try
        {
            FFmpegRuntime.Initialize(new FFmpegOptions
            {
                NativeDirectory = nativeDirectory,
                LogLevel = LogLevel.Warning,
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Could not initialize FFmpeg: " + ex.Message);
            Console.Error.WriteLine("Set FFMPEG_NATIVE_DIR to the folder that contains avcodec-*.dll, " +
                                    "or pass --native <dir>.");
            return 2;
        }

        // The input can be a single .mp4 file, or a directory that is scanned for .mp4 files.
        (IReadOnlyList<string> Files, string BaseDirectory, bool IsFile) input;
        try
        {
            input = ResolveInput(commandLine.InputPath, commandLine.Recursive);
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        IReadOnlyList<string> files = input.Files;
        string inputBaseDirectory = input.BaseDirectory;
        bool inputIsFile = input.IsFile;

        var options = new H264ConversionOptions
        {
            Width = commandLine.Width,
            Height = commandLine.Height,
            FrameRate = commandLine.FrameRate,
            Crf = commandLine.Crf,
            Preset = commandLine.Preset,
            Tune = commandLine.Tune,
        };

        Console.WriteLine("FFmpeg   : " + FFmpegRuntime.Build);
        Console.WriteLine("native   : " + FFmpegRuntime.Build.NativeDirectory);
        Console.WriteLine("input    : " + Path.GetFullPath(commandLine.InputPath) +
                          (inputIsFile ? " (file)" : commandLine.Recursive ? " (recursive)" : " (directory)"));
        Console.WriteLine("settings : " + DescribeSettings(options));
        Console.WriteLine("files    : " + files.Count + " MP4 file(s)");
        Console.WriteLine();

        if (files.Count == 0)
        {
            Console.Error.WriteLine("No .mp4 files found.");
            return 2;
        }

        int succeeded = 0;
        int failed = 0;
        long totalBytes = 0;
        var totalWatch = Stopwatch.StartNew();

        for (int i = 0; i < files.Count; i++)
        {
            string path = files[i];
            Console.WriteLine($"[{i + 1}/{files.Count}] {Path.GetFileName(path)}");

            try
            {
                // The conversion writes into a MemoryStream and returns it positioned at 0.
                using ConvertedVideo video = H264DirectoryConverter.Convert(path, options);

                MediaStreamInfo source = video.SourceVideo;
                Console.WriteLine(
                    $"  source : {source.CodecName} {source.Width}x{source.Height}, " +
                    $"{source.FrameRate.ToDouble():0.###} fps, {video.Stats.Duration.TotalSeconds:0.00} s");
                Console.WriteLine(
                    $"  memory : {video.Stats.VideoFrames} frames -> {FormatBytes(video.Length)} " +
                    $"H.264 Annex B ({video.Stats.Elapsed.TotalMilliseconds:0} ms)");

                // Best-effort proof that the buffer really is an H.264 stream: probe it and look at the first
                // Annex B start code. A production program could skip this to save a few milliseconds.
                MediaInfo output = H264DirectoryConverter.ProbeOutput(video.H264);
                MediaStreamInfo? outputVideo = output.Video;
                string description = outputVideo is null
                    ? output.FormatName
                    : $"{output.FormatName}: {outputVideo.CodecName} {outputVideo.Width}x{outputVideo.Height} " +
                      $"{outputVideo.PixelFormat}";

                // A raw .264 stream has no container timestamps, so FFmpeg's h264 demuxer reports its default
                // 25 fps here even when the bitstream is 30 fps; only dimensions/codec are meaningful.
                int nalType = ReadFirstNalType(video.H264);
                Console.WriteLine($"  verify : {description}; first NAL {NalName(nalType)} ({nalType})");

                if (commandLine.OutputDirectory is not null)
                {
                    // Optional: keep a copy on disk so an external player can inspect the bytes. The conversion
                    // itself still produced the stream in memory; this only reads from that MemoryStream.
                    string target = GetOutputPath(inputBaseDirectory, commandLine.OutputDirectory, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                    video.H264.Position = 0;
                    using (FileStream file = File.Create(target))
                    {
                        video.H264.CopyTo(file);
                    }

                    video.H264.Position = 0;
                    Console.WriteLine($"  saved  : {target}");
                }

                totalBytes += video.Length;
                succeeded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                Console.Error.WriteLine("  failed : " + ex.Message);
            }
        }

        totalWatch.Stop();
        Console.WriteLine();
        Console.WriteLine(
            $"{succeeded} converted, {failed} failed; {FormatBytes(totalBytes)} of H.264 produced " +
            $"in {totalWatch.Elapsed.TotalSeconds:0.0} s.");

        return failed == 0 ? 0 : 3;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("FFmpegNet.DirectoryToH264 - convert an MP4 file, or a folder of MP4s, to H.264 in memory");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  FFmpegNet.DirectoryToH264 <inputPath> [options]");
        Console.WriteLine();
        Console.WriteLine("  <inputPath> is one .mp4 file, or a directory containing .mp4 files.");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --out <dir>       also save each stream as <name>.264 (for inspection)");
        Console.WriteLine("  -r, --recursive   include subdirectories");
        Console.WriteLine("  --width <px>      output width  (default: source width, rounded down to even)");
        Console.WriteLine("  --height <px>     output height (default: source height, rounded down to even)");
        Console.WriteLine("  --fps <n>         output frame rate (default: source rate, rounded)");
        Console.WriteLine("  --crf <n>         x264 quality, 0-51 (default 23; lower is better)");
        Console.WriteLine("  --preset <name>   x264 preset (default veryfast)");
        Console.WriteLine("  --tune <name>     optional x264 tune (e.g. zerolatency)");
        Console.WriteLine("  --native <dir>    FFmpeg DLL folder (default: FFMPEG_NATIVE_DIR / auto-detect)");
        Console.WriteLine("  -h, --help        show this help");
        Console.WriteLine();
        Console.WriteLine("Each file is converted into a MemoryStream; no temporary files are created.");
    }

    private static string DescribeSettings(H264ConversionOptions options)
    {
        string size = options.Width is null && options.Height is null
            ? "source size"
            : $"{options.Width?.ToString(CultureInfo.InvariantCulture) ?? "?"}x" +
              $"{options.Height?.ToString(CultureInfo.InvariantCulture) ?? "?"}";
        string frameRate = options.FrameRate is int fps
            ? fps.ToString(CultureInfo.InvariantCulture) + " fps"
            : "source fps";
        string tune = options.Tune is { Length: > 0 } ? ", tune " + options.Tune : "";

        return $"libx264 {size} @ {frameRate}, CRF {options.Crf}, preset {options.Preset}{tune}, yuv420p";
    }

    private static (IReadOnlyList<string> Files, string BaseDirectory, bool IsFile) ResolveInput(
        string inputPath, bool recursive)
    {
        if (File.Exists(inputPath))
        {
            if (!inputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The input file must be an .mp4 file: " + inputPath);
            }

            string fullPath = Path.GetFullPath(inputPath);
            string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
            return (new[] { fullPath }, directory, true);
        }

        if (Directory.Exists(inputPath))
        {
            return (H264DirectoryConverter.FindMp4Files(inputPath, recursive), Path.GetFullPath(inputPath), false);
        }

        throw new FileNotFoundException("Input path does not exist: " + inputPath, inputPath);
    }

    private static string GetOutputPath(string inputBaseDirectory, string outputDirectory, string sourcePath)
    {
        // Keep the subdirectory layout when --recursive is used, so two same-named files cannot collide.
        // For a single-file input, the relative path is just the file name.
        string relative = Path.GetRelativePath(inputBaseDirectory, sourcePath);
        string name = Path.ChangeExtension(relative, ".264");
        return Path.Combine(outputDirectory, name);
    }

    private static int ReadFirstNalType(MemoryStream stream)
    {
        long position = stream.Position;
        try
        {
            stream.Position = 0;
            Span<byte> buffer = stackalloc byte[32];
            int read = stream.Read(buffer);
            return FindFirstNalType(buffer[..read]);
        }
        finally
        {
            stream.Position = position;
        }
    }

    private static int FindFirstNalType(ReadOnlySpan<byte> data)
    {
        // A NAL unit is introduced by 00 00 01 or 00 00 00 01. The first variant also matches inside the
        // second one, so a single scan is enough.
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                return data[i + 3] & 0x1F;
            }
        }

        return -1;
    }

    private static string NalName(int type) => type switch
    {
        1 => "non-IDR slice",
        5 => "IDR slice",
        6 => "SEI",
        7 => "SPS",
        8 => "PPS",
        9 => "AUD",
        -1 => "none",
        _ => "NAL",
    };

    private static string FormatBytes(long bytes)
        => bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:0.00} MB"
            : $"{bytes / 1024.0:0.0} KB";

    private static string? ResolveNativeDirectory(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return explicitDirectory;
        }

        string? fromEnvironment = Environment.GetEnvironmentVariable("FFMPEG_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        // DLLs copied next to the executable are found by the library itself, but returning the directory
        // here keeps the "native:" line of the output accurate.
        if (HasFfmpegLibraries(AppContext.BaseDirectory))
        {
            return AppContext.BaseDirectory;
        }

        // Repository convenience: walk up from bin/Debug/net10.0 to the checkout root and look for
        // third_party/ffmpeg-*-win64/**/bin/avcodec-*.dll. Remove this block when copying the sample into
        // your own project; set FFMPEG_NATIVE_DIR or pass --native instead.
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string thirdParty = Path.Combine(directory.FullName, "third_party");
            if (!Directory.Exists(thirdParty))
            {
                continue;
            }

            // Newest first: an older copy in third_party may have missing transitive dependencies (the
            // conda-forge 7.1.1 build in this repository does), while the current one is complete.
            foreach (string package in Directory
                         .EnumerateDirectories(thirdParty, "ffmpeg-*-win64")
                         .OrderByDescending(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            {
                string? dll = Directory
                    .EnumerateFiles(package, "avcodec-*.dll", SearchOption.AllDirectories)
                    .FirstOrDefault();

                if (dll is not null)
                {
                    return Path.GetDirectoryName(dll);
                }
            }
        }

        return null;
    }

    private static bool HasFfmpegLibraries(string directory)
        => Directory.Exists(directory)
           && Directory.EnumerateFiles(directory, "avcodec-*.dll", SearchOption.TopDirectoryOnly).Any();

    private sealed class CommandLine
    {
        public string InputPath { get; set; } = "";

        public string? OutputDirectory { get; set; }

        public bool Recursive { get; set; }

        public int? Width { get; set; }

        public int? Height { get; set; }

        public int? FrameRate { get; set; }

        public int Crf { get; set; } = 23;

        public string Preset { get; set; } = "veryfast";

        public string? Tune { get; set; }

        public string? NativeDirectory { get; set; }

        public static CommandLine Parse(string[] args)
        {
            var result = new CommandLine();

            for (int i = 0; i < args.Length; i++)
            {
                string argument = args[i];

                switch (argument)
                {
                    case "-r":
                    case "--recursive":
                        result.Recursive = true;
                        break;

                    case "--out":
                        result.OutputDirectory = RequireValue(args, ref i);
                        break;

                    case "--width":
                        result.Width = ParseInt(argument, RequireValue(args, ref i));
                        break;

                    case "--height":
                        result.Height = ParseInt(argument, RequireValue(args, ref i));
                        break;

                    case "--fps":
                        result.FrameRate = ParseInt(argument, RequireValue(args, ref i));
                        break;

                    case "--crf":
                        result.Crf = ParseInt(argument, RequireValue(args, ref i));
                        break;

                    case "--preset":
                        result.Preset = RequireValue(args, ref i);
                        break;

                    case "--tune":
                        result.Tune = RequireValue(args, ref i);
                        break;

                    case "--native":
                        result.NativeDirectory = RequireValue(args, ref i);
                        break;

                    default:
                        if (argument.StartsWith('-'))
                        {
                            throw new ArgumentException("Unknown option: " + argument);
                        }

                        if (result.InputPath.Length > 0)
                        {
                            throw new ArgumentException("Only one input path can be given.");
                        }

                        result.InputPath = argument;
                        break;
                }
            }

            if (result.InputPath.Length == 0)
            {
                // Reported by Main so normal usage does not throw a first-chance exception in the debugger.
                return result;
            }

            if (result.Width is < 2)
            {
                throw new ArgumentException("--width must be at least 2.");
            }

            if (result.Height is < 2)
            {
                throw new ArgumentException("--height must be at least 2.");
            }

            if (result.FrameRate is < 1 or > 240)
            {
                throw new ArgumentException("--fps must be between 1 and 240.");
            }

            if (result.Crf is < 0 or > 51)
            {
                throw new ArgumentException("--crf must be between 0 and 51.");
            }

            // 4:2:0 requires even dimensions. Round once here so the printed settings match what is encoded;
            // H264DirectoryConverter applies the same rule for callers that use the class directly.
            if (result.Width is int width)
            {
                result.Width = width & ~1;
            }

            if (result.Height is int height)
            {
                result.Height = height & ~1;
            }

            return result;
        }

        private static string RequireValue(string[] args, ref int index)
        {
            if (index + 1 >= args.Length)
            {
                throw new ArgumentException($"Option '{args[index]}' requires a value.");
            }

            return args[++index];
        }

        private static int ParseInt(string option, string value)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                throw new ArgumentException($"Option '{option}' expects an integer, got '{value}'.");
            }

            return parsed;
        }
    }
}
