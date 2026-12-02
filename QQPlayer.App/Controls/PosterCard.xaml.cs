using System.Diagnostics;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QQPlayer.App.Services;
using QQPlayer.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace QQPlayer.App.Controls;

public sealed partial class PosterCard : UserControl
{
    public static readonly DependencyProperty ItemProperty =
        DependencyProperty.Register(nameof(Item), typeof(LibraryItemViewModel), typeof(PosterCard),
            new PropertyMetadata(null, OnItemChanged));

    public LibraryItemViewModel? Item
    {
        get => (LibraryItemViewModel?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public PosterCard()
    {
        InitializeComponent();
    }

    private static void OnItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((PosterCard)d).OnItemChanged();
    }

    private LibraryItemViewModel? _subscribed;

    private void OnItemChanged()
    {
        if (_subscribed is not null) _subscribed.PropertyChanged -= OnItemPropertyChanged;
        DataContext = Item;
        _subscribed = Item;
        if (Item is null) return;
        Item.PropertyChanged += OnItemPropertyChanged;

        RefreshThumbnail();
        RefreshBadges();
    }

    private void OnItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryItemViewModel.ThumbnailPath))
            RefreshThumbnail();
        else if (e.PropertyName is nameof(LibraryItemViewModel.ProgressFraction)
                 or nameof(LibraryItemViewModel.IsPlaying)
                 or nameof(LibraryItemViewModel.Completed))
            RefreshBadges();
    }

    private void RefreshBadges()
    {
        if (Item is null) return;
        WatchedBadge.Visibility = Item.Completed ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = !Item.Completed && Item.ProgressFraction > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        Progress.Value = Item.ProgressFraction;
        PlayingBadge.Visibility = Item.IsPlaying ? Visibility.Visible : Visibility.Collapsed;

        var q = Item.QualityTag;
        QualityBadge.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;
        QualityText.Text = q;

        var hdr = Item.HdrTag;
        HdrBadge.Visibility = string.IsNullOrEmpty(hdr) ? Visibility.Collapsed : Visibility.Visible;
        HdrText.Text = hdr;

        var codec = Item.CodecTag;
        CodecBadge.Visibility = string.IsNullOrEmpty(codec) ? Visibility.Collapsed : Visibility.Visible;
        CodecText.Text = codec;
    }

    private void RefreshThumbnail()
    {
        if (Item is null) return;
        var path = Item.ThumbnailPath;
        if (string.IsNullOrEmpty(path))
        {
            ShowPlaceholder();
            return;
        }

        try
        {
            var uri = path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? new Uri(path)
                : new Uri(path, UriKind.Absolute);
            if (ThumbnailImage.Source is BitmapImage existing
                && existing.UriSource == uri)
                return;

            var bmp = new BitmapImage { DecodePixelWidth = 428 };
            bmp.ImageFailed += (_, _) => ShowPlaceholder();
            bmp.UriSource = uri;
            ThumbnailImage.Source = bmp;
            ThumbnailImage.Visibility = Visibility.Visible;
            Placeholder.Visibility = Visibility.Collapsed;
        }
        catch
        {
            ShowPlaceholder();
        }
    }

    private void ShowPlaceholder()
    {
        ThumbnailImage.Visibility = Visibility.Collapsed;
        Placeholder.Visibility = Visibility.Visible;
        if (Item?.IsSwf == true)
        {
            PlaceholderIcon.Glyph = "\uE945"; // Flash / Lightning
            if (Application.Current.Resources.TryGetValue("AccentBrush", out var accent))
                PlaceholderIcon.Foreground = (Brush)accent;
        }
        else
        {
            PlaceholderIcon.Glyph = "\uE8B7"; // Videos / Movie reel
            if (Application.Current.Resources.TryGetValue("AccentLightBrush", out var accentLight))
                PlaceholderIcon.Foreground = (Brush)accentLight;
        }
    }

    private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (Application.Current.Resources.TryGetValue("CardHoverBrush", out var hover))
            CardBorder.Background = (Brush)hover;
        if (Application.Current.Resources.TryGetValue("AccentBrush", out var accent))
            CardBorder.BorderBrush = (Brush)accent;
        HoverOverlay.Visibility = Visibility.Visible;
    }

    private void OnPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (Application.Current.Resources.TryGetValue("CardBackgroundBrush", out var bg))
            CardBorder.Background = (Brush)bg;
        if (Application.Current.Resources.TryGetValue("CardBorderBrush", out var border))
            CardBorder.BorderBrush = (Brush)border;
        HoverOverlay.Visibility = Visibility.Collapsed;
    }


    private void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (Item is not null) MainWindow.Instance?.PlayItem(Item);
    }

    private void OnPlayFromStartClick(object sender, RoutedEventArgs e)
    {
        if (Item is not null) MainWindow.Instance?.PlayPath(Item.Path);
    }

    private async void OnToggleWatchedClick(object sender, RoutedEventArgs e)
    {
        if (Item is null) return;
        var libVm = App.Services.Resolve<LibraryViewModel>();
        await libVm.ToggleItemWatchedAsync(Item);
    }

    private void OnOpenInExplorerClick(object sender, RoutedEventArgs e)
    {
        if (Item is null || string.IsNullOrEmpty(Item.Path)) return;
        try
        {
            if (File.Exists(Item.Path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Item.Path}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (Item is null || string.IsNullOrEmpty(Item.Path)) return;
        try
        {
            var dp = new DataPackage();
            dp.SetText(Item.Path);
            Clipboard.SetContent(dp);
        }
        catch { }
    }

    private async void OnDeleteDiskFileClick(object sender, RoutedEventArgs e)
    {
        if (Item is null || Item.IsJellyfin || string.IsNullOrEmpty(Item.Path)) return;
        var dialog = new ContentDialog
        {
            Title = "删除硬盘文件",
            Content = $"确定要永久删除本地文件「{Item.FileName}」吗？\n\n路径：{Item.Path}\n\n此操作将直接删除硬盘上的文件且无法撤销！",
            PrimaryButtonText = "永久删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot ?? MainWindow.Instance?.Content?.XamlRoot
        };
        ThemeManager.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var libVm = App.Services.Resolve<LibraryViewModel>();
        await libVm.DeleteDiskFileAsync(Item);
    }
}

