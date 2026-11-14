using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using McloudClient.Core;
using McloudClient.ViewModels;

namespace McloudClient.Views;

public sealed partial class ProxyPage : Page
{
    public ProxyViewModel ViewModel { get; }
    private readonly DispatcherTimer _timer;

    public ProxyPage()
    {
        ViewModel = new ProxyViewModel(new IpcClient($@"\\.\pipe\{App.PipeName}"));
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await ViewModel.RefreshAsync();
        _timer.Start();
        Loaded += async (_, _) => await ViewModel.RefreshAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();
}