using McloudClient.Panel;

namespace McloudClient.Core;

/// <summary>
/// 会话状态机（纯逻辑，无 HTTP/Win32 依赖，可 fixture 单测）。
/// v4 §3.2 迁移表 + 并发控制（单飞+配额）。
/// AuthService/SessionCoordinator 的 HTTP/存储操作通过回调注入。
/// </summary>
public sealed class SessionStateMachine
{
    private SessionState _state = SessionState.LoggedOut;
    private int _silentReloginUsed;
    private readonly SemaphoreSlim _reloginLock = new(1, 1);

    public SessionState State => _state;
    public event Action<SessionState>? StateChanged;

    /// <summary>登录操作回调（注入 AuthService.LoginAsync）。</summary>
    public Func<string, string, bool, CancellationToken, Task<bool>>? LoginOperation { get; set; }

    /// <summary>静默重登密码来源（注入 session/凭据库）。</summary>
    public Func<(string email, string password)?>? CredentialSource { get; set; }

    /// <summary>密码失效时清除回调。</summary>
    public Action? ClearCredentials { get; set; }

    private void Transition(SessionState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(next);
    }

    /// <summary>启动：有凭据→Authenticating→login；无→LoggedOut。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var cred = CredentialSource?.Invoke();
        if (cred == null)
        {
            Transition(SessionState.LoggedOut);
            return;
        }
        Transition(SessionState.Authenticating);
        var ok = await (LoginOperation?.Invoke(cred.Value.email, cred.Value.password, false, ct) ?? Task.FromResult(false));
        Transition(ok ? SessionState.Authenticated : SessionState.LoggedOut);
    }

    /// <summary>用户手动登录。</summary>
    public async Task LoginAsync(string email, string password, bool rememberMe, CancellationToken ct = default)
    {
        Transition(SessionState.Authenticating);
        var ok = await (LoginOperation?.Invoke(email, password, rememberMe, ct) ?? Task.FromResult(false));
        Transition(ok ? SessionState.Authenticated : SessionState.LoggedOut);
    }

    /// <summary>
    /// 处理认证错误（迁移表核心）。返回是否触发了静默重登。
    /// </summary>
    public async Task<bool> HandleAuthErrorAsync(PanelErrorCategory category, CancellationToken ct = default)
    {
        switch (category)
        {
            case PanelErrorCategory.Expired:
                return await TrySilentReloginAsync(ct);
            case PanelErrorCategory.Locked:
                Transition(SessionState.Locked);
                return false;
            case PanelErrorCategory.Banned:
                ClearCredentials?.Invoke();
                Transition(SessionState.Banned);
                return false;
            case PanelErrorCategory.InvalidCredentials:
                ClearCredentials?.Invoke();
                Transition(SessionState.LoggedOut);
                return false;
            case PanelErrorCategory.Network:
            case PanelErrorCategory.Server:
                if (_state == SessionState.Authenticated)
                    Transition(SessionState.Degraded);
                return false;
            default:
                Transition(SessionState.LoggedOut);
                return false;
        }
    }

    /// <summary>静默重登：单飞 + 会话配额 1 次。</summary>
    public async Task<bool> TrySilentReloginAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _silentReloginUsed, 1, 0) != 0)
        {
            Transition(SessionState.LoggedOut);
            return false;
        }
        await _reloginLock.WaitAsync(ct);
        try
        {
            var cred = CredentialSource?.Invoke();
            if (cred == null)
            {
                Transition(SessionState.LoggedOut);
                return false;
            }
            var ok = await (LoginOperation?.Invoke(cred.Value.email, cred.Value.password, false, ct) ?? Task.FromResult(false));
            Transition(ok ? SessionState.Authenticated : SessionState.LoggedOut);
            return ok;
        }
        finally { _reloginLock.Release(); }
    }

    /// <summary>登出。</summary>
    public void Logout()
    {
        ClearCredentials?.Invoke();
        Transition(SessionState.LoggedOut);
    }

    /// <summary>数据刷新成功。</summary>
    public void RefreshSuccess() => Transition(SessionState.Authenticated);

    /// <summary>重置配额（仅测试用）。</summary>
    internal void ResetQuota() => Interlocked.Exchange(ref _silentReloginUsed, 0);
}