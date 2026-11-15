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

    /// <summary>
    /// 全进程共享的内核 IPC 客户端。内核管道为单连接模型（serve 一次只服务一条连接），
    /// 故 GUI 所有页面/VM 必须复用同一实例；IpcClient 内部 SemaphoreSlim 串行化请求。
    /// </summary>
    public static IpcClient Ipc { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "McloudClient", "logs");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(Path.Combine(logDir, "gui-crash.log"),
                $"{DateTimeOffset.Now:O} {e.Exception}\n\n");
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 单实例（审查 D10）
        if (!SessionCoordinator.TryAcquireSingleInstance())
        {
            Current.Exit();
            return;
        }

        PipeName = AppConfig.ResolvePipeName(Environment.GetCommandLineArgs());
        Ipc = new IpcClient($@"\\.\pipe\{PipeName}");

        // QQ 式：启动 = 小登录框（纯 QQ 式，未登录不可用代理）
        _window = new LoginWindow();
        _window.Activate();
    }

    /// <summary>登录成功后由 LoginWindow 调用：打开大主窗口 + 托盘。幂等（防重复打开）。</summary>
    public static void OpenMainWindow()
    {
        var app = (App)Current;
        if (app._window is MainWindow) return; // 已打开，幂等
        var main = new MainWindow();
        main.Activate();
        app._window = main;
        if (app._tray == null)
        {
            app._tray = new TrayService();
            app._tray.Initialize(main);
        }
    }
}