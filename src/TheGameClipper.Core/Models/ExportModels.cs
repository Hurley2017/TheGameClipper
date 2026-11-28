namespace TheGameClipper.Core.Models;

public enum OutputAspectMode
{
    Original,
    Vertical9x16Blur,
    Vertical9x16CenterCrop
}

public sealed class ExportSettings
{
    public string OutputDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "TheGameClipper");

    public EncoderPreference EncoderPreference { get; set; } = EncoderPreference.AutoPreferNvenc;
    public NvencPreset NvencPreset { get; set; } = NvencPreset.P4;
    public int QualityCq { get; set; } = 19;
    public int AudioBitrateKbps { get; set; } = 192;
    public bool UseHardwareDecode { get; set; } = true;
    public bool EnableNvencSpatialTemporalAq { get; set; } = true;
    public bool AutoFallbackOnEncoderFailure { get; set; } = true;
    public OutputAspectMode AspectMode { get; set; } = OutputAspectMode.Original;
    public bool CompileHighlightReel { get; set; }
    public bool OverwriteExisting { get; set; } = true;
    public int MaxConcurrentExports { get; set; } = 1;
}

public sealed record ExportProgress(
    int CurrentClipIndex,
    int TotalClips,
    string CurrentClipName,
    double ClipPercent,
    double OverallPercent,
    string EncoderUsed,
    string? SpeedText,
    string StatusMessage);

public sealed class ExportBatchResult
{
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<string> ExportedFiles { get; set; } = [];
    public string? CompiledReelPath { get; set; }
    public List<string> Errors { get; set; } = [];
    public bool UsedFallbackEncoder { get; set; }
}
