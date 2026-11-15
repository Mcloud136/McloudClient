using Microsoft.UI.Xaml.Controls;
using McloudClient.Core;
using McloudClient.ViewModels;

namespace McloudClient.Views;

public sealed partial class SubscriptionPage : Page
{
    public SubscriptionViewModel ViewModel { get; }

    public SubscriptionPage()
    {
        ViewModel = new SubscriptionViewModel(App.Session, App.Ipc);
        InitializeComponent();
    }
}