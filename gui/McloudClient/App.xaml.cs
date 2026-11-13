using Microsoft.UI.Xaml;
using McloudClient.Services;

namespace McloudClient;

public partial class App : Application
{
    private Window? _window;
    private TrayService? _tray;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
        _tray = new TrayService();
        _tray.Initialize(_window);
    }
}