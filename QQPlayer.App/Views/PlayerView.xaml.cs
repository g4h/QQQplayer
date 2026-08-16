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
    private PlayerViewModel _vm = null!;
    private VideoSurfaceHost _videoHost = null!;

    public PlayerView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => PositionVideo();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<PlayerViewModel>();
        _videoHost = App.Services.Resolve<VideoSurfaceHost>();
        DataContext = _vm;
        Bar.DataContext = _vm;
        Bar.BackRequested -= OnBackToLibrary;
        Bar.BackRequested += OnBackToLibrary;
        Bar.EnhancePanelOpened -= OnEnhanceOpened;
        Bar.EnhancePanelOpened += OnEnhanceOpened;
        Bar.EnhancePanelClosed -= OnEnhanceClosed;
        Bar.EnhancePanelClosed += OnEnhanceClosed;

        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        _vm.FullscreenRequested += OnFullscreenRequested;

        MainWindow.Instance!.Root.PreviewKeyDown -= OnWindowKeyDown;
        MainWindow.Instance!.Root.PreviewKeyDown += OnWindowKeyDown;
        _videoHost.DoubleClick += OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.Click += OnVideoClick;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        _videoHost.MouseWheel += OnVideoMouseWheel;

        // Reposition the video once the host has a real size (fixes first-frame black box).
        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        VideoHost.SizeChanged += OnVideoHostSizeChanged;
        MainWindow.Instance!.FullscreenChanged -= OnFullscreenChanged;
        MainWindow.Instance!.FullscreenChanged += OnFullscreenChanged;

        _ = PositionVideoAsync();
        SyncEmptyState();
    }

    private void OnFullscreenChanged()
    {
        var fullscreen = MainWindow.Instance?.IsFullscreen == true;
        ControlBarHost.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        _ = PositionVideoAsync();
    }

    private void OnAppWindowChanged(object sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange) PositionVideo();
    }

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e) => PositionVideo();

    private void OnEnhanceOpened() => _videoHost.Hide();

    private void OnEnhanceClosed()
    {
        if (_vm.HasMedia) PositionVideo();
    }

    private void OnFullscreenRequested() => MainWindow.Instance?.ToggleFullscreen();

    private void OnBackToLibrary()
    {
        App.Services.Resolve<PlaybackManager>().Stop();
        MainWindow.Instance?.NavigateToLibrary();
    }

    private void OnVideoClick() => _vm.PlayPauseCommand.Execute(null);

    private void OnVideoMouseWheel(int delta)
    {
        _vm.Volume = Math.Clamp(_vm.Volume + (delta > 0 ? 5 : -5), 0, 100);
    }

    private void OnVideoMouseMove()
    {
        // Reserved: hover reveal was replaced by an always-visible bar (see PlayerView.xaml).
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        if (MainWindow.Instance is { } window) window.Root.PreviewKeyDown -= OnWindowKeyDown;
        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.DoubleClick -= OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        if (MainWindow.Instance is { } w) w.AppWindow.Changed -= OnAppWindowChanged;
        if (MainWindow.Instance is { } w2) w2.FullscreenChanged -= OnFullscreenChanged;
        _videoHost.Hide();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.HasMedia))
        {
            SyncEmptyState();
        }
    }

    private void SyncEmptyState()
    {
        var hasMedia = _vm.HasMedia;
        EmptyState.Visibility = hasMedia ? Visibility.Collapsed : Visibility.Visible;
        if (!hasMedia)
        {
            _videoHost.Hide();
        }
        else
        {
            _videoHost.Show();
            PositionVideo();
        }
    }

    private async Task PositionVideoAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(50);
            if (VideoHost.ActualWidth > 0 && VideoHost.ActualHeight > 0)
            {
                PositionVideo();
                return;
            }
        }
    }

    /// <summary>Moves the video HWND exactly over the VideoHost grid (DIP → physical px).</summary>
    private void PositionVideo()
    {
        if (_videoHost is null || !_videoHost.IsCreated) return;
        if (VideoHost.ActualWidth <= 0 || VideoHost.ActualHeight <= 0) return;

        var transform = VideoHost.TransformToVisual(null);
        var point = transform.TransformPoint(new Point(0, 0));
        var scale = XamlRoot.RasterizationScale;
        var screen = VideoSurfaceHost.ClientToScreen(MainWindow.Instance!.Hwnd,
            (int)(point.X * scale), (int)(point.Y * scale));
        _videoHost.PositionOnScreen(screen.X, screen.Y,
            (int)(VideoHost.ActualWidth * scale), (int)(VideoHost.ActualHeight * scale));
        if (_vm.HasMedia) _videoHost.Show();
    }

    // ---------- Keyboard ----------

    private void OnWindowKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Space:
                _vm.PlayPauseCommand.Execute(null);
                e.Handled = true;
                break;
            case VirtualKey.Left:
                _vm.SkipCommand.Execute(-10.0);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                _vm.SkipCommand.Execute(10.0);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                _vm.VolumeUpCommand.Execute(null);
                e.Handled = true;
                break;
            case VirtualKey.Down:
                _vm.VolumeDownCommand.Execute(null);
                e.Handled = true;
                break;
            case VirtualKey.F11:
                MainWindow.Instance?.ToggleFullscreen();
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                if (MainWindow.Instance?.IsFullscreen == true)
                {
                    MainWindow.Instance.ToggleFullscreen();
                }
                OnBackToLibrary();
                e.Handled = true;
                break;
            case VirtualKey.M:
                _vm.IsMuted = !_vm.IsMuted;
                e.Handled = true;
                break;
        }
    }
}
