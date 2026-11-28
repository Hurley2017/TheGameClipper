using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed partial class VideoMotionAnalyzer
{
    public async Task<List<MotionWindowSample>> AnalyzeAsync(
        string filePath,
        string ffmpegPath,
        double durationSeconds,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Fast downscaled grayscale frame-diff pass at 4 fps (160x90).
        // Extracts continuous motion intensity (YAVG) and localized burst/flash intensity (YHIGH).
        const string filterGraph = "fps=4,scale=160:90,format=gray,tblend=all_mode=difference,signalstats,metadata=print:file=-";

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        process.StartInfo.ArgumentList.Add("-hide_banner");
        process.StartInfo.ArgumentList.Add("-nostats");
        process.StartInfo.ArgumentList.Add("-an");
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(filePath);
        process.StartInfo.ArgumentList.Add("-vf");
        process.StartInfo.ArgumentList.Add(filterGraph);
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("null");
        process.StartInfo.ArgumentList.Add("-");

        process.Start();

        var errTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var samples = new List<MotionWindowSample>();
        double currentTime = -1;
        double yAvg = 0;
        double yHigh = 0;
        bool hasSample = false;

        void FlushSample()
        {
            if (currentTime >= 0 && hasSample)
            {
                samples.Add(new MotionWindowSample(currentTime, yAvg, yHigh));
                if (durationSeconds > 0)
                    progress?.Report(Math.Clamp(currentTime / durationSeconds * 100.0, 0, 99));
            }
        }

        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("frame:", StringComparison.Ordinal))
            {
                FlushSample();
                currentTime = -1;
                yAvg = 0;
                yHigh = 0;
                hasSample = false;

                var m = PtsTimeRegex().Match(line);
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts))
                    currentTime = pts;
            }
            else if (line.StartsWith("lavfi.signalstats.YAVG=", StringComparison.Ordinal))
            {
                if (double.TryParse(line["lavfi.signalstats.YAVG=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                {
                    yAvg = v;
                    hasSample = true;
                }
            }
            else if (line.StartsWith("lavfi.signalstats.YHIGH=", StringComparison.Ordinal))
            {
                if (double.TryParse(line["lavfi.signalstats.YHIGH=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                {
                    yHigh = v;
                    hasSample = true;
                }
            }
        }

        FlushSample();
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var err = await errTask.ConfigureAwait(false);

        if (process.ExitCode != 0 && samples.Count == 0)
            throw new InvalidOperationException($"Video motion analysis failed: {err.Split(['\r', '\n']).LastOrDefault()}");

        progress?.Report(100);
        return samples;
    }

    public static List<MotionWindowSample> ParseMotionMetadataOutput(string output)
    {
        var samples = new List<MotionWindowSample>();
        double currentTime = -1;
        double yAvg = 0;
        double yHigh = 0;
        bool hasSample = false;

        void Flush()
        {
            if (currentTime >= 0 && hasSample)
                samples.Add(new MotionWindowSample(currentTime, yAvg, yHigh));
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("frame:", StringComparison.Ordinal))
            {
                Flush();
                currentTime = -1;
                yAvg = 0;
                yHigh = 0;
                hasSample = false;

                var m = PtsTimeRegex().Match(line);
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts))
                    currentTime = pts;
            }
            else if (line.StartsWith("lavfi.signalstats.YAVG=", StringComparison.Ordinal) &&
                     double.TryParse(line["lavfi.signalstats.YAVG=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var avg))
            {
                yAvg = avg;
                hasSample = true;
            }
            else if (line.StartsWith("lavfi.signalstats.YHIGH=", StringComparison.Ordinal) &&
                     double.TryParse(line["lavfi.signalstats.YHIGH=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var high))
            {
                yHigh = high;
                hasSample = true;
            }
        }

        Flush();
        return samples;
    }

    [GeneratedRegex(@"pts_time:([0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex PtsTimeRegex();
}
