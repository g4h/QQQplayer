using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.App.Views;
using QQPlayer.Core.Services;
using QQPlayer.Playback;
using Windows.Graphics;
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
            NavView.MenuItems.Add(new NavigationViewItem
            {
                Tag = "lib:" + lib.Id,
                Content = lib.Name,
                Icon = new FontIcon { Glyph = "\uE8B7", FontFamily = new FontFamily("Segoe Fluent Icons") }
            });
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
            NavView.SelectedItem = NavView.MenuItems[0];
        }
    }

    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag) return;

        if (tag.StartsWith("lib:"))
        {
            CurrentLibraryId = int.Parse(tag["lib:".Length..]);
            ContentFrame.Navigate(typeof(LibraryView));
        }
        else switch (tag)
        {
            case "player":
                ContentFrame.Navigate(typeof(PlayerView));
                break;
            case "newlibrary":
                _ = CreateLibraryAsync();
                break;
            case "settings":
                ContentFrame.Navigate(typeof(SettingsView));
                break;
        }
    }

    private async Task CreateLibraryAsync()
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
        if (result != ContentDialogResult.Primary) return;

        var name = input.Text.Trim();
        if (string.IsNullOrEmpty(name)) return;

        var service = App.Services.Resolve<MediaLibraryService>();
        var created = await service.AddLibraryAsync(name);
        if (created is not null)
        {
            CurrentLibraryId = created.Id;
            await RefreshLibraryMenuAsync();
            ContentFrame.Navigate(typeof(LibraryView));
        }
    }
    public void NavigateToPlayer()
    {
        var playerItem = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == "player");
        if (playerItem is not null) NavView.SelectedItem = playerItem;
    }

    public void NavigateToLibrary()
    {
        var libItem = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string)?.StartsWith("lib:") == true);
        if (libItem is not null) NavView.SelectedItem = libItem;
    }

    /// <summary>Library item activated: resume prompt (if any), start playback, open the player page.</summary>
    public async void PlayItem(LibraryItemViewModel item)
    {
        try
        {
            var library = App.Services.Resolve<MediaLibraryService>();
            var manager = App.Services.Resolve<PlaybackManager>();
            var videoHost = App.Services.Resolve<VideoSurfaceHost>();

            App.Logger?.LogInformation("PlayItem: resolve services");
            var media = await library.GetMediaAsync(item.MediaId);
            if (media is null) return;
            App.Logger?.LogInformation("PlayItem: media={Path}", media.Path);

            videoHost.Attach(manager.Player);
            App.Logger?.LogInformation("PlayItem: attached");
            var resume = await manager.GetResumePointAsync(media);
            App.Logger?.LogInformation("PlayItem: resume={Resume}", resume);
            // Resume silently: seek to the last position, or start from the beginning.
            var start = resume ?? 0.0;

            App.Logger?.LogInformation("PlayItem: starting playback at {Start}", start);
            await manager.StartPlaybackAsync(media, start);
            App.Logger?.LogInformation("PlayItem: started, navigating");
            NavigateToPlayer();
            App.Logger?.LogInformation("PlayItem: navigated");
        }
        catch (Exception ex)
        {
            App.Logger?.LogError(ex, "PlayItem failed");
        }
    }

    /// <summary>Self-test entry: plays a path through the real playback pipeline (diagnostics).</summary>
    public async void AutoPlay(string path)
    {
        try
        {
            var manager = App.Services.Resolve<PlaybackManager>();
            var videoHost = App.Services.Resolve<VideoSurfaceHost>();
            videoHost.Attach(manager.Player);
            var media = new QQPlayer.Data.Entities.MediaFile
            {
                Id = 0,
                Path = path,
                FileName = System.IO.Path.GetFileName(path),
                Ext = System.IO.Path.GetExtension(path)
            };
            await manager.StartPlaybackAsync(media, 0);
            NavigateToPlayer();
            // Simulate the user's mouse resting over the video window (input hit-test).
            Task.Run(() =>
            {
                Thread.Sleep(1500);
                MoveCursorToWindowCenter();
            });
        }
        catch (Exception ex)
        {
            App.Logger?.LogError(ex, "AutoPlay failed");
        }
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
