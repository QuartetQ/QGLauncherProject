using System.IO;
using System.Text.Json;

namespace FTBELauncher.Services;

public sealed class CommunityUser
{
    public string Login { get; set; } = "";
    public string Role { get; set; } = "player";
    public string AccountId { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public bool Online { get; set; }
    public string LastSeenUtc { get; set; } = "";
    public string CreatedAt { get; set; } = "";
}

public sealed class CommunityMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Text { get; set; } = "";
    public string SentUtc { get; set; } = "";
    public bool Read { get; set; }
}

public sealed class CommunityRepository
{
    public int Version { get; set; } = 1;
    public List<CommunityUser> Users { get; set; } = new();
    public List<CommunityMessage> Messages { get; set; } = new();
}

/// <summary>
/// Local community repository: nicknames, roles and simple direct messages.
///
/// The file lives in %APPDATA%\FTBLauncher\community.json. It is deliberately
/// file-based so it can later be swapped for a shared folder or a real server
/// without changing the UI or the message model.
/// </summary>
public sealed class CommunityService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private CommunityRepository _repository = new();

    public string RepositoryPath { get; }

    public CommunityService(string? repositoryPath = null)
    {
        RepositoryPath = repositoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FTBLauncher", "community.json");

        Reload();
    }

    public void Reload()
    {
        lock (_sync)
        {
            _repository = Load();
        }
    }

    /// <summary>Adds every local launcher account to the repository.</summary>
    public void SyncLocalAccounts()
    {
        lock (_sync)
        {
            var changed = false;
            foreach (var account in DevAuthService.LoadAccounts())
            {
                var localRole = DevAuthService.NormalizeRole(account.Role);
                var user = FindMatchingLocalUser(account);

                if (user is null)
                {
                    _repository.Users.Add(new CommunityUser
                    {
                        Login = account.Login,
                        Role = localRole,
                        AccountId = account.AccountId,
                        PublicKey = account.PublicKey,
                        Online = false,
                        CreatedAt = account.CreatedAt
                    });
                    changed = true;
                    continue;
                }

                if (!user.AccountId.Equals(account.AccountId, StringComparison.OrdinalIgnoreCase))
                {
                    user.AccountId = account.AccountId;
                    changed = true;
                }

                if (!user.PublicKey.Equals(account.PublicKey, StringComparison.Ordinal))
                {
                    user.PublicKey = account.PublicKey;
                    changed = true;
                }

                if (localRole.Length > 0 &&
                    !user.Role.Equals(localRole, StringComparison.OrdinalIgnoreCase))
                {
                    // The local account remains authoritative for its own
                    // identity until a valid signed roles file is applied.
                    user.Role = localRole;
                    changed = true;
                }
            }

            if (changed)
            {
                Save();
            }
        }
    }

    public void SetOnline(string login, bool online)
    {
        lock (_sync)
        {
            EnsureUser(login);
            var user = FindUser(login);
            if (user is null)
            {
                return;
            }

            user.Online = online;
            user.LastSeenUtc = DateTime.UtcNow.ToString("O");
            Save();
        }
    }

    public List<CommunityUser> GetUsers(string currentLogin)
    {
        lock (_sync)
        {
            return _repository.Users
                .Where(user => !user.Login.Equals(currentLogin, StringComparison.OrdinalIgnoreCase))
                .Select(CloneWithPresence)
                .OrderByDescending(user => user.Online)
                .ThenBy(user => user.Login, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public CommunityUser? GetUser(string login)
    {
        lock (_sync)
        {
            var user = FindUser(login);
            return user is null ? null : CloneWithPresence(user);
        }
    }

    public CommunityUser? GetUserByAccountId(string accountId)
    {
        lock (_sync)
        {
            var user = FindUserByAccountId(accountId);
            return user is null ? null : CloneWithPresence(user);
        }
    }

    public List<CommunityMessage> GetConversation(string me, string other)
    {
        lock (_sync)
        {
            return _repository.Messages
                .Where(message => IsBetween(message, me, other))
                .OrderBy(message => message.SentUtc, StringComparer.Ordinal)
                .Select(Clone)
                .ToList();
        }
    }

    public int GetUnreadCount(string me, string from)
    {
        lock (_sync)
        {
            return _repository.Messages.Count(message =>
                !message.Read &&
                message.From.Equals(from, StringComparison.OrdinalIgnoreCase) &&
                message.To.Equals(me, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int GetTotalUnread(string me)
    {
        lock (_sync)
        {
            return _repository.Messages.Count(message =>
                !message.Read &&
                message.To.Equals(me, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool SendMessage(string from, string to, string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0 || from.Length == 0 || to.Length == 0 ||
            from.Equals(to, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (text.Length > 1000)
        {
            text = text[..1000];
        }

        lock (_sync)
        {
            EnsureUser(from);
            EnsureUser(to);

            _repository.Messages.Add(new CommunityMessage
            {
                From = from,
                To = to,
                Text = text,
                SentUtc = DateTime.UtcNow.ToString("O"),
                Read = false
            });

            // Keep the repository from growing without bound.
            if (_repository.Messages.Count > 4000)
            {
                _repository.Messages = _repository.Messages
                    .OrderBy(message => message.SentUtc, StringComparer.Ordinal)
                    .Skip(_repository.Messages.Count - 3000)
                    .ToList();
            }

            return Save();
        }
    }

    public void MarkConversationRead(string me, string other)
    {
        lock (_sync)
        {
            var changed = false;
            foreach (var message in _repository.Messages)
            {
                if (!message.Read &&
                    message.From.Equals(other, StringComparison.OrdinalIgnoreCase) &&
                    message.To.Equals(me, StringComparison.OrdinalIgnoreCase))
                {
                    message.Read = true;
                    changed = true;
                }
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>
    /// Updates the display roles of all identified users from a verified
    /// signed roles file. Users without an AccountId stay player until they
    /// update their launcher and publish an identity.
    /// </summary>
    public void ApplyRoleAssignments(IReadOnlyDictionary<string, string> roles)
    {
        lock (_sync)
        {
            var changed = false;

            foreach (var user in _repository.Users)
            {
                string role;

                if (string.IsNullOrWhiteSpace(user.AccountId))
                {
                    role = "player";
                }
                else if (roles.TryGetValue(user.AccountId, out var signedRole))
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

                if (!user.Role.Equals(role, StringComparison.OrdinalIgnoreCase))
                {
                    user.Role = role;
                    changed = true;
                }
            }

            if (changed)
            {
                Save();
            }
        }
    }

    /// <summary>Deep copy of the local repository, ready for a remote push.</summary>
    public CommunityRepository Snapshot()
    {
        lock (_sync)
        {
            return new CommunityRepository
            {
                Version = _repository.Version,
                Users = _repository.Users.Select(Clone).ToList(),
                Messages = _repository.Messages.Select(Clone).ToList()
            };
        }
    }

    /// <summary>
    /// Merges a pulled remote repository into the local one. Users are matched
    /// by nickname, messages by id; the newest presence timestamp wins and a
    /// read message stays read.
    /// </summary>
    public void MergeFrom(CommunityRepository remote)
    {
        if (remote is null)
        {
            return;
        }

        lock (_sync)
        {
            foreach (var remoteUser in remote.Users ?? new List<CommunityUser>())
            {
                if (string.IsNullOrWhiteSpace(remoteUser.Login))
                {
                    continue;
                }

                var localUser = FindUserByAccountId(remoteUser.AccountId) ??
                                FindUser(remoteUser.Login);

                if (localUser is null)
                {
                    _repository.Users.Add(Clone(remoteUser));
                    continue;
                }

                // Same nickname but a different identity is a different
                // person; keep both entries instead of merging them.
                if (!string.IsNullOrEmpty(remoteUser.AccountId) &&
                    !string.IsNullOrEmpty(localUser.AccountId) &&
                    !remoteUser.AccountId.Equals(localUser.AccountId, StringComparison.OrdinalIgnoreCase))
                {
                    _repository.Users.Add(Clone(remoteUser));
                    continue;
                }

                if (string.IsNullOrEmpty(localUser.AccountId) &&
                    !string.IsNullOrEmpty(remoteUser.AccountId))
                {
                    localUser.AccountId = remoteUser.AccountId;
                    localUser.PublicKey = remoteUser.PublicKey;
                }

                // Roles in the shared registry are unsigned and must not
                // overwrite the local account. Signed roles bound to account
                // keys are applied separately.
                if (ParseUtc(remoteUser.LastSeenUtc) > ParseUtc(localUser.LastSeenUtc))
                {
                    localUser.Online = remoteUser.Online;
                    localUser.LastSeenUtc = remoteUser.LastSeenUtc;
                }
            }

            foreach (var remoteMessage in remote.Messages ?? new List<CommunityMessage>())
            {
                var localMessage = _repository.Messages.FirstOrDefault(message =>
                    message.Id.Equals(remoteMessage.Id, StringComparison.OrdinalIgnoreCase));

                if (localMessage is null)
                {
                    _repository.Messages.Add(Clone(remoteMessage));
                }
                else if (remoteMessage.Read)
                {
                    localMessage.Read = true;
                }
            }

            Save();
        }
    }

    /// <summary>Keeps the remote file small enough for the GitHub Contents API.</summary>
    public static void TrimForRemote(CommunityRepository repository, int maxMessages = 1200)
    {
        if (repository.Messages is null || repository.Messages.Count <= maxMessages)
        {
            return;
        }

        repository.Messages = repository.Messages
            .OrderBy(message => message.SentUtc, StringComparer.Ordinal)
            .Skip(repository.Messages.Count - maxMessages)
            .ToList();
    }

    private static DateTime ParseUtc(string value)
    {
        return DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTime.MinValue;
    }

    // -----------------------------------------------------------------
    // Storage
    // -----------------------------------------------------------------

    private CommunityRepository Load()
    {
        try
        {
            if (File.Exists(RepositoryPath))
            {
                var json = File.ReadAllText(RepositoryPath);
                var repository = JsonSerializer.Deserialize<CommunityRepository>(json, JsonOptions);
                if (repository is not null)
                {
                    repository.Users ??= new List<CommunityUser>();
                    repository.Messages ??= new List<CommunityMessage>();
                    return repository;
                }
            }
        }
        catch
        {
            // Corrupted repository: start from a clean one.
        }

        return new CommunityRepository();
    }

    private bool Save()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var folder = Path.GetDirectoryName(RepositoryPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    Directory.CreateDirectory(folder);
                }

                var json = JsonSerializer.Serialize(_repository, JsonOptions);
                var tempPath = RepositoryPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, RepositoryPath, overwrite: true);
                return true;
            }
            catch
            {
                Thread.Sleep(25);
            }
        }

        return false;
    }

    private CommunityUser? FindUser(string login)
    {
        return _repository.Users.FirstOrDefault(user =>
            user.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
    }

    private CommunityUser? FindUserByAccountId(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return null;
        }

        return _repository.Users.FirstOrDefault(user =>
            user.AccountId.Equals(accountId, StringComparison.OrdinalIgnoreCase));
    }

    private CommunityUser? FindMatchingLocalUser(DevAccount account)
    {
        var byId = FindUserByAccountId(account.AccountId);
        if (byId is not null)
        {
            return byId;
        }

        var byLogin = FindUser(account.Login);
        if (byLogin is not null &&
            (string.IsNullOrEmpty(byLogin.AccountId) ||
             string.IsNullOrEmpty(account.AccountId) ||
             byLogin.AccountId.Equals(account.AccountId, StringComparison.OrdinalIgnoreCase)))
        {
            return byLogin;
        }

        return null;
    }

    private void EnsureUser(string login)
    {
        if (string.IsNullOrWhiteSpace(login) || FindUser(login) is not null)
        {
            return;
        }

        var account = DevAuthService.FindAccount(login);
        _repository.Users.Add(new CommunityUser
        {
            Login = login,
            Role = DevAuthService.NormalizeRole(account?.Role ?? "player"),
            AccountId = account?.AccountId ?? "",
            PublicKey = account?.PublicKey ?? "",
            CreatedAt = account?.CreatedAt ?? ""
        });
    }

    private static bool IsBetween(CommunityMessage message, string me, string other)
    {
        return (message.From.Equals(me, StringComparison.OrdinalIgnoreCase) &&
                message.To.Equals(other, StringComparison.OrdinalIgnoreCase)) ||
               (message.From.Equals(other, StringComparison.OrdinalIgnoreCase) &&
                message.To.Equals(me, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A user counts as "online" only while their launcher keeps refreshing
    /// presence (heartbeat). Stale online flags from closed or crashed
    /// sessions expire after this timeout.
    /// </summary>
    public static readonly TimeSpan PresenceTimeout = TimeSpan.FromSeconds(90);

    /// <summary>True when the user is marked online with a fresh heartbeat.</summary>
    public static bool IsPresenceFresh(CommunityUser user)
    {
        if (user is null || !user.Online)
        {
            return false;
        }

        var seen = ParseUtc(user.LastSeenUtc);
        return seen != DateTime.MinValue && (DateTime.UtcNow - seen) <= PresenceTimeout;
    }

    private static CommunityUser CloneWithPresence(CommunityUser user)
    {
        var clone = Clone(user);
        clone.Online = IsPresenceFresh(user);
        return clone;
    }

    private static CommunityUser Clone(CommunityUser user) => new()
    {
        Login = user.Login,
        Role = user.Role,
        AccountId = user.AccountId,
        PublicKey = user.PublicKey,
        Online = user.Online,
        LastSeenUtc = user.LastSeenUtc,
        CreatedAt = user.CreatedAt
    };

    private static CommunityMessage Clone(CommunityMessage message) => new()
    {
        Id = message.Id,
        From = message.From,
        To = message.To,
        Text = message.Text,
        SentUtc = message.SentUtc,
        Read = message.Read
    };
}
