# G2 面板账号集成 · 实现方案

> 决策已确认：① 订阅注入用**新增 IPC `apply_profile`**；② SEC_PASSWORD **编译期嵌入**。
>
> **进度状态单（唯一事实来源，2026-11-15 更新）**
>
> | 阶段 | 状态 | 依据 |
> |---|---|---|
> | G2-内核 apply_profile + --managed | ✅ 完成 | ee56578；cargo 全绿 |
> | G2a 登录+凭据存储 | ✅ 完成并验收 | 5966d0c/5aa6a86；48 测试 + 4B 实机 6/6（evidence/g2a/acceptance.md） |
> | G2a 后 UX 修订 | ✅ 完成 | 583c9fb 纯 QQ 式两段窗口+双窗口/托盘判重修复；221725b 登出仅清本地 |
> | G2b 订阅同步 | ✅ 完成 | 577540a；实机同步 42 节点/6 组/11 规则注入；用户测速地址覆盖订阅 url |
> | G2c 商店+二维码 | ✅ 完成 | 577540a；实机 6 套餐+订单历史+二维码渲染 |
> | G2d C+B 并发+设置页 | ✅ 内核级验证 | 2026-11-15；A/B/C/C+B 实机对比+https 测速地址（默认 https://1.1.1.1/cdn-cgi/trace）+设置页热下发；GUI 级待用户手动确认（沙箱孤儿管道限制，见 benchmark-results/2026-11-15-pipe-concurrency.md） |
>
> 注意：纯 QQ 式下**未登录不可用代理**，G2b 的订阅同步只能在登录成功后触发。

## 0. 范围与原则

- 账号逻辑全部在 C# GUI 进程；**内核不接触任何凭据**（只接收转换后的 profile JSON）。
- 凭据隔离在 `Panel/` 目录；ViewModel/View 只拿脱敏 DTO。
- 复用已验证的中间件加密协议（公开/登录/鉴权三类接口已实测通过）。
- 订阅用 `clash-verge/v2.3.0` UA 拉 Clash YAML（含 mlkem+ECH，已实测）。

## 1. 内核改动：`apply_profile`（唯一内核改动）

现状：`KernelHandler.source` 为启动时固定的 `reload::Source`，`reload` 只重读该 source。
新增 `apply_profile` 接收 GUI 推送的 profile JSON，走与 reload 相同的"先构建后替换"。

### 契约（contract.rs 新增）
```
METHOD_APPLY_PROFILE = "apply_profile"
请求 params: { "profile": <完整 profile JSON 对象> }
响应 result: { "version": u64, "rules": usize }
错误: validate_failed（解析/校验失败，保留旧配置）
```

### 实现要点（ipc.rs）
- `source` 字段改为 `Mutex<reload::Source>`（或 ArcSwap），apply 成功后更新为
  `Source::File(托管路径)`，使后续定时 reload 与 status 一致。
- 流程：序列化 params.profile → `reload::build_router`（先构建）→ 成功后
  `context.replace_router` + 原子写托管 profile 文件 + 更新 source + version+1。
- 失败：不替换、不写文件，返回 validate_failed，**在线连接不受影响**。
- 托管路径：`%ProgramData%/McloudClient/managed-profile.json`（内核可写）。
- 测试：apply 合法 profile 生效；apply 非法保留旧；apply 后 reload 读托管文件。

## 2. C# 模块划分

```
gui/McloudClient/Panel/            ← 凭据隔离区
  PanelCrypto.cs      PBKDF2(password,salt=password,10000,SHA256)→AES-128-GCM；
                      路径 SHA1(pathname+"#"+password)；x-salt/x-encrypt-response。
                      SEC_PASSWORD 编译期嵌入（const，来源 _secrets，不入库明文）。
  PanelClient.cs      HttpClient；EncryptedRequest(method,path,body,auth)；
                      限流指数退避；TLS 强校验；站点基址 https://origin.wxmuma.cn。
  AuthService.cs      login→auth_data(JWT)；验证登录态=GET /user/info（无专用 check 端点，
                      /passport/auth/check 与 /user/checkLogin 均 404，实测）；logout；
                      JWT 过期用密码静默重登（单飞+会话配额 1 次）。
  SecretStore.cs      Windows Credential Manager（CredWrite/CredRead，DPAPI）；
                      存 email+password；不存 JWT。
  SubscriptionSync.cs getSubscribe→subscribe_url→GET(UA=clash-verge)→YAML→
                      YamlDotNet 解析→内核 profile JSON→IPC apply_profile。
  ShopService.cs      plan/fetch、coupon/check、order/create、order/check；
                      二维码 QRCoder 纯内存位图。
  Models.cs           脱敏 DTO（邮箱掩码/余额/流量/套餐/订单），无凭据字段。
ViewModels/AccountViewModel.cs、ShopViewModel.cs
Views/LoginPage.xaml、AccountPage.xaml、ShopPage.xaml
```

## 3. 凭据安全边界

| 数据 | 存储 | 日志 | UI |
|---|---|---|---|
| 密码 | Credential Manager(DPAPI) | 禁 | PasswordBox(禁复制) |
| auth_data(JWT) | 内存 | 禁 | 禁 |
| 订阅 URL | 内存 | 禁 | 禁(仅状态) |
| 账户 DTO | 内存 | 聚合计数 | 邮箱掩码 |
| 二维码/付款URL | 短时内存 | 禁写全文 | 可显示 |

- SEC_PASSWORD 为混淆密钥（前端 bundle 亦含），编译期嵌入可接受；不入库明文。
- 崩溃转储不启用自定义 dump（已知限制，不声称完全消除内存残留）。

## 4. 订阅同步链路（G2b 核心）

```
login → getSubscribe → subscribe_url
 → GET (UA clash-verge/v2.3.0) → Clash YAML
 → YamlDotNet 解析 proxies/proxy-groups/rules
 → 映射为内核 profile JSON（type/server/port/uuid/tls/servername/
    network/ws-opts/encryption/ech-opts；groups→type/proxies/url/interval）
 → IPC apply_profile → 内核先构建后替换
```
- 字段对齐内核 `profile.rs`（ws-opts.headers、ech-opts.query-server-name、encryption）。
- 正则过滤器组（`/(?i)HK/`）：内核 groups.proxies 为成员名列表，需在 C# 侧把正则展开为匹配节点名。
- 失败保留旧配置（内核保证），GUI 提示同步失败。

## 5. 分阶段与门禁

- **G2-内核** apply_profile + 契约 + 测试（cargo fmt/clippy/test 全绿）。
- **G2a** 登录链路：PanelCrypto/PanelClient/AuthService/SecretStore/LoginPage。✅ 已完成。
  门禁实跑：48 离线测试 + 4B 实机 6/6；凭据审计通过。后续修订：登出仅清本地
  （不调 /user/logout）；入口改 QQ 式 LoginWindow（详见 g2a-login-plan.md v5）。
- **G2b** 订阅同步。门禁：实机同步→内核 nodes 出现订阅节点→测速可用。（AccountPage 已随 G2a 落地）
- **G2c** 商店 + ShopPage + 二维码。门禁：实机下单→二维码渲染→订单轮询。

## 6. 风险

- YAML 兼容性（正则组/ech/encryption）→ 逐字段对齐 + 实机验证。
- apply_profile 改 source 的并发安全 → Mutex/ArcSwap，reload 与 apply 互斥。
- 凭据泄露面 → Panel 隔离 + DPAPI + 日志脱敏 + 截图用假账号。

## 7. 不做

- 不引 WebView；不依赖面板补丁；内核不存凭据；不存 JWT 持久化。

## 8. 审查结论（2026-11-14，含联网核实）

### 内核断言核实（正确）
- `ProxyGroup.proxies` 为 `Vec<String>` 纯成员名，**无正则支持** → C# 必须展开正则组（方案正确）。
- `context.replace_router` 基于 `ArcSwap`，无锁原子替换（方案正确）。
- `reload::build_router` 先构建后替换、失败保留旧配置（方案正确）。
- profile 字段（ws-opts/ech-opts/encryption/servername）与 `profile.rs` 一致。

### C# 技术路线核实（正确，含修正）
- **YamlDotNet**：.NET 标准 YAML 库，正确。Clash YAML 含混合类型，用 `DeserializerBuilder` 反序列化为 `Dictionary<object,object>` 再手动映射，比强类型 POCO 更稳。
- **QRCoder**：必须用 `PngByteQRCode`（纯 C#、不依赖 System.Drawing），**禁用 `GetGraphic`/Bitmap 渲染器**（WinUI3 无 System.Drawing）。PNG byte[] → `BitmapImage`  via `InMemoryRandomAccessStream`。
- **Credential Manager**：unpackaged WinUI3 为完全信任进程，`CredWrite/CredRead`（advapi32 P/Invoke）或 Meziantou.Framework.Win32.CredentialManager 均可用，DPAPI 按用户隔离。
- **CommunityToolkit.Mvvm 8.4**：WinUI3 下 `[ObservableProperty]` 字段写法产生 MVVMTK0045（非 AOT 兼容警告，可接受）。**不用 partial 属性写法**（源生成器不支持，G1 踩坑 CS9248）；用字段写法或手动 SetProperty。

### 补充设计（审查发现遗漏）
- **内核启动模式**：apply_profile 要求内核以"可注入"模式启动。新增 `--managed` 标志：初始空配置（MATCH,DIRECT）+ 开放 apply_profile；GUI 登录后推送订阅。避免 GUI 依赖内核已有 profile。
- **source 并发**：`KernelHandler.source` 改 `ArcSwap<Source>` 或 `Mutex<Source>`，apply 与定时 reload 互斥。
- **版本锁定**：QRCoder/YamlDotNet 锁定具体稳定版（不写浮动版本），避免掩码/解析行为漂移。