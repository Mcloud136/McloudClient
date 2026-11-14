using Microsoft.UI.Xaml.Controls;
using McloudClient.ViewModels;

namespace McloudClient.Views;

public sealed partial class AccountPage : Page
{
    public AccountViewModel ViewModel { get; }

    public AccountPage()
    {
        ViewModel = new AccountViewModel(App.Session);
        InitializeComponent();
    }
}