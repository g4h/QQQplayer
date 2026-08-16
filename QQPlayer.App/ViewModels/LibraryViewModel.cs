using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using QQPlayer.Core.Services;
using QQPlayer.Playback;

namespace QQPlayer.App.ViewModels;

public partial class LibraryItemViewModel : ObservableObject
{
    public int MediaId { get; }
    public string Path { get; }
    public string FileName { get; }
    public string Title { get; }
    public string Ext { get; }
    public double? Duration { get; }
    public string DurationText { get; }

    [ObservableProperty]
    private string? thumbnailPath;

    [ObservableProperty]
    private double progressFraction;

    [ObservableProperty]
    private bool completed;

    [ObservableProperty]
    private bool isPlaying;

    public LibraryItemViewModel(LibraryItem item)
    {
        MediaId = item.MediaId;
        Path = item.Path;
        FileName = item.FileName;
        Title = item.Title;
        Ext = item.Ext;
        Duration = item.Duration;
        DurationText = item.DurationText;
        thumbnailPath = item.ThumbnailPath;
        progressFraction = item.ProgressFraction;
        completed = item.Completed;
    }

    public void UpdateFrom(LibraryItem item)
    {
        ThumbnailPath = item.ThumbnailPath;
        ProgressFraction = item.ProgressFraction;
        Completed = item.Completed;
    }
}

/// <summary>A browsable directory: full path + display name (last segment).</summary>
public sealed record DirectoryEntry(string FullPath, string Name, bool IsHidden = false)
{
    public double TileOpacity => IsHidden ? 0.45 : 1;
}

/// <summary>Clickable breadcrumb segment. Empty Path = library root.</summary>
public sealed record BreadcrumbSegment(string Title, string Path);

/// <summary>Library page state: directory browsing, poster grid/list switch, item clicks.</summary>
public partial class LibraryViewModel : ObservableObject
{
    private readonly MediaLibraryService _library;
    private readonly PlaybackManager _playback;
    private readonly SettingsStore _settingsStore;
    private readonly DispatcherQueue _dispatcher;
    private CancellationTokenSource? _searchCts;
    private int _playingMediaId;

    public ObservableCollection<LibraryItemViewModel> Items { get; } = new();
    public ObservableCollection<LibraryItemViewModel> ContinueWatching { get; } = new();
    public ObservableCollection<DirectoryEntry> SubDirectories { get; } = new();
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = new();

    /// <summary>Empty string = root level (library folders); otherwise the directory being browsed.</summary>
    public string CurrentDirectory { get; private set; } = string.Empty;

    /// <summary>The library whose folders/files are being browsed.</summary>
    public int CurrentLibraryId { get; set; }

    [ObservableProperty]
    private string breadcrumb = "媒体库";

    [ObservableProperty]
    private bool canGoUp;

    [ObservableProperty]
    private bool isGridView = true;

    [ObservableProperty]
    private bool isEmpty;

    [ObservableProperty]
    private bool isScanning;

    [ObservableProperty]
    private string scanStatus = string.Empty;

    [ObservableProperty]
    private string searchText = string.Empty;

    [ObservableProperty]
    private bool isSearching;

    [ObservableProperty]
    private bool showContinueWatching;

    public event Action<LibraryItemViewModel>? PlayRequested;
    public event Action? AddFolderRequested;
    public event Action? OpenFileRequested;
    public event Action? ContentUpdated;

    public LibraryViewModel(MediaLibraryService library, PlaybackManager playback, SettingsStore settingsStore, DispatcherQueue dispatcher)
    {
        _library = library;
        _playback = playback;
        _settingsStore = settingsStore;
        _dispatcher = dispatcher;

        _library.LibraryChanged += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (CurrentLibraryId != 0) _ = LoadCurrentDirectoryAsync();
        });
        _library.ScanProgress += (done, total, current) => _dispatcher.TryEnqueue(() =>
            ScanStatus = string.IsNullOrEmpty(current) ? string.Empty : $"正在扫描… {done}/{total}");

        _playback.MediaLoaded += (media, _) => _dispatcher.TryEnqueue(() => SetPlaying(media.Id));
        _playback.PlaybackEnded += (_, _) => _dispatcher.TryEnqueue(() => SetPlaying(0));
    }

    public void ResetForLibrary(int libraryId)
    {
        if (CurrentLibraryId != libraryId)
        {
            CurrentLibraryId = libraryId;
            CurrentDirectory = string.Empty;
            SearchText = string.Empty;
        }
    }

    private int _loadVersion;

    /// <summary>Loads sub-directories and files for the current directory (or root).</summary>
    public async Task LoadCurrentDirectoryAsync()
    {
        try
        {
            await LoadCurrentDirectoryCoreAsync();
        }
        catch (Exception)
        {
            ApplyOnUi(() =>
            {
                IsEmpty = Items.Count == 0 && SubDirectories.Count == 0;
                ContentUpdated?.Invoke();
            });
        }
    }

    private async Task LoadCurrentDirectoryCoreAsync()
    {
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            await SearchAsync(SearchText);
            return;
        }

        var version = ++_loadVersion;
        var dir = CurrentDirectory;
        var libId = CurrentLibraryId;
        HashSet<string> hidden;
        try
        {
            hidden = await _library.GetHiddenPathsAsync(libId);
        }
        catch
        {
            hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        var showHidden = _settingsStore.Load().ShowHiddenFolders;
        List<(string Path, bool Hidden)> subDirs;
        List<LibraryItem> items;
        List<LibraryItem> continueWatching = new();

        List<BreadcrumbSegment> crumbs;
        bool canGoUp;
        if (string.IsNullOrEmpty(dir))
        {
            var folders = await _library.GetFoldersAsync(libId);
            subDirs = folders.Where(f => f.IsActive)
                .Select(f => (f.Path, Hidden: MediaLibraryService.IsHiddenPath(f.Path, hidden)))
                .Where(x => showHidden || !x.Hidden)
                .ToList();
            items = new List<LibraryItem>();
            continueWatching = (await _library.GetContinueWatchingAsync(libId))
                .Where(i => showHidden || !MediaLibraryService.IsHiddenPath(i.Path, hidden))
                .ToList();
            crumbs = new List<BreadcrumbSegment> { new("媒体库", string.Empty) };
            canGoUp = false;
        }
        else
        {
            subDirs = SafeEnumerateDirectories(dir)
                .Select(p => (Path: p, Hidden: MediaLibraryService.IsHiddenPath(p, hidden)))
                .Where(x => showHidden || !x.Hidden)
                .ToList();
            items = (await _library.GetLibraryItemsInDirectoryAsync(dir, libId))
                .Where(i => showHidden || !MediaLibraryService.IsHiddenPath(i.Path, hidden))
                .ToList();
            crumbs = await BuildBreadcrumbsAsync(dir);
            canGoUp = true;
        }

        ApplyOnUi(() =>
        {
            if (version != _loadVersion) return;

            IsSearching = false;
            ApplyDirectories(subDirs);
            ApplyItems(Items, items);
            ApplyItems(ContinueWatching, continueWatching);
            ShowContinueWatching = continueWatching.Count > 0 && string.IsNullOrEmpty(dir);
            ApplyBreadcrumbs(crumbs);
            Breadcrumb = crumbs.Count == 1 ? "媒体库" : dir;
            CanGoUp = canGoUp;
            IsEmpty = Items.Count == 0 && SubDirectories.Count == 0 && !ShowContinueWatching;
            ApplyPlayingBadge();
            ContentUpdated?.Invoke();
        });
    }

    private async Task SearchAsync(string query)
    {
        var version = ++_loadVersion;
        var libId = CurrentLibraryId;
        var hidden = await _library.GetHiddenPathsAsync(libId);
        var showHidden = _settingsStore.Load().ShowHiddenFolders;
        var items = (await _library.SearchAsync(libId, query))
            .Where(i => showHidden || !MediaLibraryService.IsHiddenPath(i.Path, hidden))
            .ToList();
        ApplyOnUi(() =>
        {
            if (version != _loadVersion) return;
            IsSearching = true;
            SubDirectories.Clear();
            ContinueWatching.Clear();
            ShowContinueWatching = false;
            ApplyItems(Items, items);
            ApplyBreadcrumbs(new List<BreadcrumbSegment> { new("搜索结果", string.Empty) });
            Breadcrumb = $"搜索「{query}」";
            CanGoUp = !string.IsNullOrEmpty(CurrentDirectory);
            IsEmpty = Items.Count == 0;
            ApplyPlayingBadge();
            ContentUpdated?.Invoke();
        });
    }

    private void ApplyOnUi(Action apply)
    {
        if (_dispatcher.HasThreadAccess) apply();
        else _dispatcher.TryEnqueue(() => apply());
    }

    partial void OnSearchTextChanged(string value)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        _ = DebouncedReloadAsync(cts.Token);
    }

    private async Task DebouncedReloadAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(200, ct);
            await LoadCurrentDirectoryAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task NavigateToAsync(string directory)
    {
        CurrentDirectory = directory;
        SearchText = string.Empty;
        await LoadCurrentDirectoryAsync();
    }

    public async Task NavigateUpAsync()
    {
        if (string.IsNullOrEmpty(CurrentDirectory)) return;
        var rootFolders = (await _library.GetFoldersAsync(CurrentLibraryId)).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (rootFolders.Contains(CurrentDirectory))
        {
            CurrentDirectory = string.Empty;
        }
        else
        {
            var parent = System.IO.Path.GetDirectoryName(CurrentDirectory) ?? string.Empty;
            CurrentDirectory = parent;
        }
        SearchText = string.Empty;
        await LoadCurrentDirectoryAsync();
    }

    public async Task RescanAsync()
    {
        IsScanning = true;
        try
        {
            await _library.RescanLibraryAsync();
        }
        finally
        {
            IsScanning = false;
            ScanStatus = string.Empty;
        }
    }

    public void OnItemActivated(LibraryItemViewModel item) => PlayRequested?.Invoke(item);

    public void RequestAddFolder() => AddFolderRequested?.Invoke();

    public void RequestOpenFile() => OpenFileRequested?.Invoke();

    public async Task AddFolderAsync(int libraryId, string path, bool recursive = true)
    {
        var folder = await _library.AddFolderAsync(libraryId, path, recursive);
        if (folder is not null)
        {
            await _library.RescanFolderAsync(folder.Id);
        }
    }

    [RelayCommand]
    private void ToggleView() => IsGridView = !IsGridView;

    [RelayCommand]
    private Task Rescan() => RescanAsync();

    [RelayCommand]
    private void AddFolder() => RequestAddFolder();

    [RelayCommand]
    private void OpenFile() => RequestOpenFile();

    private void SetPlaying(int mediaId)
    {
        _playingMediaId = mediaId;
        ApplyPlayingBadge();
    }

    private void ApplyPlayingBadge()
    {
        foreach (var item in Items) item.IsPlaying = item.MediaId == _playingMediaId && _playingMediaId != 0;
        foreach (var item in ContinueWatching) item.IsPlaying = item.MediaId == _playingMediaId && _playingMediaId != 0;
    }

    private void ApplyItems(ObservableCollection<LibraryItemViewModel> target, List<LibraryItem> items)
    {
        var incoming = items.ToDictionary(i => i.MediaId);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!incoming.ContainsKey(target[i].MediaId)) target.RemoveAt(i);
        foreach (var vm in target)
            if (incoming.TryGetValue(vm.MediaId, out var fresh)) vm.UpdateFrom(fresh);
        var existing = target.Select(x => x.MediaId).ToHashSet();
        foreach (var item in items)
            if (!existing.Contains(item.MediaId)) target.Add(new LibraryItemViewModel(item));
    }

    private void ApplyDirectories(List<(string Path, bool Hidden)> subDirs)
    {
        SubDirectories.Clear();
        foreach (var d in subDirs)
            SubDirectories.Add(new DirectoryEntry(d.Path, System.IO.Path.GetFileName(d.Path.TrimEnd('\\', '/')), d.Hidden));
    }

    public async Task HideDirectoryAsync(string path)
    {
        if (string.IsNullOrEmpty(path) || CurrentLibraryId == 0) return;
        await _library.HideFolderAsync(CurrentLibraryId, path);
        await LoadCurrentDirectoryAsync();
    }

    public async Task UnhideDirectoryAsync(string path)
    {
        if (string.IsNullOrEmpty(path) || CurrentLibraryId == 0) return;
        await _library.UnhideFolderAsync(CurrentLibraryId, path);
        await LoadCurrentDirectoryAsync();
    }

    public async Task DeleteDirectoryAsync(string path)
    {
        if (string.IsNullOrEmpty(path) || CurrentLibraryId == 0) return;
        await _library.RemoveDirectoryFromLibraryAsync(CurrentLibraryId, path);
        if (CurrentDirectory.Equals(path, StringComparison.OrdinalIgnoreCase)
            || CurrentDirectory.StartsWith(path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            CurrentDirectory = string.Empty;
        }
        await LoadCurrentDirectoryAsync();
    }

    private void ApplyBreadcrumbs(List<BreadcrumbSegment> crumbs)
    {
        Breadcrumbs.Clear();
        foreach (var c in crumbs) Breadcrumbs.Add(c);
    }

    private async Task<List<BreadcrumbSegment>> BuildBreadcrumbsAsync(string dir)
    {
        var crumbs = new List<BreadcrumbSegment> { new("媒体库", string.Empty) };
        var folders = await _library.GetFoldersAsync(CurrentLibraryId);
        var roots = folders.Select(f => f.Path).OrderByDescending(p => p.Length).ToList();
        string? root = roots.FirstOrDefault(r => dir.Equals(r, StringComparison.OrdinalIgnoreCase)
            || dir.StartsWith(r.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

        var start = root ?? dir;
        var rootLabel = System.IO.Path.GetFileName(start.TrimEnd('\\', '/'));
        crumbs.Add(new BreadcrumbSegment(string.IsNullOrEmpty(rootLabel) ? start : rootLabel, start));
        if (!dir.Equals(start, StringComparison.OrdinalIgnoreCase))
        {
            var relative = dir[start.Length..].TrimStart('\\', '/');
            var acc = start;
            foreach (var part in relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                acc = System.IO.Path.Combine(acc, part);
                crumbs.Add(new BreadcrumbSegment(part, acc));
            }
        }
        return crumbs;
    }

    private static List<string> SafeEnumerateDirectories(string dir)
    {
        if (!Directory.Exists(dir)) return new List<string>();
        try
        {
            return Directory.EnumerateDirectories(dir).OrderBy(x => x).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new List<string>();
        }
    }
}
