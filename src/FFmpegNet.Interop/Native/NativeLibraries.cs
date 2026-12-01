using System.Runtime.InteropServices;
using System.Text;

namespace FFmpegNet.Interop.Native;

/// <summary>
/// Locates and loads the FFmpeg shared libraries (avutil/avcodec/avformat/swscale/swresample/avfilter)
/// from a directory, in dependency order, and keeps the module handles alive for the process lifetime.
/// </summary>
/// <remarks>
/// <para>
/// The library file names carry the ABI major version on Windows (<c>avcodec-63.dll</c>), so the loader
/// probes the majors it knows about and falls back to unversioned names (<c>avcodec.dll</c>,
/// <c>libavcodec-63.dll</c>, ...). Nothing is hard-coded into the P/Invoke layer: every export is resolved
/// with <see cref="NativeLibrary.TryGetExport"/> so the same assembly works with 7.x, 8.x and 9.x builds.
/// </para>
/// <para>
/// Windows resolves dependent DLLs by module base name, not by directory. Loading avutil first by its full
/// path therefore makes <c>avcodec-63.dll</c>'s dependency resolve to the already loaded module; that is why
/// the load order below matters.
/// </para>
/// </remarks>
public static class NativeLibraries
{

    private static readonly object Gate = new();
    private static readonly Dictionary<string, IntPtr> Handles = new(StringComparer.OrdinalIgnoreCase);
    private static string _directory = "";

    /// <summary>True once all libraries are loaded.</summary>
    public static bool IsLoaded { get; private set; }

    /// <summary>Directory the libraries were loaded from.</summary>
    public static string Directory => _directory;

    /// <summary>Resolved file path for each loaded module (for diagnostics and bug reports).</summary>
    public static IReadOnlyDictionary<string, string> LoadedFiles => _loadedFiles;
    private static readonly Dictionary<string, string> _loadedFiles = new(StringComparer.OrdinalIgnoreCase);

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
    /// Directory containing the DLLs. When null, the following are tried in order:
    /// <c>FFMPEG_NATIVE_DIR</c> environment variable, the application directory,
    /// <c>runtimes/win-x64/native</c> under the application directory.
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

                // Make the directory visible to the Windows loader for transitive dependencies
                // (libx264-style plugins are statically linked in the usual builds, but users may
                // drop in a build that is not).
                _ = SetDllDirectoryW(candidate);

                LoadInOrder(found);
                _directory = candidate;
                IsLoaded = true;
                return;
            }

            throw new DllNotFoundException(
                "FFmpeg shared libraries were not found. Pass the directory that contains avutil-*.dll / " +
                "avcodec-*.dll to FFmpegRuntime.Initialize(), or set the FFMPEG_NATIVE_DIR environment variable. " +
                "Searched: " + string.Join(", ", EnumerateCandidateDirectories(directory)));
        }
    }

    private static IEnumerable<string> EnumerateCandidateDirectories(string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            yield return System.IO.Path.GetFullPath(directory);
        }

        string? env = Environment.GetEnvironmentVariable("FFMPEG_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            yield return System.IO.Path.GetFullPath(env);
        }

        string baseDir = AppContext.BaseDirectory;
        yield return baseDir;
        yield return System.IO.Path.Combine(baseDir, "runtimes", "win-x64", "native");
    }

    private static Dictionary<string, string>? TryResolveAll(string dir)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string library in new[] { "avutil", "swscale", "swresample", "avcodec", "avformat", "avfilter" })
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
    /// Finds the DLL for one library and picks the highest ABI major.
    /// </summary>
    /// <remarks>
    /// The major versions of the six libraries do not move together (avutil 61, avcodec 63, avfilter 12,
    /// swscale 10, swresample 7), so the name suffix is parsed instead of assuming a shared number.
    /// </remarks>
    private static bool TryFind(string dir, string library, out string path)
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

    private static void LoadInOrder(Dictionary<string, string> files)
    {
        // avutil has no FFmpeg dependencies; swscale/swresample depend on avutil;
        // avcodec depends on avutil + swresample; avformat depends on avcodec; avfilter on all.
        foreach (string key in new[] { "avutil", "swscale", "swresample", "avcodec", "avformat", "avfilter" })
        {
            string path = files[key];
            IntPtr handle = NativeLibrary.Load(path);
            Handles[key] = handle;
            _loadedFiles[key] = path;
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
        foreach ((string key, string path) in _loadedFiles)
        {
            sb.Append("  ").Append(key.PadRight(12)).Append(System.IO.Path.GetFileName(path)).AppendLine();
        }

        return sb.ToString();
    }
}
