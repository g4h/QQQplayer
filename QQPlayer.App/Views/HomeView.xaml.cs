using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using QQPlayer.App.ViewModels;

namespace QQPlayer.App.Views;

public sealed partial class HomeView : Page
{
    private HomeViewModel? _vm;

    public HomeView()
    {
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<HomeViewModel>();
        DataContext = _vm;
        if (_vm.Libraries.Count == 0)
            await _vm.LoadAsync();
    }

    protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (_vm is not null)
        {
            _ = _vm.RefreshContinueWatchingOnlyAsync();
        }
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            if (Application.Current.Resources.TryGetValue("CardHoverBrush", out var hover))
                border.Background = (Brush)hover;
            if (Application.Current.Resources.TryGetValue("AccentBrush", out var accent))
                border.BorderBrush = (Brush)accent;
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            if (Application.Current.Resources.TryGetValue("CardBackgroundBrush", out var bg))
                border.Background = (Brush)bg;
            if (Application.Current.Resources.TryGetValue("CardBorderBrush", out var borderBrush))
                border.BorderBrush = (Brush)borderBrush;
        }
    }

    private void OnLibraryCardTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LibraryCardViewModel card })
        {
            _vm?.OpenLibraryCommand.Execute(card);
        }
    }

    private void OnViewGroupLibraryTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LibraryContinueWatchingGroupViewModel group })
        {
            _vm?.OpenGroupCommand.Execute(group);
        }
    }

    private void OnFavoriteFolderTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FavoriteFolderCardViewModel fav })
        {
            _vm?.OpenFavoriteFolderCommand.Execute(fav);
        }
    }

    private void OnOpenFileClick(object sender, RoutedEventArgs e) => _vm?.OpenFileCommand.Execute(null);

    private void OnCreateLibraryClick(object sender, RoutedEventArgs e) => _vm?.CreateLibraryCommand.Execute(null);

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.LoadAsync();
    }

    private void OnHideLibraryClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item
            && item.Parent is MenuFlyout flyout
            && flyout.Target is FrameworkElement { Tag: LibraryCardViewModel card })
        {
            _vm?.HideLibraryCommand.Execute(card);
        }
    }

    private void OnEnterLibraryClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item
            && item.Parent is MenuFlyout flyout
            && flyout.Target is FrameworkElement { Tag: LibraryCardViewModel card })
        {
            _vm?.OpenLibraryCommand.Execute(card);
        }
    }
}
