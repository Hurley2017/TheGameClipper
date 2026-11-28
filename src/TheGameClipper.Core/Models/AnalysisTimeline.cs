namespace TheGameClipper.Core.Models;

public readonly record struct AudioWindowSample(
    double TimeSeconds,
    double RmsDb,
    double PeakDb,
    double CrestFactorDb);

public readonly record struct SilenceInterval(
    double StartSeconds,
    double EndSeconds)
{
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
}

public readonly record struct MotionWindowSample(
    double TimeSeconds,
    double FrameDiffMean,
    double SceneChangeScore);

public sealed record TranscriptSegment(
    double StartSeconds,
    double EndSeconds,
    string Text);

public sealed class AnalysisTimeline
{
    public double DurationSeconds { get; set; }
    public List<AudioWindowSample> AudioSamples { get; set; } = [];
    public List<SilenceInterval> SilenceIntervals { get; set; } = [];
    public List<MotionWindowSample> MotionSamples { get; set; } = [];
    public List<TranscriptSegment> TranscriptSegments { get; set; } = [];

    public double BaselineAudioRmsDb { get; set; } = -35.0;
    public double AudioRmsStdDevDb { get; set; } = 6.0;
    public double BaselineMotionMean { get; set; } = 2.0;
    public double MotionStdDev { get; set; } = 2.0;
}
