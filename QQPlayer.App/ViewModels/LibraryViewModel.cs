using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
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
    public double ProgressFraction { get; }
    public bool Completed { get; }

    [ObservableProperty]
    private string? thumbnailPath;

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
        ProgressFraction = item.ProgressFraction;
        Completed = item.Completed;
    }

    /// <summary>Updates only the thumbnail (avoids rebuilding the grid item).</summary>
    public void UpdateThumbnail(string? path) => ThumbnailPath = path;
}

/// <summary>A browsable directory: full path + display name (last segment).</summary>
public sealed record DirectoryEntry(string FullPath, string Name);

/// <summary>Library page state: directory browsing, poster grid/list switch, item clicks.</summary>
public partial class LibraryViewModel : ObservableObject
{
    private readonly MediaLibraryService _library;
    private readonly DispatcherQueue _dispatcher;

    public ObservableCollection<LibraryItemViewModel> Items { get; } = new();
    public ObservableCollection<DirectoryEntry> SubDirectories { get; } = new();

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

    public event Action<LibraryItemViewModel>? PlayRequested;
    public event Action? AddFolderRequested;

    public LibraryViewModel(MediaLibraryService library, DispatcherQueue dispatcher)
    {
        _library = library;
        _dispatcher = dispatcher;

        _library.LibraryChanged += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (CurrentLibraryId != 0) _ = LoadCurrentDirectoryAsync();
        });
        _library.ScanProgress += (done, total, current) => _dispatcher.TryEnqueue(() =>
            ScanStatus = string.IsNullOrEmpty(current) ? string.Empty : $"正在扫描… {done}/{total}");
    }
    public void ResetForLibrary(int libraryId)
    {
        if (CurrentLibraryId != libraryId)
        {
            CurrentLibraryId = libraryId;
            CurrentDirectory = string.Empty;
        }
    }

    private int _loadVersion;

    /// <summary>Loads sub-directories and files for the current directory (or root).</summary>
    public async Task LoadCurrentDirectoryAsync()
    {
        var version = ++_loadVersion;
        var dir = CurrentDirectory;
        var libId = CurrentLibraryId;
        List<string> subDirs;
        List<LibraryItem> items;

        string? breadcrumb;
        bool canGoUp;
        if (string.IsNullOrEmpty(dir))
        {
            // Root: show the current library's folders as directories, no files.
            var folders = await _library.GetFoldersAsync(libId);
            subDirs = folders.Where(f => f.IsActive).Select(f => f.Path).ToList();
            items = new List<LibraryItem>();
            breadcrumb = "媒体库";
            canGoUp = false;
        }
        else
        {
            subDirs = Directory.Exists(dir)
                ? Directory.EnumerateDirectories(dir).OrderBy(x => x).ToList()
                : new List<string>();
            items = await _library.GetLibraryItemsInDirectoryAsync(dir);
            breadcrumb = dir;
            canGoUp = true;
        }

        _dispatcher.TryEnqueue(() =>
        {
            if (version != _loadVersion) return; // a newer load superseded this one

            SubDirectories.Clear();
            foreach (var d in subDirs)
                SubDirectories.Add(new DirectoryEntry(d, System.IO.Path.GetFileName(d.TrimEnd('\\', '/'))));

            // Update breadcrumb after folders so the view's visibility check sees the
            // populated SubDirectories collection.
            Breadcrumb = breadcrumb;
            CanGoUp = canGoUp;

            var incoming = items.ToDictionary(i => i.MediaId);
            for (var i = Items.Count - 1; i >= 0; i--)
                if (!incoming.ContainsKey(Items[i].MediaId)) Items.RemoveAt(i);
            foreach (var vm in Items)
                if (incoming.TryGetValue(vm.MediaId, out var fresh)) vm.UpdateThumbnail(fresh.ThumbnailPath);
            var existing = Items.Select(x => x.MediaId).ToHashSet();
            foreach (var item in items)
                if (!existing.Contains(item.MediaId)) Items.Add(new LibraryItemViewModel(item));

            IsEmpty = Items.Count == 0 && SubDirectories.Count == 0;
        });
    }

    public async Task NavigateToAsync(string directory)
    {
        CurrentDirectory = directory;
        await LoadCurrentDirectoryAsync();
    }

    public async Task NavigateUpAsync()
    {
        if (string.IsNullOrEmpty(CurrentDirectory)) return;
        // Never browse above the folders added to this library: if the current
        // directory is one of the library's root folders, go back to the root list.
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
}
