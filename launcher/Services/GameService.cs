using System.Diagnostics;
using System.IO;

namespace FTBELauncher.Services;

public sealed record GameScanResult(int FileCount, long TotalBytes, string? Executable);

public static class GameService
{
    private static readonly string[] ExcludedNameParts =
    {
        "unins", "setup", "install", "vcredist", "dxsetup", "directx",
        "prereq", "crash", "report", "launcher", "touchup", "redist",
        "apphost", "unreal", "benchmark", "editor"
    };

    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false
    };

    public static string? FindExecutable(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return null;
        }

        try
        {
            var candidates = new List<(string Path, int Score)>();

            foreach (var path in Directory.EnumerateFiles(folder, "*.exe", ScanOptions))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                var lowerName = name.ToLowerInvariant();
                var lowerPath = path.ToLowerInvariant();

                if (ExcludedNameParts.Any(part => lowerName.Contains(part, StringComparison.Ordinal)) ||
                    lowerPath.Contains(@"\engine\binaries\", StringComparison.Ordinal) ||
                    lowerPath.Contains(@"\obj\", StringComparison.Ordinal) ||
                    lowerPath.Contains(@"\packages\", StringComparison.Ordinal))
                {
                    continue;
                }

                var score = 0;
                if (lowerName.Contains("bunker", StringComparison.Ordinal)) score += 120;
                if (lowerName.Contains("ftb", StringComparison.Ordinal)) score += 100;
                if (lowerName.Contains("fromthe", StringComparison.Ordinal)) score += 90;
                if (lowerName.Contains("shipping", StringComparison.Ordinal)) score += 35;
                if (lowerPath.Contains(@"\binaries\win64\", StringComparison.Ordinal)) score += 40;
                if (lowerPath.Contains(@"\binaries\win32\", StringComparison.Ordinal)) score += 20;

                candidates.Add((path, score));
            }

            var best = candidates
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Path.Length)
                .FirstOrDefault();

            // Случайный .exe из корня папки не должен приниматься за игру.
            // Уверенно берём только файл из Binaries или с именем проекта.
            return best.Score >= 20 ? best.Path : null;
        }
        catch
        {
            return null;
        }
    }

    public static GameScanResult Scan(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return new GameScanResult(0, 0, null);
        }

        var count = 0;
        long bytes = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", ScanOptions))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    count++;
                }
                catch
                {
                    // Файл занят или исчез во время сканирования — пропускаем.
                }
            }
        }
        catch
        {
            // Часть каталогов может быть недоступна — показываем то, что успели посчитать.
        }

        return new GameScanResult(count, bytes, FindExecutable(folder));
    }

    public static (bool Success, string Error) Launch(LauncherConfig config, string? devToken = null)
    {
        if (string.IsNullOrWhiteSpace(config.GameExe) || !File.Exists(config.GameExe))
        {
            return (false, "Исполняемый файл игры не найден.");
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = config.GameExe,
                WorkingDirectory = Path.GetDirectoryName(config.GameExe) ?? string.Empty,
                UseShellExecute = true
            };

            if (!string.IsNullOrWhiteSpace(devToken))
            {
                // Signed launcher session; the game verifies it before the
                // developer console becomes available.
                startInfo.Arguments = $"-FTBDevToken={devToken}";
            }

            Process.Start(startInfo);
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024d * 1024 * 1024):0.0} ГБ";
        }

        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / (1024d * 1024):0.0} МБ";
        }

        return $"{bytes / 1024d:0} КБ";
    }
}
