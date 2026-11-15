# FlClash 分析与 Rust 重构可行性（2026-11-16）

> 步骤 1 产出。源码经 codeload/raw（本机代理）拉取关键文件 + 全量目录树（1409 文件），
> 存 `D:\wxmuma\flclash_src\` 与 `flclash_tree.json`（仓库外）。未动现有 McloudClient-dev。

## 1. FlClash 架构事实

| 层 | 实现 | 说明 |
|---|---|---|
| 数据面 | **Go：mihomo（Clash.Meta）fork** | `core/Clash.Meta` 子模块（chen08209 fork，FlClash 分支）；全协议（VLESS/VMess/Trojan/SS/Hysteria2/TUIC/WireGuard）、规则引擎、fake-ip DNS、TUN（sing_tun）、provider |
| 核心封装 | `core/*.go` | 生命周期/配置/IPC/延迟/geo；Android 以 fd 传入 TUN（VpnService），桌面独立 Core 进程 |
| Rust 组件 | `plugins/rust_api` | flutter_rust_bridge；**rquickjs（JS 脚本引擎）+ ropey + 桌面 IPC（interprocess）+ 全局热键**。**不是数据面** |
| UI | **Flutter + Riverpod** | `lib/views/*`；设计系统 `plugins/prism_ui`（子模块）；Material 3 动态色 |
| 平台 | android/ios/macos/linux/windows | 五平台目录齐全；TUN：Android VpnService、iOS NetworkExtension、桌面 wintun/utun |
| 订阅 | `profiles` actions | `autoUpdateProfiles()` 按 profile.autoUpdate + autoUpdateDuration 周期自动更新；手动更新并存 |
| 许可证 | **GPL-3.0**（含 mihomo fork GPL-3.0） | 强 copyleft |

### 代理页布局（UI 参照核心）
- 组标签（group_tabs）+ **响应式多列策略组**（桌面按宽度算 groupColumns，移动 1 列）；
- 组内节点 = **网格卡片**（columns 由组宽计算），卡片含名称+延迟+选中态；
- **点击卡片即选路**（`selectGroupProxy` → changeProxyDebounce）；计算型组（url-test）点击=取消固定；
- 固定组头（PinnedHeaderSliver）+ 自动滚动到选中；list/card 两种视图切换。
- 仪表盘：多列紧凑卡片（状态/上传/下载/出站模式分段/系统代理开关/内存/连接表）。

## 2. 步骤 2 可行性：Rust + WinUI3 重构

### 2.1 硬矛盾：WinUI3 ≠ 五平台
WinUI3 **仅 Windows**。需求 4（Win/Android/iOS/mac/Linux）与"WinUI3"不可同时成立。
要五平台必须换跨平台 UI（Flutter/Qt/.NET MAUI+Uno 等）。

### 2.2 许可证约束
FlClash 与 mihomo 均 **GPL-3.0**。复制其代码/设计资产或链接 mihomo ⇒ 整个作品 GPL-3.0
（须开源）。现有 McloudClient 为 MIT 且含**编译期嵌入的面板混淆密钥**——GPL 化会暴露密钥
设计，与"密钥不入库"边界冲突。**只借鉴布局思想（不复制代码）不触发 GPL**。

### 2.3 数据面差距
现有 Rust client-core 仅 VLESS/WS/TLS/mlkem + 基础规则 + fake-ip，**无 TUN、无多协议**。
FlClash 的"完善"主要在 mihomo（Go）。用 Rust 追平 mihomo = 重写海量协议/TUN/平台 VPN，
工作量以月计且风险高；"更高吞吐"无保证（mihomo 已高度优化）。

### 2.4 现有可复用资产（Rust 内核 + 面板集成）
client-core（VLESS/mlkem/ECH/C+B IPC/geo/健康检查）、面板登录/订阅自动同步/商店/二维码/
Ed25519 更新/凭据边界——这些是 FlClash **没有**的差异化能力，应保留。

## 3. 路线选项（供裁决）

| 路线 | 内核 | UI | 五平台 | 内存 | 许可证 | 工作量 | 评价 |
|---|---|---|---|---|---|---|---|
| A | 保留 Rust client-core，扩 TUN/协议 | **Flutter**（仿 FlClash 布局） | ✅ | 中（Flutter 引擎） | MIT 保留 | 大 | 平衡：保差异化+五平台 |
| B | **mihomo(Go)** | Flutter（fork FlClash） | ✅ | 较高 | **GPL-3.0** | 中 | 最快得"完善"，但丢 Rust/低内存/密钥边界 |
| C | Rust client-core | WinUI3 | ❌ 仅 Win | **最低** | MIT | 中 | 满足低内存+现有资产，放弃五平台 |
| D | Rust 全重写追平 mihomo | Flutter | ✅ | 低 | MIT | **极大** | 不推荐（月级+高风险） |

**建议 A**：保留 Rust 内核与面板集成（差异化），UI 换 Flutter 仿 FlClash 布局得五平台；
TUN/多协议按需渐进补。若"低内存"优先于"五平台"则选 C。

## 4. 结论
- "Rust+WinUI3+五平台"三者不可兼得；需用户在 **五平台(A/B)** 与 **低内存/WinUI3(C)** 间裁决。
- 直接 fork FlClash(B) 最快但 GPL+Go+高内存，背离 Rust/低内存/密钥边界初衷。
- 现有 Rust 内核+面板集成是核心资产，任何路线都应保留。

## 5. UI 技术栈联网核实对比（2026-11-16）

FlClash 风格 = Material 3 设计语言，可被任何栈复刻。性能/内存/平台核实如下：

| 栈 | 渲染/内存 | 五平台(2026) | Rust/现有资产桥接 | 许可 | 结论 |
|---|---|---|---|---|---|
| **Qt6/QML** | 原生GPU场景图，空闲内存低 | ✅ 全(含iOS/Android成熟) | ✅ **Qt Bridges Rust**(2026-09官方)/CXX-Qt | LGPL可闭源 | **Rust+五平台+高性能首选** |
| **Avalonia12** | Skia自绘GPU，内存低于Flutter | ✅ Win/mac/Linux+iOS/Android(12已生产级) | ✅✅ **C# XAML 直接复用现有 WinUI3 代码** | MIT | **复用现有资产+五平台首选** |
| **Slint1.17** | Rust原生，内存最低(几MB) | ⚠️ 桌面+Android/iOS(1.14起,较新) | ✅ 纯Rust | 免版税(闭源嵌入式收费) | 极致低内存,移动较新 |
| **Flutter** | Skia/Impeller,地板~150-220MB | ✅ 移动最成熟 | ⚠️ FFI | BSD | 移动最稳但内存高,背离低内存 |
| **WinUI3** | XAML原生,最低 | ❌ 仅Win | ✅ 现有 | MIT | 仅Windows |

来源：Qt 6.11 LTS/Qt Bridges Rust 公测（qt.io/rustcc,2026-09）；Avalonia 12（avaloniaui.net,2026-04,Android 生产级）；
Slint 1.17（2026-09,Android/iOS 自1.14）；跨平台16框架对比（juejin,2026）。

### 推荐
- **保留 Rust 内核 + 五平台 + 高性能** → **Qt6/QML + Qt Bridges Rust**。Material 风格用 QML 复刻，内存低于 Flutter。
- **最大化复用现有 C#（WinUI3 XAML/面板集成）+ 五平台** → **Avalonia12**（XAML 同源,迁移成本最低,内存低于 Flutter）。
- 二者均满足"比 Flutter 更高性能/更低内存 + 五平台 + 保留差异化"。Slint 适合极致低内存但移动较新。

## 6. 放宽 iOS/mac 后的最终筛选（Win+Android+Linux）

去掉 iOS/mac 后 Slint 短板消失，候选收敛为三：

| 栈 | Win | Android | Linux | 内存/体积 | 复刻FlClash风格 | 现有资产 | 风险 |
|---|---|---|---|---|---|---|---|
| **Slint1.17** | ✅成熟 | ✅(1.14起,较新) | ✅成熟 | **最低**(5-9MB,几MB RAM) | ✅声明式DSL,团队出自Qt/QML | ✅纯Rust直连内核 | Android较新;控件需自建 |
| **Qt6/QML** | ✅ | ✅成熟 | ✅ | 中(~20MB) | ✅✅QML最易 | ✅Qt Bridges Rust | LGPL;学QML |
| **Avalonia12** | ✅ | ✅(12生产级) | ✅ | 中(Skia) | ✅XAML | ✅✅复用C# | .NET运行时 |

排除：egui/iced（无官方 Android）；Dioxus/GPUI（0.x/移动实验）；Flutter（内存高,背离诉求）。

**最终推荐 Slint + Rust**：单一 Rust 语言（内核+UI）、内存/体积最低、声明式 DSL 最贴近"现代 Qt"可复刻 Material 风格、
免版税许可保闭源密钥边界；Win/Linux 成熟、Android 自 1.14 可用。代价：Android 生态较新、高级控件需自建。
**备选 Qt6/QML**（Android 最成熟+控件最全）或 **Avalonia12**（复用现有 C# 最省）。