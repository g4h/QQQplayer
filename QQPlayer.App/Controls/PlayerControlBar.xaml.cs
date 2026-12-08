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
            case nameof(PlayerViewModel.RifeTargetMode):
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
            case nameof(PlayerViewModel.SubtitleFontSize):
                RebuildTrackMenus();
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
        if (SkipLargeBackwardButton is not null)
            ToolTipService.SetToolTip(SkipLargeBackwardButton, $"大快退 {_vm.SkipLargeSeconds} 秒 (Ctrl+←)");
        if (SkipLargeForwardButton is not null)
            ToolTipService.SetToolTip(SkipLargeForwardButton, $"大快进 {_vm.SkipLargeSeconds} 秒 (Ctrl+→)");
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
        if (EnhanceMaxQualityItem is not null)
        {
            EnhanceMaxQualityItem.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
            EnhanceMaxQualityItem.IsChecked = _vm.IsMaxQualityEnabled;
        }
        if (EnhanceMaxQualitySeparator is not null)
            EnhanceMaxQualitySeparator.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
        if (EnhanceUpscaleItem is not null)
        {
            EnhanceUpscaleItem.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
            EnhanceUpscaleItem.IsChecked = _vm.IsUpscaleEnabled;
        }
        if (EnhanceHdrItem is not null)
        {
            EnhanceHdrItem.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
            EnhanceHdrItem.IsChecked = _vm.IsHdrEnabled;
        }
        if (InterpOffItem is not null && Interp60Item is not null && InterpHighItem is not null)
        {
            InterpOffItem.Text = _vm.InterpolationLevel == 0 ? "✓ 关闭" : "关闭";
            Interp60Item.Text = _vm.InterpolationLevel == 1 ? "✓ 基础平滑 (Oversample 消除抖动)" : "基础平滑 (Oversample 消除抖动)";
            InterpHighItem.Text = _vm.InterpolationLevel == 2 ? "✓ 高刷平滑 (Mitchell 动态插值)" : "高刷平滑 (Mitchell 动态插值)";
            if (InterpNvofItem is not null)
            {
                InterpNvofItem.Visibility = Visibility.Visible;
                InterpNvofItem.Text = _vm.InterpolationLevel == 3 ? "✓ ⚡ GPU 极速光流插帧 (全显卡·免模型)" : "⚡ GPU 极速光流插帧 (全显卡·免模型)";
            }
            if (EnhanceRifeSubMenu is not null)
            {
                EnhanceRifeSubMenu.Visibility = Visibility.Visible;
                var isRifeActive = _vm.InterpolationLevel == 4;
                var currentMode = _vm.RifeTargetMode;

                if (InterpRife2xItem is not null)
                    InterpRife2xItem.Text = (isRifeActive && currentMode == "2x") ? "✓ 2× 原帧倍频 (24→48, 30→60)" : "2× 原帧倍频 (24→48, 30→60)";
                if (InterpRife60Item is not null)
                    InterpRife60Item.Text = (isRifeActive && (currentMode == "60" || string.IsNullOrEmpty(currentMode))) ? "✓ 60 FPS (标准流畅)" : "60 FPS (标准流畅)";
                if (InterpRife120Item is not null)
                    InterpRife120Item.Text = (isRifeActive && currentMode == "120") ? "✓ 120 FPS (高刷显示器)" : "120 FPS (高刷显示器)";
                if (InterpRife144Item is not null)
                    InterpRife144Item.Text = (isRifeActive && currentMode == "144") ? "✓ 144 FPS (电竞高刷)" : "144 FPS (电竞高刷)";
                if (InterpRifeDisplayItem is not null)
                    InterpRifeDisplayItem.Text = (isRifeActive && currentMode == "display") ? "✓ 匹配显示器刷新率" : "匹配显示器刷新率";
            }
        }
        if (DecodeAutoItem is not null && DecodeNvdecItem is not null && DecodeD3d11Item is not null && DecodeSoftwareItem is not null)
        {
            DecodeAutoItem.Text = _vm.DecodeModeIndex == 0 ? "✓ 自动 (NVDEC→D3D11VA→软解)" : "自动 (NVDEC→D3D11VA→软解)";
            DecodeNvdecItem.Text = _vm.DecodeModeIndex == 1 ? "✓ NVDEC (NVIDIA)" : "NVDEC (NVIDIA)";
            DecodeD3d11Item.Text = _vm.DecodeModeIndex == 2 ? "✓ D3D11VA" : "D3D11VA";
            DecodeSoftwareItem.Text = _vm.DecodeModeIndex == 3 ? "✓ 纯软件解码" : "纯软件解码";
        }
        _enhancingSyncing = false;
    }

    private void RebuildTrackMenus()
    {
        if (_vm is null) return;
        AudioFlyout.Items.Clear();
        if (_vm.AudioTracks.Count == 0)
        {
            AudioFlyout.Items.Add(CreateOverlayMenuItem("无可用音轨", enabled: false));
        }
        else
        {
            foreach (var track in _vm.AudioTracks)
            {
                var item = CreateOverlayMenuItem(track.Selected ? "✓ " + track.Label : track.Label);
                item.Tag = track.Id;
                item.Click += OnAudioClick;
                AudioFlyout.Items.Add(item);
            }
        }

        SubFlyout.Items.Clear();
        var subtitleSelected = _vm.SubtitleTracks.Any(x => x.Selected);
        var off = CreateOverlayMenuItem(subtitleSelected ? "关闭字幕" : "✓ 关闭字幕");
        off.Tag = 0;
        off.Click += OnSubClick;
        SubFlyout.Items.Add(off);
        foreach (var track in _vm.SubtitleTracks)
        {
            var item = CreateOverlayMenuItem(track.Selected ? "✓ " + track.Label : track.Label);
            item.Tag = track.Id;
            item.Click += OnSubClick;
            SubFlyout.Items.Add(item);
        }

        SubFlyout.Items.Add(new MenuFlyoutSeparator());
        var aiToggle = new ToggleMenuFlyoutItem
        {
            Text = "AI 翻译字幕",
            IsChecked = _vm.IsSubtitleTranslationEnabled
        };
        ApplyOverlayStyle(aiToggle, "OverlayToggleMenuFlyoutItemStyle");
        aiToggle.Click += OnAiTranslateToggleClick;
        SubFlyout.Items.Add(aiToggle);

        SubFlyout.Items.Add(new MenuFlyoutSeparator());
        var sizeMenu = new MenuFlyoutSubItem { Text = "字幕字号" };
        ApplyOverlayStyle(sizeMenu, "OverlayMenuFlyoutSubItemStyle");
        int[] fontSizes = [28, 36, 44, 52, 60, 72, 88];
        string[] sizeLabels = ["28px (小)", "36px (较小)", "44px (标准)", "52px (中)", "60px (大)", "72px (特大)", "88px (超大)"];
        for (var i = 0; i < fontSizes.Length; i++)
        {
            var size = fontSizes[i];
            var label = sizeLabels[i];
            var isCurrent = _vm.SubtitleFontSize == size || (_vm.SubtitleFontSize <= 0 && size == 44);
            var item = CreateOverlayMenuItem(isCurrent ? "✓ " + label : label);
            item.Tag = size;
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

    private static MenuFlyoutItem CreateOverlayMenuItem(string text, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        ApplyOverlayStyle(item, "OverlayMenuFlyoutItemStyle");
        return item;
    }

    private static void ApplyOverlayStyle(FrameworkElement element, string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var style) && style is Style s)
            element.Style = s;
        element.RequestedTheme = ElementTheme.Dark;
        if (element is Control control)
        {
            if (Application.Current.Resources.TryGetValue("PlayerOverlayFlyoutTextPrimaryBrush", out var brush) && brush is Microsoft.UI.Xaml.Media.Brush b)
                control.Foreground = b;
            else
                control.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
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

    private void OnSkipBackwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute(-(double)_vm.SkipBackwardSeconds);

    private void OnSkipForwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute((double)_vm.SkipForwardSeconds);

    private void OnSkipLargeBackwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute(-(double)_vm.SkipLargeSeconds);

    private void OnSkipLargeForwardClick(object sender, RoutedEventArgs e) => _vm.SkipCommand.Execute((double)_vm.SkipLargeSeconds);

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

    private void OnSubFlyoutOpening(object sender, object e) => RebuildTrackMenus();

    private void OnAiTranslateToggleClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not ToggleMenuFlyoutItem item) return;
        _vm.IsSubtitleTranslationEnabled = item.IsChecked;
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => _vm.ToggleFullscreenCommand.Execute(null);

    private void OnSpeedFlyoutOpening(object sender, object e) => SyncSpeedMenu();

    private void SyncSpeedMenu()
    {
        if (_vm is null || SpeedFlyout is null) return;
        foreach (var itemBase in SpeedFlyout.Items)
        {
            if (itemBase is MenuFlyoutItem item && item.Tag is string tag && double.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s))
            {
                var isCurrent = Math.Abs(_vm.Speed - s) < 0.01;
                var baseLabel = tag == "1.0" ? "1.0× (正常)" : $"{tag}×";
                item.Text = isCurrent ? "✓ " + baseLabel : baseLabel;
            }
        }
    }

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag })
        {
            _vm.Speed = double.Parse(tag, System.Globalization.CultureInfo.InvariantCulture);
            SyncSpeedMenu();
        }
    }

    private void OnEnhanceFlyoutOpening(object sender, object e) => SyncEnhanceControls();

    private void OnEnhanceMaxQualityClick(object sender, RoutedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null) return;
        _vm.SetMaxQualityEnabled(EnhanceMaxQualityItem.IsChecked);
        SyncEnhanceControls();
    }

    private void OnEnhanceUpscaleClick(object sender, RoutedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null) return;
        _vm.IsUpscaleEnabled = EnhanceUpscaleItem.IsChecked;
        SyncEnhanceControls();
    }

    private void OnEnhanceHdrClick(object sender, RoutedEventArgs e)
    {
        if (_enhancingSyncing || _vm is null) return;
        _vm.IsHdrEnabled = EnhanceHdrItem.IsChecked;
        SyncEnhanceControls();
    }

    private void OnEnhanceInterpClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem { Tag: string tag }) return;
        _vm.InterpolationLevel = int.Parse(tag);
        SyncEnhanceControls();
    }

    private void OnEnhanceRifeModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem { Tag: string mode }) return;
        _vm.SetRifeTargetMode(mode);
        SyncEnhanceControls();
    }

    private void OnEnhanceDecodeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not MenuFlyoutItem { Tag: string tag }) return;
        _vm.DecodeModeIndex = int.Parse(tag);
        SyncEnhanceControls();
    }
}

