using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FTBELauncher.Services;

/// <summary>
/// Signed role assignments bound to account identities.
///
/// The owner's launcher signs a small JSON file with the owner's account key.
/// Every launcher verifies the signature with the embedded owner public key
/// and applies only the roles whose AccountId matches a local account.
/// A nickname alone no longer grants a role.
/// </summary>
public sealed class SignedRolesFile
{
    public int Version { get; set; }
    public string UpdatedAt { get; set; } = "";
    public Dictionary<string, string> Roles { get; set; } = new();
    public string Signature { get; set; } = "";
}

public static class RoleSigningService
{
    public const string RepoPath = "community/roles.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTBLauncher", "roles-cache.json");

    public static bool IsOwner(DevSession? session)
    {
        return session is not null &&
               !string.IsNullOrWhiteSpace(session.AccountId) &&
               session.AccountId.Equals(
                   OwnerIdentityDefaults.AccountId,
                   StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsOwnerAccount(DevAccount? account)
    {
        return account is not null &&
               !string.IsNullOrWhiteSpace(account.AccountId) &&
               account.AccountId.Equals(
                   OwnerIdentityDefaults.AccountId,
                   StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildPayload(SignedRolesFile file)
    {
        var entries = (file.Roles ?? new Dictionary<string, string>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key))
            .Select(pair => new
            {
                Key = pair.Key.Trim().ToLowerInvariant(),
                Value = DevAuthService.NormalizeRole(pair.Value)
            })
            .Where(pair => pair.Value.Length > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}:{pair.Value}");

        return $"{file.Version}|{file.UpdatedAt}|{string.Join(";", entries)}";
    }

    public static bool Verify(SignedRolesFile? file)
    {
        if (file is null ||
            string.IsNullOrWhiteSpace(file.Signature) ||
            string.IsNullOrWhiteSpace(OwnerIdentityDefaults.PublicKeyBase64))
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(
                Convert.FromBase64String(OwnerIdentityDefaults.PublicKeyBase64),
                out _);

            var payload = Encoding.UTF8.GetBytes(BuildPayload(file));
            var signature = Convert.FromBase64String(file.Signature);
            return ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256);
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySign(SignedRolesFile file, string ownerLogin, out string error)
    {
        error = "";

        var account = DevAuthService.FindAccount(ownerLogin);
        if (!IsOwnerAccount(account))
        {
            error = "Подписывать роли может только владелец.";
            return false;
        }

        var payload = Encoding.UTF8.GetBytes(BuildPayload(file));
        if (!DevAuthService.TrySignWithAccountKey(ownerLogin, payload, out var signature))
        {
            error = "Ключ владельца недоступен на этом компьютере.";
            return false;
        }

        file.Signature = Convert.ToBase64String(signature);
        return true;
    }

    public static SignedRolesFile? LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath))
            {
                return null;
            }

            var file = JsonSerializer.Deserialize<SignedRolesFile>(
                File.ReadAllText(CachePath),
                JsonOptions);

            return Verify(file) ? file : null;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveCache(SignedRolesFile file)
    {
        try
        {
            var folder = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            File.WriteAllText(
                CachePath,
                JsonSerializer.Serialize(file, JsonOptions));
        }
        catch
        {
            // The next successful pull will try again.
        }
    }

    /// <summary>
    /// Applies a verified roles file to local accounts by AccountId.
    /// Returns true when at least one local account changed role.
    /// </summary>
    public static bool ApplyToAccounts(SignedRolesFile? file)
    {
        var accounts = DevAuthService.LoadAccounts();
        var changed = false;

        foreach (var account in accounts)
        {
            string role;

            if (IsOwnerAccount(account))
            {
                // The owner's private key is the root of trust. Keep the
                // owner signed in even if roles.json is temporarily missing.
                role = "owner";
            }
            else if (file is not null &&
                     !string.IsNullOrWhiteSpace(account.AccountId) &&
                     file.Roles.TryGetValue(account.AccountId, out var signedRole))
            {
                role = DevAuthService.NormalizeRole(signedRole);
                if (role.Length == 0)
                {
                    role = "player";
                }
            }
            else
            {
                role = "player";
            }

            if (!account.Role.Equals(role, StringComparison.OrdinalIgnoreCase))
            {
                DevAuthService.UpdateRole(account.Login, role);
                changed = true;
            }
        }

        return changed;
    }

    public static SignedRolesFile CreateOwnerBootstrap(string ownerAccountId)
    {
        return new SignedRolesFile
        {
            Version = 1,
            UpdatedAt = DateTime.UtcNow.ToString("O"),
            Roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ownerAccountId] = "owner"
            }
        };
    }
}
