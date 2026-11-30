# ADR：Happy Eyeballs 与连接建立观测

- 状态：Accepted
- 日期：2026-11-30
- 范围：McloudClient / client-core 的节点与 DIRECT TCP 建连

## 背景

Tokio `TcpStream::connect` 会先完成域名解析，再串行尝试地址，不是 RFC 8305 的地址竞速。移动/联通网络可能存在 IPv6 黑洞或 IPv4 路径劣化，导致建连延迟。

## 决策

首版保留操作系统解析策略，使用 `lookup_host` 获取地址后实现 IPv4/IPv6 地址竞速：

- 不绕过 Windows NRPT、分流 DNS 或系统 resolver。
- 候选地址按 RFC 6724 排序并交错地址族。
- 成功后取消其他未完成连接。
- 参数可配置，RFC 8305 起点：
  - Resolution Delay：50ms
  - Connection Attempt Delay：250ms
  - Minimum Attempt Delay：100ms
  - Maximum Attempt Delay：2s
  - First Address Family Count：1

本期不实现独立 A/AAAA resolver、DoH 缓存或完整 Windows 网络变化恢复。

## 观测

每次连接记录：

- DNS 耗时；
- 各地址/地址族尝试结果；
- TCP 建连耗时；
- TLS 耗时与 ALPN；
- ECH 最终状态；
- WS Upgrade 耗时；
- VLESS 首包耗时。

错误使用固定枚举，不把对端任意文本作为指标标签。

## 验收

- IPv4/IPv6 竞速只建立一个有效连接，其他任务及时取消。
-  fake-ip 反查边界不变。
- 系统解析策略不被绕过。
- 建连 p50/p95 与失败率有基线对照。
