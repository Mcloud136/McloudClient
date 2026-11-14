namespace McloudClient.Panel;

/// <summary>
/// 脱敏账户视图（v4 §0.3 白名单）。仅以下字段可出 Panel/。
/// 禁止：uuid/token/subscribe_url/auth_data/password/commission_balance 等。
/// </summary>
public sealed record AccountView
{
    public required string EmailMasked { get; init; }
    public required decimal Balance { get; init; }
    public long? ExpiredAt { get; init; }
    public required long Upload { get; init; }
    public required long Download { get; init; }
    public required long TransferEnable { get; init; }
    public string? PlanName { get; init; }
    public int? ResetDay { get; init; }
    public int AliveIp { get; init; }
    public DateTimeOffset LastUpdated { get; init; } = DateTimeOffset.Now;

    /// <summary>邮箱掩码：a***@x.com。</summary>
    public static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0) return "***";
        return email[0] + "***" + email[at..];
    }
}

/// <summary>
/// 认证会话（Panel/ 内部，不暴露给 ViewModel）。
/// JWT/token 仅在此流转；密码供静默重登（RememberMe=关时仅内存驻留）。
/// </summary>
internal sealed class AuthSession
{
    public required string AuthData { get; init; }
    public required string Token { get; init; }
    public required bool IsAdmin { get; init; }
    /// <summary>进程内密码（静默重登用）。登出/清除时置 null。</summary>
    public string? Password { get; set; }
    public required string Email { get; init; }
}