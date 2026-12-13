namespace FTBELauncher.Models;

public sealed class LauncherUpdateManifest
{
    public string Version { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Notes { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
}

public sealed class GameUpdateManifest
{
    public string Version { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string Notes { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
}
