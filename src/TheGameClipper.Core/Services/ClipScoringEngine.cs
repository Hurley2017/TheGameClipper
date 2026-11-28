using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed class ClipScoringEngine
{
    private const double BinSizeSeconds = 0.5;

    public static void ComputeBaselines(AnalysisTimeline timeline)
    {
        if (timeline.AudioSamples.Count > 0)
        {
            var validRms = timeline.AudioSamples
                .Select(s => s.RmsDb)
                .Where(db => db > -85.0)
                .OrderBy(db => db)
                .ToArray();

            if (validRms.Length > 0)
            {
                var median = validRms[validRms.Length / 2];
                var absDevs = validRms.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToArray();
                var mad = absDevs[absDevs.Length / 2];
                timeline.BaselineAudioRmsDb = median;
                timeline.AudioRmsStdDevDb = Math.Clamp(mad * 1.4826, 2.5, 16.0);
            }
        }

        if (timeline.MotionSamples.Count > 0)
        {
            var motionVals = timeline.MotionSamples
                .Select(m => m.FrameDiffMean)
                .OrderBy(v => v)
                .ToArray();
            var median = motionVals[motionVals.Length / 2];
            var absDevs = motionVals.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToArray();
            var mad = absDevs[absDevs.Length / 2];
            timeline.BaselineMotionMean = median;
            timeline.MotionStdDev = Math.Clamp(mad * 1.4826, 0.75, 25.0);
        }
    }

    public List<ClipCandidate> GenerateClips(
        VideoSourceItem source,
        ClippingPreferences rawPreferences)
    {
        var intent = UserIntentParser.Parse(rawPreferences);
        var prefs = intent.EffectivePreferences;
        var existingManual = source.Clips.Where(c => c.IsManual).ToList();

        var duration = Math.Max(source.DurationSeconds, source.Timeline?.DurationSeconds ?? 0);
        if (duration <= 0.5)
            return existingManual;

        var timeline = source.Timeline;
        var results = new List<ClipCandidate>();

        if (timeline is not null &&
            (timeline.AudioSamples.Count > 0 || timeline.MotionSamples.Count > 0 || timeline.TranscriptSegments.Count > 0))
        {
            ComputeBaselines(timeline);
            var binCount = Math.Max(1, (int)Math.Ceiling(duration / BinSizeSeconds));
            var audioZ = new double[binCount];
            var peakBonus = new double[binCount];
            var motionZ = new double[binCount];
            var silenceMask = new bool[binCount];
            var laughterScore = new double[binCount];
            var keywordScore = new double[binCount];
            var binKeywords = new List<string>[binCount];
            var binSnippets = new string?[binCount];

            // 1. Bin audio samples
            foreach (var sample in timeline.AudioSamples)
            {
                var idx = Math.Clamp((int)(sample.TimeSeconds / BinSizeSeconds), 0, binCount - 1);
                var z = (sample.RmsDb - timeline.BaselineAudioRmsDb) / timeline.AudioRmsStdDevDb;
                audioZ[idx] = Math.Max(audioZ[idx], Math.Clamp(z, 0, 5.0));

                var crestBoost = sample.PeakDb > -6.0 && sample.CrestFactorDb > 6.0 ? 0.6 : 0.0;
                peakBonus[idx] = Math.Max(peakBonus[idx], crestBoost);
            }

            // 2. Detect sustained laughter / hyped voice modulation clusters across 2s-5s windows
            for (int i = 0; i < binCount; i++)
            {
                int activeCount = 0;
                double energySum = 0;
                int startW = Math.Max(0, i - 3);
                int endW = Math.Min(binCount - 1, i + 3);
                for (int j = startW; j <= endW; j++)
                {
                    if (audioZ[j] >= 0.85) activeCount++;
                    energySum += audioZ[j];
                }

                if (activeCount >= 3)
                {
                    laughterScore[i] = Math.Clamp((energySum / (endW - startW + 1)) * 0.9, 0, 3.0);
                }
            }

            // 3. Bin motion / scene change samples
            foreach (var sample in timeline.MotionSamples)
            {
                var idx = Math.Clamp((int)(sample.TimeSeconds / BinSizeSeconds), 0, binCount - 1);
                var z = (sample.FrameDiffMean - timeline.BaselineMotionMean) / timeline.MotionStdDev;
                var flashBoost = sample.SceneChangeScore > timeline.BaselineMotionMean * 3.5 + 18.0 ? 0.75 : 0.0;
                motionZ[idx] = Math.Max(motionZ[idx], Math.Clamp(z + flashBoost, 0, 5.0));
            }

            // 4. Mark silence intervals
            foreach (var sil in timeline.SilenceIntervals)
            {
                int sIdx = Math.Clamp((int)Math.Floor(sil.StartSeconds / BinSizeSeconds), 0, binCount - 1);
                int eIdx = Math.Clamp((int)Math.Ceiling(sil.EndSeconds / BinSizeSeconds) - 1, 0, binCount - 1);
                for (int i = sIdx; i <= eIdx; i++)
                    silenceMask[i] = true;
            }

            // 5. Match speech keywords in Whisper transcript segments
            var keywords = prefs.ParseKeywords();
            if (keywords.Count > 0 && timeline.TranscriptSegments.Count > 0)
            {
                foreach (var seg in timeline.TranscriptSegments)
                {
                    var matched = keywords
                        .Where(kw => seg.Text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (matched.Count == 0) continue;

                    int sIdx = Math.Clamp((int)(seg.StartSeconds / BinSizeSeconds), 0, binCount - 1);
                    int eIdx = Math.Clamp((int)(seg.EndSeconds / BinSizeSeconds), 0, binCount - 1);
                    var hitBoost = Math.Min(3.5, 1.8 + 0.65 * (matched.Count - 1));
                    for (int i = sIdx; i <= eIdx; i++)
                    {
                        keywordScore[i] = Math.Max(keywordScore[i], hitBoost);
                        binKeywords[i] ??= [];
                        foreach (var kw in matched)
                        {
                            if (!binKeywords[i].Contains(kw, StringComparer.OrdinalIgnoreCase))
                                binKeywords[i].Add(kw);
                        }
                        binSnippets[i] ??= seg.Text;
                    }
                }
            }

            // 6. Fuse signals into priority score + smooth non-saturating 0-99.9 display score per 0.5s bin
            var rawScores = new double[binCount];
            var normalizedScores = new double[binCount];
            for (int i = 0; i < binCount; i++)
            {
                var audioComponent = (audioZ[i] + peakBonus[i]) * 18.0 * prefs.AudioSpikeWeight;
                var laughComponent = laughterScore[i] * 14.0 * prefs.LaughterBurstWeight;
                var motionComponent = motionZ[i] * 16.0 * prefs.MotionBurstWeight;
                var kwComponent = keywordScore[i] * 24.0 * prefs.SpeechKeywordWeight;
                var silencePenalty = silenceMask[i] ? 26.0 * prefs.SilencePenaltyWeight : 0.0;

                // Synergy bonus when audio excitement and high game action happen together.
                var synergy = (audioZ[i] >= 1.1 && motionZ[i] >= 1.1) ? 14.0 : 0.0;

                var total = Math.Max(0, audioComponent + laughComponent + motionComponent + kwComponent + synergy - silencePenalty);
                rawScores[i] = total;
                // Smooth curve prevents all intense clips from saturating at 100.0 so relative rank stays intact.
                normalizedScores[i] = total <= 0 ? 0 : Math.Round(99.5 * (1.0 - Math.Exp(-total / 65.0)), 1);
            }

            // Smooth slightly (3-bin window) to capture contiguous action bursts
            var smoothed = new double[binCount];
            var smoothedRaw = new double[binCount];
            for (int i = 0; i < binCount; i++)
            {
                double sum = normalizedScores[i] * 2.0;
                double rawSum = rawScores[i] * 2.0;
                double w = 2.0;
                if (i > 0) { sum += normalizedScores[i - 1]; rawSum += rawScores[i - 1]; w += 1.0; }
                if (i + 1 < binCount) { sum += normalizedScores[i + 1]; rawSum += rawScores[i + 1]; w += 1.0; }
                smoothed[i] = sum / w;
                smoothedRaw[i] = rawSum / w;
            }

            // 7. Pick local maxima above threshold (or keyword hits)
            var peaks = new List<(int Index, double DisplayScore, double RawPriority)>();
            for (int i = 0; i < binCount; i++)
            {
                var left = i > 0 ? smoothedRaw[i - 1] : -1;
                var right = i + 1 < binCount ? smoothedRaw[i + 1] : -1;
                bool isLocalPeak = smoothedRaw[i] >= left && smoothedRaw[i] >= right && smoothedRaw[i] > 0;
                bool hasKeyword = keywordScore[i] > 0 && prefs.SpeechKeywordWeight > 0;

                if (isLocalPeak && (smoothed[i] >= prefs.MinScoreThreshold || hasKeyword))
                {
                    peaks.Add((i, Math.Max(smoothed[i], normalizedScores[i]), Math.Max(smoothedRaw[i], rawScores[i])));
                }
            }

            // Sort descending by unclamped raw priority so the strongest moments always win
            var candidates = new List<ClipCandidate>();
            foreach (var (peakIdx, peakScore, _) in peaks.OrderByDescending(p => p.RawPriority))
            {
                var peakTime = peakIdx * BinSizeSeconds;
                var start = Math.Max(0, peakTime - prefs.PreRollSeconds);
                var end = Math.Min(duration, peakTime + prefs.PostRollSeconds);

                // Expand into adjacent active bins while staying below MaxClipSeconds
                int l = peakIdx;
                while (l > 0 && smoothed[l - 1] >= prefs.MinScoreThreshold * 0.7 && (end - ((l - 1) * BinSizeSeconds)) <= prefs.MaxClipSeconds)
                {
                    l--;
                    start = Math.Min(start, Math.Max(0, l * BinSizeSeconds - 1.5));
                }

                int r = peakIdx;
                while (r + 1 < binCount && smoothed[r + 1] >= prefs.MinScoreThreshold * 0.7 && (((r + 1) * BinSizeSeconds) - start) <= prefs.MaxClipSeconds)
                {
                    r++;
                    end = Math.Max(end, Math.Min(duration, (r + 1) * BinSizeSeconds + 1.5));
                }

                if (prefs.TrimSilenceBoundaries)
                {
                    (start, end) = TrimSilenceAtBoundaries(start, end, peakTime, timeline.SilenceIntervals);
                }

                // Enforce MinClipSeconds without crossing video bounds
                if (end - start < prefs.MinClipSeconds)
                {
                    var deficit = prefs.MinClipSeconds - (end - start);
                    start = Math.Max(0, start - deficit / 2.0);
                    end = Math.Min(duration, end + deficit / 2.0);
                    if (end - start < prefs.MinClipSeconds && start > 0)
                        start = Math.Max(0, end - prefs.MinClipSeconds);
                    if (end - start < prefs.MinClipSeconds && end < duration)
                        end = Math.Min(duration, start + prefs.MinClipSeconds);
                }

                if (end - start > prefs.MaxClipSeconds)
                {
                    // Center around peak while respecting max duration
                    start = Math.Max(0, peakTime - prefs.MaxClipSeconds * 0.55);
                    end = Math.Min(duration, start + prefs.MaxClipSeconds);
                }

                if (end - start < 1.5)
                    continue;

                // Gather tags and matched keywords in [start, end]
                int sBin = Math.Clamp((int)(start / BinSizeSeconds), 0, binCount - 1);
                int eBin = Math.Clamp((int)(end / BinSizeSeconds), 0, binCount - 1);
                var tags = new List<string>();
                var matchedKws = new List<string>();
                string? snippet = null;

                double maxAudio = 0, maxLaugh = 0, maxMotion = 0;
                for (int b = sBin; b <= eBin; b++)
                {
                    maxAudio = Math.Max(maxAudio, audioZ[b]);
                    maxLaugh = Math.Max(maxLaugh, laughterScore[b]);
                    maxMotion = Math.Max(maxMotion, motionZ[b]);
                    if (binKeywords[b] is not null)
                    {
                        foreach (var k in binKeywords[b])
                        {
                            if (!matchedKws.Contains(k, StringComparer.OrdinalIgnoreCase))
                                matchedKws.Add(k);
                        }
                    }
                    snippet ??= binSnippets[b];
                }

                if (maxAudio >= 1.1) tags.Add("Audio");
                if (maxLaugh >= 1.0) tags.Add("Voice/Laugh");
                if (maxMotion >= 1.1) tags.Add("Action");
                if (matchedKws.Count > 0) tags.Add("Keyword");
                if (tags.Count == 0) tags.Add("Highlight");

                var reasonParts = new List<string>();
                if (maxAudio >= 1.1) reasonParts.Add("Audio Spike");
                if (maxLaugh >= 1.0) reasonParts.Add("Reaction Burst");
                if (maxMotion >= 1.1) reasonParts.Add("High Action");
                if (matchedKws.Count > 0) reasonParts.Add($"Keywords: {string.Join(", ", matchedKws.Take(3))}");
                var reason = reasonParts.Count > 0 ? string.Join(" • ", reasonParts) : "Content Highlight";

                var candidate = new ClipCandidate
                {
                    SourceId = source.Id,
                    SourceFilePath = source.FilePath,
                    StartSeconds = Math.Round(start, 2),
                    EndSeconds = Math.Round(end, 2),
                    PeakSeconds = Math.Round(peakTime, 2),
                    Score = Math.Round(peakScore, 1),
                    Title = matchedKws.Count > 0 ? $"\"{matchedKws[0]}\" Moment" : $"{tags[0]} Highlight",
                    ReasonSummary = reason,
                    SignalTags = tags,
                    MatchedKeywords = matchedKws,
                    TranscriptSnippet = snippet,
                    IsSelected = true
                };

                // Merge into existing candidate if overlapping or closer than MergeGapSeconds
                var overlapping = candidates.FirstOrDefault(existing =>
                    candidate.StartSeconds <= existing.EndSeconds + prefs.MergeGapSeconds &&
                    candidate.EndSeconds >= existing.StartSeconds - prefs.MergeGapSeconds);

                if (overlapping is not null)
                {
                    var mergedStart = Math.Min(overlapping.StartSeconds, candidate.StartSeconds);
                    var mergedEnd = Math.Max(overlapping.EndSeconds, candidate.EndSeconds);
                    if (mergedEnd - mergedStart <= prefs.MaxClipSeconds)
                    {
                        overlapping.StartSeconds = mergedStart;
                        overlapping.EndSeconds = mergedEnd;
                        if (candidate.Score > overlapping.Score)
                        {
                            overlapping.Score = candidate.Score;
                            overlapping.PeakSeconds = candidate.PeakSeconds;
                        }
                        foreach (var tag in candidate.SignalTags)
                        {
                            if (!overlapping.SignalTags.Contains(tag))
                                overlapping.SignalTags.Add(tag);
                        }
                        foreach (var kw in candidate.MatchedKeywords)
                        {
                            if (!overlapping.MatchedKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase))
                                overlapping.MatchedKeywords.Add(kw);
                        }
                        overlapping.TranscriptSnippet ??= candidate.TranscriptSnippet;
                    }
                    // Otherwise skip duplicate lower-ranked overlapping peak.
                }
                else
                {
                    candidates.Add(candidate);
                }
            }

            results.AddRange(
                candidates
                    .OrderByDescending(c => c.Score)
                    .Take(prefs.MaxClipsPerVideo)
                    .OrderBy(c => c.StartSeconds));
        }

        // Add parsed manual time ranges from preferences.
        foreach (var manual in intent.ManualRanges)
        {
            var clampedStart = Math.Clamp(manual.StartSeconds, 0, Math.Max(0, duration - 0.5));
            var clampedEnd = Math.Clamp(manual.EndSeconds, clampedStart + 0.5, duration);
            if (clampedEnd <= clampedStart) continue;

            results.Add(new ClipCandidate
            {
                SourceId = source.Id,
                SourceFilePath = source.FilePath,
                StartSeconds = Math.Round(clampedStart, 2),
                EndSeconds = Math.Round(clampedEnd, 2),
                PeakSeconds = Math.Round((clampedStart + clampedEnd) / 2.0, 2),
                Score = 100.0,
                Title = manual.Label,
                ReasonSummary = "User Manual Range",
                SignalTags = ["Manual"],
                IsManual = true,
                IsSelected = true
            });
        }

        // Preserve any UI-created manual clips that don't duplicate parsed ranges.
        foreach (var prevManual in existingManual)
        {
            bool alreadyPresent = results.Any(r =>
                r.IsManual &&
                Math.Abs(r.StartSeconds - prevManual.StartSeconds) < 0.5 &&
                Math.Abs(r.EndSeconds - prevManual.EndSeconds) < 0.5);
            if (!alreadyPresent)
                results.Add(prevManual);
        }

        return results.OrderBy(c => c.StartSeconds).ToList();
    }

    private static (double Start, double End) TrimSilenceAtBoundaries(
        double start,
        double end,
        double peakTime,
        IReadOnlyList<SilenceInterval> silences)
    {
        const double bufferNearAction = 1.0;

        foreach (var sil in silences)
        {
            // Leading silence overlapping start before peak
            if (sil.StartSeconds <= start + 0.5 && sil.EndSeconds > start && sil.EndSeconds < peakTime - bufferNearAction)
            {
                start = Math.Max(start, sil.EndSeconds - 0.5);
            }

            // Trailing silence overlapping end after peak
            if (sil.StartSeconds > peakTime + bufferNearAction && sil.StartSeconds < end && sil.EndSeconds >= end - 0.5)
            {
                end = Math.Min(end, sil.StartSeconds + 0.5);
            }
        }

        return (start, Math.Max(start + 1.0, end));
    }
}
