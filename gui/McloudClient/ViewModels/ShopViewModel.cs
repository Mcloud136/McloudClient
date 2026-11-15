using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McloudClient.Core;
using McloudClient.Panel;

namespace McloudClient.ViewModels;

/// <summary>
/// 商店 ViewModel（G2c）。套餐→周期→优惠券→下单→收银台→轮询。
/// 二维码内容/支付 URL 短时内存（付款用），禁日志。
/// </summary>
public partial class ShopViewModel : ObservableObject
{
    private readonly SessionCoordinator _session;
    private CancellationTokenSource? _pollCts;

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private PlanView? _selectedPlan;
    [ObservableProperty] private PlanPeriod? _selectedPeriod;
    [ObservableProperty] private string _couponCode = "";
    [ObservableProperty] private string _couponStatus = "";
    [ObservableProperty] private PaymentMethodView? _selectedPayment;

    // 收银台状态
    [ObservableProperty] private bool _isCheckoutVisible;
    [ObservableProperty] private string _checkoutTradeNo = "";
    [ObservableProperty] private string _checkoutAmount = "";
    [ObservableProperty] private string _checkoutStatus = "";
    [ObservableProperty] private byte[]? _qrCodePng;
    [ObservableProperty] private string _payUrl = "";
    [ObservableProperty] private bool _hasQrCode;
    [ObservableProperty] private bool _hasPayUrl;
    [ObservableProperty] private bool _isPaid;

    public ObservableCollection<PlanView> Plans { get; } = [];
    public ObservableCollection<PaymentMethodView> PaymentMethods { get; } = [];
    public ObservableCollection<OrderView> Orders { get; } = [];

    public ShopViewModel(SessionCoordinator session)
    {
        _session = session;
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = "";
        try
        {
            var plans = await _session.FetchPlansAsync();
            Plans.Clear();
            foreach (var p in plans) Plans.Add(p);

            var methods = await _session.FetchPaymentMethodsAsync();
            PaymentMethods.Clear();
            foreach (var m in methods) PaymentMethods.Add(m);
            SelectedPayment = PaymentMethods.FirstOrDefault();

            await LoadOrdersAsync();
            StatusText = $"在售套餐 {Plans.Count} 个";
        }
        catch (PanelException ex) { ErrorText = ex.Error.Message; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        { ErrorText = "网络连接失败，请检查网络后重试"; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task LoadOrdersAsync()
    {
        try
        {
            var orders = await _session.FetchOrdersAsync();
            Orders.Clear();
            foreach (var o in orders.Take(20)) Orders.Add(o);
        }
        catch (PanelException ex) { ErrorText = ex.Error.Message; }
    }

    [RelayCommand]
    private async Task CheckCouponAsync()
    {
        if (SelectedPlan == null || string.IsNullOrWhiteSpace(CouponCode))
        {
            CouponStatus = "请先选择套餐并输入优惠券码";
            return;
        }
        CouponStatus = "校验中...";
        var ok = await _session.CheckCouponAsync(CouponCode.Trim(), SelectedPlan.Id);
        CouponStatus = ok ? "优惠券可用" : "优惠券不可用";
    }

    [RelayCommand]
    private async Task BuyAsync()
    {
        if (SelectedPlan == null || SelectedPeriod == null)
        {
            ErrorText = "请选择套餐和周期";
            return;
        }
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = "";
        StatusText = "下单中...";
        try
        {
            var coupon = string.IsNullOrWhiteSpace(CouponCode) ? null : CouponCode.Trim();
            var tradeNo = await _session.CreateOrderAsync(SelectedPlan.Id, SelectedPeriod.Key, coupon);
            var order = await _session.FetchOrderAsync(tradeNo);

            CheckoutTradeNo = tradeNo;
            CheckoutAmount = $"应付 {order.TotalAmount:F2} 元";
            IsCheckoutVisible = true;
            IsPaid = false;
            HasQrCode = false;
            HasPayUrl = false;
            QrCodePng = null;
            PayUrl = "";

            if (order.TotalAmount <= 0)
            {
                // 余额全额支付：checkout 不带 method，type=-1 直接完成
                var result = await _session.CheckoutAsync(tradeNo, null);
                if (result.Type == -1)
                {
                    MarkPaid();
                    return;
                }
            }
            CheckoutStatus = "请选择支付方式后点击「支付」";
            StatusText = "订单已创建";
        }
        catch (PanelException ex)
        {
            StatusText = "下单失败";
            ErrorText = ex.Error.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StatusText = "下单失败";
            ErrorText = "网络连接失败，请检查网络后重试";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task PayAsync()
    {
        if (SelectedPayment == null || CheckoutTradeNo.Length == 0) return;
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = "";
        CheckoutStatus = "正在发起支付...";
        try
        {
            var result = await _session.CheckoutAsync(CheckoutTradeNo, SelectedPayment.Id);
            switch (result.Type)
            {
                case -1:
                    MarkPaid();
                    break;
                case 0:
                    // 二维码内容 → QRCoder PngByteQRCode（纯内存，无 System.Drawing）
                    using (var generator = new QRCoder.QRCodeGenerator())
                    using (var data = generator.CreateQrCode(result.Data ?? "", QRCoder.QRCodeGenerator.ECCLevel.M))
                    {
                        var png = new QRCoder.PngByteQRCode(data);
                        QrCodePng = png.GetGraphic(8);
                    }
                    HasQrCode = true;
                    HasPayUrl = false;
                    CheckoutStatus = "请用支付宝扫描二维码";
                    StartPolling();
                    break;
                case 1:
                    PayUrl = result.Data ?? "";
                    HasPayUrl = true;
                    HasQrCode = false;
                    CheckoutStatus = "请在浏览器中完成支付";
                    StartPolling();
                    break;
                default:
                    CheckoutStatus = $"未知支付类型 {result.Type}";
                    break;
            }
        }
        catch (PanelException ex)
        {
            CheckoutStatus = "支付发起失败";
            ErrorText = ex.Error.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            CheckoutStatus = "支付发起失败";
            ErrorText = "网络连接失败，请检查网络后重试";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task CancelOrderAsync()
    {
        if (CheckoutTradeNo.Length == 0) return;
        StopPolling();
        try
        {
            await _session.CancelOrderAsync(CheckoutTradeNo);
            CheckoutStatus = "订单已取消";
            IsCheckoutVisible = false;
            await LoadOrdersAsync();
        }
        catch (PanelException ex) { ErrorText = ex.Error.Message; }
    }

    [RelayCommand]
    private void CloseCheckout()
    {
        StopPolling();
        IsCheckoutVisible = false;
        QrCodePng = null;
        PayUrl = "";
    }

    /// <summary>订单轮询：order/detail 每 3s，直到已支付/完成/取消或超时 5 分钟。
    /// 运行在 UI 线程（await 默认回捕获上下文），属性变更无需额外调度。</summary>
    private void StartPolling()
    {
        StopPolling();
        _pollCts = new CancellationTokenSource();
        var ct = _pollCts.Token;
        var tradeNo = CheckoutTradeNo;
        _ = PollAsync(tradeNo, ct);
    }

    private async Task PollAsync(string tradeNo, CancellationToken ct)
    {
        var deadline = DateTimeOffset.Now.AddMinutes(5);
        while (!ct.IsCancellationRequested && DateTimeOffset.Now < deadline)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                var order = await _session.FetchOrderAsync(tradeNo, ct);
                if (order.Status is OrderStatus.Paid or OrderStatus.Completed)
                {
                    MarkPaid();
                    return;
                }
                if (order.Status == OrderStatus.Cancelled)
                {
                    CheckoutStatus = "订单已取消";
                    return;
                }
            }
            catch (OperationCanceledException) { return; }
            catch (PanelException) { /* 轮询失败继续 */ }
        }
        if (!ct.IsCancellationRequested)
            CheckoutStatus = "支付超时，请确认是否已完成支付";
    }

    private void MarkPaid()
    {
        StopPolling();
        IsPaid = true;
        HasQrCode = false;
        HasPayUrl = false;
        QrCodePng = null;
        CheckoutStatus = "支付成功，订阅已生效";
        StatusText = "支付成功";
        _ = LoadOrdersAsync();
    }

    private void StopPolling()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
    }
}