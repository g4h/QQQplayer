using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.ViewModels;
using QQPlayer.Playback;

namespace QQPlayer.App.Controls;

public sealed partial class PlayerControlBar : UserControl
{
    private PlayerViewModel _vm = null!;
    private bool _scrubbing;
    private bool _enhancingSyncing;
    private double _scrubValue;

    public PlayerControlBar()
    {
        InitializeComponent();
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSeekPointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSeekPointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSeekPointerCaptureLost), true);
        DataContextChanged += (_, _) => OnDataContextChanged();
    }

    public event Action? BackRequested;

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnDataContextChanged()
    {
        if (DataContext is not PlayerViewModel vm) return;
        if (!ReferenceEquals(_vm, vm))
        {
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _vm.TracksChanged -= RebuildTrackMenus;
            }
            _vm = vm;
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.TracksChanged += RebuildTrackMenus;

        }

        SyncPlayPauseIcon();
        SyncPosition();
        SyncAdjacent();
        SyncEnhanceControls();
        SyncSkipTooltips();
        SyncFlashMode();
        RebuildTrackMenus();
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.IsPlaying):
                SyncPlayPauseIcon();
                break;
            case nameof(PlayerViewModel.Position):
            case nameof(PlayerViewModel.Duration):
                SyncPosition();
                break;
            case nameof(PlayerViewModel.IsMuted):
                MuteIcon.Glyph = _vm.IsMuted ? "\uE74F" : "\uE767";
                break;
            case nameof(PlayerViewModel.CanPlayPrevious):
            case nameof(PlayerViewModel.CanPlayNext):
                SyncAdjacent();
                break;
            case nameof(PlayerViewModel.IsUpscaleEnabled):
            case nameof(PlayerViewModel.IsHdrEnabled):
            case nameof(PlayerViewModel.InterpolationLevel):
            case nameof(PlayerViewModel.DecodeModeIndex):
                SyncEnhanceControls();
                break;
            case nameof(PlayerViewModel.SkipBackwardSeconds):
            case nameof(PlayerViewModel.SkipForwardSeconds):
                SyncSkipTooltips();
                break;
            case nameof(PlayerViewModel.IsFlashActive):
                SyncFlashMode();
                break;
        }
    }

    private void SyncFlashMode()
    {
        if (_vm is null) return;
        var flash = _vm.IsFlashActive;
        if (EnhanceButton is not null) EnhanceButton.Visibility = flash ? Visibility.Collapsed : Visibility.Visible;
        if (AudioButton is not null) AudioButton.Visibility = flash ? Visibility.Collapsed : Visibility.Visible;
        if (SubButton is not null) SubButton.Visibility = flash ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncSkipTooltips()
    {
        if (_vm is null) return;
        ToolTipService.SetToolTip(SkipBackwardButton, $"快退 {_vm.SkipBackwardSeconds} 秒 (←)");
        ToolTipService.SetToolTip(SkipForwardButton, $"快进 {_vm.SkipForwardSeconds} 秒 (→)");
    }

    private void SyncPlayPauseIcon()
    {
        PlayPauseIcon.Glyph = _vm.IsPlaying ? "\uE769" : "\uE768";
    }

    private void SyncPosition()
    {
        if (_vm is null || _scrubbing) return;
        if (Math.Abs(SeekSlider.Maximum - _vm.Duration) > 0.01)
        {
            SeekSlider.Maximum = Math.Max(0, _vm.Duration);
        }
        if (Math.Abs(SeekSlider.Value - _vm.Position) > 0.05)
        {
            SeekSlider.Value = Math.Clamp(_vm.Position, 0, Math.Max(0, _vm.Duration));
        }
        SyncTimeTexts();
    }

    private void SyncTimeTexts()
    {
        if (_vm is null) return;
        TimeText.Text = $"{FormatTime(_vm.Position)} / {FormatTime(_vm.Duration)}";
    }

    private void SyncAdjacent()
    {
        PrevButton.IsEnabled = _vm.CanPlayPrevious;
        NextButton.IsEnabled = _vm.CanPlayNext;
    }

    public void SyncEnhanceControls()
    {
        if (_vm is null) return;
        _enhancingSyncing = true;
        FlyoutUpscaleSwitch.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
        FlyoutHdrSwitch.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
        FlyoutUpscaleSwitch.IsOn = _vm.IsUpscaleEnabled;
        FlyoutHdrSwitch.IsOn = _vm.IsHdrEnabled;
        FlyoutInterpCombo.SelectedIndex = Math.Clamp(_vm.InterpolationLevel, 0, 2);
        FlyoutDecodeCombo.SelectedIndex = Math.Clamp(_vm.DecodeModeIndex, 0, 3);
        _enhancingSyncing = false;
    }

    private void RebuildTrackMenus()
    {
        if (_vm is null) return;
        AudioFlyout.Items.Clear();
        if (_vm.AudioTracks.Count == 0)
        {
            AudioFlyout.Items.Add(new MenuFlyoutItem { Text = "无可用音轨", IsEnabled = false });
        }
        else
        {
            foreach (var track in _vm.AudioTracks)
            {
                var item = new MenuFlyoutItem { Text = track.Selected ? "✓ " + track.Label : track.Label, Tag = track.Id };
                item.Click += OnAudioClick;
                AudioFlyout.Items.Add(item);
            }
        }

        SubFlyout.Items.Clear();
        var subtitleSelected = _vm.SubtitleTracks.Any(x => x.Selected);
        var off = new MenuFlyoutItem { Text = subtitleSelected ? "关闭字幕" : "✓ 关闭字幕", Tag = 0 };
        off.Click += OnSubClick;
        SubFlyout.Items.Add(off);
        foreach (var track in _vm.SubtitleTracks)
        {
            var item = new MenuFlyoutItem { Text = track.Selected ? "✓ " + track.Label : track.Label, Tag = track.Id };
            item.Click += OnSubClick;
            SubFlyout.Items.Add(item);
        }

        SubFlyout.Items.Add(new MenuFlyoutSeparator());
        var sizeMenu = new MenuFlyoutSubItem { Text = "字幕字号" };
        int[] fontSizes = [28, 36, 44, 52, 60, 72, 88];
        string[] sizeLabels = ["28px (小)", "36px (较小)", "44px (标准)", "52px (中)", "60px (大)", "72px (特大)", "88px (超大)"];
        for (var i = 0; i < fontSizes.Length; i++)
        {
            var size = fontSizes[i];
            var label = sizeLabels[i];
            var isCurrent = _vm.SubtitleFontSize == size || (_vm.SubtitleFontSize <= 0 && size == 44);
            var item = new MenuFlyoutItem { Text = isCurrent ? "✓ " + label : label, Tag = size };
            item.Click += (s, e) =>
            {
                if (s is MenuFlyoutItem { Tag: int newSize })
                {
                    _vm.SubtitleFontSize = newSize;
                    RebuildTrackMenus();
                }
            };
            sizeMenu.Items.Add(item);
        }
        SubFlyout.Items.Add(sizeMenu);
    }

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => _vm.PlayPauseCommand.Execute(null);

    private void OnPrevClick(object sender, RoutedEventArgs e) => _vm.PlayPreviousCommand.Execute(null);

    private void OnNextClick(object sender, RoutedEventArgs e) => _vm.PlayNextCommand.Execute(null);

    private void OnSkipBackwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute(-(double)_vm.SkipBackwardSeconds);

    private void OnSkipForwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute((double)_vm.SkipForwardSeconds);

    private void OnSeekPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _scrubbing = true;
        _scrubValue = SeekSlider.Value;
        if (_vm is not null) _vm.IsScrubbing = true;
    }

    private void OnSeekPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => CommitSeek();

    private void OnSeekPointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => CommitSeek();

    private void CommitSeek()
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        if (_vm is not null)
        {
            _vm.IsScrubbing = false;
            _vm.SeekToCommand.Execute(_scrubValue);
        }
    }

    private void OnSeekValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_scrubbing) _scrubValue = e.NewValue;
        if (_vm is not null) TimeText.Text = $"{FormatTime(e.NewValue)} / {FormatTime(_vm.Duration)}";
    }

    private void OnMuteClick(object sender, RoutedEventArgs e) => _vm.IsMuted = !_vm.IsMuted;

    private void OnAudioClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: int id })
            _vm.SelectAudioCommand.Execute(id);
    }

    private void OnSubClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: int id })
            _vm.SelectSubtitleCommand.Execute(id);
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => _vm.ToggleFullscreenCommand.Execute(null);

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag })
            _vm.Speed = double.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
    }

    private void OnFlyoutUpscaleToggled(object sender, RoutedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null) return;
        _vm.IsUpscaleEnabled = FlyoutUpscaleSwitch.IsOn;
    }

    private void OnFlyoutHdrToggled(object sender, RoutedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null) return;
        _vm.IsHdrEnabled = FlyoutHdrSwitch.IsOn;
    }

    private void OnFlyoutInterpChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null || FlyoutInterpCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.InterpolationLevel = int.Parse(tag);
    }

    private void OnFlyoutDecodeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null || FlyoutDecodeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.DecodeModeIndex = int.Parse(tag);
    }
}

