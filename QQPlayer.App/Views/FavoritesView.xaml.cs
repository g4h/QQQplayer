using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QQPlayer.App.ViewModels;

namespace QQPlayer.App.Views;

public sealed partial class FavoritesView : Page
{
    private FavoritesViewModel? _vm;

    public FavoritesView()
    {
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = App.Services.Resolve<FavoritesViewModel>();
        DataContext = _vm;
        await _vm.LoadAsync();
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_vm is not null) _vm.SearchText = sender.Text;
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) await _vm.LoadAsync();
    }

    private void OnOpenFolderTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FavoriteFolderGroupViewModel group })
        {
            _vm?.OpenFolderCommand.Execute(group);
        }
    }

    private void OnUnfavoriteTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FavoriteFolderGroupViewModel group })
        {
            _vm?.RemoveFavoriteCommand.Execute(group);
        }
    }
}
