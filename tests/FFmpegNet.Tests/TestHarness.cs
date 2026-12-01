using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace FFmpegNet.Tests;

/// <summary>
/// A deliberately tiny test runner.
/// </summary>
/// <remarks>
/// The solution has no NuGet dependencies (the FFmpeg binding is pure P/Invoke), so xunit/NUnit are not an option
/// without network access. This runner gives the same essentials: named tests, assertions with useful messages,
/// timing, a filter argument and a non-zero exit code on failure.
/// </remarks>
internal static class TestHarness
{
    private static readonly List<(string Name, Action Body)> Tests = [];
    private static int _passed;
    private static int _failed;
    private static readonly List<string> Failures = [];

    public static void Add(string name, Action body) => Tests.Add((name, body));

    public static int Run(string? filter)
    {
        Console.WriteLine();
        Console.WriteLine("===============================================================================");
        Console.WriteLine(" FFmpegNet test suite");
        Console.WriteLine("===============================================================================");

        var total = Stopwatch.StartNew();
        foreach ((string name, Action body) in Tests)
        {
            if (filter is { Length: > 0 } && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var watch = Stopwatch.StartNew();
            try
            {
                body();
                watch.Stop();
                _passed++;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  PASS  {name,-58} {watch.ElapsedMilliseconds,6} ms"));
            }
            catch (Exception ex)
            {
                watch.Stop();
                _failed++;
                string message = ex is TestFailure failure ? failure.Message : ex.GetType().Name + ": " + ex.Message;
                Failures.Add(name + " -> " + message);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  FAIL  {name,-58} {watch.ElapsedMilliseconds,6} ms"));
                Console.WriteLine("        " + message.Replace("\n", "\n        ", StringComparison.Ordinal));
                if (ex is not TestFailure)
                {
                    foreach (string line in (ex.StackTrace ?? "").Split('\n').Take(6))
                    {
                        Console.WriteLine("        " + line.Trim());
                    }
                }
            }
        }

        total.Stop();
        Console.WriteLine("-------------------------------------------------------------------------------");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {_passed} passed, {_failed} failed, {total.ElapsedMilliseconds} ms total"));

        if (_failed > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Failures:");
            foreach (string failure in Failures)
            {
                Console.WriteLine("  - " + failure);
            }
        }

        Console.WriteLine();
        return _failed == 0 ? 0 : 1;
    }
}

/// <summary>Thrown when an assertion fails.</summary>
internal sealed class TestFailure : Exception
{
    public TestFailure(string message)
        : base(message)
    {
    }
}

/// <summary>Assertions used by the tests.</summary>
internal static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailure(message);
        }
    }

    public static void False(bool condition, string message) => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailure($"{message}: expected {expected}, got {actual}");
        }
    }

    public static void NotNull(object? value, string message)
    {
        if (value is null)
        {
            throw new TestFailure(message + ": value is null");
        }
    }

    public static void InRange(double value, double min, double max, string message)
    {
        if (value < min || value > max)
        {
            throw new TestFailure($"{message}: {value} is outside [{min}, {max}]");
        }
    }

    public static T Throws<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
        }
        catch (T expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            throw new TestFailure($"{message}: expected {typeof(T).Name}, got {other.GetType().Name}: {other.Message}");
        }

        throw new TestFailure($"{message}: expected {typeof(T).Name}, nothing was thrown");
    }
}

/// <summary>Locates the native DLLs and the sample assets relative to the repository.</summary>
internal static class TestEnvironment
{
    public static string RepositoryRoot { get; } = FindRoot();

    public static string NativeDirectory { get; } = FindNativeDirectory();

    public static string Asset(string name) => Path.Combine(RepositoryRoot, "assets", name);

    public static string Output(string name)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ffmpegnet-tests");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FFmpegNet.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("Could not locate the repository root (FFmpegNet.sln).");
        }

        return directory.FullName;
    }

    private static string FindNativeDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("FFMPEG_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
        {
            return env;
        }

        string thirdParty = Path.Combine(RepositoryRoot, "third_party");
        if (Directory.Exists(thirdParty))
        {
            // Windows packages keep the DLLs in bin/, Linux/macOS packages in lib/.
            string[] subdirectories = OperatingSystem.IsWindows()
                ? ["bin"]
                : ["lib", "bin"];

            string[] candidates = Directory.GetDirectories(thirdParty, "ffmpeg-*")
                .SelectMany(dir => subdirectories.Select(sub => Path.Combine(dir, sub)))
                .Concat(Directory.GetDirectories(thirdParty, "ffmpeg-*")
                    .SelectMany(dir => Directory.GetDirectories(dir, "ffmpeg-*"))
                    .SelectMany(dir => subdirectories.Select(sub => Path.Combine(dir, sub))))
                .Where(Directory.Exists)
                .ToArray();

            // Prefer the newest major version (9.x) so the tests exercise the primary ABI profile.
            Array.Sort(candidates, (a, b) => string.CompareOrdinal(b, a));
            if (candidates.Length > 0)
            {
                return candidates[0];
            }
        }

        throw new InvalidOperationException(
            "No FFmpeg build found. Set FFMPEG_NATIVE_DIR or run scripts/fetch-ffmpeg.ps1.");
    }

    public static string DescribeLoadedLibraries()
    {
        string pattern = OperatingSystem.IsWindows() ? "*.dll" : "*.so*";
        var files = Directory.GetFiles(NativeDirectory, pattern)
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", files);
    }

    public static string AssemblyVersionInfo()
        => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
}
