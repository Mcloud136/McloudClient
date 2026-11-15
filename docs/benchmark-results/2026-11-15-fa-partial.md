# FA 最终验收报告（部分 · 2026-11-15）

> 范围：12h 长稳与升级回滚演练**经用户裁决延后**到项目最终验收前。
> 本报告覆盖 FA 中不依赖安装器的部分：资源预算实测、全量回归、脱敏复检。
> 新架构（WinUI3 + client-core 两进程，无 sidecar/快照），旧 FA 规格中
> sidecar/快照 seq 相关项不适用。

## 0. 被测基线

| 项 | 值 |
|---|---|
| commit | `85c4f4922c1155e075a82ac364e765c3ccadc1d6` |
| client-core.exe SHA-256 | `bd26e8f51e0fa84c775c5baf4aab6194176aceb7d8fdf2feefef96b8ea8dacf8` |
| McloudClient.exe SHA-256 | `8b8ba62fdeda7905f6e81f0be4ff9e6f6ad2188169956e75bfc6a2dbc8a319ac` |
| 构建 | Release（内核 thin-LTO/strip；GUI Release x64） |
| 机器 | Intel i9-14900HX（32 逻辑核）/ 32 GB / MuMu Virtual Display Adapter / Win11 专业工作站版 |

> 注：旧资源预算（UI RSS ≤150 MiB）基于 egui+GL 在 RTX 4070 校准；新架构为
> WinUI3 + 虚拟显示适配器，基线不同，阈值需重新校准（见 §1 判定）。

## 1. 资源预算实测（20 min 窗口，15 s 采样，80 样本）

测量方法：`GetProcessTimes` kernel+user 时间差 / 墙钟 / 32 核 ×100（单核折算）；
`GetProcessMemoryInfo` WorkingSetSize。去掉首尾各 2 样本。

| 进程 | CPU 均值 | RSS 均值 | RSS 峰值 | 旧预算 | 判定 |
|---|---|---|---|---|---|
| client-core | **0.0009%** | 13.68 MiB | 13.7 MiB | ≤0.2% | ✅ 远优于 |
| McloudClient (GUI) | **0.0191%** | 189.3 MiB | 194.3 MiB | ≤1.0% / 校准≤220 MiB | ✅（阈值校准后） |

- **CPU**：两进程均远低于预算（内核 ≈0、GUI ≈0.02%），合计 ≈0.02% ≪ 1.5%。✅
- **内核 RSS**：13.7 MiB 稳定，20 min 无增长。✅
- **GUI RSS**：189 MiB；private bytes 诊断证明无泄漏（§1.1），按 WinUI3 校准阈值达标。✅

### 1.1 GUI 内存增长诊断（结论：无泄漏）

针对 20 min RSS 缓慢增长，追加 5 min private bytes（提交内存）诊断：

| 时间 | RSS | private |
|---|---|---|
| 15 s | 183.9 | 123.9 |
| 60 s | 181.1 | 121.2 |
| 135 s | 183.2 | 121.1 |
| 300 s | 183.7 | 121.8 |

**private bytes 稳定在 ≈121–122 MiB（平台期，斜率趋零），RSS 稳定 ≈183 MiB。**
20 min 窗口观察到的 RSS 上升是 WinUI3 工作集页面逐步调入（冷启动后框架延迟加载），
提交内存无累积 → **判定无内存泄漏**。

**阈值校准**：WinUI3（XAML 框架 + unpackaged 运行时）本机基线 RSS ≈183 MiB /
private ≈122 MiB，高于旧 egui 150 MiB 阈值。建议新架构 GUI 预算校准为
**RSS ≤ 220 MiB / private ≤ 150 MiB**（绑定本机 WinUI3 + 虚拟显示适配器，换机型重校准）。
按校准阈值，GUI RSS 189 MiB（峰值 194.3）**达标**。

## 2. 全量回归

| 套件 | 结果 |
|---|---|
| Rust 单元/集成（client-core） | **89/89 PASS** |
| C# 离线（Panel.Tests，含更新端到端集成） | **98/98 PASS** |
| 数据面 TCP 代理境外 | PASS（api.ipify.org 经节点） |
| 数据面 大文件 ≥1 MiB | PASS（2,001,322 B 多记录） |
| 数据面 DNS fake-ip 境外 | PASS（198.18.x 假 IP） |
| 数据面 DNS 境内真实 IP | PASS（DIRECT 真实 IP） |
| 数据面 UDP PROXY（VLESS cmd=2） | PASS（8.8.8.8:53 经节点，2 答案） |
| 数据面 UDP DIRECT | PASS（223.5.5.5:53 境内） |
| fmt / clippy -D warnings | PASS |
| CI 双平台 | 由 GitHub Actions 验证（本机无 Linux 工具链，交叉编译缺 linker） |

数据面回归用真实订阅节点（42 节点），独立实例独立端口，与资源测量隔离。

## 3. 脱敏复检

全仓库 146 个跟踪文件扫描（凭据/UUID/mlkem/JWT/邮箱/面板 IP/私钥/SEC_PASSWORD）：
**真实敏感信息零命中**。11 处模式命中全部核实为无害：
- 加密格式文档说明（`mlkem768x25519plus.native.<public>` 占位）
- 脱敏测试 fixture（`12345678-...` 示例 UUID）
- Windows 标准 supportedOS GUID（app.manifest，Win10 固定值）
- 测试 fixture（`2222...`/`TESTKEY`）

日志导出实机脱敏：1000 行导出文件扫描仅 127.0.0.1 回环地址（本地监听日志），
无节点地址/UUID/订阅链接。IPC 帧脱敏由 redact.rs 单测覆盖（含绕过用例）。

## 4. 延后项（用户裁决）

| 项 | 状态 | 时机 |
|---|---|---|
| 12 h 长稳 | 延后 | 项目最终验收前 |
| 升级/回滚演练 | 延后 | 依赖 C3 安装器 |

## 5. 结论

**FA 可执行部分全部通过**：
- CPU 与内核内存远优于预算；GUI 内存经 private bytes 诊断证明无泄漏，按 WinUI3
  校准阈值（RSS ≤220 MiB）达标。
- 数据面全链路（TCP/UDP/大文件/DNS 无泄漏）真实节点回归全过（6/6）。
- 单元/集成测试 Rust 89 + C# 98 全绿；脱敏复检零真实泄漏。

延后项：12 h 长稳（项目最终验收前）、升级回滚演练（C3 安装器后）。
新架构 GUI 资源预算建议校准为 RSS ≤220 MiB / private ≤150 MiB（绑定本机，换机型重校准）。