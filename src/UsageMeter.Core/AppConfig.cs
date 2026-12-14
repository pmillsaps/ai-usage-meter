using System.Text.Json;
using System.Text.Json.Serialization;

namespace UsageMeter.Core;

public sealed class AppConfig
{
    public const int DefaultWidgetOffset = 8;

    public int RefreshMinutes { get; set; } = 5;
    public int WarnPercent { get; set; } = 80;
    public int CriticalPercent { get; set; } = 95;
    public bool Notifications { get; set; } = true;
    /// <summary>Install new versions without asking. Off by default: the app only says one is available.</summary>
    public bool AutoUpdate { get; set; }
    public bool ShowTaskbarWidget { get; set; } = true;
    public StripLimits StripLimits { get; set; } = StripLimits.All;
    /// <summary>Every enabled provider on the taskbar, or only the leading one.</summary>
    public bool WidgetShowsAll { get; set; } = true;
    public int WidgetOpacity { get; set; } = 95;
    /// <summary>On the taskbar itself, rather than floating at <see cref="WidgetAnchor"/>.</summary>
    public bool WidgetOnTaskbar { get; set; }
    public WidgetAnchor WidgetAnchor { get; set; } = new();
    /// <summary>Stops the widget from being dragged by accident.</summary>
    public bool WidgetLocked { get; set; }
    /// <summary>Providers stacked top to bottom instead of side by side.</summary>
    public bool WidgetVertical { get; set; }
    /// <summary>On the taskbar: gap in pixels between the widget and the notification area.</summary>
    public int WidgetOffset { get; set; } = DefaultWidgetOffset;
    /// <summary>Provider shown in the tray. Null means whichever is closest to its limit.</summary>
    public string? PinnedProviderId { get; set; }
    /// <summary>Set once the tray icon has been moved out of the overflow menu, so a later choice in Windows sticks.</summary>
    public bool TrayIconPromoted { get; set; }
    public List<ProviderConfig> Providers { get; set; } = [];

    [JsonIgnore]
    public IEnumerable<ProviderConfig> Active => Providers.Where(p => p.Enabled);
}

/// <summary>Which of a provider's limits the strip shows.</summary>
public enum StripLimits
{
    /// <summary>Side by side, such as 5 hours and 7 days.</summary>
    All,
    /// <summary>One at a time, taking turns every few seconds.</summary>
    Rotate,
    /// <summary>Only the one closest to running out.</summary>
    Highest,
}

public sealed class ConfigStore(string directory)
{
    // Not %APPDATA%: packaged apps see a private copy of that, and this file is meant to be hand-editable.
    public static string DefaultDirectory =>
        Environment.GetEnvironmentVariable("AI_USAGE_METER_HOME") is { Length: > 0 } d
            ? d
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ai-usage-meter");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public string Directory { get; } = directory;
    public string FilePath => Path.Combine(Directory, "config.json");

    /// <summary>Throws <see cref="JsonException"/> on a malformed file rather than replacing the user's edits.</summary>
    public AppConfig Load()
    {
        if (!File.Exists(FilePath))
        {
            var fresh = new AppConfig { Providers = ProviderCatalog.Defaults() };
            Save(fresh);
            return fresh;
        }
        var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json)
                     ?? throw new JsonException("config.json is empty");
        config.RefreshMinutes = Math.Clamp(config.RefreshMinutes, 1, 1440);
        config.WidgetOpacity = Math.Clamp(config.WidgetOpacity, 20, 100);
        return config;
    }

    public void Save(AppConfig config)
    {
        System.IO.Directory.CreateDirectory(Directory);
        AtomicFile.Write(FilePath, JsonSerializer.Serialize(config, Json));
    }
}

public static class AtomicFile
{
    public static void Write(string path, string text)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}
