using TheGameClipper.Core.Models;

namespace TheGameClipper.App.ViewModels;

public sealed class VideoSourceViewModel : ObservableObject
{
    public VideoSourceViewModel(VideoSourceItem model)
    {
        Model = model;
    }

    public VideoSourceItem Model { get; }
    public string FileName => Model.FileName;
    public string FilePath => Model.FilePath;
    public long FileSizeBytes => Model.FileSizeBytes;
    public double DurationSeconds => Model.DurationSeconds;

    public string MetadataSummary
    {
        get
        {
            var dur = TimeSpan.FromSeconds(Model.DurationSeconds);
            var durText = dur.TotalHours >= 1
                ? $"{(int)dur.TotalHours}:{dur.Minutes:D2}:{dur.Seconds:D2}"
                : $"{dur.Minutes:D2}:{dur.Seconds:D2}";
            var res = Model.Width > 0 ? $"{Model.Width}x{Model.Height} • {Model.Fps:0.#}fps" : "Unprobed";
            var audio = Model.HasAudio ? $"{Model.AudioCodec}" : "No Audio";
            return $"{durText} • {res} • {audio}";
        }
    }

    public string StatusMessage => Model.StatusMessage;
    public double ProgressPercent => Model.ProgressPercent;
    public bool IsBusy => Model.Status is VideoAnalysisStatus.Probing or VideoAnalysisStatus.AnalyzingSignals or VideoAnalysisStatus.TranscribingSpeech or VideoAnalysisStatus.Scoring;
    public int ClipCount => Model.Clips.Count;

    public void RefreshFromModel()
    {
        OnPropertyChanged(nameof(MetadataSummary));
        OnPropertyChanged(nameof(DurationSeconds));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(ClipCount));
    }
}
