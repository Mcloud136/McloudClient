using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McloudClient.Core;

namespace McloudClient.ViewModels;

public partial class ProxyViewModel : ObservableObject
{
    private readonly IpcClient _ipc;

    [ObservableProperty] private string _status = "连接中...";
    [ObservableProperty] private string _metrics = "";
    [ObservableProperty] private bool _isProbing;
    [ObservableProperty] private string _logText = "";

    private string _echStatus = "未检测";
    public string EchStatus
    {
        get => _echStatus;
        set => SetProperty(ref _echStatus, value);
    }
    private string _echBrush = "Gray";
    public string EchBrush
    {
        get => _echBrush;
        set => SetProperty(ref _echBrush, value);
    }

    public ObservableCollection<NodeGroupView> Groups { get; } = [];
    public ObservableCollection<NodeView> Nodes { get; } = [];
    public ObservableCollection<string> Rules { get; } = [];

    public ProxyViewModel(IpcClient ipc)
    {
        _ipc = ipc;
    }

    public async Task RefreshAsync()
    {
        try
        {
            var (metrics, nodes, rules) = await Task.Run(async () =>
            {
                var mTask = _ipc.RequestAsync("metrics");
                var nTask = _ipc.RequestAsync("nodes");
                var rTask = _ipc.RequestAsync("get_rules");
                await Task.WhenAll(mTask, nTask, rTask).ConfigureAwait(false);
                return (mTask.Result, nTask.Result, rTask.Result);
            });

            var mv = metrics.Deserialize<MetricsView>()!;
            Status = $"内核已连接 | 规则 {mv.Rules} | 运行 {mv.UptimeS}s";
            Metrics = $"活跃 {mv.Active} | 总 {mv.Total} | ↑ {Fmt(mv.BytesUp)} ↓ {Fmt(mv.BytesDown)}";

            var ech = metrics.TryGetProperty("ech_status", out var e) ? e.GetString() : "unknown";
            (EchStatus, EchBrush) = ech switch
            {
                "accepted" => ("ECH 已启用 · SNI 加密", "Green"),
                "rejected" => ("ECH 被拒绝 · SNI 明文", "Red"),
                "not_offered" => ("ECH 未启用 · SNI 明文", "Orange"),
                _ => ("ECH 未检测", "Gray"),
            };

            var snapshot = nodes.Deserialize<NodesSnapshot>()!;
            Groups.Clear();
            foreach (var g in snapshot.Groups) Groups.Add(g);
            Nodes.Clear();
            foreach (var n in snapshot.Nodes) Nodes.Add(n);

            Rules.Clear();
            if (rules.TryGetProperty("rules", out var rulesArr))
                foreach (var r in rulesArr.EnumerateArray())
                    Rules.Add(r.GetString() ?? "");
        }
        catch (Exception ex)
        {
            Status = $"未连接: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ProbeAsync()
    {
        IsProbing = true;
        try
        {
            var result = await Task.Run(() =>
                _ipc.RequestAsync("probe_nodes", new { timeout_ms = 3000 }));
            var probe = result.Deserialize<ProbeNodesResult>()!;
            // 更新节点延迟
            for (var i = 0; i < Nodes.Count; i++)
            {
                var outcome = probe.Results.FirstOrDefault(r => r.Name == Nodes[i].Name);
                if (outcome != null)
                    Nodes[i] = Nodes[i] with { TcpRttMs = outcome.RttMs, TcpOk = outcome.Reachable };
            }
            Status = $"测速完成: {probe.Results.Count(r => r.Reachable)}/{probe.Results.Count} 可达";
        }
        catch (Exception ex) { Status = $"测速失败: {ex.Message}"; }
        finally { IsProbing = false; }
    }

    [RelayCommand]
    private async Task SelectNodeAsync(string parameter)
    {
        // parameter = "group|node" 或 "group|auto"
        var parts = parameter.Split('|');
        if (parts.Length != 2) return;
        try
        {
            await Task.Run(() =>
                _ipc.RequestAsync("select_node", new { group = parts[0], node = parts[1] == "auto" ? null : parts[1] }));
            await RefreshAsync();
        }
        catch (Exception ex) { Status = $"选路失败: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task LoadLogAsync()
    {
        try
        {
            var result = await Task.Run(() =>
                _ipc.RequestAsync("log_tail", new { lines = 100 }));
            var log = result.Deserialize<LogTailResult>()!;
            LogText = string.Join("\n", log.Lines);
        }
        catch (Exception ex) { LogText = $"日志加载失败: {ex.Message}"; }
    }

    private static string Fmt(long b) => b switch
    {
        >= 1073741824 => $"{b / 1073741824.0:F1}G",
        >= 1048576 => $"{b / 1048576.0:F1}M",
        >= 1024 => $"{b / 1024.0:F1}K",
        _ => $"{b}B"
    };
}