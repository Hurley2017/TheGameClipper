using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed partial class HardwareEncoderProbe
{
    private static readonly string[] CandidateEncoders =
    [
        "av1_nvenc", "hevc_nvenc", "h264_nvenc",
        "av1_qsv", "hevc_qsv", "h264_qsv",
        "av1_amf", "hevc_amf", "h264_amf",
        "libx264", "libx265"
    ];

    public async Task<HardwareProbeResult> ProbeAsync(
        string? customFfmpegPath = null,
        string? customWhisperExe = null,
        string? customWhisperModel = null,
        CancellationToken cancellationToken = default)
    {
        var result = new HardwareProbeResult
        {
            FfmpegPath = ToolLocator.FindExecutable("ffmpeg.exe", customFfmpegPath) ?? string.Empty,
            FfprobePath = ToolLocator.FindExecutable("ffprobe.exe") ?? string.Empty,
            WhisperExePath = ToolLocator.FindWhisperExecutable(customWhisperExe),
            WhisperModelPath = ToolLocator.FindWhisperModel(customWhisperModel)
        };

        result.FfmpegAvailable = !string.IsNullOrEmpty(result.FfmpegPath);
        result.FfprobeAvailable = !string.IsNullOrEmpty(result.FfprobePath);

        if (string.IsNullOrEmpty(result.FfprobePath) && result.FfmpegAvailable)
        {
            var siblingProbe = Path.Combine(Path.GetDirectoryName(result.FfmpegPath) ?? string.Empty, "ffprobe.exe");
            if (File.Exists(siblingProbe))
            {
                result.FfprobePath = siblingProbe;
                result.FfprobeAvailable = true;
            }
        }

        await ProbeWindowsGpusAsync(result, cancellationToken).ConfigureAwait(false);

        if (!result.FfmpegAvailable)
        {
            result.DiagnosticLines.Add("FFmpeg executable not found on PATH or standard directories.");
            return result;
        }

        var versionOut = await RunProcessCaptureAsync(result.FfmpegPath, ["-hide_banner", "-version"], cancellationToken).ConfigureAwait(false);
        if (versionOut.ExitCode == 0)
        {
            var firstLine = versionOut.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            result.FfmpegVersion = firstLine ?? "FFmpeg";
        }

        var hwaccelOut = await RunProcessCaptureAsync(result.FfmpegPath, ["-hide_banner", "-hwaccels"], cancellationToken).ConfigureAwait(false);
        foreach (var line in hwaccelOut.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!trimmed.EndsWith(':') && !trimmed.Contains(' '))
                result.HardwareAccels.Add(trimmed);
        }

        var encodersOut = await RunProcessCaptureAsync(result.FfmpegPath, ["-hide_banner", "-encoders"], cancellationToken).ConfigureAwait(false);
        foreach (var line in encodersOut.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = EncoderLineRegex().Match(line);
            if (match.Success)
                result.CompiledEncoders.Add(match.Groups[1].Value);
        }

        // Actually run a 1-frame null encode self-test for each candidate compiled into FFmpeg.
        // Static FFmpeg builds list h264_nvenc even when nvcuda.dll / NVIDIA GPU is absent.
        var toVerify = CandidateEncoders.Where(e => result.CompiledEncoders.Contains(e)).ToArray();
        var verifyTasks = toVerify.Select(async encoder =>
        {
            var ok = await TestEncoderAsync(result.FfmpegPath, encoder, cancellationToken).ConfigureAwait(false);
            return (encoder, ok);
        });

        foreach (var (encoder, ok) in await Task.WhenAll(verifyTasks).ConfigureAwait(false))
        {
            if (ok)
                result.VerifiedEncoders.Add(encoder);
            else
                result.DiagnosticLines.Add($"Encoder '{encoder}' compiled in FFmpeg but unavailable on current GPU/driver.");
        }

        result.HasWorkingCudaDecode = result.HardwareAccels.Contains("cuda") && result.HasWorkingNvenc;
        result.HasWorkingD3d11Decode = result.HardwareAccels.Contains("d3d11va");
        result.RecommendedFfmpegEncoder = SelectPreferredEncoder(EncoderPreference.AutoPreferNvenc, result, allowFallback: true);

        return result;
    }

    public static IReadOnlyList<string> BuildEncoderChain(
        EncoderPreference preference,
        HardwareProbeResult probe,
        bool allowFallback)
    {
        if (preference == EncoderPreference.StreamCopy)
            return ["copy"];

        string[] requestedOrder = preference switch
        {
            EncoderPreference.AutoPreferNvenc => ["h264_nvenc", "hevc_nvenc", "av1_nvenc", "h264_qsv", "hevc_qsv", "h264_amf", "libx264", "libx265"],
            EncoderPreference.NvencH264 => ["h264_nvenc", "h264_qsv", "h264_amf", "libx264"],
            EncoderPreference.NvencHevc => ["hevc_nvenc", "hevc_qsv", "hevc_amf", "libx265", "libx264"],
            EncoderPreference.NvencAv1 => ["av1_nvenc", "av1_qsv", "av1_amf", "hevc_nvenc", "libx264"],
            EncoderPreference.QsvH264 => ["h264_qsv", "h264_nvenc", "libx264"],
            EncoderPreference.QsvHevc => ["hevc_qsv", "hevc_nvenc", "libx265", "libx264"],
            EncoderPreference.AmfH264 => ["h264_amf", "libx264"],
            EncoderPreference.AmfHevc => ["hevc_amf", "libx265", "libx264"],
            EncoderPreference.CpuX264 => ["libx264"],
            EncoderPreference.CpuX265 => ["libx265", "libx264"],
            _ => ["libx264"]
        };

        if (!allowFallback && preference != EncoderPreference.AutoPreferNvenc)
            return [requestedOrder[0]];

        var verified = requestedOrder.Where(e => probe.VerifiedEncoders.Contains(e)).ToList();
        if (verified.Count > 0)
            return verified;

        var compiled = requestedOrder.Where(e => probe.CompiledEncoders.Contains(e)).ToList();
        return compiled.Count > 0 ? compiled : ["libx264"];
    }

    public static string SelectPreferredEncoder(
        EncoderPreference preference,
        HardwareProbeResult probe,
        bool allowFallback)
    {
        var chain = BuildEncoderChain(preference, probe, allowFallback);
        return chain[0];
    }

    private static async Task<bool> TestEncoderAsync(string ffmpegPath, string encoder, CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.08",
            "-frames:v", "1",
            "-pix_fmt", "yuv420p",
            "-c:v", encoder,
            "-f", "null", "-"
        };

        var run = await RunProcessCaptureAsync(ffmpegPath, args, cancellationToken, timeoutMs: 8000).ConfigureAwait(false);
        return run.ExitCode == 0;
    }

    private static async Task ProbeWindowsGpusAsync(HardwareProbeResult result, CancellationToken cancellationToken)
    {
        var gpus = new List<GpuAdapterInfo>();

        if (OperatingSystem.IsWindows())
        {
            ReadGpusFromRegistry(gpus);
        }

        // Also query nvidia-smi if installed for accurate VRAM & driver info.
        var nvidiaSmi = ToolLocator.FindExecutable("nvidia-smi.exe");
        if (nvidiaSmi is not null)
        {
            var smiOut = await RunProcessCaptureAsync(
                nvidiaSmi,
                ["--query-gpu=name,memory.total,driver_version", "--format=csv,noheader,nounits"],
                cancellationToken,
                timeoutMs: 5000).ConfigureAwait(false);

            if (smiOut.ExitCode == 0)
            {
                foreach (var line in smiOut.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Length >= 3)
                    {
                        var vramMb = double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) ? mb : 0;
                        var smiGpu = new GpuAdapterInfo(parts[0], "NVIDIA", (long)(vramMb * 1024 * 1024), parts[2]);
                        var existingIndex = gpus.FindIndex(g => g.Name.Equals(smiGpu.Name, StringComparison.OrdinalIgnoreCase));
                        if (existingIndex >= 0)
                            gpus[existingIndex] = smiGpu;
                        else
                            gpus.Insert(0, smiGpu);
                    }
                }
            }
        }

        result.Gpus = gpus;
    }

    [SupportedOSPlatform("windows")]
    private static void ReadGpusFromRegistry(List<GpuAdapterInfo> gpus)
    {
        const string displayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(displayClassKey);
            if (root is null) return;

            foreach (var subKeyName in root.GetSubKeyNames())
            {
                if (!int.TryParse(subKeyName, out _)) continue;
                using var sub = root.OpenSubKey(subKeyName);
                if (sub is null) continue;

                var desc = sub.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc)) continue;

                var vendor = sub.GetValue("ProviderName") as string ?? string.Empty;
                var driverVersion = sub.GetValue("DriverVersion") as string ?? string.Empty;
                long vram = 0;

                var qwMem = sub.GetValue("HardwareInformation.qwMemorySize");
                if (qwMem is long l) vram = l;
                else if (qwMem is byte[] bytes && bytes.Length >= 8) vram = BitConverter.ToInt64(bytes, 0);
                else if (sub.GetValue("HardwareInformation.MemorySize") is int i) vram = (uint)i;

                if (!gpus.Any(g => g.Name.Equals(desc, StringComparison.OrdinalIgnoreCase)))
                    gpus.Add(new GpuAdapterInfo(desc, vendor, vram, driverVersion));
            }
        }
        catch
        {
            // Registry read failure should never block startup.
        }
    }

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessCaptureAsync(
        string fileName,
        IEnumerable<string> args,
        CancellationToken cancellationToken,
        int timeoutMs = 15000)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
            process.StartInfo.ArgumentList.Add(arg);

        process.Start();
        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (cancellationToken.IsCancellationRequested)
                throw;
            return (-1, string.Empty, "Timed out");
        }

        return (process.ExitCode, await stdOutTask.ConfigureAwait(false), await stdErrTask.ConfigureAwait(false));
    }

    [GeneratedRegex(@"^\s*V[\.A-Z]{5}\s+([^\s]+)\s+")]
    private static partial Regex EncoderLineRegex();
}
