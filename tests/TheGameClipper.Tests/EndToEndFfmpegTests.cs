using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.Tests;

internal static class EndToEndFfmpegTests
{
    public static async Task TestRealVideoPipelineAsync()
    {
        var probe = await new HardwareEncoderProbe().ProbeAsync();
        Assert.True(probe.FfmpegAvailable && probe.FfprobeAvailable, "FFmpeg & FFprobe required for E2E test");

        var tempDir = Path.Combine(Path.GetTempPath(), $"tgc_e2e_{Guid.NewGuid():N}");
        var outDir = Path.Combine(tempDir, "exports");
        Directory.CreateDirectory(tempDir);

        try
        {
            var sampleVideo = Path.Combine(tempDir, "synthetic_game_session.mp4");

            // Generate a real 12s MP4 with:
            // - Quiet baseline + black frames for 0-4s and 8-12s
            // - High-motion color bars + loud 880Hz audio burst from 4-8s
            var genArgs = new[]
            {
                "-hide_banner", "-y", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=4",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=4",
                "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=4",
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=4",
                "-f", "lavfi", "-i", "sine=f=880:r=48000:d=4",
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=4",
                "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[vout];[4:a]volume=0.8[a1];[3:a][a1][5:a]concat=n=3:v=0:a=1[aout]",
                "-map", "[vout]", "-map", "[aout]",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k",
                sampleVideo
            };

            var genRun = await HardwareEncoderProbe.RunProcessCaptureAsync(probe.FfmpegPath, genArgs, CancellationToken.None, timeoutMs: 30000);
            Assert.Equal(0, genRun.ExitCode, $"Synthetic video creation failed: {genRun.StdErr}");
            Assert.True(File.Exists(sampleVideo), "Synthetic MP4 exists");

            var pipeline = new BatchPipelineService();
            var probed = await pipeline.ProbeVideoAsync(sampleVideo, probe);
            Assert.Equal(640, probed.Width, "Probed synthetic video width");
            Assert.True(probed.DurationSeconds >= 11.5, "Probed duration ~12s");

            var prefs = new ClippingPreferences
            {
                PreRollSeconds = 2.0,
                PostRollSeconds = 2.0,
                MinClipSeconds = 3.0,
                MaxClipSeconds = 10.0,
                MinScoreThreshold = 35.0,
                TrimSilenceBoundaries = true,
                EnableWhisperTranscription = false
            };

            await pipeline.AnalyzeBatchAsync([probed], prefs, probe);
            Assert.Equal(VideoAnalysisStatus.Ready, probed.Status, $"Analysis finished cleanly (err={probed.ErrorMessage})");
            Assert.True(probed.Timeline is not null && probed.Timeline.AudioSamples.Count > 10, "Extracted real audio samples");
            Assert.True(probed.Timeline!.MotionSamples.Count > 10, "Extracted real motion samples");
            Assert.True(probed.Timeline.SilenceIntervals.Count >= 1, "Detected real silence intervals");
            Assert.True(probed.Clips.Count >= 1, "Detected highlight clip around 4-8s action burst");

            var mainClip = probed.Clips[0];
            Assert.True(mainClip.StartSeconds <= 6.5 && mainClip.EndSeconds >= 4.5, $"Clip targets 4-8s burst (got {mainClip.StartSeconds:F1}-{mainClip.EndSeconds:F1}s)");

            var exporter = new VideoClipExporter();
            var exportSettings = new ExportSettings
            {
                OutputDirectory = outDir,
                EncoderPreference = EncoderPreference.AutoPreferNvenc,
                AutoFallbackOnEncoderFailure = true,
                AspectMode = OutputAspectMode.Vertical9x16Blur
            };

            var exportResult = await exporter.ExportSelectedClipsAsync([mainClip], exportSettings, probe);
            Assert.Equal(1, exportResult.SucceededCount, $"Exported clip count (errors: {string.Join("; ", exportResult.Errors)})");
            Assert.Equal(0, exportResult.FailedCount, "Zero export failures");

            var exportedPath = exportResult.ExportedFiles[0];
            Assert.True(File.Exists(exportedPath) && new FileInfo(exportedPath).Length > 5000, "Exported clip MP4 is non-empty");

            var exportedMeta = await pipeline.ProbeVideoAsync(exportedPath, probe);
            Assert.Equal(1080, exportedMeta.Width, "Vertical 9:16 blur export width");
            Assert.Equal(1920, exportedMeta.Height, "Vertical 9:16 blur export height");
            Assert.True(exportedMeta.DurationSeconds >= 2.5, "Exported clip duration matches");

            // Also test silent/video-only MKV recording (common OBS screen-capture edge case)
            var silentMkv = Path.Combine(tempDir, "obs_video_only.mkv");
            var mkvArgs = new[]
            {
                "-hide_banner", "-y", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=3",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=4",
                "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=3",
                "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[vout]",
                "-map", "[vout]",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                silentMkv
            };
            var mkvGen = await HardwareEncoderProbe.RunProcessCaptureAsync(probe.FfmpegPath, mkvArgs, CancellationToken.None, timeoutMs: 20000);
            Assert.Equal(0, mkvGen.ExitCode, "Video-only MKV generated");

            var mkvProbed = await pipeline.ProbeVideoAsync(silentMkv, probe);
            Assert.False(mkvProbed.HasAudio, "Video-only MKV correctly detected with HasAudio=false");
            await pipeline.AnalyzeBatchAsync([mkvProbed], prefs, probe);
            Assert.Equal(VideoAnalysisStatus.Ready, mkvProbed.Status, "Video-only MKV analyzes cleanly");
            Assert.True(mkvProbed.Clips.Count >= 1, "Motion-only highlight detected without audio stream");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
