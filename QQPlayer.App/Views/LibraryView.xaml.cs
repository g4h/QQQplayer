using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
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

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        BindViewModel();
        if (_vm is not null && (_vm.Items.Count > 0 || _vm.SubDirectories.Count > 0))
        {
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
        try
        {
            RefreshChrome();
            ApplyViewMode();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Library content refresh failed");
        }

        _lastFocusedIndex = 0;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                // The page may not be attached to a XamlRoot yet right after navigation.
                if (XamlRoot is null) return;
                var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
                if (focused is null || focused == this || ReferenceEquals(focused, MainWindow.Instance?.Root))
                {
                    FocusFromNavPane();
                }
            }
            catch (Exception ex)
            {
                App.Logger?.LogDebug(ex, "Library focus update failed");
            }
        });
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
            case nameof(LibraryViewModel.CurrentDirectory):
            case nameof(LibraryViewModel.IsAtLibraryRoot):
                RefreshChrome();
                break;
            case nameof(LibraryViewModel.SearchText):
                if (SearchBox.Text != _vm.SearchText) SearchBox.Text = _vm.SearchText;
                break;
        }
    }

    private void UpdateScanBanner()
    {
        if (_vm.IsScanning)
        {
            ScanBanner.Visibility = Visibility.Visible;
            ScanBannerRing.IsActive = true;
            if (_vm.ScanTotal > 0)
            {
                ScanBannerProgressBar.IsIndeterminate = false;
                ScanBannerProgressBar.Maximum = _vm.ScanTotal;
                ScanBannerProgressBar.Value = _vm.ScanDone;
                ScanBannerCountText.Text = $"已扫描 {_vm.ScanDone} / 共 {_vm.ScanTotal} 个文件";
            }
            else
            {
                ScanBannerProgressBar.IsIndeterminate = true;
                ScanBannerCountText.Text = "正在扫描文件夹…";
            }
            ScanBannerFileName.Text = string.IsNullOrEmpty(_vm.ScanCurrentFile) ? string.Empty : $"当前：{_vm.ScanCurrentFile}";
            ScanRing.IsActive = true;
            ScanRing.Visibility = Visibility.Visible;
            ScanText.Text = _vm.ScanStatus;
        }
        else
        {
            ScanBanner.Visibility = Visibility.Collapsed;
            ScanBannerRing.IsActive = false;
            ScanBannerProgressBar.IsIndeterminate = false;
            ScanRing.IsActive = false;
            ScanRing.Visibility = Visibility.Collapsed;
            ScanText.Text = string.Empty;
        }
    }

    private static void SetVisibility(UIElement element, Visibility value)
    {
        if (element.Visibility != value) element.Visibility = value;
    }

    private void RefreshChrome()
    {
        SetVisibility(UpButton, _vm.CanGoUp ? Visibility.Visible : Visibility.Collapsed);
        SetVisibility(ContinuePanel, _vm.ShowContinueWatching ? Visibility.Visible : Visibility.Collapsed);

        if (_vm.HasError)
        {
            SetVisibility(ErrorState, Visibility.Visible);
            ErrorDetailText.Text = _vm.ErrorMessage;
            SetVisibility(EmptyState, Visibility.Collapsed);
            SetVisibility(LibraryScroller, Visibility.Collapsed);
        }
        else
        {
            SetVisibility(ErrorState, Visibility.Collapsed);
            SetVisibility(EmptyState, _vm.IsEmpty ? Visibility.Visible : Visibility.Collapsed);
            EmptyTitle.Text = _vm.IsSearching ? "没有匹配的视频" : "此目录为空";
            SetVisibility(LibraryScroller, _vm.IsEmpty ? Visibility.Collapsed : Visibility.Visible);
        }

        var hasDirs = _vm.SubDirectories.Count > 0;
        var showFiles = _vm.Items.Count > 0 && !_vm.HasError;
        SetVisibility(DirList, hasDirs ? Visibility.Visible : Visibility.Collapsed);
        if (LibraryDirsRow is not null)
        {
            var nextHeight = hasDirs && !showFiles
                ? new GridLength(1, GridUnitType.Star)
                : GridLength.Auto;
            if (LibraryDirsRow.Height != nextHeight)
                LibraryDirsRow.Height = nextHeight;
        }
        if (LibraryFilesRow is not null)
        {
            var nextFiles = showFiles
                ? new GridLength(1, GridUnitType.Star)
                : new GridLength(0);
            if (LibraryFilesRow.Height != nextFiles)
                LibraryFilesRow.Height = nextFiles;
        }
        if (DirList is not null)
        {
            // Folders-only: fill the page. Mixed with videos: keep a compact strip.
            var cap = hasDirs && showFiles ? 220.0 : double.PositiveInfinity;
            if (DirList.MaxHeight != cap)
                DirList.MaxHeight = cap;
            var align = hasDirs && !showFiles ? VerticalAlignment.Stretch : VerticalAlignment.Top;
            if (DirList.VerticalAlignment != align)
                DirList.VerticalAlignment = align;
        }
        if (AddFolderButton is not null)
            SetVisibility(AddFolderButton, _vm.IsJellyfin ? Visibility.Collapsed : Visibility.Visible);
        if (RescanButton is not null)
        {
            SetVisibility(RescanButton, _vm.IsJellyfin ? Visibility.Collapsed : Visibility.Visible);
            ToolTipService.SetToolTip(RescanButton, string.IsNullOrEmpty(_vm.CurrentDirectory) ? "重新扫描媒体库" : "重新扫描当前文件夹");
        }
        SetVisibility(PosterList, showFiles && _vm.IsGridView ? Visibility.Visible : Visibility.Collapsed);
        SetVisibility(FlatList, showFiles && !_vm.IsGridView ? Visibility.Visible : Visibility.Collapsed);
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
        try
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
            if (string.IsNullOrWhiteSpace(folder.Path))
            {
                await ShowMessageDialogAsync("无法添加", "无法读取该文件夹路径。请选择本地磁盘上的普通文件夹。");
                return;
            }

            var libraryId = _vm.CurrentLibraryId != 0
                ? _vm.CurrentLibraryId
                : MainWindow.Instance?.CurrentLibraryId ?? 0;

            try
            {
                var result = await _vm.AddFolderAsync(libraryId, folder.Path, recursive: true);
                if (result.CanAbsorbDescendants)
                {
                    if (!await ConfirmAbsorbAsync(result.Error)) return;
                    result = await _vm.AddFolderAsync(libraryId, folder.Path, recursive: true, absorbOverlappingDescendants: true);
                }
                if (result.Error is not null)
                    await ShowMessageDialogAsync("无法添加文件夹", result.Error);
            }
            catch (Exception ex)
            {
                await ShowMessageDialogAsync("无法添加文件夹", ex.Message);
            }

            await _vm.LoadCurrentDirectoryAsync();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnAddFolderClick failed");
        }
    }

    private async Task<bool> ConfirmAbsorbAsync(string? message)
    {
        var dialog = new ContentDialog
        {
            Title = "目录重叠",
            Content = ThemeManager.CreateDialogText(message ?? "该文件夹与已有媒体库目录重叠。"),
            PrimaryButtonText = "并入并添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowMessageDialogAsync(string title, string content)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = ThemeManager.CreateDialogText(content),
            CloseButtonText = "确定",
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    private void OnOpenFileClick(object sender, RoutedEventArgs e) => _vm.RequestOpenFile();

    private async void OnRescanClick(object sender, RoutedEventArgs e)
    {
        try { await _vm.RescanAsync(); }
        catch (Exception ex) { App.Logger?.LogWarning(ex, "OnRescanClick failed"); }
    }

    private void OnViewToggleClick(object sender, RoutedEventArgs e)
    {
        _vm.ToggleViewCommand.Execute(null);
        ApplyViewMode();
    }

    private async void OnDirectoryButtonClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: string path } && !string.IsNullOrEmpty(path))
                await _vm.NavigateToAsync(path);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnDirectoryButtonClick failed");
        }
    }

    private async void OnDirectoryItemClick(object sender, ItemClickEventArgs e)
    {
        try
        {
            if (e.ClickedItem is DirectoryEntry dir && !string.IsNullOrEmpty(dir.FullPath))
                await _vm.NavigateToAsync(dir.FullPath);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnDirectoryItemClick failed");
        }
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

        var refresh = new MenuFlyoutItem
        {
            Text = "刷新此目录",
            Tag = path,
            Icon = new FontIcon { Glyph = "\uE72C", FontFamily = ThemeManager.SymbolFontFamily }
        };
        refresh.Click += OnRefreshFolderClick;
        flyout.Items.Add(refresh);
        flyout.Items.Add(new MenuFlyoutSeparator());

        if (isFav)
        {
            var unfav = new MenuFlyoutItem
            {
                Text = "取消收藏",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uE735", FontFamily = ThemeManager.SymbolFontFamily, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11)) }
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
                Icon = new FontIcon { Glyph = "\uE734", FontFamily = ThemeManager.SymbolFontFamily }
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
                Icon = new FontIcon { Glyph = "\uED1A", FontFamily = ThemeManager.SymbolFontFamily }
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
                Icon = new FontIcon { Glyph = "\uED1A", FontFamily = ThemeManager.SymbolFontFamily }
            };
            hide.Click += OnHideFolderClick;
            flyout.Items.Add(hide);
        }
        var del = new MenuFlyoutItem
        {
            Text = "从媒体库移除 (保留文件)",
            Tag = path,
            Icon = new FontIcon { Glyph = "\uE74D", FontFamily = ThemeManager.SymbolFontFamily }
        };
        del.Click += OnDeleteFolderClick;
        flyout.Items.Add(del);

        if (_vm.IsAtLibraryRoot)
        {
            var move = new MenuFlyoutItem
            {
                Text = "迁移到其他媒体库",
                Tag = path,
                Icon = new FontIcon { Glyph = "\uE8F4", FontFamily = ThemeManager.SymbolFontFamily }
            };
            move.Click += OnMoveFolderClick;
            flyout.Items.Add(move);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var delDisk = new MenuFlyoutItem
        {
            Text = "删除硬盘文件夹",
            Tag = path,
            Icon = new FontIcon { Glyph = "\uE74D", FontFamily = ThemeManager.SymbolFontFamily, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 239, 68, 68)) }
        };
        delDisk.Click += OnDeleteDiskFolderClick;
        flyout.Items.Add(delDisk);
    }

    private async void OnToggleFavoriteFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = FolderPathFrom(sender);
            if (path is null) return;
            var name = _vm.SubDirectories.FirstOrDefault(d => d.FullPath == path)?.Name ?? string.Empty;
            await _vm.ToggleFavoriteDirectoryAsync(path, name);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnToggleFavoriteFolderClick failed");
        }
    }

    private async void OnRefreshFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = FolderPathFrom(sender);
            if (string.IsNullOrEmpty(path)) return;
            await _vm.RefreshDirectoryAsync(path);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnRefreshFolderClick failed");
        }
    }

    private async void OnHideFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = FolderPathFrom(sender);
            if (path is null) return;
            await _vm.HideDirectoryAsync(path);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnHideFolderClick failed");
        }
    }

    private async void OnUnhideFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = FolderPathFrom(sender);
            if (path is null) return;
            await _vm.UnhideDirectoryAsync(path);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnUnhideFolderClick failed");
        }
    }

    private async void OnMoveFolderClick(object sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnMoveFolderClick failed");
        }
    }

    private async void OnDeleteFolderClick(object sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnDeleteFolderClick failed");
        }
    }

    private async void OnDeleteDiskFolderClick(object sender, RoutedEventArgs e)
    {
        try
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
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnDeleteDiskFolderClick failed");
        }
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
        try
        {
            var item = FlatListItemFrom(sender);
            if (item is not null) await _vm.ToggleItemWatchedAsync(item);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnFlatListToggleWatchedClick failed");
        }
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
        try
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
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnFlatListDeleteDiskFileClick failed");
        }
    }

    private async void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: string path })
                await _vm.NavigateToAsync(path);
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "OnBreadcrumbClick failed");
        }
    }

    private async void OnNavigateUpClick(object sender, RoutedEventArgs e)
    {
        try { await _vm.NavigateUpAsync(); }
        catch (Exception ex) { App.Logger?.LogWarning(ex, "OnNavigateUpClick failed"); }
    }

    private ListViewBase? _lastFocusedList;
    private int _lastFocusedIndex = 0;

    public string CurrentDirectory => _vm?.CurrentDirectory ?? string.Empty;
    public bool CanGoUp => _vm?.CanGoUp ?? false;
    public bool IsSearching => _vm?.IsSearching ?? false;

    public bool TryNavigateUp()
    {
        if (_vm is null) return false;
        if (_vm.IsSearching)
        {
            _vm.SearchText = string.Empty;
            SearchBox.Text = string.Empty;
            _ = _vm.LoadCurrentDirectoryAsync();
            return true;
        }
        if (!_vm.CanGoUp) return false;
        _ = _vm.NavigateUpAsync();
        return true;
    }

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

    public bool HandleDirectionalKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Left:
                return HandleLeftKey();
            case VirtualKey.Right:
                return HandleRightKey();
            case VirtualKey.Up:
                return HandleUpKey();
            case VirtualKey.Down:
                return HandleDownKey();
            default:
                return false;
        }
    }

    private bool HandleLeftKey()
    {
        if (TryGetFocusedListInfo(out var list, out var index, out var container))
        {
            if (list == ContinueList)
            {
                if (index <= 0)
                {
                    MainWindow.Instance?.FocusNavPane();
                    return true;
                }
                FocusItemIndex(ContinueList, index - 1);
                return true;
            }

            if (list == FlatList)
            {
                MainWindow.Instance?.FocusNavPane();
                return true;
            }

            if (list == DirList || list == PosterList)
            {
                int cols = GetColumnCount(list!);
                var pt = container is not null ? GetContainerPosition(list!, container) : new Point(0, 0);
                if (index % cols == 0 || pt.X < 30)
                {
                    MainWindow.Instance?.FocusNavPane();
                    return true;
                }
                FocusItemIndex(list!, index - 1);
                return true;
            }
        }

        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused is not null)
        {
            if (focused == UpButton || IsFirstBreadcrumbFocused() || IsLeftmostControlFocused(focused))
            {
                MainWindow.Instance?.FocusNavPane();
                return true;
            }
        }

        return false;
    }

    private bool HandleRightKey()
    {
        if (TryGetFocusedListInfo(out var list, out var index, out _))
        {
            if (list == ContinueList)
            {
                if (index + 1 < ContinueList.Items.Count)
                {
                    FocusItemIndex(ContinueList, index + 1);
                    return true;
                }
                return true;
            }

            if (list == FlatList)
            {
                return true;
            }

            if (list == DirList || list == PosterList)
            {
                if (index + 1 < list!.Items.Count)
                {
                    FocusItemIndex(list, index + 1);
                    return true;
                }
                return true;
            }
        }

        return false;
    }

    private bool HandleDownKey()
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused is not null && (IsDescendantOf(focused, BreadcrumbList) || focused == UpButton || focused == SearchBox || focused == OpenFileButton || focused == AddFolderButton || focused == RescanButton || focused == ViewToggle))
        {
            if (ContinuePanel.Visibility == Visibility.Visible && ContinueList.Items.Count > 0)
            {
                FocusItemIndex(ContinueList, 0);
                return true;
            }
            if (DirList.Visibility == Visibility.Visible && DirList.Items.Count > 0)
            {
                FocusItemIndex(DirList, 0);
                return true;
            }
            if (PosterList.Visibility == Visibility.Visible && PosterList.Items.Count > 0)
            {
                FocusItemIndex(PosterList, 0);
                return true;
            }
            if (FlatList.Visibility == Visibility.Visible && FlatList.Items.Count > 0)
            {
                FocusItemIndex(FlatList, 0);
                return true;
            }
            return false;
        }

        if (TryGetFocusedListInfo(out var list, out var index, out var container))
        {
            var pt = container is not null ? GetContainerPosition(list!, container) : new Point(0, 0);

            if (list == ContinueList)
            {
                if (DirList.Visibility == Visibility.Visible && DirList.Items.Count > 0)
                {
                    FocusItemClosestToX(DirList, pt.X, bottomRow: false);
                    return true;
                }
                if (PosterList.Visibility == Visibility.Visible && PosterList.Items.Count > 0)
                {
                    FocusItemClosestToX(PosterList, pt.X, bottomRow: false);
                    return true;
                }
                if (FlatList.Visibility == Visibility.Visible && FlatList.Items.Count > 0)
                {
                    FocusItemIndex(FlatList, 0);
                    return true;
                }
                return true;
            }

            if (list == DirList)
            {
                int cols = GetColumnCount(DirList);
                if (index + cols < DirList.Items.Count)
                {
                    FocusItemIndex(DirList, index + cols);
                    return true;
                }
                if (PosterList.Visibility == Visibility.Visible && PosterList.Items.Count > 0)
                {
                    FocusItemClosestToX(PosterList, pt.X, bottomRow: false);
                    return true;
                }
                if (FlatList.Visibility == Visibility.Visible && FlatList.Items.Count > 0)
                {
                    FocusItemIndex(FlatList, 0);
                    return true;
                }
                return true;
            }

            if (list == PosterList)
            {
                int cols = GetColumnCount(PosterList);
                if (index + cols < PosterList.Items.Count)
                {
                    FocusItemIndex(PosterList, index + cols);
                    return true;
                }
                return true;
            }

            if (list == FlatList)
            {
                if (index + 1 < FlatList.Items.Count)
                {
                    FocusItemIndex(FlatList, index + 1);
                    return true;
                }
                return true;
            }
        }

        return false;
    }

    private bool HandleUpKey()
    {
        if (TryGetFocusedListInfo(out var list, out var index, out var container))
        {
            var pt = container is not null ? GetContainerPosition(list!, container) : new Point(0, 0);

            if (list == PosterList)
            {
                int cols = GetColumnCount(PosterList);
                if (index >= cols)
                {
                    FocusItemIndex(PosterList, index - cols);
                    return true;
                }
                if (DirList.Visibility == Visibility.Visible && DirList.Items.Count > 0)
                {
                    FocusItemClosestToX(DirList, pt.X, bottomRow: true);
                    return true;
                }
                if (ContinuePanel.Visibility == Visibility.Visible && ContinueList.Items.Count > 0)
                {
                    FocusItemClosestToX(ContinueList, pt.X, bottomRow: false);
                    return true;
                }
                FocusBreadcrumbsOrHeader();
                return true;
            }

            if (list == FlatList)
            {
                if (index > 0)
                {
                    FocusItemIndex(FlatList, index - 1);
                    return true;
                }
                if (DirList.Visibility == Visibility.Visible && DirList.Items.Count > 0)
                {
                    FocusItemClosestToX(DirList, pt.X, bottomRow: true);
                    return true;
                }
                if (ContinuePanel.Visibility == Visibility.Visible && ContinueList.Items.Count > 0)
                {
                    FocusItemClosestToX(ContinueList, pt.X, bottomRow: false);
                    return true;
                }
                FocusBreadcrumbsOrHeader();
                return true;
            }

            if (list == DirList)
            {
                int cols = GetColumnCount(DirList);
                if (index >= cols)
                {
                    FocusItemIndex(DirList, index - cols);
                    return true;
                }
                if (ContinuePanel.Visibility == Visibility.Visible && ContinueList.Items.Count > 0)
                {
                    FocusItemClosestToX(ContinueList, pt.X, bottomRow: false);
                    return true;
                }
                FocusBreadcrumbsOrHeader();
                return true;
            }

            if (list == ContinueList)
            {
                FocusBreadcrumbsOrHeader();
                return true;
            }
        }

        return false;
    }

    public void FocusFromNavPane()
    {
        if (_lastFocusedList is not null && _lastFocusedList.Visibility == Visibility.Visible && _lastFocusedList.Items.Count > 0)
        {
            FocusItemIndex(_lastFocusedList, Math.Clamp(_lastFocusedIndex, 0, _lastFocusedList.Items.Count - 1));
            return;
        }

        if (DirList.Visibility == Visibility.Visible && DirList.Items.Count > 0)
        {
            FocusItemIndex(DirList, 0);
            return;
        }

        if (PosterList.Visibility == Visibility.Visible && PosterList.Items.Count > 0)
        {
            FocusItemIndex(PosterList, 0);
            return;
        }

        if (FlatList.Visibility == Visibility.Visible && FlatList.Items.Count > 0)
        {
            FocusItemIndex(FlatList, 0);
            return;
        }

        if (ContinuePanel.Visibility == Visibility.Visible && ContinueList.Items.Count > 0)
        {
            FocusItemIndex(ContinueList, 0);
            return;
        }

        if (UpButton.Visibility == Visibility.Visible)
        {
            UpButton.Focus(FocusState.Keyboard);
            return;
        }

        SearchBox.Focus(FocusState.Keyboard);
    }

    private void FocusItemClosestToX(ListViewBase targetList, double sourceX, bool bottomRow = false)
    {
        if (targetList.Items.Count == 0)
        {
            targetList.Focus(FocusState.Keyboard);
            return;
        }

        int columns = GetColumnCount(targetList);
        int startIndex;
        int endIndex;

        if (bottomRow)
        {
            int total = targetList.Items.Count;
            int lastRowStart = ((total - 1) / columns) * columns;
            startIndex = Math.Max(0, lastRowStart);
            endIndex = total;
        }
        else
        {
            startIndex = 0;
            endIndex = Math.Min(columns, targetList.Items.Count);
        }

        int bestIndex = startIndex;
        double bestDiff = double.MaxValue;

        for (int i = startIndex; i < endIndex; i++)
        {
            var container = targetList.ContainerFromIndex(i) as UIElement;
            if (container is not null)
            {
                var pt = GetContainerPosition(targetList, container);
                double diff = Math.Abs(pt.X - sourceX);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIndex = i;
                }
            }
        }

        FocusItemIndex(targetList, bestIndex);
    }

    public void FocusItemIndex(ListViewBase list, int index)
    {
        if (index < 0 || index >= list.Items.Count) return;
        list.ScrollIntoView(list.Items[index]);
        list.UpdateLayout();

        _lastFocusedList = list;
        _lastFocusedIndex = index;

        var container = list.ContainerFromIndex(index) as Control;
        if (container is null)
        {
            list.Focus(FocusState.Keyboard);
            return;
        }

        container.StartBringIntoView();
        container.Focus(FocusState.Keyboard);
    }

    private void FocusBreadcrumbsOrHeader()
    {
        if (UpButton.Visibility == Visibility.Visible)
        {
            UpButton.Focus(FocusState.Keyboard);
            return;
        }
        if (BreadcrumbList.Items.Count > 0)
        {
            var first = BreadcrumbList.ContainerFromIndex(0) as Control ?? FindFirstChild<Button>(BreadcrumbList);
            if (first is not null)
            {
                first.Focus(FocusState.Keyboard);
                return;
            }
        }
        SearchBox.Focus(FocusState.Keyboard);
    }

    private bool IsFirstBreadcrumbFocused()
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused is null) return false;
        if (BreadcrumbList.Items.Count > 0)
        {
            var firstContainer = BreadcrumbList.ContainerFromIndex(0);
            if (firstContainer is not null && (ReferenceEquals(focused, firstContainer) || IsDescendantOf(focused, firstContainer)))
                return true;
        }
        return false;
    }

    private bool IsLeftmostControlFocused(DependencyObject focused)
    {
        if (focused == SearchBox && SearchBox.SelectionStart == 0 && SearchBox.SelectionLength == 0)
        {
            return UpButton.Visibility != Visibility.Visible && BreadcrumbList.Items.Count == 0;
        }
        return false;
    }

    private bool TryGetFocusedListInfo(out ListViewBase? list, out int itemIndex, out UIElement? itemContainer)
    {
        list = null;
        itemIndex = -1;
        itemContainer = null;

        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused is null) return false;

        if (IsDescendantOf(focused, ContinueList)) list = ContinueList;
        else if (IsDescendantOf(focused, DirList)) list = DirList;
        else if (IsDescendantOf(focused, PosterList)) list = PosterList;
        else if (IsDescendantOf(focused, FlatList)) list = FlatList;

        if (list is null) return false;

        var curr = focused;
        while (curr is not null && curr != list)
        {
            if (curr is SelectorItem selectorItem)
            {
                itemContainer = selectorItem;
                itemIndex = list.IndexFromContainer(selectorItem);
                if (itemIndex >= 0)
                {
                    _lastFocusedList = list;
                    _lastFocusedIndex = itemIndex;
                    return true;
                }
            }
            curr = VisualTreeHelper.GetParent(curr);
        }

        if (ReferenceEquals(focused, list) && list.Items.Count > 0)
        {
            itemIndex = 0;
            itemContainer = list.ContainerFromIndex(0) as UIElement;
            _lastFocusedList = list;
            _lastFocusedIndex = itemIndex;
            return true;
        }

        return false;
    }

    private int GetColumnCount(ListViewBase list)
    {
        if (list == FlatList) return 1;
        if (list == ContinueList) return Math.Max(1, list.Items.Count);

        double itemWidth = list == DirList ? 260.0 : 228.0;
        double availableWidth = list.ActualWidth;
        if (availableWidth <= 0) availableWidth = Math.Max(300, ActualWidth - 64);
        int cols = (int)(availableWidth / itemWidth);
        return Math.Max(1, cols);
    }

    private static Point GetContainerPosition(ListViewBase list, UIElement container)
    {
        try
        {
            return container.TransformToVisual(list).TransformPoint(new Point(0, 0));
        }
        catch
        {
            return new Point(0, 0);
        }
    }

    private static T? FindFirstChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var desc = FindFirstChild<T>(child);
            if (desc is not null) return desc;
        }
        return null;
    }

    /// <summary>
    /// Moves keyboard focus to the next visible content list (continue watching, folders, files).
    /// Returns false when focus should go back to the left nav pane.
    /// </summary>
    public bool CycleFocusToNextContentList()
    {
        var lists = GetAvailableContentLists();
        if (lists.Count == 0) return false;

        var current = GetFocusedContentList();
        if (current is null)
        {
            FocusList(lists[0]);
            return true;
        }

        var index = lists.IndexOf(current);
        if (index >= 0 && index + 1 < lists.Count)
        {
            FocusList(lists[index + 1]);
            return true;
        }

        return false;
    }

    private List<ListViewBase> GetAvailableContentLists()
    {
        var lists = new List<ListViewBase>();
        if (ContinuePanel.Visibility == Visibility.Visible && ContinueList.Items.Count > 0)
            lists.Add(ContinueList);
        if (DirList.Visibility == Visibility.Visible && DirList.Items.Count > 0)
            lists.Add(DirList);
        if (PosterList.Visibility == Visibility.Visible && PosterList.Items.Count > 0)
            lists.Add(PosterList);
        else if (FlatList.Visibility == Visibility.Visible && FlatList.Items.Count > 0)
            lists.Add(FlatList);
        return lists;
    }

    private ListViewBase? GetFocusedContentList()
    {
        var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused is null) return null;
        if (IsDescendantOf(focused, ContinueList)) return ContinueList;
        if (IsDescendantOf(focused, DirList)) return DirList;
        if (IsDescendantOf(focused, PosterList)) return PosterList;
        if (IsDescendantOf(focused, FlatList)) return FlatList;
        return null;
    }

    private static void FocusList(ListViewBase list)
    {
        list.Focus(FocusState.Keyboard);
        if (list.Items.Count == 0) return;

        var index = 0;
        var container = list.ContainerFromIndex(index) as Control;
        if (container is null)
        {
            list.ScrollIntoView(list.Items[index]);
            list.UpdateLayout();
            container = list.ContainerFromIndex(index) as Control;
        }

        container?.Focus(FocusState.Keyboard);
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }
}
