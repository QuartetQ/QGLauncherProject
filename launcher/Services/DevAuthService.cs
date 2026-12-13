using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FTBELauncher.Services;

public sealed class DevAccount
{
    public string Login { get; set; } = "";
    public string Salt { get; set; } = "";
    public string Hash { get; set; } = "";
    public int Iterations { get; set; } = 120_000;
    public string Role { get; set; } = "player";
    public string CreatedAt { get; set; } = "";
    public string RememberToken { get; set; } = "";

    // Stable identity used by signed role assignments. The private key never
    // leaves this computer and is protected with Windows DPAPI.
    public string AccountId { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string PrivateKeyProtected { get; set; } = "";
}

public sealed class RememberedSession
{
    public string Login { get; set; } = "";
    public string Token { get; set; } = "";
}

public sealed class DevSession
{
    public string Login { get; init; } = "";
    public string Role { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string Token { get; init; } = "";
    public DateTime ExpiresUtc { get; init; }
}

/// <summary>
/// Local launcher accounts.
///
/// Nicknames and passwords never leave this computer: profiles live in
/// %APPDATA%\FTBLauncher\accounts.json and passwords are stored only as
/// PBKDF2-SHA256 hashes with a random salt. No network calls are made.
///
/// The game receives only a short-lived signed session token (nickname, role,
/// expiry) when the account is a developer profile; the password itself is
/// never passed anywhere.
/// </summary>
public static class DevAuthService
{
    // Legacy built-in owner account from builds up to 0.2.5. It is never
    // created again; the constants are kept only so the migration can find
    // and remove old copies on players' machines.
    private const string LegacyDefaultLogin = "zalman";
    private const int Pbkdf2Iterations = 120_000;

    // The old default password is no longer stored in plaintext. Only its
    // salted PBKDF2 hash is kept so the legacy account can be rejected on
    // login and the default password cannot be registered again.
    private const string LegacyDefaultPasswordSalt = "c261da23f1bae6e08586e2caf9fcaa5c";
    private const string LegacyDefaultPasswordHash = "156dfef4fad072c5096a903bcfe66345c9a5910330000118f67bce81cab19afd";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);

    private static string AccountsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTBLauncher", "accounts.json");

    private static string SessionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTBLauncher", "session.json");

    public static List<DevAccount> LoadAccounts()
    {
        try
        {
            if (File.Exists(AccountsPath))
            {
                var json = File.ReadAllText(AccountsPath);
                var accounts = JsonSerializer.Deserialize<List<DevAccount>>(json);
                if (accounts is not null)
                {
                    var changed = false;
                    foreach (var account in accounts)
                    {
                        if (EnsureAccountKey(account))
                        {
                            changed = true;
                        }
                    }

                    if (changed)
                    {
                        SaveAccounts(accounts);
                    }

                    return accounts;
                }
            }
        }
        catch
        {
            // Corrupted file: start with no accounts. The user can register
            // again; silently recreating a known owner account would be worse.
        }

        return new List<DevAccount>();
    }

    public static DevSession? Login(string login, string password)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var accounts = LoadAccounts();
        var account = accounts.FirstOrDefault(candidate =>
            candidate.Login.Equals(login.Trim(), StringComparison.OrdinalIgnoreCase));

        if (account is null)
        {
            return null;
        }

        if (!VerifyPassword(account, password))
        {
            return null;
        }

        if (IsLegacyDefaultPassword(password))
        {
            if (account.Login.Equals(LegacyDefaultLogin, StringComparison.OrdinalIgnoreCase))
            {
                // The built-in owner account copied by builds up to 0.2.5.
                // Remove it instead of allowing the published default password.
                accounts.Remove(account);
                SaveAccounts(accounts);
                DeleteSessionFile();
                return null;
            }

            // Any other account that still uses the old default password is
            // demoted; the password can be changed normally after login.
            if (!account.Role.Equals("player", StringComparison.OrdinalIgnoreCase))
            {
                account.Role = "player";
                SaveAccounts(accounts);
            }
        }

        return CreateSession(account);
    }

    public static (bool Success, string Error) Register(string login, string password)
    {
        login = (login ?? "").Trim();

        if (login.Length < 3 || login.Length > 20)
        {
            return (false, "Никнейм: от 3 до 20 символов.");
        }

        if (password is null || password.Length < 6)
        {
            return (false, "Пароль: минимум 6 символов.");
        }

        if (IsLegacyDefaultPassword(password))
        {
            return (false, "Этот пароль слишком известен. Выберите другой.");
        }

        var accounts = LoadAccounts();
        if (accounts.Any(candidate => candidate.Login.Equals(login, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "Этот никнейм уже занят на этом компьютере.");
        }

        accounts.Add(CreateAccount(login, password, "player"));
        SaveAccounts(accounts);
        return (true, "");
    }

    /// <summary>
    /// Changes the password of a local account. The current password is
    /// verified first; a successful change invalidates the remembered session.
    /// </summary>
    public static (bool Success, string Error) ChangePassword(
        string login,
        string currentPassword,
        string newPassword)
    {
        login = (login ?? "").Trim();
        if (login.Length == 0)
        {
            return (false, "Аккаунт не выбран.");
        }

        if (string.IsNullOrEmpty(currentPassword))
        {
            return (false, "Введите текущий пароль.");
        }

        if (newPassword is null || newPassword.Length < 6)
        {
            return (false, "Новый пароль: минимум 6 символов.");
        }

        if (IsLegacyDefaultPassword(newPassword))
        {
            return (false, "Этот пароль слишком известен. Выберите другой.");
        }

        if (currentPassword.Equals(newPassword, StringComparison.Ordinal))
        {
            return (false, "Новый пароль должен отличаться от текущего.");
        }

        var accounts = LoadAccounts();
        var account = accounts.FirstOrDefault(candidate =>
            candidate.Login.Equals(login, StringComparison.OrdinalIgnoreCase));

        if (account is null)
        {
            return (false, "Аккаунт не найден на этом компьютере.");
        }

        if (!VerifyPassword(account, currentPassword))
        {
            return (false, "Текущий пароль неверен.");
        }

        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        account.Salt = salt;
        account.Hash = HashPassword(salt, newPassword, Pbkdf2Iterations);
        account.Iterations = Pbkdf2Iterations;
        account.RememberToken = "";
        SaveAccounts(accounts);
        DeleteSessionFile();
        return (true, "");
    }

    public static bool IsDeveloperRole(string role)
        => role.Equals("dev", StringComparison.OrdinalIgnoreCase)
           || role.Equals("owner", StringComparison.OrdinalIgnoreCase);

    public static DevSession CreateSession(DevAccount account)
    {
        var expires = DateTime.UtcNow.Add(SessionLifetime);
        var expiryUnix = new DateTimeOffset(expires).ToUnixTimeSeconds();
        var payload = $"{account.Login}|{account.Role}|{expiryUnix}";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var payloadPart = Base64UrlEncode(payloadBytes);

        var tokenSecret = BuildSecrets.DevTokenSecret;
        if (string.IsNullOrWhiteSpace(tokenSecret))
        {
            // Local/source builds without the release secret still support
            // normal player login; only the developer token is unavailable.
            return new DevSession
            {
                Login = account.Login,
                Role = account.Role,
                AccountId = account.AccountId,
                Token = "",
                ExpiresUtc = expires
            };
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(tokenSecret));
        var signature = Convert.ToHexString(hmac.ComputeHash(payloadBytes)).ToLowerInvariant();

        return new DevSession
        {
            Login = account.Login,
            Role = account.Role,
            AccountId = account.AccountId,
            Token = $"{payloadPart}.{signature}",
            ExpiresUtc = expires
        };
    }

    private static DevAccount CreateAccount(string login, string password, string role)
    {
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var account = new DevAccount
        {
            Login = login,
            Salt = salt,
            Hash = HashPassword(salt, password, Pbkdf2Iterations),
            Iterations = Pbkdf2Iterations,
            Role = role,
            CreatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
        };

        AssignAccountKey(account);
        return account;
    }

    /// <summary>
    /// Generates or validates the ECDSA P-256 identity of an account.
    /// The private key is stored with DPAPI and never leaves this Windows user.
    /// </summary>
    private static bool EnsureAccountKey(DevAccount account)
    {
        if (account is null)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(account.PublicKey) &&
            !string.IsNullOrEmpty(account.PrivateKeyProtected) &&
            !string.IsNullOrEmpty(account.AccountId))
        {
            try
            {
                var protectedBytes = Convert.FromBase64String(account.PrivateKeyProtected);
                var privateBytes = ProtectedData.Unprotect(
                    protectedBytes,
                    null,
                    DataProtectionScope.CurrentUser);

                using var ecdsa = ECDsa.Create();
                ecdsa.ImportPkcs8PrivateKey(privateBytes, out _);
                var publicBytes = ecdsa.ExportSubjectPublicKeyInfo();
                var expectedPublicKey = Convert.ToBase64String(publicBytes);
                var expectedAccountId = ComputeAccountId(publicBytes);

                if (expectedPublicKey == account.PublicKey &&
                    expectedAccountId == account.AccountId)
                {
                    return false;
                }
            }
            catch
            {
                // DPAPI/ключ повреждён или файл скопирован на другого
                // пользователя — выдаём новую identity ниже.
            }
        }

        AssignAccountKey(account);
        return true;
    }

    private static void AssignAccountKey(DevAccount account)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicBytes = ecdsa.ExportSubjectPublicKeyInfo();
        var privateBytes = ecdsa.ExportPkcs8PrivateKey();
        var protectedBytes = ProtectedData.Protect(
            privateBytes,
            null,
            DataProtectionScope.CurrentUser);

        account.PublicKey = Convert.ToBase64String(publicBytes);
        account.PrivateKeyProtected = Convert.ToBase64String(protectedBytes);
        account.AccountId = ComputeAccountId(publicBytes);
    }

    private static string ComputeAccountId(byte[] publicKey)
    {
        var hash = SHA256.HashData(publicKey);
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static byte[]? TryGetPrivateKey(DevAccount account)
    {
        if (account is null || string.IsNullOrEmpty(account.PrivateKeyProtected))
        {
            return null;
        }

        try
        {
            var protectedBytes = Convert.FromBase64String(account.PrivateKeyProtected);
            return ProtectedData.Unprotect(
                protectedBytes,
                null,
                DataProtectionScope.CurrentUser);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Signs arbitrary launcher data with an account identity key.</summary>
    public static bool TrySignWithAccountKey(string login, byte[] data, out byte[] signature)
    {
        signature = Array.Empty<byte>();
        var account = FindAccount(login);
        var privateKey = account is null ? null : TryGetPrivateKey(account);
        if (privateKey is null)
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(privateKey, out _);
            signature = ecdsa.SignData(data, HashAlgorithmName.SHA256);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string HashPassword(string saltHex, string password, int iterations)
    {
        if (iterations <= 0)
        {
            iterations = Pbkdf2Iterations;
        }

        var salt = Convert.FromHexString(saltHex);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            32);

        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool VerifyPassword(DevAccount account, string password)
    {
        if (account is null ||
            string.IsNullOrEmpty(account.Salt) ||
            string.IsNullOrEmpty(account.Hash))
        {
            return false;
        }

        var candidate = HashPassword(account.Salt, password ?? "", account.Iterations);
        return candidate.Equals(account.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLegacyDefaultPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        try
        {
            var candidate = HashPassword(LegacyDefaultPasswordSalt, password, Pbkdf2Iterations);
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(candidate),
                Convert.FromHexString(LegacyDefaultPasswordHash));
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteSessionFile()
    {
        try
        {
            if (File.Exists(SessionPath))
            {
                File.Delete(SessionPath);
            }
        }
        catch
        {
            // The next launch will simply ask for the password again.
        }
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void SaveAccounts(List<DevAccount> accounts)
    {
        try
        {
            var folder = Path.GetDirectoryName(AccountsPath);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var json = JsonSerializer.Serialize(accounts, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(AccountsPath, json);
        }
        catch
        {
            // The launcher still works for the current run if the profile file
            // cannot be written; the login simply will not persist.
        }
    }

    // -----------------------------------------------------------------
    // "Остаться в системе" and role management
    // -----------------------------------------------------------------

    public static DevAccount? FindAccount(string login)
    {
        if (string.IsNullOrWhiteSpace(login))
        {
            return null;
        }

        return LoadAccounts().FirstOrDefault(candidate =>
            candidate.Login.Equals(login.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeRole(string role)
    {
        return (role ?? "").Trim().ToLowerInvariant() switch
        {
            "owner" => "owner",
            "dev" => "dev",
            "player" => "player",
            _ => ""
        };
    }

    public static bool UpdateRole(string login, string role)
    {
        var normalized = NormalizeRole(role);
        if (normalized.Length == 0)
        {
            return false;
        }

        var accounts = LoadAccounts();
        var account = accounts.FirstOrDefault(candidate =>
            candidate.Login.Equals(login.Trim(), StringComparison.OrdinalIgnoreCase));

        if (account is null)
        {
            return false;
        }

        account.Role = normalized;
        SaveAccounts(accounts);
        return true;
    }

    public static void RememberSession(string login)
    {
        var accounts = LoadAccounts();
        var account = accounts.FirstOrDefault(candidate =>
            candidate.Login.Equals(login.Trim(), StringComparison.OrdinalIgnoreCase));

        if (account is null)
        {
            return;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        account.RememberToken = token;
        SaveAccounts(accounts);

        try
        {
            var folder = Path.GetDirectoryName(SessionPath);
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var payload = new RememberedSession { Login = account.Login, Token = token };
            File.WriteAllText(SessionPath,
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Convenience only; if the file cannot be written the login screen
            // will appear next time.
        }
    }

    public static DevSession? TryRestoreSession()
    {
        try
        {
            if (!File.Exists(SessionPath))
            {
                return null;
            }

            var remembered = JsonSerializer.Deserialize<RememberedSession>(File.ReadAllText(SessionPath));
            if (remembered is null ||
                string.IsNullOrWhiteSpace(remembered.Login) ||
                string.IsNullOrWhiteSpace(remembered.Token))
            {
                return null;
            }

            var account = LoadAccounts().FirstOrDefault(candidate =>
                candidate.Login.Equals(remembered.Login, StringComparison.OrdinalIgnoreCase));

            if (account is null ||
                string.IsNullOrWhiteSpace(account.RememberToken) ||
                !account.RememberToken.Equals(remembered.Token, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return CreateSession(account);
        }
        catch
        {
            return null;
        }
    }

    public static void ForgetSession()
    {
        try
        {
            if (!File.Exists(SessionPath))
            {
                return;
            }

            var remembered = JsonSerializer.Deserialize<RememberedSession>(File.ReadAllText(SessionPath));
            if (remembered is not null)
            {
                var accounts = LoadAccounts();
                var account = accounts.FirstOrDefault(candidate =>
                    candidate.Login.Equals(remembered.Login, StringComparison.OrdinalIgnoreCase));

                if (account is not null && !string.IsNullOrEmpty(account.RememberToken))
                {
                    account.RememberToken = "";
                    SaveAccounts(accounts);
                }
            }

            File.Delete(SessionPath);
        }
        catch
        {
            // Ignore: the next launch simply asks for the password again.
        }
    }
}
