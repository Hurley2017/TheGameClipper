using System.Text.Json;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed class BatchPipelineService
{
    public static readonly string[] SupportedVideoExtensions =
    [
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".ts", ".m4v", ".flv", ".wmv"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly VideoMetadataService _metadataService = new();
    private readonly AudioSignalAnalyzer _audioAnalyzer = new();
    private readonly VideoMotionAnalyzer _motionAnalyzer = new();
    private readonly WhisperSpeechAnalyzer _whisperAnalyzer = new();
    private readonly ClipScoringEngine _scoringEngine = new();

    public static bool IsSupportedVideoFile(string path) =>
        SupportedVideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static IEnumerable<string> EnumerateVideoFiles(IEnumerable<string> paths)
    {
        foreach (var rawPath in paths)
        {
            if (File.Exists(rawPath) && IsSupportedVideoFile(rawPath))
            {
                yield return Path.GetFullPath(rawPath);
            }
            else if (Directory.Exists(rawPath))
            {
                foreach (var file in Directory.EnumerateFiles(rawPath, "*.*", SearchOption.AllDirectories)
                             .Where(IsSupportedVideoFile)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    yield return Path.GetFullPath(file);
                }
            }
        }
    }

    public async Task<VideoSourceItem> ProbeVideoAsync(
        string filePath,
        HardwareProbeResult probe,
        CancellationToken cancellationToken = default)
    {
        if (!probe.FfprobeAvailable)
            throw new InvalidOperationException("ffprobe.exe is required to inspect video files.");

        return await _metadataService.ProbeVideoAsync(filePath, probe.FfprobePath, cancellationToken).ConfigureAwait(false);
    }

    public async Task AnalyzeBatchAsync(
        IReadOnlyList<VideoSourceItem> sources,
        ClippingPreferences preferences,
        HardwareProbeResult probe,
        Action<VideoSourceItem>? onItemUpdated = null,
        CancellationToken cancellationToken = default)
    {
        if (!probe.FfmpegAvailable)
            throw new InvalidOperationException("ffmpeg.exe was not found. Please install FFmpeg or configure its path.");

        var intent = UserIntentParser.Parse(preferences);
        var effectivePrefs = intent.EffectivePreferences;

        // Analyze videos sequentially or with bounded concurrency (2 files max) to keep disk read efficient on large recordings.
        var semaphore = new SemaphoreSlim(Math.Min(2, Math.Max(1, Environment.ProcessorCount / 4)));
        var tasks = sources.Select(async source =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await AnalyzeSingleVideoAsync(source, effectivePrefs, probe, onItemUpdated, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public async Task AnalyzeSingleVideoAsync(
        VideoSourceItem source,
        ClippingPreferences preferences,
        HardwareProbeResult probe,
        Action<VideoSourceItem>? onItemUpdated = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (source.DurationSeconds <= 0 && probe.FfprobeAvailable)
            {
                source.Status = VideoAnalysisStatus.Probing;
                source.StatusMessage = "Probing video metadata...";
                onItemUpdated?.Invoke(source);

                var probed = await _metadataService.ProbeVideoAsync(source.FilePath, probe.FfprobePath, cancellationToken).ConfigureAwait(false);
                source.DurationSeconds = probed.DurationSeconds;
                source.Width = probed.Width;
                source.Height = probed.Height;
                source.Fps = probed.Fps;
                source.VideoCodec = probed.VideoCodec;
                source.PixelFormat = probed.PixelFormat;
                source.AudioCodec = probed.AudioCodec;
                source.AudioChannels = probed.AudioChannels;
                source.AudioSampleRate = probed.AudioSampleRate;
                source.FileSizeBytes = probed.FileSizeBytes;
            }

            source.Status = VideoAnalysisStatus.AnalyzingSignals;
            source.ProgressPercent = 5;
            source.StatusMessage = "Analyzing audio & motion signals...";
            source.ErrorMessage = null;
            onItemUpdated?.Invoke(source);

            double audioPct = source.HasAudio ? 0 : 100;
            double motionPct = 0;

            void UpdateCombinedProgress()
            {
                var combined = source.HasAudio
                    ? (audioPct * 0.45 + motionPct * 0.45)
                    : (motionPct * 0.90);
                source.ProgressPercent = Math.Clamp(5 + combined, 5, 88);
                onItemUpdated?.Invoke(source);
            }

            Task<(List<AudioWindowSample> Samples, List<SilenceInterval> Silences)> audioTask = source.HasAudio
                ? _audioAnalyzer.AnalyzeAsync(
                    source.FilePath,
                    probe.FfmpegPath,
                    source.DurationSeconds,
                    preferences.SilenceThresholdDb,
                    preferences.MinSilenceSeconds,
                    new Progress<double>(p => { audioPct = p; UpdateCombinedProgress(); }),
                    cancellationToken)
                : Task.FromResult((new List<AudioWindowSample>(), new List<SilenceInterval>()));

            var motionTask = _motionAnalyzer.AnalyzeAsync(
                source.FilePath,
                probe.FfmpegPath,
                source.DurationSeconds,
                new Progress<double>(p => { motionPct = p; UpdateCombinedProgress(); }),
                cancellationToken);

            await Task.WhenAll(audioTask, motionTask).ConfigureAwait(false);

            var (audioSamples, silenceIntervals) = await audioTask.ConfigureAwait(false);
            var motionSamples = await motionTask.ConfigureAwait(false);

            var timeline = new AnalysisTimeline
            {
                DurationSeconds = source.DurationSeconds,
                AudioSamples = audioSamples,
                SilenceIntervals = silenceIntervals,
                MotionSamples = motionSamples
            };

            if (preferences.EnableWhisperTranscription && source.HasAudio && probe.WhisperAvailable)
            {
                source.Status = VideoAnalysisStatus.TranscribingSpeech;
                source.ProgressPercent = 88;
                source.StatusMessage = "Running local Whisper speech scan...";
                onItemUpdated?.Invoke(source);

                timeline.TranscriptSegments = await _whisperAnalyzer.TranscribeAsync(
                    source.FilePath,
                    probe.FfmpegPath,
                    probe.WhisperExePath!,
                    probe.WhisperModelPath!,
                    preferences.WhisperLanguage,
                    cancellationToken).ConfigureAwait(false);
            }

            source.Status = VideoAnalysisStatus.Scoring;
            source.ProgressPercent = 96;
            source.StatusMessage = "Scoring and merging highlights...";
            onItemUpdated?.Invoke(source);

            source.Timeline = timeline;
            source.Clips = _scoringEngine.GenerateClips(source, preferences);

            source.Status = VideoAnalysisStatus.Ready;
            source.ProgressPercent = 100;
            source.StatusMessage = $"{source.Clips.Count} clip(s) found";
            onItemUpdated?.Invoke(source);
        }
        catch (OperationCanceledException)
        {
            source.Status = VideoAnalysisStatus.Pending;
            source.StatusMessage = "Analysis cancelled";
            onItemUpdated?.Invoke(source);
            throw;
        }
        catch (Exception ex)
        {
            source.Status = VideoAnalysisStatus.Error;
            source.ErrorMessage = ex.Message;
            source.StatusMessage = $"Error: {ex.Message}";
            onItemUpdated?.Invoke(source);
        }
    }

    public void RescoreAll(IEnumerable<VideoSourceItem> sources, ClippingPreferences preferences)
    {
        foreach (var source in sources)
        {
            if (source.Timeline is not null || !string.IsNullOrWhiteSpace(preferences.ManualRangesRaw))
            {
                source.Clips = _scoringEngine.GenerateClips(source, preferences);
                if (source.Status == VideoAnalysisStatus.Ready)
                    source.StatusMessage = $"{source.Clips.Count} clip(s) found";
            }
        }
    }

    public async Task SaveProjectAsync(string path, ProjectManifest manifest, CancellationToken cancellationToken = default)
    {
        manifest.SavedAtUtc = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(manifest, JsonOptions);
        await File.WriteAllTextAsync(path, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProjectManifest?> LoadProjectAsync(string path, CancellationToken cancellationToken = default)
    {
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ProjectManifest>(json, JsonOptions);
    }
}
