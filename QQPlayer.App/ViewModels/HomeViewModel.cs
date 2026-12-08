using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using QQPlayer.Core.Jellyfin;
using QQPlayer.Core.Services;
using QQPlayer.Playback;

namespace QQPlayer.App.ViewModels;

public partial class LibraryCardViewModel : ObservableObject
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public int MediaCount { get; init; }
    public int FolderCount { get; init; }
    public double TotalDurationSeconds { get; init; }
    public bool IsJellyfin { get; init; }
    public string? JellyfinViewId { get; init; }
    public bool ShowOnHome { get; init; } = true;

    public string IconGlyph => GetIconForName(Name, IsJellyfin);

    public string SubText
    {
        get
        {
            if (IsJellyfin) return "Jellyfin 媒体库";
            var parts = new List<string>();
            parts.Add($"{MediaCount} 部影片");
            if (FolderCount > 0) parts.Add($"{FolderCount} 个文件夹");
            return string.Join(" · ", parts);
        }
    }

    public string DurationSummaryText
    {
        get
        {
            if (TotalDurationSeconds <= 0) return string.Empty;
            var t = TimeSpan.FromSeconds(TotalDurationSeconds);
            if (t.TotalHours >= 1) return $"总计 {(int)t.TotalHours} 小时";
            return $"总计 {t.Minutes} 分钟";
        }
    }

    public Microsoft.UI.Xaml.Visibility JellyfinIconVisibility => IsJellyfin
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility FontIconVisibility => !IsJellyfin
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    private static Microsoft.UI.Xaml.Media.Brush? s_jfBadgeBg;
    private static Microsoft.UI.Xaml.Media.Brush? s_defaultBadgeBg;
    private static Microsoft.UI.Xaml.Media.Brush? s_jfBadgeBorder;
    private static Microsoft.UI.Xaml.Media.Brush? s_defaultBadgeBorder;

    public Microsoft.UI.Xaml.Media.Brush BadgeBackground
    {
        get
        {
            if (IsJellyfin)
                return s_jfBadgeBg ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(30, 0, 164, 220));
            if (Application.Current?.Resources.TryGetValue("AccentSubtleBrush", out var b) == true && b is Microsoft.UI.Xaml.Media.Brush brush)
                return brush;
            return s_defaultBadgeBg ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(24, 99, 102, 241));
        }
    }

    public Microsoft.UI.Xaml.Media.Brush BadgeBorder
    {
        get
        {
            if (IsJellyfin)
                return s_jfBadgeBorder ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(60, 0, 164, 220));
            if (Application.Current?.Resources.TryGetValue("AccentSubtleBorderBrush", out var b) == true && b is Microsoft.UI.Xaml.Media.Brush brush)
                return brush;
            return s_defaultBadgeBorder ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(48, 99, 102, 241));
        }
    }

    public static string GetIconForName(string name, bool isJellyfin)
    {
        if (isJellyfin) return "\uE774"; // Globe/Network
        var lower = name.ToLowerInvariant();
        if (lower.Contains("电影") || lower.Contains("movie") || lower.Contains("film")) return "\uE8B8"; // Movie / Film
        if (lower.Contains("剧") || lower.Contains("tv") || lower.Contains("show") || lower.Contains("连续剧")) return "\uE7F4"; // TV
        if (lower.Contains("动") || lower.Contains("漫") || lower.Contains("anime")) return "\uE786"; // Animation / Slideshow
        if (lower.Contains("课") || lower.Contains("flash") || lower.Contains("swf") || lower.Contains("教程")) return "\uE945"; // Flash / Courseware
        if (lower.Contains("音") || lower.Contains("music") || lower.Contains("歌")) return "\uE8D6"; // Audio
        if (lower.Contains("记录") || lower.Contains("doc")) return "\uE8A5"; // Document
        return "\uE8B7"; // Default Library Folder
    }
}

public partial class LibraryContinueWatchingGroupViewModel : ObservableObject
{
    public int LibraryId { get; init; }
    public string LibraryName { get; init; } = string.Empty;
    public string IconGlyph => LibraryCardViewModel.GetIconForName(LibraryName, IsJellyfin);
    public bool IsJellyfin { get; init; }
    public string? JellyfinViewId { get; init; }

    public Microsoft.UI.Xaml.Visibility JellyfinIconVisibility => IsJellyfin
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility FontIconVisibility => !IsJellyfin
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility SingleRowVisibility => !IsJellyfin
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility TwoRowsVisibility => IsJellyfin
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    private static Microsoft.UI.Xaml.Media.Brush? s_jfGroupBadgeBg;
    private static Microsoft.UI.Xaml.Media.Brush? s_localGroupBadgeBg;

    public Microsoft.UI.Xaml.Media.Brush BadgeBackground => IsJellyfin
        ? (s_jfGroupBadgeBg ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(30, 0, 164, 220)))
        : (s_localGroupBadgeBg ??= new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(24, 99, 102, 241)));

    public ObservableCollection<LibraryItemViewModel> Items { get; } = new();

    [ObservableProperty]
    private bool hasItems;

    public void SetItems(IEnumerable<LibraryItemViewModel> items)
    {
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        HasItems = Items.Count > 0;
    }
}

public partial class FavoriteFolderCardViewModel : ObservableObject
{
    public int Id { get; init; }
    public int LibraryId { get; init; }
    public string LibraryName { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int MediaCount { get; init; }
    public DateTime FavoritedAt { get; init; }

    public string CountText => MediaCount > 0 ? $"{MediaCount} 部影片" : "文件夹";
    public string SubText => $"{LibraryName} · {CountText}";
}

/// <summary>
/// Dashboard / Home view model: Top library cards + bottom per-library continue watching rows.
/// </summary>
public partial class HomeViewModel : ObservableObject
{
    private readonly MediaLibraryService _library;
    private readonly PlaybackManager _playback;
    private readonly SettingsStore _settingsStore;
    private readonly JellyfinClient _jellyfin;
    private readonly DispatcherQueue _dispatcher;
    private CancellationTokenSource? _reloadCts;
    private int _loadRunning;
    private int _loadGeneration;

    public ObservableCollection<LibraryCardViewModel> Libraries { get; } = new();
    public ObservableCollection<FavoriteFolderCardViewModel> FavoriteFolders { get; } = new();
    public ObservableCollection<LibraryContinueWatchingGroupViewModel> ContinueWatchingGroups { get; } = new();

    [ObservableProperty]
    private int totalMediaCount;

    [ObservableProperty]
    private int totalLibraryCount;

    [ObservableProperty]
    private bool hasAnyContinueWatching;

    [ObservableProperty]
    private bool hasAnyLibraries;

    [ObservableProperty]
    private bool hasFavoriteFolders;

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private string statsSummary = string.Empty;

    public Microsoft.UI.Xaml.Visibility LoadingVisibility => IsLoading
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility EmptyStateVisibility => !HasAnyContinueWatching && !HasFavoriteFolders
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility FavoritesSectionVisibility => HasFavoriteFolders
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public string AppVersionText
    {
        get
        {
            var ver = typeof(App).Assembly.GetName().Version;
            return ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v2.0.0";
        }
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(LoadingVisibility));
    partial void OnHasAnyContinueWatchingChanged(bool value) => OnPropertyChanged(nameof(EmptyStateVisibility));
    partial void OnHasFavoriteFoldersChanged(bool value)
    {
        OnPropertyChanged(nameof(FavoritesSectionVisibility));
        OnPropertyChanged(nameof(EmptyStateVisibility));
    }

    public HomeViewModel(
        MediaLibraryService library,
        PlaybackManager playback,
        SettingsStore settingsStore,
        JellyfinClient jellyfin,
        DispatcherQueue dispatcher)
    {
        _library = library;
        _playback = playback;
        _settingsStore = settingsStore;
        _jellyfin = jellyfin;
        _dispatcher = dispatcher;

        _library.LibraryChanged += OnLibraryChanged;
        _playback.PlaybackEnded += (_, _) => _dispatcher.TryEnqueue(() => _ = RefreshContinueWatchingOnlyAsync());
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        _reloadCts?.Cancel();
        var cts = _reloadCts = new CancellationTokenSource();
        _dispatcher.TryEnqueue(async () =>
        {
            try { await Task.Delay(450, cts.Token); }
            catch (OperationCanceledException) { return; }
            await LoadAsync();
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

    public async Task LoadAsync()
    {
        if (Interlocked.Exchange(ref _loadRunning, 1) == 1) return;
        var generation = Interlocked.Increment(ref _loadGeneration);
        IsLoading = true;
        try
        {
            var summariesTask = _library.GetLibrarySummariesWithContinueWatchingAsync(continueWatchingTake: 10);
            var favSummariesTask = _library.GetFavoriteFolderSummariesAsync();
            await Task.WhenAll(summariesTask, favSummariesTask);
            var summaries = await summariesTask;
            var favSummaries = await favSummariesTask;

            var cardList = new List<LibraryCardViewModel>();
            var groupList = new List<LibraryContinueWatchingGroupViewModel>();
            var totalFiles = 0;

            foreach (var s in summaries)
            {
                totalFiles += s.MediaCount;
                cardList.Add(new LibraryCardViewModel
                {
                    Id = s.LibraryId,
                    Name = s.LibraryName,
                    MediaCount = s.MediaCount,
                    FolderCount = s.FolderCount,
                    TotalDurationSeconds = s.TotalDurationSeconds,
                    IsJellyfin = false,
                    ShowOnHome = s.ShowOnHome
                });

                if (s.ContinueWatching.Count > 0)
                {
                    var group = new LibraryContinueWatchingGroupViewModel
                    {
                        LibraryId = s.LibraryId,
                        LibraryName = s.LibraryName,
                        IsJellyfin = false
                    };
                    group.SetItems(s.ContinueWatching.Select(item => new LibraryItemViewModel(item)));
                    groupList.Add(group);
                }
            }

            if (_jellyfin.IsConnected && _jellyfin.TryGetCachedViews() is { } cachedViews)
            {
                foreach (var v in cachedViews)
                {
                    cardList.Add(new LibraryCardViewModel
                    {
                        Id = 0,
                        Name = v.Name,
                        IsJellyfin = true,
                        JellyfinViewId = v.Id
                    });
                }
            }

            ReplaceIfChanged(Libraries, cardList, (a, b) =>
                a.Id == b.Id && a.Name == b.Name && a.MediaCount == b.MediaCount && a.IsJellyfin == b.IsJellyfin);

            var favList = favSummaries.Select(f => new FavoriteFolderCardViewModel
            {
                Id = f.Id,
                LibraryId = f.LibraryId,
                LibraryName = f.LibraryName,
                Path = f.Path,
                Name = f.Name,
                MediaCount = f.MediaCount,
                FavoritedAt = f.FavoritedAt
            }).ToList();

            ReplaceIfChanged(FavoriteFolders, favList, (a, b) =>
                a.Id == b.Id && a.Path == b.Path && a.MediaCount == b.MediaCount);

            ReplaceContinueWatching(groupList);

            TotalLibraryCount = cardList.Count;
            TotalMediaCount = totalFiles;
            HasAnyLibraries = cardList.Count > 0;
            HasFavoriteFolders = FavoriteFolders.Count > 0;
            HasAnyContinueWatching = groupList.Count > 0;

            StatsSummary = TotalLibraryCount > 0
                ? $"{TotalLibraryCount} 个媒体库 · {TotalMediaCount} 部影片"
                : "尚未添加媒体库";

            if (_jellyfin.IsConnected)
                _ = LoadJellyfinOverlayAsync(generation);
        }
        finally
        {
            IsLoading = false;
            Interlocked.Exchange(ref _loadRunning, 0);
        }
    }

    private async Task LoadJellyfinOverlayAsync(int generation)
    {
        try
        {
            var viewsTask = _jellyfin.GetViewsAsync();
            var resumeTask = _jellyfin.GetResumeAsync(parentId: null);
            await Task.WhenAll(viewsTask, resumeTask).ConfigureAwait(false);
            var views = await viewsTask;
            var jfContinue = await resumeTask;

            _dispatcher.TryEnqueue(() =>
            {
                if (generation != Volatile.Read(ref _loadGeneration)) return;

                var nextLibs = Libraries.Where(c => !c.IsJellyfin).ToList();
                foreach (var v in views)
                {
                    nextLibs.Add(new LibraryCardViewModel
                    {
                        Id = 0,
                        Name = v.Name,
                        IsJellyfin = true,
                        JellyfinViewId = v.Id
                    });
                }
                ReplaceIfChanged(Libraries, nextLibs, (a, b) =>
                    a.Id == b.Id && a.Name == b.Name && a.MediaCount == b.MediaCount && a.IsJellyfin == b.IsJellyfin);

                var nextGroups = ContinueWatchingGroups.Where(g => !g.IsJellyfin).ToList();
                if (jfContinue.Count > 0)
                {
                    var jfGroup = new LibraryContinueWatchingGroupViewModel
                    {
                        LibraryId = 0,
                        LibraryName = "Jellyfin 正在播放",
                        IsJellyfin = true
                    };
                    var jfItems = jfContinue.Select(ToJellyfinLibraryItem);
                    jfGroup.SetItems(jfItems.Select(item => new LibraryItemViewModel(item)));
                    nextGroups.Add(jfGroup);
                }
                ReplaceContinueWatching(nextGroups);

                TotalLibraryCount = Libraries.Count;
                HasAnyLibraries = Libraries.Count > 0;
                HasAnyContinueWatching = ContinueWatchingGroups.Count > 0;
                StatsSummary = TotalLibraryCount > 0
                    ? $"{TotalLibraryCount} 个媒体库 · {TotalMediaCount} 部影片"
                    : "尚未添加媒体库";
            });
        }
        catch
        {
        }
    }

    private static void ReplaceIfChanged<T>(ObservableCollection<T> target, IReadOnlyList<T> next, Func<T, T, bool> same)
    {
        if (target.Count == next.Count)
        {
            var unchanged = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (!same(target[i], next[i])) { unchanged = false; break; }
            }
            if (unchanged) return;
        }
        target.Clear();
        foreach (var item in next) target.Add(item);
    }

    private void ReplaceContinueWatching(List<LibraryContinueWatchingGroupViewModel> groupList)
    {
        if (ContinueWatchingGroups.Count == groupList.Count)
        {
            var same = true;
            for (var i = 0; i < groupList.Count; i++)
            {
                var a = ContinueWatchingGroups[i];
                var b = groupList[i];
                if (a.LibraryId != b.LibraryId || a.LibraryName != b.LibraryName || a.Items.Count != b.Items.Count)
                {
                    same = false;
                    break;
                }
                for (var j = 0; j < a.Items.Count; j++)
                {
                    if (a.Items[j].Path != b.Items[j].Path || a.Items[j].ThumbnailPath != b.Items[j].ThumbnailPath)
                    {
                        same = false;
                        break;
                    }
                }
                if (!same) break;
            }
            if (same) return;
        }
        ContinueWatchingGroups.Clear();
        foreach (var g in groupList) ContinueWatchingGroups.Add(g);
    }

    public async Task RefreshContinueWatchingOnlyAsync()
    {
        try
        {
            var summaries = await _library.GetLibrarySummariesWithContinueWatchingAsync(continueWatchingTake: 10);
            var groupList = new List<LibraryContinueWatchingGroupViewModel>();

            foreach (var s in summaries)
            {
                if (s.ContinueWatching.Count > 0)
                {
                    var group = new LibraryContinueWatchingGroupViewModel
                    {
                        LibraryId = s.LibraryId,
                        LibraryName = s.LibraryName,
                        IsJellyfin = false
                    };
                    group.SetItems(s.ContinueWatching.Select(item => new LibraryItemViewModel(item)));
                    groupList.Add(group);
                }
            }

            if (_jellyfin.IsConnected)
            {
                try
                {
                    var jfContinue = await _jellyfin.GetResumeAsync(parentId: null);
                    if (jfContinue.Count > 0)
                    {
                        var jfGroup = new LibraryContinueWatchingGroupViewModel
                        {
                            LibraryId = 0,
                            LibraryName = "Jellyfin 正在播放",
                            IsJellyfin = true
                        };
                        var jfItems = jfContinue.Select(ToJellyfinLibraryItem);
                        jfGroup.SetItems(jfItems.Select(item => new LibraryItemViewModel(item)));
                        groupList.Add(jfGroup);
                    }
                }
                catch
                {
                }
            }

            ReplaceContinueWatching(groupList);
            HasAnyContinueWatching = groupList.Count > 0;
        }
        catch
        {
        }
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    [RelayCommand]
    private void OpenLibrary(LibraryCardViewModel? card)
    {
        if (card is null) return;
        if (card.IsJellyfin && !string.IsNullOrEmpty(card.JellyfinViewId))
        {
            MainWindow.Instance?.NavigateToJellyfin(card.JellyfinViewId, card.Name);
        }
        else
        {
            MainWindow.Instance?.NavigateToLibrary(card.Id);
        }
    }

    [RelayCommand]
    private void OpenGroup(LibraryContinueWatchingGroupViewModel? group)
    {
        if (group is null) return;
        if (group.IsJellyfin && !string.IsNullOrEmpty(group.JellyfinViewId))
        {
            MainWindow.Instance?.NavigateToJellyfin(group.JellyfinViewId, group.LibraryName);
        }
        else
        {
            MainWindow.Instance?.NavigateToLibrary(group.LibraryId);
        }
    }

    [RelayCommand]
    private void PlayItem(LibraryItemViewModel? item)
    {
        if (item is null) return;
        MainWindow.Instance?.PlayItem(item);
    }

    [RelayCommand]
    private void OpenFavoriteFolder(FavoriteFolderCardViewModel? fav)
    {
        if (fav is null) return;
        MainWindow.Instance?.NavigateToLibrary(fav.LibraryId, fav.Path);
    }

    [RelayCommand]
    private void OpenFile() => MainWindow.Instance?.OpenFilePicker();

    [RelayCommand]
    private void CreateLibrary() => MainWindow.Instance?.ShowCreateLibraryDialog();

    [RelayCommand]
    private async Task HideLibraryAsync(LibraryCardViewModel? card)
    {
        if (card is null || card.IsJellyfin || card.Id <= 0) return;
        await _library.SetLibraryShowOnHomeAsync(card.Id, false);
        await LoadAsync();
    }
}
