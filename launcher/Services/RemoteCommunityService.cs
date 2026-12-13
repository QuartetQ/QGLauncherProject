using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace FTBELauncher.Services;

public sealed class RemoteCommunityConfig
{
    public bool Enabled { get; set; }
    public string Owner { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Branch { get; set; } = "main";
    public string Path { get; set; } = "community/registry.json";
    public string Token { get; set; } = "";
}

public sealed class RemoteSyncResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public CommunityRepository? Repository { get; init; }
}

public sealed class RemoteRolesResult
{
    public bool Success { get; init; }
    public bool Missing { get; init; }
    public string Message { get; init; } = "";
    public SignedRolesFile? Roles { get; init; }
}

/// <summary>
/// Temporary GitHub-hosted "server" for the community repository.
///
/// The repository itself should be PRIVATE. The launcher talks to the GitHub
/// Contents API with a fine-grained personal access token that has
/// Contents:read/write access for that one repository. The token is stored
/// only on this machine (%APPDATA%\FTBLauncher\remote.json), never in the
/// repository and never in the launcher sources.
///
/// This is a temporary alpha solution, not a secure backend: a token shipped
/// to testers can be extracted from their machines. For production, replace
/// this service with a real authenticated server.
/// </summary>
public sealed class RemoteCommunityService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private string _lastContent = "";
    private string _lastSha = "";
    private string _rolesContent = "";
    private string _rolesSha = "";

    public RemoteCommunityConfig Config { get; private set; } = new();

    public string ConfigPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FTBLauncher", "remote.json");

    public RemoteCommunityService()
    {
        Config = CommunityRemoteDefaults.CreateConfig();
        LoadLocalOverride();
    }

    public bool IsConfigured =>
        Config.Enabled &&
        !string.IsNullOrWhiteSpace(Config.Owner) &&
        !string.IsNullOrWhiteSpace(Config.Repo) &&
        !string.IsNullOrWhiteSpace(Config.Token);

    private void LoadLocalOverride()
    {
        try
        {
            if (!System.IO.File.Exists(ConfigPath))
            {
                return;
            }

            var json = System.IO.File.ReadAllText(ConfigPath);
            var loaded = JsonSerializer.Deserialize<RemoteCommunityConfig>(json, JsonOptions);
            if (loaded is null || string.IsNullOrWhiteSpace(loaded.Token))
            {
                return;
            }

            // Local override is used for development and token rotation without
            // rebuilding the launcher. The settings UI is intentionally hidden.
            if (!string.IsNullOrWhiteSpace(loaded.Owner))
            {
                Config.Owner = loaded.Owner;
            }
            if (!string.IsNullOrWhiteSpace(loaded.Repo))
            {
                Config.Repo = loaded.Repo;
            }
            if (!string.IsNullOrWhiteSpace(loaded.Branch))
            {
                Config.Branch = loaded.Branch;
            }
            if (!string.IsNullOrWhiteSpace(loaded.Path))
            {
                Config.Path = loaded.Path;
            }
            Config.Token = loaded.Token;
            Config.Enabled = loaded.Enabled;
        }
        catch
        {
            // Keep the built-in configuration.
        }
    }

    public bool SaveConfig()
    {
        try
        {
            var folder = System.IO.Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(folder))
            {
                System.IO.Directory.CreateDirectory(folder);
            }

            var json = JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true });
            System.IO.File.WriteAllText(ConfigPath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string ContentUrl => ContentUrlFor(Config.Path);

    private string ContentUrlFor(string path) =>
        $"https://api.github.com/repos/{Uri.EscapeDataString(Config.Owner)}/{Uri.EscapeDataString(Config.Repo)}/contents/{path.TrimStart('/')}";

    public async Task<RemoteSyncResult> PullAsync()
    {
        if (!IsConfigured)
        {
            return new RemoteSyncResult { Success = false, Message = "Связь с GitHub не настроена." };
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ContentUrl}?ref={Uri.EscapeDataString(Config.Branch)}");
            AddHeaders(request);

            using var response = await Http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // The registry file does not exist yet: the first push creates it.
                _lastSha = "";
                _lastContent = "";
                return new RemoteSyncResult { Success = true, Repository = new CommunityRepository() };
            }

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteSyncResult
                {
                    Success = false,
                    Message = await DescribeErrorAsync(response)
                };
            }

            var body = await response.Content.ReadAsStringAsync();
            var file = JsonSerializer.Deserialize<GitHubContentResponse>(body, JsonOptions);
            if (file is null || string.IsNullOrEmpty(file.content))
            {
                return new RemoteSyncResult { Success = false, Message = "GitHub вернул пустой файл реестра." };
            }

            var json = Encoding.UTF8.GetString(Convert.FromBase64String(file.content.Replace("\n", "").Replace("\r", "")));
            var repository = JsonSerializer.Deserialize<CommunityRepository>(json, JsonOptions) ?? new CommunityRepository();
            repository.Users ??= new List<CommunityUser>();
            repository.Messages ??= new List<CommunityMessage>();

            _lastSha = file.sha ?? "";
            _lastContent = json;
            return new RemoteSyncResult { Success = true, Repository = repository };
        }
        catch (Exception ex)
        {
            return new RemoteSyncResult { Success = false, Message = $"Ошибка связи: {ex.Message}" };
        }
    }

    public async Task<RemoteSyncResult> PushAsync(CommunityRepository repository)
    {
        if (!IsConfigured)
        {
            return new RemoteSyncResult { Success = false, Message = "Связь с GitHub не настроена." };
        }

        try
        {
            var json = JsonSerializer.Serialize(repository, JsonOptions);
            if (json == _lastContent)
            {
                return new RemoteSyncResult { Success = true, Message = "Изменений нет." };
            }

            if (string.IsNullOrEmpty(_lastSha))
            {
                var pull = await PullAsync();
                if (!pull.Success)
                {
                    return pull;
                }
                if (json == _lastContent)
                {
                    return new RemoteSyncResult { Success = true, Message = "Изменений нет." };
                }
            }

            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            if (base64.Length > 900_000)
            {
                return new RemoteSyncResult
                {
                    Success = false,
                    Message = "Реестр слишком большой для GitHub Contents API."
                };
            }

            using var request = new HttpRequestMessage(HttpMethod.Put, ContentUrl);
            AddHeaders(request);
            var payload = new
            {
                message = $"launcher sync {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}",
                content = base64,
                sha = _lastSha,
                branch = Config.Branch
            };
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return new RemoteSyncResult
                {
                    Success = false,
                    Message = await DescribeErrorAsync(response)
                };
            }

            var body = await response.Content.ReadAsStringAsync();
            var updated = JsonSerializer.Deserialize<GitHubUpdateResponse>(body, JsonOptions);
            if (updated?.content is not null)
            {
                _lastSha = updated.content.sha ?? _lastSha;
            }
            _lastContent = json;

            return new RemoteSyncResult { Success = true, Message = "Синхронизировано." };
        }
        catch (Exception ex)
        {
            return new RemoteSyncResult { Success = false, Message = $"Ошибка связи: {ex.Message}" };
        }
    }

    public async Task<RemoteRolesResult> PullRolesAsync()
    {
        if (!IsConfigured)
        {
            return new RemoteRolesResult
            {
                Success = false,
                Message = "Связь с GitHub не настроена."
            };
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{ContentUrlFor(RoleSigningService.RepoPath)}?ref={Uri.EscapeDataString(Config.Branch)}");
            AddHeaders(request);

            using var response = await Http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _rolesSha = "";
                _rolesContent = "";
                return new RemoteRolesResult { Success = true, Missing = true };
            }

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteRolesResult
                {
                    Success = false,
                    Message = await DescribeErrorAsync(response)
                };
            }

            var body = await response.Content.ReadAsStringAsync();
            var file = JsonSerializer.Deserialize<GitHubContentResponse>(body, JsonOptions);
            if (file is null || string.IsNullOrEmpty(file.content))
            {
                return new RemoteRolesResult
                {
                    Success = false,
                    Message = "GitHub вернул пустой файл ролей."
                };
            }

            var json = Encoding.UTF8.GetString(
                Convert.FromBase64String(file.content.Replace("\n", "").Replace("\r", "")));
            var roles = JsonSerializer.Deserialize<SignedRolesFile>(json, JsonOptions);
            if (roles is null)
            {
                return new RemoteRolesResult
                {
                    Success = false,
                    Message = "Не удалось прочитать файл ролей."
                };
            }

            roles.Roles ??= new Dictionary<string, string>();
            _rolesSha = file.sha ?? "";
            _rolesContent = json;
            return new RemoteRolesResult { Success = true, Roles = roles };
        }
        catch (Exception ex)
        {
            return new RemoteRolesResult
            {
                Success = false,
                Message = $"Ошибка связи: {ex.Message}"
            };
        }
    }

    public async Task<RemoteSyncResult> PushRolesAsync(SignedRolesFile roles)
    {
        if (!IsConfigured)
        {
            return new RemoteSyncResult
            {
                Success = false,
                Message = "Связь с GitHub не настроена."
            };
        }

        try
        {
            var json = JsonSerializer.Serialize(roles, JsonOptions);
            if (json == _rolesContent)
            {
                return new RemoteSyncResult { Success = true, Message = "Изменений нет." };
            }

            if (string.IsNullOrEmpty(_rolesSha))
            {
                var pull = await PullRolesAsync();
                if (!pull.Success)
                {
                    return new RemoteSyncResult
                    {
                        Success = false,
                        Message = pull.Message
                    };
                }

                if (json == _rolesContent)
                {
                    return new RemoteSyncResult { Success = true, Message = "Изменений нет." };
                }
            }

            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            if (base64.Length > 900_000)
            {
                return new RemoteSyncResult
                {
                    Success = false,
                    Message = "Файл ролей слишком большой для GitHub Contents API."
                };
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Put,
                ContentUrlFor(RoleSigningService.RepoPath));
            AddHeaders(request);

            object payload = string.IsNullOrEmpty(_rolesSha)
                ? new
                {
                    message = $"roles {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}",
                    content = base64,
                    branch = Config.Branch
                }
                : new
                {
                    message = $"roles {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}",
                    content = base64,
                    sha = _rolesSha,
                    branch = Config.Branch
                };

            request.Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json");

            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return new RemoteSyncResult
                {
                    Success = false,
                    Message = await DescribeErrorAsync(response)
                };
            }

            var body = await response.Content.ReadAsStringAsync();
            var updated = JsonSerializer.Deserialize<GitHubUpdateResponse>(body, JsonOptions);
            if (updated?.content is not null)
            {
                _rolesSha = updated.content.sha ?? _rolesSha;
            }

            _rolesContent = json;
            return new RemoteSyncResult { Success = true, Message = "Роли подписаны." };
        }
        catch (Exception ex)
        {
            return new RemoteSyncResult
            {
                Success = false,
                Message = $"Ошибка связи: {ex.Message}"
            };
        }
    }

    private void AddHeaders(HttpRequestMessage request)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Config.Token);
        request.Headers.UserAgent.ParseAdd($"QGLauncher/{AppInfo.VersionText}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    private static async Task<string> DescribeErrorAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        var status = (int)response.StatusCode;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return "GitHub: токен недействителен (401).";
        }
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            return "GitHub: нет доступа к репозиторию (403).";
        }
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return "GitHub: репозиторий или файл не найдены (404).";
        }
        if (response.StatusCode == HttpStatusCode.Conflict || status == 422)
        {
            return "GitHub: конфликт версий, повторите синхронизацию (409/422).";
        }

        return $"GitHub: ошибка {status}. {body}";
    }

    private sealed class GitHubContentResponse
    {
        public string? sha { get; set; }
        public string? content { get; set; }
    }

    private sealed class GitHubUpdateResponse
    {
        public GitHubContentResponse? content { get; set; }
    }
}
