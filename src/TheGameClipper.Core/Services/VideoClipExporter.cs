using System.Diagnostics;
using System.Globalization;
using System.Text;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed class VideoClipExporter
{
    public async Task<ExportBatchResult> ExportSelectedClipsAsync(
        IReadOnlyList<ClipCandidate> clips,
        ExportSettings settings,
        HardwareProbeResult probe,
        IProgress<ExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var selected = clips.Where(c => c.IsSelected && c.DurationSeconds >= 0.5).ToList();
        Directory.CreateDirectory(settings.OutputDirectory);

        var result = new ExportBatchResult();
        if (selected.Count == 0)
            return result;

        var encoderChain = HardwareEncoderProbe.BuildEncoderChain(
            settings.EncoderPreference,
            probe,
            settings.AutoFallbackOnEncoderFailure);

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < selected.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clip = selected[i];
            clip.ExportStatus = ClipExportStatus.Exporting;
            clip.ExportError = null;

            var outputPath = BuildUniqueOutputPath(clip, settings.OutputDirectory, i + 1, usedPaths, settings.OverwriteExisting);
            usedPaths.Add(outputPath);

            var exported = false;
            string? lastError = null;
            var activeEncoder = encoderChain[0];

            for (int encIndex = 0; encIndex < encoderChain.Count && !exported; encIndex++)
            {
                var encoder = encoderChain[encIndex];
                activeEncoder = encoder;

                // Try NVENC with CUDA hardware decode first when enabled and aspect mode is original;
                // if CUDA decode fails (e.g. unsupported source pixel format), retry NVENC with CPU decode before falling back.
                var decodeModes = ShouldTryCudaHwDecode(encoder, settings)
                    ? new[] { true, false }
                    : new[] { false };

                foreach (var useCudaDecode in decodeModes)
                {
                    var args = BuildFfmpegClipArguments(
                        clip.SourceFilePath,
                        outputPath,
                        clip.StartSeconds,
                        clip.DurationSeconds,
                        encoder,
                        settings,
                        useCudaDecode);

                    var run = await ExecuteFfmpegWithProgressAsync(
                        probe.FfmpegPath,
                        args,
                        clip.DurationSeconds,
                        (pct, speed) =>
                        {
                            var overall = ((i + pct / 100.0) / selected.Count) * 100.0;
                            progress?.Report(new ExportProgress(
                                i + 1,
                                selected.Count,
                                Path.GetFileName(outputPath),
                                pct,
                                overall,
                                encoder,
                                speed,
                                $"Exporting clip {i + 1}/{selected.Count} ({encoder})"));
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (run.ExitCode == 0 && File.Exists(outputPath))
                    {
                        exported = true;
                        if (encIndex > 0)
                            result.UsedFallbackEncoder = true;
                        break;
                    }

                    lastError = run.ErrorTail;
                    if (!settings.AutoFallbackOnEncoderFailure && !useCudaDecode)
                        break;
                }
            }

            if (exported)
            {
                clip.ExportStatus = ClipExportStatus.Completed;
                clip.ExportedFilePath = outputPath;
                result.SucceededCount++;
                result.ExportedFiles.Add(outputPath);
            }
            else
            {
                clip.ExportStatus = ClipExportStatus.Failed;
                clip.ExportError = lastError ?? $"Failed with encoder {activeEncoder}";
                result.FailedCount++;
                result.Errors.Add($"{clip.SourceFileName} [{clip.StartSeconds:F1}s-{clip.EndSeconds:F1}s]: {clip.ExportError}");
            }
        }

        if (settings.CompileHighlightReel && result.ExportedFiles.Count >= 2)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reelPath = Path.Combine(
                settings.OutputDirectory,
                $"HighlightReel_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");

            progress?.Report(new ExportProgress(
                selected.Count,
                selected.Count,
                Path.GetFileName(reelPath),
                0,
                99,
                encoderChain[0],
                null,
                "Compiling highlight reel..."));

            var compiled = await CompileHighlightReelAsync(
                probe.FfmpegPath,
                result.ExportedFiles,
                reelPath,
                encoderChain[0],
                settings,
                cancellationToken).ConfigureAwait(false);

            if (compiled)
            {
                result.CompiledReelPath = reelPath;
            }
            else
            {
                result.Errors.Add("Highlight reel compilation failed.");
            }
        }

        return result;
    }

    public static bool ShouldTryCudaHwDecode(string encoder, ExportSettings settings) =>
        settings.UseHardwareDecode &&
        encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase) &&
        settings.AspectMode == OutputAspectMode.Original;

    public static List<string> BuildFfmpegClipArguments(
        string inputPath,
        string outputPath,
        double startSeconds,
        double durationSeconds,
        string encoder,
        ExportSettings settings,
        bool useCudaDecode = false)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-y",
            "-progress", "pipe:1",
            "-nostats"
        };

        if (useCudaDecode && encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"]);
        }

        args.AddRange([
            "-ss", startSeconds.ToString("F3", CultureInfo.InvariantCulture),
            "-i", inputPath,
            "-t", durationSeconds.ToString("F3", CultureInfo.InvariantCulture)
        ]);

        if (string.Equals(encoder, "copy", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", outputPath]);
            return args;
        }

        var vf = BuildAspectVideoFilter(settings.AspectMode);
        if (!string.IsNullOrEmpty(vf))
        {
            args.AddRange(["-vf", vf]);
        }

        args.AddRange(["-c:v", encoder]);

        if (encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange([
                "-preset", settings.NvencPreset.ToString().ToLowerInvariant(),
                "-rc", "vbr",
                "-cq", Math.Clamp(settings.QualityCq, 10, 40).ToString(CultureInfo.InvariantCulture),
                "-b:v", "0"
            ]);

            if (!encoder.StartsWith("av1_", StringComparison.OrdinalIgnoreCase))
            {
                args.AddRange(["-tune", "hq"]);
            }

            if (settings.EnableNvencSpatialTemporalAq)
            {
                args.AddRange(["-spatial-aq", "1", "-temporal-aq", "1"]);
            }

            if (!useCudaDecode)
            {
                args.AddRange(["-pix_fmt", "yuv420p"]);
            }
        }
        else if (encoder.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange([
                "-preset", "medium",
                "-global_quality", Math.Clamp(settings.QualityCq + 2, 12, 42).ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "nv12"
            ]);
        }
        else if (encoder.EndsWith("_amf", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange([
                "-quality", "balanced",
                "-rc", "cqp",
                "-qp_i", Math.Clamp(settings.QualityCq, 12, 42).ToString(CultureInfo.InvariantCulture),
                "-qp_p", Math.Clamp(settings.QualityCq + 2, 12, 42).ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "yuv420p"
            ]);
        }
        else
        {
            args.AddRange([
                "-preset", "veryfast",
                "-crf", Math.Clamp(settings.QualityCq, 12, 36).ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "yuv420p"
            ]);
        }

        args.AddRange([
            "-c:a", "aac",
            "-b:a", $"{Math.Clamp(settings.AudioBitrateKbps, 96, 320)}k",
            "-movflags", "+faststart",
            outputPath
        ]);

        return args;
    }

    public static string? BuildAspectVideoFilter(OutputAspectMode mode) => mode switch
    {
        OutputAspectMode.Vertical9x16CenterCrop =>
            "crop='min(iw,trunc(ih*9/16/2)*2)':ih:(iw-ow)/2:0,scale=1080:1920:flags=lanczos,setsar=1,format=yuv420p",
        OutputAspectMode.Vertical9x16Blur =>
            "format=yuv420p,split[bg][fg];[bg]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,setsar=1,boxblur=luma_radius=24:luma_power=2:chroma_radius=12:chroma_power=2[bgb];[fg]scale=1080:1920:force_original_aspect_ratio=decrease,setsar=1[fgb];[bgb][fgb]overlay=(W-w)/2:(H-h)/2,format=yuv420p",
        _ => null
    };

    private static async Task<bool> CompileHighlightReelAsync(
        string ffmpegPath,
        IReadOnlyList<string> clipPaths,
        string reelPath,
        string encoder,
        ExportSettings settings,
        CancellationToken cancellationToken)
    {
        var concatFile = Path.Combine(Path.GetTempPath(), $"tgc_concat_{Guid.NewGuid():N}.txt");
        try
        {
            var sb = new StringBuilder();
            foreach (var p in clipPaths)
            {
                var escaped = p.Replace("'", "'\\''");
                sb.AppendLine($"file '{escaped}'");
            }

            await File.WriteAllTextAsync(concatFile, sb.ToString(), cancellationToken).ConfigureAwait(false);

            // Fast lossless concat when all clips share the same aspect/codec pipeline.
            var copyArgs = new List<string>
            {
                "-hide_banner", "-y",
                "-f", "concat", "-safe", "0", "-i", concatFile,
                "-c", "copy", "-movflags", "+faststart",
                reelPath
            };

            var run = await HardwareEncoderProbe.RunProcessCaptureAsync(ffmpegPath, copyArgs, cancellationToken, timeoutMs: 300000).ConfigureAwait(false);
            if (run.ExitCode == 0 && File.Exists(reelPath))
                return true;

            // Fallback to re-encode concat if stream specs varied across source recordings.
            var encodeArgs = new List<string>
            {
                "-hide_banner", "-y",
                "-f", "concat", "-safe", "0", "-i", concatFile,
                "-c:v", encoder == "copy" ? "libx264" : encoder,
                "-c:a", "aac", "-b:a", $"{settings.AudioBitrateKbps}k",
                "-movflags", "+faststart",
                reelPath
            };
            var reencodeRun = await HardwareEncoderProbe.RunProcessCaptureAsync(ffmpegPath, encodeArgs, cancellationToken, timeoutMs: 600000).ConfigureAwait(false);
            return reencodeRun.ExitCode == 0 && File.Exists(reelPath);
        }
        finally
        {
            try { File.Delete(concatFile); } catch { }
        }
    }

    private static string BuildUniqueOutputPath(
        ClipCandidate clip,
        string outputDir,
        int index,
        HashSet<string> usedPaths,
        bool overwrite)
    {
        var stem = SanitizeFileName(Path.GetFileNameWithoutExtension(clip.SourceFileName));
        var tagPart = clip.SignalTags.Count > 0 ? SanitizeFileName(string.Join("_", clip.SignalTags.Take(2))) : "clip";
        var ts = TimeSpan.FromSeconds(clip.StartSeconds);
        var timeLabel = $"{(int)ts.TotalMinutes:D2}m{ts.Seconds:D2}s";
        var baseName = $"{stem}_clip{index:D3}_{timeLabel}_{tagPart}";
        var candidate = Path.Combine(outputDir, $"{baseName}.mp4");

        int suffix = 1;
        while (usedPaths.Contains(candidate) || (!overwrite && File.Exists(candidate)))
        {
            candidate = Path.Combine(outputDir, $"{baseName}_{suffix}.mp4");
            suffix++;
        }

        return candidate;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        return cleaned.Trim('_');
    }

    private static async Task<(int ExitCode, string ErrorTail)> ExecuteFfmpegWithProgressAsync(
        string ffmpegPath,
        List<string> args,
        double expectedDurationSeconds,
        Action<double, string?> onProgress,
        CancellationToken cancellationToken)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            process.StartInfo.ArgumentList.Add(arg);

        var errLines = new Queue<string>(32);
        process.Start();

        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (errLines.Count >= 30) errLines.Dequeue();
                errLines.Enqueue(line);
            }
        }, cancellationToken);

        string? lastSpeed = null;
        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith("speed=", StringComparison.Ordinal))
            {
                lastSpeed = line["speed=".Length..].Trim();
            }
            else if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                     long.TryParse(line["out_time_us=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var outUs) &&
                     expectedDurationSeconds > 0)
            {
                var pct = Math.Clamp((outUs / 1_000_000.0) / expectedDurationSeconds * 100.0, 0, 100);
                onProgress(pct, lastSpeed);
            }
            else if (line == "progress=end")
            {
                onProgress(100, lastSpeed);
            }
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stderrTask.ConfigureAwait(false);

        return (process.ExitCode, string.Join(Environment.NewLine, errLines));
    }
}
