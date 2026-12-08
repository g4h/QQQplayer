using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QQPlayer.App.Controls;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.Core.Services;
using QQPlayer.Playback;
using Windows.Foundation;
using Windows.System;

namespace QQPlayer.App.Views;

public sealed partial class PlayerView : Page
{
    private bool _isLoaded;
    private bool _isExiting;
    private TaskCompletionSource _loadedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PlayerViewModel _vm = null!;
    private VideoSurfaceHost _videoHost = null!;
    private FlashPlaybackEngine _flashEngine = null!;
    private PlayerOverlayWindow? _overlayWindow;
    private PlayerTopBarWindow? _topBarWindow;
    private PlayerSubtitleOverlayWindow? _subtitleWindow;
    private MenuFlyout? _contextFlyout;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _clickTimer;

    public PlayerView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => PositionVideo();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _hideTimer.Tick += (_, _) => HideChrome();
        _clickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        _clickTimer.Tick += OnDeferredClick;
    }

    public async Task EnsureFlashEngineAsync()
    {
        if (!_isLoaded)
        {
            try { await _loadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (TimeoutException) { }
        }

        FlashWebView.Visibility = Visibility.Visible;
        _flashEngine ??= App.Services.Resolve<FlashPlaybackEngine>();
        await _flashEngine.InitializeAsync(FlashWebView);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _loadedTcs.TrySetResult();
        _isExiting = false;
        _vm = App.Services.Resolve<PlayerViewModel>();
        _videoHost = App.Services.Resolve<VideoSurfaceHost>();
        _flashEngine = App.Services.Resolve<FlashPlaybackEngine>();
        DataContext = _vm;
        _vm.IsPlayerPageActive = true;
        _ = _vm.EnsureTranslationReadyAsync();

        if (_vm.IsFlashActive)
            _ = EnsureFlashEngineAsync();

        if (_overlayWindow is null)
        {
            _overlayWindow = new PlayerOverlayWindow();
            _overlayWindow.Initialize(_vm, _videoHost.Hwnd);
            _overlayWindow.SetOwner(MainWindow.Instance!.Hwnd);
            _overlayWindow.BackRequested += OnBackToLibrary;
            _overlayWindow.UserActivity += ResetChromeTimer;
            _overlayWindow.RightClick += (sx, sy) => DispatcherQueue.TryEnqueue(() => ShowContextMenuAtScreen(sx, sy));
            _overlayWindow.DismissRequested += () => DispatcherQueue.TryEnqueue(HideContextMenu);
            _overlayWindow.KeyDown += HandleVirtualKey;
        }
        else
        {
            _overlayWindow.Initialize(_vm, _videoHost.Hwnd);
            _overlayWindow.SetOwner(MainWindow.Instance!.Hwnd);
        }

        if (_topBarWindow is null)
        {
            _topBarWindow = new PlayerTopBarWindow();
            _topBarWindow.Initialize(_vm, _videoHost.Hwnd);
            _topBarWindow.SetOwner(MainWindow.Instance!.Hwnd);
            _topBarWindow.BackRequested += OnBackToLibrary;
            _topBarWindow.UserActivity += ResetChromeTimer;
            _topBarWindow.KeyDown += HandleVirtualKey;
        }
        else
        {
            _topBarWindow.Initialize(_vm, _videoHost.Hwnd);
            _topBarWindow.SetOwner(MainWindow.Instance!.Hwnd);
        }

        if (_subtitleWindow is not null)
        {
            _subtitleWindow.Initialize(_vm);
            _subtitleWindow.SetOwner(MainWindow.Instance!.Hwnd);
        }
        else if (_vm.IsSubtitleOverlayActive)
        {
            EnsureSubtitleWindow();
        }

        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        _vm.FullscreenRequested += OnFullscreenRequested;
        _vm.PlayMediaRequested -= OnPlayMediaRequested;
        _vm.PlayMediaRequested += OnPlayMediaRequested;
        _vm.ExitToLibraryRequested -= OnExitToLibraryRequested;
        _vm.ExitToLibraryRequested += OnExitToLibraryRequested;

        MainWindow.Instance!.Root.PreviewKeyDown -= OnWindowKeyDown;
        MainWindow.Instance!.Root.PreviewKeyDown += OnWindowKeyDown;
        _videoHost.DoubleClick -= OnFullscreenRequested;
        _videoHost.DoubleClick += OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.Click += OnVideoClick;
        _videoHost.ClickWithCoords -= OnVideoClickWithCoords;
        _videoHost.ClickWithCoords += OnVideoClickWithCoords;
        _videoHost.RightClick -= OnVideoRightClick;
        _videoHost.RightClick += OnVideoRightClick;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        _videoHost.MouseWheel += OnVideoMouseWheel;
        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.MouseMove += OnVideoMouseMove;
        _videoHost.KeyDown -= HandleVirtualKey;
        _videoHost.KeyDown += HandleVirtualKey;

        _flashEngine.UserActivity -= ResetChromeTimer;
        _flashEngine.UserActivity += ResetChromeTimer;
        _flashEngine.Click -= OnVideoClick;
        _flashEngine.Click += OnVideoClick;
        _flashEngine.DoubleClick -= OnFullscreenRequested;
        _flashEngine.DoubleClick += OnFullscreenRequested;
        _flashEngine.ContextMenuRequested -= OnFlashContextMenuRequested;
        _flashEngine.ContextMenuRequested += OnFlashContextMenuRequested;
        _flashEngine.KeyDown -= HandleVirtualKey;
        _flashEngine.KeyDown += HandleVirtualKey;
        _flashEngine.Wheel -= OnVideoMouseWheel;
        _flashEngine.Wheel += OnVideoMouseWheel;

        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        VideoHost.SizeChanged += OnVideoHostSizeChanged;
        Root.SizeChanged -= OnRootSizeChanged;
        Root.SizeChanged += OnRootSizeChanged;
        MainWindow.Instance!.FullscreenChanged -= OnFullscreenChanged;
        MainWindow.Instance!.FullscreenChanged += OnFullscreenChanged;
        MainWindow.Instance!.WindowBoundsChanged -= OnMainWindowBoundsChanged;
        MainWindow.Instance!.WindowBoundsChanged += OnMainWindowBoundsChanged;

        _ = PositionVideoAsync();
        SyncEmptyState();
        ResetChromeTimer();
    }

    private void OnMainWindowBoundsChanged()
    {
        if (!_isExiting && _isLoaded)
            PositionVideo();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => PositionVideo();

    private void OnPlayMediaRequested(QQPlayer.Data.Entities.MediaFile media, double start) =>
        _ = MainWindow.Instance?.PlayMediaAsync(media, start);

    private void OnExitToLibraryRequested() =>
        DispatcherQueue.TryEnqueue(OnBackToLibrary);

    private void OnFullscreenChanged()
    {
        if (_isExiting || !_isLoaded || _vm?.HasMedia != true)
        {
            HideChrome();
            return;
        }
        PositionVideo();
        _ = PositionVideoAsync();
        ResetChromeTimer();
    }

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isExiting) PositionVideo();
    }

    private void OnFullscreenRequested()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _clickTimer.Stop();
            MainWindow.Instance?.ToggleFullscreen();
        });
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => OnBackToLibrary();

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        var media = _vm.IsFlashActive ? _flashEngine.CurrentMedia : App.Services.Resolve<PlaybackManager>().CurrentMedia;
        if (media is null)
        {
            OnBackToLibrary();
            return;
        }

        _vm.HasError = false;
        _vm.ErrorMessage = string.Empty;
        _vm.IsLoading = true;
        _ = MainWindow.Instance?.PlayMediaAsync(media, Math.Max(0, _vm.Position));
    }

    public void CloseOverlays()
    {
        try { _overlayWindow?.Close(); } catch { }
        try { _topBarWindow?.Close(); } catch { }
        try { _subtitleWindow?.CloseOverlays(); } catch { }
        _overlayWindow = null;
        _topBarWindow = null;
        _subtitleWindow = null;
    }

    private async void OnBackToLibrary()
    {
        if (_isExiting) return;
        _isExiting = true;
        _vm.IsPlayerPageActive = false;
        _vm.CancelPendingPlay();
        _clickTimer.Stop();
        _hideTimer.Stop();
        HideContextMenu();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        _subtitleWindow?.HideOverlay();
        _videoHost?.Hide();
        FlashWebView.Visibility = Visibility.Collapsed;

        if (MainWindow.Instance?.IsFullscreen == true)
            MainWindow.Instance.ToggleFullscreen();

        await _flashEngine.StopAsync();
        await App.Services.Resolve<PlaybackManager>().StopAsync();
        MainWindow.Instance?.NavigateToLibrary();
    }

    private void OnVideoClickWithCoords(int x, int y)
    {
        var isFullscreen = MainWindow.Instance?.IsFullscreen == true;
        if (isFullscreen)
        {
            var scale = XamlRoot?.RasterizationScale ?? 1;
            var widthDip = Root.ActualWidth > 0 ? Root.ActualWidth : VideoHost.ActualWidth;
            var videoPixelW = (int)(widthDip * scale);
            if (x >= videoPixelW - (int)(200 * scale) && y <= (int)(80 * scale))
            {
                _clickTimer.Stop();
                OnBackToLibrary();
                return;
            }
        }
    }

    private void OnVideoClick()
    {
        if (TryHideContextMenu())
        {
            _clickTimer.Stop();
            return;
        }
        var isFullscreen = MainWindow.Instance?.IsFullscreen == true;
        if (isFullscreen)
        {
            var scale = XamlRoot?.RasterizationScale ?? 1;
            var widthDip = Root.ActualWidth > 0 ? Root.ActualWidth : VideoHost.ActualWidth;
            var videoPixelW = (int)(widthDip * scale);
            if (GetCursorPos(out var pt))
            {
                var transform = Root.TransformToVisual(null);
                var point = transform.TransformPoint(new Point(0, 0));
                var screen = VideoSurfaceHost.ClientToScreen(MainWindow.Instance!.Hwnd,
                    (int)(point.X * scale), (int)(point.Y * scale));
                if (pt.X >= screen.X + videoPixelW - (int)(200 * scale) && pt.Y <= screen.Y + (int)(80 * scale))
                {
                    _clickTimer.Stop();
                    OnBackToLibrary();
                    return;
                }
            }
        }
        _clickTimer.Stop();
        _clickTimer.Start();
    }

    private void OnDeferredClick(object? sender, object e)
    {
        _clickTimer.Stop();
        _vm.PlayPauseCommand.Execute(null);
    }

    private void OnVideoMouseWheel(int delta)
    {
        var next = Math.Clamp(_vm.Volume + (delta > 0 ? 5 : -5), 0, 100);
        _vm.Volume = next;
    }

    private void OnVideoMouseMove(int x, int y)
    {
        ShowChrome();
        RestartHideTimer();
    }

    private void OnOpenFileClick(object sender, RoutedEventArgs e) => MainWindow.Instance?.OpenFilePicker();

    private void ResetChromeTimer()
    {
        if (!_isLoaded || _vm?.HasMedia != true)
        {
            HideChrome();
            return;
        }
        ShowChrome();
        RestartHideTimer();
    }

    private void RestartHideTimer()
    {
        _hideTimer.Stop();
        if (_isLoaded && _vm?.HasMedia == true && _vm?.IsPlaying == true)
            _hideTimer.Start();
    }

    private void ShowChrome()
    {
        if (!_isLoaded || _vm?.HasMedia != true)
        {
            _overlayWindow?.HideOverlay();
            _topBarWindow?.HideOverlay();
            return;
        }

        PositionVideo();
        _overlayWindow?.ShowOverlay();
        _topBarWindow?.ShowOverlay();
        _videoHost?.SetCursorVisible(true);
        App.Services.Resolve<PlaybackManager>().SetSubtitleMargin(115);
    }

    private void HideChrome()
    {
        _hideTimer.Stop();
        if (_isLoaded && _vm?.HasMedia == true && _vm?.IsPlaying == false)
        {
            return;
        }
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        if (_isLoaded && _vm?.HasMedia == true)
        {
            _videoHost?.SetCursorVisible(false);
        }
        App.Services.Resolve<PlaybackManager>().SetSubtitleMargin(36);
        PositionVideo();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _isExiting = false;
        _loadedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_vm is not null) _vm.IsPlayerPageActive = false;
        _hideTimer.Stop();
        _clickTimer.Stop();
        HideContextMenu();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        _subtitleWindow?.HideOverlay();

        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.FullscreenRequested -= OnFullscreenRequested;
            _vm.PlayMediaRequested -= OnPlayMediaRequested;
            _vm.ExitToLibraryRequested -= OnExitToLibraryRequested;
        }

        if (MainWindow.Instance is { } w)
        {
            w.Root.PreviewKeyDown -= OnWindowKeyDown;
        }

        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.DoubleClick -= OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.ClickWithCoords -= OnVideoClickWithCoords;
        _videoHost.RightClick -= OnVideoRightClick;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        _videoHost.KeyDown -= HandleVirtualKey;

        _flashEngine.UserActivity -= ResetChromeTimer;
        _flashEngine.Click -= OnVideoClick;
        _flashEngine.DoubleClick -= OnFullscreenRequested;
        _flashEngine.ContextMenuRequested -= OnFlashContextMenuRequested;
        _flashEngine.KeyDown -= HandleVirtualKey;
        _flashEngine.Wheel -= OnVideoMouseWheel;

        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        Root.SizeChanged -= OnRootSizeChanged;
        if (MainWindow.Instance is { } w2)
        {
            w2.FullscreenChanged -= OnFullscreenChanged;
            w2.WindowBoundsChanged -= OnMainWindowBoundsChanged;
        }
        _videoHost.Hide();
        FlashWebView.Visibility = Visibility.Collapsed;
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsPlaying))
        {
            if (_isLoaded && _vm?.HasMedia == true)
            {
                if (!_vm.IsPlaying)
                {
                    _hideTimer.Stop();
                    ShowChrome();
                }
                else
                {
                    ResetChromeTimer();
                }
            }
        }
        else if (e.PropertyName is nameof(PlayerViewModel.HasMedia)
            or nameof(PlayerViewModel.CurrentTitle)
            or nameof(PlayerViewModel.IsFlashActive)
            or nameof(PlayerViewModel.IsLoading)
            or nameof(PlayerViewModel.HasError)
            or nameof(PlayerViewModel.ErrorMessage))
        {
            SyncEmptyState();
        }
        else if (e.PropertyName == nameof(PlayerViewModel.IsSubtitleOverlayActive))
        {
            if (_isLoaded && !_isExiting)
            {
                if (_vm?.IsSubtitleOverlayActive == true)
                {
                    EnsureSubtitleWindow();
                    PositionVideo();
                }
                else
                {
                    _subtitleWindow?.HideOverlay();
                }
            }
        }
    }

    private void EnsureSubtitleWindow()
    {
        if (_subtitleWindow is not null || _vm is null || MainWindow.Instance is null) return;
        var win = new PlayerSubtitleOverlayWindow();
        win.Initialize(_vm);
        win.SetOwner(MainWindow.Instance.Hwnd);
        _subtitleWindow = win;
    }

    private void SyncEmptyState()
    {
        var hasMedia = !_isExiting && _isLoaded && _vm.HasMedia;
        LoadingState.Visibility = _vm.IsLoading && !_vm.HasError ? Visibility.Visible : Visibility.Collapsed;
        ErrorState.Visibility = _vm.HasError ? Visibility.Visible : Visibility.Collapsed;

        if (!hasMedia)
        {
            _videoHost?.Hide();
            FlashWebView.Visibility = Visibility.Collapsed;
            _overlayWindow?.HideOverlay();
            _topBarWindow?.HideOverlay();
            _subtitleWindow?.HideOverlay();
            _hideTimer.Stop();
        }
        else
        {
            if (_vm.IsFlashActive)
            {
                _videoHost?.Hide();
                FlashWebView.Visibility = Visibility.Visible;
                _ = EnsureFlashEngineAsync();
            }
            else
            {
                FlashWebView.Visibility = Visibility.Collapsed;
                if (_vm.IsLoading || _vm.HasError) _videoHost.Hide();
                else _videoHost.Show();
            }
            PositionVideo();
            ResetChromeTimer();
        }
    }

    private async Task PositionVideoAsync()
    {
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(50);
            if (_isExiting || !_isLoaded || _vm?.HasMedia != true) return;
            var w = Root.ActualWidth > 0 ? Root.ActualWidth : VideoHost.ActualWidth;
            var h = Root.ActualHeight > 0 ? Root.ActualHeight : VideoHost.ActualHeight;
            if (w > 0 && h > 0)
            {
                PositionVideo();
                if (i >= 6) return;
            }
        }
    }

    private void PositionVideo()
    {
        if (_isExiting || !_isLoaded || _vm?.HasMedia != true)
        {
            _videoHost?.Hide();
            _overlayWindow?.HideOverlay();
            _topBarWindow?.HideOverlay();
            _subtitleWindow?.HideOverlay();
            return;
        }
        var mainWin = MainWindow.Instance;
        var isMinimizedOrHidden = mainWin?.AppWindow is { } appWin
            && (!appWin.IsVisible
                || (appWin.Presenter is OverlappedPresenter pres && pres.State == OverlappedPresenterState.Minimized));
        if (isMinimizedOrHidden)
        {
            _videoHost?.Hide();
            _overlayWindow?.HideOverlay();
            _topBarWindow?.HideOverlay();
            _subtitleWindow?.HideOverlay();
            return;
        }
        var widthDip = Root.ActualWidth > 0 ? Root.ActualWidth : VideoHost.ActualWidth;
        var heightDip = Root.ActualHeight > 0 ? Root.ActualHeight : VideoHost.ActualHeight;
        if (widthDip <= 0 || heightDip <= 0) return;

        var transform = Root.TransformToVisual(null);
        var point = transform.TransformPoint(new Point(0, 0));
        var scale = XamlRoot?.RasterizationScale ?? 1;
        var screen = VideoSurfaceHost.ClientToScreen(MainWindow.Instance!.Hwnd,
            (int)(point.X * scale), (int)(point.Y * scale));
        var videoPixelW = (int)(widthDip * scale);
        var videoPixelH = (int)(heightDip * scale);

        // 1. Video surface covers 100% of Root (never resized by chrome)
        if (_videoHost is not null && _videoHost.IsCreated && !_vm.IsFlashActive && !_vm.IsLoading && !_vm.HasError)
        {
            _videoHost.PositionOnScreen(screen.X, screen.Y, videoPixelW, videoPixelH);
            _videoHost.Show();
        }
        else if (_videoHost is not null && _videoHost.IsCreated && _vm.IsFlashActive)
        {
            _videoHost.Hide();
        }

        // 2. Floating bottom control bar (centered horizontally, 16 DIPs above bottom)
        var barWidthDip = Math.Min(980, Math.Max(240, (int)widthDip - 32));
        var barHeightDip = 86;
        var barPixelW = (int)(barWidthDip * scale);
        var barPixelH = (int)(barHeightDip * scale);
        var barScreenX = screen.X + (videoPixelW - barPixelW) / 2;
        var barScreenY = screen.Y + videoPixelH - barPixelH - (int)(16 * scale);
        _overlayWindow?.PositionOverlay(barScreenX, barScreenY, barPixelW, barPixelH);

        // 3. Floating top bar (top-right in fullscreen, top-left in windowed)
        var isFullscreen = MainWindow.Instance?.IsFullscreen == true;
        _topBarWindow?.SetFullscreenMode(isFullscreen);
        _topBarWindow?.SetTopmost(isFullscreen);
        _overlayWindow?.SetTopmost(isFullscreen);
        if (isFullscreen)
        {
            // In fullscreen: Docked at top-right corner flush with top and right edges
            var topWidthDip = 150;
            var topHeightDip = 48;
            var topPixelW = (int)(topWidthDip * scale);
            var topPixelH = (int)(topHeightDip * scale);
            var topScreenX = screen.X + videoPixelW - topPixelW;
            var topScreenY = screen.Y;
            _topBarWindow?.PositionOverlay(topScreenX, topScreenY, topPixelW, topPixelH);
        }
        else
        {
            var topWidthDip = Math.Min(600, Math.Max(260, (int)widthDip - 32));
            var topHeightDip = 46;
            var topPixelW = (int)(topWidthDip * scale);
            var topPixelH = (int)(topHeightDip * scale);
            var topScreenX = screen.X + (int)(16 * scale);
            var topScreenY = screen.Y + (int)(12 * scale);
            _topBarWindow?.PositionOverlay(topScreenX, topScreenY, topPixelW, topPixelH);
        }

        // 4. Floating interactive subtitle layer
        if (_vm?.IsSubtitleOverlayActive == true)
        {
            EnsureSubtitleWindow();
            if (_subtitleWindow is not null)
            {
                var isChromeVisible = _overlayWindow?.IsOverlayVisible == true;
                var subMargin = isChromeVisible ? 110 : 36;
                _subtitleWindow.SetTopmost(isFullscreen);
                _subtitleWindow.SetViewport(screen.X, screen.Y, videoPixelW, videoPixelH, scale, subMargin);
                _subtitleWindow.ShowOverlay();
            }
        }
        else if (_subtitleWindow is not null)
        {
            var isChromeVisible = _overlayWindow?.IsOverlayVisible == true;
            var subMargin = isChromeVisible ? 110 : 36;
            _subtitleWindow.SetTopmost(isFullscreen);
            _subtitleWindow.SetViewport(screen.X, screen.Y, videoPixelW, videoPixelH, scale, subMargin);
            _subtitleWindow.HideOverlay();
        }
    }

    private void OnWindowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;
        if (_contextFlyout is not null) return;
        if (e.Key == VirtualKey.Down && IsVirtualKeyDown(VirtualKey.Control))
            return;
        HandleVirtualKey((int)e.Key);
        e.Handled = true;
    }

    private static bool IsVirtualKeyDown(VirtualKey key)
    {
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    private long _lastKeyTicks;
    private int _lastVk;

    private void HandleVirtualKey(int vk)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastVk == vk && (now - _lastKeyTicks) < System.Diagnostics.Stopwatch.Frequency / 15) // ~66ms deduplication window
            return;
        _lastVk = vk;
        _lastKeyTicks = now;

        var vKey = (VirtualKey)vk;
        var ctrl = IsVirtualKeyDown(VirtualKey.Control);
        var shift = IsVirtualKeyDown(VirtualKey.Shift);
        var alt = IsVirtualKeyDown(VirtualKey.Menu);

        var action = ShortcutManager.Instance.MatchAction(vKey.ToString(), ctrl, shift, alt);
        if (action is null) return;

        DispatcherQueue.TryEnqueue(() =>
        {
            switch (action.Value)
            {
                case ShortcutAction.PlayPause:
                    _vm.PlayPauseCommand.Execute(null);
                    break;
                case ShortcutAction.Stop:
                    _vm.Manager.Pause();
                    _vm.SeekToCommand.Execute(0);
                    break;
                case ShortcutAction.PlayPrevious:
                    _vm.PlayPreviousCommand.Execute(null);
                    break;
                case ShortcutAction.PlayNext:
                    _vm.PlayNextCommand.Execute(null);
                    break;
                case ShortcutAction.StepForward:
                    _vm.StepFrame(true);
                    break;
                case ShortcutAction.StepBackward:
                    _vm.StepFrame(false);
                    break;
                case ShortcutAction.Replay:
                    _vm.Replay();
                    break;

                case ShortcutAction.SkipBackward:
                    _vm.SkipCommand.Execute(-(double)_vm.SkipBackwardSeconds);
                    break;
                case ShortcutAction.SkipForward:
                    _vm.SkipCommand.Execute((double)_vm.SkipForwardSeconds);
                    break;
                case ShortcutAction.SkipLargeBackward:
                    _vm.SkipCommand.Execute(-(double)_vm.SkipLargeSeconds);
                    break;
                case ShortcutAction.SkipLargeForward:
                    _vm.SkipCommand.Execute((double)_vm.SkipLargeSeconds);
                    break;
                case ShortcutAction.SkipExtraLargeBackward:
                    _vm.SkipCommand.Execute(-(double)_vm.SkipExtraLargeSeconds);
                    break;
                case ShortcutAction.SkipExtraLargeForward:
                    _vm.SkipCommand.Execute((double)_vm.SkipExtraLargeSeconds);
                    break;
                case ShortcutAction.SkipShortBackward:
                    _vm.SkipCommand.Execute(-5.0);
                    break;
                case ShortcutAction.SkipShortForward:
                    _vm.SkipCommand.Execute(5.0);
                    break;
                case ShortcutAction.SeekToStart:
                    _vm.SeekToCommand.Execute(0);
                    break;
                case ShortcutAction.SeekToEnd:
                    if (_vm.Duration > 1) _vm.SeekToCommand.Execute(_vm.Duration - 1);
                    break;

                case ShortcutAction.VolumeUp:
                    _vm.VolumeUpCommand.Execute(null);
                    break;
                case ShortcutAction.VolumeDown:
                    _vm.VolumeDownCommand.Execute(null);
                    break;
                case ShortcutAction.ToggleMute:
                    _vm.IsMuted = !_vm.IsMuted;
                    break;
                case ShortcutAction.CycleAudioTrack:
                    _vm.CycleAudioTrack();
                    break;
                case ShortcutAction.AudioDelayPlus:
                    _vm.AdjustAudioDelay(0.1);
                    break;
                case ShortcutAction.AudioDelayMinus:
                    _vm.AdjustAudioDelay(-0.1);
                    break;

                case ShortcutAction.SpeedUp:
                    _vm.SpeedUp();
                    break;
                case ShortcutAction.SpeedDown:
                    _vm.SpeedDown();
                    break;
                case ShortcutAction.ResetSpeed:
                    _vm.ResetSpeed();
                    break;

                case ShortcutAction.ToggleFullscreen:
                    MainWindow.Instance?.ToggleFullscreen();
                    break;
                case ShortcutAction.ToggleAlwaysOnTop:
                    MainWindow.Instance?.ToggleAlwaysOnTop();
                    break;
                case ShortcutAction.TakeScreenshot:
                    _ = _vm.CaptureScreenshotAsync(copyToClipboard: true);
                    break;
                case ShortcutAction.Rotate90:
                    _vm.RotateVideo();
                    break;
                case ShortcutAction.FlipHorizontal:
                    _vm.ToggleHorizontalFlip();
                    break;
                case ShortcutAction.FlipVertical:
                    _vm.ToggleVerticalFlip();
                    break;
                case ShortcutAction.CycleAspectRatio:
                    _vm.CycleAspectRatio();
                    break;
                case ShortcutAction.ToggleStats:
                    _vm.Manager.ToggleStats();
                    break;
                case ShortcutAction.ToggleMaxQuality:
                    if (_vm.HasNvidiaGpu)
                    {
                        _vm.ToggleMaxQuality();
                    }
                    break;

                case ShortcutAction.CycleSubtitleTrack:
                    _vm.CycleSubtitleTrack();
                    break;
                case ShortcutAction.ToggleSubtitleVisibility:
                    _vm.ToggleSubtitleVisibility();
                    break;
                case ShortcutAction.ToggleAiTranslation:
                    _vm.ToggleAiSubtitleTranslation();
                    break;
                case ShortcutAction.SubtitleDelayPlus:
                    _vm.AdjustSubtitleDelay(0.1);
                    break;
                case ShortcutAction.SubtitleDelayMinus:
                    _vm.AdjustSubtitleDelay(-0.1);
                    break;
                case ShortcutAction.SubtitleSizeIncrease:
                    _vm.AdjustSubtitleFontSize(4);
                    break;
                case ShortcutAction.SubtitleSizeDecrease:
                    _vm.AdjustSubtitleFontSize(-4);
                    break;

                case ShortcutAction.BackToLibrary:
                    if (TryHideContextMenu()) break;
                    OnBackToLibrary();
                    break;
                case ShortcutAction.MinimizeWindow:
                    MainWindow.Instance?.Minimize();
                    break;
            }
            ResetChromeTimer();
        });
    }

    private void OnVideoRightClick(int screenX, int screenY) =>
        DispatcherQueue.TryEnqueue(() => ShowContextMenuAtScreen(screenX, screenY));

    private void OnFlashContextMenuRequested(int screenX, int screenY) =>
        DispatcherQueue.TryEnqueue(() => ShowContextMenuAtScreen(screenX, screenY));

    private void OnRootContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        if (args.TryGetPosition(Root, out var pt))
        {
            ShowContextMenuAtDip(pt.X, pt.Y);
        }
        else
        {
            ShowContextMenuAtDip(Root.ActualWidth / 2, Root.ActualHeight / 2);
        }
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(Root);
        if (pt.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased)
        {
            e.Handled = true;
            ShowContextMenuAtDip(pt.Position.X, pt.Position.Y);
        }
    }

    private void ShowContextMenuAtScreen(int screenX, int screenY)
    {
        if (_isExiting || !_isLoaded || _vm is null) return;
        ResetChromeTimer();

        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var transform = Root.TransformToVisual(null);
        var point = transform.TransformPoint(new Point(0, 0));
        var screen = VideoSurfaceHost.ClientToScreen(MainWindow.Instance!.Hwnd,
            (int)(point.X * scale), (int)(point.Y * scale));

        var localX = (screenX - screen.X) / scale;
        var localY = (screenY - screen.Y) / scale;

        var actualW = Root.ActualWidth > 0 ? Root.ActualWidth : 800;
        var actualH = Root.ActualHeight > 0 ? Root.ActualHeight : 600;

        localX = Math.Clamp(localX, 0, actualW);
        localY = Math.Clamp(localY, 0, actualH);

        ShowContextMenuAtDip(localX, localY);
    }

    private void HideContextMenu()
    {
        var flyout = _contextFlyout;
        _contextFlyout = null;
        if (flyout is null) return;
        try { flyout.Hide(); } catch { }
    }

    private bool TryHideContextMenu()
    {
        if (_contextFlyout is null) return false;
        HideContextMenu();
        return true;
    }

    private void ShowContextMenuAtDip(double localX, double localY)
    {
        if (_isExiting || !_isLoaded || _vm is null) return;
        ResetChromeTimer();
        HideContextMenu();

        var flyout = PlayerContextMenuBuilder.Build(
            _vm,
            openFileAction: () => MainWindow.Instance?.OpenFilePicker(),
            openSettingsAction: () => MainWindow.Instance?.NavigateToSettings(),
            showMediaInfoAction: () => _ = ShowMediaInfoDialogAsync(),
            backAction: () => OnBackToLibrary());
        flyout.ShouldConstrainToRootBounds = false;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_contextFlyout, flyout))
                _contextFlyout = null;
        };
        _contextFlyout = flyout;
        flyout.ShowAt(Root, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = new Point(localX, localY),
            ShowMode = Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowMode.Standard
        });
    }

    private async Task ShowMediaInfoDialogAsync()
    {
        if (_vm is null || XamlRoot is null) return;
        var details = _vm.GetMediaDetails();
        var media = _vm.CurrentPlayingMedia;

        var stack = new StackPanel { Spacing = 10, MinWidth = 420 };

        void AddRow(string label, string value)
        {
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var lblText = new TextBlock
            {
                Text = label,
                FontSize = 13,
                Foreground = Application.Current.Resources.TryGetValue("TextSecondaryBrush", out var b1) && b1 is Microsoft.UI.Xaml.Media.Brush mb1 ? mb1 : null
            };
            var valText = new TextBlock
            {
                Text = value,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Application.Current.Resources.TryGetValue("TextPrimaryBrush", out var b2) && b2 is Microsoft.UI.Xaml.Media.Brush mb2 ? mb2 : null
            };
            Grid.SetColumn(lblText, 0);
            Grid.SetColumn(valText, 1);
            grid.Children.Add(lblText);
            grid.Children.Add(valText);
            stack.Children.Add(grid);
        }

        if (media is not null)
        {
            AddRow("文件名", media.FileName);
            AddRow("文件路径", media.Path ?? "未知");
        }

        if (details is not null)
        {
            AddRow("视频分辨率", details.Width > 0 && details.Height > 0 ? $"{details.Width} × {details.Height}" : "未知");
            AddRow("视频编码", details.VideoCodec.ToUpperInvariant());
            AddRow("源帧率", details.Fps > 0 ? $"{details.Fps:F3} FPS" : "未知");
            AddRow("音频编码", details.AudioCodec.ToUpperInvariant());
            AddRow("硬件解码", details.HardwareDecoder == "no" ? "纯软件解码 (CPU)" : $"{details.HardwareDecoder.ToUpperInvariant()} (GPU 硬件加速)");
            if (details.VideoBitrate > 0)
                AddRow("视频码率", $"{details.VideoBitrate / 1000.0:F1} kbps");
            if (details.Duration > 0)
                AddRow("总时长", TimeSpan.FromSeconds(details.Duration).ToString(@"hh\:mm\:ss"));
        }

        var dialog = new ContentDialog
        {
            Title = "🎬 媒体文件信息与属性",
            Content = new ScrollViewer { Content = stack, MaxHeight = 450 },
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        await dialog.ShowAsync();
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
}
