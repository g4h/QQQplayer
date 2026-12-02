using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using QQPlayer.App.Services;
using QQPlayer.Core.Jellyfin;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;
using QQPlayer.Playback;
namespace QQPlayer.App.ViewModels;

public partial class LibraryFolderViewModel : ObservableObject
{
    public int Id { get; init; }
    public int LibraryId { get; init; }
    public string Path { get; init; } = string.Empty;
    public string LibraryName { get; init; } = string.Empty;

    [ObservableProperty]
    private bool recursive;

    [ObservableProperty]
    private bool isActive;
}

public partial class ShortcutItemViewModel : ObservableObject
{
    public ShortcutAction Action { get; init; }
    public string Category { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string DefaultDisplay { get; init; } = string.Empty;

    [ObservableProperty]
    private string gestureDisplay = string.Empty;

    [ObservableProperty]
    private bool isModified;

    [ObservableProperty]
    private bool isRecording;
}

/// <summary>Settings page: library folders, decode mode, RTX enhancements, GPU info.</summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly MediaLibraryService _library;
    private readonly PlaybackManager _playback;
    private readonly SettingsStore _settingsStore;
    private readonly JellyfinClient _jellyfin;
    private readonly DispatcherQueue _dispatcher;
    private readonly SubtitleTranslationService _translator;
    private readonly RifeRuntimeManager _rifeManager;
    private readonly SubtitleAsrService _asr;

    public ObservableCollection<LibraryFolderViewModel> Folders { get; } = new();
    public ObservableCollection<HiddenFolderViewModel> HiddenFolders { get; } = new();
    public ObservableCollection<ShortcutItemViewModel> Shortcuts { get; } = new();
    public ObservableCollection<string> ShortcutCategories { get; } = new();
    private readonly List<ShortcutItemViewModel> _allShortcuts = new();

    public sealed class HiddenFolderViewModel
    {
        public int LibraryId { get; init; }
        public string Path { get; init; } = string.Empty;
        public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));
    }

    public bool HasNvidiaGpu => GpuInfo.HasNvidiaGpu();
    public string GpuSummary => GpuInfo.GetAdapterSummary();
    public bool InterpolationEngineAvailable => true;
    public string InterpolationEngineName => "DirectML RIFE & GPU 极速光流";
    public bool RifeAvailable => _rifeManager.GetStatus().IsReadyForDirectMlRife || _rifeManager.GetStatus().IsReadyForOpticalFlow;
    public string RifeEngineName => "DirectML RIFE & D3D12 光流零拷贝";

    [ObservableProperty]
    private int decodeModeIndex;

    [ObservableProperty]
    private bool upscaleEnabled;

    [ObservableProperty]
    private bool hdrEnabled;

    [ObservableProperty]
    private int interpolationLevel;

    [ObservableProperty]
    private int rifeModelIndex;

    [ObservableProperty]
    private int rifeTargetModeIndex;

    [ObservableProperty]
    private bool rifeFp16 = true;

    [ObservableProperty]
    private string rifeStatusSummary = string.Empty;

    [ObservableProperty]
    private bool isRifeConfiguring;

    [ObservableProperty]
    private double rifeConfigProgress;

    [ObservableProperty]
    private string rifeConfigStatus = string.Empty;

    [ObservableProperty]
    private bool compatibilityMode;

    [ObservableProperty]
    private bool showHiddenFolders;

    [ObservableProperty]
    private int skipBackwardSeconds = 10;

    [ObservableProperty]
    private int skipForwardSeconds = 10;

    [ObservableProperty]
    private bool autoPlayNext = true;

    [ObservableProperty]
    private string themeSkin = "light_pure";

    [ObservableProperty]
    private bool enableSubtitleWordLookup = true;

    [ObservableProperty]
    private bool subtitleLookupAutoPause = true;

    [ObservableProperty]
    private int subtitleFontSize = 44;

    [ObservableProperty]
    private bool enableSubtitleTranslation;

    [ObservableProperty]
    private string subtitleTranslationModel = SubtitleLlmCatalog.DefaultModelId;

    [ObservableProperty]
    private string subtitleTranslationStatus = string.Empty;

    [ObservableProperty]
    private bool enableSubtitleAsr;

    [ObservableProperty]
    private string subtitleAsrModel = WhisperAsrCatalog.DefaultModelId;

    [ObservableProperty]
    private string subtitleAsrStatus = string.Empty;

    [ObservableProperty]
    private string jellyfinServerUrl = string.Empty;

    [ObservableProperty]
    private string jellyfinUserName = string.Empty;

    [ObservableProperty]
    private string jellyfinPassword = string.Empty;

    [ObservableProperty]
    private bool jellyfinIgnoreCert;

    [ObservableProperty]
    private string jellyfinStatus = "未连接";

    [ObservableProperty]
    private bool jellyfinBusy;

    [ObservableProperty]
    private string selectedShortcutCategory = "全部";

    [ObservableProperty]
    private string shortcutSearchText = string.Empty;

    [ObservableProperty]
    private string shortcutConflictMessage = string.Empty;

    [ObservableProperty]
    private int selectedNavIndex = 0;

    public event Action? AddFolderRequested;

    public bool JellyfinConnected => _jellyfin.IsConnected;

    public SettingsViewModel(MediaLibraryService library, PlaybackManager playback, SettingsStore settingsStore, JellyfinClient jellyfin, DispatcherQueue dispatcher, SubtitleTranslationService translator, RifeRuntimeManager rifeManager, SubtitleAsrService asr)
    {
        _library = library;
        _playback = playback;
        _settingsStore = settingsStore;
        _jellyfin = jellyfin;
        _dispatcher = dispatcher;
        _translator = translator;
        _rifeManager = rifeManager;
        _asr = asr;
        _translator.StatusChanged += () => _dispatcher.TryEnqueue(() =>
            SubtitleTranslationStatus = _translator.Status);
        _asr.StatusChanged += () => _dispatcher.TryEnqueue(() =>
            SubtitleAsrStatus = _asr.Status);

        var settings = settingsStore.Load();
        DecodeModeIndex = settings.DecodeMode switch
        {
            "nvdec" => 1,
            "d3d11va" => 2,
            "software" => 3,
            _ => 0
        };
        CompatibilityMode = settings.CompatibilityMode;
        UpscaleEnabled = HasNvidiaGpu && settings.UpscaleEnabled;
        HdrEnabled = HasNvidiaGpu && settings.HdrEnabled;
        InterpolationLevel = Math.Clamp(settings.InterpolationLevel, 0, 4);
        RifeModelIndex = settings.RifeModel switch
        {
            "rife-v4.25-lite" => 1,
            "rife-v4.6" => 2,
            _ => 0
        };
        RifeTargetModeIndex = settings.RifeTargetMode switch
        {
            "120" => 1,
            "144" => 2,
            "2x" => 3,
            "display" => 4,
            _ => 0
        };
        RifeFp16 = settings.RifeFp16;
        RefreshRifeStatus();
        ShowHiddenFolders = settings.ShowHiddenFolders;
        SkipBackwardSeconds = settings.SkipBackwardSeconds > 0 ? settings.SkipBackwardSeconds : 10;
        SkipForwardSeconds = settings.SkipForwardSeconds > 0 ? settings.SkipForwardSeconds : 10;
        AutoPlayNext = settings.AutoPlayNext;
        ThemeSkin = string.IsNullOrEmpty(settings.ThemeSkin) ? "light_pure" : settings.ThemeSkin;
        EnableSubtitleWordLookup = settings.EnableSubtitleWordLookup;
        SubtitleLookupAutoPause = settings.SubtitleLookupAutoPause;
        SubtitleFontSize = settings.SubtitleFontSize > 0 ? settings.SubtitleFontSize : 44;
        EnableSubtitleTranslation = settings.EnableSubtitleTranslation;
        SubtitleTranslationModel = string.IsNullOrWhiteSpace(settings.SubtitleTranslationModel)
            ? SubtitleLlmCatalog.DefaultModelId
            : settings.SubtitleTranslationModel;
        SubtitleTranslationStatus = _translator.DescribeAvailability(SubtitleTranslationModel);
        EnableSubtitleAsr = settings.EnableSubtitleAsr;
        SubtitleAsrModel = string.IsNullOrWhiteSpace(settings.SubtitleAsrModel)
            ? WhisperAsrCatalog.DefaultModelId
            : settings.SubtitleAsrModel;
        SubtitleAsrStatus = _asr.DescribeAvailability(SubtitleAsrModel);
        JellyfinServerUrl = settings.JellyfinServerUrl;
        JellyfinUserName = settings.JellyfinUserName;
        JellyfinIgnoreCert = settings.JellyfinIgnoreCertificateErrors;
        JellyfinStatus = _jellyfin.IsConnected
            ? $"已连接：{_jellyfin.UserName} @ {_jellyfin.ServerUrl}"
            : "未连接";

        _playback.Pipeline.DecodeMode = ToHwDecMode(DecodeModeIndex);
        _playback.Pipeline.UpscaleEnabled = UpscaleEnabled;
        _playback.Pipeline.HdrEnabled = HdrEnabled;
        _playback.Pipeline.Interpolation = (QQPlayer.Playback.InterpolationLevel)InterpolationLevel;

        InitShortcuts();
    }

    public void SyncEnhanceFromPlayer(bool upscale, bool hdr, int interpolation, int decodeModeIndex, string rifeTargetMode)
    {
        UpscaleEnabled = upscale;
        HdrEnabled = hdr;
        InterpolationLevel = Math.Clamp(interpolation, 0, 4);
        DecodeModeIndex = Math.Clamp(decodeModeIndex, 0, 3);
        CompatibilityMode = DecodeModeIndex == 3;
        RifeTargetModeIndex = rifeTargetMode switch
        {
            "120" => 1,
            "144" => 2,
            "2x" => 3,
            "display" => 4,
            _ => 0
        };
    }

    private void InitShortcuts()
    {
        ShortcutCategories.Clear();
        ShortcutCategories.Add("全部");
        var cats = ShortcutManager.Instance.Definitions
            .Select(d => d.Category)
            .Distinct();
        foreach (var c in cats)
            ShortcutCategories.Add(c);

        _allShortcuts.Clear();
        foreach (var def in ShortcutManager.Instance.Definitions)
        {
            var item = new ShortcutItemViewModel
            {
                Action = def.Action,
                Category = def.Category,
                DisplayName = def.DisplayName,
                Description = def.Description,
                DefaultDisplay = def.AllDefaultsDisplay,
                GestureDisplay = ShortcutManager.Instance.GetAllGesturesDisplay(def.Action),
                IsModified = ShortcutManager.Instance.IsModifiedFromDefault(def.Action)
            };
            _allShortcuts.Add(item);
        }

        FilterShortcuts();
    }

    partial void OnSelectedShortcutCategoryChanged(string value) => FilterShortcuts();
    partial void OnShortcutSearchTextChanged(string value) => FilterShortcuts();

    public void FilterShortcuts()
    {
        var category = SelectedShortcutCategory;
        var search = ShortcutSearchText?.Trim() ?? string.Empty;

        var filtered = _allShortcuts.AsEnumerable();
        if (!string.IsNullOrEmpty(category) && category != "全部")
        {
            filtered = filtered.Where(s => s.Category == category);
        }
        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(s =>
                s.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                s.Description.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                s.GestureDisplay.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        Shortcuts.Clear();
        foreach (var item in filtered)
        {
            Shortcuts.Add(item);
        }
    }

    public void UpdateShortcut(ShortcutAction action, ShortcutGesture gesture)
    {
        // Conflict detection
        var conflict = ShortcutManager.Instance.FindConflictingAction(gesture, action);
        if (conflict.HasValue)
        {
            var conflictDef = ShortcutManager.Instance.Definitions.FirstOrDefault(d => d.Action == conflict.Value);
            var conflictName = conflictDef?.DisplayName ?? conflict.Value.ToString();
            ShortcutConflictMessage = $"⚠️ 快捷键「{gesture}」原已被「{conflictName}」占用，已自动重新分配。";
            // Clear the conflicting action
            ShortcutManager.Instance.SetPrimaryGesture(conflict.Value, new ShortcutGesture("None"));
            var conflictVm = _allShortcuts.FirstOrDefault(s => s.Action == conflict.Value);
            if (conflictVm is not null)
            {
                conflictVm.GestureDisplay = "无";
                conflictVm.IsModified = ShortcutManager.Instance.IsModifiedFromDefault(conflict.Value);
            }
        }
        else
        {
            ShortcutConflictMessage = string.Empty;
        }

        ShortcutManager.Instance.SetPrimaryGesture(action, gesture);
        SaveCustomShortcuts();

        var vm = _allShortcuts.FirstOrDefault(s => s.Action == action);
        if (vm is not null)
        {
            vm.GestureDisplay = ShortcutManager.Instance.GetAllGesturesDisplay(action);
            vm.IsModified = ShortcutManager.Instance.IsModifiedFromDefault(action);
            vm.IsRecording = false;
        }
    }

    public void ResetShortcut(ShortcutAction action)
    {
        ShortcutConflictMessage = string.Empty;
        ShortcutManager.Instance.ResetAction(action);
        SaveCustomShortcuts();

        var vm = _allShortcuts.FirstOrDefault(s => s.Action == action);
        if (vm is not null)
        {
            vm.GestureDisplay = ShortcutManager.Instance.GetAllGesturesDisplay(action);
            vm.IsModified = ShortcutManager.Instance.IsModifiedFromDefault(action);
            vm.IsRecording = false;
        }
    }

    public void ResetAllShortcuts()
    {
        ShortcutConflictMessage = string.Empty;
        ShortcutManager.Instance.ResetToDefaults();
        SaveCustomShortcuts();

        foreach (var vm in _allShortcuts)
        {
            vm.GestureDisplay = ShortcutManager.Instance.GetAllGesturesDisplay(vm.Action);
            vm.IsModified = false;
            vm.IsRecording = false;
        }
    }

    private void SaveCustomShortcuts()
    {
        var map = ShortcutManager.Instance.SaveToCustomMap();
        var s = _settingsStore.Load();
        s.CustomShortcuts = map;
        _settingsStore.Save(s);
    }

    private bool _loadingFolders;

    public async Task LoadAsync()
    {
        var folders = await _library.GetAllFoldersAsync();
        var hidden = await _library.GetHiddenFoldersAsync();
        void Apply()
        {
            _loadingFolders = true;
            Folders.Clear();
            foreach (var f in folders)
            {
                var vm = new LibraryFolderViewModel
                {
                    Id = f.Id,
                    LibraryId = f.LibraryId,
                    Path = f.Path,
                    LibraryName = f.Library?.Name ?? string.Empty,
                    Recursive = f.Recursive,
                    IsActive = f.IsActive
                };
                vm.PropertyChanged += OnFolderPropertyChanged;
                Folders.Add(vm);
            }
            HiddenFolders.Clear();
            foreach (var h in hidden)
                HiddenFolders.Add(new HiddenFolderViewModel { LibraryId = h.LibraryId, Path = h.Path });
            _loadingFolders = false;
        }
        if (_dispatcher.HasThreadAccess) Apply();
        else _dispatcher.TryEnqueue(Apply);
    }

    private void OnFolderPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_loadingFolders || sender is not LibraryFolderViewModel folder) return;
        if (e.PropertyName == nameof(LibraryFolderViewModel.Recursive))
            _ = SetFolderRecursiveAsync(folder, folder.Recursive);
        else if (e.PropertyName == nameof(LibraryFolderViewModel.IsActive))
            _ = SetFolderActiveAsync(folder, folder.IsActive);
    }

    public void RequestAddFolder() => AddFolderRequested?.Invoke();

    public async Task<AddFolderResult> AddFolderAsync(string path, bool recursive = true, bool absorbOverlappingDescendants = false)
    {
        var libraryId = MainWindow.Instance?.CurrentLibraryId ?? 0;
        if (libraryId == 0)
        {
            var libraries = await _library.GetLibrariesAsync();
            libraryId = libraries.FirstOrDefault()?.Id ?? 0;
        }
        if (libraryId == 0) return AddFolderResult.Fail("未选择媒体库");
        var result = await _library.TryAddFolderAsync(libraryId, path, recursive, absorbOverlappingDescendants);
        if (result.Folder is not null)
            await _library.RescanFolderAsync(result.Folder.Id);
        await LoadAsync();
        return result;
    }

    public async Task RemoveFolderAsync(LibraryFolderViewModel folder)
    {
        await _library.RemoveFolderAsync(folder.Id);
        await LoadAsync();
    }

    public async Task<List<(int Id, string Name)>> GetOtherLibrariesAsync(int sourceLibraryId)
    {
        var libraries = await _library.GetLibrariesAsync();
        return libraries
            .Where(l => l.Id != sourceLibraryId)
            .Select(l => (l.Id, l.Name))
            .ToList();
    }

    public async Task<string?> MoveFolderToLibraryAsync(LibraryFolderViewModel folder, int targetLibraryId)
    {
        var error = await _library.MoveRootFolderToLibraryAsync(folder.Id, targetLibraryId);
        if (error is null) await LoadAsync();
        return error;
    }

    public async Task SetFolderRecursiveAsync(LibraryFolderViewModel folder, bool recursive)
    {
        await _library.SetFolderRecursiveAsync(folder.Id, recursive);
        // Re-scan with the new recursion scope.
        await _library.RescanFolderAsync(folder.Id);
    }

    public async Task SetFolderActiveAsync(LibraryFolderViewModel folder, bool active)
    {
        await _library.SetFolderActiveAsync(folder.Id, active);
    }

    /// <summary>Persists settings and applies live changes to the pipeline.</summary>
    public void Save()
    {
        var settings = _settingsStore.Load();
        settings.DecodeMode = DecodeModeIndex switch
        {
            0 => "auto",
            1 => "nvdec",
            2 => "d3d11va",
            _ => "software"
        };
        settings.CompatibilityMode = CompatibilityMode;
        settings.UpscaleEnabled = UpscaleEnabled;
        settings.HdrEnabled = HdrEnabled;
        settings.InterpolationLevel = InterpolationLevel;
        settings.RifeModel = RifeModelIndex switch
        {
            1 => "rife-v4.25-lite",
            2 => "rife-v4.6",
            _ => "rife-v4.26"
        };
        settings.RifeTargetMode = RifeTargetModeIndex switch
        {
            1 => "120",
            2 => "144",
            3 => "2x",
            4 => "display",
            _ => "60"
        };
        settings.RifeFp16 = RifeFp16;
        settings.SkipBackwardSeconds = SkipBackwardSeconds > 0 ? SkipBackwardSeconds : 10;
        settings.SkipForwardSeconds = SkipForwardSeconds > 0 ? SkipForwardSeconds : 10;
        settings.AutoPlayNext = AutoPlayNext;
        settings.ThemeSkin = ThemeSkin;
        settings.EnableSubtitleWordLookup = EnableSubtitleWordLookup;
        settings.SubtitleLookupAutoPause = SubtitleLookupAutoPause;
        settings.SubtitleFontSize = SubtitleFontSize > 0 ? SubtitleFontSize : 44;
        settings.EnableSubtitleTranslation = EnableSubtitleTranslation;
        settings.SubtitleTranslationModel = string.IsNullOrWhiteSpace(SubtitleTranslationModel)
            ? SubtitleLlmCatalog.DefaultModelId
            : SubtitleTranslationModel;
        settings.EnableSubtitleAsr = EnableSubtitleAsr;
        settings.SubtitleAsrModel = string.IsNullOrWhiteSpace(SubtitleAsrModel)
            ? WhisperAsrCatalog.DefaultModelId
            : SubtitleAsrModel;
        _settingsStore.Save(settings);

        _rifeManager.SyncFromSettings();
        RefreshRifeStatus();
        ThemeManager.ApplySkin(ThemeSkin);

        try
        {
            App.Services.Resolve<PlayerViewModel>()?.RefreshSkipSettings();
            App.Services.Resolve<PlayerViewModel>()?.RefreshSubtitleSettings();
        }
        catch { }

        RefreshTranslationStatus();
        RefreshAsrStatus();

        try
        {
            App.Services.Resolve<PlayerViewModel>()
                ?.SyncEnhanceFromSettings(UpscaleEnabled, HdrEnabled, InterpolationLevel, DecodeModeIndex, settings.RifeTargetMode);
        }
        catch { }

        _playback.Pipeline.DecodeMode = ToHwDecMode(DecodeModeIndex);
        _playback.Pipeline.UpscaleEnabled = UpscaleEnabled;
        _playback.Pipeline.HdrEnabled = HdrEnabled;
        _playback.Pipeline.Interpolation = (InterpolationLevel)InterpolationLevel;
        _playback.Pipeline.RifeEngine.Model = settings.RifeModel;
        _playback.Pipeline.RifeEngine.TargetMode = settings.RifeTargetMode;
        _playback.Pipeline.RifeEngine.UseFp16 = settings.RifeFp16;
        _playback.Pipeline.ApplyAll();
    }

    public void SelectSkin(string skinId)
    {
        ThemeSkin = skinId;
        Save();
    }

    public async Task<string?> ConnectJellyfinAsync()
    {
        JellyfinBusy = true;
        try
        {
            var err = await _jellyfin.ConnectAsync(JellyfinServerUrl, JellyfinUserName, JellyfinPassword, JellyfinIgnoreCert);
            if (err is null)
            {
                JellyfinPassword = string.Empty;
                JellyfinStatus = $"已连接：{_jellyfin.UserName} @ {_jellyfin.ServerUrl}";
                if (MainWindow.Instance is { } win)
                    await win.RefreshLibraryMenuAsync();
            }
            else
            {
                JellyfinStatus = err;
            }
            return err;
        }
        finally
        {
            JellyfinBusy = false;
        }
    }

    public async Task DisconnectJellyfinAsync()
    {
        _jellyfin.Disconnect();
        JellyfinStatus = "未连接";
        if (MainWindow.Instance is { } win)
            await win.RefreshLibraryMenuAsync();
    }

    public async Task UnhideFolderAsync(HiddenFolderViewModel folder)
    {
        await _library.UnhideFolderAsync(folder.LibraryId, folder.Path);
        await LoadAsync();
    }

    public void RefreshTranslationStatus()
    {
        SubtitleTranslationStatus = EnableSubtitleTranslation
            ? _translator.Status is "未启用" or ""
                ? _translator.DescribeAvailability(SubtitleTranslationModel)
                : _translator.Status
            : _translator.DescribeAvailability(SubtitleTranslationModel);
    }

    public void RefreshAsrStatus()
    {
        SubtitleAsrStatus = string.IsNullOrWhiteSpace(_asr.Status) || _asr.Status is "未启用"
            ? _asr.DescribeAvailability(SubtitleAsrModel)
            : _asr.Status;
    }

    public void RefreshRifeStatus()
    {
        var status = _rifeManager.GetStatus();
        if (status.IsReadyForDirectMlRife)
        {
            var file = string.IsNullOrEmpty(status.ResolvedModelPath) ? status.ActiveModelName : Path.GetFileName(status.ResolvedModelPath);
            RifeStatusSummary = $"✅ DirectML RIFE AI 零拷贝已就绪（{file}）与 GPU 极速光流可用 · 显卡：{status.GpuName}";
        }
        else
        {
            RifeStatusSummary = $"⚡ GPU 极速光流已就绪（免模型）；如需 RIFE AI 模型可点击右侧一键下载 ONNX（约 22MB）· 显卡：{status.GpuName}";
        }
    }

    public async Task ConfigureRifeRuntimeAsync()
    {
        if (IsRifeConfiguring) return;
        IsRifeConfiguring = true;
        RifeConfigProgress = 0;
        RifeConfigStatus = "正在初始化环境…";

        var progress = new Progress<(double Progress, string Status)>(p =>
        {
            _dispatcher.TryEnqueue(() =>
            {
                RifeConfigProgress = p.Progress * 100;
                RifeConfigStatus = p.Status;
            });
        });

        try
        {
            await _rifeManager.InstallRuntimeAsync(progress);
            RefreshRifeStatus();
        }
        finally
        {
            IsRifeConfiguring = false;
        }
    }

    public void OpenRifeFolder()
    {
        var dir = Path.Combine(_rifeManager.Engine.GetPrimaryRuntimeDirectory(), "models", "rife");
        Directory.CreateDirectory(dir);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = dir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    public void OpenModelsFolder()
    {
        var dir = SubtitleLlmCatalog.ExpectedFolder(SubtitleTranslationModel);
        Directory.CreateDirectory(dir);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = dir,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static HwDecMode ToHwDecMode(int index) => index switch
    {
        0 => HwDecMode.Auto,
        1 => HwDecMode.Nvdec,
        2 => HwDecMode.D3d11Va,
        _ => HwDecMode.Software
    };
}
