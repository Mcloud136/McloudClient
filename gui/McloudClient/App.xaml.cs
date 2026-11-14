using Microsoft.UI.Xaml;
using McloudClient.Core;
using McloudClient.Services;

namespace McloudClient;

public partial class App : Application
{
    private Window? _window;
    private TrayService? _tray;

    /// <summary>App 级会话协调者（审查 A2）。</summary>
    public static SessionCoordinator Session { get; } = new();

    /// <summary>管道名（命令行 --pipe 解析，审查 B2）。</summary>
    public static string PipeName { get; private set; } = AppConfig.PipeName;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 单实例（审查 D10）
        if (!SessionCoordinator.TryAcquireSingleInstance())
        {
            Current.Exit();
            return;
        }

        // 解析 --pipe（安装器传入）
        PipeName = AppConfig.ResolvePipeName(Environment.GetCommandLineArgs());

        _window = new MainWindow();
        _window.Activate();
        _tray = new TrayService();
        _tray.Initialize(_window);

        // 启动会话初始化（异步，不阻塞 UI）
        _ = Session.InitializeAsync();
    }
}