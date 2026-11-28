using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace TheGameClipper.Core.Services;

public sealed class WhisperDownloader
{
    public const string FallbackWhisperZipUrl =
        "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip";

    public const string DefaultTinyEnModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.en.bin";

    public const string DefaultBaseEnModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin";

    public async Task<(string ExePath, string ModelPath)> DownloadWhisperBundleAsync(
        bool useBaseModel = false,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var dir = ToolLocator.WhisperDirectory;
        Directory.CreateDirectory(dir);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TheGameClipper/1.0");

        var existingExe = ToolLocator.FindWhisperExecutable();
        if (existingExe is null)
        {
            var zipUrl = await ResolveLatestWhisperZipUrlAsync(http, cancellationToken).ConfigureAwait(false);
            var zipPath = Path.Combine(dir, "whisper-bin-x64.zip");
            progress?.Report((5, "Downloading whisper.cpp Windows binary..."));
            await DownloadFileAsync(http, zipUrl, zipPath, p =>
                progress?.Report((5 + p * 0.35, $"Downloading whisper.cpp ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

            progress?.Report((42, "Extracting whisper.cpp..."));
            ZipFile.ExtractToDirectory(zipPath, dir, overwriteFiles: true);
            try { File.Delete(zipPath); } catch { }

            existingExe = ToolLocator.FindWhisperExecutable();
            if (existingExe is null)
                throw new InvalidOperationException("Downloaded archive did not contain whisper-cli.exe or main.exe.");
        }

        var modelName = useBaseModel ? "ggml-base.en.bin" : "ggml-tiny.en.bin";
        var modelUrl = useBaseModel ? DefaultBaseEnModelUrl : DefaultTinyEnModelUrl;
        var modelPath = Path.Combine(dir, modelName);

        if (!File.Exists(modelPath))
        {
            var tempModel = modelPath + ".part";
            progress?.Report((45, $"Downloading {modelName}..."));
            await DownloadFileAsync(http, modelUrl, tempModel, p =>
                progress?.Report((45 + p * 0.53, $"Downloading {modelName} ({p:F0}%)...")), cancellationToken).ConfigureAwait(false);

            File.Move(tempModel, modelPath, overwrite: true);
        }

        progress?.Report((100, "Whisper ready"));
        return (existingExe, modelPath);
    }

    private static async Task<string> ResolveLatestWhisperZipUrlAsync(HttpClient http, CancellationToken cancellationToken)
    {
        try
        {
            var json = await http.GetStringAsync("https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=5", cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var rel in doc.RootElement.EnumerateArray())
                {
                    if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var asset in assets.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                        var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (string.Equals(name, "whisper-bin-x64.zip", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(url))
                        {
                            return url;
                        }
                    }
                }
            }
        }
        catch
        {
            // Fall back to verified release asset URL.
        }

        return FallbackWhisperZipUrl;
    }

    private static async Task DownloadFileAsync(
        HttpClient http,
        string url,
        string destination,
        Action<double> onPercent,
        CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? -1L;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            readTotal += read;
            if (totalBytes > 0)
                onPercent(Math.Clamp(readTotal * 100.0 / totalBytes, 0, 100));
        }
    }
}
