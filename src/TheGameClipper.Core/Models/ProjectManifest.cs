namespace TheGameClipper.Core.Models;

public sealed class ProjectManifest
{
    public int FormatVersion { get; set; } = 1;
    public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public ClippingPreferences Preferences { get; set; } = new();
    public ExportSettings ExportSettings { get; set; } = new();
    public List<VideoSourceItem> Sources { get; set; } = [];
}
