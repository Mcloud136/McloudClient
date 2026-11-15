using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McloudClient.Core;
using McloudClient.Panel;
using McloudClient.Services;

namespace McloudClient.ViewModels;

/// <summary>
/// 账户 ViewModel（v4 §3.2）。绑定 SessionCoordinator 状态。
/// 仅接触 AccountView（白名单），不接触 AuthSession/SecretStore。
/// </summary>
public partial class AccountViewModel : ObservableObject
{
    private readonly SessionCoordinator _session;

    [ObservableProperty] private string _email = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private bool _rememberMe;
    [ObservableProperty] private string _statusText = "未登录";
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isLoggedIn;

    // 账户信息（白名单字段）
    [ObservableProperty] private string _accountEmail = "";
    [ObservableProperty] private string _balance = "";
    [ObservableProperty] private string _expiry = "";
    [ObservableProperty] private string _trafficUsed = "";
    [ObservableProperty] private string _trafficTotal = "";
    [ObservableProperty] private string _planName = "";
    [ObservableProperty] private string _lastUpdated = "";

    // 自动更新
    [ObservableProperty] private string _updateStatus = $"当前版本 {UpdateService.CurrentVersion}";
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private bool _isUpdating;
    private UpdateManifest? _pendingManifest;
    private readonly UpdateService _update = new();

    public AccountViewModel(SessionCoordinator session)
    {
        _session = session;
        _session.StateChanged += OnStateChanged;
        OnStateChanged(_session.State);
    }

    private void OnStateChanged(SessionState state)
    {
        IsBusy = state == SessionState.Authenticating;
        IsLoggedIn = state is SessionState.Authenticated or SessionState.Degraded;
        ErrorText = _session.LastError ?? "";
        StatusText = state switch
        {
            SessionState.LoggedOut => "未登录",
            SessionState.Authenticating => "登录中...",
            SessionState.Authenticated => "已登录",
            SessionState.Degraded => "数据刷新失败（显示缓存）",
            SessionState.Locked => "账号已锁定",
            SessionState.Banned => "账号已被封禁",
            _ => "",
        };
        if (_session.CachedAccount is { } a)
        {
            AccountEmail = a.EmailMasked;
            Balance = $"{a.Balance:F2} 元";
            Expiry = a.ExpiredAt == null ? "永不过期"
                : DateTimeOffset.FromUnixTimeSeconds(a.ExpiredAt.Value).LocalDateTime.ToString("yyyy-MM-dd");
            TrafficUsed = FmtBytes(a.Upload + a.Download);
            TrafficTotal = FmtBytes(a.TransferEnable);
            PlanName = a.PlanName ?? "未知套餐";
            LastUpdated = $"上次更新: {a.LastUpdated.LocalDateTime:HH:mm:ss}";
        }
    }

    /// <summary>登录前同步回调（LoginPage 注入，兼容 UIA SetValue 不触发 PasswordChanged）。</summary>
    public Action? PreLoginSync { get; set; }

    [RelayCommand]
    private async Task LoginAsync()
    {
        PreLoginSync?.Invoke();
        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorText = "请输入邮箱和密码";
            return;
        }
        await _session.LoginAsync(Email.Trim(), Password, RememberMe);
        Password = ""; // 清除 UI 绑定（进程内密码由 AuthService 管理）
    }

    [RelayCommand]
    private async Task RefreshAsync() => await _session.RefreshAsync();

    [RelayCommand]
    private void Logout() => _session.Logout();

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if (IsUpdating) return;
        IsUpdating = true;
        UpdateStatus = "检查更新中...";
        try
        {
            var result = await _update.CheckAsync();
            if (result.Error is { } err && result.Manifest is null)
            {
                UpdateStatus = $"检查失败: {err}";
                UpdateAvailable = false;
                return;
            }
            _pendingManifest = result.Manifest;
            UpdateAvailable = result.HasUpdate;
            UpdateStatus = result.HasUpdate
                ? $"发现新版本 {result.Manifest!.Version}（当前 {result.CurrentVersion}），已验签"
                : $"已是最新版本 {result.CurrentVersion}";
        }
        finally { IsUpdating = false; }
    }

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (_pendingManifest is not { } m || IsUpdating) return;
        IsUpdating = true;
        try
        {
            UpdateStatus = $"下载 {m.Version} 中...";
            var progress = new Progress<double>(p => UpdateStatus = $"下载 {m.Version} 中... {p:P0}");
            var path = await _update.DownloadVerifiedAsync(m, progress);
            UpdateStatus = "校验通过，启动安装器（应用将退出）...";
            UpdateService.LaunchInstaller(path);
            // 安装器接管后退出自身（托盘退出语义：清代理 + 退出）。
            SystemProxy.Disable();
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            UpdateStatus = $"更新失败: {ex.Message}";
            IsUpdating = false;
        }
    }

    private static string FmtBytes(long b) => b switch
    {
        >= 1073741824 => $"{b / 1073741824.0:F2} GB",
        >= 1048576 => $"{b / 1048576.0:F2} MB",
        >= 1024 => $"{b / 1024.0:F2} KB",
        _ => $"{b} B",
    };
}