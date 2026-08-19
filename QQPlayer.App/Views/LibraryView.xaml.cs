using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
        BindViewModel();
        if (!string.IsNullOrEmpty(MainWindow.Instance?.CurrentJellyfinViewId))
        {
            if (_vm.JellyfinRootId != MainWindow.Instance.CurrentJellyfinViewId)
                ShowJellyfin(MainWindow.Instance.CurrentJellyfinViewId, MainWindow.Instance.CurrentJellyfinViewName);
            else
                _ = _vm.LoadCurrentDirectoryAsync();
        }
        else
        {
            var targetLibId = MainWindow.Instance?.CurrentLibraryId ?? 0;
            if (_vm.CurrentLibraryId != targetLibId || _vm.IsJellyfin)
                ShowLibrary(targetLibId);
            else
                _ = _vm.LoadCurrentDirectoryAsync();
        }
    }

    /// <summary>Switch the visible library without requiring a new page instance.</summary>
    public void ShowLibrary(int libraryId, string initialDirectory = "")
    {
        BindViewModel();
        _vm.ResetForLibrary(libraryId, initialDirectory);
        SearchBox.Text = _vm.SearchText;
        _ = _vm.LoadCurrentDirectoryAsync();
        RefreshChrome();
        ApplyViewMode();
    }

    public void ShowJellyfin(string viewId, string viewName)
    {
        BindViewModel();
        _vm.ResetForJellyfin(viewId, viewName);
        SearchBox.Text = _vm.SearchText;
        _ = _vm.LoadCurrentDirectoryAsync();
        RefreshChrome();
        ApplyViewMode();
    }

    private void BindViewModel()
    {
        if (_vm is not null) return;
        _vm = App.Services.Resolve<LibraryViewModel>();
        DataContext = _vm;
        PosterList.ItemsSource = _vm.Items;
        FlatList.ItemsSource = _vm.Items;
        DirList.ItemsSource = _vm.SubDirectories;
        ContinueList.ItemsSource = _vm.ContinueWatching;
        BreadcrumbList.ItemsSource = _vm.Breadcrumbs;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.PlayRequested -= OnPlayRequested;
        _vm.PlayRequested += OnPlayRequested;
        _vm.OpenFileRequested -= OnOpenFileRequested;
        _vm.OpenFileRequested += OnOpenFileRequested;
        _vm.ContentUpdated -= OnContentUpdated;
        _vm.ContentUpdated += OnContentUpdated;
        UpdateScanBanner();
    }

    private void OnContentUpdated()
    {
        RefreshChrome();
        ApplyViewMode();
    }

    private void OnPlayRequested(LibraryItemViewModel item) => MainWindow.Instance?.PlayItem(item);

    private void OnOpenFileRequested() => MainWindow.Instance?.OpenFilePicker();

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LibraryViewModel.IsEmpty):
            case nameof(LibraryViewModel.HasError):
            case nameof(LibraryViewModel.ErrorMessage):
            case nameof(LibraryViewModel.IsGridView):
            case nameof(LibraryViewModel.ShowContinueWatching):
            case nameof(LibraryViewModel.IsSearching):
                RefreshChrome();
                ApplyViewMode();
                break;
            case nameof(LibraryViewModel.IsScanning):
            case nameof(LibraryViewModel.ScanStatus):
            case nameof(LibraryViewModel.ScanDone):
            case nameof(LibraryViewModel.ScanTotal):
            case nameof(LibraryViewModel.ScanCurrentFile):
                UpdateScanBanner();
                break;
            case nameof(LibraryViewModel.Breadcrumb):
            case nameof(LibraryViewModel.CanGoUp):
                RefreshChrome();
                break;
            case nameof(LibraryViewModel.SearchText):
                if (SearchBox.Text != _vm.SearchText) SearchBox.Text = _vm.SearchText;
                break;
        }
    }

    private void UpdateScanBanner()
    {
        if (_vm.IsScanning && _vm.ScanTotal > 0)
        {
            ScanBanner.Visibility = Visibility.Visible;
            ScanBannerRing.IsActive = true;
            ScanBannerProgressBar.Maximum = _vm.ScanTotal;
            ScanBannerProgressBar.Value = _vm.ScanDone;
            ScanBannerCountText.Text = $"已扫描 {_vm.ScanDone} / 共 {_vm.ScanTotal} 个文件";
            ScanBannerFileName.Text = string.IsNullOrEmpty(_vm.ScanCurrentFile) ? string.Empty : $"当前：{_vm.ScanCurrentFile}";
            ScanRing.IsActive = true;
            ScanRing.Visibility = Visibility.Visible;
            ScanText.Text = _vm.ScanStatus;
        }
        else
        {
            ScanBanner.Visibility = Visibility.Collapsed;
            ScanBannerRing.IsActive = false;
            ScanRing.IsActive = false;
            ScanRing.Visibility = Visibility.Collapsed;
            ScanText.Text = string.Empty;
        }
    }

    private void RefreshChrome()
    {
        UpButton.Visibility = _vm.CanGoUp ? Visibility.Visible : Visibility.Collapsed;
        ContinuePanel.Visibility = _vm.ShowContinueWatching ? Visibility.Visible : Visibility.Collapsed;

        if (_vm.HasError)
        {
            ErrorState.Visibility = Visibility.Visible;
            ErrorDetailText.Text = _vm.ErrorMessage;
            EmptyState.Visibility = Visibility.Collapsed;
            LibraryScroller.Visibility = Visibility.Collapsed;
        }
        else
        {
            ErrorState.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = _vm.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            EmptyTitle.Text = _vm.IsSearching ? "没有匹配的视频" : "此目录为空";
            LibraryScroller.Visibility = _vm.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        }

        var hasDirs = _vm.SubDirectories.Count > 0;
        var showFiles = _vm.Items.Count > 0 && !_vm.HasError;
        DirList.Visibility = hasDirs ? Visibility.Visible : Visibility.Collapsed;
        if (LibraryDirsRow is not null)
        {
            LibraryDirsRow.Height = hasDirs && !showFiles
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;
        }
        if (AddFolderButton is not null)
            AddFolderButton.Visibility = _vm.IsJellyfin ? Visibility.Collapsed : Visibility.Visible;
        if (RescanButton is not null)
            RescanButton.Visibility = _vm.IsJellyfin ? Visibility.Collapsed : Visibility.Visible;
        PosterList.Visibility = showFiles && _vm.IsGridView ? Visibility.Visible : Visibility.Collapsed;
        FlatList.Visibility = showFiles && !_vm.IsGridView ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        _ = _vm?.LoadCurrentDirectoryAsync();
    }

    private void ApplyViewMode()
    {
        ViewToggleIcon.Glyph = _vm.IsGridView ? "\uE8FD" : "\uE8E9";
        var showFiles = _vm.Items.Count > 0;
        PosterList.Visibility = showFiles && _vm.IsGridView ? Visibility.Visible : Visibility.Collapsed;
        FlatList.Visibility = showFiles && !_vm.IsGridView ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SearchText = SearchBox.Text;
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

    private void OnOpenFileClick(object sender, RoutedEventArgs e) => _vm.RequestOpenFile();

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await _vm.RescanAsync();

    private void OnViewToggleClick(object sender, RoutedEventArgs e)
    {
        _vm.ToggleViewCommand.Execute(null);
        ApplyViewMode();
    }

    private async void OnDirectoryButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrEmpty(path))
            await _vm.NavigateToAsync(path);
    }

    private async void OnDirectoryItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DirectoryEntry dir && !string.IsNullOrEmpty(dir.FullPath))
            await _vm.NavigateToAsync(dir.FullPath);
    }

    private void OnFolderMenuOpening(object sender, object e)
    {
        if (sender is not MenuFlyout flyout) return;
        var path = (flyout.Target as FrameworkElement)?.Tag as string;
        if (path is not null && path.StartsWith("jf:", StringComparison.Ordinal))
        {
            flyout.Items.Clear();
            return;
        }

        var isFav = _vm.IsDirectoryFavorited(path ?? string.Empty);
        var hidden = _vm.SubDirectories.FirstOrDefault(d => d.FullPath == path)?.IsHidden == true;
        flyout.Items.Clear();

        if (isFav)
        {
            var unfav = new MenuFlyoutItem
            {
                Text = "取消收藏",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uE735", FontFamily = new FontFamily("Segoe Fluent Icons"), Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11)) }
            };
            unfav.Click += OnToggleFavoriteFolderClick;
            flyout.Items.Add(unfav);
        }
        else
        {
            var fav = new MenuFlyoutItem
            {
                Text = "加入收藏",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uE734", FontFamily = new FontFamily("Segoe Fluent Icons") }
            };
            fav.Click += OnToggleFavoriteFolderClick;
            flyout.Items.Add(fav);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        if (hidden)
        {
            var unhide = new MenuFlyoutItem
            {
                Text = "取消隐藏",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uED1A", FontFamily = new FontFamily("Segoe Fluent Icons") }
            };
            unhide.Click += OnUnhideFolderClick;
            flyout.Items.Add(unhide);
        }
        else
        {
            var hide = new MenuFlyoutItem
            {
                Text = "隐藏",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uED1A", FontFamily = new FontFamily("Segoe Fluent Icons") }
            };
            hide.Click += OnHideFolderClick;
            flyout.Items.Add(hide);
        }
        var del = new MenuFlyoutItem
        {
            Text = "从媒体库移除 (保留文件)",
            Tag = path,
            Icon = new FontIcon { Glyph = "\uE74D", FontFamily = new FontFamily("Segoe Fluent Icons") }
        };
        del.Click += OnDeleteFolderClick;
        flyout.Items.Add(del);

        if (_vm.IsAtLibraryRoot)
        {
            var move = new MenuFlyoutItem
            {
                Text = "迁移到其他媒体库",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uE8F4", FontFamily = new FontFamily("Segoe Fluent Icons") }
            };
            move.Click += OnMoveFolderClick;
            flyout.Items.Add(move);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var delDisk = new MenuFlyoutItem
        {
            Text = "删除硬盘文件夹",
            Tag = path,
            Icon = new FontIcon { Glyph = "\uE74D", FontFamily = new FontFamily("Segoe Fluent Icons"), Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 239, 68, 68)) }
        };
        delDisk.Click += OnDeleteDiskFolderClick;
        flyout.Items.Add(delDisk);
    }

    private async void OnToggleFavoriteFolderClick(object sender, RoutedEventArgs e)
    {
        var path = FolderPathFrom(sender);
        if (path is null) return;
        var name = _vm.SubDirectories.FirstOrDefault(d => d.FullPath == path)?.Name ?? string.Empty;
        await _vm.ToggleFavoriteDirectoryAsync(path, name);
    }

    private async void OnHideFolderClick(object sender, RoutedEventArgs e)
    {
        var path = FolderPathFrom(sender);
        if (path is null) return;
        await _vm.HideDirectoryAsync(path);
    }

    private async void OnUnhideFolderClick(object sender, RoutedEventArgs e)
    {
        var path = FolderPathFrom(sender);
        if (path is null) return;
        await _vm.UnhideDirectoryAsync(path);
    }

    private async void OnMoveFolderClick(object sender, RoutedEventArgs e)
    {
        var path = FolderPathFrom(sender);
        if (path is null) return;

        var targets = await _vm.GetOtherLibrariesAsync();
        var xamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot;
        if (targets.Count == 0)
        {
            var empty = new ContentDialog
            {
                Title = "迁移到其他媒体库",
                Content = "请先新建另一个媒体库，再迁移此文件夹。",
                CloseButtonText = "确定",
                XamlRoot = xamlRoot
            };
            ThemeManager.ApplyToDialog(empty);
            await empty.ShowAsync();
            return;
        }

        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        var combo = ThemeManager.CreateDialogComboBox();
        var itemForeground = ThemeManager.GetBrush("TextPrimaryBrush", ThemeManager.CurrentSkin.TextPrimary);
        foreach (var (id, libName) in targets)
            combo.Items.Add(new ComboBoxItem { Content = libName, Tag = id, Foreground = itemForeground });
        combo.SelectedIndex = 0;

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(ThemeManager.CreateDialogText($"将根目录「{name}」迁移到："));
        body.Children.Add(combo);
        body.Children.Add(ThemeManager.CreateDialogText(
            "文件仍留在原位置。缩略图、播放进度和续播记录会一起转到目标媒体库。",
            secondary: true));

        var dialog = new ContentDialog
        {
            Title = "迁移到其他媒体库",
            Content = body,
            PrimaryButtonText = "迁移",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (combo.SelectedItem is not ComboBoxItem { Tag: int targetId }) return;

        var error = await _vm.MoveRootFolderToLibraryAsync(path, targetId);
        if (error is null) return;

        var fail = new ContentDialog
        {
            Title = "无法迁移",
            Content = error,
            CloseButtonText = "确定",
            XamlRoot = xamlRoot
        };
        ThemeManager.ApplyToDialog(fail);
        await fail.ShowAsync();
    }

    private async void OnDeleteFolderClick(object sender, RoutedEventArgs e)
    {
        var path = FolderPathFrom(sender);
        if (path is null) return;
        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        var dialog = new ContentDialog
        {
            Title = "从媒体库移除",
            Content = $"确定要从媒体库移除「{name}」吗？\n\n磁盘上的本地文件将完整保留。",
            PrimaryButtonText = "移除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await _vm.DeleteDirectoryAsync(path);
    }

    private async void OnDeleteDiskFolderClick(object sender, RoutedEventArgs e)
    {
        var path = FolderPathFrom(sender);
        if (path is null) return;
        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        var dialog = new ContentDialog
        {
            Title = "删除硬盘文件夹",
            Content = $"确定要永久删除文件夹「{name}」及其包含的所有本地文件吗？\n\n路径：{path}\n\n此操作将直接删除硬盘上的文件且无法撤销！",
            PrimaryButtonText = "永久删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await _vm.DeleteDiskDirectoryAsync(path);
    }

    private static string? FolderPathFrom(object sender)
    {
        if (sender is MenuFlyoutItem { Tag: string tagged } && !string.IsNullOrEmpty(tagged))
            return tagged;
        if (sender is MenuFlyoutItem item
            && item.Parent is MenuFlyout flyout
            && flyout.Target is FrameworkElement { Tag: string path }
            && !string.IsNullOrEmpty(path))
            return path;
        return null;
    }

    private static LibraryItemViewModel? FlatListItemFrom(object sender)
    {
        if (sender is MenuFlyoutItem item
            && item.Parent is MenuFlyout flyout
            && flyout.Target is FrameworkElement { Tag: LibraryItemViewModel model })
            return model;
        return null;
    }

    private void OnFlatListPlayClick(object sender, RoutedEventArgs e)
    {
        var item = FlatListItemFrom(sender);
        if (item is not null) MainWindow.Instance?.PlayItem(item);
    }

    private void OnFlatListPlayFromStartClick(object sender, RoutedEventArgs e)
    {
        var item = FlatListItemFrom(sender);
        if (item is not null) MainWindow.Instance?.PlayPath(item.Path);
    }

    private async void OnFlatListToggleWatchedClick(object sender, RoutedEventArgs e)
    {
        var item = FlatListItemFrom(sender);
        if (item is not null) await _vm.ToggleItemWatchedAsync(item);
    }

    private void OnFlatListOpenInExplorerClick(object sender, RoutedEventArgs e)
    {
        var item = FlatListItemFrom(sender);
        if (item is null || string.IsNullOrEmpty(item.Path)) return;
        try
        {
            if (File.Exists(item.Path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnFlatListCopyPathClick(object sender, RoutedEventArgs e)
    {
        var item = FlatListItemFrom(sender);
        if (item is null || string.IsNullOrEmpty(item.Path)) return;
        try
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(item.Path);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        }
        catch { }
    }

    private async void OnFlatListDeleteDiskFileClick(object sender, RoutedEventArgs e)
    {
        var item = FlatListItemFrom(sender);
        if (item is null || item.IsJellyfin || string.IsNullOrEmpty(item.Path)) return;
        var dialog = new ContentDialog
        {
            Title = "删除硬盘文件",
            Content = $"确定要永久删除本地文件「{item.FileName}」吗？\n\n路径：{item.Path}\n\n此操作将直接删除硬盘上的文件且无法撤销！",
            PrimaryButtonText = "永久删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await _vm.DeleteDiskFileAsync(item);
    }

    private async void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
            await _vm.NavigateToAsync(path);
    }

    private async void OnNavigateUpClick(object sender, RoutedEventArgs e) => await _vm.NavigateUpAsync();

    private void OnPosterClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LibraryItemViewModel item })
            _vm.OnItemActivated(item);
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LibraryItemViewModel item)
            _vm.OnItemActivated(item);
    }
}
