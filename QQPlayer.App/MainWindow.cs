using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.App.Views;
using QQPlayer.Core.Policies;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;
using QQPlayer.Playback;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace QQPlayer.App;

public sealed partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    private bool _fullscreen;

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();
        Title = "Qplayer";

        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new SizeInt32(1280, 800));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }
    }

    public IntPtr Hwnd => WindowNative.GetWindowHandle(this);

    /// <summary>Root grid (public accessor for page-level keyboard routing).</summary>
    public Grid Root => RootGrid;

    /// <summary>The library currently shown in the library page.</summary>
    public int CurrentLibraryId { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var exeTime = System.IO.File.GetLastWriteTime(typeof(App).Assembly.Location);
        VersionLabel.Text = "build " + exeTime.ToString("yyyyMMdd-HHmmss");
        await RefreshLibraryMenuAsync();
    }

    /// <summary>Rebuilds the left nav with one item per media library, then player.</summary>
    public async Task RefreshLibraryMenuAsync()
    {
        var library = App.Services.Resolve<MediaLibraryService>();
        var libraries = await library.GetLibrariesAsync();

        NavView.MenuItems.Clear();
        foreach (var lib in libraries)
        {
            var item = new NavigationViewItem
            {
                Tag = "lib:" + lib.Id,
                Content = lib.Name,
                Icon = new FontIcon { Glyph = "\uE8B7", FontFamily = new FontFamily("Segoe Fluent Icons") }
            };
            var flyout = new MenuFlyout();
            var rename = new MenuFlyoutItem { Text = "重命名" };
            var libId = lib.Id;
            var libName = lib.Name;
            rename.Click += (_, _) => _ = RenameLibraryAsync(libId, libName);
            var delete = new MenuFlyoutItem { Text = "删除" };
            delete.Click += (_, _) => _ = DeleteLibraryAsync(libId, libName);
            flyout.Items.Add(rename);
            flyout.Items.Add(delete);
            item.ContextFlyout = flyout;
            NavView.MenuItems.Add(item);
        }
        NavView.MenuItems.Add(new NavigationViewItem
        {
            Tag = "player",
            Content = "播放",
            Icon = new FontIcon { Glyph = "\uE714", FontFamily = new FontFamily("Segoe Fluent Icons") }
        });

        if (CurrentLibraryId == 0 && libraries.Count > 0)
        {
            CurrentLibraryId = libraries[0].Id;
        }
        if (NavView.SelectedItem is null && NavView.MenuItems.Count > 0)
        {
            var match = NavView.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(i => i.Tag as string == "lib:" + CurrentLibraryId);
            NavView.SelectedItem = match ?? NavView.MenuItems[0];
        }
    }

    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNav) return;
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag) return;

        if (tag.StartsWith("lib:"))
        {
            CurrentLibraryId = int.Parse(tag["lib:".Length..]);
            if (ContentFrame.Content is LibraryView libraryPage)
            {
                // Cached page stays on screen; Loaded will not fire again.
                libraryPage.ShowLibrary(CurrentLibraryId);
            }
            else
            {
                ContentFrame.Navigate(typeof(LibraryView));
            }
        }
        else switch (tag)
        {
            case "player":
                ContentFrame.Navigate(typeof(PlayerView));
                break;
            case "newlibrary":
                _ = CreateLibraryAsync(sender.SelectedItem);
                break;
            case "settings":
                ContentFrame.Navigate(typeof(SettingsView));
                break;
        }
    }

    private async Task CreateLibraryAsync(object? previousSelection)
    {
        var input = new TextBox { PlaceholderText = "媒体库名称" };
        var dialog = new ContentDialog
        {
            Title = "新建媒体库",
            Content = input,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            XamlRoot = Content.XamlRoot
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            if (previousSelection is not null) NavView.SelectedItem = previousSelection;
            return;
        }

        var name = input.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            if (previousSelection is not null) NavView.SelectedItem = previousSelection;
            return;
        }

        var service = App.Services.Resolve<MediaLibraryService>();
        var created = await service.AddLibraryAsync(name);
        if (created is not null)
        {
            CurrentLibraryId = created.Id;
            await RefreshLibraryMenuAsync();
            ContentFrame.Navigate(typeof(LibraryView));
        }
        else if (previousSelection is not null)
        {
            NavView.SelectedItem = previousSelection;
        }
    }

    private async Task RenameLibraryAsync(int id, string currentName)
    {
        var input = new TextBox { Text = currentName };
        var dialog = new ContentDialog
        {
            Title = "重命名媒体库",
            Content = input,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            XamlRoot = Content.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = input.Text.Trim();
        if (string.IsNullOrEmpty(name)) return;
        await App.Services.Resolve<MediaLibraryService>().RenameLibraryAsync(id, name);
        await RefreshLibraryMenuAsync();
    }

    private async Task DeleteLibraryAsync(int id, string name)
    {
        var dialog = new ContentDialog
        {
            Title = "删除媒体库",
            Content = $"确定删除「{name}」？其中的文件夹索引会一并移除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        await App.Services.Resolve<MediaLibraryService>().RemoveLibraryAsync(id);
        if (CurrentLibraryId == id) CurrentLibraryId = 0;
        await RefreshLibraryMenuAsync();
        if (NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string)?.StartsWith("lib:") == true) is { } first)
            NavView.SelectedItem = first;
    }
    public void NavigateToPlayer()
    {
        var playerItem = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == "player");
        if (playerItem is not null) NavView.SelectedItem = playerItem;
    }

    private bool _suppressNav;

    /// <summary>Returns to the library page the user came from (same library + directory).</summary>
    public void NavigateToLibrary()
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
            SelectLibraryNavItem(CurrentLibraryId, suppress: true);
            return;
        }
        SelectLibraryNavItem(CurrentLibraryId, suppress: false);
    }

    private void SelectLibraryNavItem(int libraryId, bool suppress)
    {
        var match = NavView.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(i => i.Tag as string == "lib:" + libraryId)
            ?? NavView.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(i => (i.Tag as string)?.StartsWith("lib:") == true);
        if (match is null) return;
        _suppressNav = suppress;
        try { NavView.SelectedItem = match; }
        finally { _suppressNav = false; }
    }

    /// <summary>Library item activated: resume silently from the last position.</summary>
    public async void PlayItem(LibraryItemViewModel item)
    {
        try
        {
            var library = App.Services.Resolve<MediaLibraryService>();
            var media = await library.GetMediaAsync(item.MediaId);
            if (media is null) return;
            var resume = await App.Services.Resolve<PlaybackManager>().GetResumePointAsync(media);
            await PlayMediaAsync(media, resume ?? 0);
        }
        catch (Exception ex)
        {
            App.Logger?.LogError(ex, "PlayItem failed");
        }
    }

    public async Task PlayMediaAsync(MediaFile media, double startPosition)
    {
        var manager = App.Services.Resolve<PlaybackManager>();
        var videoHost = App.Services.Resolve<VideoSurfaceHost>();
        videoHost.Attach(manager.Player);
        await manager.StartPlaybackAsync(media, startPosition);
        NavigateToPlayer();
    }

    public async void PlayPath(string path)
    {
        try
        {
            if (!File.Exists(path) || !MediaFilePolicy.IsSupportedFile(path)) return;
            var library = App.Services.Resolve<MediaLibraryService>();
            var manager = App.Services.Resolve<PlaybackManager>();
            var media = await library.GetMediaByPathAsync(path);
            if (media is null)
            {
                media = new MediaFile
                {
                    Id = 0,
                    Path = path,
                    FileName = System.IO.Path.GetFileName(path),
                    Ext = System.IO.Path.GetExtension(path)
                };
                await PlayMediaAsync(media, 0);
                return;
            }
            var resume = await manager.GetResumePointAsync(media);
            await PlayMediaAsync(media, resume ?? 0);
        }
        catch (Exception ex)
        {
            App.Logger?.LogError(ex, "PlayPath failed");
        }
    }

    public async void OpenFilePicker()
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.VideosLibrary
        };
        foreach (var ext in MediaFilePolicy.SupportedExtensions)
            picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, Hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is not null) PlayPath(file.Path);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.StorageItems)
            ? DataPackageOperation.Copy
            : DataPackageOperation.None;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault(f => MediaFilePolicy.IsSupportedFile(f.Path));
        if (file is not null) PlayPath(file.Path);
    }

    /// <summary>Self-test entry: plays a path through the real playback pipeline (diagnostics).</summary>
    public void AutoPlay(string path)
    {
        PlayPath(path);
        Task.Run(() =>
        {
            Thread.Sleep(1500);
            MoveCursorToWindowCenter();
        });
    }

    private void MoveCursorToWindowCenter()
    {
        try
        {
            GetWindowRect(Hwnd, out var rect);
            SetCursorPos((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        }
        catch
        {
        }
    }

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }

    public event Action? FullscreenChanged;

    public void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            NavView.IsPaneVisible = false;
            _fullscreen = true;
        }
        else
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            NavView.IsPaneVisible = true;
            _fullscreen = false;
        }
        FullscreenChanged?.Invoke();
    }

    public bool IsFullscreen => _fullscreen;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
