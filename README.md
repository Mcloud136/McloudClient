# McloudClient

[![CI](https://github.com/Mcloud136/McloudClient/actions/workflows/ci.yml/badge.svg)](https://github.com/Mcloud136/McloudClient/actions/workflows/ci.yml)

用户侧客户端，与节点服务端 [`v2node-rust`](https://github.com/Mcloud136/v2node-rust) 分离维护。

两进程架构：**`client-core`**（Rust 内核，数据面：SOCKS5 入站 → 规则分流 → VLESS/WS/TLS/mlkem 出站，
含 fake-ip DNS、健康检查、订阅热重载、IPC 控制面、Windows 服务入口）+ **`McloudClient`**
（C# .NET 10 / WinUI 3 GUI：面板账号、订阅同步、商店、代理控制、设置）。两者经命名管道 IPC 解耦。
当前架构与进度见 `docs/winui3-architecture-status.md`（权威）。

## 与 v2node-rust 的关系

只复用 `v2node-proto`（VLESS 帧与 mlkem 握手的共享实现），不依赖服务端任何私有模块。

以 **git tag** 固定版本引用：

```toml
v2node-proto = { git = "https://github.com/Mcloud136/v2node-rust", tag = "v0.2.1" }
```

服务端发布新 tag 后，提升 `tag` 并执行 `cargo update -p v2node-proto` 即可。
本仓库可脱离同级目录独立构建（CI 在 ubuntu 与 windows 上各跑一遍验证）。

## 构建与验证

```bash
cargo fmt --all -- --check
cargo clippy --workspace --all-targets -- -D warnings
cargo test --workspace
```

实机验证（需可达节点与 profile）：

```bash
cargo run -p client-core -- --profile <profile.json> --listen 127.0.0.1:1080
curl --socks5-hostname 127.0.0.1:1080 https://api.ipify.org
```

订阅热重载：

```bash
cargo run -p client-core -- --profile <profile.json> --reload-interval 2
# 改 profile 观察 "router reloaded"；写入非法 JSON 应保留旧配置
```

## 目录

| 路径 | 说明 |
|---|---|
| `crates/client-core/` | Rust 内核：SOCKS5、VLESS 出站、规则引擎、DNS、rule-set、健康检查、热重载、IPC 控制面、文件日志、Windows 服务入口 |
| `gui/McloudClient/` | WinUI 3 GUI：面板账号 / 订阅同步 / 商店 / 代理控制 / 设置；Core / Panel / Services / ViewModels / Views |
| `tests/Panel.Tests/` | C# 离线测试（直接编译 Panel/Core 源码，不依赖 WinUI） |
| `scripts/` | `clash2profile.py`、GEO 数据更新、DNS/UDP 端到端测试 |
| `docs/` | 架构现状（winui3-architecture-status.md）、设计规划、ADR、基准报告、进度状态单；旧架构存档见 `docs/archive/` |

## 许可

本项目自 2026-11-12 起采用 **MIT** 许可（见 `LICENSE`，SPDX: `MIT`）。G1 评审决议见 `docs/g1-gate-review.md` §8。

第三方依赖与数据的许可需单独遵守，不因本项目采用 MIT 而自动兼容：

| 来源 | 许可 | 分发要求 |
|---|---|---|
| `v2node-proto`（`v2node-rust` tag `v0.2.1`） | MPL-2.0 | 文件级弱 copyleft；保留许可文本与源码获取说明，修改过的 MPL 文件须继续以 MPL 开源 |
| GEOIP 主源 `misakaio/chnroutes2` | CC-BY-SA 2.0 | 署名 + 相同方式共享；或改用 APNIC 源规避（见 `scripts/geoip-update.py --sources apnic`） |
| `wintun.dll`（C1 后引入） | WireGuard LLC 预编译二进制许可 | 随包保留声明文本 |
| 其余 Rust crate | 各 crate 自身 LICENSE | 发布前跑一次依赖许可扫描 |

MIT 与 MPL-2.0 可以共存：MPL 只覆盖其自身文件，不要求整个组合作品开源；但分发二进制时仍须附 MPL-2.0 文本与对应源码获取方式。自研路线不打包 Mihomo / sing-box，因此 §3 历史清单中的 GPL 分发义务不适用。**本文是工程记录，不是法律意见**；正式发布前建议法务复核一次。

## 注意

- **不要提交任何订阅地址、token、节点 IP、SSH 路径或密钥**。本仓库预期公开。
- GEOIP 主源 `misakaio/chnroutes2` 为 **CC-BY-SA 2.0**：随客户端分发需署名并以相同方式共享。规避方式见 `scripts/geoip-update.py --sources apnic`。
- TUN 全局代理为长期目标（N3），当前用系统代理接管；见 `docs/winui3-architecture-status.md` §6。
