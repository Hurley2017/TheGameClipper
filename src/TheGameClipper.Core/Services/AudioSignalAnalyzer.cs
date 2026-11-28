using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed partial class AudioSignalAnalyzer
{
    public async Task<(List<AudioWindowSample> Samples, List<SilenceInterval> Silences)> AnalyzeAsync(
        string filePath,
        string ffmpegPath,
        double durationSeconds,
        double silenceThresholdDb,
        double minSilenceSeconds,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // One single fast mono-downmixed pass extracts 0.5s RMS/peak/crest stats + silence intervals.
        const int samplesPerWindow = 24000; // 48000 Hz / 2 = 0.5s per window
        var filterGraph = string.Create(
            CultureInfo.InvariantCulture,
            $"silencedetect=noise={silenceThresholdDb:F1}dB:d={minSilenceSeconds:F2},asetnsamples=n={samplesPerWindow},astats=metadata=1:reset=1,ametadata=print:file=-");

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
        process.StartInfo.ArgumentList.Add("-vn");
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(filePath);
        process.StartInfo.ArgumentList.Add("-ac");
        process.StartInfo.ArgumentList.Add("1");
        process.StartInfo.ArgumentList.Add("-ar");
        process.StartInfo.ArgumentList.Add("48000");
        process.StartInfo.ArgumentList.Add("-af");
        process.StartInfo.ArgumentList.Add(filterGraph);
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("null");
        process.StartInfo.ArgumentList.Add("-");

        process.Start();

        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrLines = new List<string>();
        while (await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            stdErrLines.Add(line);
            if (durationSeconds > 0 && line.Contains("silence_end:", StringComparison.Ordinal))
            {
                var m = SilenceEndRegex().Match(line);
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                    progress?.Report(Math.Clamp(t / durationSeconds * 100.0, 0, 99));
            }
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdOut = await stdOutTask.ConfigureAwait(false);

        if (process.ExitCode != 0 && stdOut.Length == 0)
            throw new InvalidOperationException($"Audio analysis failed: {string.Join(" | ", stdErrLines.TakeLast(5))}");

        progress?.Report(100);
        var samples = ParseAudioMetadataOutput(stdOut);
        var silences = ParseSilenceDetectOutput(string.Join(Environment.NewLine, stdErrLines), durationSeconds);
        return (samples, silences);
    }

    public static List<AudioWindowSample> ParseAudioMetadataOutput(string output)
    {
        var results = new List<AudioWindowSample>();
        double currentTime = -1;
        double rms = -90;
        double peak = -90;
        double crest = 0;
        bool hasData = false;

        void FlushCurrent()
        {
            if (currentTime >= 0 && hasData)
            {
                var clampedRms = ClampDb(rms);
                var clampedPeak = ClampDb(peak);
                var dbCrest = Math.Clamp(clampedPeak - clampedRms, 0, 40);
                results.Add(new AudioWindowSample(currentTime, clampedRms, clampedPeak, dbCrest));
            }
        }

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("frame:", StringComparison.Ordinal))
            {
                FlushCurrent();
                currentTime = -1;
                rms = -90;
                peak = -90;
                crest = 0;
                hasData = false;

                var match = PtsTimeRegex().Match(line);
                if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts))
                    currentTime = pts;
            }
            else if (TryExtractMetric(line, "RMS_level=", out var rmsVal))
            {
                rms = rmsVal;
                hasData = true;
            }
            else if (TryExtractMetric(line, "Peak_level=", out var peakVal))
            {
                peak = peakVal;
                hasData = true;
            }
            else if (TryExtractMetric(line, "Crest_factor=", out var crestVal))
            {
                // astats Crest_factor is a linear ratio; convert to dB safely.
                crest = crestVal > 0 ? 20.0 * Math.Log10(crestVal) : 0;
            }
        }

        FlushCurrent();
        return results;
    }

    public static List<SilenceInterval> ParseSilenceDetectOutput(string stdErr, double totalDurationSeconds)
    {
        var intervals = new List<SilenceInterval>();
        double? pendingStart = null;

        foreach (var rawLine in stdErr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var startMatch = SilenceStartRegex().Match(rawLine);
            if (startMatch.Success &&
                double.TryParse(startMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var startSec))
            {
                pendingStart = Math.Max(0, startSec);
                continue;
            }

            var endMatch = SilenceEndRegex().Match(rawLine);
            if (endMatch.Success &&
                double.TryParse(endMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var endSec))
            {
                var start = pendingStart ?? 0;
                if (endSec > start)
                    intervals.Add(new SilenceInterval(start, endSec));
                pendingStart = null;
            }
        }

        if (pendingStart.HasValue && totalDurationSeconds > pendingStart.Value)
            intervals.Add(new SilenceInterval(pendingStart.Value, totalDurationSeconds));

        return intervals;
    }

    private static bool TryExtractMetric(string line, string key, out double value)
    {
        value = -90;
        var idx = line.IndexOf(key, StringComparison.Ordinal);
        if (idx < 0) return false;
        var raw = line[(idx + key.Length)..].Trim();
        if (raw.Equals("-inf", StringComparison.OrdinalIgnoreCase) || raw.Equals("nan", StringComparison.OrdinalIgnoreCase))
        {
            value = -90;
            return true;
        }
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static double ClampDb(double val) =>
        double.IsNaN(val) || double.IsNegativeInfinity(val) ? -90.0 : Math.Clamp(val, -90.0, 0.0);

    [GeneratedRegex(@"pts_time:([0-9]+(?:\.[0-9]+)?)")]
    private static partial Regex PtsTimeRegex();

    [GeneratedRegex(@"silence_start:\s*([-0-9.]+)")]
    private static partial Regex SilenceStartRegex();

    [GeneratedRegex(@"silence_end:\s*([-0-9.]+)")]
    private static partial Regex SilenceEndRegex();
}
