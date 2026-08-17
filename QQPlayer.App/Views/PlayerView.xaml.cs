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
    private PlayerViewModel _vm = null!;
    private VideoSurfaceHost _videoHost = null!;
    private PlayerOverlayWindow? _overlayWindow;
    private PlayerTopBarWindow? _topBarWindow;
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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _vm = App.Services.Resolve<PlayerViewModel>();
        _videoHost = App.Services.Resolve<VideoSurfaceHost>();
        DataContext = _vm;

        if (_overlayWindow is null)
        {
            _overlayWindow = new PlayerOverlayWindow();
            _overlayWindow.Initialize(_vm, _videoHost.Hwnd);
            _overlayWindow.BackRequested += OnBackToLibrary;
            _overlayWindow.UserActivity += ResetChromeTimer;
            _overlayWindow.KeyDown += HandleVirtualKey;
        }

        if (_topBarWindow is null)
        {
            _topBarWindow = new PlayerTopBarWindow();
            _topBarWindow.Initialize(_vm, _videoHost.Hwnd);
            _topBarWindow.BackRequested += OnBackToLibrary;
            _topBarWindow.UserActivity += ResetChromeTimer;
            _topBarWindow.KeyDown += HandleVirtualKey;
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

        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        VideoHost.SizeChanged += OnVideoHostSizeChanged;
        MainWindow.Instance!.FullscreenChanged -= OnFullscreenChanged;
        MainWindow.Instance!.FullscreenChanged += OnFullscreenChanged;

        _ = PositionVideoAsync();
        SyncEmptyState();
        ResetChromeTimer();
    }

    private void OnPlayMediaRequested(QQPlayer.Data.Entities.MediaFile media, double start) =>
        _ = MainWindow.Instance?.PlayMediaAsync(media, start);

    private void OnFullscreenChanged()
    {
        if (!_isLoaded || _vm?.HasMedia != true)
        {
            HideChrome();
            return;
        }
        PositionVideo();
        _ = PositionVideoAsync();
        ResetChromeTimer();
    }

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e) => PositionVideo();

    private void OnFullscreenRequested()
    {
        _clickTimer.Stop();
        MainWindow.Instance?.ToggleFullscreen();
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => OnBackToLibrary();

    private void OnBackToLibrary()
    {
        _clickTimer.Stop();
        _hideTimer.Stop();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        _videoHost?.Hide();
        if (MainWindow.Instance?.IsFullscreen == true)
        {
            MainWindow.Instance.ToggleFullscreen();
        }
        App.Services.Resolve<PlaybackManager>().Stop();
        MainWindow.Instance?.NavigateToLibrary();
    }

    private void OnVideoClickWithCoords(int x, int y)
    {
        var isFullscreen = MainWindow.Instance?.IsFullscreen == true;
        if (isFullscreen)
        {
            var scale = XamlRoot?.RasterizationScale ?? 1;
            var videoPixelW = (int)(VideoHost.ActualWidth * scale);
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
            var videoPixelW = (int)(VideoHost.ActualWidth * scale);
            if (GetCursorPos(out var pt))
            {
                var transform = VideoHost.TransformToVisual(null);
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
        if (_isLoaded && _vm?.HasMedia == true)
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
    }

    private void HideChrome()
    {
        _hideTimer.Stop();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        if (_isLoaded && _vm?.HasMedia == true)
        {
            _videoHost?.SetCursorVisible(false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _hideTimer.Stop();
        _clickTimer.Stop();
        _overlayWindow?.HideOverlay();
        _topBarWindow?.HideOverlay();
        if (_overlayWindow is not null) _overlayWindow.KeyDown -= HandleVirtualKey;
        if (_topBarWindow is not null) _topBarWindow.KeyDown -= HandleVirtualKey;
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        _vm.PlayMediaRequested -= OnPlayMediaRequested;
        if (MainWindow.Instance is { } window) window.Root.PreviewKeyDown -= OnWindowKeyDown;
        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.DoubleClick -= OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.ClickWithCoords -= OnVideoClickWithCoords;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        _videoHost.KeyDown -= HandleVirtualKey;
        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        if (MainWindow.Instance is { } w2) w2.FullscreenChanged -= OnFullscreenChanged;
        _videoHost.Hide();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.HasMedia) or nameof(PlayerViewModel.CurrentTitle) or nameof(PlayerViewModel.IsPlaying))
        {
            SyncEmptyState();
            if (_isLoaded && _vm.HasMedia)
            {
                PositionVideo();
                ResetChromeTimer();
            }
            else HideChrome();
        }
    }

    private void SyncEmptyState()
    {
        var hasMedia = _isLoaded && _vm.HasMedia;
        EmptyState.Visibility = hasMedia ? Visibility.Collapsed : Visibility.Visible;
        if (!hasMedia)
        {
            _videoHost?.Hide();
            _overlayWindow?.HideOverlay();
            _topBarWindow?.HideOverlay();
            _hideTimer.Stop();
        }
        else
        {
            _videoHost.Show();
            PositionVideo();
            _overlayWindow?.ShowOverlay();
            _topBarWindow?.ShowOverlay();
        }
    }

    private async Task PositionVideoAsync()
    {
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(50);
            if (!_isLoaded || _vm?.HasMedia != true) return;
            if (VideoHost.ActualWidth > 0 && VideoHost.ActualHeight > 0)
            {
                PositionVideo();
                if (i >= 6) return;
            }
        }
    }

    private void PositionVideo()
    {
        if (!_isLoaded || _vm?.HasMedia != true || _videoHost is null || !_videoHost.IsCreated)
        {
            _videoHost?.Hide();
            _overlayWindow?.HideOverlay();
            _topBarWindow?.HideOverlay();
            return;
        }
        if (VideoHost.ActualWidth <= 0 || VideoHost.ActualHeight <= 0) return;

        var transform = VideoHost.TransformToVisual(null);
        var point = transform.TransformPoint(new Point(0, 0));
        var scale = XamlRoot?.RasterizationScale ?? 1;
        var screen = VideoSurfaceHost.ClientToScreen(MainWindow.Instance!.Hwnd,
            (int)(point.X * scale), (int)(point.Y * scale));
        var videoPixelW = (int)(VideoHost.ActualWidth * scale);
        var videoPixelH = (int)(VideoHost.ActualHeight * scale);

        // 1. Video surface covers 100% of VideoHost (never resized by chrome)
        _videoHost.PositionOnScreen(screen.X, screen.Y, videoPixelW, videoPixelH);

        // 2. Floating bottom control bar (centered horizontally, 16 DIPs above bottom)
        var barWidthDip = Math.Min(980, Math.Max(480, (int)VideoHost.ActualWidth - 32));
        var barHeightDip = 86;
        var barPixelW = (int)(barWidthDip * scale);
        var barPixelH = (int)(barHeightDip * scale);
        var barScreenX = screen.X + (videoPixelW - barPixelW) / 2;
        var barScreenY = screen.Y + videoPixelH - barPixelH - (int)(16 * scale);
        _overlayWindow?.PositionOverlay(barScreenX, barScreenY, barPixelW, barPixelH);

        // 3. Floating top bar (top-right in fullscreen, top-left in windowed)
        var isFullscreen = MainWindow.Instance?.IsFullscreen == true;
        _topBarWindow?.SetFullscreenMode(isFullscreen);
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
            var topWidthDip = Math.Min(600, Math.Max(260, (int)VideoHost.ActualWidth - 32));
            var topHeightDip = 46;
            var topPixelW = (int)(topWidthDip * scale);
            var topPixelH = (int)(topHeightDip * scale);
            var topScreenX = screen.X + (int)(16 * scale);
            var topScreenY = screen.Y + (int)(12 * scale);
            _topBarWindow?.PositionOverlay(topScreenX, topScreenY, topPixelW, topPixelH);
        }

        if (_vm.HasMedia) _videoHost.Show();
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

