using Microsoft.UI.Xaml.Controls;
using McloudClient.Core;
using McloudClient.ViewModels;

namespace McloudClient.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        ViewModel = new SettingsViewModel(App.Ipc, App.Session);
        InitializeComponent();
    }
}