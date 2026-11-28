namespace TheGameClipper.Core.Services;

public static class ToolLocator
{
    public static string AppToolsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TheGameClipper",
        "tools");

    public static string WhisperDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TheGameClipper",
        "whisper");

    public static string? FindExecutable(string exeName, string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, exeName),
            Path.Combine(baseDir, "tools", exeName),
            Path.Combine(baseDir, "whisper", exeName),
            Path.Combine(AppToolsDirectory, exeName),
            Path.Combine(WhisperDirectory, exeName),
            Path.Combine(WhisperDirectory, "Release", exeName),
            Path.Combine(@"C:\ffmpeg\bin", exeName),
            Path.Combine(@"C:\Program Files\ffmpeg\bin", exeName),
            Path.Combine(@"C:\Program Files\NVIDIA Corporation\NVSMI", exeName)
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var full = Path.Combine(dir, exeName);
                if (File.Exists(full))
                    return full;
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
        }

        // Check WinGet package installation directory in case PATH was not refreshed.
        var winGetPackages = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winGetPackages))
        {
            try
            {
                var match = Directory.EnumerateFiles(winGetPackages, exeName, SearchOption.AllDirectories)
                    .FirstOrDefault();
                if (match is not null)
                    return match;
            }
            catch
            {
                // Ignore inaccessible subdirectories.
            }
        }

        return null;
    }

    public static string? FindWhisperExecutable(string? explicitPath = null) =>
        FindExecutable("whisper-cli.exe", explicitPath)
        ?? FindExecutable("main.exe", explicitPath);

    public static string? FindWhisperModel(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var searchDirs = new[]
        {
            WhisperDirectory,
            Path.Combine(AppContext.BaseDirectory, "whisper"),
            Path.Combine(AppContext.BaseDirectory, "models"),
            AppContext.BaseDirectory
        };

        foreach (var dir in searchDirs)
        {
            if (!Directory.Exists(dir)) continue;
            var model = Directory.EnumerateFiles(dir, "ggml-*.bin", SearchOption.AllDirectories)
                .OrderByDescending(f => f.Contains("base", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.Contains("small", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (model is not null)
                return model;
        }

        return null;
    }
}
