# 连接建立指标 Schema

## 阶段

每次代理连接记录以下阶段：

```text
dns_start
dns_complete
tcp_start
tcp_connected
tls_start
tls_complete
ws_upgrade_start
ws_upgrade_complete
vless_auth_complete
first_payload_byte
```

## 指标

| 指标 | 类型 | 说明 |
|---|---|---|
| `dns_duration_ms` | recent_window_summary | OS resolver 返回候选地址的耗时 |
| `tcp_connect_duration_ms` | recent_window_summary | 胜出地址 TCP 建连耗时 |
| `tls_handshake_duration_ms` | recent_window_summary | TLS 握手耗时，包含 ECH 重试累计 |
| `ws_upgrade_duration_ms` | recent_window_summary | Upgrade 请求到 101 |
| `vless_auth_duration_ms` | recent_window_summary | WS 成功到 VLESS 鉴权完成 |
| `first_byte_duration_ms` | recent_window_summary | 连接开始到首个有效载荷 |
| `ech_status` | enum | accepted/rejected/not_offered/grease/offered/degraded/fetch_failed/no_config |
| `address_family` | enum | ipv4/ipv6 |
| `connect_result` | enum | success/dns_timeout/tcp_timeout/tls_timeout/ws_rejected/capability_rejected/vless_failed/cancelled/unknown |

`recent_window_summary` 基于最近 256 条连接记录，包含 `count`、`p50_ms`、`p95_ms`、`p99_ms`，不保存原始地址或域名。

## 标签约束

- 只允许固定枚举标签。
- 不得将完整域名、IP、Host、path、UUID、token、secret 作为高基数标签。
- 节点可使用内部不可变 ID，不使用可泄露用户信息的名称。

## 采样

- 开发/测试环境全量采样。
- 生产环境按比例采样失败与尾延迟，避免指标基数爆炸。
- 原始连接日志默认关闭，需通过明确配置启用并脱敏。

## 一周基线采集

在已登录并运行 `client-core` 的 Windows 机器上执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass `
  -File scripts/collect-connection-metrics.ps1 `
  -PipeName mcloud-client `
  -OutputPath "$env:USERPROFILE\mcloud-connection-metrics.jsonl" `
  -IntervalSeconds 60 `
  -DurationDays 7
```

输出为 UTF-8 JSONL，每行包含 UTC 时间戳与 `connection_metrics` 快照；脚本断线自动重连，不读取或输出 capability secret。采集应按移动/联通/电信、4G/5G/Wi-Fi、IPv4/IPv6 分组，并在报告中注明样本数量与缺失区间。
