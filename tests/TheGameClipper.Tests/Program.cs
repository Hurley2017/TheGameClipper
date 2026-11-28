namespace TheGameClipper.Tests;

internal static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"Assertion failed (expected true): {message}");
    }

    public static void False(bool condition, string message)
    {
        if (condition)
            throw new InvalidOperationException($"Assertion failed (expected false): {message}");
    }

    public static void Equal<T>(T expected, T actual, string message = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Assertion failed ({message}): expected '{expected}', got '{actual}'.");
    }

    public static void Contains(string needle, string haystack, string message = "")
    {
        if (!haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Assertion failed ({message}): '{needle}' not found in '{haystack}'.");
    }
}

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--real-videos")
        {
            var videoDir = args.Length >= 2 && !args[1].StartsWith("--")
                ? args[1]
                : Path.Combine(Path.GetTempPath(), "tgc_test_videos");
            var downloadWhisper = args.Contains("--download-whisper", StringComparer.OrdinalIgnoreCase);
            await RealYouTubeBatchTests.RunAsync(videoDir, downloadWhisper);
            return 0;
        }
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("HardwareEncoderProbe: NVENC priority & fallback chain", HardwareEncoderProbeTests.TestEncoderSelectionChainsAsync),
            ("HardwareEncoderProbe: FFmpeg NVENC & aspect arg builder", HardwareEncoderProbeTests.TestFfmpegCommandBuildersAsync),
            ("HardwareEncoderProbe: Live machine GPU & encoder verification", HardwareEncoderProbeTests.TestLiveHardwareProbeAsync),
            ("UserIntentParser: Prompt, keywords, durations & manual ranges", UserIntentParserTests.TestIntentParsingAsync),
            ("UserIntentParser: Content preset defaults", UserIntentParserTests.TestPresetsAsync),
            ("SignalParsers: FFprobe, audio astats/silencedetect, motion & Whisper JSON/SRT", SignalParserTests.TestAllParsersAsync),
            ("ClipScoringEngine: Signal fusion, silence trim, merge & manual clips", ClipScoringEngineTests.TestScoringAndMergingAsync),
            ("EndToEndFFmpeg: Real synthetic video analysis, clipping & 9:16 export", EndToEndFfmpegTests.TestRealVideoPipelineAsync)
        };

        int passed = 0;
        int failed = 0;

        foreach (var (name, run) in tests)
        {
            try
            {
                await run();
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[PASS] {name}");
                Console.ResetColor();
                passed++;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[FAIL] {name}: {ex.Message}");
                Console.ResetColor();
                failed++;
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Summary: {passed} passed, {failed} failed, {tests.Length} total.");
        return failed == 0 ? 0 : 1;
    }
}
