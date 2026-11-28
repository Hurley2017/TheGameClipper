using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.Tests;

internal static class ClipScoringEngineTests
{
    public static Task TestScoringAndMergingAsync()
    {
        var timeline = new AnalysisTimeline
        {
            DurationSeconds = 100.0
        };

        for (double t = 0; t < 100.0; t += 0.5)
        {
            bool inActionPeak = t is >= 30.0 and <= 34.0;
            bool inReactionPeak = t is >= 72.0 and <= 77.0;

            double rms = inActionPeak ? -11.0 : (inReactionPeak ? -13.0 : -36.0);
            double peak = inActionPeak ? -2.0 : (inReactionPeak ? -4.0 : -28.0);
            double motion = inActionPeak ? 19.0 : (inReactionPeak ? 8.0 : 1.5);

            timeline.AudioSamples.Add(new AudioWindowSample(t, rms, peak, peak - rms));
            timeline.MotionSamples.Add(new MotionWindowSample(t, motion, motion * 2.5));
        }

        // Trailing silence right after the 30-34s peak
        timeline.SilenceIntervals.Add(new SilenceInterval(35.5, 48.0));
        timeline.TranscriptSegments.Add(new TranscriptSegment(73.0, 76.0, "Wait what, clip that clutch!"));

        var source = new VideoSourceItem
        {
            FilePath = @"C:\videos\match01.mp4",
            DurationSeconds = 100.0,
            AudioChannels = 2,
            Timeline = timeline
        };

        var prefs = new ClippingPreferences
        {
            KeywordsRaw = "clip that, clutch",
            ManualRangesRaw = "05:00-05:10", // outside duration -> clamped/ignored cleanly
            PreRollSeconds = 5.0,
            PostRollSeconds = 6.0,
            MinClipSeconds = 5.0,
            MaxClipSeconds = 25.0,
            TrimSilenceBoundaries = true,
            MinScoreThreshold = 40.0
        };

        var engine = new ClipScoringEngine();
        var clips = engine.GenerateClips(source, prefs);

        Assert.True(clips.Count >= 2, $"Expected at least 2 highlights, got {clips.Count}");
        Assert.True(clips.Any(c => c.StartSeconds <= 32.0 && c.EndSeconds >= 33.0 && c.SignalTags.Contains("Action")), "Finds combat/action peak around 32s");
        var actionClip = clips.First(c => c.PeakSeconds is >= 29.0 and <= 35.0);
        Assert.True(actionClip.EndSeconds <= 36.5, $"Trailing silence should be trimmed (got end={actionClip.EndSeconds})");

        var kwClip = clips.FirstOrDefault(c => c.MatchedKeywords.Contains("clip that", StringComparer.OrdinalIgnoreCase));
        Assert.True(kwClip is not null, "Finds Whisper keyword highlight around 74s");
        Assert.True(kwClip!.MatchedKeywords.Contains("clutch", StringComparer.OrdinalIgnoreCase), "Captures second matched keyword");

        return Task.CompletedTask;
    }
}
