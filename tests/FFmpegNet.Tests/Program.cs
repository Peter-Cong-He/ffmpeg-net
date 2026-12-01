using System.Diagnostics;
using FFmpegNet;
using FFmpegNet.Interop;

namespace FFmpegNet.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string? filter = args.FirstOrDefault(a => !a.StartsWith('-'));

        if (args.Contains("--list"))
        {
            Tests.Register();
            return TestHarness.Run(filter: "__nothing__");
        }

        Console.WriteLine("FFmpegNet test runner");
        Console.WriteLine("  repository : " + TestEnvironment.RepositoryRoot);
        Console.WriteLine("  native dir : " + TestEnvironment.NativeDirectory);
        Console.WriteLine("  libraries  : " + TestEnvironment.DescribeLoadedLibraries());

        try
        {
            FFmpegRuntime.Initialize(new FFmpegOptions
            {
                NativeDirectory = TestEnvironment.NativeDirectory,
                LogLevel = LogLevel.Error,
                RunSelfTest = true,
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FFmpeg initialization failed: " + ex.Message);
            return 2;
        }

        Console.WriteLine("  build      : " + FFmpegRuntime.Build);
        Console.WriteLine("  log        : FFmpeg warnings and errors are captured below");

        FFmpegRuntime.LogReceived += message =>
        {
            if (message.Level <= LogLevel.Error)
            {
                Console.WriteLine("      [ffmpeg] " + message.Message);
            }
        };

        Tests.Register();
        return TestHarness.Run(filter);
    }
}
