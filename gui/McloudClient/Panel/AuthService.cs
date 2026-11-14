using System.Text.Json;

namespace McloudClient.Panel;

/// <summary>
/// 面板认证服务（v4 §1/§3.2）。
/// login/verify(=GET /user/info)/logout；静默重登单飞+会话配额 1 次。
/// AuthSession 仅 Panel/ 内部；对外只暴露 AccountView。
/// </summary>
public sealed class AuthService : IDisposable
{
    private readonly PanelClient _client = new();
    private AuthSession? _session;
    private readonly SemaphoreSlim _reloginLock = new(1, 1);
    private int _silentReloginUsed; // 会话级配额：进程生命周期内最多 1 次

    /// <summary>当前是否已认证。</summary>
    public bool IsAuthenticated => _session != null;

    /// <summary>登录。成功返回 AccountView；失败抛 PanelException。</summary>
    public async Task<AccountView> LoginAsync(string email, string password, bool rememberMe, CancellationToken ct = default)
    {
        var json = await _client.RequestAsync("POST", "/api/v1/passport/auth/login",
            new { email, password }, auth: null, ct);
        var data = JsonDocument.Parse(json).RootElement.GetProperty("data");
        _session = new AuthSession
        {
            AuthData = data.GetProperty("auth_data").GetString()!,
            Token = data.GetProperty("token").GetString()!,
            IsAdmin = data.GetProperty("is_admin").GetInt32() == 1,
            Email = email,
            Password = password, // 进程内保留（静默重登用）
        };
        if (rememberMe)
            SecretStore.Save(email, password);
        return await FetchAccountAsync(ct);
    }

    /// <summary>
    /// 静默重登（403 Expired 时调用）。单飞 + 会话配额 1 次。
    /// 返回 true=重登成功；false=配额耗尽/无密码/失败（调用方应回登录页）。
    /// </summary>
    public async Task<bool> TrySilentReloginAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _silentReloginUsed, 1, 0) != 0)
            return false; // 配额已用

        await _reloginLock.WaitAsync(ct);
        try
        {
            var password = _session?.Password;
            var email = _session?.Email;
            if (password == null || email == null)
            {
                // 尝试从凭据库读（RememberMe=开但进程重启后 session 丢失的场景）
                var saved = SecretStore.Load();
                if (saved == null) return false;
                email = saved.Value.email;
                password = saved.Value.password;
            }
            try
            {
                await LoginAsync(email, password, rememberMe: false, ct);
                return true;
            }
            catch (PanelException ex)
            {
                if (ex.Error.Category == PanelErrorCategory.InvalidCredentials)
                {
                    // 密码已失效：清已存密码 + session
                    SecretStore.Delete();
                    _session = null;
                }
                return false;
            }
        }
        finally { _reloginLock.Release(); }
    }

    /// <summary>验证登录态（GET /user/info）。403 时触发静默重登一次。</summary>
    public async Task<AccountView> VerifyAsync(CancellationToken ct = default)
    {
        if (_session == null) throw new PanelException(new PanelError(PanelErrorCategory.Expired, "未登录"));
        try
        {
            return await FetchAccountAsync(ct);
        }
        catch (PanelException ex) when (ex.Error.Category == PanelErrorCategory.Expired)
        {
            if (await TrySilentReloginAsync(ct))
                return await FetchAccountAsync(ct);
            throw;
        }
    }

    /// <summary>登出（POST /user/logout，全设备吊销）。清 session+凭据库+内存密码。</summary>
    public async Task LogoutAsync(CancellationToken ct = default)
    {
        if (_session != null)
        {
            try
            {
                await _client.RequestAsync("POST", "/api/v1/user/logout", new { }, _session.AuthData, ct);
            }
            catch (PanelException) { /* 网络失败也清本地 */ }
        }
        _session = null;
        SecretStore.Delete();
    }

    /// <summary>清除本地凭据（不调服务端 logout）。</summary>
    public void ClearLocal()
    {
        _session = null;
        SecretStore.Delete();
    }

    /// <summary>启动时尝试从凭据库静默登录。成功返回 AccountView；失败返回 null。</summary>
    public async Task<AccountView?> TryStartupLoginAsync(CancellationToken ct = default)
    {
        var saved = SecretStore.Load();
        if (saved == null) return null;
        try
        {
            return await LoginAsync(saved.Value.email, saved.Value.password, rememberMe: false, ct);
        }
        catch (PanelException ex)
        {
            if (ex.Error.Category == PanelErrorCategory.InvalidCredentials)
                SecretStore.Delete();
            return null;
        }
    }

    /// <summary>拉取账户信息（info + getSubscribe 并发）→ AccountView。</summary>
    private async Task<AccountView> FetchAccountAsync(CancellationToken ct)
    {
        var auth = _session!.AuthData;
        var infoTask = _client.RequestAsync("GET", "/api/v1/user/info", null, auth, ct);
        var subTask = _client.RequestAsync("GET", "/api/v1/user/getSubscribe", null, auth, ct);
        await Task.WhenAll(infoTask, subTask);

        using var info = JsonDocument.Parse(infoTask.Result);
        using var sub = JsonDocument.Parse(subTask.Result);
        var i = info.RootElement.GetProperty("data");
        var s = sub.RootElement.GetProperty("data");

        return new AccountView
        {
            EmailMasked = AccountView.MaskEmail(i.GetProperty("email").GetString() ?? ""),
            Balance = i.GetProperty("balance").GetDecimal() / 100m, // 分→元
            ExpiredAt = i.GetProperty("expired_at").ValueKind == JsonValueKind.Null ? null : i.GetProperty("expired_at").GetInt64(),
            Upload = i.GetProperty("u").GetInt64(),
            Download = i.GetProperty("d").GetInt64(),
            TransferEnable = i.GetProperty("transfer_enable").GetInt64(),
            PlanName = s.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object
                ? plan.GetProperty("name").GetString() : null,
            ResetDay = s.TryGetProperty("reset_day", out var rd) && rd.ValueKind == JsonValueKind.Number ? rd.GetInt32() : null,
            AliveIp = s.TryGetProperty("alive_ip", out var ai) && ai.ValueKind == JsonValueKind.Number ? ai.GetInt32() : 0,
        };
    }

    public void Dispose()
    {
        _client.Dispose();
        _reloginLock.Dispose();
    }
}