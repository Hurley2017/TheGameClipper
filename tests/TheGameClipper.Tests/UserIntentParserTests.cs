using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.Tests;

internal static class UserIntentParserTests
{
    public static Task TestIntentParsingAsync()
    {
        var prefs = new ClippingPreferences
        {
            UserPrompt = "clip loud laughter, clutch moments, and whenever someone says 'clip that' or \"nice shot\", 12-24s clips, top 6 clips, trim silence",
            ManualRangesRaw = "01:15-01:35 Boss Fight; 125-140"
        };

        var result = UserIntentParser.Parse(prefs);
        var eff = result.EffectivePreferences;
        var kws = eff.ParseKeywords();

        Assert.True(kws.Contains("clip that", StringComparer.OrdinalIgnoreCase), "Extracts single-quoted phrase");
        Assert.True(kws.Contains("nice shot", StringComparer.OrdinalIgnoreCase), "Extracts double-quoted phrase");
        Assert.True(eff.LaughterBurstWeight >= 1.4, "Boosts laughter weight");
        Assert.True(eff.SpeechKeywordWeight >= 1.5, "Boosts speech keyword weight");
        Assert.True(eff.SilencePenaltyWeight >= 1.5, "Boosts silence trimming");
        Assert.Equal(12.0, eff.MinClipSeconds, "Parses min clip length");
        Assert.Equal(24.0, eff.MaxClipSeconds, "Parses max clip length");
        Assert.Equal(6, eff.MaxClipsPerVideo, "Parses max clips count");

        Assert.Equal(2, result.ManualRanges.Count, "Parses 2 manual ranges");
        Assert.Equal(75.0, result.ManualRanges[0].StartSeconds, "01:15 -> 75s");
        Assert.Equal(95.0, result.ManualRanges[0].EndSeconds, "01:35 -> 95s");
        Assert.Equal("Boss Fight", result.ManualRanges[0].Label, "Preserves manual clip label");
        Assert.Equal(125.0, result.ManualRanges[1].StartSeconds, "Raw seconds start");
        Assert.Equal(140.0, result.ManualRanges[1].EndSeconds, "Raw seconds end");

        return Task.CompletedTask;
    }

    public static Task TestPresetsAsync()
    {
        var fps = UserIntentParser.CreatePresetDefaults(ContentPreset.FpsCombatAndClutches);
        Assert.True(fps.MotionBurstWeight > 1.2, "FPS boosts motion bursts");
        Assert.Contains("headshot", fps.KeywordsRaw, "FPS includes tactical keywords");

        var funny = UserIntentParser.CreatePresetDefaults(ContentPreset.FunnyReactionsAndVoice);
        Assert.True(funny.LaughterBurstWeight >= 1.4, "Funny preset boosts laughter");
        return Task.CompletedTask;
    }
}
