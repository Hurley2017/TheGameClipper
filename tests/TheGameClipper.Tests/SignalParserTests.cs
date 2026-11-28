using TheGameClipper.Core.Models;
using TheGameClipper.Core.Services;

namespace TheGameClipper.Tests;

internal static class SignalParserTests
{
    public static Task TestAllParsersAsync()
    {
        const string astatsOut = """
            frame:0    pts:0       pts_time:0
            lavfi.astats.1.Peak_level=-18.0
            lavfi.astats.1.RMS_level=-21.0
            frame:1    pts:24000   pts_time:0.5
            lavfi.astats.1.Peak_level=-inf
            lavfi.astats.1.RMS_level=-inf
            frame:2    pts:48000   pts_time:1.0
            lavfi.astats.1.Peak_level=-2.5
            lavfi.astats.1.RMS_level=-14.0
            """;

        var audio = AudioSignalAnalyzer.ParseAudioMetadataOutput(astatsOut);
        Assert.Equal(3, audio.Count, "Parses 3 audio windows");
        Assert.Equal(-21.0, audio[0].RmsDb, "First RMS level");
        Assert.Equal(3.0, audio[0].CrestFactorDb, "Crest dB = Peak - RMS");
        Assert.Equal(-90.0, audio[1].RmsDb, "-inf clamps to -90 dB");
        Assert.Equal(11.5, audio[2].CrestFactorDb, "Peak transient crest");

        const string silenceErr = """
            [silencedetect @ 00001] silence_start: 1.25
            [silencedetect @ 00001] silence_end: 4.50 | silence_duration: 3.25
            [silencedetect @ 00001] silence_start: 9.0
            """;
        var silences = AudioSignalAnalyzer.ParseSilenceDetectOutput(silenceErr, totalDurationSeconds: 12.0);
        Assert.Equal(2, silences.Count, "Parses closed + trailing open silence interval");
        Assert.Equal(3.25, silences[0].DurationSeconds, "Silence duration");
        Assert.Equal(12.0, silences[1].EndSeconds, "Trailing silence closes at video end");

        const string motionOut = """
            frame:0 pts:1 pts_time:0.25
            lavfi.signalstats.YAVG=1.8
            lavfi.signalstats.YHIGH=8.0
            frame:1 pts:2 pts_time:0.50
            lavfi.signalstats.YAVG=14.2
            lavfi.signalstats.YHIGH=58.0
            """;
        var motion = VideoMotionAnalyzer.ParseMotionMetadataOutput(motionOut);
        Assert.Equal(2, motion.Count, "Parses motion frames");
        Assert.Equal(14.2, motion[1].FrameDiffMean, "Motion mean diff");
        Assert.Equal(58.0, motion[1].SceneChangeScore, "Motion high diff");

        const string whisperJson = """
            {
              "transcription": [
                {
                  "offsets": { "from": 12400, "to": 15200 },
                  "text": " Oh no way, clip that!"
                }
              ]
            }
            """;
        var segs = WhisperSpeechAnalyzer.ParseWhisperJson(whisperJson);
        Assert.Equal(1, segs.Count, "Parses Whisper JSON segment");
        Assert.Equal(12.4, segs[0].StartSeconds, "Whisper start sec");
        Assert.Contains("clip that", segs[0].Text, "Whisper text");

        const string ffprobeJson = """
            {
              "format": { "duration": "120.5" },
              "streams": [
                { "codec_type": "video", "codec_name": "h264", "pix_fmt": "yuv420p", "width": 1920, "height": 1080, "avg_frame_rate": "60000/1001" },
                { "codec_type": "audio", "codec_name": "aac", "channels": 2, "sample_rate": "48000" }
              ]
            }
            """;
        var item = new VideoSourceItem { FilePath = "test.mp4" };
        VideoMetadataService.ParseFfprobeJson(ffprobeJson, item);
        Assert.Equal(1920, item.Width, "Width parsed");
        Assert.Equal(1080, item.Height, "Height parsed");
        Assert.True(Math.Abs(item.Fps - 59.94) < 0.05, "Fractional FPS parsed");
        Assert.Equal(48000, item.AudioSampleRate, "Audio sample rate parsed");

        return Task.CompletedTask;
    }
}
