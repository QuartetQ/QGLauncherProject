using System.Reflection;

namespace FTBELauncher.Services;

/// <summary>
/// Release secrets are injected at build time (GitHub Actions secrets) and
/// embedded as assembly metadata. For local builds the same values can be
/// supplied through environment variables or launcher.secrets.json.
/// Nothing secret is stored in the public source tree.
/// </summary>
internal static class BuildSecrets
{
    public static string CommunityToken => ReadMetadata("FTBCommunityToken")
        ?? ReadEnvironment("FTB_COMMUNITY_TOKEN");

    public static string DevTokenSecret => ReadMetadata("FTBDevTokenSecret")
        ?? ReadEnvironment("FTB_DEV_TOKEN_SECRET");

    private static string? ReadMetadata(string key)
    {
        try
        {
            var value = typeof(BuildSecrets).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(attribute => attribute.Key == key)
                ?.Value;

            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string ReadEnvironment(string name)
        => (Environment.GetEnvironmentVariable(name) ?? "").Trim();
}
