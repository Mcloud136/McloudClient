using System.Text.Json;
using System.Text.Json.Serialization;

namespace McloudClient.Panel;

// G2b/G2c 脱敏 DTO。禁止出现 uuid/token/subscribe_url/auth_data/password。

/// <summary>订阅同步结果（仅计数与状态，不含节点地址/凭据）。</summary>
public sealed record SubscriptionSyncResult
{
    public required int ProxyCount { get; init; }
    public required int GroupCount { get; init; }
    public required int RuleCount { get; init; }
    public required int SkippedProxies { get; init; }
    public required int KernelVersion { get; init; }
    /// <summary>subscription-userinfo 头（可空）。</summary>
    public SubscriptionUserInfo? UserInfo { get; init; }
    public DateTimeOffset SyncedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>subscription-userinfo 头解析（upload/download/total/expire）。</summary>
public sealed record SubscriptionUserInfo(long Upload, long Download, long Total, long? Expire);

/// <summary>套餐周期选项（价格单位：元）。</summary>
public sealed record PlanPeriod(string Key, string Label, decimal Price);

/// <summary>在售套餐（白名单字段）。</summary>
public sealed record PlanView
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    /// <summary>流量 GB。</summary>
    public required int TransferEnableGb { get; init; }
    public required IReadOnlyList<PlanPeriod> Periods { get; init; }
    public bool CanRenew { get; init; }
    public int? CapacityRemaining { get; init; }
}

/// <summary>支付方式。</summary>
public sealed record PaymentMethodView(int Id, string Name);

/// <summary>下单结果。</summary>
public sealed record OrderCreated
{
    public required string TradeNo { get; init; }
    /// <summary>应付金额（元，已扣余额）。</summary>
    public required decimal TotalAmount { get; init; }
    public required decimal BalanceUsed { get; init; }
}

/// <summary>收银台结果。Type: -1=余额全额支付 0=二维码 1=跳转URL。</summary>
public sealed record CheckoutResult
{
    public required int Type { get; init; }
    /// <summary>type=0 时为二维码内容；type=1 时为支付 URL；type=-1 时为 null。</summary>
    public string? Data { get; init; }
}

/// <summary>订单状态（order/detail 轮询）。</summary>
public enum OrderStatus
{
    Pending = 0,
    Paid = 1,
    Cancelled = 2,
    Completed = 3,
    Processing = 4,
}

/// <summary>订单摘要（白名单字段，不含 commission/invite）。</summary>
public sealed record OrderView
{
    public required string TradeNo { get; init; }
    public required OrderStatus Status { get; init; }
    public required decimal TotalAmount { get; init; }
    public string? PlanName { get; init; }
    public string? PeriodLabel { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>周期键→中文标签。</summary>
public static class PeriodLabels
{
    public static readonly IReadOnlyDictionary<string, string> Map = new Dictionary<string, string>
    {
        ["month_price"] = "月付",
        ["quarter_price"] = "季付",
        ["half_year_price"] = "半年付",
        ["year_price"] = "年付",
        ["two_year_price"] = "两年付",
        ["three_year_price"] = "三年付",
        ["onetime_price"] = "一次性",
        ["reset_price"] = "流量重置包",
    };

    public static string Label(string key) => Map.TryGetValue(key, out var label) ? label : key;
}