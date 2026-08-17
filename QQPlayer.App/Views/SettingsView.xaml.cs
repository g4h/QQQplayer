using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QQPlayer.App.ViewModels;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace QQPlayer.App.Views;

public sealed partial class SettingsView : Page
{
    private SettingsViewModel _vm = null!;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<SettingsViewModel>();
        DataContext = _vm;
        FoldersList.ItemsSource = _vm.Folders;
        HiddenFoldersList.ItemsSource = _vm.HiddenFolders;

        GpuText.Text = _vm.GpuSummary;
        var exeTime = System.IO.File.GetLastWriteTime(typeof(App).Assembly.Location);
        AppVersionText.Text = $"v2.0.0 (WinUI 3 + libmpv + Ruffle 双引擎 · 构建于 {exeTime:yyyy-MM-dd HH:mm})";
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
        if (folder is null) return;
        await _vm.AddFolderAsync(folder.Path);
        FoldersEmpty.Visibility = _vm.Folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnJellyfinConnectClick(object sender, RoutedEventArgs e)
    {
        _vm.JellyfinServerUrl = JellyfinUrlBox.Text.Trim();
        _vm.JellyfinUserName = JellyfinUserBox.Text.Trim();
        _vm.JellyfinPassword = JellyfinPassBox.Password;
        _vm.JellyfinIgnoreCert = JellyfinCertSwitch.IsOn;
        JellyfinConnectButton.IsEnabled = false;
        try
        {
            await _vm.ConnectJellyfinAsync();
            JellyfinStatusText.Text = _vm.JellyfinStatus;
            JellyfinPassBox.Password = string.Empty;
        }
        finally
        {
            JellyfinConnectButton.IsEnabled = true;
        }
    }

    private async void OnJellyfinDisconnectClick(object sender, RoutedEventArgs e)
    {
        await _vm.DisconnectJellyfinAsync();
        JellyfinStatusText.Text = _vm.JellyfinStatus;
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e) => _vm.RequestAddFolder();

    private void OnShowHiddenToggled(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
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
        if (_vm is null || DecodeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.DecodeModeIndex = int.Parse(tag);
        _vm.CompatibilityMode = _vm.DecodeModeIndex == 3;
        CompatibilitySwitch.IsOn = _vm.CompatibilityMode;
        _vm.Save();
    }

    private void OnCompatibilityToggled(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.CompatibilityMode = CompatibilitySwitch.IsOn;
        if (_vm.CompatibilityMode) _vm.DecodeModeIndex = 3;
        _vm.Save();
    }

    private void OnUpscaleToggled(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.UpscaleEnabled = UpscaleSwitch.IsOn;
        _vm.Save();
    }

    private void OnHdrToggled(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.HdrEnabled = HdrSwitch.IsOn;
        _vm.Save();
    }

    private void OnInterpChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || InterpCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.InterpolationLevel = int.Parse(tag);
        _vm.Save();
    }

    private void OnSkipBackwardChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || SkipBackwardCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out var seconds))
        {
            _vm.SkipBackwardSeconds = seconds;
            _vm.Save();
        }
    }

    private void OnSkipForwardChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || SkipForwardCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (int.TryParse(tag, out var seconds))
        {
            _vm.SkipForwardSeconds = seconds;
            _vm.Save();
        }
    }
}
