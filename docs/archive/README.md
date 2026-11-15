# 历史存档（已废弃架构）

本目录存放推翻重做前的旧架构文档，仅作设计演进历史与 ADR 追溯，**不作为当前实现依据**。

当前权威架构与进度见上级目录 `winui3-architecture-status.md` 与 `g2-panel-integration-plan.md`。

## 废弃背景

旧客户端为 egui → windows-reactor（Rust 原生 WinUI）+ client-sidecar 控制面三进程架构。
2026-11-13/14 用户裁决推翻重做：GUI 改 **WinUI 3 + C# .NET 10**，控制面并入 client-core
（apply_profile IPC），sidecar 删除。旧 GUI 的 GL 内存地板、密码框受控回跳、像素自动化脆
是重做主因。

## 目录内容

| 文件 | 原架构主题 |
|---|---|
| `adr/0001-sidecar-process-boundary.md` | sidecar 与内核进程边界（sidecar 已删） |
| `adr/0005-gui-windows-reactor.md` | GUI 改 windows-reactor（已被 WinUI3 取代） |
| `adr/0006-reactor-master-tray.md` | reactor master 托盘（已被纯 Win32 托盘取代） |
| `c1-roadmap-2026-11-12.md` | 旧 C1 路线图（已被 G 系列取代） |
| `c1-gui-tun-prestudy.md` | egui/Tauri/reactor GUI 预研 |
| `client-handoff-thinking.md` | 旧架构思考与交接 |
| `freeze-0.1.1.md` | v0.1.1 三二进制冻结锚点（core/sidecar/gui） |
| `benchmark-results/2026-11-12-sidecar-s0-s4.md` | sidecar 基准 |

仍生效的 ADR（0002 IPC/日志、0003 内核路线、0004 账号边界）保留在上级 `adr/`。