using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using QQPlayer.App.Services;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;
using QQPlayer.Playback;
namespace QQPlayer.App.ViewModels;

public partial class LibraryFolderViewModel : ObservableObject
{
    public int Id { get; init; }
    public string Path { get; init; } = string.Empty;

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
    private readonly DispatcherQueue _dispatcher;

    public ObservableCollection<LibraryFolderViewModel> Folders { get; } = new();

    public bool HasNvidiaGpu => GpuInfo.HasNvidiaGpu();
    public string GpuSummary => GpuInfo.GetAdapterSummary();
    public bool InterpolationEngineAvailable => _playback.Pipeline.InterpolationEngine.IsAvailable;
    public string InterpolationEngineName => _playback.Pipeline.InterpolationEngine.Name;

    [ObservableProperty]
    private int decodeModeIndex;

    [ObservableProperty]
    private bool upscaleEnabled;

    [ObservableProperty]
    private int interpolationLevel;

    [ObservableProperty]
    private bool compatibilityMode;

    public event Action? AddFolderRequested;

    public SettingsViewModel(MediaLibraryService library, PlaybackManager playback,
        SettingsStore settingsStore, DispatcherQueue dispatcher)
    {
        _library = library;
        _playback = playback;
        _settingsStore = settingsStore;
        _dispatcher = dispatcher;

        var settings = settingsStore.Load();
        DecodeModeIndex = settings.DecodeMode switch
        {
            "auto" => 0,
            "nvdec" => 1,
            "d3d11va" => 2,
            _ => 3
        };
        CompatibilityMode = settings.CompatibilityMode;
        UpscaleEnabled = settings.UpscaleEnabled;
        InterpolationLevel = settings.InterpolationLevel;

        _playback.Pipeline.DecodeMode = ToHwDecMode(DecodeModeIndex);
        _playback.Pipeline.UpscaleEnabled = UpscaleEnabled;
        _playback.Pipeline.Interpolation = (InterpolationLevel)InterpolationLevel;
    }

    public async Task LoadAsync()
    {
        var folders = await _library.GetAllFoldersAsync();
        _dispatcher.TryEnqueue(() =>
        {
            Folders.Clear();
            foreach (var f in folders)
            {
                Folders.Add(new LibraryFolderViewModel
                {
                    Id = f.Id,
                    Path = f.Path,
                    Recursive = f.Recursive,
                    IsActive = f.IsActive
                });
            }
        });
    }

    public void RequestAddFolder() => AddFolderRequested?.Invoke();

    public async Task AddFolderAsync(string path, bool recursive = true)
    {
        await _library.AddFolderAsync(MainWindow.Instance?.CurrentLibraryId ?? 0, path, recursive);
        await LoadAsync();
    }

    public async Task RemoveFolderAsync(LibraryFolderViewModel folder)
    {
        await _library.RemoveFolderAsync(folder.Id);
        await LoadAsync();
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
        settings.InterpolationLevel = InterpolationLevel;
        _settingsStore.Save(settings);

        _playback.Pipeline.DecodeMode = ToHwDecMode(DecodeModeIndex);
        _playback.Pipeline.UpscaleEnabled = UpscaleEnabled;
        _playback.Pipeline.ApplyUpscale();
        _playback.Pipeline.Interpolation = (InterpolationLevel)InterpolationLevel;
        _playback.Pipeline.ApplyInterpolation();
    }

    private static HwDecMode ToHwDecMode(int index) => index switch
    {
        0 => HwDecMode.Auto,
        1 => HwDecMode.Nvdec,
        2 => HwDecMode.D3d11Va,
        _ => HwDecMode.Software
    };
}
