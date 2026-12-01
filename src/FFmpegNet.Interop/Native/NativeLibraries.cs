using System.Runtime.InteropServices;
using System.Text;

namespace FFmpegNet.Interop.Native;

/// <summary>
/// Locates and loads the FFmpeg shared libraries (avutil/avcodec/avformat/swscale/swresample/avfilter)
/// from a directory, in dependency order, and keeps the module handles alive for the process lifetime.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is hard-coded into the P/Invoke layer: every export is resolved with
/// <see cref="NativeLibrary.TryGetExport"/>, so one assembly works with 7.x, 8.x and 9.x builds. Only the
/// <i>file names</i> differ per platform, and they are parsed rather than templated:
/// </para>
/// <list type="bullet">
/// <item>Windows: <c>avcodec-63.dll</c>, <c>libavcodec-63.dll</c>, <c>avcodec.dll</c> — the ABI major follows a dash.</item>
/// <item>Linux/macOS: <c>libavcodec.so.63.1.100</c>, the <c>libavcodec.so.63</c> symlink, or <c>libavcodec.so</c> —
/// the ABI major follows the <c>.so.</c> prefix.</item>
/// </list>
/// <para>
/// <b>Dependency resolution differs.</b> Windows resolves a dependent DLL by module base name, so loading
/// <c>avutil</c> first by its full path is enough. glibc/musl resolve <c>DT_NEEDED</c> entries by SONAME through
/// <c>LD_LIBRARY_PATH</c>/RPATH; loading in dependency order works when the libraries carry a SONAME (normal
/// builds do), but a build without one — or a mismatched copy already loaded in the process — needs
/// <c>LD_LIBRARY_PATH</c> to point at the same directory.
/// </para>
/// </remarks>
public static class NativeLibraries
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IntPtr> Handles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> LoadedFileMap = new(StringComparer.OrdinalIgnoreCase);
    private static string _directory = "";

    /// <summary>Load order: avutil has no FFmpeg dependencies; avfilter depends on all of them.</summary>
    private static readonly string[] LibraryNames = ["avutil", "swscale", "swresample", "avcodec", "avformat", "avfilter"];

    /// <summary>True once all libraries are loaded.</summary>
    public static bool IsLoaded { get; private set; }

    /// <summary>Directory the libraries were loaded from.</summary>
    public static string Directory => _directory;

    /// <summary>Resolved file path for each loaded module (for diagnostics and bug reports).</summary>
    public static IReadOnlyDictionary<string, string> LoadedFiles => LoadedFileMap;

    internal static IntPtr AvUtil => Handles["avutil"];
    internal static IntPtr AvCodec => Handles["avcodec"];
    internal static IntPtr AvFormat => Handles["avformat"];
    internal static IntPtr SwScale => Handles["swscale"];
    internal static IntPtr SwResample => Handles["swresample"];
    internal static IntPtr AvFilter => Handles["avfilter"];

    /// <summary>
    /// Loads the FFmpeg libraries. Safe to call repeatedly; the first successful call wins.
    /// </summary>
    /// <param name="directory">
    /// Directory containing the shared libraries. When null, the following are tried in order:
    /// <c>FFMPEG_NATIVE_DIR</c> environment variable, the application directory, the runtime-specific
    /// <c>runtimes/&lt;rid&gt;/native</c> folder, and on Linux also the usual system library paths.
    /// Each root is also probed with a <c>lib</c> subdirectory, because packaged builds put the shared
    /// objects there while <c>bin</c> only holds the command line tools.
    /// </param>
    /// <exception cref="DllNotFoundException">No usable FFmpeg build was found.</exception>
    public static void Load(string? directory = null)
    {
        lock (Gate)
        {
            if (IsLoaded)
            {
                return;
            }

            foreach (string candidate in EnumerateCandidateDirectories(directory))
            {
                if (!System.IO.Directory.Exists(candidate))
                {
                    continue;
                }

                Dictionary<string, string>? found = TryResolveAll(candidate);
                if (found is null)
                {
                    continue;
                }

                if (OperatingSystem.IsWindows())
                {
                    // Lets the Windows loader find transitive dependencies that live next to the FFmpeg DLLs
                    // (the usual builds statically link x264 etc., but user-supplied builds may not).
                    _ = SetDllDirectoryW(candidate);
                }

                LoadInOrder(found, candidate);
                _directory = candidate;
                IsLoaded = true;
                return;
            }

            throw new DllNotFoundException(
                "FFmpeg shared libraries were not found. Pass the directory that contains " +
                PlatformLibraryDescription() + " to FFmpegRuntime.Initialize(), or set the FFMPEG_NATIVE_DIR " +
                "environment variable. Searched: " + string.Join(", ", EnumerateCandidateDirectories(directory)));
        }
    }

    private static string PlatformLibraryDescription() => OperatingSystem.IsWindows()
        ? "avutil-*.dll / avcodec-*.dll"
        : "libavutil.so* / libavcodec.so* (on Debian/Ubuntu usually /usr/lib/<triplet>; also check LD_LIBRARY_PATH)";

    private static IEnumerable<string> EnumerateCandidateDirectories(string? directory)
    {
        var roots = new List<string>();

        if (!string.IsNullOrWhiteSpace(directory))
        {
            roots.Add(System.IO.Path.GetFullPath(directory));
        }

        string? env = Environment.GetEnvironmentVariable("FFMPEG_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            roots.Add(System.IO.Path.GetFullPath(env));
        }

        string baseDir = AppContext.BaseDirectory;
        roots.Add(baseDir);
        roots.Add(System.IO.Path.Combine(baseDir, "runtimes", RuntimeIdentifier(), "native"));

        if (!OperatingSystem.IsWindows())
        {
            roots.Add("/usr/local/lib");
            roots.Add("/usr/lib");
            roots.Add("/usr/lib/" + LinuxTriplet());
            roots.Add("/opt/ffmpeg/lib");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string root in roots)
        {
            if (seen.Add(root))
            {
                yield return root;
            }

            // Packaged builds keep the shared objects in lib/ next to bin/ and include/.
            string libDir = System.IO.Path.Combine(root, "lib");
            if (seen.Add(libDir))
            {
                yield return libDir;
            }
        }
    }

    private static string RuntimeIdentifier()
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.X86 => "x86",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };

        if (OperatingSystem.IsWindows())
        {
            return "win-" + arch;
        }

        if (OperatingSystem.IsMacOS())
        {
            return "osx-" + arch;
        }

        return "linux-" + arch;
    }

    /// <summary>Debian-style multiarch directory name, e.g. <c>aarch64-linux-gnu</c>.</summary>
    private static string LinuxTriplet() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "aarch64-linux-gnu",
        Architecture.X64 => "x86_64-linux-gnu",
        Architecture.Arm => "arm-linux-gnueabihf",
        _ => "aarch64-linux-gnu",
    };

    private static Dictionary<string, string>? TryResolveAll(string dir)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string library in LibraryNames)
        {
            if (!TryFind(dir, library, out string path))
            {
                return null;
            }

            found[library] = path;
        }

        return found;
    }

    /// <summary>
    /// Finds the shared library for one component, preferring the highest ABI major.
    /// </summary>
    /// <remarks>
    /// The six libraries do not share a major (avutil 61, avcodec 63, avfilter 12, swscale 10,
    /// swresample 7...), so the suffix is parsed per file instead of assumed.
    /// </remarks>
    private static bool TryFind(string dir, string library, out string path)
    {
        return OperatingSystem.IsWindows()
            ? TryFindWindows(dir, library, out path)
            : TryFindUnix(dir, library, out path);
    }

    private static bool TryFindWindows(string dir, string library, out string path)
    {
        string? bestPath = null;
        int bestMajor = -1;

        foreach (string file in System.IO.Directory.EnumerateFiles(dir, "*.dll"))
        {
            string stem = System.IO.Path.GetFileNameWithoutExtension(file);
            if (stem.StartsWith("lib", StringComparison.OrdinalIgnoreCase))
            {
                stem = stem[3..];
            }

            int major = 0;
            int dash = stem.LastIndexOf('-');
            if (dash > 0)
            {
                string suffix = stem[(dash + 1)..];
                if (int.TryParse(suffix, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                {
                    major = parsed;
                    stem = stem[..dash];
                }
            }

            if (!string.Equals(stem, library, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (major > bestMajor)
            {
                bestMajor = major;
                bestPath = file;
            }
        }

        path = bestPath ?? "";
        return bestPath is not null;
    }

    private static bool TryFindUnix(string dir, string library, out string path)
    {
        string? bestPath = null;
        int bestMajor = -1;
        int bestNameLength = int.MaxValue;

        foreach (string file in System.IO.Directory.EnumerateFiles(dir))
        {
            string name = System.IO.Path.GetFileName(file);
            int marker = name.IndexOf(".so", StringComparison.Ordinal);
            if (marker <= 0)
            {
                continue;
            }

            string stem = name[..marker];
            if (stem.StartsWith("lib", StringComparison.Ordinal))
            {
                stem = stem[3..];
            }

            if (!string.Equals(stem, library, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // "libavcodec.so.63.1.100" -> "63"; "libavcodec.so" -> no major (dev symlink).
            string suffix = name[(marker + 3)..].TrimStart('.');
            int major = 0;
            if (suffix.Length > 0)
            {
                string first = suffix.Split('.')[0];
                _ = int.TryParse(first, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out major);
            }

            // Prefer the highest major; for the same major prefer the shortest name so the
            // "libfoo.so.63" symlink wins over "libfoo.so.63.1.100".
            bool better = major > bestMajor || (major == bestMajor && name.Length < bestNameLength);
            if (better)
            {
                bestMajor = major;
                bestNameLength = name.Length;
                bestPath = file;
            }
        }

        path = bestPath ?? "";
        return bestPath is not null;
    }

    private static void LoadInOrder(Dictionary<string, string> files, string directory)
    {
        foreach (string key in LibraryNames)
        {
            string path = files[key];
            try
            {
                Handles[key] = NativeLibrary.Load(path);
            }
            catch (DllNotFoundException exception)
            {
                string hint = OperatingSystem.IsWindows()
                    ? $"On Windows this usually means a dependency DLL of {System.IO.Path.GetFileName(path)} is " +
                      $"missing from {directory} (or the bitness does not match the process)."
                    : $"On Linux this usually means the dynamic linker cannot resolve a dependency of this " +
                      $"library: run `ldd \"{path}\"` and make sure {directory} is on LD_LIBRARY_PATH (or that " +
                      $"the libraries were built with an rpath).";

                throw new DllNotFoundException($"Failed to load {path}. {hint}", exception);
            }

            LoadedFileMap[key] = path;
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    /// <summary>Formats the loaded build information for logs and support tickets.</summary>
    public static string Describe()
    {
        if (!IsLoaded)
        {
            return "FFmpeg native libraries: not loaded";
        }

        var sb = new StringBuilder();
        sb.Append("FFmpeg native libraries from ").AppendLine(_directory);
        foreach ((string key, string path) in LoadedFileMap)
        {
            sb.Append("  ").Append(key.PadRight(12)).Append(System.IO.Path.GetFileName(path)).AppendLine();
        }

        return sb.ToString();
    }
}
