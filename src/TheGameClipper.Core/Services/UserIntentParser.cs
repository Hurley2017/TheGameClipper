using System.Globalization;
using System.Text.RegularExpressions;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed record ManualTimeRangeSpec(
    double StartSeconds,
    double EndSeconds,
    string Label);

public sealed record IntentParseResult(
    ClippingPreferences EffectivePreferences,
    List<ManualTimeRangeSpec> ManualRanges,
    List<string> AppliedNotes);

public static partial class UserIntentParser
{
    public static ClippingPreferences CreatePresetDefaults(ContentPreset preset)
    {
        var p = new ClippingPreferences { Preset = preset };
        switch (preset)
        {
            case ContentPreset.FpsCombatAndClutches:
                p.AudioSpikeWeight = 1.15;
                p.LaughterBurstWeight = 0.65;
                p.MotionBurstWeight = 1.35;
                p.SpeechKeywordWeight = 1.4;
                p.PreRollSeconds = 7.0;
                p.PostRollSeconds = 4.5;
                p.MinClipSeconds = 7.0;
                p.MaxClipSeconds = 35.0;
                p.KeywordsRaw = "clip that, clutch, headshot, ace, squad wipe, one hp, cracked, knocked, win";
                break;

            case ContentPreset.FunnyReactionsAndVoice:
                p.AudioSpikeWeight = 1.3;
                p.LaughterBurstWeight = 1.5;
                p.MotionBurstWeight = 0.55;
                p.SpeechKeywordWeight = 1.45;
                p.PreRollSeconds = 8.0;
                p.PostRollSeconds = 6.0;
                p.MinClipSeconds = 8.0;
                p.MaxClipSeconds = 45.0;
                p.KeywordsRaw = "no way, bro, what, clip that, haha, wait, oh my god, dude, lmao";
                break;

            case ContentPreset.HighActionMontage:
                p.AudioSpikeWeight = 1.1;
                p.LaughterBurstWeight = 0.5;
                p.MotionBurstWeight = 1.6;
                p.SpeechKeywordWeight = 0.9;
                p.PreRollSeconds = 3.5;
                p.PostRollSeconds = 3.0;
                p.MinClipSeconds = 4.0;
                p.MaxClipSeconds = 18.0;
                p.MergeGapSeconds = 2.0;
                p.MaxClipsPerVideo = 25;
                break;

            case ContentPreset.SilenceTrimmedHighlights:
                p.AudioSpikeWeight = 1.05;
                p.LaughterBurstWeight = 0.9;
                p.MotionBurstWeight = 1.0;
                p.SpeechKeywordWeight = 1.15;
                p.SilencePenaltyWeight = 1.6;
                p.TrimSilenceBoundaries = true;
                p.MinSilenceSeconds = 1.25;
                p.SilenceThresholdDb = -36.0;
                break;
        }

        return p;
    }

    public static IntentParseResult Parse(ClippingPreferences basePreferences)
    {
        var effective = basePreferences.Clone();
        var notes = new List<string>();
        var prompt = basePreferences.UserPrompt?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var lower = prompt.ToLowerInvariant();
            var keywords = effective.ParseKeywords();

            // 1. Extract quoted phrases ("clip that", 'nice shot')
            foreach (Match m in QuotedPhraseRegex().Matches(prompt))
            {
                var phrase = m.Groups[1].Value.Trim();
                if (phrase.Length >= 2 && !keywords.Contains(phrase, StringComparer.OrdinalIgnoreCase))
                {
                    keywords.Add(phrase);
                    notes.Add($"Keyword +\"{phrase}\"");
                }
            }

            // 2. Extract explicit keyword lists ("keywords: ace, clutch, insane")
            var kwListMatch = KeywordListRegex().Match(prompt);
            if (kwListMatch.Success)
            {
                foreach (var kw in kwListMatch.Groups[1].Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var cleaned = kw.Trim('"', '\'', '.');
                    if (cleaned.Length >= 2 && !keywords.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                    {
                        keywords.Add(cleaned);
                        notes.Add($"Keyword +\"{cleaned}\"");
                    }
                }
            }

            // 3. Domain words mentioned directly in natural prompt
            string[] commonCallouts = ["clutch", "headshot", "ace", "squad wipe", "victory", "winner", "kill", "pentakill", "boss", "rage", "scream", "laugh", "clip that"];
            foreach (var callout in commonCallouts)
            {
                if (lower.Contains(callout, StringComparison.Ordinal) &&
                    !keywords.Contains(callout, StringComparer.OrdinalIgnoreCase) &&
                    (lower.Contains("say", StringComparison.Ordinal) ||
                     lower.Contains("keyword", StringComparison.Ordinal) ||
                     lower.Contains("call", StringComparison.Ordinal) ||
                     lower.Contains("mention", StringComparison.Ordinal) ||
                     lower.Contains("moment", StringComparison.Ordinal)))
                {
                    keywords.Add(callout);
                }
            }

            effective.KeywordsRaw = string.Join(", ", keywords);

            // 4. Focus modifiers
            if (ContainsAny(lower, "laugh", "funny", "scream", "yell", "hype", "loud", "reaction", "rage"))
            {
                effective.AudioSpikeWeight = Math.Max(effective.AudioSpikeWeight, 1.35);
                effective.LaughterBurstWeight = Math.Max(effective.LaughterBurstWeight, 1.5);
                notes.Add("Boosted audio/laughter");
            }

            if (ContainsAny(lower, "action", "combat", "fight", "motion", "fast", "flick", "kill", "explosion", "montage"))
            {
                effective.MotionBurstWeight = Math.Max(effective.MotionBurstWeight, 1.4);
                notes.Add("Boosted motion/scene bursts");
            }

            if (ContainsAny(lower, "speech", "say", "said", "speak", "voice", "keyword", "whisper", "transcript", "callout"))
            {
                effective.SpeechKeywordWeight = Math.Max(effective.SpeechKeywordWeight, 1.55);
                effective.EnableWhisperTranscription = true;
                notes.Add("Boosted Whisper keywords");
            }

            if (ContainsAny(lower, "trim silence", "no silence", "skip quiet", "remove dead air", "no dead air", "skip lobby"))
            {
                effective.TrimSilenceBoundaries = true;
                effective.SilencePenaltyWeight = Math.Max(effective.SilencePenaltyWeight, 1.6);
                notes.Add("Strict silence trimming");
            }

            // 5. Duration range e.g. "15-30s", "10 to 25 sec"
            var rangeMatch = DurationRangeRegex().Match(lower);
            if (rangeMatch.Success &&
                double.TryParse(rangeMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var minS) &&
                double.TryParse(rangeMatch.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var maxS) &&
                maxS >= minS)
            {
                effective.MinClipSeconds = Math.Clamp(minS, 2, 180);
                effective.MaxClipSeconds = Math.Clamp(maxS, effective.MinClipSeconds, 300);
                notes.Add($"Length {effective.MinClipSeconds:0}-{effective.MaxClipSeconds:0}s");
            }
            else
            {
                var singleDurMatch = SingleDurationRegex().Match(lower);
                if (singleDurMatch.Success &&
                    double.TryParse(singleDurMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var targetS))
                {
                    if (singleDurMatch.Groups[2].Value.StartsWith("m", StringComparison.Ordinal))
                        targetS *= 60.0;
                    targetS = Math.Clamp(targetS, 4, 240);
                    effective.PreRollSeconds = Math.Round(targetS * 0.55, 1);
                    effective.PostRollSeconds = Math.Round(targetS * 0.45, 1);
                    effective.MaxClipSeconds = Math.Max(effective.MinClipSeconds, Math.Round(targetS * 1.4, 1));
                    notes.Add($"Target ~{targetS:0}s clips");
                }
                else if (ContainsAny(lower, "short", "tiktok", "shorts", "reels"))
                {
                    effective.PreRollSeconds = 4.0;
                    effective.PostRollSeconds = 3.5;
                    effective.MinClipSeconds = 5.0;
                    effective.MaxClipSeconds = 18.0;
                    notes.Add("Short-form pacing");
                }
                else if (ContainsAny(lower, "long", "full round", "extended"))
                {
                    effective.PreRollSeconds = 12.0;
                    effective.PostRollSeconds = 10.0;
                    effective.MaxClipSeconds = 60.0;
                    notes.Add("Extended clip pacing");
                }
            }

            // 6. Max clips count ("top 5", "max 10 clips")
            var countMatch = MaxClipsRegex().Match(lower);
            if (countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out var maxClips) && maxClips > 0)
            {
                effective.MaxClipsPerVideo = Math.Clamp(maxClips, 1, 100);
                notes.Add($"Max {effective.MaxClipsPerVideo} clips/video");
            }
        }

        var manualRanges = effective.IncludeUserManualRanges
            ? ParseManualTimeRanges(effective.ManualRangesRaw)
            : [];

        if (manualRanges.Count > 0)
            notes.Add($"{manualRanges.Count} manual range(s)");

        return new IntentParseResult(effective, manualRanges, notes);
    }

    public static List<ManualTimeRangeSpec> ParseManualTimeRanges(string? raw)
    {
        var list = new List<ManualTimeRangeSpec>();
        if (string.IsNullOrWhiteSpace(raw))
            return list;

        var entries = raw.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var entry in entries)
        {
            var match = ManualRangeRegex().Match(entry);
            if (!match.Success) continue;

            var start = ParseTimeToken(match.Groups[1].Value);
            var end = ParseTimeToken(match.Groups[2].Value);
            var label = match.Groups[3].Value.Trim();
            if (string.IsNullOrWhiteSpace(label))
                label = "User Manual Clip";

            if (end > start)
                list.Add(new ManualTimeRangeSpec(start, end, label));
        }

        return list;
    }

    public static double ParseTimeToken(string token)
    {
        var t = token.Trim().ToLowerInvariant();
        if (t.EndsWith('s'))
            t = t[..^1];

        var parts = t.Split(':');
        if (parts.Length == 1 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec))
            return Math.Max(0, sec);

        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            return Math.Max(0, m * 60 + s);

        if (parts.Length == 3 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m3) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s3))
            return Math.Max(0, h * 3600 + m3 * 60 + s3);

        return 0;
    }

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));

    [GeneratedRegex("[\"\']([^\"\']{2,60})[\"\']")]
    private static partial Regex QuotedPhraseRegex();

    [GeneratedRegex(@"keywords?\s*:\s*([^\r\n.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex KeywordListRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*(?:-|to)\s*(\d+(?:\.\d+)?)\s*(?:s|sec|secs|seconds)\b")]
    private static partial Regex DurationRangeRegex();

    [GeneratedRegex(@"(?:around|about|~)?\s*(\d+(?:\.\d+)?)\s*(s|sec|secs|seconds|m|min|mins|minutes)\s*(?:clips?|each|long)?\b")]
    private static partial Regex SingleDurationRegex();

    [GeneratedRegex(@"(?:top|max|limit|best)\s*(\d+)\s*(?:clips?|highlights?|moments?)?\b")]
    private static partial Regex MaxClipsRegex();

    [GeneratedRegex(@"^\s*([0-9:.]+s?)\s*[-–]\s*([0-9:.]+s?)(?:\s+(.+))?$")]
    private static partial Regex ManualRangeRegex();
}
