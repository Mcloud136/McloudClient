# G2a 实施计划：面板登录 + 凭据存储

> 状态：**已实施并验收**（4A 48 测试全绿 + 4B 实机 6/6，2026-11-14）。
> 演进：v1 文档照搬（废弃）→ v2/v2.1 审查修正 → v3 实测重写 → v3.1 三轮自审 →
> **v4 外部审查修订**（g2a-login-plan-review.md，40 项：38 采纳 + 2 修正采纳）→
> **v5 实施后修订**（2026-11-15：纯 QQ 式两段窗口取代 E7 解耦；登出仅清本地）。
> 已裁决：SEC_PASSWORD 编译期嵌入；凭据存 Credential Manager（存密码不存 JWT）；
> **站点基址编译期固定（v4：移除可编辑，防凭据劫持）**。

## 0. 实测事实基线（证据文件见 §8）

### 0.1 中间件白名单机制（bundle 源码 + 实测双重确认）

中间件 `genPathnameMap()` 只为**白名单内路径**预计算 SHA-1 哈希映射；
白名单外路径的哈希无法还原 → 以哈希原样转发后端 → **404**。
**客户端只能调用白名单内的 API**（完整清单已从 bundle 提取，37 条，见 evidence/）。

| 路径 | 白名单 | 实测结果 | 证据 |
|---|---|---|---|
| POST /passport/auth/login | ✅ | 200；data={token, is_admin, auth_data} | T3 |
| GET /user/info | ✅ | 200；20 字段（见 0.3） | T5/P4 |
| GET /user/getSubscribe | ✅ | 200；14 字段（见 0.3） | T6 |
| POST /user/logout | ✅ | 200 {data:true}；旧 JWT 立即失效 | P5/P6 |
| GET /guest/comm/config | ✅ | 200；is_recaptcha=0 | T-guest |
| GET /user/checkLogin | ❌ | 404（后端有路由但中间件不认） | T1/T4 |
| GET /passport/auth/check | ✅白名单 | 404（中间件认但后端无路由） | T8 |

**结论：无可用专用"检查登录"端点。登录态验证用 GET /user/info**
（无鉴权 403 / 篡改 JWT 403 / 合法 200，P1/P3/P4）。

### 0.2 错误语义（实测/语言包核实）

| 场景 | 状态码 | body message（核实原文） | 证据 |
|---|---|---|---|
| 密码错误 | **500** | `邮箱或密码错误` / `Incorrect email or password` | T2 + zh-CN.json |
| 无鉴权/JWT 失效/篡改 | 403 | `未登录或登陆已过期` | P1/P3 |
| 账号封禁 | 403 | `账号已被封禁` | AuthenticatesRole.php |
| 密码错误超限锁定 | 429 | `密码错误次数过多，请 :minute 分钟后再试` | zh-CN.json |
| 锁定参数 | — | **5 次 / 60 分钟** | 生产 v2board.php |
| 请求解密失败 | 403 | `请求解密失败` | 中间件 bundle |
| 后端超时/不可用 | 504/502 | `后端请求超时`/`后端服务不可用` | 中间件 bundle |
| logout 用 GET | 405 | HTML 错误页 | P5 首测 |
| 表单验证失败 | 422 | Laravel ValidationException（**框架行为，未实测**） | Laravel 框架 |

**消息语言不可控**（content-language 经中间件不生效，两次实测证伪）→
分类用**状态码优先 + 双语关键词 + 原文兜底**（§3.5 决策树）。

### 0.3 数据字段与敏感字段白名单（v4 新增 A7/C7）

**login data**：`token`(32字符), `is_admin`(0/1), `auth_data`(JWT, 201字符)
**user/info data**（20 字段）：email, transfer_enable, u, d, device_limit,
last_login_at, created_at, banned, auto_renewal, remind_expire, remind_traffic,
expired_at, balance, commission_balance, plan_id, discount, commission_rate,
telegram_id, uuid, avatar_url
**getSubscribe data**（14 字段）：plan_id, token, expired_at, u, d,
transfer_enable, device_limit, email, uuid, plan(嵌套), alive_ip,
subscribe_url, reset_day, allow_new_period

**AccountView 敏感字段白名单（仅以下字段可出 Panel/）**：
`email_masked`（a***@x.com）, `balance`, `expired_at`, `u`, `d`,
`transfer_enable`, `plan_name`, `reset_day`, `alive_ip`, `last_updated`
**禁止出 Panel/**：uuid, token, subscribe_url, auth_data, password,
commission_balance, telegram_id, avatar_url, discount, commission_rate
（G2b/G2c 需要时按最小授权逐个评审放行）

- subscription-userinfo 头：getSubscribe 无此头（T6 + 控制器源码），G2b 直拉订阅时取。
- 流量单位字节；balance 单位分；expired_at Unix 秒（null=永不过期）。
- **鉴权头格式（C7）**：`Authorization: <裸JWT>`（无 Bearer 前缀，P4 实测 200）。
- **token 用途（C9）**：订阅 URL 组成（G2b），G2a 存于 AuthSession 不出 Panel/。
- **is_admin TTL（C10）**：admin/staff 30min，普通用户 24h（AuthService.php:15-16）。

### 0.4 加密协议（已验证实现，三类接口实测全通）

PBKDF2-HMAC-SHA256(password, salt=password, 10000) → AES-128-GCM key；
路径 SHA-1(pathname+"#"+password) hex；随机 12B IV → x-salt；
body AES-GCM → base64 + x-origin-content-type；响应 x-encrypt-response:1 解密。
中间件转发剥离 x-salt/x-origin-content-type（bundle removeHeaders），Authorization 透传。
**已知限制**：密钥为混淆性质（前端 bundle 亦含），编译期嵌入已裁决接受；
**站点基址必须编译期固定**（v4：可编辑基址 = 凭据劫持漏洞，审查 C2）。

### 0.5 会话语义（源码核实）

- **login 不互踢**：generateAuthData 只 addSession → 多端共存，静默重登不踢其他设备。
- **logout 全设备吊销**：clearUserSessions(userId)。**客户端不调用该接口**
  （2026-11-15 裁决：日常登出仅清本地，不影响其他设备；全设备吊销留作未来
  「账号安全」功能）。
- JWT TTL=86400（24h）；校验缓存 900s（15min）；logout 即清缓存（P6 实测立即 403）。

### 0.6 现有代码/安装器事实（v4 新增，审查 B1/B2/E6 核实）

| 项 | 事实 | 证据 |
|---|---|---|
| **管道名** | `\\.\pipe\mcloud-client`（**非 McloudCore**） | installer.nsi:72/77/79/87 + install-service.sh:26 + config.rs:77 |
| 服务名 | `McloudCore`（仅服务名，与管道名无关） | service.rs:31 |
| GUI 启动参数 | 安装器传 `--pipe \\.\pipe\mcloud-client`（**GUI 必须消费**） | installer.nsi:77/79/87 |
| CI 现状 | ci.yml 仅 cargo fmt/clippy/test，无 dotnet job | .github/workflows/ci.yml |
| gitignore | 无密钥排除规则（**v4 必须加**） | .gitignore 实测 |
| 卸载 | 保留快照/日志，不清凭据（**v4 补 CredDelete**） | installer.nsi 卸载段 |

## 1. 模块与文件（新增 10，改 6）

```
gui/McloudClient/
├─ Core/
│   ├─ AppConfig.cs              [新] 常量：PipeName="mcloud-client"（§0.6）；
│   │                            SiteBaseUrl 编译期固定 https://origin.wxmuma.cn
│   │                            （const，不可编辑——审查 C2）；
│   │                            命令行 --pipe 解析（优先级：命令行>默认，审查 B2）
│   └─ SessionCoordinator.cs     [新] App 级会话协调者（审查 A2）：
│                                持有 AuthService；启动读凭据库→决定初始页；
│                                状态集合+迁移表（§3.2）；导航同步；
│                                单实例 Mutex（审查 D10）
├─ Panel/                        ← 凭据隔离区
│   ├─ PanelCrypto.cs              从 g2a-probe 实测代码提取
│   ├─ PanelClient.cs              RequestAsync；错误决策树（§3.5）；
│   │                              超时：连接 10s/请求 30s（审查 A4）；
│   │                              重试：仅 GET 幂等，1s/2s/4s 上限 3 次（审查 C8）；
│   │                              日志只写方法名/状态码/耗时
│   ├─ AuthService.cs              LoginAsync→AuthSession(token,is_admin,auth_data)
│   │                              VerifyAsync=GET /user/info；Logout=仅清本地（不调服务端）
│   │                              静默重登：SemaphoreSlim(1,1) 单飞 + 会话级配额 1 次
│   │                              （审查 A3/B4/D1）
│   ├─ SecretStore.cs              Win32 CredWriteW/ReadW/DeleteW P/Invoke；
│   │                              target="McloudClient:Panel"；
│   │                              CRED_PERSIST_LOCAL_MACHINE；
│   │                              blob 内密码 CryptProtectData 二次加密（审查 C5）；
│   │                              卸载清理接口（审查 C6）
│   └─ PanelModels.cs              AccountView（§0.3 白名单字段）；
│                                  PanelError 枚举（§3.5）；AuthSession 内部类
├─ ViewModels/AccountViewModel.cs  绑定 SessionCoordinator 状态；RememberMe 开关
├─ Views/LoginPage.xaml(.cs)       邮箱+PasswordBox+记住我(默认关)+登录；
│                                  **无站点编辑**（编译期固定）；错误显示原始消息；
│                                  Locked/Banned 状态展示（审查 B5）
├─ Views/AccountPage.xaml(.cs)     白名单字段展示/退出登录（仅清本地）
├─ LoginWindow.xaml(.cs)         [v5 新增] QQ 式登录小窗（360×480，不可缩放）；
│                                  启动静默登录；成功→App.OpenMainWindow（幂等）
├─ MainWindow.xaml(.cs)          [改] NavigationView（代理/账户；订阅/商店占位）；
│                                  仅登录后打开；关闭=隐藏到托盘；登出→回登录小窗
├─ Views/ProxyPage.xaml.cs       [改] 管道名用 AppConfig（消费 --pipe）
├─ App.xaml.cs                   [改] 初始化 SessionCoordinator；单实例 Mutex
├─ McloudClient.csproj           [改] 密钥嵌入+BeforeBuild 硬失败（§2）
└─ .gitignore                    [改] 加 gui/McloudClient/Panel/sec-password.txt

scripts/installer.nsi            [改] 卸载段加凭据清理（审查 C6）
docs/g2-panel-integration-plan.md [改] check 门禁改 /user/info；MVVM 结论同步（审查 E1/E2）
tests/Panel.Tests/               [新] 离线 fixture 自动化测试（审查 E4，§4）
evidence/g2a/                    [新] 探针脚本+脱敏响应 fixture（审查 E5，§8）
```

## 2. SEC_PASSWORD 嵌入（缺失硬失败 + CI 策略）

- `Panel/sec-password.txt`：**gitignore 排除**（v4 落实规则）；从
  `_secrets/mcloud-panel/` 复制（文档说明）。
- csproj：EmbeddedResource + BeforeBuild Target 缺失 → `<Error>` 终止构建。
- **CI 策略（审查 E3）**：dotnet job 用占位密钥文件（`ci-placeholder`）构建；
  Panel 功能测试全部走离线 fixture（不依赖真密钥）；真密钥仅本地实机验收用。
- Debug/Release 同策略（无差异）；占位密钥构建的二进制登录必败属预期，
  发布构建必须用真密钥（发布脚本校验非占位）。

## 3. 关键设计

### 3.1 凭据边界
- AuthSession（JWT/token）仅 Panel/ 内部；ViewModel 只拿 AccountView（§0.3 白名单）。
- **密码生命周期（v4 修正 A3）**：
  - RememberMe=开：成功登录 → 写凭据库（二次加密）→ 进程内存保留密码（供静默重登）。
  - RememberMe=关：成功登录 → **密码仅驻留进程内存**（供静默重登）→ 进程退出即失；
    不写凭据库。**"置空"指不持久化，非进程内立即清除**（否则静默重登无凭据）。
  - 退出登录：内存密码 + 凭据库 + session 全清（仅本地，不调服务端）。
- PasswordBox 禁复制；C# 字符串驻留风险注明（审查 C4，平台边界 P2）。
- 审计：Views/ViewModels 不得引用 AuthSession/SecretStore 内部成员。

### 3.2 会话状态机（v4：SessionCoordinator + 迁移表 + 并发控制）

**状态集合**：`LoggedOut / Authenticating / Authenticated / Degraded / Locked / Banned`

| 当前态 | 事件 | 次态 | 动作 |
|---|---|---|---|
| LoggedOut | 启动有凭据 | Authenticating | 静默 login（单飞） |
| LoggedOut | 启动无凭据 | LoggedOut | 显示 LoginPage |
| LoggedOut | 用户提交登录 | Authenticating | 禁用按钮防重复 |
| Authenticating | login 200 | Authenticated | 并发 info+getSubscribe；RememberMe=开写凭据库 |
| Authenticating | InvalidCredentials | LoggedOut | 静默场景清已存密码；提示「密码已失效」 |
| Authenticating | Locked(429) | Locked | 保留凭据；显示锁定消息+剩余分钟 |
| Authenticating | Banned | Banned | 清 session；显示封禁消息 |
| Authenticating | Network/Server | LoggedOut | 保留凭据；提示可重试 |
| Authenticated | 403 Expired | Authenticating | **静默重登（单飞+会话配额 1 次）** |
| Authenticated | 403 Banned | Banned | 清 session；不重登 |
| Authenticated | 数据拉取失败 | Degraded | 缓存 DTO+「上次更新于 X」；代理不受影响 |
| Authenticated | 用户退出登录 | LoggedOut | 仅清本地（session+凭据库）→关主窗口回登录框 |
| Degraded | 刷新成功 | Authenticated | 更新 DTO |
| Locked | 用户手动重试 | Authenticating | 手动不受配额限制 |
| Banned | 用户手动重试 | Authenticating | 同上 |
| 任意 | 静默重登配额耗尽后再 403 | LoggedOut | 清 session；回登录页 |

**并发控制（审查 B4/D1）**：
- 静默重登 `SemaphoreSlim(1,1)`：并发 403 只触发一次 login，其余等待结果。
- 会话级配额：`Interlocked` 标志，进程生命周期内静默重登最多 1 次；
  手动登录不受限。
- **纯 QQ 式两段窗口（2026-11-15 用户裁决，取代 E7 解耦）**：启动=360×480
  登录小窗（LoginWindow），未登录不可用代理；登录成功→大主窗口+托盘
  （幂等：Activated 多次触发曾致双窗口/双托盘，三层判重修复）；
  退出登录→关主窗口回登录小窗。

### 3.3 凭据存储（v4 补强）
- Win32 P/Invoke（advapi32），CRED_TYPE_GENERIC + CRED_PERSIST_LOCAL_MACHINE。
- **二次加密（审查 C5）**：blob 内密码字段 CryptProtectData（DPAPI，当前用户 scope）
  后再存 Credential Manager——防同用户进程直读 blob 即得明文。
- 威胁模型注明：同用户进程等价信任是 Windows 平台边界（P2，非设计缺陷）；
  二次加密提高门槛但不声称绝对隔离。
- 读失败（不存在）返回 null；**卸载清理**：installer.nsi 卸载段调 CredDelete（C6）。

### 3.4 MVVM
[ObservableProperty] 字段或手动 SetProperty；不用 partial 属性（G1 踩坑）。
上游 g2-panel-integration-plan.md 同步此结论（E2）。

### 3.5 错误分类决策树（v4：白名单式，审查 B9/D3/D4/D8）

```
响应到达
├─ 非 JSON / HTML → Server（显示「服务异常」+状态码；不解析 body）
├─ 状态码分支：
│   ├─ 200 → 成功
│   ├─ 401 → Expired（静默重登一次）
│   ├─ 403 →
│   │   ├─ message 含「封禁」/banned → Banned（不重登）
│   │   ├─ message 含「解密失败」 → DecryptError（密钥配置错误，不重登）
│   │   └─ 其他（含「未登录」/「过期」） → Expired（静默重登一次）
│   ├─ 404 → Server（路由/白名单问题，显示「接口不可用」；不重登）
│   ├─ 405 → Server（方法错误，开发期 bug；不重试）
│   ├─ 422 → InvalidInput（表单验证失败，框架行为未实测；显示 message；不重试）
│   ├─ 429 →
│   │   ├─ login 接口 → Locked（一律，状态码判定；不重试；保留凭据）
│   │   └─ 其他接口 → RateLimited（GET 退避 3 次）
│   ├─ 500 →
│   │   ├─ message 含「邮箱或密码错误」/Incorrect email or password
│   │   │   → InvalidCredentials（不重试；静默场景清密码）
│   │   └─ 其他 → Server（GET 退避 3 次；login 不重试；显示原文）
│   ├─ 502/504 → Server（GET 退避 3 次；login 不重试）
│   └─ 其他 → Server（显示状态码+原文兜底）
├─ 响应解密失败（x-encrypt-response 但 AES 解密抛异常）
│   → DecryptError（密钥不匹配或响应损坏；不重登）
└─ 网络异常/超时 → Network（缓存 DTO；手动重试）
```

- 重试参数（C8）：仅 GET 幂等；间隔 1s/2s/4s；单请求总超时 30s；login 永不重试。
- 消息匹配不区分大小写包含；中文关键词从 zh-CN.json 核实；英文兜底。

## 4. 门禁（v4：离线自动化 + 人工实机分离，审查 E4）

### 4A. 离线自动化门禁（阻断，可复现，CI 全绿）

| 步 | 内容 | 门禁 |
|---|---|---|
| 1 | AppConfig + PanelCrypto + PanelClient | fixture 驱动：guest/config 解密；错误决策树全分支单测（含 422/401/404/405/非JSON/解密失败） |
| 2 | SecretStore | 真实凭据库写→读→删往返（本机 CI runner 可跑）；二次加密验证 |
| 3 | AuthService + SessionCoordinator | fixture 驱动状态机全迁移表单测；并发 403 单飞单测；配额单测 |
| 4 | LoginPage + AccountViewModel | UI 冒烟（占位密钥构建）；断网路径 fixture |
| 5 | MainWindow 导航 + 管道名 | UIA 两页切换；--pipe 参数消费单测；代理页连通回归（本机内核） |
| 6 | 凭据审计 + 脱敏扫描 | Views/ViewModels 零凭据引用；git 暂存零敏感命中；fixture 无真实凭据 |

**fixture 来源**：14 项实测的脱敏响应录制入库（evidence/g2a/fixtures/，
去除 email/uuid/token/subscribe_url/auth_data 真实值，替换为测试占位）。

### 4B. 人工实机验收（记录，不阻断）

- 真密钥构建 → 实机 login→info 200→退出登录→本地凭据清空（复刻 P2/P4）。
  注：v4 原含 logout→旧 JWT 403（P5/P6），2026-11-14 已实测通过并留档；
  2026-11-15 起客户端不再调用 logout 接口，该步不再属于客户端验收。
- 错密码实机仅 1 次；锁定/封禁不实机触发。
- **测试账号审查期间已消耗 5 次错密码，可能锁定 60 分钟——遇 429 属预期，
  等待解锁，不得连续试错**。
- 验收结果记录到 evidence/g2a/acceptance.md（日期/账号状态/结果）。

## 5. 明确不做

订阅同步/注入（G2b）；商店（G2c）；注册/忘记密码（系统浏览器）；
recaptcha（is_recaptcha=0 实测）；改密（G2b）；GUI 拉起内核（G2b）；
**站点基址编辑（v4 移除，编译期固定）**。

## 6. 风险

| 风险 | 缓解 |
|---|---|
| 静默重登消耗错误计数→锁定 | 单飞+会话配额 1 次+InvalidCredentials 清密码 |
| 并发 403 重复 login | SemaphoreSlim(1,1) 单飞（B4） |
| 封禁账号反复重登 | Banned 不重登 |
| 消息语言不可控 | login 429 一律 Locked；双语关键词+原文兜底 |
| **站点基址劫持→凭据泄露** | **编译期固定基址，移除编辑（C2）** |
| 密钥不匹配（403 解密失败） | DecryptError 单独分类，不盲目重登 |
| 密钥文件缺失/入库 | BeforeBuild 硬失败 + gitignore 规则（C1） |
| CI 干净构建失败 | 占位密钥 + fixture 测试（E3） |
| 同用户进程读凭据 | 二次加密提高门槛；平台边界注明（C4/C5，P2） |
| C# 字符串内存残留 | 不声称完全消除；SecureString 不适用 WinUI PasswordBox（注明） |
| 服务端会话残留（登出不吊销） | 有意取舍：日常登出仅清本地；JWT 24h 自然过期，全设备吊销留作账号安全功能 |
| 多实例凭据竞争 | Mutex 单实例（D10） |
| 管道名/配置漂移 | AppConfig 统一 + --pipe 消费 + 安装器同步（B1/B2/E6） |
| 卸载残留凭据 | installer.nsi 卸载段 CredDelete（C6） |

## 7. 验收标准（v4 新增，审查 A1，与 §4 门禁对应）

| # | 可测断言 | 门禁 |
|---|---|---|
| V1 | 干净 checkout + 占位密钥 → dotnet build 成功 | 4A-1 |
| V1b | 缺密钥文件 → 构建失败且提示放置路径 | 4A-1 |
| V2 | fixture 全分支错误分类正确（含 422/401/404/405/非JSON/解密失败） | 4A-1 |
| V3 | 凭据写→读→删往返一致；blob 非明文 | 4A-2 |
| V4 | 状态机全迁移表覆盖；并发 403 仅 1 次 login；配额 1 次 | 4A-3 |
| V5 | RememberMe=关：退出进程后凭据库无记录；进程内静默重登可用 | 4A-3 |
| V6 | --pipe 参数覆盖默认管道名 | 4A-5 |
| V7 | 纯 QQ 式：未登录只见登录小窗（无代理/托盘）；登录后单主窗口+单托盘；登出回登录框 | 4A-5 |
| V8 | AccountView 仅含白名单字段；Views/ViewModels 零凭据引用 | 4A-6 |
| V9 | 实机 login→info 200→退出登录→凭据库无记录（不调服务端 logout） | 4B |
| V10 | 实机错密码 1 次→InvalidCredentials 分类正确且不重试 | 4B |
| V11 | 登录耗时 < 5s（正常网络）；超时 30s 触发 Network | 4B |
| V12 | 卸载后凭据库无 McloudClient:Panel 条目 | 4B |

## 8. 证据入库（v4 新增，审查 E5）

```
evidence/g2a/
├─ probe/                        g2a-probe 脚本（脱敏：凭据路径引用保留，值不入库）
├─ fixtures/                     14 项实测脱敏响应（JSON，真实值→占位）
│   ├─ login-success.json          data 字段结构（auth_data→"TEST_JWT"）
│   ├─ login-wrong-password.json   500 中文消息
│   ├─ info-success.json           20 字段（email/uuid→占位）
│   ├─ subscribe-success.json      14 字段（subscribe_url/token→占位）
│   ├─ logout-success.json / 403-expired.json / 403-banned.json
│   ├─ 429-locked.json / 404-checklogin.json / 405-logout-get.json
│   └─ guest-config.json
├─ source-excerpts.md            中间件白名单/genPathnameMap/removeHeaders +
│                                AuthenticatesRole/AuthService/UserController 关键摘录
└─ acceptance.md                 人工实机验收记录（4B）
```

§0 每节已标注证据编号（T*/P*），对应 fixtures 与 probe 脚本。

## 9. 变更记录

- v1：文档照搬（废弃）。v2/v2.1：审查修正 10 处。v3：实测重写（14 项）。
- v3.1：三轮自审（语言包核实/content-language 证伪/全设备吊销/不互踢）。
- **v4：采纳外部审查 40 项**（38 直接采纳 + C4 降级 P2 + D3 标注未实测）。
  关键修订：管道名 mcloud-client（B1）；静默重登单飞+配额+RememberMe 语义修正
  （A3/B4）；站点基址编译期固定（C2）；gitignore+CI 占位密钥（C1/E3）；
  SessionCoordinator+状态迁移表（A2/B5/D1）；错误决策树全分支（B9/D3/D4/D8）；
  二次加密+卸载清理（C5/C6）；敏感字段白名单（A7）；门禁离线/实机分离（E4）；
  证据入库（E5）；验收标准表（A1）；--pipe 消费+单实例+配置统一（B2/D10/E6）；
  未登录代理解耦（E7）；上游文档同步（E1/E2）。
- **v5（2026-11-15，实施后修订）**：① 纯 QQ 式两段窗口（用户裁决）——
  启动=登录小窗、未登录不可用代理、登录后单主窗口+单托盘（幂等判重修复
  Activated 多次触发导致的双窗口/双托盘）、登出回登录框；**E7 解耦作废**，
  V7 改写。② 登出仅清本地（用户裁决）——删除 POST /user/logout 调用与
  「清除已保存凭据」冗余按钮，按钮改「退出登录」；V9/4B/迁移表/风险表同步。
  提交：583c9fb（QQ 式+判重）、221725b（本地登出）；48 测试全绿。