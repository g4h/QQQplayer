using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class SettingsView : Page
{
    private SettingsViewModel _vm = null!;
    private bool _isLoading = true;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoading = true;
        try
        {
            _vm = App.Services.Resolve<SettingsViewModel>();
            DataContext = _vm;
            FoldersList.ItemsSource = _vm.Folders;
            HiddenFoldersList.ItemsSource = _vm.HiddenFolders;

            GpuText.Text = _vm.GpuSummary;
            var ver = typeof(App).Assembly.GetName().Version;
            var verStr = ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "2.1.0";
            string dateStr = DateTime.Now.ToString("yyyy-MM-dd");
            try
            {
                var loc = typeof(App).Assembly.Location;
                if (!string.IsNullOrEmpty(loc) && System.IO.File.Exists(loc))
                {
                    var exeTime = System.IO.File.GetLastWriteTime(loc);
                    dateStr = exeTime.ToString("yyyy-MM-dd HH:mm");
                }
            }
            catch { }

            AppVersionText.Text = $"v{verStr} (WinUI 3 + libmpv + Ruffle 双引擎 · 构建于 {dateStr})";
            UpscaleSwitch.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
            HdrSwitch.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
            if (!_vm.HasNvidiaGpu)
            {
                UpscaleSwitch.IsOn = false;
                HdrSwitch.IsOn = false;
            }

            InterpCombo.IsEnabled = _vm.InterpolationEngineAvailable;
            InterpHint.Text = $"{_vm.InterpolationEngineName} 始终可用";
            RifeHint.Text = _vm.RifeAvailable
                ? $"{_vm.RifeEngineName} 已检测到，当前版本仍使用 mpv 运动插帧。"
                : "RIFE（VapourSynth）为预留接口，设置 QPLAYER_RIFE_DIR 后可在后续版本启用。";

            DecodeCombo.SelectedIndex = _vm.DecodeModeIndex;
            CompatibilitySwitch.IsOn = _vm.CompatibilityMode;
            UpscaleSwitch.IsOn = _vm.UpscaleEnabled;
            HdrSwitch.IsOn = _vm.HdrEnabled;
            InterpCombo.SelectedIndex = _vm.InterpolationLevel;
            SelectComboByTag(SkipBackwardCombo, _vm.SkipBackwardSeconds.ToString());
            SelectComboByTag(SkipForwardCombo, _vm.SkipForwardSeconds.ToString());
            AutoPlayNextSwitch.IsOn = _vm.AutoPlayNext;
            RefreshSkinSelection(_vm.ThemeSkin);

            _vm.AddFolderRequested -= OnAddFolderRequested;
            _vm.AddFolderRequested += OnAddFolderRequested;
            JellyfinUrlBox.Text = _vm.JellyfinServerUrl;
            JellyfinUserBox.Text = _vm.JellyfinUserName;
            JellyfinCertSwitch.IsOn = _vm.JellyfinIgnoreCert;
            JellyfinStatusText.Text = _vm.JellyfinStatus;
            ShowHiddenSwitch.IsOn = _vm.ShowHiddenFolders;
            await _vm.LoadAsync();
            FoldersEmpty.Visibility = _vm.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HiddenEmpty.Visibility = _vm.HiddenFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _isLoading = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag as string == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0 && combo.SelectedIndex < 0) combo.SelectedIndex = 2;
    }

    private void OnAddFolderRequested() => _ = PickFolderAsync();

    private async void OnRemoveFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LibraryFolderViewModel folder })
        {
            await _vm.RemoveFolderAsync(folder);
            FoldersEmpty.Visibility = _vm.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task PickFolderAsync()
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.VideosLibrary,
            CommitButtonText = "加入媒体库"
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, MainWindow.Instance!.Hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null)
        {
            await _vm.AddFolderAsync(folder.Path, recursive: true);
            FoldersEmpty.Visibility = _vm.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e) => _ = PickFolderAsync();

    private async void OnJellyfinConnectClick(object sender, RoutedEventArgs e)
    {
        _vm.JellyfinServerUrl = JellyfinUrlBox.Text.Trim();
        _vm.JellyfinUserName = JellyfinUserBox.Text.Trim();
        _vm.JellyfinPassword = JellyfinPassBox.Password;
        _vm.JellyfinIgnoreCert = JellyfinCertSwitch.IsOn;
        var err = await _vm.ConnectJellyfinAsync();
        JellyfinStatusText.Text = err ?? _vm.JellyfinStatus;
        _vm.Save();
    }

    private async void OnJellyfinDisconnectClick(object sender, RoutedEventArgs e)
    {
        await _vm.DisconnectJellyfinAsync();
        JellyfinStatusText.Text = _vm.JellyfinStatus;
        _vm.Save();
    }

    private void OnShowHiddenToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.ShowHiddenFolders = ShowHiddenSwitch.IsOn;
        _vm.Save();
    }

    private async void OnUnhideFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SettingsViewModel.HiddenFolderViewModel folder })
        {
            await _vm.UnhideFolderAsync(folder);
            HiddenEmpty.Visibility = _vm.HiddenFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnDecodeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || DecodeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.DecodeModeIndex = int.Parse(tag);
        _vm.CompatibilityMode = _vm.DecodeModeIndex == 3;
        CompatibilitySwitch.IsOn = _vm.CompatibilityMode;
        _vm.Save();
    }

    private void OnCompatibilityToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.CompatibilityMode = CompatibilitySwitch.IsOn;
        if (_vm.CompatibilityMode) _vm.DecodeModeIndex = 3;
        _vm.Save();
    }

    private void OnUpscaleToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.UpscaleEnabled = UpscaleSwitch.IsOn;
        _vm.Save();
    }

    private void OnHdrToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.HdrEnabled = HdrSwitch.IsOn;
        _vm.Save();
    }

    private void OnInterpChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || InterpCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.InterpolationLevel = int.Parse(tag);
        _vm.Save();
    }

    private void OnSkipBackwardChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || SkipBackwardCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out var seconds))
        {
            _vm.SkipBackwardSeconds = seconds;
            _vm.Save();
        }
    }

    private void OnSkipForwardChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || SkipForwardCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out var seconds))
        {
            _vm.SkipForwardSeconds = seconds;
            _vm.Save();
        }
    }

    private void OnAutoPlayNextToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.AutoPlayNext = AutoPlayNextSwitch.IsOn;
        _vm.Save();
    }

    private void OnSkinTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string skinId } && _vm is not null)
        {
            _vm.SelectSkin(skinId);
            RefreshSkinSelection(skinId);
        }
    }

    private void RefreshSkinSelection(string currentSkin)
    {
        var skinMap = new Dictionary<string, (Border? Card, FontIcon? Check)>
        {
            ["light_pure"] = (SkinCard_light_pure, SkinCheck_light_pure),
            ["light_warm"] = (SkinCard_light_warm, SkinCheck_light_warm),
            ["light_sky"] = (SkinCard_light_sky, SkinCheck_light_sky),
            ["vivid_cyber"] = (SkinCard_vivid_cyber, SkinCheck_vivid_cyber),
            ["vivid_azure"] = (SkinCard_vivid_azure, SkinCheck_vivid_azure),
            ["vivid_sunset"] = (SkinCard_vivid_sunset, SkinCheck_vivid_sunset),
        };

        foreach (var (key, (card, check)) in skinMap)
        {
            bool isSelected = string.Equals(key, currentSkin, StringComparison.OrdinalIgnoreCase);
            if (check is not null)
                check.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;

            if (card is not null)
            {
                if (isSelected && Application.Current.Resources.TryGetValue("AccentBrush", out var accent))
                {
                    card.BorderBrush = (Brush)accent;
                    card.BorderThickness = new Thickness(2);
                }
                else if (Application.Current.Resources.TryGetValue("CardBorderBrush", out var border))
                {
                    card.BorderBrush = (Brush)border;
                    card.BorderThickness = new Thickness(1);
                }
            }
        }
    }

    private void OnSkinPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            if (Application.Current.Resources.TryGetValue("CardHoverBrush", out var hover))
                border.Background = (Brush)hover;
        }
    }

    private void OnSkinPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            if (Application.Current.Resources.TryGetValue("CardBackgroundBrush", out var bg))
                border.Background = (Brush)bg;
        }
    }
}
