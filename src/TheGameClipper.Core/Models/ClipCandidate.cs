namespace TheGameClipper.Core.Models;

public enum ClipExportStatus
{
    Pending,
    Exporting,
    Completed,
    Failed,
    Skipped
}

public sealed class ClipCandidate
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SourceId { get; set; }
    public string SourceFilePath { get; set; } = string.Empty;
    public string SourceFileName => Path.GetFileName(SourceFilePath);

    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    public double PeakSeconds { get; set; }
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);

    public double Score { get; set; }
    public string Title { get; set; } = string.Empty;
    public string ReasonSummary { get; set; } = string.Empty;
    public List<string> SignalTags { get; set; } = [];
    public List<string> MatchedKeywords { get; set; } = [];
    public string? TranscriptSnippet { get; set; }

    public bool IsSelected { get; set; } = true;
    public bool IsManual { get; set; }
    public ClipExportStatus ExportStatus { get; set; } = ClipExportStatus.Pending;
    public string? ExportedFilePath { get; set; }
    public string? ExportError { get; set; }
}
