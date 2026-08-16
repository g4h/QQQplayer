using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QQPlayer.App.ViewModels;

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
        Progress.Visibility = Item.ProgressFraction > 0 ? Visibility.Visible : Visibility.Collapsed;
        Progress.Value = Item.ProgressFraction;
        PlayingBadge.Visibility = Item.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshThumbnail()
    {
        if (Item is null) return;
        if (!string.IsNullOrEmpty(Item.ThumbnailPath))
        {
            try
            {
                var bmp = new BitmapImage
                {
                    DecodePixelWidth = 400,
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache
                };
                bmp.ImageFailed += (_, _) => ShowPlaceholder();
                bmp.ImageOpened += (_, _) =>
                {
                    ThumbnailImage.Visibility = Visibility.Visible;
                    Placeholder.Visibility = Visibility.Collapsed;
                };
                bmp.UriSource = new Uri(Item.ThumbnailPath);
                ThumbnailImage.Source = bmp;
            }
            catch
            {
                ShowPlaceholder();
            }
        }
        else
        {
            ShowPlaceholder();
        }
    }

    private void ShowPlaceholder()
    {
        ThumbnailImage.Visibility = Visibility.Collapsed;
        Placeholder.Visibility = Visibility.Visible;
    }
    private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CardBorder.Background = (Brush)Application.Current.Resources["CardHoverBrush"];
    }

    private void OnPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CardBorder.Background = (Brush)Application.Current.Resources["CardBackgroundBrush"];
    }
}
