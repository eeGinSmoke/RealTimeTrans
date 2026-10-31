using System.IO;
using System.Text.Json;
using RealTimeTrans.Models;

namespace RealTimeTrans.Services;

/// <summary>
/// Reads and writes AppConfig to/from a JSON file at Config/config.json
/// (relative to the application base directory).
/// </summary>
public class ConfigService
{
    private static readonly string ConfigDir = Path.Combine(
        AppContext.BaseDirectory, "Config");
    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.json");

    public AppConfig Load()
    {
        if (!File.Exists(ConfigPath))
            return new AppConfig();

        var json = File.ReadAllText(ConfigPath);
        return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDir);
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigPath, json);
    }
}
