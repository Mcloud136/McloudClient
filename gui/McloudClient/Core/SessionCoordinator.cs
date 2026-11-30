using McloudClient.Panel;

namespace McloudClient.Core;

/// <summary>会话状态（v4 §3.2）。</summary>
public enum SessionState
{
    LoggedOut,
    Authenticating,
    Authenticated,
    Degraded,
    Locked,
    Banned,
}

/// <summary>
/// App 级会话协调者（v4 §3.2 / 审查 A2）。
/// 持有 AuthService；启动读凭据库→决定初始页；状态迁移；导航同步。
/// 纯 QQ 式（v5）：未登录不可用代理；登录后订阅同步+商店经此协调。
/// </summary>
public sealed class SessionCoordinator : IDisposable
{
    private readonly AuthService _auth = new();
    private SessionState _state = SessionState.LoggedOut;
    private AccountView? _cachedAccount;
    private string? _lastError;
    private static Mutex? _singleInstanceMutex;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private bool _autoSynced;

    /// <summary>状态变更事件（UI 订阅）。</summary>
    public event Action<SessionState>? StateChanged;

    /// <summary>订阅同步状态变更（代理页订阅）。</summary>
    public event Action? SyncStateChanged;

    /// <summary>最近一次订阅同步结果（代理页显示流量/到期/节点数）。</summary>
    public SubscriptionSyncResult? LastSync { get; private set; }

    /// <summary>订阅同步进行中。</summary>
    public bool IsSyncing { get; private set; }

    /// <summary>订阅同步错误（可空）。</summary>
    public string? SyncError { get; private set; }

    /// <summary>内核 IPC 客户端（App 启动时注入；解耦 WinUI 依赖便于离线测试）。</summary>
    public IpcClient? Ipc { get; set; }

    public SessionState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            StateChanged?.Invoke(value);
            // 登录成功后后台自动同步订阅（仅首次，避免重复）。
            if (value == SessionState.Authenticated && !_autoSynced)
            {
                _autoSynced = true;
                _ = Task.Run(() => SyncNowAsync());
            }
        }
    }

    /// <summary>缓存的账户视图（Degraded 时显示旧数据+时间戳）。</summary>
    public AccountView? CachedAccount => _cachedAccount;

    /// <summary>最近错误消息（登录页显示）。</summary>
    public string? LastError => _lastError;

    /// <summary>是否已认证（含 Degraded）。</summary>
    public bool IsAuthenticated => State is SessionState.Authenticated or SessionState.Degraded;

    /// <summary>单实例检查（审查 D10）。返回 false=已有实例运行。</summary>
    public static bool TryAcquireSingleInstance()
    {
        _singleInstanceMutex = new Mutex(true, @"Global\McloudClient.SingleInstance", out var createdNew);
        return createdNew;
    }

    /// <summary>启动流程：有凭据→静默登录；无→LoggedOut。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (!SecretStore.Exists())
        {
            State = SessionState.LoggedOut;
            return;
        }
        State = SessionState.Authenticating;
        try
        {
            var account = await _auth.TryStartupLoginAsync(ct);
            if (account != null)
            {
                _cachedAccount = account;
                State = SessionState.Authenticated;
            }
            else
            {
                State = SessionState.LoggedOut;
            }
        }
        catch (PanelException ex)
        {
            HandleAuthError(ex.Error);
        }
    }

    /// <summary>用户手动登录。</summary>
    public async Task LoginAsync(string email, string password, bool rememberMe, CancellationToken ct = default)
    {
        State = SessionState.Authenticating;
        _lastError = null;
        try
        {
            var account = await _auth.LoginAsync(email, password, rememberMe, ct);
            _cachedAccount = account;
            State = SessionState.Authenticated;
        }
        catch (PanelException ex)
        {
            HandleAuthError(ex.Error);
        }
    }

    /// <summary>刷新账户数据。失败→Degraded（缓存 DTO）。</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (!IsAuthenticated) return;
        try
        {
            var account = await _auth.VerifyAsync(ct);
            _cachedAccount = account;
            State = SessionState.Authenticated;
        }
        catch (PanelException ex)
        {
            if (ex.Error.Category == PanelErrorCategory.Expired)
            {
                // 静默重登已在 VerifyAsync 内尝试；仍失败→回登录页
                State = SessionState.LoggedOut;
                _lastError = "登录已过期，请重新登录";
            }
            else if (ex.Error.Category is PanelErrorCategory.Network or PanelErrorCategory.Server)
            {
                State = SessionState.Degraded;
                _lastError = ex.Error.Message;
            }
            else
            {
                HandleAuthError(ex.Error);
            }
        }
    }

    /// <summary>登出：仅清本地凭据与缓存，不调服务端（不影响其他设备）。</summary>
    public void Logout()
    {
        _auth.Logout();
        var ipc = Ipc;
        if (ipc != null)
        {
            _ = Task.Run(async () =>
            {
                try { await SubscriptionSync.InjectCapabilitySecretsAsync(ipc, Array.Empty<CapabilitySecretRecord>()); }
                catch { /* 登出仍继续；内核进程退出或下次启动也会清空内存 */ }
            });
        }
        _cachedAccount = null;
        _lastError = null;
        _autoSynced = false;
        LastSync = null;
        SyncError = null;
        State = SessionState.LoggedOut;
    }

    /// <summary>订阅同步（G2b）。失败抛异常，由 ViewModel 展示；内核保留旧配置。</summary>
    public Task<SubscriptionSyncResult> SyncSubscriptionAsync(IpcClient ipc, CancellationToken ct = default)
        => _auth.SyncSubscriptionAsync(ipc, ct);

    /// <summary>
    /// 立即同步订阅（登录后台自动调用 / 代理页"更新订阅"按钮）。
    /// 管理 IsSyncing/LastSync/SyncError 状态并通知 UI；并发去重。
    /// </summary>
    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        if (!IsAuthenticated || Ipc is not { } ipc) return;
        if (!await _syncGate.WaitAsync(0, ct)) return; // 已有同步在跑
        IsSyncing = true;
        SyncError = null;
        SyncStateChanged?.Invoke();
        try
        {
            LastSync = await _auth.SyncSubscriptionAsync(ipc, ct);
        }
        catch (PanelException ex) { SyncError = ex.Error.Message; }
        catch (IpcException ex) { SyncError = $"内核注入失败: {ex.Message}"; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            SyncError = "网络连接失败，请检查网络后重试";
        }
        finally
        {
            IsSyncing = false;
            _syncGate.Release();
            SyncStateChanged?.Invoke();
        }
    }

    /// <summary>商店：在售套餐。</summary>
    public Task<IReadOnlyList<PlanView>> FetchPlansAsync(CancellationToken ct = default)
        => _auth.FetchPlansAsync(ct);

    /// <summary>商店：支付方式。</summary>
    public Task<IReadOnlyList<PaymentMethodView>> FetchPaymentMethodsAsync(CancellationToken ct = default)
        => _auth.FetchPaymentMethodsAsync(ct);

    /// <summary>商店：校验优惠券。</summary>
    public Task<bool> CheckCouponAsync(string code, int planId, CancellationToken ct = default)
        => _auth.CheckCouponAsync(code, planId, ct);

    /// <summary>商店：下单。</summary>
    public Task<string> CreateOrderAsync(int planId, string period, string? couponCode, CancellationToken ct = default)
        => _auth.CreateOrderAsync(planId, period, couponCode, ct);

    /// <summary>商店：订单详情（轮询用）。</summary>
    public Task<OrderView> FetchOrderAsync(string tradeNo, CancellationToken ct = default)
        => _auth.FetchOrderAsync(tradeNo, ct);

    /// <summary>商店：收银台。</summary>
    public Task<CheckoutResult> CheckoutAsync(string tradeNo, int? method, CancellationToken ct = default)
        => _auth.CheckoutAsync(tradeNo, method, ct);

    /// <summary>商店：取消订单。</summary>
    public Task CancelOrderAsync(string tradeNo, CancellationToken ct = default)
        => _auth.CancelOrderAsync(tradeNo, ct);

    /// <summary>商店：订单列表。</summary>
    public Task<IReadOnlyList<OrderView>> FetchOrdersAsync(CancellationToken ct = default)
        => _auth.FetchOrdersAsync(ct);

    private void HandleAuthError(PanelError error)
    {
        _lastError = error.Message;
        switch (error.Category)
        {
            case PanelErrorCategory.Locked:
                State = SessionState.Locked;
                break;
            case PanelErrorCategory.Banned:
                _auth.Logout();
                _cachedAccount = null;
                State = SessionState.Banned;
                break;
            case PanelErrorCategory.InvalidCredentials:
                State = SessionState.LoggedOut;
                break;
            default:
                State = SessionState.LoggedOut;
                break;
        }
    }

    public void Dispose()
    {
        _auth.Dispose();
        _singleInstanceMutex?.Dispose();
    }
}