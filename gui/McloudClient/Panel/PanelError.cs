namespace McloudClient.Panel;

/// <summary>
/// 面板错误分类（v4 §3.5 决策树）。UI 显示 Category + 原始 Message。
/// </summary>
public enum PanelErrorCategory
{
    /// <summary>密码错误（500+关键词）。不重试；静默场景清已存密码。</summary>
    InvalidCredentials,
    /// <summary>密码错误超限锁定（login 429 一律）。不重试；保留凭据；显示剩余分钟。</summary>
    Locked,
    /// <summary>其他接口限流（429）。GET 退避重试。</summary>
    RateLimited,
    /// <summary>JWT 失效/过期（401/403 未登录）。静默重登一次。</summary>
    Expired,
    /// <summary>账号封禁（403+封禁）。不重登。</summary>
    Banned,
    /// <summary>密钥不匹配/响应解密失败。不重登；提示配置错误。</summary>
    DecryptError,
    /// <summary>表单验证失败（422，框架行为未实测）。不重试。</summary>
    InvalidInput,
    /// <summary>网络异常/超时。缓存 DTO；手动重试。</summary>
    Network,
    /// <summary>服务端/路由/方法错误（404/405/500其他/502/504/非JSON）。GET 退避；login 不重试。</summary>
    Server,
}

/// <summary>面板错误：分类 + 原始消息 + HTTP 状态码。</summary>
public sealed class PanelError(PanelErrorCategory category, string message, int statusCode = 0)
{
    public PanelErrorCategory Category { get; } = category;
    public string Message { get; } = message;
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// 错误分类决策树（v4 §3.5）。状态码优先 + 双语关键词 + 原文兜底。
/// 消息语言不可控（content-language 经中间件不生效，实测证伪）。
/// </summary>
public static class PanelErrorClassifier
{
    /// <summary>从 HTTP 状态码 + 响应 body 分类。isLogin 区分 login 429 一律 Locked。</summary>
    public static PanelError Classify(int statusCode, string body, bool isLogin)
    {
        // 非 JSON / HTML → Server
        var trimmed = body.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '{')
            return new PanelError(PanelErrorCategory.Server, $"服务异常（HTTP {statusCode}）", statusCode);

        var message = ExtractMessage(body);

        switch (statusCode)
        {
            case 401:
                return new PanelError(PanelErrorCategory.Expired, message, statusCode);
            case 403:
                if (Contains(message, "封禁", "banned"))
                    return new PanelError(PanelErrorCategory.Banned, message, statusCode);
                if (Contains(message, "解密失败"))
                    return new PanelError(PanelErrorCategory.DecryptError, message, statusCode);
                return new PanelError(PanelErrorCategory.Expired, message, statusCode);
            case 404:
                return new PanelError(PanelErrorCategory.Server, "接口不可用（404）", statusCode);
            case 405:
                return new PanelError(PanelErrorCategory.Server, "请求方法错误（405）", statusCode);
            case 422:
                return new PanelError(PanelErrorCategory.InvalidInput, message, statusCode);
            case 429:
                return isLogin
                    ? new PanelError(PanelErrorCategory.Locked, message, statusCode)
                    : new PanelError(PanelErrorCategory.RateLimited, message, statusCode);
            case 500:
                if (Contains(message, "邮箱或密码错误", "Incorrect email or password"))
                    return new PanelError(PanelErrorCategory.InvalidCredentials, message, statusCode);
                return new PanelError(PanelErrorCategory.Server, message, statusCode);
            case 502:
            case 504:
                return new PanelError(PanelErrorCategory.Server, message, statusCode);
            default:
                return new PanelError(PanelErrorCategory.Server,
                    message.Length > 0 ? message : $"HTTP {statusCode}", statusCode);
        }
    }

    /// <summary>响应解密失败（AES 异常）→ DecryptError。</summary>
    public static PanelError DecryptFailure(Exception ex)
        => new(PanelErrorCategory.DecryptError, "响应解密失败（密钥不匹配或数据损坏）");

    /// <summary>网络异常/超时 → Network。</summary>
    public static PanelError NetworkFailure(Exception ex)
        => new(PanelErrorCategory.Network, "网络连接失败，请检查网络后重试");

    private static bool Contains(string message, params string[] keywords)
        => keywords.Any(k => message.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static string ExtractMessage(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String)
                return m.GetString() ?? "";
        }
        catch { /* 非 JSON 兜底 */ }
        return "";
    }
}