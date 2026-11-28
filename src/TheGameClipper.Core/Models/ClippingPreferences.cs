namespace TheGameClipper.Core.Models;

public enum ContentPreset
{
    BalancedHighlights,
    FpsCombatAndClutches,
    FunnyReactionsAndVoice,
    HighActionMontage,
    SilenceTrimmedHighlights,
    Custom
}

public sealed class ClippingPreferences
{
    public ContentPreset Preset { get; set; } = ContentPreset.BalancedHighlights;
    public string UserPrompt { get; set; } = string.Empty;
    public string KeywordsRaw { get; set; } = "clip that, clutch, headshot, ace, let's go, no way, insane, squad wipe";
    public string ManualRangesRaw { get; set; } = string.Empty;

    public double AudioSpikeWeight { get; set; } = 1.0;
    public double LaughterBurstWeight { get; set; } = 0.85;
    public double MotionBurstWeight { get; set; } = 0.9;
    public double SpeechKeywordWeight { get; set; } = 1.25;
    public double SilencePenaltyWeight { get; set; } = 1.0;

    public bool TrimSilenceBoundaries { get; set; } = true;
    public double SilenceThresholdDb { get; set; } = -38.0;
    public double MinSilenceSeconds { get; set; } = 2.0;

    public double PreRollSeconds { get; set; } = 6.0;
    public double PostRollSeconds { get; set; } = 5.0;
    public double MinClipSeconds { get; set; } = 6.0;
    public double MaxClipSeconds { get; set; } = 38.0;
    public double MergeGapSeconds { get; set; } = 4.0;

    public double MinScoreThreshold { get; set; } = 42.0;
    public int MaxClipsPerVideo { get; set; } = 15;

    public bool EnableWhisperTranscription { get; set; } = true;
    public string WhisperLanguage { get; set; } = "en";
    public bool IncludeUserManualRanges { get; set; } = true;

    public List<string> ParseKeywords() =>
        KeywordsRaw
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.Trim().Trim('"', '\''))
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public ClippingPreferences Clone() => (ClippingPreferences)MemberwiseClone();
}
