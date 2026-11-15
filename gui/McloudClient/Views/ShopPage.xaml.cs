using Microsoft.UI.Xaml.Controls;
using McloudClient.ViewModels;

namespace McloudClient.Views;

public sealed partial class ShopPage : Page
{
    public ShopViewModel ViewModel { get; }

    public ShopPage()
    {
        ViewModel = new ShopViewModel(App.Session);
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadCommand.ExecuteAsync(null);
    }
}