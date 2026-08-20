using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.Services;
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
            InterpHint.Text = "可与 RTX 超分同时开。TensorRT 首次会编译引擎，界面可能停几秒；之后会复用已有 .engine。";
            RifeStatusText.Text = _vm.RifeStatusSummary;

            DecodeCombo.SelectedIndex = _vm.DecodeModeIndex;
            CompatibilitySwitch.IsOn = _vm.CompatibilityMode;
            UpscaleSwitch.IsOn = _vm.UpscaleEnabled;
            HdrSwitch.IsOn = _vm.HdrEnabled;
            InterpCombo.SelectedIndex = _vm.InterpolationLevel;
            RifeModelCombo.SelectedIndex = _vm.RifeModelIndex;
            RifeTargetCombo.SelectedIndex = _vm.RifeTargetModeIndex;
            SelectComboByTag(SkipBackwardCombo, _vm.SkipBackwardSeconds.ToString());
            SelectComboByTag(SkipForwardCombo, _vm.SkipForwardSeconds.ToString());
            AutoPlayNextSwitch.IsOn = _vm.AutoPlayNext;
            SubtitleLookupSwitch.IsOn = _vm.EnableSubtitleWordLookup;
            SubtitleAutoPauseSwitch.IsOn = _vm.SubtitleLookupAutoPause;
            SelectComboByTag(SubtitleFontSizeCombo, _vm.SubtitleFontSize.ToString());
            SubtitleTranslationSwitch.IsOn = _vm.EnableSubtitleTranslation;
            SelectComboByTag(SubtitleTranslationModelCombo, _vm.SubtitleTranslationModel);
            _vm.RefreshTranslationStatus();
            _vm.RefreshRifeStatus();
            SubtitleTranslationHint.Text = _vm.SubtitleTranslationStatus;
            RifeStatusText.Text = _vm.RifeStatusSummary;
            _vm.PropertyChanged -= OnSettingsVmPropertyChanged;
            _vm.PropertyChanged += OnSettingsVmPropertyChanged;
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

    private async void OnMoveFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibraryFolderViewModel folder }) return;

        var targets = await _vm.GetOtherLibrariesAsync(folder.LibraryId);
        var xamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot;
        if (targets.Count == 0)
        {
            var empty = new ContentDialog
            {
                Title = "迁移到其他媒体库",
                Content = "请先新建另一个媒体库，再迁移此文件夹。",
                CloseButtonText = "确定",
                XamlRoot = xamlRoot
            };
            ThemeManager.ApplyToDialog(empty);
            await empty.ShowAsync();
            return;
        }

        var name = System.IO.Path.GetFileName(folder.Path.TrimEnd('\\', '/'));
        var combo = ThemeManager.CreateDialogComboBox();
        var itemForeground = ThemeManager.GetBrush("TextPrimaryBrush", ThemeManager.CurrentSkin.TextPrimary);
        foreach (var (id, libName) in targets)
            combo.Items.Add(new ComboBoxItem { Content = libName, Tag = id, Foreground = itemForeground });
        combo.SelectedIndex = 0;

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(ThemeManager.CreateDialogText($"将根目录「{name}」从「{folder.LibraryName}」迁移到："));
        body.Children.Add(combo);
        body.Children.Add(ThemeManager.CreateDialogText(
            "文件仍留在原位置。缩略图、播放进度和续播记录会一起转到目标媒体库。",
            secondary: true));

        var dialog = new ContentDialog
        {
            Title = "迁移到其他媒体库",
            Content = body,
            PrimaryButtonText = "迁移",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (combo.SelectedItem is not ComboBoxItem { Tag: int targetId }) return;

        var error = await _vm.MoveFolderToLibraryAsync(folder, targetId);
        FoldersEmpty.Visibility = _vm.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (error is null) return;

        var fail = new ContentDialog
        {
            Title = "无法迁移",
            Content = error,
            CloseButtonText = "确定",
            XamlRoot = xamlRoot
        };
        ThemeManager.ApplyToDialog(fail);
        await fail.ShowAsync();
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

    private void OnSubtitleLookupToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.EnableSubtitleWordLookup = SubtitleLookupSwitch.IsOn;
        _vm.Save();
    }

    private void OnSubtitleAutoPauseToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.SubtitleLookupAutoPause = SubtitleAutoPauseSwitch.IsOn;
        _vm.Save();
    }

    private void OnSettingsVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SubtitleTranslationStatus) && SubtitleTranslationHint is not null)
            SubtitleTranslationHint.Text = _vm.SubtitleTranslationStatus;
        if (e.PropertyName == nameof(SettingsViewModel.EnableSubtitleTranslation) && SubtitleTranslationSwitch is not null
            && SubtitleTranslationSwitch.IsOn != _vm.EnableSubtitleTranslation)
        {
            _isLoading = true;
            SubtitleTranslationSwitch.IsOn = _vm.EnableSubtitleTranslation;
            _isLoading = false;
        }
        if (e.PropertyName == nameof(SettingsViewModel.RifeStatusSummary) && RifeStatusText is not null)
            RifeStatusText.Text = _vm.RifeStatusSummary;
        if (e.PropertyName == nameof(SettingsViewModel.IsRifeConfiguring) && RifeConfigProgress is not null && ConfigureRifeBtn is not null)
        {
            RifeConfigProgress.Visibility = _vm.IsRifeConfiguring ? Visibility.Visible : Visibility.Collapsed;
            ConfigureRifeBtn.IsEnabled = !_vm.IsRifeConfiguring;
        }
        if (e.PropertyName == nameof(SettingsViewModel.RifeConfigProgress) && RifeConfigProgress is not null)
            RifeConfigProgress.Value = _vm.RifeConfigProgress;
    }

    private void OnRifeModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.RifeModelIndex = RifeModelCombo.SelectedIndex;
        _vm.Save();
    }

    private void OnRifeTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.RifeTargetModeIndex = RifeTargetCombo.SelectedIndex;
        _vm.Save();
    }

    private async void OnConfigureRifeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (ConfigureRifeBtn is not null) ConfigureRifeBtn.IsEnabled = false;
        if (RifeConfigProgress is not null)
        {
            RifeConfigProgress.Visibility = Visibility.Visible;
            RifeConfigProgress.IsIndeterminate = true;
        }

        await _vm.ConfigureRifeRuntimeAsync();

        if (RifeConfigProgress is not null) RifeConfigProgress.Visibility = Visibility.Collapsed;
        if (ConfigureRifeBtn is not null) ConfigureRifeBtn.IsEnabled = true;
        if (RifeStatusText is not null) RifeStatusText.Text = _vm.RifeStatusSummary;

        _vm.OpenRifeFolder();

        var xamlRoot = Content.XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot;
        if (xamlRoot is not null)
        {
            var dialog = new ContentDialog
            {
                Title = "NVIDIA AI 增强环境已初始化",
                Content = new TextBlock
                {
                    Text = "已为您在本地创建标准运行环境目录，并已自动打开该文件夹！\n\n您可点击「下载插件与模型」按钮下载插件包并解压到该目录中，即可开启满血 TensorRT AI 插帧。",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13
                },
                PrimaryButtonText = "打开下载页面",
                CloseButtonText = "我知道了",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot
            };
            ThemeManager.ApplyToDialog(dialog);
            var res = await dialog.ShowAsync();
            if (res == ContentDialogResult.Primary)
            {
                OnDownloadRifeClick(sender, e);
            }
        }
    }

    private void OnDownloadRifeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://github.com/AmusementClub/vs-mlrt/releases",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnOpenRifeFolderClick(object sender, RoutedEventArgs e) => _vm?.OpenRifeFolder();

    private void OnSubtitleTranslationToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.EnableSubtitleTranslation = SubtitleTranslationSwitch.IsOn;
        _vm.Save();
    }

    private void OnSubtitleTranslationModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || SubtitleTranslationModelCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.SubtitleTranslationModel = tag;
        _vm.Save();
    }

    private void OnOpenModelsFolderClick(object sender, RoutedEventArgs e) => _vm?.OpenModelsFolder();

    private void OnSubtitleFontSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || SubtitleFontSizeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out var size))
        {
            _vm.SubtitleFontSize = size;
            _vm.Save();
        }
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
            ["vivid_azure"] = (SkinCard_vivid_azure, SkinCheck_vivid_azure),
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
