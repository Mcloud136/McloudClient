# ADR：ECH 策略与最终状态判定

- 状态：Accepted
- 日期：2026-11-30
- 范围：McloudClient / client-core 到 Cloudflare 入口的 TLS 握手

## 背景

当前客户端支持 ECH，但在 TLS 握手成功且 `EchStatus::Rejected` 时仍继续建立 WebSocket；全局单值状态也无法区分并发节点。strict 模式必须基于最终 ECH 状态判定，不能仅凭 TLS 握手成功。

## 决策

`ech-opts.mode` 支持：

- `off`：不提供 ECH。
- `auto`：获取 ECHConfig 并尝试；失败后有限重试，按策略有界降级，记录 `degraded` 并自动恢复。
- `strict`：只有最终 `EchStatus::Accepted` 可用；其余状态全部失败，不发送明文 SNI fallback。

## 状态

按节点记录以下状态：

- `accepted`
- `rejected`
- `not_offered`
- `grease`
- `offered`
- `degraded`
- `fetch_failed`
- `no_config`

## 缓存与重试

- 缓存键绑定精确目标 DNS 名称。
- TTL 不超出 DNS HTTPS 记录 TTL。
- auto 最多重试 1 次；重试受冷却限制。
- DoH 失败、ECH 缺失、握手拒绝、证书失败、TCP 失败使用不同内部错误码。
- 网络变化后可重新获取配置，但普通重连不得无条件触发 DoH。

## 验收

- strict 在 DoH 失败、无配置、Rejected、NotOffered、Grease、Offered 时全部失败关闭。
- auto 降级有界、可观测、可自动恢复。
- 并发节点状态不互相覆盖。
- 普通 TLS 与 ECH TLS 使用同一套基础 TLS 配置构造流程。
