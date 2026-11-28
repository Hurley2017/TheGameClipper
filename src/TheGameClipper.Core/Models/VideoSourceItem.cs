namespace TheGameClipper.Core.Models;

public enum VideoAnalysisStatus
{
    Pending,
    Probing,
    AnalyzingSignals,
    TranscribingSpeech,
    Scoring,
    Ready,
    Error
}

public sealed class VideoSourceItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string FilePath { get; set; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public long FileSizeBytes { get; set; }
    public double DurationSeconds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    public string VideoCodec { get; set; } = string.Empty;
    public string PixelFormat { get; set; } = string.Empty;
    public string AudioCodec { get; set; } = string.Empty;
    public int AudioChannels { get; set; }
    public int AudioSampleRate { get; set; }
    public bool HasAudio => AudioChannels > 0;

    public VideoAnalysisStatus Status { get; set; } = VideoAnalysisStatus.Pending;
    public double ProgressPercent { get; set; }
    public string StatusMessage { get; set; } = "Queued";
    public string? ErrorMessage { get; set; }

    public AnalysisTimeline? Timeline { get; set; }
    public List<ClipCandidate> Clips { get; set; } = [];
}
