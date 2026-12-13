using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FTBELauncher.Models;

namespace FTBELauncher.Services;

public static class UpdateService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string LauncherUpdateDirectory =
        Path.Combine(Path.GetTempPath(), "QGLauncherUpdate");

    private static readonly string GameUpdateDirectory =
        Path.Combine(Path.GetTempPath(), "QGLauncherGameUpdate");

    public static async Task<LauncherUpdateManifest> GetLauncherManifestAsync(
        string? customUrl,
        CancellationToken cancellationToken = default)
    {
        var url = string.IsNullOrWhiteSpace(customUrl)
            ? AppInfo.LauncherManifestUrl
            : customUrl.Trim();

        var json = await ReadJsonAsync(url, cancellationToken);
        var manifest = JsonSerializer.Deserialize<LauncherUpdateManifest>(json, JsonOptions)
                       ?? throw new InvalidDataException("Не удалось прочитать манифест лаунчера.");

        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            throw new InvalidDataException("В манифесте лаунчера не указана версия.");
        }

        return manifest;
    }

    public static async Task<GameUpdateManifest> GetGameManifestAsync(
        CancellationToken cancellationToken = default)
    {
        var json = await ReadJsonAsync(AppInfo.GameManifestUrl, cancellationToken);
        var manifest = JsonSerializer.Deserialize<GameUpdateManifest>(json, JsonOptions)
                       ?? throw new InvalidDataException("Не удалось прочитать манифест игры.");

        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            throw new InvalidDataException("В манифесте игры не указана версия.");
        }

        return manifest;
    }

    public static bool IsNewer(string candidate, string current)
    {
        var candidateVersion = ParseVersion(candidate, out var candidatePre);
        var currentVersion = ParseVersion(current, out var currentPre);

        if (candidateVersion is null || currentVersion is null)
        {
            return false;
        }

        var comparison = candidateVersion.CompareTo(currentVersion);
        if (comparison != 0)
        {
            return comparison > 0;
        }

        if (candidatePre == currentPre)
        {
            return false;
        }

        // Стабильная версия считается новее той же версии с суффиксом prerelease.
        if (string.IsNullOrWhiteSpace(candidatePre))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(currentPre))
        {
            return false;
        }

        return string.Compare(candidatePre, currentPre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    public static async Task<string> DownloadLauncherAsync(
        LauncherUpdateManifest update,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(update.Url))
        {
            throw new InvalidDataException("В манифесте нет ссылки на обновление.");
        }

        if (string.IsNullOrWhiteSpace(update.Sha256))
        {
            throw new InvalidDataException("В манифесте нет SHA-256 — обновление отклонено.");
        }

        Directory.CreateDirectory(LauncherUpdateDirectory);
        var target = Path.Combine(LauncherUpdateDirectory, $"QGLauncher-{SafeVersion(update.Version)}.exe");

        await DownloadAsync(update.Url, target, update.Sha256, update.Size, progress, cancellationToken);
        return target;
    }

    public static void ApplyLauncherUpdate(string downloadedPath)
    {
        if (!File.Exists(downloadedPath))
        {
            throw new FileNotFoundException("Скачанный файл обновления не найден.", downloadedPath);
        }

        var target = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
        {
            throw new InvalidOperationException("Не удалось определить путь запущенного лаунчера.");
        }

        var targetDirectory = Path.GetDirectoryName(target);
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new InvalidOperationException("Не удалось определить папку лаунчера.");
        }

        EnsureDirectoryWritable(targetDirectory);

        var helperPath = Path.Combine(LauncherUpdateDirectory, "apply-update.ps1");
        File.WriteAllText(helperPath, UpdateHelperScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(helperPath);
        startInfo.ArgumentList.Add("-ProcessId");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-Source");
        startInfo.ArgumentList.Add(Path.GetFullPath(downloadedPath));
        startInfo.ArgumentList.Add("-Target");
        startInfo.ArgumentList.Add(Path.GetFullPath(target));

        if (Process.Start(startInfo) is null)
        {
            throw new InvalidOperationException("Не удалось запустить помощник обновления.");
        }
    }

    public static async Task InstallGameAsync(
        GameUpdateManifest update,
        string gamePath,
        IProgress<double>? progress = null,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gamePath) || !Directory.Exists(gamePath))
        {
            throw new DirectoryNotFoundException("Папка игры не найдена. Укажите её в настройках.");
        }

        if (string.IsNullOrWhiteSpace(update.Url))
        {
            throw new InvalidDataException("В манифесте игры нет ссылки на архив.");
        }

        if (string.IsNullOrWhiteSpace(update.Sha256))
        {
            throw new InvalidDataException("В манифесте игры нет SHA-256 — обновление отклонено.");
        }

        if (Directory.Exists(GameUpdateDirectory))
        {
            TryDeleteDirectory(GameUpdateDirectory);
        }

        Directory.CreateDirectory(GameUpdateDirectory);
        var archivePath = Path.Combine(GameUpdateDirectory, "game.zip");
        var extractPath = Path.Combine(GameUpdateDirectory, "extract");

        try
        {
            status?.Report("Скачивание сборки игры...");
            await DownloadAsync(update.Url, archivePath, update.Sha256, update.Size, progress, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            status?.Report("Распаковка архива...");
            ZipFile.ExtractToDirectory(archivePath, extractPath, overwriteFiles: true);

            cancellationToken.ThrowIfCancellationRequested();
            status?.Report("Обновление файлов игры...");
            var sourceRoot = ResolveExtractionRoot(extractPath);
            CopyDirectory(sourceRoot, gamePath);

            status?.Report("Готово.");
        }
        finally
        {
            TryDeleteDirectory(GameUpdateDirectory);
        }
    }

    public static bool IsGameRunning(string? gameExe)
    {
        if (string.IsNullOrWhiteSpace(gameExe) || !File.Exists(gameExe))
        {
            return false;
        }

        try
        {
            var processName = Path.GetFileNameWithoutExtension(gameExe);
            return Process.GetProcessesByName(processName).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static string FormatBytes(long bytes) => GameService.FormatBytes(bytes);

    private static async Task<string> ReadJsonAsync(string url, CancellationToken cancellationToken)
    {
        if (Path.IsPathRooted(url) && File.Exists(url))
        {
            return await File.ReadAllTextAsync(url, cancellationToken);
        }

        var separator = url.Contains('?') ? '&' : '?';
        var requestUrl = $"{url}{separator}t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        return await Http.GetStringAsync(requestUrl, cancellationToken);
    }

    private static async Task DownloadAsync(
        string url,
        string targetPath,
        string expectedSha256,
        long expectedSize,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(targetPath) &&
            await VerifySha256Async(targetPath, expectedSha256, cancellationToken))
        {
            progress?.Report(1);
            return;
        }

        var temporaryPath = targetPath + ".part";
        TryDeleteFile(temporaryPath);

        try
        {
            using var response = await Http.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? expectedSize;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = new FileStream(
                             temporaryPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;

                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;

                    if (total > 0)
                    {
                        progress?.Report(Math.Clamp((double)received / total, 0, 1));
                    }
                }
            }

            if (!await VerifySha256Async(temporaryPath, expectedSha256, cancellationToken))
            {
                throw new InvalidDataException("SHA-256 скачанного файла не совпадает с манифестом.");
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
            progress?.Report(1);
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            throw;
        }
    }

    private static async Task<bool> VerifySha256Async(
        string path,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            var actual = Convert.ToHexString(hash);
            return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Version? ParseVersion(string text, out string? prerelease)
    {
        prerelease = null;
        var value = text.Trim().TrimStart('v', 'V');
        var plusIndex = value.IndexOf('+');
        if (plusIndex >= 0)
        {
            value = value[..plusIndex];
        }

        var dashIndex = value.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = value[(dashIndex + 1)..];
            value = value[..dashIndex];
        }

        var parts = value.Split('.');
        if (parts.Length == 2)
        {
            value += ".0";
        }

        return Version.TryParse(value, out var version) ? version : null;
    }

    private static string SafeVersion(string version)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(version.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
    }

    private static string ResolveExtractionRoot(string extractPath)
    {
        var directories = Directory.GetDirectories(extractPath);
        var files = Directory.GetFiles(extractPath);

        return directories.Length == 1 && files.Length == 0
            ? directories[0]
            : extractPath;
    }

    private static void CopyDirectory(string source, string target)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, directory);
            Directory.CreateDirectory(Path.Combine(target, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static void EnsureDirectoryWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".qg-write-{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
        }
        catch (Exception ex)
        {
            throw new IOException(
                "Нет прав на запись в папку лаунчера. Запустите его из папки, доступной для записи.", ex);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Временный файл не должен ломать обновление.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Временная папка не должна ломать обновление.
        }
    }

    private const string UpdateHelperScript = """
        param(
            [Parameter(Mandatory = $true)][int]$ProcessId,
            [Parameter(Mandatory = $true)][string]$Source,
            [Parameter(Mandatory = $true)][string]$Target
        )

        $log = Join-Path (Split-Path -Parent $PSCommandPath) "apply-update.log"

        function Write-Log([string]$message) {
            try {
                Add-Content -LiteralPath $log -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $message) -Encoding UTF8
            } catch {
            }
        }

        Write-Log "Waiting for process $ProcessId"
        try {
            Wait-Process -Id $ProcessId -Timeout 60 -ErrorAction Stop
        } catch {
            Write-Log "Process already exited or unavailable"
        }

        Start-Sleep -Milliseconds 1500
        $copied = $false

        for ($i = 0; $i -lt 120; $i++) {
            try {
                if (Test-Path -LiteralPath $Target) {
                    try { (Get-Item -LiteralPath $Target).IsReadOnly = $false } catch { }
                }

                Copy-Item -LiteralPath $Source -Destination $Target -Force -ErrorAction Stop
                $copied = $true
                break
            } catch {
                Write-Log ("Attempt {0}: {1}" -f $i, $_.Exception.Message)
                Start-Sleep -Milliseconds 500
            }
        }

        if ($copied) {
            Write-Log "Starting $Target"
            Start-Process -FilePath $Target -WorkingDirectory (Split-Path -Parent $Target) | Out-Null
        } else {
            Write-Log "Failed to replace launcher file"
        }

        Start-Sleep -Milliseconds 500
        Remove-Item -LiteralPath $Source -Force -ErrorAction SilentlyContinue
        """;
}
