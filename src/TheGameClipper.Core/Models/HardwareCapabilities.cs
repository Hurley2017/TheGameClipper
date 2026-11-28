namespace TheGameClipper.Core.Models;

public enum EncoderPreference
{
    AutoPreferNvenc,
    NvencH264,
    NvencHevc,
    NvencAv1,
    QsvH264,
    QsvHevc,
    AmfH264,
    AmfHevc,
    CpuX264,
    CpuX265,
    StreamCopy
}

public enum NvencPreset
{
    P1,
    P2,
    P3,
    P4,
    P5,
    P6,
    P7
}

public sealed record GpuAdapterInfo(
    string Name,
    string Vendor,
    long AdapterRamBytes,
    string DriverVersion)
{
    public bool IsNvidia => Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                         || Vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
    public bool IsIntel => Name.Contains("Intel", StringComparison.OrdinalIgnoreCase);
    public bool IsAmd => Name.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                      || Name.Contains("Radeon", StringComparison.OrdinalIgnoreCase);
}

public sealed class HardwareProbeResult
{
    public bool FfmpegAvailable { get; set; }
    public bool FfprobeAvailable { get; set; }
    public string FfmpegPath { get; set; } = string.Empty;
    public string FfprobePath { get; set; } = string.Empty;
    public string FfmpegVersion { get; set; } = string.Empty;

    public List<GpuAdapterInfo> Gpus { get; set; } = [];
    public HashSet<string> CompiledEncoders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> VerifiedEncoders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> HardwareAccels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasWorkingNvenc =>
        VerifiedEncoders.Contains("h264_nvenc") ||
        VerifiedEncoders.Contains("hevc_nvenc") ||
        VerifiedEncoders.Contains("av1_nvenc");

    public bool HasWorkingCudaDecode { get; set; }
    public bool HasWorkingD3d11Decode { get; set; }

    public string RecommendedFfmpegEncoder { get; set; } = "libx264";
    public string? WhisperExePath { get; set; }
    public string? WhisperModelPath { get; set; }
    public bool WhisperAvailable => !string.IsNullOrWhiteSpace(WhisperExePath) && !string.IsNullOrWhiteSpace(WhisperModelPath);

    public List<string> DiagnosticLines { get; set; } = [];
}
