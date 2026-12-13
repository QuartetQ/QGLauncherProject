namespace FTBELauncher.Services;

public sealed class LauncherConfig
{
    public string GamePath { get; set; } = "";
    public string GameExe { get; set; } = "";
    public string InstalledGameVersion { get; set; } = "";
    public bool CloseOnLaunch { get; set; } = true;
    public bool CheckUpdatesOnStart { get; set; } = true;
    public string UpdateChannel { get; set; } = "stable";
    public string ManifestUrl { get; set; } = "";
    public string Language { get; set; } = "ru";
    public DateTime? LastUpdateCheck { get; set; }
    public DateTime? LastFileCheck { get; set; }
    public string FilesState { get; set; } = "not_checked";
}
