using System.IO;
using System.Text.Json;

namespace FTBELauncher.Services;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FromTheBunkerLauncher");

    public string ConfigPath => Path.Combine(ConfigDirectory, "launcher.json");

    public LauncherConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return new LauncherConfig();
            }

            var json = File.ReadAllText(ConfigPath);
            return JsonSerializer.Deserialize<LauncherConfig>(json, JsonOptions) ?? new LauncherConfig();
        }
        catch
        {
            return new LauncherConfig();
        }
    }

    public bool Save(LauncherConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(config, JsonOptions);
            var tempPath = ConfigPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ConfigPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
