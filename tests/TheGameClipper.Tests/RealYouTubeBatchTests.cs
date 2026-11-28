using System.Diagnostics;
using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.Tests;

internal static class RealYouTubeBatchTests
{
    public static async Task RunAsync(string videoDir, bool downloadWhisperIfMissing = false)
    {
        Console.WriteLine($"Running thorough real-video batch suite on: {videoDir}");
        var sw = Stopwatch.StartNew();

        var probe = await new HardwareEncoderProbe().ProbeAsync();
        Assert.True(probe.FfmpegAvailable && probe.FfprobeAvailable, "FFmpeg & FFprobe available");
        Console.WriteLine($"  GPU(s): {string.Join(", ", probe.Gpus.Select(g => g.Name))}");
        Console.WriteLine($"  Verified encoders: {string.Join(", ", probe.VerifiedEncoders)}");
        Console.WriteLine($"  Recommended active encoder: {probe.RecommendedFfmpegEncoder}");

        if (downloadWhisperIfMissing && !probe.WhisperAvailable)
        {
            Console.WriteLine("  Downloading whisper.cpp + tiny.en model via WhisperDownloader...");
            var dl = new WhisperDownloader();
            var progress = new Progress<(double Pct, string Status)>(p =>
            {
                if (((int)p.Pct) % 25 == 0)
                    Console.WriteLine($"    [{p.Pct:0}%] {p.Status}");
            });
            var (exe, model) = await dl.DownloadWhisperBundleAsync(useBaseModel: false, progress: progress);
            probe.WhisperExePath = exe;
            probe.WhisperModelPath = model;
            Console.WriteLine($"  Whisper ready: {exe} | {Path.GetFileName(model)}");
        }

        var files = BatchPipelineService.EnumerateVideoFiles([videoDir]).ToList();
        Assert.True(files.Count >= 2, $"Expected at least 2 YouTube videos in {videoDir}, found {files.Count}");
        Console.WriteLine($"  Found {files.Count} real video file(s):");
        foreach (var f in files)
            Console.WriteLine($"    - {Path.GetFileName(f)} ({new FileInfo(f).Length / (1024.0 * 1024.0):F2} MB)");

        var pipeline = new BatchPipelineService();
        var sources = new List<VideoSourceItem>();
        foreach (var file in files)
        {
            var probed = await pipeline.ProbeVideoAsync(file, probe);
            Assert.True(probed.DurationSeconds > 5, $"Duration probed for {probed.FileName}");
            Assert.True(probed.Width >= 320 && probed.Height >= 240, $"Resolution probed for {probed.FileName}");
            sources.Add(probed);
            Console.WriteLine($"    Probed {probed.FileName}: {probed.Width}x{probed.Height} @ {probed.Fps:0.#}fps ({probed.VideoCodec}/{probed.AudioCodec}), {probed.DurationSeconds:F1}s");
        }

        // 1. Run full local analysis batch (audio + silence + motion + Whisper if available)
        var prefs = new ClippingPreferences
        {
            Preset = ContentPreset.BalancedHighlights,
            UserPrompt = "clip loud hype moments and high action bursts, 6-18s clips, top 3 clips",
            PreRollSeconds = 3.5,
            PostRollSeconds = 3.5,
            MinClipSeconds = 5.0,
            MaxClipSeconds = 18.0,
            MinScoreThreshold = 25.0,
            MaxClipsPerVideo = 3,
            EnableWhisperTranscription = probe.WhisperAvailable
        };

        await pipeline.AnalyzeBatchAsync(sources, prefs, probe, updated =>
        {
            if (updated.Status is VideoAnalysisStatus.Ready or VideoAnalysisStatus.Error)
                Console.WriteLine($"    [{updated.Status}] {updated.FileName}: {updated.StatusMessage}");
        });

        foreach (var src in sources)
        {
            Assert.Equal(VideoAnalysisStatus.Ready, src.Status, $"Analysis status for {src.FileName}: {src.ErrorMessage}");
            Assert.True(src.Timeline is not null, $"Timeline populated for {src.FileName}");
            Assert.True(src.Timeline!.AudioSamples.Count > 10, $"Audio samples for {src.FileName}");
            Assert.True(src.Timeline.MotionSamples.Count > 10, $"Motion samples for {src.FileName}");
            Assert.True(src.Clips.Count >= 1, $"At least 1 clip detected for {src.FileName}");
            Console.WriteLine($"    Timeline {src.FileName}: {src.Timeline.AudioSamples.Count} audio, {src.Timeline.MotionSamples.Count} motion, {src.Timeline.SilenceIntervals.Count} silences, {src.Timeline.TranscriptSegments.Count} speech segs");
            foreach (var clip in src.Clips)
            {
                Assert.True(clip.DurationSeconds <= prefs.MaxClipSeconds + 0.1, $"Clip respects MaxClipSeconds={prefs.MaxClipSeconds}s (got {clip.DurationSeconds:F2}s)");
                Console.WriteLine($"      * Clip [{clip.StartSeconds:F1}s-{clip.EndSeconds:F1}s] ({clip.DurationSeconds:F1}s) score={clip.Score:F1} tags=[{string.Join(",", clip.SignalTags)}] {clip.ReasonSummary}");
            }
            foreach (var seg in src.Timeline.TranscriptSegments.Take(3))
            {
                Console.WriteLine($"      [Whisper {seg.StartSeconds:F1}s-{seg.EndSeconds:F1}s]: {seg.Text}");
            }
        }

        // 2. Test instant re-scoring under changed user input (no re-scanning!)
        var reScoreSw = Stopwatch.StartNew();
        prefs.UserPrompt = "funny reaction and speech moments, 'bro' or 'what', 5-12s clips, top 2";
        prefs.ManualRangesRaw = "00:02-00:08 Intro Check";
        pipeline.RescoreAll(sources, prefs);
        reScoreSw.Stop();
        Console.WriteLine($"  Instant re-score across {sources.Count} videos took {reScoreSw.ElapsedMilliseconds}ms");
        Assert.True(reScoreSw.ElapsedMilliseconds < 1000, "Instant re-score completes in under 1 second");
        Assert.True(sources.All(s => s.Clips.Any(c => c.IsManual && c.Title == "Intro Check")), "Manual range injected across sources");

        // Keep top non-manual clip + manual clip from first two videos for fast thorough export test
        var exportQueue = new List<ClipCandidate>();
        foreach (var src in sources)
        {
            foreach (var c in src.Clips) c.IsSelected = false;
            var bestAuto = src.Clips.FirstOrDefault(c => !c.IsManual) ?? src.Clips[0];
            bestAuto.IsSelected = true;
            exportQueue.Add(bestAuto);
        }

        var outDir = Path.Combine(Path.GetTempPath(), "tgc_real_exports");
        if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        Directory.CreateDirectory(outDir);

        // 3. Export batch + compiled highlight reel
        var exporter = new VideoClipExporter();
        var batchExport = await exporter.ExportSelectedClipsAsync(
            exportQueue,
            new ExportSettings
            {
                OutputDirectory = outDir,
                EncoderPreference = EncoderPreference.AutoPreferNvenc,
                AutoFallbackOnEncoderFailure = true,
                AspectMode = OutputAspectMode.Original,
                CompileHighlightReel = true
            },
            probe);

        Assert.Equal(exportQueue.Count, batchExport.SucceededCount, $"Batch export succeeded (errors: {string.Join("; ", batchExport.Errors)})");
        Assert.Equal(0, batchExport.FailedCount, "Zero batch export failures");
        Assert.True(batchExport.CompiledReelPath is not null && File.Exists(batchExport.CompiledReelPath), "Compiled highlight reel created");

        foreach (var expFile in batchExport.ExportedFiles)
        {
            var meta = await pipeline.ProbeVideoAsync(expFile, probe);
            Assert.True(meta.DurationSeconds >= 2.0 && meta.Width >= 320, $"Exported clip valid: {Path.GetFileName(expFile)}");
            Console.WriteLine($"    Exported: {Path.GetFileName(expFile)} -> {meta.Width}x{meta.Height} {meta.VideoCodec} ({meta.DurationSeconds:F2}s)");
        }

        var reelMeta = await pipeline.ProbeVideoAsync(batchExport.CompiledReelPath!, probe);
        Assert.True(reelMeta.DurationSeconds >= exportQueue.Sum(c => c.DurationSeconds) * 0.7, "Highlight reel combines exported clip durations");
        Console.WriteLine($"    Compiled Reel: {Path.GetFileName(batchExport.CompiledReelPath)} -> {reelMeta.Width}x{reelMeta.Height} ({reelMeta.DurationSeconds:F2}s)");

        // 4. Test Vertical 9:16 Blur + Stream Copy modes on first clip
        var singleClip = exportQueue[0];
        var vertDir = Path.Combine(outDir, "vertical");
        var vertRes = await exporter.ExportSelectedClipsAsync(
            [singleClip],
            new ExportSettings
            {
                OutputDirectory = vertDir,
                EncoderPreference = EncoderPreference.AutoPreferNvenc,
                AutoFallbackOnEncoderFailure = true,
                AspectMode = OutputAspectMode.Vertical9x16Blur
            },
            probe);
        Assert.Equal(1, vertRes.SucceededCount, "Vertical 9:16 export succeeded");
        var vertMeta = await pipeline.ProbeVideoAsync(vertRes.ExportedFiles[0], probe);
        Assert.Equal(1080, vertMeta.Width, "Vertical export width=1080");
        Assert.Equal(1920, vertMeta.Height, "Vertical export height=1920");

        var copyDir = Path.Combine(outDir, "streamcopy");
        var copyRes = await exporter.ExportSelectedClipsAsync(
            [singleClip],
            new ExportSettings
            {
                OutputDirectory = copyDir,
                EncoderPreference = EncoderPreference.StreamCopy
            },
            probe);
        Assert.Equal(1, copyRes.SucceededCount, "Lossless stream copy export succeeded");

        // 5. Project save/load roundtrip
        var projPath = Path.Combine(outDir, "session.clipproj.json");
        await pipeline.SaveProjectAsync(projPath, new ProjectManifest
        {
            Preferences = prefs,
            Sources = sources
        });
        var reloaded = await pipeline.LoadProjectAsync(projPath);
        Assert.True(reloaded is not null && reloaded.Sources.Count == sources.Count, "Project JSON roundtrip preserved sources");

        // 6. Extract visual thumbnail frames from exported clips for visual verification
        var frameDir = Path.Combine(outDir, "frames");
        Directory.CreateDirectory(frameDir);
        await HardwareEncoderProbe.RunProcessCaptureAsync(
            probe.FfmpegPath,
            ["-hide_banner", "-y", "-loglevel", "error", "-ss", "2.0", "-i", batchExport.ExportedFiles[0], "-frames:v", "1", Path.Combine(frameDir, "clip1_frame.jpg")],
            CancellationToken.None);
        await HardwareEncoderProbe.RunProcessCaptureAsync(
            probe.FfmpegPath,
            ["-hide_banner", "-y", "-loglevel", "error", "-ss", "2.0", "-i", vertRes.ExportedFiles[0], "-frames:v", "1", Path.Combine(frameDir, "clip1_vertical.jpg")],
            CancellationToken.None);

        sw.Stop();
        Console.WriteLine($"Real-video suite completed in {sw.Elapsed.TotalSeconds:F1}s!");
    }
}
