using System.Text;

namespace FTBELauncher.Services;

/// <summary>
/// Hard-coded community repository settings.
///
/// The strings are lightly obfuscated so the private repository name and the
/// access token do not show up in plain text in the launcher settings or in
/// simple string dumps. This is intentional: the repository is private and
/// should not be advertised in the UI.
/// </summary>
internal static class CommunityRemoteDefaults
{
    private const string Key = "FTB-QG-2026";

    // "QuartetQ", "QGCommunity", "main", "community/registry.json"
    private const string OwnerEncoded = "FyEjXyUiWWM=";
    private const string RepoEncoded = "FxMBQjwqWFxZRk8=";
    private const string BranchEncoded = "KzUrQw==";
    private const string PathEncoded = "JTsvQCQpREZJHUQjMyteJTVUHFpBWSg=";

    public static RemoteCommunityConfig CreateConfig()
    {
        var token = BuildSecrets.CommunityToken;

        return new RemoteCommunityConfig
        {
            Enabled = !string.IsNullOrWhiteSpace(token),
            Owner = Decode(OwnerEncoded),
            Repo = Decode(RepoEncoded),
            Branch = Decode(BranchEncoded),
            Path = Decode(PathEncoded),
            Token = token
        };
    }

    private static string Decode(string encoded)
    {
        if (string.IsNullOrEmpty(encoded))
        {
            return "";
        }

        var bytes = Convert.FromBase64String(encoded);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] ^= (byte)Key[i % Key.Length];
        }
        return Encoding.UTF8.GetString(bytes);
    }
}
