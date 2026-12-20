using System.IO;
using System.Text.Json;

namespace OmniPortal.Core;

public sealed class AppConfig
{
    public string Theme { get; set; } = "Obsidian";
    public string GamePlanName { get; set; } = "高性能";
    public string NormalPlanName { get; set; } = "平衡";
    public bool CleanMemoryOnManual { get; set; } = true;
    public bool AutoDetectEnabled { get; set; } = false;
    public int EnterWatts { get; set; } = 35;
    public int EnterSeconds { get; set; } = 10;
    public int ExitWatts { get; set; } = 20;
    public int ExitSeconds { get; set; } = 60;
    public bool LinkDisplayBrightness { get; set; } = false;
    public bool Bs1Enabled { get; set; } = true;
    public ulong Bs1BluetoothAddress { get; set; } = 0;
    public int Bs1Mode { get; set; } = 5; // 0=Off, 1..4=ManualGear, 5=SmartGpuTemp
    public int Bs1SmartBaseRpm { get; set; } = 1500;
    public bool TunGuardEnabled { get; set; } = false; // Default OFF -> 0 background cost
    public List<string> ThrottleList { get; set; } = new();
    public List<string> DailyThrottleList { get; set; } = new() { "BaiduNetdiskUnite" };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string ConfigFilePath =>
        Path.Combine(AppContext.BaseDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigFilePath));
                if (cfg != null)
                    return Normalize(cfg);
            }
        }
        catch { }

        return Normalize(new AppConfig());
    }

    private static AppConfig Normalize(AppConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Theme)) cfg.Theme = "Obsidian";
        cfg.ThrottleList = (cfg.ThrottleList ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        cfg.DailyThrottleList = (cfg.DailyThrottleList ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dailySet = new HashSet<string>(cfg.DailyThrottleList, StringComparer.OrdinalIgnoreCase);
        cfg.ThrottleList.RemoveAll(x => dailySet.Contains(x));
        cfg.EnterWatts = Math.Clamp(cfg.EnterWatts, 15, 200);
        cfg.EnterSeconds = Math.Clamp(cfg.EnterSeconds, 3, 120);
        cfg.ExitWatts = Math.Clamp(cfg.ExitWatts, 5, 100);
        cfg.ExitSeconds = Math.Clamp(cfg.ExitSeconds, 10, 300);
        return cfg;
    }

    public void Save()
    {
        try
        {
            var tmp = ConfigFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, ConfigFilePath, overwrite: true);
        }
        catch { }
    }
}
