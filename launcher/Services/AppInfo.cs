using System.Reflection;

namespace FTBELauncher.Services;

public static class AppInfo
{
    public const string RepositoryOwner = "QuartetQ";
    public const string RepositoryName = "QGLauncherProject";
    public const string Branch = "main";

    public const string LauncherManifestUrl =
        "https://raw.githubusercontent.com/QuartetQ/QGLauncherProject/main/channel/launcher.json";

    public const string GameManifestUrl =
        "https://raw.githubusercontent.com/QuartetQ/QGLauncherProject/main/channel/game.json";

    public const string NewsFeedUrl =
        "https://raw.githubusercontent.com/QuartetQ/QGLauncherProject/main/news/news.json";

    public const string NewsMediaBaseUrl =
        "https://raw.githubusercontent.com/QuartetQ/QGLauncherProject/main/news/";

    public static string VersionText { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var assembly = typeof(AppInfo).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational.Split('+')[0].Trim();
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.2.0";
    }
}
