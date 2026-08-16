using System.Text.Json;

namespace QQPlayer.Core.Services;

/// <summary>Persisted user settings (JSON file, no external dependencies).</summary>
public sealed class AppSettings
{
    /// <summary>auto | nvdec | d3d11va | software — decode mode preference.</summary>
    public string DecodeMode { get; set; } = "auto";

    /// <summary>Performance mode prefers hwdec + gpu-next; compatibility mode forces software decode.</summary>
    public bool CompatibilityMode { get; set; }

    /// <summary>RTX super-resolution (d3d11vpp upscale) default state.</summary>
    public bool UpscaleEnabled { get; set; }

    /// <summary>RTX Video HDR (d3d11vpp + PQ output hint).</summary>
    public bool HdrEnabled { get; set; }

    public int InterpolationLevel { get; set; }

    /// <summary>Last playback volume (0-100), restored on startup.</summary>
    public double Volume { get; set; } = 100;

    /// <summary>When true, hidden directories still appear in the library (dimmed).</summary>
    public bool ShowHiddenFolders { get; set; }

    /// <summary>Library folders shown in settings. Path → recursive.</summary>
    public List<FolderSetting> LibraryFolders { get; set; } = new();

    public sealed class FolderSetting
    {
        public string Path { get; set; } = string.Empty;
        public bool Recursive { get; set; } = true;
        public bool IsActive { get; set; } = true;
    }
}

public sealed class SettingsStore
{
    private readonly string _filePath;
    private readonly object _gate = new();

    public SettingsStore(string filePath)
    {
        _filePath = filePath;
    }

    public static SettingsStore ForApp(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        return new SettingsStore(Path.Combine(appDataDir, "settings.json"));
    }

    public AppSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var json = File.ReadAllText(_filePath);
                    return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                }
            }
            catch
            {
                // Corrupt settings fall back to defaults; never crash startup.
            }
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
