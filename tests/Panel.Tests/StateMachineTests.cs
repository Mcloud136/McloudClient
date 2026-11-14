using McloudClient.Core;
using McloudClient.Panel;
using Xunit;

namespace Panel.Tests;

/// <summary>
/// 状态机全迁移表单测（v4 §3.2 / 门禁 4A-3 / 验收 V4/V5）。
/// fixture 驱动：LoginOperation 回调模拟成功/失败，无真实 HTTP。
/// </summary>
public class StateMachineTests
{
    private static SessionStateMachine CreateMachine(Func<string, string, bool, CancellationToken, Task<bool>>? login = null)
    {
        var sm = new SessionStateMachine
        {
            LoginOperation = login ?? ((e, p, r, ct) => Task.FromResult(true)),
            CredentialSource = () => ("test@example.com", "pass"),
            ClearCredentials = () => { },
        };
        return sm;
    }

    [Fact]
    public async Task Initialize_NoCredentials_LoggedOut()
    {
        var sm = CreateMachine();
        sm.CredentialSource = () => null;
        await sm.InitializeAsync();
        Assert.Equal(SessionState.LoggedOut, sm.State);
    }

    [Fact]
    public async Task Initialize_WithCredentials_Success_Authenticated()
    {
        var sm = CreateMachine();
        await sm.InitializeAsync();
        Assert.Equal(SessionState.Authenticated, sm.State);
    }

    [Fact]
    public async Task Initialize_LoginFails_LoggedOut()
    {
        var sm = CreateMachine((e, p, r, ct) => Task.FromResult(false));
        await sm.InitializeAsync();
        Assert.Equal(SessionState.LoggedOut, sm.State);
    }

    [Fact]
    public async Task ManualLogin_Success_Authenticated()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", true);
        Assert.Equal(SessionState.Authenticated, sm.State);
    }

    [Fact]
    public async Task ManualLogin_Fail_LoggedOut()
    {
        var sm = CreateMachine((e, p, r, ct) => Task.FromResult(false));
        await sm.LoginAsync("a@b.com", "p", false);
        Assert.Equal(SessionState.LoggedOut, sm.State);
    }

    [Fact]
    public async Task Expired_TriggersSilentRelogin_Success()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        var relogged = await sm.HandleAuthErrorAsync(PanelErrorCategory.Expired);
        Assert.True(relogged);
        Assert.Equal(SessionState.Authenticated, sm.State);
    }

    [Fact]
    public async Task Expired_SilentReloginFails_LoggedOut()
    {
        var callCount = 0;
        var sm = CreateMachine((e, p, r, ct) =>
        {
            callCount++;
            return Task.FromResult(callCount == 1); // 首次成功，重登失败
        });
        await sm.LoginAsync("a@b.com", "p", false);
        var relogged = await sm.HandleAuthErrorAsync(PanelErrorCategory.Expired);
        Assert.False(relogged);
        Assert.Equal(SessionState.LoggedOut, sm.State);
    }

    [Fact]
    public async Task SilentRelogin_QuotaExhausted_SecondExpired_LoggedOut()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        // 第一次 Expired → 重登成功
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Expired);
        Assert.Equal(SessionState.Authenticated, sm.State);
        // 第二次 Expired → 配额耗尽 → LoggedOut
        var relogged = await sm.HandleAuthErrorAsync(PanelErrorCategory.Expired);
        Assert.False(relogged);
        Assert.Equal(SessionState.LoggedOut, sm.State);
    }

    [Fact]
    public async Task Concurrent403_OnlyOneLogin()
    {
        var loginCount = 0;
        var sm = CreateMachine(async (e, p, r, ct) =>
        {
            Interlocked.Increment(ref loginCount);
            await Task.Delay(50, ct); // 模拟网络延迟
            return true;
        });
        await sm.LoginAsync("a@b.com", "p", false);
        loginCount = 0; // 重置计数

        // 并发 5 个 Expired
        var tasks = Enumerable.Range(0, 5).Select(_ => sm.HandleAuthErrorAsync(PanelErrorCategory.Expired)).ToArray();
        await Task.WhenAll(tasks);

        // 单飞：只有 1 次 login（配额 1 次 + SemaphoreSlim）
        Assert.Equal(1, loginCount);
    }

    [Fact]
    public async Task Locked_StateLocked()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Locked);
        Assert.Equal(SessionState.Locked, sm.State);
    }

    [Fact]
    public async Task Banned_StateBanned_ClearsCredentials()
    {
        var cleared = false;
        var sm = CreateMachine();
        sm.ClearCredentials = () => cleared = true;
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Banned);
        Assert.Equal(SessionState.Banned, sm.State);
        Assert.True(cleared);
    }

    [Fact]
    public async Task InvalidCredentials_LoggedOut_ClearsCredentials()
    {
        var cleared = false;
        var sm = CreateMachine();
        sm.ClearCredentials = () => cleared = true;
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.InvalidCredentials);
        Assert.Equal(SessionState.LoggedOut, sm.State);
        Assert.True(cleared);
    }

    [Fact]
    public async Task NetworkError_Authenticated_Degraded()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Network);
        Assert.Equal(SessionState.Degraded, sm.State);
    }

    [Fact]
    public async Task ServerError_Authenticated_Degraded()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Server);
        Assert.Equal(SessionState.Degraded, sm.State);
    }

    [Fact]
    public async Task Degraded_RefreshSuccess_Authenticated()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Network);
        Assert.Equal(SessionState.Degraded, sm.State);
        sm.RefreshSuccess();
        Assert.Equal(SessionState.Authenticated, sm.State);
    }

    [Fact]
    public async Task Logout_LoggedOut_ClearsCredentials()
    {
        var cleared = false;
        var sm = CreateMachine();
        sm.ClearCredentials = () => cleared = true;
        await sm.LoginAsync("a@b.com", "p", false);
        sm.Logout();
        Assert.Equal(SessionState.LoggedOut, sm.State);
        Assert.True(cleared);
    }

    [Fact]
    public async Task SilentRelogin_NoCredentials_LoggedOut()
    {
        var sm = CreateMachine();
        sm.CredentialSource = () => null;
        await sm.LoginAsync("a@b.com", "p", false);
        sm.CredentialSource = () => null; // 重登时无密码
        var relogged = await sm.HandleAuthErrorAsync(PanelErrorCategory.Expired);
        Assert.False(relogged);
        Assert.Equal(SessionState.LoggedOut, sm.State);
    }

    [Fact]
    public async Task StateChanged_EventFired()
    {
        var sm = CreateMachine();
        var states = new List<SessionState>();
        sm.StateChanged += s => states.Add(s);
        await sm.LoginAsync("a@b.com", "p", false);
        Assert.Contains(SessionState.Authenticating, states);
        Assert.Contains(SessionState.Authenticated, states);
    }

    [Fact]
    public async Task Locked_ManualRetry_Authenticating()
    {
        var sm = CreateMachine();
        await sm.LoginAsync("a@b.com", "p", false);
        await sm.HandleAuthErrorAsync(PanelErrorCategory.Locked);
        Assert.Equal(SessionState.Locked, sm.State);
        // 手动重试不受配额限制
        await sm.LoginAsync("a@b.com", "p", false);
        Assert.Equal(SessionState.Authenticated, sm.State);
    }
}