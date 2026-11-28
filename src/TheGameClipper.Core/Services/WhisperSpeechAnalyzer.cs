using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TheGameClipper.Core.Models;

namespace TheGameClipper.Core.Services;

public sealed partial class WhisperSpeechAnalyzer
{
    public async Task<List<TranscriptSegment>> TranscribeAsync(
        string videoPath,
        string ffmpegPath,
        string whisperExePath,
        string whisperModelPath,
        string language = "en",
        CancellationToken cancellationToken = default)
    {
        var tempId = Guid.NewGuid().ToString("N");
        var tempWav = Path.Combine(Path.GetTempPath(), $"tgc_audio_{tempId}.wav");
        var tempPrefix = Path.Combine(Path.GetTempPath(), $"tgc_whisper_{tempId}");
        var tempJson = $"{tempPrefix}.json";

        try
        {
            // Extract 16 kHz mono 16-bit PCM WAV required by whisper.cpp.
            var extract = await HardwareEncoderProbe.RunProcessCaptureAsync(
                ffmpegPath,
                [
                    "-hide_banner", "-y", "-loglevel", "error",
                    "-vn", "-i", videoPath,
                    "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le",
                    tempWav
                ],
                cancellationToken,
                timeoutMs: 300000).ConfigureAwait(false);

            if (extract.ExitCode != 0 || !File.Exists(tempWav))
                throw new InvalidOperationException($"Failed extracting 16kHz WAV for Whisper: {extract.StdErr}");

            var threads = Math.Clamp(Environment.ProcessorCount - 1, 2, 12);
            var args = new List<string>
            {
                "-m", whisperModelPath,
                "-f", tempWav,
                "-t", threads.ToString(CultureInfo.InvariantCulture),
                "-oj",
                "-of", tempPrefix
            };

            if (!string.IsNullOrWhiteSpace(language))
            {
                args.Add("-l");
                args.Add(language.Trim());
            }

            var run = await HardwareEncoderProbe.RunProcessCaptureAsync(
                whisperExePath,
                args,
                cancellationToken,
                timeoutMs: 1800000).ConfigureAwait(false);

            if (run.ExitCode != 0)
                throw new InvalidOperationException($"Whisper transcription failed: {run.StdErr}");

            if (File.Exists(tempJson))
            {
                var json = await File.ReadAllTextAsync(tempJson, cancellationToken).ConfigureAwait(false);
                return ParseWhisperJson(json);
            }

            if (File.Exists($"{tempPrefix}.srt"))
            {
                var srt = await File.ReadAllTextAsync($"{tempPrefix}.srt", cancellationToken).ConfigureAwait(false);
                return ParseSrt(srt);
            }

            return ParseStdoutTimestamps(run.StdOut);
        }
        finally
        {
            TryDelete(tempWav);
            TryDelete(tempJson);
            TryDelete($"{tempPrefix}.srt");
        }
    }

    public static List<TranscriptSegment> ParseWhisperJson(string json)
    {
        var segments = new List<TranscriptSegment>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("transcription", out var list) || list.ValueKind != JsonValueKind.Array)
            return segments;

        foreach (var item in list.EnumerateArray())
        {
            var text = item.TryGetProperty("text", out var t) ? t.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(text)) continue;

            double startSec = 0;
            double endSec = 0;

            if (item.TryGetProperty("offsets", out var offsets))
            {
                if (offsets.TryGetProperty("from", out var fromMs))
                    startSec = fromMs.GetDouble() / 1000.0;
                if (offsets.TryGetProperty("to", out var toMs))
                    endSec = toMs.GetDouble() / 1000.0;
            }
            else if (item.TryGetProperty("timestamps", out var ts))
            {
                startSec = ParseTimestampString(ts.TryGetProperty("from", out var tf) ? tf.GetString() : null);
                endSec = ParseTimestampString(ts.TryGetProperty("to", out var tt) ? tt.GetString() : null);
            }

            if (endSec > startSec)
                segments.Add(new TranscriptSegment(startSec, endSec, text));
        }

        return segments;
    }

    public static List<TranscriptSegment> ParseSrt(string srt)
    {
        var segments = new List<TranscriptSegment>();
        var blocks = Regex.Split(srt.Trim(), @"\r?\n\r?\n");
        foreach (var block in blocks)
        {
            var lines = block.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 3) continue;
            var tsLine = lines.FirstOrDefault(l => l.Contains("-->", StringComparison.Ordinal));
            if (tsLine is null) continue;

            var parts = tsLine.Split("-->", StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;

            var start = ParseTimestampString(parts[0]);
            var end = ParseTimestampString(parts[1]);
            var text = string.Join(" ", lines.SkipWhile(l => l != tsLine).Skip(1)).Trim();
            if (!string.IsNullOrWhiteSpace(text) && end > start)
                segments.Add(new TranscriptSegment(start, end, text));
        }

        return segments;
    }

    public static List<TranscriptSegment> ParseStdoutTimestamps(string stdout)
    {
        var segments = new List<TranscriptSegment>();
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = WhisperLineRegex().Match(line);
            if (!match.Success) continue;

            var start = ParseTimestampString(match.Groups[1].Value);
            var end = ParseTimestampString(match.Groups[2].Value);
            var text = match.Groups[3].Value.Trim();
            if (!string.IsNullOrWhiteSpace(text) && end > start)
                segments.Add(new TranscriptSegment(start, end, text));
        }

        return segments;
    }

    private static double ParseTimestampString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var norm = raw.Trim().Replace(',', '.');
        return TimeSpan.TryParse(norm, CultureInfo.InvariantCulture, out var ts) ? ts.TotalSeconds : 0;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    [GeneratedRegex(@"^\[(\d{2}:\d{2}:\d{2}[.,]\d{3})\s*-->\s*(\d{2}:\d{2}:\d{2}[.,]\d{3})\]\s*(.+)$")]
    private static partial Regex WhisperLineRegex();
}
