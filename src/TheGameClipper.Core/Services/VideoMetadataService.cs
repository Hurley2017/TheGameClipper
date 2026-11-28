using System.Globalization;
using System.Text.Json;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed class VideoMetadataService
{
    public async Task<VideoSourceItem> ProbeVideoAsync(
        string filePath,
        string ffprobePath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Video file not found.", filePath);

        var fileInfo = new FileInfo(filePath);
        var item = new VideoSourceItem
        {
            FilePath = Path.GetFullPath(filePath),
            FileSizeBytes = fileInfo.Length,
            Status = VideoAnalysisStatus.Probing,
            StatusMessage = "Probing streams..."
        };

        var run = await HardwareEncoderProbe.RunProcessCaptureAsync(
            ffprobePath,
            [
                "-v", "quiet",
                "-print_format", "json",
                "-show_format",
                "-show_streams",
                item.FilePath
            ],
            cancellationToken,
            timeoutMs: 30000).ConfigureAwait(false);

        if (run.ExitCode != 0 || string.IsNullOrWhiteSpace(run.StdOut))
            throw new InvalidOperationException($"ffprobe failed for '{item.FileName}': {run.StdErr}");

        ParseFfprobeJson(run.StdOut, item);
        item.Status = VideoAnalysisStatus.Pending;
        item.StatusMessage = "Ready to analyze";
        return item;
    }

    public static void ParseFfprobeJson(string json, VideoSourceItem target)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("format", out var format) &&
            format.TryGetProperty("duration", out var durProp) &&
            double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var formatDur))
        {
            target.DurationSeconds = Math.Max(0, formatDur);
        }

        if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
            return;

        foreach (var stream in streams.EnumerateArray())
        {
            var codecType = stream.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
            if (codecType == "video" && target.Width == 0)
            {
                target.VideoCodec = stream.TryGetProperty("codec_name", out var vc) ? vc.GetString() ?? string.Empty : string.Empty;
                target.PixelFormat = stream.TryGetProperty("pix_fmt", out var pf) ? pf.GetString() ?? string.Empty : string.Empty;
                target.Width = stream.TryGetProperty("width", out var w) && w.TryGetInt32(out var wi) ? wi : 0;
                target.Height = stream.TryGetProperty("height", out var h) && h.TryGetInt32(out var hi) ? hi : 0;

                var fpsStr = stream.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null;
                if (string.IsNullOrWhiteSpace(fpsStr) || fpsStr == "0/0")
                    fpsStr = stream.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null;
                target.Fps = ParseFraction(fpsStr);

                if (target.DurationSeconds <= 0 &&
                    stream.TryGetProperty("duration", out var sd) &&
                    double.TryParse(sd.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var streamDur))
                {
                    target.DurationSeconds = Math.Max(0, streamDur);
                }
            }
            else if (codecType == "audio" && target.AudioChannels == 0)
            {
                target.AudioCodec = stream.TryGetProperty("codec_name", out var ac) ? ac.GetString() ?? string.Empty : string.Empty;
                target.AudioChannels = stream.TryGetProperty("channels", out var ch) && ch.TryGetInt32(out var chi) ? chi : 2;
                if (stream.TryGetProperty("sample_rate", out var sr) &&
                    int.TryParse(sr.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sri))
                {
                    target.AudioSampleRate = sri;
                }
            }
        }
    }

    public static double ParseFraction(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return num / den;
        }

        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) ? single : 0;
    }
}
