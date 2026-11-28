using TheGameClipper.Core.Models;

namespace TheGameClipper.App.ViewModels;

public sealed class ClipCandidateViewModel : ObservableObject
{
    public ClipCandidateViewModel(ClipCandidate model, Action onSelectionChanged)
    {
        Model = model;
        _onSelectionChanged = onSelectionChanged;
    }

    private readonly Action _onSelectionChanged;
    public ClipCandidate Model { get; }

    public bool IsSelected
    {
        get => Model.IsSelected;
        set
        {
            if (Model.IsSelected == value) return;
            Model.IsSelected = value;
            OnPropertyChanged();
            _onSelectionChanged();
        }
    }

    public string Title
    {
        get => Model.Title;
        set
        {
            if (Model.Title == value) return;
            Model.Title = value;
            OnPropertyChanged();
        }
    }

    public double StartSeconds
    {
        get => Model.StartSeconds;
        set
        {
            var clamped = Math.Max(0, Math.Min(value, Model.EndSeconds - 1.0));
            if (Math.Abs(Model.StartSeconds - clamped) < 0.01) return;
            Model.StartSeconds = Math.Round(clamped, 2);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DurationSeconds));
            OnPropertyChanged(nameof(TimeRangeText));
        }
    }

    public double EndSeconds
    {
        get => Model.EndSeconds;
        set
        {
            var clamped = Math.Max(Model.StartSeconds + 1.0, value);
            if (Math.Abs(Model.EndSeconds - clamped) < 0.01) return;
            Model.EndSeconds = Math.Round(clamped, 2);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DurationSeconds));
            OnPropertyChanged(nameof(TimeRangeText));
        }
    }

    public double DurationSeconds => Model.DurationSeconds;
    public double Score => Model.Score;
    public string SourceFileName => Model.SourceFileName;
    public string ReasonSummary => Model.ReasonSummary;
    public string TagsText => string.Join(" · ", Model.SignalTags);
    public string? TranscriptSnippet => Model.TranscriptSnippet;
    public bool HasTranscript => !string.IsNullOrWhiteSpace(Model.TranscriptSnippet);
    public bool IsManual => Model.IsManual;
    public string TimeRangeText => $"{FormatTs(StartSeconds)} → {FormatTs(EndSeconds)} ({DurationSeconds:F1}s)";
    public string ExportStatusText => Model.ExportStatus switch
    {
        ClipExportStatus.Completed => "Exported",
        ClipExportStatus.Exporting => "Exporting...",
        ClipExportStatus.Failed => $"Failed",
        _ => string.Empty
    };

    public void RefreshStatus()
    {
        OnPropertyChanged(nameof(ExportStatusText));
        OnPropertyChanged(nameof(TimeRangeText));
        OnPropertyChanged(nameof(DurationSeconds));
    }

    private static string FormatTs(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
    }
}
