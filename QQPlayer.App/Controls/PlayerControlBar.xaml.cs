using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.ViewModels;
using QQPlayer.Playback;

namespace QQPlayer.App.Controls;

public sealed partial class PlayerControlBar : UserControl
{
    private PlayerViewModel _vm = null!;
    private bool _scrubbing;

    public PlayerControlBar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => OnDataContextChanged();
    }

    public event Action? BackRequested;

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnDataContextChanged()
    {
        if (DataContext is not PlayerViewModel vm) return;
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.TracksChanged -= RebuildTrackMenus;
        }
        _vm = vm;
        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.TracksChanged += RebuildTrackMenus;

        SyncPlayPauseIcon();
        SyncTimeTexts();
        SyncAdjacent();
        RebuildTrackMenus();

        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSeekPointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSeekPointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSeekPointerCaptureLost), true);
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
                if (!_scrubbing) SyncTimeTexts();
                break;
            case nameof(PlayerViewModel.IsMuted):
                MuteIcon.Glyph = _vm.IsMuted ? "\uE74F" : "\uE767";
                break;
            case nameof(PlayerViewModel.CanPlayPrevious):
            case nameof(PlayerViewModel.CanPlayNext):
                SyncAdjacent();
                break;
        }
    }

    private void SyncPlayPauseIcon()
    {
        PlayPauseIcon.Glyph = _vm.IsPlaying ? "\uE769" : "\uE768";
    }

    private void SyncTimeTexts()
    {
        TimeText.Text = $"{FormatTime(_vm.Position)} / {FormatTime(_vm.Duration)}";
    }

    private void SyncAdjacent()
    {
        PrevButton.IsEnabled = _vm.CanPlayPrevious;
        NextButton.IsEnabled = _vm.CanPlayNext;
    }

    private void RebuildTrackMenus()
    {
        if (_vm is null) return;
        AudioFlyout.Items.Clear();
        if (_vm.AudioTracks.Count == 0)
        {
            AudioFlyout.Items.Add(new MenuFlyoutItem { Text = "无音轨", IsEnabled = false });
        }
        else
        {
            foreach (var track in _vm.AudioTracks)
            {
                var item = new MenuFlyoutItem { Text = track.Label, Tag = track.Id };
                item.Click += OnAudioClick;
                AudioFlyout.Items.Add(item);
            }
        }

        SubFlyout.Items.Clear();
        var off = new MenuFlyoutItem { Text = "关闭字幕", Tag = 0 };
        off.Click += OnSubClick;
        SubFlyout.Items.Add(off);
        foreach (var track in _vm.SubtitleTracks)
        {
            var item = new MenuFlyoutItem { Text = track.Label, Tag = track.Id };
            item.Click += OnSubClick;
            SubFlyout.Items.Add(item);
        }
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

    private void OnSkipForwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute(10.0);

    private void OnSeekPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _scrubbing = true;
        _vm.IsScrubbing = true;
    }

    private void OnSeekPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        _vm.IsScrubbing = false;
        _vm.SeekToCommand.Execute(SeekSlider.Value);
    }

    private void OnSeekPointerCaptureLost(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        _vm.IsScrubbing = false;
        _vm.SeekToCommand.Execute(SeekSlider.Value);
    }

    private void OnSeekValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_scrubbing && _vm is not null) TimeText.Text = $"{FormatTime(e.NewValue)} / {FormatTime(_vm.Duration)}";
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

    private void OnEnhanceClick(object sender, RoutedEventArgs e) => _vm.ToggleEnhancePanelCommand.Execute(null);

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => _vm.ToggleFullscreenCommand.Execute(null);

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag })
            _vm.Speed = double.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
    }
}
