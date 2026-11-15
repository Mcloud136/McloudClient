using System.Text.Json;

namespace McloudClient.Panel;

/// <summary>
/// 商店服务（G2c）：套餐/优惠券/下单/收银台/订单轮询。
/// 全部经中间件加密接口；order/check 不在白名单，轮询用 order/detail。
/// 金额：面板单位分，DTO 单位元。trade_no 非凭据（订单号），可出 Panel/。
/// </summary>
public sealed class ShopService
{
    private readonly PanelClient _client;

    public ShopService(PanelClient client) => _client = client;

    /// <summary>在售套餐列表（show=1，服务端已过滤）。</summary>
    public async Task<IReadOnlyList<PlanView>> FetchPlansAsync(string auth, CancellationToken ct = default)
    {
        var json = await _client.RequestAsync("GET", "/api/v1/user/plan/fetch", null, auth, ct);
        using var doc = JsonDocument.Parse(json);
        var plans = new List<PlanView>();
        foreach (var p in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var periods = new List<PlanPeriod>();
            foreach (var (key, label) in PeriodLabels.Map)
            {
                if (p.TryGetProperty(key, out var price) && price.ValueKind == JsonValueKind.Number)
                    periods.Add(new PlanPeriod(key, label, price.GetDecimal() / 100m));
            }
            if (periods.Count == 0) continue;
            plans.Add(new PlanView
            {
                Id = p.GetProperty("id").GetInt32(),
                Name = p.GetProperty("name").GetString() ?? "",
                TransferEnableGb = p.TryGetProperty("transfer_enable", out var te) ? te.GetInt32() : 0,
                Periods = periods,
                CanRenew = p.TryGetProperty("renew", out var renew) && renew.GetInt32() == 1,
                CapacityRemaining = p.TryGetProperty("capacity_limit", out var cap) && cap.ValueKind == JsonValueKind.Number
                    ? cap.GetInt32() : null,
            });
        }
        return plans;
    }

    /// <summary>支付方式（仅 enable=1，服务端已过滤）。</summary>
    public async Task<IReadOnlyList<PaymentMethodView>> FetchPaymentMethodsAsync(string auth, CancellationToken ct = default)
    {
        var json = await _client.RequestAsync("GET", "/api/v1/user/order/getPaymentMethod", null, auth, ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").EnumerateArray()
            .Select(m => new PaymentMethodView(m.GetProperty("id").GetInt32(), m.GetProperty("name").GetString() ?? ""))
            .ToList();
    }

    /// <summary>校验优惠券（type/amount 由服务端裁决，此处仅验证可用性）。</summary>
    public async Task<bool> CheckCouponAsync(string auth, string code, int planId, CancellationToken ct = default)
    {
        try
        {
            await _client.RequestAsync("POST", "/api/v1/user/coupon/check", new { code, plan_id = planId }, auth, ct);
            return true;
        }
        catch (PanelException) { return false; }
    }

    /// <summary>下单（plan_id + period + 可选 coupon_code）。返回 trade_no。</summary>
    public async Task<string> CreateOrderAsync(string auth, int planId, string period, string? couponCode, CancellationToken ct = default)
    {
        object body = string.IsNullOrEmpty(couponCode)
            ? new { plan_id = planId, period }
            : new { plan_id = planId, period, coupon_code = couponCode };
        var json = await _client.RequestAsync("POST", "/api/v1/user/order/save", body, auth, ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").GetString()
            ?? throw new PanelException(new PanelError(PanelErrorCategory.Server, "下单失败"));
    }

    /// <summary>订单详情（含金额/状态；轮询也用它，order/check 不在白名单）。</summary>
    public async Task<OrderView> FetchOrderAsync(string auth, string tradeNo, CancellationToken ct = default)
    {
        var json = await _client.RequestAsync("GET", "/api/v1/user/order/detail", new { trade_no = tradeNo }, auth, ct);
        using var doc = JsonDocument.Parse(json);
        return ParseOrder(doc.RootElement.GetProperty("data"));
    }

    /// <summary>收银台。type=-1 余额全额支付（无需选支付方式）；0 二维码；1 跳转。</summary>
    public async Task<CheckoutResult> CheckoutAsync(string auth, string tradeNo, int? method, CancellationToken ct = default)
    {
        object body = method.HasValue ? new { trade_no = tradeNo, method = method.Value } : new { trade_no = tradeNo };
        var json = await _client.RequestAsync("POST", "/api/v1/user/order/checkout", body, auth, ct);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement;
        var type = data.GetProperty("type").GetInt32();
        string? payload = type switch
        {
            0 or 1 => data.GetProperty("data").GetString(),
            _ => null,
        };
        return new CheckoutResult { Type = type, Data = payload };
    }

    /// <summary>取消订单。</summary>
    public async Task CancelOrderAsync(string auth, string tradeNo, CancellationToken ct = default)
    {
        await _client.RequestAsync("POST", "/api/v1/user/order/cancel", new { trade_no = tradeNo }, auth, ct);
    }

    /// <summary>订单列表（最近在前）。</summary>
    public async Task<IReadOnlyList<OrderView>> FetchOrdersAsync(string auth, CancellationToken ct = default)
    {
        var json = await _client.RequestAsync("GET", "/api/v1/user/order/fetch", null, auth, ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(ParseOrder).ToList();
    }

    private static OrderView ParseOrder(JsonElement o) => new()
    {
        TradeNo = o.GetProperty("trade_no").GetString() ?? "",
        Status = (OrderStatus)o.GetProperty("status").GetInt32(),
        TotalAmount = o.GetProperty("total_amount").GetDecimal() / 100m,
        PlanName = o.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object
            && plan.TryGetProperty("name", out var name) ? name.GetString() : null,
        PeriodLabel = o.TryGetProperty("period", out var period) ? PeriodLabels.Label(period.GetString() ?? "") : null,
        CreatedAt = DateTimeOffset.FromUnixTimeSeconds(o.GetProperty("created_at").GetInt64()),
    };
}