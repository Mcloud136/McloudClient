using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McloudClient.Core;
using McloudClient.Panel;

namespace McloudClient.ViewModels;

/// <summary>
/// 设置 ViewModel：测速地址编辑/保存/热下发。
/// 托管 profile（含节点凭据）仅在本类内流转用于改写注入，禁日志/UI 展示。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly IpcClient _ipc;
    private readonly SessionCoordinator _session;

    [ObservableProperty] public partial string ProbeUrl { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial string ErrorText { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    private static string ManagedProfilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "McloudClient", "logs", "managed-profile.json");

    public SettingsViewModel(IpcClient ipc, SessionCoordinator session)
    {
        _ipc = ipc;
        _session = session;
        ProbeUrl = UserSettings.Load().ProbeUrl;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        ErrorText = "";
        var url = ProbeUrl.Trim();
        if (!UserSettings.IsValidProbeUrl(url))
        {
            ErrorText = "地址格式无效：需 http:// 或 https:// 开头的完整 URL";
            return;
        }
        IsBusy = true;
        try
        {
            var settings = UserSettings.Load();
            settings.ProbeUrl = url;
            settings.Save();
            ProbeUrl = url;

            var applied = await ApplyToRunningKernelAsync(url);
            StatusText = applied
                ? "已保存并热生效（自动选路组立即使用新地址）"
                : "已保存；当前无运行配置，下次同步订阅后生效";
        }
        catch (IpcException ex)
        {
            ErrorText = $"已保存，但内核注入失败: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorText = $"设置写入失败: {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ResetDefault()
    {
        ProbeUrl = UserSettings.DefaultProbeUrl;
        StatusText = "已恢复默认值，点击保存生效";
    }

    [RelayCommand]
    private async Task ResyncAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorText = "";
        try
        {
            await _session.SyncSubscriptionAsync(_ipc);
            StatusText = "已重新同步订阅并应用测速地址";
        }
        catch (PanelException ex) { ErrorText = ex.Error.Message; }
        catch (IpcException ex) { ErrorText = $"内核注入失败: {ex.Message}"; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ErrorText = "网络连接失败，请检查网络后重试";
        }
        finally { IsBusy = false; }
    }

    /// <summary>读当前托管 profile，改写自动选路组 url 后重新注入；无托管文件返回 false。</summary>
    private async Task<bool> ApplyToRunningKernelAsync(string url)
    {
        if (!File.Exists(ManagedProfilePath)) return false;
        var node = JsonNode.Parse(await File.ReadAllTextAsync(ManagedProfilePath));
        if (node is not JsonObject profile) return false;
        if (!UserSettings.OverrideProbeUrl(profile, url)) return true;
        await _ipc.RequestRawAsync("apply_profile", "{\"profile\":" + profile.ToJsonString() + "}");
        return true;
    }
}