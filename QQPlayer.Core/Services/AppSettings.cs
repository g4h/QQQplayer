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

    /// <summary>
    /// Interpolation mode:
    /// 0 = Off
    /// 1 = Standard (tscale oversample)
    /// 2 = Smooth (tscale mitchell)
    /// 3 = GPU Optical Flow (D3D12 HLSL zero-copy)
    /// 4 = DirectML RIFE AI (zero-copy ONNX Runtime DirectML)
    /// </summary>
    public int InterpolationLevel { get; set; }

    /// <summary>RIFE AI model: rife-v4.26 | rife-v4.25-lite | rife-v4.6</summary>
    public string RifeModel { get; set; } = "rife-v4.26";

    /// <summary>RIFE target FPS mode: 2x | 60 | 120 | 144 | display</summary>
    public string RifeTargetMode { get; set; } = "2x";

    /// <summary>Use FP16 precision for TensorRT RIFE inference.</summary>
    public bool RifeFp16 { get; set; } = true;

    /// <summary>Target GPU index for TensorRT / NVOF acceleration.</summary>
    public int RifeGpuId { get; set; } = 0;

    /// <summary>Custom directory for VapourSynth / vs-rife TensorRT runtimes.</summary>
    public string RifeCustomDirectory { get; set; } = string.Empty;

    /// <summary>Default playback speed restored for new playback sessions.</summary>
    public double PlaybackSpeed { get; set; } = 1.0;

    /// <summary>Mute state restored on startup.</summary>
    public bool IsMuted { get; set; }

    /// <summary>Last playback volume (0-100), restored on startup.</summary>
    public double Volume { get; set; } = 100;

    /// <summary>When true, hidden directories still appear in the library (dimmed).</summary>
    public bool ShowHiddenFolders { get; set; }

    /// <summary>Skip backward step in seconds (default: 10s).</summary>
    public int SkipBackwardSeconds { get; set; } = 10;

    /// <summary>Skip forward step in seconds (default: 10s).</summary>
    public int SkipForwardSeconds { get; set; } = 10;

    /// <summary>When true, automatically play the next video in the same directory upon reaching the end.</summary>
    public bool AutoPlayNext { get; set; } = true;

    /// <summary>Selected UI color theme skin (light_pure | light_warm | light_sky | vivid_azure).</summary>
    public string ThemeSkin { get; set; } = "light_pure";

    /// <summary>When true, hovering mouse over subtitle words displays dictionary definition cards.</summary>
    public bool EnableSubtitleWordLookup { get; set; } = true;

    /// <summary>When true, hovering over subtitle words temporarily pauses playback.</summary>
    public bool SubtitleLookupAutoPause { get; set; } = true;

    /// <summary>Font size for interactive subtitles (DIPs).</summary>
    public int SubtitleFontSize { get; set; } = 44;

    /// <summary>Translate English subtitle lines with a local model.</summary>
    public bool EnableSubtitleTranslation { get; set; }

    /// <summary>hy-mt2-1.8b | hy-mt2-1.8b-2bit | hy-mt2-1.8b-1.25bit | hy-mt2-7b | opus-mt-en-zh-ct2 | qwen3.5-4b</summary>
    public string SubtitleTranslationModel { get; set; } = "hy-mt2-1.8b";

    /// <summary>When true, generate subtitles with Whisper if the file has no text subtitle track.</summary>
    public bool EnableSubtitleAsr { get; set; }

    /// <summary>whisper-small | whisper-medium</summary>
    public string SubtitleAsrModel { get; set; } = "whisper-small";

    public string JellyfinServerUrl { get; set; } = string.Empty;
    public string JellyfinUserName { get; set; } = string.Empty;
    public string JellyfinAccessToken { get; set; } = string.Empty;
    public string JellyfinUserId { get; set; } = string.Empty;
    public string JellyfinDeviceId { get; set; } = string.Empty;
    public bool JellyfinIgnoreCertificateErrors { get; set; }

    /// <summary>Window dimensions and position remembered on exit.</summary>
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;
    public int? WindowPositionX { get; set; }
    public int? WindowPositionY { get; set; }
    public bool IsMaximized { get; set; } = false;

    /// <summary>Library folders shown in settings. Path → recursive.</summary>
    public List<FolderSetting> LibraryFolders { get; set; } = new();

    /// <summary>Custom keyboard shortcut mappings (ActionName -> GestureString).</summary>
    public Dictionary<string, string> CustomShortcuts { get; set; } = new();

    internal AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.LibraryFolders = LibraryFolders is null
            ? new List<FolderSetting>()
            : LibraryFolders.Select(f => new FolderSetting
            {
                Path = f.Path,
                Recursive = f.Recursive,
                IsActive = f.IsActive
            }).ToList();
        copy.CustomShortcuts = CustomShortcuts is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(CustomShortcuts);
        return copy;
    }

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
    private AppSettings? _cached;
    private DateTime _cachedWriteTimeUtc;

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
                    var writeUtc = File.GetLastWriteTimeUtc(_filePath);
                    if (_cached is not null && writeUtc == _cachedWriteTimeUtc)
                        return _cached.Clone();

                    var json = File.ReadAllText(_filePath);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                    _cached = loaded;
                    _cachedWriteTimeUtc = writeUtc;
                    return _cached.Clone();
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
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
            _cached = settings.Clone();
            try { _cachedWriteTimeUtc = File.GetLastWriteTimeUtc(_filePath); } catch { _cachedWriteTimeUtc = DateTime.UtcNow; }
        }
    }
}
