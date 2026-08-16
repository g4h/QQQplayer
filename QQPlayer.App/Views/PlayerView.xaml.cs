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
    private readonly DispatcherTimer _hideTimer;
    private bool _enhanceSyncing;

    public PlayerView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => PositionVideo();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _hideTimer.Tick += (_, _) => HideChrome();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<PlayerViewModel>();
        _videoHost = App.Services.Resolve<VideoSurfaceHost>();
        DataContext = _vm;
        Bar.DataContext = _vm;
        Bar.BackRequested -= OnBackToLibrary;
        Bar.BackRequested += OnBackToLibrary;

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
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        _videoHost.MouseWheel += OnVideoMouseWheel;
        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.MouseMove += OnVideoMouseMove;

        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        VideoHost.SizeChanged += OnVideoHostSizeChanged;
        MainWindow.Instance!.FullscreenChanged -= OnFullscreenChanged;
        MainWindow.Instance!.FullscreenChanged += OnFullscreenChanged;

        SyncEnhancePanel();
        _ = PositionVideoAsync();
        SyncEmptyState();
        ResetChromeTimer();
    }

    private void OnPlayMediaRequested(QQPlayer.Data.Entities.MediaFile media, double start) =>
        _ = MainWindow.Instance?.PlayMediaAsync(media, start);

    private void OnFullscreenChanged()
    {
        ShowChrome();
        RestartHideTimer();
        _ = PositionVideoAsync();
    }

    private void OnVideoHostSizeChanged(object sender, SizeChangedEventArgs e) => PositionVideo();

    private void OnFullscreenRequested() => MainWindow.Instance?.ToggleFullscreen();

    private void OnBackToLibrary()
    {
        App.Services.Resolve<PlaybackManager>().Stop();
        MainWindow.Instance?.NavigateToLibrary();
    }

    private void OnVideoClick()
    {
        ResetChromeTimer();
        _vm.PlayPauseCommand.Execute(null);
    }

    private void OnVideoMouseWheel(int delta)
    {
        ResetChromeTimer();
        _vm.Volume = Math.Clamp(_vm.Volume + (delta > 0 ? 5 : -5), 0, 100);
    }

    private void OnVideoMouseMove()
    {
        if (ControlBarHost.Visibility != Visibility.Visible)
            ShowChrome();
        RestartHideTimer();
    }

    private void OnChromePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        ShowChrome();
        _hideTimer.Stop();
    }

    private void OnHoverStripEntered(object sender, PointerRoutedEventArgs e) => ResetChromeTimer();

    private void OnChromePointerMoved(object sender, PointerRoutedEventArgs e) => ResetChromeTimer();

    private void OnOpenFileClick(object sender, RoutedEventArgs e) => MainWindow.Instance?.OpenFilePicker();

    private void ResetChromeTimer()
    {
        ShowChrome();
        RestartHideTimer();
    }

    private void RestartHideTimer()
    {
        _hideTimer.Stop();
        if (_vm?.HasMedia == true)
            _hideTimer.Start();
    }

    private void ShowChrome()
    {
        var changed = ControlBarHost.Visibility != Visibility.Visible;
        ControlBarHost.Visibility = Visibility.Visible;
        HoverStrip.Visibility = Visibility.Collapsed;
        if (changed) PositionVideo();
    }

    private void HideChrome()
    {
        _hideTimer.Stop();
        if (_vm?.HasMedia != true) return;
        if (_vm.IsEnhancePanelOpen) return;
        if (ControlBarHost.Visibility == Visibility.Collapsed
            && HoverStrip.Visibility == Visibility.Collapsed)
            return;
        ControlBarHost.Visibility = Visibility.Collapsed;
        // Do not keep a reserved hover strip: it leaves a black bar and the video
        // HWND never covers the bottom. Mouse moves on the video surface already
        // bring the bar back.
        HoverStrip.Visibility = Visibility.Collapsed;
        VideoHost.UpdateLayout();
        PositionVideo();
        _ = PositionVideoAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _hideTimer.Stop();
        _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm.FullscreenRequested -= OnFullscreenRequested;
        _vm.PlayMediaRequested -= OnPlayMediaRequested;
        if (MainWindow.Instance is { } window) window.Root.PreviewKeyDown -= OnWindowKeyDown;
        _videoHost.MouseMove -= OnVideoMouseMove;
        _videoHost.DoubleClick -= OnFullscreenRequested;
        _videoHost.Click -= OnVideoClick;
        _videoHost.MouseWheel -= OnVideoMouseWheel;
        VideoHost.SizeChanged -= OnVideoHostSizeChanged;
        if (MainWindow.Instance is { } w2) w2.FullscreenChanged -= OnFullscreenChanged;
        _videoHost.Hide();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.HasMedia))
        {
            SyncEmptyState();
            ResetChromeTimer();
        }
        else if (e.PropertyName == nameof(PlayerViewModel.IsEnhancePanelOpen))
        {
            EnhancePanel.Visibility = _vm.IsEnhancePanelOpen ? Visibility.Visible : Visibility.Collapsed;
            if (_vm.IsEnhancePanelOpen)
            {
                ShowChrome();
                _hideTimer.Stop();
            }
            else
            {
                ResetChromeTimer();
            }
            PositionVideo();
        }
    }

    private void SyncEmptyState()
    {
        var hasMedia = _vm.HasMedia;
        EmptyState.Visibility = hasMedia ? Visibility.Collapsed : Visibility.Visible;
        if (!hasMedia)
        {
            _videoHost.Hide();
            ShowChrome();
            _hideTimer.Stop();
        }
        else
        {
            _videoHost.Show();
            PositionVideo();
        }
    }

    private void SyncEnhancePanel()
    {
        _enhanceSyncing = true;
        UpscaleSwitch.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
        HdrSwitch.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
        UpscaleSwitch.IsOn = _vm.IsUpscaleEnabled;
        HdrSwitch.IsOn = _vm.IsHdrEnabled;
        InterpCombo.SelectedIndex = _vm.InterpolationLevel;
        DecodeCombo.SelectedIndex = _vm.DecodeModeIndex;
        InterpHint.Text = $"{_vm.InterpolationEngineName} 始终可用";
        EnhancePanel.Visibility = _vm.IsEnhancePanelOpen ? Visibility.Visible : Visibility.Collapsed;
        _enhanceSyncing = false;
    }

    private void OnUpscaleToggled(object sender, RoutedEventArgs e)
    {
        if (_enhanceSyncing || _vm is null) return;
        _vm.IsUpscaleEnabled = UpscaleSwitch.IsOn;
    }

    private void OnHdrToggled(object sender, RoutedEventArgs e)
    {
        if (_enhanceSyncing || _vm is null) return;
        _vm.IsHdrEnabled = HdrSwitch.IsOn;
    }

    private void OnInterpChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_enhanceSyncing || _vm is null || InterpCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.InterpolationLevel = int.Parse(tag);
    }

    private void OnDecodeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_enhanceSyncing || _vm is null || DecodeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.DecodeModeIndex = int.Parse(tag);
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
                    MainWindow.Instance.ToggleFullscreen();
                else
                    OnBackToLibrary();
                e.Handled = true;
                break;
            case VirtualKey.M:
                _vm.IsMuted = !_vm.IsMuted;
                e.Handled = true;
                break;
            case VirtualKey.N:
                _vm.PlayNextCommand.Execute(null);
                e.Handled = true;
                break;
            case VirtualKey.P:
                _vm.PlayPreviousCommand.Execute(null);
                e.Handled = true;
                break;
        }
        ResetChromeTimer();
    }
}
