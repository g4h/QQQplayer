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

    public ObservableCollection<LibraryFolderViewModel> Folders { get; } = new();
    public ObservableCollection<HiddenFolderViewModel> HiddenFolders { get; } = new();

    public sealed class HiddenFolderViewModel
    {
        public int LibraryId { get; init; }
        public string Path { get; init; } = string.Empty;
        public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));
    }

    public bool HasNvidiaGpu => GpuInfo.HasNvidiaGpu();
    public string GpuSummary => GpuInfo.GetAdapterSummary();
    public bool InterpolationEngineAvailable => true;
    public string InterpolationEngineName => "mpv 运动插帧";
    public bool RifeAvailable => _rifeManager.GetStatus().IsReadyForTensorRt || _rifeManager.GetStatus().IsReadyForNvof;
    public string RifeEngineName => "NVIDIA TensorRT RIFE & NVOF";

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
    private string jellyfinServerUrl = string.Empty;

    [ObservableProperty]
    private string jellyfinUserName = string.Empty;

    [ObservableProperty]
    private string jellyfinPassword = string.Empty;

    [ObservableProperty]
    private bool jellyfinIgnoreCert = true;

    [ObservableProperty]
    private string jellyfinStatus = "未连接";

    [ObservableProperty]
    private bool jellyfinBusy;

    public event Action? AddFolderRequested;

    public bool JellyfinConnected => _jellyfin.IsConnected;

    public SettingsViewModel(MediaLibraryService library, PlaybackManager playback, SettingsStore settingsStore, JellyfinClient jellyfin, DispatcherQueue dispatcher, SubtitleTranslationService translator, RifeRuntimeManager rifeManager)
    {
        _library = library;
        _playback = playback;
        _settingsStore = settingsStore;
        _jellyfin = jellyfin;
        _dispatcher = dispatcher;
        _translator = translator;
        _rifeManager = rifeManager;
        _translator.StatusChanged += () => _dispatcher.TryEnqueue(() =>
            SubtitleTranslationStatus = _translator.Status);

        var settings = settingsStore.Load();
        DecodeModeIndex = settings.DecodeMode switch
        {
            "nvdec" => 1,
            "d3d11va" => 2,
            "software" => 3,
            _ => 0
        };
        CompatibilityMode = settings.CompatibilityMode;
        UpscaleEnabled = settings.UpscaleEnabled;
        HdrEnabled = settings.HdrEnabled;
        InterpolationLevel = settings.InterpolationLevel;
        RifeModelIndex = settings.RifeModel == "rife-v4.14" ? 1 : 0;
        RifeTargetModeIndex = settings.RifeTargetMode switch
        {
            "120" => 1,
            "144" => 2,
            "2x" => 3,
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
        JellyfinServerUrl = settings.JellyfinServerUrl;
        JellyfinUserName = settings.JellyfinUserName;
        JellyfinIgnoreCert = settings.JellyfinIgnoreCertificateErrors;
        JellyfinStatus = _jellyfin.IsConnected
            ? $"已连接：{_jellyfin.UserName} @ {_jellyfin.ServerUrl}"
            : "未连接";

        _playback.Pipeline.DecodeMode = ToHwDecMode(DecodeModeIndex);
        _playback.Pipeline.UpscaleEnabled = UpscaleEnabled;
        _playback.Pipeline.HdrEnabled = HdrEnabled;
        _playback.Pipeline.Interpolation = (InterpolationLevel)InterpolationLevel;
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

    public async Task AddFolderAsync(string path, bool recursive = true)
    {
        var libraryId = MainWindow.Instance?.CurrentLibraryId ?? 0;
        if (libraryId == 0)
        {
            var libraries = await _library.GetLibrariesAsync();
            libraryId = libraries.FirstOrDefault()?.Id ?? 0;
        }
        if (libraryId == 0) return;
        await _library.AddFolderAsync(libraryId, path, recursive);
        await LoadAsync();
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
        settings.RifeModel = RifeModelIndex == 1 ? "rife-v4.14" : "rife-v4.6";
        settings.RifeTargetMode = RifeTargetModeIndex switch
        {
            1 => "120",
            2 => "144",
            3 => "2x",
            _ => "60"
        };
        settings.RifeFp16 = RifeFp16;
        _settingsStore.Save(settings);

        _rifeManager.SyncFromSettings();
        RefreshRifeStatus();
        ThemeManager.ApplySkin(ThemeSkin);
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
        _settingsStore.Save(settings);

        ThemeManager.ApplySkin(ThemeSkin);

        try
        {
            App.Services.Resolve<PlayerViewModel>()?.RefreshSkipSettings();
            App.Services.Resolve<PlayerViewModel>()?.RefreshSubtitleSettings();
        }
        catch { }

        RefreshTranslationStatus();

        try
        {
            App.Services.Resolve<PlayerViewModel>()
                ?.SyncEnhanceFromSettings(UpscaleEnabled, HdrEnabled, InterpolationLevel);
        }
        catch { }

        _playback.Pipeline.DecodeMode = ToHwDecMode(DecodeModeIndex);
        _playback.Pipeline.UpscaleEnabled = UpscaleEnabled;
        _playback.Pipeline.HdrEnabled = HdrEnabled;
        _playback.Pipeline.Interpolation = (InterpolationLevel)InterpolationLevel;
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

    public void RefreshRifeStatus()
    {
        var status = _rifeManager.GetStatus();
        if (!status.IsNvidiaGpuDetected)
        {
            RifeStatusSummary = "未检测到 NVIDIA 独立显卡（TensorRT 与 NVOF 需 NVIDIA GPU）";
            return;
        }

        if (status.IsReadyForTensorRt && status.IsReadyForNvof)
        {
            RifeStatusSummary = $"环境就绪（已就绪 TensorRT RIFE [{_settingsStore.Load().RifeModel}] 与 NVOF 硬件光流加速）";
        }
        else if (status.IsReadyForTensorRt)
        {
            RifeStatusSummary = $"TensorRT RIFE 已就绪（模型：{_settingsStore.Load().RifeModel}）";
        }
        else if (status.IsReadyForNvof)
        {
            RifeStatusSummary = "NVIDIA NVOF 硬件光流已就绪";
        }
        else
        {
            RifeStatusSummary = "TensorRT RIFE 未就绪：需要 VapourSynth + vstrt/vsmlrt 插件 + .onnx/.engine 模型。vs-rife（ncnn）不能当 TensorRT 用。";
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
        var dir = _rifeManager.Engine.GetPrimaryRuntimeDirectory();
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
