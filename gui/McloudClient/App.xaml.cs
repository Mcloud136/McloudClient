using Microsoft.UI.Xaml;
using McloudClient.Core;
using McloudClient.Panel;
using McloudClient.Services;

namespace McloudClient;

public partial class App : Application
{
    private Window? _window;
    private TrayService? _tray;
    private KernelService? _kernel;

    /// <summary>App 级会话协调者（审查 A2）。</summary>
    public static SessionCoordinator Session { get; } = new();

    /// <summary>管道名（命令行 --pipe 解析，审查 B2）。</summary>
    public static string PipeName { get; private set; } = AppConfig.PipeName;

    /// <summary>内核就绪状态（GUI 自动管理内核进程）。</summary>
    public static bool KernelReady { get; private set; }

    /// <summary>
    /// 全进程共享的内核 IPC 客户端。内核管道为多连接并发模型（C+B），
    /// GUI 所有页面/VM 复用同一实例；IpcClient 内部按 id 多路复用。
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
        Session.Ipc = Ipc;

        // 自动管理内核：管道未就绪则拉起子进程（随 GUI 退出终止）。
        _kernel = new KernelService();
        _ = Task.Run(async () =>
        {
            KernelReady = await _kernel.EnsureRunningAsync(PipeName);
            if (!KernelReady) return;
            try
            {
                // 内核重启后秘密不会从 managed-profile 恢复；仅从受保护存储重新注入内存。
                await SubscriptionSync.InjectCapabilitySecretsAsync(
                    Ipc, SecretStore.LoadCapabilitySecrets());
            }
            catch (Exception ex)
            {
                // 只记录异常类型，绝不记录 IPC 参数或秘密。
                var logDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "McloudClient", "logs");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(Path.Combine(logDir, "gui-crash.log"),
                    $"{DateTimeOffset.Now:O} capability restore failed: {ex.GetType().Name}\n\n");
            }
        });

        // QQ 式：启动 = 小登录框（纯 QQ 式，未登录不可用代理）
        _window = new LoginWindow();
        _window.Activate();
    }

    /// <summary>退出前释放内核子进程（Job Object 兜底，显式释放更稳妥）。</summary>
    public static void ShutdownKernel()
    {
        var app = (App)Current;
        app._kernel?.Dispose();
        app._kernel = null;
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