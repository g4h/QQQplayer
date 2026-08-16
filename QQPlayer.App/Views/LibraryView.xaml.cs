using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class LibraryView : Page
{
    private LibraryViewModel _vm = null!;

    public LibraryView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<LibraryViewModel>();
        _vm.ResetForLibrary(MainWindow.Instance?.CurrentLibraryId ?? 0);
        DataContext = _vm;
        PosterGrid.ItemsSource = _vm.Items;
        FlatList.ItemsSource = _vm.Items;
        DirList.ItemsSource = _vm.SubDirectories;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.PlayRequested -= OnPlayRequested;
        _vm.PlayRequested += OnPlayRequested;
        _ = _vm.LoadCurrentDirectoryAsync();
        RefreshBreadcrumb();
    }

    private void OnPlayRequested(LibraryItemViewModel item) => MainWindow.Instance?.PlayItem(item);

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LibraryViewModel.IsEmpty):
                EmptyState.Visibility = _vm.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(LibraryViewModel.IsGridView):
                ApplyViewMode();
                break;
            case nameof(LibraryViewModel.IsScanning):
                ScanRing.IsActive = _vm.IsScanning;
                ScanRing.Visibility = _vm.IsScanning ? Visibility.Visible : Visibility.Collapsed;
                ScanText.Text = _vm.ScanStatus;
                break;
            case nameof(LibraryViewModel.ScanStatus):
                ScanText.Text = _vm.ScanStatus;
                break;
            case nameof(LibraryViewModel.Breadcrumb):
            case nameof(LibraryViewModel.CanGoUp):
                RefreshBreadcrumb();
                break;
        }
    }

    private void RefreshBreadcrumb()
    {
        BreadcrumbText.Text = _vm.Breadcrumb;
        UpButton.Visibility = _vm.CanGoUp ? Visibility.Visible : Visibility.Collapsed;
        DirList.Visibility = _vm.SubDirectories.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyViewMode()
    {
        PosterGrid.Visibility = _vm.IsGridView ? Visibility.Visible : Visibility.Collapsed;
        FlatList.Visibility = _vm.IsGridView ? Visibility.Collapsed : Visibility.Visible;
        ViewToggleIcon.Glyph = _vm.IsGridView ? "\uE8FD" : "\uE8E9";
    }

    private async void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.VideosLibrary,
            CommitButtonText = "加入媒体库"
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, MainWindow.Instance!.Hwnd);

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        await _vm.AddFolderAsync(MainWindow.Instance?.CurrentLibraryId ?? 0, folder.Path, recursive: true);
        await _vm.LoadCurrentDirectoryAsync();
    }

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await _vm.RescanAsync();

    private void OnViewToggleClick(object sender, RoutedEventArgs e)
    {
        _vm.ToggleViewCommand.Execute(null);
        ApplyViewMode();
    }

    private async void OnDirectoryClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DirectoryEntry dir)
        {
            await _vm.NavigateToAsync(dir.FullPath);
        }
    }

    private async void OnNavigateUpClick(object sender, RoutedEventArgs e)
    {
        await _vm.NavigateUpAsync();
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LibraryItemViewModel item)
        {
            _vm.OnItemActivated(item);
        }
    }
}
