using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using QQPlayer.Core.Services;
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
            ShortcutsList.ItemsSource = _vm.Shortcuts;
            ShortcutCategoryCombo.ItemsSource = _vm.ShortcutCategories;
            ShortcutCategoryCombo.SelectedItem = _vm.SelectedShortcutCategory;
            SettingsNavList.SelectedIndex = Math.Clamp(_vm.SelectedNavIndex, 0, 6);
            UpdateVisiblePanel(SettingsNavList.SelectedIndex);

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
            InterpHint.Text = "纯显存零拷贝后置插帧，无需 Python/VapourSynth，可与 RTX 超分 / HDR 同时开启，全 DX12 显卡通用。";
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
            SubtitleAsrSwitch.IsOn = _vm.EnableSubtitleAsr;
            SelectComboByTag(SubtitleAsrModelCombo, _vm.SubtitleAsrModel);
            _vm.RefreshTranslationStatus();
            _vm.RefreshAsrStatus();
            _vm.RefreshRifeStatus();
            SubtitleTranslationHint.Text = _vm.SubtitleTranslationStatus;
            SubtitleAsrHint.Text = _vm.SubtitleAsrStatus;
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
        if (folder is null) return;
        if (string.IsNullOrWhiteSpace(folder.Path))
        {
            await ShowMessageDialogAsync("无法添加", "无法读取该文件夹路径。请选择本地磁盘上的普通文件夹。");
            return;
        }

        var result = await _vm.AddFolderAsync(folder.Path, recursive: true);
        if (result.CanAbsorbDescendants)
        {
            if (!await ConfirmAbsorbAsync(result.Error)) return;
            result = await _vm.AddFolderAsync(folder.Path, recursive: true, absorbOverlappingDescendants: true);
        }
        if (result.Error is not null)
            await ShowMessageDialogAsync("无法添加文件夹", result.Error);

        FoldersEmpty.Visibility = _vm.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task<bool> ConfirmAbsorbAsync(string? message)
    {
        var dialog = new ContentDialog
        {
            Title = "目录重叠",
            Content = ThemeManager.CreateDialogText(message ?? "该文件夹与已有媒体库目录重叠。"),
            PrimaryButtonText = "并入并添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task ShowMessageDialogAsync(string title, string content)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = ThemeManager.CreateDialogText(content),
            CloseButtonText = "确定",
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        await dialog.ShowAsync();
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
        if (e.PropertyName == nameof(SettingsViewModel.SubtitleAsrStatus) && SubtitleAsrHint is not null)
            SubtitleAsrHint.Text = _vm.SubtitleAsrStatus;
        if (e.PropertyName == nameof(SettingsViewModel.EnableSubtitleTranslation) && SubtitleTranslationSwitch is not null
            && SubtitleTranslationSwitch.IsOn != _vm.EnableSubtitleTranslation)
        {
            _isLoading = true;
            SubtitleTranslationSwitch.IsOn = _vm.EnableSubtitleTranslation;
            _isLoading = false;
        }
        if (e.PropertyName == nameof(SettingsViewModel.EnableSubtitleAsr) && SubtitleAsrSwitch is not null
            && SubtitleAsrSwitch.IsOn != _vm.EnableSubtitleAsr)
        {
            _isLoading = true;
            SubtitleAsrSwitch.IsOn = _vm.EnableSubtitleAsr;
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
            RifeConfigProgress.IsIndeterminate = false;
            RifeConfigProgress.Value = 5;
        }

        await _vm.ConfigureRifeRuntimeAsync();

        if (RifeConfigProgress is not null) RifeConfigProgress.Visibility = Visibility.Collapsed;
        if (ConfigureRifeBtn is not null) ConfigureRifeBtn.IsEnabled = true;
        if (RifeStatusText is not null)
            RifeStatusText.Text = string.IsNullOrEmpty(_vm.RifeConfigStatus) ? _vm.RifeStatusSummary : _vm.RifeConfigStatus;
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

    private void OnSubtitleAsrToggled(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _vm is null) return;
        _vm.EnableSubtitleAsr = SubtitleAsrSwitch.IsOn;
        _vm.Save();
    }

    private void OnSubtitleAsrModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _vm is null || SubtitleAsrModelCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.SubtitleAsrModel = tag;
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

    private void OnShortcutCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || ShortcutCategoryCombo.SelectedItem is not string cat) return;
        _vm.SelectedShortcutCategory = cat;
    }

    private void OnShortcutSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_isLoading) return;
        _vm.ShortcutSearchText = sender.Text;
    }

    private async void OnResetAllShortcutsClick(object sender, RoutedEventArgs e)
    {
        var xamlRoot = Content.XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot;
        if (xamlRoot is null) return;

        var dialog = new ContentDialog
        {
            Title = "恢复默认快捷键",
            Content = new TextBlock
            {
                Text = "确定要将所有快捷键重置为系统出厂默认值吗？\n所有自定义的修改都将被覆盖。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13
            },
            PrimaryButtonText = "确定恢复",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _vm.ResetAllShortcuts();
            ShortcutConflictInfoBar.IsOpen = false;
        }
    }

    private void OnResetSingleShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ShortcutItemViewModel item })
        {
            _vm.ResetShortcut(item.Action);
            ShortcutConflictInfoBar.IsOpen = false;
        }
    }

    private void OnClearSingleShortcutClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ShortcutItemViewModel item })
        {
            _vm.UpdateShortcut(item.Action, new ShortcutGesture("None"));
            ShortcutConflictInfoBar.IsOpen = false;
        }
    }

    private async void OnShortcutKeyButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ShortcutItemViewModel item }) return;
        var xamlRoot = Content.XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot;
        if (xamlRoot is null) return;

        var recordedGesture = new ShortcutGesture("None");
        var keyDisplay = new TextBlock
        {
            Text = "请在键盘上按下您想设定的快捷键组合...",
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = (Brush)Application.Current.Resources["AccentBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 12)
        };

        var hintText = new TextBlock
        {
            Text = "支持组合键（如 Ctrl+Shift+P、Alt+F）或单键（如 Space、F11、C）。\n按 Esc 退出，按 Backspace/Delete 清除。",
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };

        var stack = new StackPanel
        {
            Spacing = 8,
            Padding = new Thickness(8),
            Children =
            {
                new TextBlock
                {
                    Text = $"正在为「{item.DisplayName}」录入新快捷键：",
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                },
                new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["CardBorderBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(16),
                    Child = keyDisplay
                },
                hintText
            }
        };

        var dialog = new ContentDialog
        {
            Title = $"修改快捷键 - {item.DisplayName}",
            Content = stack,
            PrimaryButtonText = "保存快捷键",
            SecondaryButtonText = "清除 (无)",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
            IsPrimaryButtonEnabled = false
        };

        dialog.PreviewKeyDown += (d, ke) =>
        {
            ke.Handled = true;
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            var key = ke.Key;
            // Ignore bare modifier key presses
            if (key is Windows.System.VirtualKey.Control or Windows.System.VirtualKey.Shift or Windows.System.VirtualKey.Menu or Windows.System.VirtualKey.LeftControl or Windows.System.VirtualKey.RightControl or Windows.System.VirtualKey.LeftShift or Windows.System.VirtualKey.RightShift or Windows.System.VirtualKey.LeftMenu or Windows.System.VirtualKey.RightMenu)
            {
                var modStr = "";
                if (ctrl) modStr += "Ctrl + ";
                if (alt) modStr += "Alt + ";
                if (shift) modStr += "Shift + ";
                keyDisplay.Text = modStr.TrimEnd(' ', '+');
                return;
            }

            if (key == Windows.System.VirtualKey.Escape)
            {
                dialog.Hide();
                return;
            }

            if (key is Windows.System.VirtualKey.Back or Windows.System.VirtualKey.Delete)
            {
                recordedGesture = new ShortcutGesture("None");
                keyDisplay.Text = "无 (已清除)";
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }

            var mods = ShortcutModifiers.None;
            if (ctrl) mods |= ShortcutModifiers.Ctrl;
            if (shift) mods |= ShortcutModifiers.Shift;
            if (alt) mods |= ShortcutModifiers.Alt;

            var rawKey = key.ToString();
            recordedGesture = new ShortcutGesture(rawKey, mods);
            keyDisplay.Text = recordedGesture.ToString();
            dialog.IsPrimaryButtonEnabled = true;
        };

        ThemeManager.ApplyToDialog(dialog);
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            _vm.UpdateShortcut(item.Action, recordedGesture);
            if (!string.IsNullOrEmpty(_vm.ShortcutConflictMessage))
            {
                ShortcutConflictInfoBar.Message = _vm.ShortcutConflictMessage;
                ShortcutConflictInfoBar.IsOpen = true;
            }
            else
            {
                ShortcutConflictInfoBar.IsOpen = false;
            }
        }
        else if (result == ContentDialogResult.Secondary)
        {
            _vm.UpdateShortcut(item.Action, new ShortcutGesture("None"));
            ShortcutConflictInfoBar.IsOpen = false;
        }
    }

    private void OnSettingsNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsNavList.SelectedIndex >= 0)
        {
            var idx = SettingsNavList.SelectedIndex;
            if (_vm is not null) _vm.SelectedNavIndex = idx;
            UpdateVisiblePanel(idx);
        }
    }

    private void UpdateVisiblePanel(int index)
    {
        if (Panel_Media is not null) Panel_Media.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Panel_Playback is not null) Panel_Playback.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (Panel_Subtitles is not null) Panel_Subtitles.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (Panel_Quality is not null) Panel_Quality.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        if (Panel_Themes is not null) Panel_Themes.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        if (Panel_Shortcuts is not null) Panel_Shortcuts.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        if (Panel_About is not null) Panel_About.Visibility = index == 6 ? Visibility.Visible : Visibility.Collapsed;
    }
}
