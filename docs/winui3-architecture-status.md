# McloudClient · WinUI 3 新架构现状与进度（权威）

> 本文件是推翻重做后 **WinUI 3 + C# .NET 10** 新架构的唯一现状事实源。
> 旧 egui / windows-reactor / sidecar 架构已废弃，相关历史文档仅作存档（见 §6）。
> 更新：2026-11-30（0.3.1 双渠道发布、capability/ECH/Happy Eyeballs 接入）。

## 1. 架构总览

两进程，经命名管道 IPC 解耦，语言独立轴：

| 进程 | 语言/框架 | 职责 |
|---|---|---|
| **client-core**（内核） | Rust（tokio） | 数据面：SOCKS5 入站 → 规则分流 → VLESS/WS/TLS/mlkem 出站；fake-ip DNS；url-test/fallback 健康检查；订阅热重载；IPC 控制面；Windows 服务入口 |
| **McloudClient**（GUI） | C# .NET 10 / WinUI 3（unpackaged） | 面板账号、订阅同步、商店、代理控制、设置；纯 QQ 式两段窗口（登录小窗 → 主窗口） |

- 内核 workspace 仅 `crates/client-core` 一个成员；复用 `v2node-proto`（git tag 固定）。
- GUI 不接触节点凭据：订阅 YAML 在 GUI 内转换为 profile JSON 后经 `apply_profile` 注入内核。
- 面板凭据走 Windows 凭据库（DPAPI），SEC_PASSWORD 编译期嵌入 GUI（明文不入库）。

## 2. 目录结构（仅新架构）

```
crates/client-core/        Rust 内核（数据面 + IPC 控制面）
gui/McloudClient/          WinUI 3 GUI
  Core/                    AppConfig / IpcClient(id 多路复用) / Models /
                           SessionCoordinator / SessionStateMachine / UserSettings
  Panel/                   AuthService / PanelClient / PanelCrypto / SecretStore /
                           ClashProfileConverter / SubscriptionSync / ShopService /
                           PanelModels / ShopModels / PanelError / sec-password.txt(不入库)
  Services/                SystemProxy(WinINET 接管) / TrayService(纯 Win32 托盘)
  ViewModels/              Proxy / Subscription / Shop / Account / Settings
  Views/                   Login / Main 导航 + Proxy / Subscription / Shop / Account / Settings 页
tests/Panel.Tests/         C# 离线测试（直接编译 Panel/Core 源码，不依赖 WinUI）
scripts/                   内核工具脚本（geo 更新 / 协议转换 / 服务安装 / 数据面测试）
docs/                      设计 / ADR / 基准 / 进度
```

## 3. GUI 功能进度（G 系列，全部完成并验收）

| 阶段 | 内容 | 提交 | 验收 |
|---|---|---|---|
| G0 | WinUI 3 脚手架 + IpcClient（u32 BE 帧 JSON）+ status/metrics 实时显示 | — | UIA 可读 |
| G1 | ProxyPage（节点/策略组/测速/选路/规则/日志/3s 轮询）+ 托盘 + 系统代理接管 + 关闭到托盘 | e1d46b8 | 实机 |
| G2-内核 | `apply_profile` IPC + `--managed` 托管模式 | ee56578 | cargo 全绿 |
| G2a | 面板登录 + 凭据存储（DPAPI）+ 会话状态机 | 5966d0c/5aa6a86 | 48 离线 + 实机 6/6 |
| G2a-UX | 纯 QQ 式两段窗口 + 双窗口/托盘判重；登出仅清本地 | 583c9fb / 221725b | 实机 |
| G2b | 订阅同步（getSubscribe → YAML → 转换 → apply_profile） | 577540a | 实机 42 节点/6 组/11 规则 |
| G2c | 商店 + 订单 + 原生二维码（QRCoder PngByte） | 577540a | 实机 6 套餐 + 订单历史 |
| G2d | C+B 管道并发 + https 测速地址设置页（热下发） | 890c4ac / 519f80d | A/B/C/C+B 对比 + GUI 级实机 |

### 关键实现约束（已裁决，勿回退）

- **托盘**：纯 Win32 `Shell_NotifyIcon` + 专用 STA 线程（消息窗口 + GetMessage 泵 +
  TrackPopupMenu 同线程）。H.NotifyIcon.WinUI 在 unpackaged 下菜单不渲染，已弃用。
- **退出**：托盘退出 = `SystemProxy.Disable()` + `Environment.Exit(0)`；关闭按钮 = 取消 + Hide。
  用户明确拒绝复杂的"恢复原始代理"判定。
- **登出**：仅清本地凭据，不调面板全设备吊销。
- **测速地址**：默认 `https://1.1.1.1/cdn-cgi/trace`，设置页可改、保存即热注入；
  订阅同步时用户值优先于订阅自带 url。该地址用于 url-test/fallback 自动选路探测；
  节点列表「测速」按钮仍为节点入口 TCP 可达性。
- **IPC 并发（C+B）**：多管道实例 + 每连接请求并发，id 多路复用、单 writer 串行写出、
  在途/连接数有界反压；配置写路径互斥 + 原子落盘；断开只排空不取消。

## 4. 内核 IPC 契约（control plane）

`status` / `metrics` / `nodes` / `get_rules` / `node_probe` / `probe_nodes` /
`select_node` / `log_tail` / `diagnostics` / `reload` / `apply_profile`。
帧格式：u32 BE 长度前缀 + JSON（VERSION=1，MAX_FRAME=1MiB）。详见 `c1-ipc-contract.md`。

## 5. 质量门禁与测试

- Rust：`cargo fmt --check` + `clippy --all-targets -D warnings` + `cargo test -p client-core`
  （89 测试）。生产代码零 unwrap/expect/panic、零 unsafe（acl 单点除外，带 SAFETY）。
- C#：`dotnet test tests/Panel.Tests`（98 测试，含更新端到端集成）；GUI 用 VS MSBuild（WinUI3 必需）。
- 基准：`docs/benchmark-results/2026-11-15-pipe-concurrency.md`（A/B/C/C+B 实机对比）。

## 6. 剩余工作（功能开发之后到发布）

G 系列对应总体设计 C1/C2 的功能实现。**C2 收尾四项已完成并验收（2026-11-15）**：

| 项 | 实现 | 验收 |
|---|---|---|
| 日志导出 | 代理页「导出日志」→ log_tail 1000 行 → 文档目录 txt | 实机 1000 行落地，脱敏扫描仅回环地址 |
| 连接诊断 | 代理页「连接诊断」→ diagnostics（DNS 自检/fake-ip/panic/日志） | 实机诊断完成 |
| 分流规则编辑 | 设置页结构化逐条增删改 → apply_profile 热替换 | 实机增/删/保存，内核 router reloaded 确认 |
| 自动更新 | 账户页 Ed25519 验签 + 版本比较 + 下载 + SHA256 + 静默安装 | 98 测试含 3 端到端集成（本地 HTTP 真实签名） |

自动更新依赖：公钥 `Core/update-public-key.hex` 编译期嵌入；私钥 DPAPI 存
`D:\wxmuma\_secrets\mcloud-update\`（永不入库）；Ed25519 用 Dexcompiler.Ed25519（纯托管）。
**C3 发布状态（2026-11-30）**：新架构 NSIS 安装器已重建，`0.3.1` 已在 GitHub/Gitee
双渠道发布，签名 manifest、安装包 SHA-256 与真实 C# 更新器验签已验证。`0.3.0` 因
WebSocket Request URI 热修被 `0.3.1` 替代。OV/EV Authenticode 签名仍未完成。
当前线上 manifest 为 `0.3.1`；更新检查仍由账户页手动触发，生产采用率需持续观察。

后续里程碑（见 `client-design-plan.md` §9）：

1. **FA 最终验收**（硬闸门）：二进制冻结 + 12h 长稳 + 全量回归 + 脱敏复检 +
   资源预算实测（内核/GUI 分项 RSS、CPU）+ 升级回滚演练。未过不得进 C3。
2. **C3 发布**：代码签名（OV/EV）、双渠道分发、灰度、回滚。
3. **C4 / 长期 N3**（可选）：协议裁剪（0-RTT/私有复用）、TUN 全局代理（需 wintun 法务复核）。

## 7. 旧架构存档说明

以下文档描述已废弃的 egui / windows-reactor / sidecar 架构，已移入 `docs/archive/`
仅作历史存档，**不作为当前实现依据**：
`archive/adr/0001-sidecar-process-boundary.md`、`archive/adr/0005-gui-windows-reactor.md`、
`archive/adr/0006-reactor-master-tray.md`、`archive/c1-roadmap-2026-11-12.md`、
`archive/c1-gui-tun-prestudy.md`、`archive/freeze-0.1.1.md`、`archive/client-handoff-thinking.md`、
`archive/benchmark-results/2026-11-12-sidecar-s0-s4.md`。
旧安装脚本（build-installer.sh / installer.nsi / install-service.sh，引用已不存在的
client-gui/client-sidecar）已删除；新架构安装器已由 `scripts/build-installer.ps1` 与
`scripts/installer.nsi` 重建。当前架构以本文件与 `g2-panel-integration-plan.md` 头部状态单为准。