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
/// 未登录态与数据面解耦（审查 E7）：代理页/托盘全可用，登录仅驱动账户页。
/// </summary>
public sealed class SessionCoordinator : IDisposable
{
    private readonly AuthService _auth = new();
    private SessionState _state = SessionState.LoggedOut;
    private AccountView? _cachedAccount;
    private string? _lastError;
    private static Mutex? _singleInstanceMutex;

    /// <summary>状态变更事件（UI 订阅）。</summary>
    public event Action<SessionState>? StateChanged;

    public SessionState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            StateChanged?.Invoke(value);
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

    /// <summary>登出（全设备吊销）。UI 应先确认。</summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        await _auth.LogoutAsync(ct);
        _cachedAccount = null;
        _lastError = null;
        State = SessionState.LoggedOut;
    }

    /// <summary>清除本地凭据（不调服务端）。</summary>
    public void ClearLocalCredentials()
    {
        _auth.ClearLocal();
        _cachedAccount = null;
        State = SessionState.LoggedOut;
    }

    private void HandleAuthError(PanelError error)
    {
        _lastError = error.Message;
        switch (error.Category)
        {
            case PanelErrorCategory.Locked:
                State = SessionState.Locked;
                break;
            case PanelErrorCategory.Banned:
                _auth.ClearLocal();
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