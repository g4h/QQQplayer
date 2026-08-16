using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.ViewModels;

namespace QQPlayer.App.Controls;

public sealed partial class PlayerControlBar : UserControl
{
    private PlayerViewModel _vm = null!;
    private bool _scrubbing;

    public PlayerControlBar()
    {
        InitializeComponent();
        // DataContextChanged fires whenever Bar.DataContext is set (after the page's
        // OnLoaded), unlike Loaded which fires before the parent page assigns it.
        DataContextChanged += (_, _) => OnDataContextChanged();
    }

    /// <summary>Raised when the back-to-library button is pressed.</summary>
    public event Action? BackRequested;

    /// <summary>Raised when the enhance flyout opens/closes (video window must hide under it).</summary>
    public event Action? EnhancePanelOpened;
    public event Action? EnhancePanelClosed;

    private void OnBackClick(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnEnhanceFlyoutOpening(object sender, object e) => EnhancePanelOpened?.Invoke();

    private void OnEnhanceFlyoutClosed(object sender, object e) => EnhancePanelClosed?.Invoke();
    private void OnDataContextChanged()
    {
        if (DataContext is not PlayerViewModel vm) return;
        if (ReferenceEquals(_vm, vm)) return;
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = vm;
        _vm.PropertyChanged += OnVmPropertyChanged;

        InterpCombo.IsEnabled = _vm.InterpolationEngineAvailable;
        InterpHint.Text = _vm.InterpolationEngineAvailable
            ? $"{_vm.InterpolationEngineName} 已就绪"
            : $"{_vm.InterpolationEngineName} 未安装 (预留接口)";
        InterpCombo.SelectedIndex = _vm.InterpolationLevel;
        DecodeCombo.SelectedIndex = _vm.DecodeModeIndex;
        UpscaleSwitch.IsOn = _vm.IsUpscaleEnabled;
        SyncPlayPauseIcon();
        SyncTimeTexts();

        // The Slider handles pointer events internally and can mark them handled, so
        // register with handledEventsToo=true to reliably detect drag start/end.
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

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }

    // ---------- Transport ----------

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => _vm.PlayPauseCommand.Execute(null);

    private void OnSkipBackClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute(-10.0);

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
        // Display-only: never seek on programmatic value changes.
        if (!_scrubbing) TimeText.Text = $"{FormatTime(e.NewValue)} / {FormatTime(_vm.Duration)}";
    }

    // ---------- Volume ----------

    private void OnMuteClick(object sender, RoutedEventArgs e) => _vm.IsMuted = !_vm.IsMuted;

    // ---------- Enhance ----------

    private void OnInterpSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InterpCombo.SelectedItem is ComboBoxItem { Tag: string tag } && _vm is not null)
        {
            _vm.InterpolationLevel = int.Parse(tag);
        }
    }

    private void OnDecodeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DecodeCombo.SelectedItem is ComboBoxItem { Tag: string tag } && _vm is not null)
        {
            _vm.DecodeModeIndex = int.Parse(tag);
        }
    }

    // ---------- Display ----------

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => _vm.ToggleFullscreenCommand.Execute(null);

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag })
        {
            _vm.Speed = double.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
