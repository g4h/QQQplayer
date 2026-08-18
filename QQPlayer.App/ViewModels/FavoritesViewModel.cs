using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using QQPlayer.Core.Services;

namespace QQPlayer.App.ViewModels;

public partial class FavoriteFolderGroupViewModel : ObservableObject
{
    public int Id { get; init; }
    public int LibraryId { get; init; }
    public string LibraryName { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int MediaCount { get; init; }
    public DateTime FavoritedAt { get; init; }

    public string CountText => MediaCount > 0 ? $"{MediaCount} 个视频" : "暂无视频";

    public ObservableCollection<LibraryItemViewModel> Items { get; } = new();

    public void SetItems(IEnumerable<LibraryItem> items)
    {
        Items.Clear();
        foreach (var item in items) Items.Add(new LibraryItemViewModel(item));
    }
}

public partial class FavoritesViewModel : ObservableObject
{
    private readonly MediaLibraryService _library;
    private readonly DispatcherQueue _dispatcher;

    public ObservableCollection<FavoriteFolderGroupViewModel> Groups { get; } = new();

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private bool isEmpty = true;

    [ObservableProperty]
    private string searchText = string.Empty;

    [ObservableProperty]
    private int totalFavoriteCount;

    [ObservableProperty]
    private int totalMediaCount;

    [ObservableProperty]
    private string statsSummary = string.Empty;

    public Microsoft.UI.Xaml.Visibility LoadingVisibility => IsLoading
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility EmptyVisibility => IsEmpty && !IsLoading
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility ContentVisibility => !IsEmpty && !IsLoading
        ? Microsoft.UI.Xaml.Visibility.Visible
        : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(ContentVisibility));
    }

    partial void OnIsEmptyChanged(bool value)
    {
        OnPropertyChanged(nameof(EmptyVisibility));
        OnPropertyChanged(nameof(ContentVisibility));
    }

    partial void OnSearchTextChanged(string value) => _ = LoadAsync();

    public FavoritesViewModel(MediaLibraryService library, DispatcherQueue dispatcher)
    {
        _library = library;
        _dispatcher = dispatcher;
        _library.LibraryChanged += (_, _) => _dispatcher.TryEnqueue(() => _ = LoadAsync());
    }

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var details = await _library.GetFavoriteFolderDetailsAsync();
            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                var query = SearchText.Trim();
                details = details.Where(d =>
                    d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    d.LibraryName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    d.Items.Any(i => i.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || i.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            var groupList = new List<FavoriteFolderGroupViewModel>();
            var totalFiles = 0;

            foreach (var d in details)
            {
                totalFiles += d.MediaCount;
                var g = new FavoriteFolderGroupViewModel
                {
                    Id = d.Id,
                    LibraryId = d.LibraryId,
                    LibraryName = d.LibraryName,
                    Path = d.Path,
                    Name = d.Name,
                    MediaCount = d.MediaCount,
                    FavoritedAt = d.FavoritedAt
                };
                g.SetItems(d.Items);
                groupList.Add(g);
            }

            Groups.Clear();
            foreach (var g in groupList) Groups.Add(g);

            TotalFavoriteCount = groupList.Count;
            TotalMediaCount = totalFiles;
            IsEmpty = groupList.Count == 0;
            StatsSummary = TotalFavoriteCount > 0
                ? $"{TotalFavoriteCount} 个收藏文件夹 · {TotalMediaCount} 部影片"
                : "暂无收藏文件夹";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void OpenFolder(FavoriteFolderGroupViewModel? group)
    {
        if (group is null) return;
        MainWindow.Instance?.NavigateToLibrary(group.LibraryId, group.Path);
    }

    [RelayCommand]
    private async Task RemoveFavoriteAsync(FavoriteFolderGroupViewModel? group)
    {
        if (group is null) return;
        await _library.ToggleFavoriteFolderAsync(group.LibraryId, group.Path);
        await LoadAsync();
    }

    [RelayCommand]
    private void PlayItem(LibraryItemViewModel? item)
    {
        if (item is null) return;
        MainWindow.Instance?.PlayItem(item);
    }
}
