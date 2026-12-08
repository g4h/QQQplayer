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
    public string Source { get; }
    public string? ExternalId { get; }
    public bool IsJellyfin => Source == "jellyfin";
    public string PlayKey => Source == "jellyfin" && !string.IsNullOrEmpty(ExternalId)
        ? "jf:" + ExternalId
        : "local:" + MediaId;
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
        Source = item.Source;
        ExternalId = item.ExternalId;
        Duration = item.Duration;
        DurationText = item.DurationText;
        thumbnailPath = item.ThumbnailPath;
        progressFraction = item.ProgressFraction;
        completed = item.Completed;

        var upper = $"{FileName} {Path}".ToUpperInvariant();
        QualityTag = ComputeQualityTag(upper);
        QualityVisibility = string.IsNullOrEmpty(QualityTag)
            ? Microsoft.UI.Xaml.Visibility.Collapsed
            : Microsoft.UI.Xaml.Visibility.Visible;
        HdrTag = ComputeHdrTag(upper);
        CodecTag = ComputeCodecTag(Ext, upper);
    }

    public double CompletedOpacity => Completed ? 1 : 0;
    public double UnwatchedOpacity => Completed ? 0 : 1;

    public string QualityTag { get; }
    public Microsoft.UI.Xaml.Visibility QualityVisibility { get; }
    public string HdrTag { get; }
    public string CodecTag { get; }

    private static string ComputeQualityTag(string upper)
    {
        if (upper.Contains("4K") || upper.Contains("2160P") || upper.Contains("UHD")) return "4K UHD";
        if (upper.Contains("1080P") || upper.Contains("FHD")) return "1080P";
        if (upper.Contains("720P") || upper.Contains("HD")) return "720P";
        return string.Empty;
    }

    private static string ComputeHdrTag(string upper)
    {
        if (upper.Contains("DV") || upper.Contains("DOVI") || upper.Contains("DOLBY VISION")) return "DV";
        if (upper.Contains("HDR10+") || upper.Contains("HDR10PLUS")) return "HDR10+";
        if (upper.Contains("HDR") || upper.Contains("HDR10")) return "HDR";
        return string.Empty;
    }

    private static string ComputeCodecTag(string ext, string upper)
    {
        if (string.Equals(ext, ".swf", StringComparison.OrdinalIgnoreCase)) return "Flash";
        if (upper.Contains("AV1")) return "AV1";
        if (upper.Contains("HEVC") || upper.Contains("H265") || upper.Contains("X265") || upper.Contains("H.265")) return "HEVC";
        if (upper.Contains("H264") || upper.Contains("X264") || upper.Contains("AVC") || upper.Contains("H.264")) return "AVC";
        return string.Empty;
    }

    public string RemainingText
    {
        get
        {
            if (Duration > 0 && ProgressFraction > 0.01 && ProgressFraction < 0.95)
            {
                var remainingSecs = (1.0 - ProgressFraction) * Duration.Value;
                var t = TimeSpan.FromSeconds(remainingSecs);
                return t.TotalHours >= 1 ? $"剩 {(int)t.TotalHours}h{t.Minutes:00}m" : $"剩 {t.Minutes}m";
            }
            return string.Empty;
        }
    }

    public bool IsSwf => string.Equals(Ext, ".swf", StringComparison.OrdinalIgnoreCase);

    public string ItemIconGlyph => IsSwf ? "\uE945" : "\uE8B7";

    public Microsoft.UI.Xaml.Visibility RemainingVisibility => string.IsNullOrEmpty(RemainingText)
        ? Microsoft.UI.Xaml.Visibility.Collapsed
        : Microsoft.UI.Xaml.Visibility.Visible;

    public void UpdateFrom(LibraryItem item)
    {
        ThumbnailPath = item.ThumbnailPath;
        ProgressFraction = item.ProgressFraction;
        Completed = item.Completed;
    }

    partial void OnCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(CompletedOpacity));
        OnPropertyChanged(nameof(UnwatchedOpacity));
    }
}

/// <summary>A browsable directory: full path + display name (last segment).</summary>
public sealed record DirectoryEntry(string FullPath, string Name, bool IsHidden = false, bool IsPlayed = false, int ItemCount = 0, bool IsFavorite = false)
{
    public double TileOpacity => IsHidden ? 0.45 : 1;
    public double PlayedOpacity => IsPlayed ? 1 : 0;
    public string CountText => ItemCount > 0 ? $"{ItemCount} 个视频" : "文件夹";
    public Microsoft.UI.Xaml.Visibility FavoriteVisibility => IsFavorite ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
}

/// <summary>Clickable breadcrumb segment. Empty Path = library root.</summary>
public sealed record BreadcrumbSegment(string Title, string Path);

/// <summary>Library page state: directory browsing, poster grid/list switch, item clicks.</summary>
public partial class LibraryViewModel : ObservableObject
{
    private readonly MediaLibraryService _library;
    private readonly PlaybackManager _playback;
    private readonly SettingsStore _settingsStore;
    private readonly QQPlayer.Core.Jellyfin.JellyfinClient _jellyfin;
    private readonly DispatcherQueue _dispatcher;
    private CancellationTokenSource? _searchCts;
    private string _playingKey = string.Empty;

    public ObservableCollection<LibraryItemViewModel> Items { get; } = new();
    public ObservableCollection<LibraryItemViewModel> ContinueWatching { get; } = new();
    public ObservableCollection<DirectoryEntry> SubDirectories { get; } = new();
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = new();
    public HashSet<string> FavoritePaths { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Empty string = root level (library folders); otherwise the directory being browsed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAtLibraryRoot))]
    private string currentDirectory = string.Empty;

    /// <summary>The library whose folders/files are being browsed.</summary>
    public int CurrentLibraryId { get; set; }

    /// <summary>Non-empty when browsing a Jellyfin view (item id of the view or folder).</summary>
    public string? JellyfinRootId { get; private set; }
    public string? JellyfinParentId { get; private set; }
    public string JellyfinRootName { get; private set; } = "Jellyfin";
    public bool IsJellyfin => !string.IsNullOrEmpty(JellyfinRootId);

    [ObservableProperty]
    private string breadcrumb = "媒体库";

    [ObservableProperty]
    private bool canGoUp;

    [ObservableProperty]
    private bool isGridView = true;

    [ObservableProperty]
    private bool isEmpty;

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private bool hasError;

    [ObservableProperty]
    private string errorMessage = string.Empty;

    [ObservableProperty]
    private bool isScanning;

    [ObservableProperty]
    private string scanStatus = string.Empty;

    [ObservableProperty]
    private int scanDone;

    [ObservableProperty]
    private int scanTotal;

    [ObservableProperty]
    private string scanCurrentFile = string.Empty;

    [ObservableProperty]
    private string searchText = string.Empty;

    [ObservableProperty]
    private bool isSearching;

    [ObservableProperty]
    private bool showContinueWatching;

    public string StatsSummary
    {
        get
        {
            var total = Items.Count;
            var unwatched = Items.Count(i => !i.Completed);
            if (total == 0) return SubDirectories.Count > 0 ? $"{SubDirectories.Count} 个文件夹" : string.Empty;
            return $"{total} 部视频 · {unwatched} 部未看";
        }
    }

    public event Action<LibraryItemViewModel>? PlayRequested;
    public event Action? AddFolderRequested;
    public event Action? OpenFileRequested;
    public event Action? ContentUpdated;

    public LibraryViewModel(MediaLibraryService library, PlaybackManager playback, SettingsStore settingsStore,
        QQPlayer.Core.Jellyfin.JellyfinClient jellyfin, DispatcherQueue dispatcher)
    {
        _library = library;
        _playback = playback;
        _settingsStore = settingsStore;
        _jellyfin = jellyfin;
        _dispatcher = dispatcher;

        _library.LibraryChanged += (_, _) => _dispatcher.TryEnqueue(() =>
        {
            if (!IsJellyfin && CurrentLibraryId != 0) _ = LoadCurrentDirectoryAsync();
        });
        _library.ScanProgress += (done, total, current) => _dispatcher.TryEnqueue(() =>
        {
            if (total <= 0) return;
            ScanDone = done;
            ScanTotal = total;
            ScanCurrentFile = System.IO.Path.GetFileName(current);
            if (done < total)
            {
                IsScanning = true;
                ScanStatus = $"正在分析媒体文件… 已扫描 {done} / 共 {total} 个文件";
            }
            else
            {
                IsScanning = false;
                ScanCurrentFile = string.Empty;
                ScanStatus = string.Empty;
            }
        });

        _playback.MediaLoaded += (media, start) => _dispatcher.TryEnqueue(() =>
        {
            var key = _playback.CurrentProgressKey;
            if (media.Id > 0) SetPlaying(media.Id.ToString());
            else if (!string.IsNullOrEmpty(key)) SetPlaying("jf:" + key);
            else SetPlaying(string.Empty);
        });
        _playback.PlaybackEnded += (endedMedia, reason) => _dispatcher.TryEnqueue(() =>
        {
            SetPlaying(string.Empty);
            if (reason == PlaybackEndedReason.Completed && endedMedia is not null)
            {
                if (!string.IsNullOrEmpty(endedMedia.ExternalId))
                    _completedKeys.Add("jf:" + endedMedia.ExternalId);
                if (endedMedia.Id > 0)
                    _completedKeys.Add("local:" + endedMedia.Id);

                var match = Items.FirstOrDefault(i =>
                    (!string.IsNullOrEmpty(endedMedia.ExternalId) && string.Equals(i.ExternalId, endedMedia.ExternalId, StringComparison.OrdinalIgnoreCase)) ||
                    (endedMedia.Id > 0 && i.MediaId == endedMedia.Id) ||
                    (!string.IsNullOrEmpty(endedMedia.Path) && string.Equals(i.Path, endedMedia.Path, StringComparison.OrdinalIgnoreCase)));
                if (match is not null)
                {
                    match.Completed = true;
                    match.ProgressFraction = 1.0;
                }
                var cw = ContinueWatching.FirstOrDefault(i =>
                    (!string.IsNullOrEmpty(endedMedia.ExternalId) && string.Equals(i.ExternalId, endedMedia.ExternalId, StringComparison.OrdinalIgnoreCase)) ||
                    (endedMedia.Id > 0 && i.MediaId == endedMedia.Id) ||
                    (!string.IsNullOrEmpty(endedMedia.Path) && string.Equals(i.Path, endedMedia.Path, StringComparison.OrdinalIgnoreCase)));
                if (cw is not null)
                {
                    ContinueWatching.Remove(cw);
                    ShowContinueWatching = ContinueWatching.Count > 0;
                }
                OnPropertyChanged(nameof(StatsSummary));
            }
            _ = LoadCurrentDirectoryAsync();
        });
    }

    private readonly HashSet<string> _completedKeys = new(StringComparer.Ordinal);
    private readonly List<BreadcrumbSegment> _jellyfinBreadcrumbs = new();

    public void ResetForLibrary(int libraryId, string initialDirectory = "")
    {
        if (CurrentLibraryId != libraryId || IsJellyfin || CurrentDirectory != initialDirectory)
        {
            CurrentLibraryId = libraryId;
            JellyfinRootId = null;
            JellyfinParentId = null;
            _jellyfinBreadcrumbs.Clear();
            CurrentDirectory = initialDirectory;
            SearchText = string.Empty;
        }
    }

    public void ResetForJellyfin(string viewId, string viewName)
    {
        if (JellyfinRootId != viewId)
        {
            JellyfinRootId = viewId;
            JellyfinParentId = viewId;
            JellyfinRootName = viewName;
            _jellyfinBreadcrumbs.Clear();
            CurrentLibraryId = 0;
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
        catch (Exception ex)
        {
            ApplyOnUi(() =>
            {
                HasError = true;
                ErrorMessage = $"加载媒体库失败：{ex.Message}";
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

        if (IsJellyfin)
        {
            await LoadJellyfinAsync();
            return;
        }

        var version = ++_loadVersion;
        var dir = CurrentDirectory;
        var libId = CurrentLibraryId;
        HashSet<string> hidden;
        try
        {
            hidden = await _library.GetHiddenPathsAsync(libId);
            FavoritePaths = await _library.GetFavoritePathsAsync(libId);
        }
        catch
        {
            hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            FavoritePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        var showHidden = _settingsStore.Load().ShowHiddenFolders;
        var withMedia = await _library.GetDirectoriesContainingMediaAsync(libId);
        List<(string Path, bool Hidden, bool Played)> subDirs;
        List<LibraryItem> items;
        List<LibraryItem> continueWatching = new();

        List<BreadcrumbSegment> crumbs;
        bool canGoUp;
        if (string.IsNullOrEmpty(dir))
        {
            var folders = await _library.GetFoldersAsync(libId);
            // Root folders the user added should always be visible, even before the
            // first scan finishes or when they currently contain no indexed videos.
            subDirs = folders.Where(f => f.IsActive)
                .Select(f => (f.Path, Hidden: MediaLibraryService.IsHiddenPath(f.Path, hidden), Played: false))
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
            subDirs = (await Task.Run(() => SafeEnumerateDirectories(dir), CancellationToken.None))
                .Select(p => (Path: p, Hidden: MediaLibraryService.IsHiddenPath(p, hidden), Played: false))
                .Where(x => showHidden || !x.Hidden)
                .Where(x => MediaLibraryService.FolderHasIndexedMedia(x.Path, withMedia))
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
            HasError = false;
            ErrorMessage = string.Empty;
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

    private async Task LoadJellyfinAsync()
    {
        var version = ++_loadVersion;
        var parent = JellyfinParentId ?? JellyfinRootId ?? string.Empty;
        List<(string Path, bool Hidden, bool Played)> subDirs = new();
        List<LibraryItem> items = new();
        List<LibraryItem> continueWatching = new();
        var rootPath = "jf:" + (JellyfinRootId ?? string.Empty) + "|" + JellyfinRootName;
        if (string.Equals(parent, JellyfinRootId, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(parent))
        {
            _jellyfinBreadcrumbs.Clear();
            _jellyfinBreadcrumbs.Add(new BreadcrumbSegment(JellyfinRootName, rootPath));
        }
        else if (!string.IsNullOrEmpty(CurrentDirectory) && CurrentDirectory.StartsWith("jf:", StringComparison.Ordinal))
        {
            var rest = CurrentDirectory[3..];
            var bar = rest.IndexOf('|');
            var dirId = bar >= 0 ? rest[..bar] : rest;
            var dirName = bar >= 0 ? rest[(bar + 1)..] : rest;
            var existingIndex = _jellyfinBreadcrumbs.FindIndex(c =>
                c.Path == CurrentDirectory || c.Path.StartsWith("jf:" + dirId + "|", StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                _jellyfinBreadcrumbs.RemoveRange(existingIndex + 1, _jellyfinBreadcrumbs.Count - (existingIndex + 1));
            }
            else
            {
                if (_jellyfinBreadcrumbs.Count == 0)
                    _jellyfinBreadcrumbs.Add(new BreadcrumbSegment(JellyfinRootName, rootPath));
                _jellyfinBreadcrumbs.Add(new BreadcrumbSegment(dirName, CurrentDirectory));
            }
        }
        var crumbs = new List<BreadcrumbSegment>(_jellyfinBreadcrumbs);
        var canGoUp = crumbs.Count > 1 || !string.Equals(parent, JellyfinRootId, StringComparison.OrdinalIgnoreCase);
        var currentTitle = crumbs.Count > 0 ? crumbs.Last().Title : JellyfinRootName;

        if (!_jellyfin.IsConnected)
        {
            ApplyOnUi(() =>
            {
                if (version != _loadVersion) return;
                ApplyDirectories(subDirs);
                ApplyItems(Items, items);
                ApplyItems(ContinueWatching, continueWatching);
                ShowContinueWatching = false;
                ApplyBreadcrumbs(crumbs);
                Breadcrumb = JellyfinRootName + "（未连接）";
                CanGoUp = false;
                IsEmpty = false;
                HasError = true;
                ErrorMessage = "Jellyfin 未连接或未配置，请在设置中配置服务器";
                IsLoading = false;
                ContentUpdated?.Invoke();
            });
            return;
        }

        ApplyOnUi(() =>
        {
            if (version != _loadVersion) return;
            IsLoading = true;
            HasError = false;
            ErrorMessage = string.Empty;
        });

        string? error = null;
        try
        {
            var children = await _jellyfin.GetChildrenAsync(parent);
            var playable = new List<QQPlayer.Core.Jellyfin.JellyfinItem>();
            foreach (var child in children)
            {
                var folderish = child.IsFolder || child.Type is "Series" or "Season" or "BoxSet" or "Folder"
                    or "CollectionFolder" or "Playlist" or "ManualPlaylistsFolder";
                if (folderish)
                    subDirs.Add(("jf:" + child.Id + "|" + child.Name, false, child.UserData?.IsFolderWatched ?? false));
                else
                    playable.Add(child);
            }
            items = playable.Select(ToJellyfinLibraryItem).ToList();

            if (string.Equals(parent, JellyfinRootId, StringComparison.OrdinalIgnoreCase))
            {
                var resume = await _jellyfin.GetResumeAsync(JellyfinRootId);
                continueWatching = resume.Select(ToJellyfinLibraryItem).ToList();
            }
        }
        catch (HttpRequestException ex)
        {
            error = $"无法连接到 Jellyfin 服务器: {ex.Message}";
        }
        catch (System.Text.Json.JsonException)
        {
            error = "Jellyfin 服务器返回了无法解析的响应";
        }
        catch (Exception ex)
        {
            error = $"加载 Jellyfin 媒体失败: {ex.Message}";
        }

        ApplyOnUi(() =>
        {
            if (version != _loadVersion) return;
            IsLoading = false;
            IsSearching = false;
            if (!string.IsNullOrEmpty(error))
            {
                HasError = true;
                ErrorMessage = error;
                IsEmpty = false;
            }
            else
            {
                HasError = false;
                ErrorMessage = string.Empty;
                ApplyDirectories(subDirs);
                ApplyItems(Items, items);
                ApplyItems(ContinueWatching, continueWatching);
                ShowContinueWatching = continueWatching.Count > 0;
                ApplyBreadcrumbs(crumbs);
                Breadcrumb = currentTitle;
                CanGoUp = canGoUp;
                IsEmpty = Items.Count == 0 && SubDirectories.Count == 0 && !ShowContinueWatching;
                ApplyPlayingBadge();
            }
            ContentUpdated?.Invoke();
        });
    }

    private LibraryItem ToJellyfinLibraryItem(QQPlayer.Core.Jellyfin.JellyfinItem child)
    {
        var dur = child.DurationSeconds;
        var played = child.UserData?.IsItemWatched ?? false;
        var pos = (child.UserData?.PlaybackPositionTicks ?? 0) / 10_000_000.0;
        var fraction = played
            ? 1
            : child.UserData?.PlayedPercentage is { } pct
                ? Math.Clamp(pct / 100.0, 0, 1)
                : QQPlayer.Core.Policies.ResumePolicy.GetProgressFraction(pos, dur ?? 0);
        var imagePath = child.HasPrimaryImage
            ? _jellyfin.GetImageUrl(child.Id, 400, child.PrimaryImageTag)
            : null;
        return new LibraryItem(
            0, _jellyfin.GetStreamUrl(child.Id), child.Name, child.Name, ".jellyfin",
            dur, null, null, fraction, played, imagePath,
            QQPlayer.Core.Jellyfin.JellyfinClient.SourceName, child.Id);
    }

    private async Task SearchAsync(string query)
    {
        var version = ++_loadVersion;
        List<LibraryItem> items;
        if (IsJellyfin && _jellyfin.IsConnected)
        {
            try
            {
                var results = (await _jellyfin.SearchAsync(query, JellyfinRootId))
                    .Where(i => i.IsPlayable);
                items = results.Select(ToJellyfinLibraryItem).ToList();
            }
            catch { items = new List<LibraryItem>(); }
        }
        else
        {
            var libId = CurrentLibraryId;
            var hidden = await _library.GetHiddenPathsAsync(libId);
            var showHidden = _settingsStore.Load().ShowHiddenFolders;
            items = (await _library.SearchAsync(libId, query))
                .Where(i => showHidden || !MediaLibraryService.IsHiddenPath(i.Path, hidden))
                .ToList();
        }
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
            CanGoUp = true;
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
        if (directory.StartsWith("jf:", StringComparison.Ordinal))
        {
            var rest = directory[3..];
            var bar = rest.IndexOf('|');
            JellyfinParentId = bar >= 0 ? rest[..bar] : rest;
            CurrentDirectory = directory;
            SearchText = string.Empty;
            await LoadCurrentDirectoryAsync();
            return;
        }
        CurrentDirectory = directory;
        SearchText = string.Empty;
        await LoadCurrentDirectoryAsync();
    }

    public async Task NavigateUpAsync()
    {
        if (IsSearching)
        {
            SearchText = string.Empty;
            await LoadCurrentDirectoryAsync();
            return;
        }

        if (IsJellyfin)
        {
            if (Breadcrumbs.Count > 1)
            {
                var target = Breadcrumbs[Breadcrumbs.Count - 2];
                await NavigateToAsync(target.Path);
                return;
            }
            JellyfinParentId = JellyfinRootId;
            CurrentDirectory = string.Empty;
            SearchText = string.Empty;
            await LoadCurrentDirectoryAsync();
            return;
        }

        if (string.IsNullOrEmpty(CurrentDirectory)) return;

        if (Breadcrumbs.Count > 1)
        {
            var target = Breadcrumbs[Breadcrumbs.Count - 2];
            await NavigateToAsync(target.Path);
            return;
        }

        var rootFolders = (await _library.GetFoldersAsync(CurrentLibraryId))
            .Select(f => f.Path.TrimEnd('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normCurrent = CurrentDirectory.TrimEnd('\\', '/');

        if (rootFolders.Contains(normCurrent))
        {
            CurrentDirectory = string.Empty;
        }
        else
        {
            var parent = System.IO.Path.GetDirectoryName(normCurrent) ?? string.Empty;
            CurrentDirectory = parent;
        }
        SearchText = string.Empty;
        await LoadCurrentDirectoryAsync();
    }

    /// <summary>
    /// Rescans the current directory subtree if inside a subfolder;
    /// otherwise performs a full library rescan at library root.
    /// </summary>
    public async Task RescanAsync()
    {
        if (!IsJellyfin && CurrentLibraryId != 0 && !string.IsNullOrWhiteSpace(CurrentDirectory))
        {
            await RefreshDirectoryAsync(CurrentDirectory);
            return;
        }

        await RescanEntireLibraryAsync();
    }

    /// <summary>Performs a full rescan of all active folders in the media library.</summary>
    public async Task RescanEntireLibraryAsync()
    {
        IsScanning = true;
        ScanDone = 0;
        ScanTotal = 0;
        ScanCurrentFile = string.Empty;
        ScanStatus = "正在扫描媒体库…";
        try
        {
            await _library.RescanLibraryAsync();
            await LoadCurrentDirectoryAsync();
        }
        finally
        {
            IsScanning = false;
            ScanStatus = string.Empty;
            ScanCurrentFile = string.Empty;
        }
    }

    /// <summary>Refreshes only the given directory subtree; empty path falls back to a full rescan.</summary>
    public async Task RefreshDirectoryAsync(string? path)
    {
        if (IsJellyfin || CurrentLibraryId == 0 || string.IsNullOrWhiteSpace(path))
        {
            await RescanEntireLibraryAsync();
            return;
        }

        IsScanning = true;
        ScanDone = 0;
        ScanTotal = 0;
        ScanStatus = "正在刷新目录…";
        ScanCurrentFile = path;
        try
        {
            await _library.RescanDirectoryAsync(CurrentLibraryId, path);
            await LoadCurrentDirectoryAsync();
        }
        finally
        {
            IsScanning = false;
            ScanStatus = string.Empty;
            ScanCurrentFile = string.Empty;
        }
    }

    public void OnItemActivated(LibraryItemViewModel item) => PlayRequested?.Invoke(item);

    public void RequestAddFolder() => AddFolderRequested?.Invoke();

    public void RequestOpenFile() => OpenFileRequested?.Invoke();

    public async Task<AddFolderResult> AddFolderAsync(
        int libraryId, string path, bool recursive = true, bool absorbOverlappingDescendants = false)
    {
        try
        {
            var result = await _library.TryAddFolderAsync(libraryId, path, recursive, absorbOverlappingDescendants);
            if (result.Folder is null) return result;

            IsScanning = true;
            ScanDone = 0;
            ScanTotal = 0;
            ScanCurrentFile = string.Empty;
            ScanStatus = "正在扫描文件夹…";
            await LoadCurrentDirectoryAsync();
            await _library.RescanFolderAsync(result.Folder.Id);
            return result;
        }
        catch (Exception ex)
        {
            return AddFolderResult.Fail($"添加文件夹失败：{ex.Message}");
        }
        finally
        {
            IsScanning = false;
            ScanStatus = string.Empty;
            ScanCurrentFile = string.Empty;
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

    private void SetPlaying(string key)
    {
        _playingKey = key;
        ApplyPlayingBadge();
    }

    private void ApplyPlayingBadge()
    {
        foreach (var item in Items) item.IsPlaying = item.PlayKey == _playingKey;
        foreach (var item in ContinueWatching) item.IsPlaying = item.PlayKey == _playingKey;
    }

    private static string ItemKey(LibraryItem item) =>
        item.Source == "jellyfin" && !string.IsNullOrEmpty(item.ExternalId)
            ? "jf:" + item.ExternalId
            : "local:" + item.MediaId;

    private void ApplyItems(ObservableCollection<LibraryItemViewModel> target, List<LibraryItem> items)
    {
        var incoming = new Dictionary<string, LibraryItem>(StringComparer.Ordinal);
        foreach (var item in items)
            incoming[ItemKey(item)] = item;
        for (var i = target.Count - 1; i >= 0; i--)
            if (!incoming.ContainsKey(target[i].PlayKey)) target.RemoveAt(i);
        foreach (var vm in target)
        {
            if (incoming.TryGetValue(vm.PlayKey, out var fresh))
            {
                if (_completedKeys.Contains(vm.PlayKey) || (vm.Completed && !fresh.Completed))
                {
                    fresh = fresh with { Completed = true, ProgressFraction = 1.0 };
                }
                vm.UpdateFrom(fresh);
            }
        }
        var existing = target.Select(x => x.PlayKey).ToHashSet(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = ItemKey(item);
            if (!existing.Contains(key))
            {
                var finalItem = _completedKeys.Contains(key)
                    ? item with { Completed = true, ProgressFraction = 1.0 }
                    : item;
                target.Add(new LibraryItemViewModel(finalItem));
            }
        }
    }

    private void ApplyDirectories(List<(string Path, bool Hidden, bool Played)> subDirs)
    {
        var desired = new List<DirectoryEntry>(subDirs.Count);
        foreach (var d in subDirs)
        {
            var name = d.Path.StartsWith("jf:", StringComparison.Ordinal) && d.Path.Contains('|')
                ? d.Path[(d.Path.IndexOf('|') + 1)..]
                : System.IO.Path.GetFileName(d.Path.TrimEnd('\\', '/'));
            var isFav = FavoritePaths.Contains(d.Path);
            desired.Add(new DirectoryEntry(d.Path, name, d.Hidden, d.Played, 0, isFav));
        }

        if (desired.Count == SubDirectories.Count)
        {
            var same = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (SubDirectories[i] != desired[i])
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        var desiredPaths = desired.Select(x => x.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = SubDirectories.Count - 1; i >= 0; i--)
        {
            if (!desiredPaths.Contains(SubDirectories[i].FullPath))
                SubDirectories.RemoveAt(i);
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var want = desired[i];
            var existingIndex = -1;
            for (var j = 0; j < SubDirectories.Count; j++)
            {
                if (SubDirectories[j].FullPath.Equals(want.FullPath, StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                SubDirectories.Insert(Math.Min(i, SubDirectories.Count), want);
                continue;
            }

            if (existingIndex != i)
                SubDirectories.Move(existingIndex, i);
            if (SubDirectories[i] != want)
                SubDirectories[i] = want;
        }
    }

    public async Task<bool> ToggleFavoriteDirectoryAsync(string path, string name = "")
    {
        if (string.IsNullOrEmpty(path)) return false;
        var isFav = await _library.ToggleFavoriteFolderAsync(CurrentLibraryId, path, name);
        FavoritePaths = await _library.GetFavoritePathsAsync(CurrentLibraryId);
        await LoadCurrentDirectoryAsync();
        return isFav;
    }

    public bool IsDirectoryFavorited(string path) =>
        !string.IsNullOrEmpty(path) && FavoritePaths.Contains(path);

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

    public bool IsAtLibraryRoot => !IsJellyfin && string.IsNullOrEmpty(CurrentDirectory);

    public async Task<List<(int Id, string Name)>> GetOtherLibrariesAsync()
    {
        var libraries = await _library.GetLibrariesAsync();
        return libraries
            .Where(l => l.Id != CurrentLibraryId)
            .Select(l => (l.Id, l.Name))
            .ToList();
    }

    public async Task<string?> MoveRootFolderToLibraryAsync(string path, int targetLibraryId)
    {
        if (string.IsNullOrEmpty(path) || CurrentLibraryId == 0) return "只能迁移媒体库根目录";
        var folders = await _library.GetFoldersAsync(CurrentLibraryId);
        var folder = folders.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (folder is null) return "只能迁移媒体库根目录";
        var error = await _library.MoveRootFolderToLibraryAsync(folder.Id, targetLibraryId);
        if (error is null) await LoadCurrentDirectoryAsync();
        return error;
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

    public async Task DeleteDiskDirectoryAsync(string path)
    {
        if (string.IsNullOrEmpty(path) || CurrentLibraryId == 0) return;
        if (_playback.CurrentMedia != null &&
            (_playback.CurrentMedia.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
             _playback.CurrentMedia.Path.StartsWith(path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            await _playback.StopAsync();
        }
        await _library.DeleteDiskDirectoryAsync(CurrentLibraryId, path);
        if (CurrentDirectory.Equals(path, StringComparison.OrdinalIgnoreCase)
            || CurrentDirectory.StartsWith(path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            CurrentDirectory = string.Empty;
        }
        await LoadCurrentDirectoryAsync();
    }

    public async Task DeleteDiskFileAsync(LibraryItemViewModel item)
    {
        if (item is null || item.IsJellyfin || string.IsNullOrEmpty(item.Path)) return;
        if (_playback.CurrentMedia != null &&
            string.Equals(_playback.CurrentMedia.Path, item.Path, StringComparison.OrdinalIgnoreCase))
        {
            await _playback.StopAsync();
        }
        await _library.DeleteDiskFileAsync(item.Path);
        await LoadCurrentDirectoryAsync();
    }

    public async Task ToggleItemWatchedAsync(LibraryItemViewModel item)
    {
        if (item is null) return;
        var nextCompleted = !item.Completed;
        item.Completed = nextCompleted;
        if (nextCompleted)
        {
            item.ProgressFraction = 1.0;
            _completedKeys.Add(item.PlayKey);
        }
        else
        {
            item.ProgressFraction = 0.0;
            _completedKeys.Remove(item.PlayKey);
        }
        OnPropertyChanged(nameof(StatsSummary));

        if (item.IsJellyfin && !string.IsNullOrEmpty(item.ExternalId))
        {
            if (nextCompleted)
                await _jellyfin.MarkPlayedAsync(item.ExternalId);
            else
                await _jellyfin.MarkUnplayedAsync(item.ExternalId);
        }
        else if (item.MediaId > 0)
        {
            await _library.SetMediaCompletedAsync(item.MediaId, nextCompleted, item.Duration ?? 0);
        }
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
