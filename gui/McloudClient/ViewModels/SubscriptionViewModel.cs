using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McloudClient.Core;
using McloudClient.Panel;

namespace McloudClient.ViewModels;

/// <summary>
/// 订阅 ViewModel（G2b）。同步按钮→SessionCoordinator→内核 apply_profile。
/// 仅接触脱敏计数（SubscriptionSyncResult），不接触订阅 URL/profile 凭据。
/// </summary>
public partial class SubscriptionViewModel : ObservableObject
{
    private readonly SessionCoordinator _session;
    private readonly IpcClient _ipc;

    [ObservableProperty] private string _statusText = "尚未同步";
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _proxyCount = "";
    [ObservableProperty] private string _groupCount = "";
    [ObservableProperty] private string _ruleCount = "";
    [ObservableProperty] private string _trafficText = "";
    [ObservableProperty] private string _lastSynced = "";

    public SubscriptionViewModel(SessionCoordinator session, IpcClient ipc)
    {
        _session = session;
        _ipc = ipc;
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = "";
        StatusText = "同步中...";
        try
        {
            var result = await _session.SyncSubscriptionAsync(_ipc);
            ProxyCount = $"{result.ProxyCount} 个节点" + (result.SkippedProxies > 0 ? $"（跳过 {result.SkippedProxies} 个不支持的节点）" : "");
            GroupCount = $"{result.GroupCount} 个策略组";
            RuleCount = $"{result.RuleCount} 条规则";
            if (result.UserInfo is { } u)
            {
                var used = u.Upload + u.Download;
                TrafficText = $"已用 {FmtBytes(used)} / 总共 {FmtBytes(u.Total)}"
                    + (u.Expire is > 0 ? $" | 到期 {DateTimeOffset.FromUnixTimeSeconds(u.Expire.Value).LocalDateTime:yyyy-MM-dd}" : "");
            }
            LastSynced = $"上次同步: {result.SyncedAt.LocalDateTime:HH:mm:ss}（内核版本 {result.KernelVersion}）";
            StatusText = "同步成功";
        }
        catch (PanelException ex)
        {
            StatusText = "同步失败";
            ErrorText = ex.Error.Message;
        }
        catch (IpcException ex)
        {
            StatusText = "同步失败";
            ErrorText = $"内核注入失败: {ex.Message}";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StatusText = "同步失败";
            ErrorText = "网络连接失败，请检查网络后重试";
        }
        finally { IsBusy = false; }
    }

    private static string FmtBytes(long b) => b switch
    {
        >= 1073741824 => $"{b / 1073741824.0:F2} GB",
        >= 1048576 => $"{b / 1048576.0:F2} MB",
        >= 1024 => $"{b / 1024.0:F2} KB",
        _ => $"{b} B",
    };
}