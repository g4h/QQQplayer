using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.Playback;
using Windows.Foundation;
using Windows.System;

namespace QQPlayer.App.Views;

public sealed partial class PlayerView : Page
{
    private bool _isLoaded;
    private bool _isExiting;
    private PlayerViewModel _vm = null!;
    private VideoSurfaceHost _videoHost = null!;
    private FlashPlaybackEngine _flashEngine = null!;
    private PlayerOverlayWindow? _overlayWindow;
    private PlayerTopBarWindow? _topBarWindow;
    private PlayerSubtitleOverlayWindow? _subtitleWindow;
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

    public Task EnsureFlashEngineAsync()
    {
        _flashEngine ??= App.Services.Resolve<FlashPlaybackEngine>();
        return _flashEngine.InitializeAsync(FlashWebView);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _isExiting = false;
        _vm = App.Services.Resolve<PlayerViewModel>();
        _videoHost = App.Services.Resolve<VideoSurfaceHost>();
        _flashEngine = App.Services.Resolve<FlashPlaybackEngine>();
        DataContext = _vm;

        if (_vm.IsFlashActive)
            _ = EnsureFlashEngineAsync();

        if (_overlayWindow is null)
        {
            _overlayWindow = new PlayerOverlayWindow();
            _overlayWindow.Initialize(_vm, _videoHost.Hwnd);
            _overlayWindow.SetOwner(MainWindow.Instance!.Hwnd);
            _overlayWindow.BackRequested += OnBackToLibrary;
            _overlayWindow.UserActivity += ResetChromeTimer;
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

        if (_subtitleWindow is null)
        {
            _subtitleWindow = new PlayerSubtitleOverlayWindow();
            _subtitleWindow.Initialize(_vm);
            _subtitleWindow.SetOwner(MainWindow.Instance!.Hwnd);
        }
        else
        {
            _subtitleWindow.Initialize(_vm);
            _subtitleWindow.SetOwner(MainWindow.Instance!.Hwnd);
        }

        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        _vm.FullscreenRequested += OnFullscreenRequested;
        _vm.PlayMediaRequested -= OnPlayMediaRequested;
        _vm.PlayMediaRequested += OnPlayMediaRequested;

        MainWindow.Instance!.Root.PreviewKeyDown -= OnWindowKeyDown;
        MainWindow.Instance!.Root.PreviewKeyDown += OnWindowKeyDown;
        _videoHost.DoubleClick += OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.Click += OnVideoClick;
        _videoHost.ClickWithCoords -= OnVideoClickWithCoords;
        _videoHost.ClickWithCoords += OnVideoClickWithCoords;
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

        _ = PositionVideoAsync();
        SyncEmptyState();
        ResetChromeTimer();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => PositionVideo();

    private void OnPlayMediaRequested(QQPlayer.Data.Entities.MediaFile media, double start) =>
        _ = MainWindow.Instance?.PlayMediaAsync(media, start);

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

    private async void OnBackToLibrary()
    {
        if (_isExiting) return;
        _isExiting = true;
        _clickTimer.Stop();
        _hideTimer.Stop();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        _subtitleWindow?.HideOverlay();
        _videoHost?.Hide();
        FlashWebView.Visibility = Visibility.Collapsed;

        if (MainWindow.Instance?.IsFullscreen == true)
            MainWindow.Instance.ToggleFullscreen();

        MainWindow.Instance?.NavigateToLibrary();

        await _flashEngine.StopAsync();
        await App.Services.Resolve<PlaybackManager>().StopAsync();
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
        _hideTimer.Stop();
        _clickTimer.Stop();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        _subtitleWindow?.HideOverlay();

        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        _vm.PlayMediaRequested -= OnPlayMediaRequested;

        if (MainWindow.Instance is { } w)
        {
            w.Root.PreviewKeyDown -= OnWindowKeyDown;
        }

        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.DoubleClick -= OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.ClickWithCoords -= OnVideoClickWithCoords;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        _videoHost.KeyDown -= HandleVirtualKey;

        _flashEngine.UserActivity -= ResetChromeTimer;
        _flashEngine.Click -= OnVideoClick;
        _flashEngine.DoubleClick -= OnFullscreenRequested;
        _flashEngine.KeyDown -= HandleVirtualKey;
        _flashEngine.Wheel -= OnVideoMouseWheel;

        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        Root.SizeChanged -= OnRootSizeChanged;
        if (MainWindow.Instance is { } w2) w2.FullscreenChanged -= OnFullscreenChanged;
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
        var isChromeVisible = _overlayWindow?.IsOverlayVisible == true;
        var subMargin = isChromeVisible ? 110 : 36;
        _subtitleWindow?.SetTopmost(isFullscreen);
        _subtitleWindow?.SetViewport(screen.X, screen.Y, videoPixelW, videoPixelH, scale, subMargin);
        if (_vm?.IsSubtitleOverlayActive == true)
        {
            _subtitleWindow?.ShowOverlay();
        }
        else
        {
            _subtitleWindow?.HideOverlay();
        }
    }

    private void OnWindowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        HandleVirtualKey((int)e.Key);
        e.Handled = true;
    }

    private void HandleVirtualKey(int vk)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch ((VirtualKey)vk)
            {
                case VirtualKey.Space:
                    _vm.PlayPauseCommand.Execute(null);
                    break;
                case VirtualKey.Left:
                    _vm.SkipCommand.Execute(-(double)_vm.SkipBackwardSeconds);
                    break;
                case VirtualKey.Right:
                    _vm.SkipCommand.Execute((double)_vm.SkipForwardSeconds);
                    break;
                case VirtualKey.Up:
                    _vm.VolumeUpCommand.Execute(null);
                    break;
                case VirtualKey.Down:
                    _vm.VolumeDownCommand.Execute(null);
                    break;
                case VirtualKey.F:
                case VirtualKey.F11:
                    MainWindow.Instance?.ToggleFullscreen();
                    break;
                case VirtualKey.Escape:
                    OnBackToLibrary();
                    break;
                case VirtualKey.M:
                    _vm.IsMuted = !_vm.IsMuted;
                    break;
                case VirtualKey.I:
                    App.Services.Resolve<PlaybackManager>().ToggleStats();
                    break;
                case VirtualKey.N:
                    _vm.PlayNextCommand.Execute(null);
                    break;
                case VirtualKey.P:
                    _vm.PlayPreviousCommand.Execute(null);
                    break;
            }
            ResetChromeTimer();
        });
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
}
