using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using McloudClient.Core;

namespace McloudClient.ViewModels;

public partial class ProxyViewModel : ObservableObject
{
    private readonly IpcClient _ipc;
    private readonly SessionCoordinator _session;

    [ObservableProperty] private string _status = "连接中...";
    [ObservableProperty] private string _metrics = "";
    [ObservableProperty] private bool _isProbing;
    [ObservableProperty] private string _logText = "";
    [ObservableProperty] private string _diagnosticsText = "";
    [ObservableProperty] private string _subscriptionText = "";
    [ObservableProperty] private bool _isSyncing;
    [ObservableProperty] private string _syncStatus = "";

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

    public ProxyViewModel(IpcClient ipc, SessionCoordinator session, Microsoft.UI.Dispatching.DispatcherQueue? dispatcher = null)
    {
        _ipc = ipc;
        _session = session;
        _session.SyncStateChanged += () =>
        {
            // 同步状态从后台线程触发，marshal 回 UI 线程再更新绑定属性。
            if (dispatcher is { } dq && !dq.HasThreadAccess)
                dq.TryEnqueue(OnSyncChanged);
            else
                OnSyncChanged();
        };
        OnSyncChanged();
    }

    private void OnSyncChanged()
    {
        IsSyncing = _session.IsSyncing;
        if (_session.IsSyncing)
        {
            SyncStatus = "订阅同步中...";
            return;
        }
        if (_session.SyncError is { } err)
        {
            SyncStatus = $"同步失败: {err}";
            return;
        }
        if (_session.LastSync is { } s)
        {
            var traffic = s.UserInfo is { } u
                ? $" | 已用 {Fmt(u.Upload + u.Download)} / {Fmt(u.Total)}"
                : "";
            var expiry = s.UserInfo?.Expire is { } e and > 0
                ? $" | 到期 {DateTimeOffset.FromUnixTimeSeconds(e).LocalDateTime:yyyy-MM-dd}"
                : "";
            SubscriptionText = $"{s.ProxyCount} 节点 · {s.GroupCount} 组 · {s.RuleCount} 规则{traffic}{expiry}";
            SyncStatus = $"上次同步 {s.SyncedAt.LocalDateTime:HH:mm:ss}";
        }
        else
        {
            SyncStatus = "尚未同步";
        }
    }

    [RelayCommand]
    private async Task UpdateSubscriptionAsync() => await _session.SyncNowAsync();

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

            var snapshot = nodes.Deserialize<NodesSnapshot>()!;
            var echStates = snapshot.Nodes.Where(n => n.EchStatus != null)
                .Select(n => n.EchStatus!).Distinct().ToList();
            var ech = echStates.Count == 1 ? echStates[0] : echStates.Count > 1 ? "mixed" : "unknown";
            (EchStatus, EchBrush) = ech switch
            {
                "accepted" => ("ECH 已启用 · SNI 加密", "Green"),
                "rejected" => ("ECH 被拒绝 · SNI 明文", "Red"),
                "not_offered" => ("ECH 未协商", "Orange"),
                "grease" or "offered" => ("ECH 未确认", "Orange"),
                "degraded" => ("ECH 已降级 · SNI 明文", "Orange"),
                "fetch_failed" => ("ECH 配置获取失败", "Red"),
                "no_config" => ("ECH 无可用配置", "Red"),
                "mixed" => ("ECH 多节点状态不同", "Orange"),
                _ => ("ECH 未检测", "Gray"),
            };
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

    [RelayCommand]
    private async Task ExportLogAsync()
    {
        try
        {
            var result = await Task.Run(() =>
                _ipc.RequestAsync("log_tail", new { lines = 1000 }));
            var log = result.Deserialize<LogTailResult>()!;
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var path = Path.Combine(dir, $"McloudClient-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            await File.WriteAllLinesAsync(path, log.Lines);
            Status = $"已导出 {log.Lines.Count} 行（已脱敏）→ {path}";
        }
        catch (Exception ex) { Status = $"日志导出失败: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task DiagnosticsAsync()
    {
        try
        {
            var result = await Task.Run(() => _ipc.RequestAsync("diagnostics"));
            var d = result.Deserialize<DiagnosticsView>()!;
            var dnsHint = d.Dns.ResolverRoute switch
            {
                "proxy" => "经代理（正常）",
                "direct" => "直连（DNS 可能绕过代理）",
                "reject" => "被拒绝",
                _ => "未知",
            };
            DiagnosticsText =
                $"连接：活跃 {d.Active} / 总 {d.Total} | ↑ {Fmt(d.BytesUp)} ↓ {Fmt(d.BytesDown)}\n" +
                $"DNS 自检：解析器路由 {d.Dns.ResolverRoute}（{dnsHint}）| fake-ip 服务 {(d.Dns.ServerEnabled ? "开" : "关")} | 池条目 {d.Dns.FakeipEntries}\n" +
                $"崩溃取证：panic {d.Crash.PanicCount} 次" + (d.Crash.LastPanic is { } lp ? $" | 最近：{lp}" : "") + "\n" +
                $"日志：{d.Log.File ?? "（无）"}" + (d.Log.SizeBytes is { } sz ? $"（{Fmt(sz)}）" : "");
            Status = "诊断完成";
        }
        catch (Exception ex) { DiagnosticsText = $"诊断失败: {ex.Message}"; }
    }

    private static string Fmt(long b) => b switch
    {
        >= 1073741824 => $"{b / 1073741824.0:F1}G",
        >= 1048576 => $"{b / 1048576.0:F1}M",
        >= 1024 => $"{b / 1024.0:F1}K",
        _ => $"{b}B"
    };
}