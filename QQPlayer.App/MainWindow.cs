using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.App.Views;
using QQPlayer.Core.Jellyfin;
using QQPlayer.Core.Policies;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;
using QQPlayer.Playback;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace QQPlayer.App;

public sealed partial class MainWindow : Window
{
    public static MainWindow? Instance { get; private set; }

    private bool _fullscreen;
    private readonly SemaphoreSlim _menuGate = new(1, 1);
    private string? _libraryMenuSignature;
    private const int GWL_WNDPROC = -4;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_NCLBUTTONUP = 0x00A2;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_NCLBUTTONDOWN = 0x00A1;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private WndProcDelegate? _mainProc;
    private IntPtr _mainBaseProc;

    private int _normalWidth = 1280;
    private int _normalHeight = 800;
    private int? _normalX;
    private int? _normalY;
    private bool _wasMaximizedBeforeFullscreen;

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();
        Title = "QQQplayer";

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = new MicaBackdrop();
        RootGrid.RequestedTheme = ThemeManager.CurrentSkin.IsLight ? ElementTheme.Light : ElementTheme.Dark;

        var settingsStore = App.Services.Resolve<SettingsStore>();
        var settings = settingsStore.Load();
        var width = Math.Clamp(settings.WindowWidth, 800, 7680);
        var height = Math.Clamp(settings.WindowHeight, 600, 4320);
        AppWindow.Resize(new SizeInt32(width, height));

        bool positionApplied = false;
        if (settings.WindowPositionX is { } x && settings.WindowPositionY is { } y
            && x > -10000 && y > -10000)
        {
            var targetRect = new RectInt32(x, y, width, height);
            var displayArea = DisplayArea.GetFromRect(targetRect, DisplayAreaFallback.None);
            if (displayArea != null)
            {
                var work = displayArea.WorkArea;
                var clampedX = Math.Clamp(x, work.X - width + 100, work.X + work.Width - 100);
                var clampedY = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - 50));
                AppWindow.Move(new PointInt32(clampedX, clampedY));
                positionApplied = true;
            }
        }

        if (!positionApplied)
        {
            CenterWindowOnDisplay(width, height);
        }

        _normalWidth = width;
        _normalHeight = height;
        _normalX = AppWindow.Position.X;
        _normalY = AppWindow.Position.Y;

        if (settings.WindowPositionX is null || settings.WindowPositionX <= -10000 ||
            settings.WindowPositionY is null || settings.WindowPositionY <= -10000 ||
            settings.WindowWidth < 800 || settings.WindowHeight < 600)
        {
            settings.WindowWidth = _normalWidth;
            settings.WindowHeight = _normalHeight;
            settings.WindowPositionX = _normalX;
            settings.WindowPositionY = _normalY;
            try { settingsStore.Save(settings); } catch { }
        }

        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (System.IO.File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter && settings.IsMaximized)
        {
            presenter.Maximize();
        }

        AppWindow.Changed += OnAppWindowChanged;

        AppWindow.Closing += (_, _) =>
        {
            try
            {
                var s = settingsStore.Load();
                if (AppWindow.Presenter is OverlappedPresenter pres)
                {
                    if (pres.State == OverlappedPresenterState.Maximized)
                    {
                        s.IsMaximized = true;
                    }
                    else if (pres.State == OverlappedPresenterState.Restored)
                    {
                        s.IsMaximized = false;
                        var pos = AppWindow.Position;
                        var size = AppWindow.Size;
                        if (pos.X > -10000 && pos.Y > -10000 && size.Width >= 400 && size.Height >= 300)
                        {
                            _normalX = pos.X;
                            _normalY = pos.Y;
                            _normalWidth = size.Width;
                            _normalHeight = size.Height;
                        }
                    }

                    if (_normalWidth >= 800 && _normalHeight >= 600
                        && _normalX.HasValue && _normalY.HasValue
                        && _normalX.Value > -10000 && _normalY.Value > -10000)
                    {
                        s.WindowWidth = _normalWidth;
                        s.WindowHeight = _normalHeight;
                        s.WindowPositionX = _normalX.Value;
                        s.WindowPositionY = _normalY.Value;
                    }
                }
                settingsStore.Save(s);
            }
            catch { }
        };

        _mainProc = MainWndProc;
        _mainBaseProc = GetWindowLongPtr(Hwnd, GWL_WNDPROC);
        _ = SetWindowLongPtr(Hwnd, GWL_WNDPROC, Marshal.GetFunctionPointerForDelegate(_mainProc));
        Closed += OnMainWindowClosed;

        RootGrid.PreviewKeyDown += OnRootPreviewKeyDown;
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        try
        {
            if (_mainBaseProc != IntPtr.Zero)
            {
                _ = SetWindowLongPtr(Hwnd, GWL_WNDPROC, _mainBaseProc);
                _mainBaseProc = IntPtr.Zero;
            }
            _mainProc = null;
        }
        catch { }

        try { ThemeManager.SkinChanged -= OnSkinChanged; } catch { }
        try
        {
            if (App.Services is not null)
                App.Services.Resolve<MediaLibraryService>().LibraryChanged -= OnLibraryChanged;
        }
        catch { }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
        {
            if (sender.Presenter is OverlappedPresenter pres
                && pres.State == OverlappedPresenterState.Restored
                && !_fullscreen)
            {
                var pos = sender.Position;
                var size = sender.Size;
                if (pos.X > -10000 && pos.Y > -10000 && size.Width >= 400 && size.Height >= 300)
                {
                    _normalX = pos.X;
                    _normalY = pos.Y;
                    _normalWidth = size.Width;
                    _normalHeight = size.Height;
                }
            }
            WindowBoundsChanged?.Invoke();
        }
    }

    private void CenterWindowOnDisplay(int? targetWidth = null, int? targetHeight = null)
    {
        var w = targetWidth ?? AppWindow.Size.Width;
        var h = targetHeight ?? AppWindow.Size.Height;
        if (w < 800) w = 800;
        if (h < 600) h = 600;

        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)
                      ?? DisplayArea.Primary;
        if (display != null)
        {
            var work = display.WorkArea;
            var cx = work.X + Math.Max(0, (work.Width - w) / 2);
            var cy = work.Y + Math.Max(0, (work.Height - h) / 2);
            AppWindow.Move(new PointInt32(cx, cy));
        }
    }

    private IntPtr MainWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_fullscreen && (msg == WM_LBUTTONUP || msg == WM_NCLBUTTONUP || msg == WM_LBUTTONDOWN || msg == WM_NCLBUTTONDOWN))
        {
            if (GetCursorPos(out var pt) && GetWindowRect(Hwnd, out var rect))
            {
                if (pt.X >= rect.Right - 200 && pt.Y <= rect.Top + 70)
                {
                    if (msg == WM_LBUTTONUP || msg == WM_NCLBUTTONUP)
                    {
                        _ = DispatcherQueue.TryEnqueue(async () =>
                        {
                            try
                            {
                                var flashEngine = App.Services.Resolve<FlashPlaybackEngine>();
                                if (flashEngine.IsActive)
                                    await flashEngine.StopAsync();
                                await App.Services.Resolve<PlaybackManager>().StopAsync();
                                if (_fullscreen) ToggleFullscreen();
                                NavigateToLibrary();
                            }
                            catch (Exception ex)
                            {
                                App.Logger?.LogWarning(ex, "Fullscreen exit-to-library click failed");
                            }
                        });
                    }
                    return IntPtr.Zero;
                }
            }
        }
        return CallWindowProc(_mainBaseProc, hWnd, msg, wParam, lParam);
    }

    public IntPtr Hwnd => WindowNative.GetWindowHandle(this);

    /// <summary>Root grid (public accessor for page-level keyboard routing).</summary>
    public Grid Root => RootGrid;

    /// <summary>The library currently shown in the library page.</summary>
    public int CurrentLibraryId { get; private set; }
    public string? CurrentJellyfinViewId { get; private set; }
    public string CurrentJellyfinViewName { get; private set; } = "Jellyfin";

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var ver = typeof(App).Assembly.GetName().Version;
        var verStr = ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v2.3.0";
        if (PaneVersionText is not null)
            PaneVersionText.Text = $"{verStr}";

        try
        {
            // The shell is shown before the database/mpv/services finish coming up.
            await App.Initialization;

            var library = App.Services.Resolve<MediaLibraryService>();
            library.LibraryChanged -= OnLibraryChanged;
            library.LibraryChanged += OnLibraryChanged;

            ThemeManager.SkinChanged -= OnSkinChanged;
            ThemeManager.SkinChanged += OnSkinChanged;

            await RefreshLibraryMenuAsync();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Main window initialization failed");
        }
    }

    private void OnSkinChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                RootGrid.RequestedTheme = ThemeManager.CurrentSkin.IsLight ? ElementTheme.Light : ElementTheme.Dark;
                if (Application.Current.Resources.TryGetValue("WindowBackgroundBrush", out var wbg))
                    RootGrid.Background = (Brush)wbg;
                if (Application.Current.Resources.TryGetValue("TitleBarBackgroundBrush", out var tbg))
                    AppTitleBar.Background = (Brush)tbg;
                if (Application.Current.Resources.TryGetValue("NavPaneBackgroundBrush", out var nbg))
                    NavView.Background = (Brush)nbg;
            }
            catch (Exception ex)
            {
                App.Logger?.LogWarning(ex, "Apply skin failed");
            }
        });
    }

    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                await RefreshLibraryMenuAsync();
            }
            catch (Exception ex)
            {
                App.Logger?.LogWarning(ex, "Refresh library menu failed");
            }
        });
    }

    private int _jfMenuRefreshInFlight;

    /// <summary>Rebuilds the left nav with one item per media library, then player.</summary>
    public async Task RefreshLibraryMenuAsync()
    {
        await _menuGate.WaitAsync();
        try
        {
            var previousTag = (NavView.SelectedItem as NavigationViewItem)?.Tag as string;
            if (string.IsNullOrEmpty(previousTag))
            {
                if (ContentFrame.Content is HomeView) previousTag = "home";
                else if (ContentFrame.Content is FavoritesView) previousTag = "favorites";
                else if (ContentFrame.Content is PlayerView) previousTag = "player";
                else if (!string.IsNullOrEmpty(CurrentJellyfinViewId)) previousTag = "jf:" + CurrentJellyfinViewId;
                else if (CurrentLibraryId > 0) previousTag = "lib:" + CurrentLibraryId;
            }

            var library = App.Services.Resolve<MediaLibraryService>();
            var librariesTask = library.GetLibrariesAsync();
            var favFoldersTask = library.GetFavoriteFoldersAsync();
            await Task.WhenAll(librariesTask, favFoldersTask);
            var libraries = await librariesTask;
            var favFolders = await favFoldersTask;

            IReadOnlyList<QQPlayer.Core.Jellyfin.JellyfinView>? jfViews = null;
            try
            {
                var jellyfin = App.Services.Resolve<JellyfinClient>();
                if (jellyfin.IsConnected)
                {
                    jfViews = jellyfin.TryGetCachedViews();
                    if (jfViews is null && Interlocked.CompareExchange(ref _jfMenuRefreshInFlight, 1, 0) == 0)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var fetched = await jellyfin.GetViewsAsync().ConfigureAwait(false);
                                if (fetched.Count > 0)
                                    DispatcherQueue.TryEnqueue(() => _ = RefreshLibraryMenuAsync());
                            }
                            catch
                            {
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _jfMenuRefreshInFlight, 0);
                            }
                        });
                    }
                }
            }
            catch
            {
            }

            var signature = string.Join('\n',
                libraries.Select(l => $"lib:{l.Id}|{l.Name}|{l.ShowOnHome}")
                    .Concat(favFolders.Select(f => $"fav:{f.LibraryId}|{f.Path}|{f.Name}"))
                    .Concat((jfViews ?? []).Select(v => $"jf:{v.Id}|{v.Name}")));
            if (signature == _libraryMenuSignature && NavView.MenuItems.Count > 0)
                return;
            _libraryMenuSignature = signature;

            _suppressNav = true;
            try
            {
                NavView.MenuItems.Clear();

                var textBrush = Application.Current.Resources.TryGetValue("TextPrimaryBrush", out var tb) && tb is Brush b ? b : null;

                // 1. Home / Overview Item
                var homeItem = new NavigationViewItem
                {
                    Tag = "home",
                    Content = "首页",
                    Icon = new FontIcon { Glyph = "\uE80F", FontFamily = ThemeManager.SymbolFontFamily }
                };
                if (textBrush != null) homeItem.Foreground = textBrush;
                NavView.MenuItems.Add(homeItem);

                // 1.5 Favorites Item (收藏夹)
                var favoritesItem = new NavigationViewItem
                {
                    Tag = "favorites",
                    Content = "收藏夹",
                    Icon = new FontIcon
                    {
                        Glyph = "\uE735",
                        FontFamily = ThemeManager.SymbolFontFamily,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11))
                    }
                };
                if (textBrush != null) favoritesItem.Foreground = textBrush;

                foreach (var fav in favFolders)
                {
                    var favSubItem = new NavigationViewItem
                    {
                        Tag = $"fav:{fav.LibraryId}|{fav.Path}",
                        Content = fav.Name,
                        Icon = new FontIcon { Glyph = "\uE8B7", FontFamily = ThemeManager.SymbolFontFamily }
                    };
                    if (textBrush != null) favSubItem.Foreground = textBrush;
                    var flyout = new MenuFlyout();
                    var unfav = new MenuFlyoutItem
                    {
                        Text = "取消收藏",
                        Icon = new FontIcon { Glyph = "\uE735", FontFamily = ThemeManager.SymbolFontFamily }
                    };
                    var p = fav.Path;
                    var lid = fav.LibraryId;
                    unfav.Click += async (_, _) =>
                    {
                        try
                        {
                            await library.ToggleFavoriteFolderAsync(lid, p);
                            await RefreshLibraryMenuAsync();
                        }
                        catch (Exception ex)
                        {
                            App.Logger?.LogWarning(ex, "Unfavorite folder failed");
                        }
                    };
                    flyout.Items.Add(unfav);
                    favSubItem.ContextFlyout = flyout;
                    favoritesItem.MenuItems.Add(favSubItem);
                }
                NavView.MenuItems.Add(favoritesItem);

                // 2. Individual Media Libraries
                foreach (var lib in libraries)
                {
                    var item = new NavigationViewItem
                    {
                        Tag = "lib:" + lib.Id,
                        Content = lib.Name,
                        Icon = new FontIcon { Glyph = "\uE8B7", FontFamily = ThemeManager.SymbolFontFamily }
                    };
                    if (textBrush != null) item.Foreground = textBrush;
                    var flyout = new MenuFlyout();
                    var libId = lib.Id;
                    var libName = lib.Name;
                    var showOnHome = lib.ShowOnHome;

                    var toggleHome = new MenuFlyoutItem
                    {
                        Text = showOnHome ? "不在首页显示" : "在首页显示",
                        Icon = new FontIcon { Glyph = showOnHome ? "\uED1A" : "\uE890", FontFamily = ThemeManager.SymbolFontFamily }
                    };
                    toggleHome.Click += async (_, _) =>
                    {
                        try
                        {
                            await library.SetLibraryShowOnHomeAsync(libId, !showOnHome);
                            await RefreshLibraryMenuAsync();
                        }
                        catch (Exception ex)
                        {
                            App.Logger?.LogWarning(ex, "Toggle show-on-home failed");
                        }
                    };

                    var rename = new MenuFlyoutItem { Text = "重命名" };
                    rename.Click += (_, _) => _ = RenameLibraryAsync(libId, libName);
                    var delete = new MenuFlyoutItem { Text = "删除" };
                    delete.Click += (_, _) => _ = DeleteLibraryAsync(libId, libName);

                    flyout.Items.Add(toggleHome);
                    flyout.Items.Add(new MenuFlyoutSeparator());
                    flyout.Items.Add(rename);
                    flyout.Items.Add(delete);
                    item.ContextFlyout = flyout;
                    NavView.MenuItems.Add(item);
                }

                if (jfViews is not null)
                {
                    foreach (var view in jfViews)
                    {
                        var jfItem = new NavigationViewItem
                        {
                            Tag = "jf:" + view.Id,
                            Content = view.Name,
                            Icon = CreateJellyfinIcon()
                        };
                        if (textBrush != null) jfItem.Foreground = textBrush;
                        NavView.MenuItems.Add(jfItem);
                    }
                }

                var newLibItem = new NavigationViewItem
                {
                    Tag = "newlibrary",
                    Content = "新建媒体库",
                    Icon = new FontIcon { Glyph = "\uE710", FontFamily = ThemeManager.SymbolFontFamily }
                };
                if (textBrush != null) newLibItem.Foreground = textBrush;
                NavView.MenuItems.Add(newLibItem);

                var playerItem = new NavigationViewItem
                {
                    Tag = "player",
                    Content = "播放器",
                    Icon = new FontIcon { Glyph = "\uE768", FontFamily = ThemeManager.SymbolFontFamily }
                };
                if (textBrush != null) playerItem.Foreground = textBrush;
                NavView.MenuItems.Add(playerItem);

                NavigationViewItem? selected = null;
                if (!string.IsNullOrEmpty(previousTag))
                {
                    selected = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == previousTag);
                }
                NavView.SelectedItem = selected ?? homeItem;

                if (ContentFrame.Content == null)
                {
                    var targetTag = (NavView.SelectedItem as NavigationViewItem)?.Tag as string ?? "home";
                    NavigateByTag(targetTag, (NavView.SelectedItem as NavigationViewItem)?.Content);
                }
            }
            finally
            {
                _suppressNav = false;
            }
        }
        finally
        {
            _menuGate.Release();
        }
    }

    private void OnSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNav) return;
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag) return;
        NavigateByTag(tag, item.Content);
    }

    private void NavigateByTag(string tag, object? itemContent = null)
    {
        if (tag == "home")
        {
            if (ContentFrame.Content is not HomeView)
                ContentFrame.Navigate(typeof(HomeView));
        }
        else if (tag == "favorites")
        {
            if (ContentFrame.Content is not FavoritesView)
                ContentFrame.Navigate(typeof(FavoritesView));
        }
        else if (tag.StartsWith("fav:"))
        {
            var rest = tag["fav:".Length..];
            var bar = rest.IndexOf('|');
            var libId = bar >= 0 && int.TryParse(rest[..bar], out var id) ? id : 0;
            var path = bar >= 0 ? rest[(bar + 1)..] : rest;
            NavigateToLibrary(libId, path);
        }
        else if (tag.StartsWith("lib:"))
        {
            CurrentLibraryId = int.Parse(tag["lib:".Length..]);
            CurrentJellyfinViewId = null;
            if (ContentFrame.Content is LibraryView libraryPage)
                libraryPage.ShowLibrary(CurrentLibraryId);
            else
                ContentFrame.Navigate(typeof(LibraryView));
        }
        else if (tag.StartsWith("jf:"))
        {
            CurrentJellyfinViewId = tag[3..];
            CurrentJellyfinViewName = itemContent?.ToString() ?? "Jellyfin";
            if (ContentFrame.Content is LibraryView jfPage)
                jfPage.ShowJellyfin(CurrentJellyfinViewId, CurrentJellyfinViewName);
            else
                ContentFrame.Navigate(typeof(LibraryView));
        }
        else switch (tag)
        {
            case "player":
                if (ContentFrame.Content is not PlayerView)
                    ContentFrame.Navigate(typeof(PlayerView));
                break;
            case "newlibrary":
                _ = CreateLibraryAsync(NavView.SelectedItem);
                break;
            case "settings":
                if (ContentFrame.Content is not SettingsView)
                    ContentFrame.Navigate(typeof(SettingsView));
                break;
        }
    }

    public void NavigateToHome()
    {
        var homeItem = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string) == "home");
        if (homeItem is not null)
            NavView.SelectedItem = homeItem;
        else
            ContentFrame.Navigate(typeof(HomeView));
    }

    public void NavigateToLibrary(int libraryId, string initialDirectory = "")
    {
        CurrentLibraryId = libraryId;
        CurrentJellyfinViewId = null;
        var item = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string) == "lib:" + libraryId);
        if (item is not null && !Equals(item, NavView.SelectedItem))
        {
            _suppressNav = true;
            try { NavView.SelectedItem = item; }
            finally { _suppressNav = false; }
        }

        if (ContentFrame.Content is LibraryView libraryPage)
            libraryPage.ShowLibrary(CurrentLibraryId, initialDirectory);
        else
        {
            ContentFrame.Navigate(typeof(LibraryView));
            if (ContentFrame.Content is LibraryView freshPage)
                freshPage.ShowLibrary(CurrentLibraryId, initialDirectory);
        }
    }

    public void NavigateToJellyfin(string viewId, string viewName)
    {
        var item = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string) == "jf:" + viewId);
        if (item is not null)
        {
            _suppressNav = true;
            try { NavView.SelectedItem = item; }
            finally { _suppressNav = false; }
        }
        else
        {
            CurrentJellyfinViewId = viewId;
            CurrentJellyfinViewName = viewName;
            if (ContentFrame.Content is LibraryView jfPage)
                jfPage.ShowJellyfin(CurrentJellyfinViewId, CurrentJellyfinViewName);
            else
                ContentFrame.Navigate(typeof(LibraryView));
        }
    }

    public void ShowCreateLibraryDialog() => _ = CreateLibraryAsync(NavView.SelectedItem);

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
        ThemeManager.ApplyToDialog(dialog);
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
            if (NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string) == "lib:" + created.Id) is { } createdItem)
                NavView.SelectedItem = createdItem;
        }
        else if (previousSelection is not null)
        {
            NavView.SelectedItem = previousSelection;
        }
    }

    private async Task RenameLibraryAsync(int id, string oldName)
    {
        var input = new TextBox { Text = oldName, PlaceholderText = "媒体库名称" };
        var dialog = new ContentDialog
        {
            Title = "重命名媒体库",
            Content = input,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            XamlRoot = Content.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = input.Text.Trim();
        if (string.IsNullOrEmpty(name) || name == oldName) return;

        await App.Services.Resolve<MediaLibraryService>().RenameLibraryAsync(id, name);
        await RefreshLibraryMenuAsync();
    }

    private async Task DeleteLibraryAsync(int id, string name)
    {
        var dialog = new ContentDialog
        {
            Title = "删除媒体库",
            Content = $"确定要删除媒体库「{name}」吗？媒体库中的文件索引将被移除，本地文件不会被删除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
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

    public void ClosePlayerChrome()
    {
        if (ContentFrame.Content is PlayerView player)
            player.CloseOverlays();
    }

    public void NavigateToSettings()
    {
        if (NavView.SettingsItem is NavigationViewItem sItem)
            NavView.SelectedItem = sItem;
        else
            NavigateByTag("settings");
    }

    private bool _suppressNav;

    /// <summary>Returns to the previous page (or library page) the user came from.</summary>
    public void NavigateToLibrary()
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
            SelectNavForCurrentPage(suppress: true);
            return;
        }
        SelectNavForCurrentPage(suppress: false);
    }

    private void SelectNavForCurrentPage(bool suppress)
    {
        NavigationViewItem? match = null;
        if (ContentFrame.Content is HomeView)
        {
            match = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == "home");
        }
        else if (ContentFrame.Content is FavoritesView)
        {
            match = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == "favorites");
        }
        else if (ContentFrame.Content is SettingsView)
        {
            if (NavView.SettingsItem is NavigationViewItem sItem) match = sItem;
        }
        else if (!string.IsNullOrEmpty(CurrentJellyfinViewId))
        {
            match = NavView.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(i => i.Tag as string == "jf:" + CurrentJellyfinViewId);
        }
        else if (CurrentLibraryId > 0)
        {
            match = NavView.MenuItems.OfType<NavigationViewItem>()
                .FirstOrDefault(i => i.Tag as string == "lib:" + CurrentLibraryId);
        }

        match ??= NavView.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(i => (i.Tag as string)?.StartsWith("lib:") == true)
            ?? NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == "home");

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
            var manager = App.Services.Resolve<PlaybackManager>();
            var flashEngine = App.Services.Resolve<FlashPlaybackEngine>();

            if (item.Source == JellyfinClient.SourceName && !string.IsNullOrEmpty(item.ExternalId))
            {
                var libraryVm = App.Services.Resolve<LibraryViewModel>();
                var queue = App.Services.Resolve<PlaybackQueueService>();
                var jellyfin = App.Services.Resolve<JellyfinClient>();

                var jellyfinItems = libraryVm.Items
                    .Where(i => i.Source == JellyfinClient.SourceName && !string.IsNullOrEmpty(i.ExternalId))
                    .ToList();
                var queueFiles = jellyfinItems.Select(i => new MediaFile
                {
                    Id = 0,
                    ExternalId = i.ExternalId,
                    FileName = i.FileName,
                    Ext = i.Ext,
                    Path = string.IsNullOrEmpty(i.Path) ? i.ExternalId! : i.Path
                }).ToList();

                var currentIndex = queueFiles.FindIndex(f => f.ExternalId == item.ExternalId);
                if (queueFiles.Count > 0 && currentIndex >= 0)
                {
                    queue.SetQueue(queueFiles, currentIndex);
                }
                else
                {
                    var jfVm = App.Services.Resolve<PlayerViewModel>();
                    _ = LoadJellyfinSiblingQueueAsync(jellyfin, queue, jfVm, item.ExternalId, jfVm.PlayGeneration);
                }

                var media = new MediaFile
                {
                    Id = 0,
                    ExternalId = item.ExternalId,
                    Path = item.Path,
                    FileName = item.FileName,
                    Ext = item.Ext
                };
                await PlayMediaAsync(media, 0);
                return;
            }

            manager.Player.SetHttpHeaders(null);
            var library = App.Services.Resolve<MediaLibraryService>();
            var local = await library.GetMediaAsync(item.MediaId);
            if (local is null) return;
            var localResume = await manager.GetResumePointAsync(local);
            await PlayMediaAsync(local, localResume ?? 0);
        }
        catch (Exception ex)
        {
            App.Logger?.LogError(ex, "PlayItem failed");
        }
    }

    public async Task PlayMediaAsync(MediaFile media, double startPosition)
    {
        var manager = App.Services.Resolve<PlaybackManager>();
        var flashEngine = App.Services.Resolve<FlashPlaybackEngine>();
        var vm = App.Services.Resolve<PlayerViewModel>();
        var generation = vm.PlayGeneration;
        vm.IsLoading = true;
        vm.HasError = false;
        vm.ErrorMessage = string.Empty;

        if (generation != vm.PlayGeneration) return;

        if (string.Equals(media.Ext, ".swf", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await manager.StopAsync();
                if (generation != vm.PlayGeneration) return;
                var videoHost = App.Services.Resolve<VideoSurfaceHost>();
                videoHost.Hide();
                vm.IsFlashActive = true;
                vm.HasError = false;
                vm.ErrorMessage = string.Empty;
                vm.CurrentTitle = media.FileName;
                vm.Position = startPosition;
                vm.HasMedia = true;
                NavigateToPlayer();
                if (ContentFrame.Content is PlayerView flashPage)
                    await flashPage.EnsureFlashEngineAsync();
                if (generation != vm.PlayGeneration) return;
                await flashEngine.StartPlaybackAsync(media, startPosition);
            }
            catch (Exception ex)
            {
                App.Logger?.LogError(ex, "SWF playback failed");
                vm.IsLoading = false;
                vm.HasError = true;
                vm.ErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? "Flash 动画加载失败" : ex.Message;
            }
            return;
        }

        if (!string.IsNullOrEmpty(media.ExternalId))
        {
            try
            {
                if (flashEngine.IsActive)
                    await flashEngine.StopAsync();
                if (generation != vm.PlayGeneration) return;

                var jellyfin = App.Services.Resolve<JellyfinClient>();
                var playbackTask = jellyfin.ResolvePlaybackAsync(media.ExternalId);
                var resumeTask = startPosition > 0
                    ? Task.FromResult<double?>(null)
                    : manager.GetResumePointAsync(jellyfin.Progress, media.ExternalId);
                await Task.WhenAll(playbackTask, resumeTask);
                var playback = await playbackTask;
                var resume = await resumeTask;
                if (generation != vm.PlayGeneration) return;

                manager.Player.SetHttpHeaders(jellyfin.GetPlaybackHttpHeaderFields());

                media.Path = playback.Url;
                var videoHost = App.Services.Resolve<VideoSurfaceHost>();
                videoHost.Attach(manager.Player);
                NavigateToPlayer();

                var startPos = startPosition > 0 ? startPosition : (resume ?? 0);
                await manager.StartPlaybackAsync(media, startPos, jellyfin.Progress, media.ExternalId);
            }
            catch (Exception ex)
            {
                App.Logger?.LogError(ex, "Jellyfin playback failed");
                vm.IsLoading = false;
                vm.HasError = true;
                vm.ErrorMessage = string.IsNullOrWhiteSpace(ex.Message) ? "播放失败，无法连接 Jellyfin 流媒体" : ex.Message;
            }
            return;
        }

        manager.Player.SetHttpHeaders(null);
        if (flashEngine.IsActive)
            await flashEngine.StopAsync();
        if (generation != vm.PlayGeneration) return;
        var videoHost2 = App.Services.Resolve<VideoSurfaceHost>();
        videoHost2.Attach(manager.Player);
        NavigateToPlayer();
        _ = LoadLocalPlaybackQueueAsync(media, generation, vm);
        await manager.StartPlaybackAsync(media, startPosition);
    }

    private static async Task LoadJellyfinSiblingQueueAsync(
        JellyfinClient jellyfin, PlaybackQueueService queue, PlayerViewModel vm, string itemId, int generation)
    {
        try
        {
            var jfItem = await jellyfin.GetItemAsync(itemId).ConfigureAwait(false);
            if (generation != vm.PlayGeneration || string.IsNullOrEmpty(jfItem?.ParentId)) return;
            var siblings = await jellyfin.GetChildrenAsync(jfItem.ParentId).ConfigureAwait(false);
            if (generation != vm.PlayGeneration) return;
            var queueFiles = siblings.Where(s => s.IsPlayable).Select(s => new MediaFile
            {
                Id = 0,
                ExternalId = s.Id,
                FileName = s.Name,
                Ext = System.IO.Path.GetExtension(s.Name),
                Path = s.Id
            }).ToList();
            var currentIndex = queueFiles.FindIndex(f => f.ExternalId == itemId);
            if (queueFiles.Count > 0)
            {
                queue.SetQueue(queueFiles, Math.Max(0, currentIndex));
                vm.RefreshAdjacentForCurrent();
            }
        }
        catch
        {
        }
    }

    private static async Task LoadLocalPlaybackQueueAsync(MediaFile media, int generation, PlayerViewModel vm)
    {
        try
        {
            var queue = App.Services.Resolve<PlaybackQueueService>();
            var directoryQueue = await App.Services.Resolve<MediaLibraryService>().GetPlaybackQueueAsync(media.Path).ConfigureAwait(false);
            if (generation != vm.PlayGeneration || directoryQueue.Count == 0) return;
            var index = directoryQueue.FindIndex(m => string.Equals(m.Path, media.Path, StringComparison.OrdinalIgnoreCase));
            queue.SetQueue(directoryQueue, index);
            vm.RefreshAdjacentForCurrent();
        }
        catch
        {
        }
    }

    public async void PlayPath(string path)
    {
        try
        {
            if (!File.Exists(path) || !MediaFilePolicy.IsSupportedFile(path)) return;
            var library = App.Services.Resolve<MediaLibraryService>();
            var manager = App.Services.Resolve<PlaybackManager>();
            var media = await library.GetOrCreateMediaByPathAsync(path, probeMetadata: false);
            if (media is null) return;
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
        var hasFiles = e.DataView.Contains(StandardDataFormats.StorageItems);
        e.AcceptedOperation = hasFiles ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (DropOverlay is not null) DropOverlay.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        if (DropOverlay is not null) DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DropOverlay is not null) DropOverlay.Visibility = Visibility.Collapsed;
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
    public event Action? WindowBoundsChanged;
    private DateTime _lastFullscreenToggle = DateTime.MinValue;

    public void ToggleFullscreen()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastFullscreenToggle).TotalMilliseconds < 350) return;
        _lastFullscreenToggle = now;

        if (!_fullscreen)
        {
            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                _wasMaximizedBeforeFullscreen = op.State == OverlappedPresenterState.Maximized;
            }
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            NavView.IsPaneVisible = false;
            NavView.IsPaneToggleButtonVisible = false;
            AppTitleBar.Visibility = Visibility.Collapsed;
            _fullscreen = true;
        }
        else
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                if (_wasMaximizedBeforeFullscreen)
                {
                    op.Maximize();
                }
                else
                {
                    if (AppWindow.Position.X <= -10000 || AppWindow.Position.Y <= -10000)
                    {
                        if (_normalX.HasValue && _normalY.HasValue && _normalX.Value > -10000 && _normalY.Value > -10000)
                        {
                            AppWindow.Move(new PointInt32(_normalX.Value, _normalY.Value));
                            AppWindow.Resize(new SizeInt32(_normalWidth, _normalHeight));
                        }
                        else
                        {
                            CenterWindowOnDisplay(_normalWidth, _normalHeight);
                        }
                    }
                }
            }
            NavView.IsPaneVisible = true;
            NavView.IsPaneToggleButtonVisible = true;
            AppTitleBar.Visibility = Visibility.Visible;
            _fullscreen = false;
        }
        FullscreenChanged?.Invoke();
    }

    public bool IsFullscreen => _fullscreen;

    private bool _isAlwaysOnTop;
    public bool IsAlwaysOnTop => _isAlwaysOnTop;

    public void ToggleAlwaysOnTop()
    {
        if (AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            _isAlwaysOnTop = !_isAlwaysOnTop;
            overlapped.IsAlwaysOnTop = _isAlwaysOnTop;
            var playbackManager = App.Services.Resolve<PlaybackManager>();
            playbackManager.Player.Instance.TryCommand("show-text", _isAlwaysOnTop ? "📌 窗口置顶: 开启" : "📌 窗口置顶: 关闭", "1500");
        }
    }

    public void Minimize()
    {
        if (AppWindow.Presenter is OverlappedPresenter overlapped)
        {
            overlapped.Minimize();
        }
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || ShouldIgnoreGlobalShortcut()) return;

        var ctrl = IsVirtualKeyDown(VirtualKey.Control);
        var alt = IsVirtualKeyDown(VirtualKey.Menu);

        if (!ctrl && !alt && (e.Key == VirtualKey.Back || e.Key == VirtualKey.GoBack))
        {
            if (IsActiveTextEditing()) return;

            if (ContentFrame.Content is LibraryView library)
            {
                if (library.TryNavigateUp())
                {
                    e.Handled = true;
                    return;
                }
                if (CurrentLibraryId > 0 && string.IsNullOrEmpty(library.CurrentDirectory))
                {
                    NavigateToHome();
                    e.Handled = true;
                    return;
                }
            }
            return;
        }

        if (!ctrl && !alt && (e.Key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down))
        {
            if (ContentFrame.Content is PlayerView) return;

            if (ContentFrame.Content is LibraryView library)
            {
                var focused = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
                bool isFocusInNav = IsDescendantOf(focused, NavView) && !IsDescendantOf(focused, ContentFrame);

                if (isFocusInNav)
                {
                    if (e.Key == VirtualKey.Right)
                    {
                        library.FocusFromNavPane();
                        e.Handled = true;
                        return;
                    }
                    return;
                }

                if (library.HandleDirectionalKey(e.Key))
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        if (!ctrl || alt || e.Key != VirtualKey.Down) return;
        if (ContentFrame.Content is PlayerView) return;

        CycleLibraryListFocus();
        e.Handled = true;
    }

    private void CycleLibraryListFocus()
    {
        if (ContentFrame.Content is LibraryView library)
        {
            if (!library.CycleFocusToNextContentList())
                FocusNavPane();
            return;
        }

        if (IsFocusInContentFrame())
            FocusNavPane();
        else
            ContentFrame.Focus(FocusState.Keyboard);
    }

    public void FocusNavPane()
    {
        if (!NavView.IsPaneVisible) return;
        NavView.IsPaneOpen = true;
        if (NavView.SelectedItem is Control selected)
        {
            selected.StartBringIntoView();
            selected.Focus(FocusState.Keyboard);
            return;
        }

        var first = NavView.MenuItems.OfType<Control>().FirstOrDefault();
        first?.Focus(FocusState.Keyboard);
    }

    private bool IsFocusInContentFrame()
    {
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        return IsDescendantOf(focused, ContentFrame);
    }

    private bool ShouldIgnoreGlobalShortcut()
    {
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (focused is ContentDialog or FlyoutPresenter or MenuFlyoutPresenter)
                return true;
            focused = VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    private bool IsActiveTextEditing()
    {
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot);
        if (focused is TextBox tb)
        {
            return tb.SelectionLength > 0 || tb.SelectionStart > 0;
        }
        return focused is PasswordBox or RichEditBox or AutoSuggestBox
            || (focused is ComboBox { IsEditable: true });
    }

    private bool IsTextInputFocused()
    {
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot);
        return focused is TextBox or AutoSuggestBox or RichEditBox or PasswordBox
            || (focused is ComboBox { IsEditable: true });
    }

    private static bool IsVirtualKeyDown(VirtualKey key)
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return state.HasFlag(CoreVirtualKeyStates.Down);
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

    private static IconElement CreateJellyfinIcon()
    {
        // Official Jellyfin mark (Simple Icons path, 24×24).
        const string data =
            "M12 .002C8.826.002-1.398 18.537.16 21.666c1.56 3.129 22.14 3.094 23.682 0C25.384 18.573 15.177 0 12 0zm7.76 18.949c-1.008 2.028-14.493 2.05-15.514 0C3.224 16.9 9.92 4.755 12.003 4.755c2.081 0 8.77 12.166 7.759 14.196zM12 9.198c-1.054 0-4.446 6.15-3.93 7.189.518 1.04 7.348 1.027 7.86 0 .511-1.027-2.874-7.19-3.93-7.19z";
        var icon = new PathIcon
        {
            Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), data),
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 164, 220))
        };
        return icon;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, index) : GetWindowLong32(hWnd, index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, index, value) : new IntPtr(SetWindowLong32(hWnd, index, value.ToInt32()));

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
