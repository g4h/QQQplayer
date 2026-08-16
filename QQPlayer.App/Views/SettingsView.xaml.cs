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

    public SettingsView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<SettingsViewModel>();
        DataContext = _vm;

        GpuText.Text = _vm.GpuSummary;

        // RTX section visible only on NVIDIA hardware.
        RtxPanel.Visibility = _vm.HasNvidiaGpu ? Visibility.Visible : Visibility.Collapsed;
        if (!_vm.HasNvidiaGpu)
        {
            UpscaleSwitch.IsOn = false;
            InterpCombo.IsEnabled = false;
        }

        InterpCombo.IsEnabled = _vm.InterpolationEngineAvailable;
        InterpHint.Text = _vm.InterpolationEngineAvailable
            ? $"{_vm.InterpolationEngineName} 已就绪"
            : $"{_vm.InterpolationEngineName} 未安装（预留接口）";

        DecodeCombo.SelectedIndex = _vm.DecodeModeIndex;
        CompatibilitySwitch.IsOn = _vm.CompatibilityMode;
        UpscaleSwitch.IsOn = _vm.UpscaleEnabled;
        InterpCombo.SelectedIndex = _vm.InterpolationLevel;

        _vm.AddFolderRequested -= OnAddFolderRequested;
        _vm.AddFolderRequested += OnAddFolderRequested;
        await _vm.LoadAsync();
        RenderFolders();
    }

    private void OnAddFolderRequested() => _ = PickFolderAsync();

    private void RenderFolders()
    {
        FoldersPanel.Children.Clear();
        if (_vm.Folders.Count == 0)
        {
            FoldersPanel.Children.Add(new TextBlock
            {
                Text = "尚未添加媒体库文件夹",
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                Margin = new Thickness(4)
            });
            return;
        }

        foreach (var folder in _vm.Folders)
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4), ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = folder.Path, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var status = new TextBlock { FontSize = 11, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
            status.Text = folder.IsActive ? (folder.Recursive ? "递归监控中" : "仅顶层") : "已停用";
            info.Children.Add(status);
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            var recursive = new ToggleSwitch
            {
                Header = "递归",
                IsOn = folder.Recursive,
                VerticalAlignment = VerticalAlignment.Center
            };
            recursive.Toggled += (_, _) => _ = _vm.SetFolderRecursiveAsync(folder, recursive.IsOn);
            Grid.SetColumn(recursive, 1);
            row.Children.Add(recursive);

            var remove = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 14 },
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x20, 0xE8, 0x4A, 0x4A)),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            remove.Click += async (_, _) =>
            {
                await _vm.RemoveFolderAsync(folder);
                RenderFolders();
            };
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);

            FoldersPanel.Children.Add(row);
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
        RenderFolders();
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e) => _vm.RequestAddFolder();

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

    private void OnInterpChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || InterpCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _vm.InterpolationLevel = int.Parse(tag);
        _vm.Save();
    }
}
