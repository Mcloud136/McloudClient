# G2a 4B 人工实机验收记录

- 日期: 2026-11-15 03:40:53 +08:00
- 账号: w***@qq.com（测试账号）
- 构建: Debug（真实密钥嵌入，IV 修复后）
- 代码: AuthService/PanelClient/SecretStore 真实 GUI 源码

| 项 | 结果 | 详情 |
|---|---|---|
| V9-login | PASS | 登录成功 2979ms；w***@qq.com 余额0 流量121681/5368709120 |
| V11-latency | PASS | 登录耗时 2979ms (<5000ms) |
| V9-verify | PASS | VerifyAsync(=GET /user/info) 200；到期=永不过期 |
| V9-logout-revoke | PASS | 登出后 session 已清，VerifyAsync 抛 Expired（符合预期） |
| V10 | PASS | 分类=InvalidCredentials（期望 InvalidCredentials）耗时876ms 消息=邮箱或密码错误 |
| V12 | PASS | SecretStore.Exists()=False（期望 False） |

总计: 6/6
## UI 实机登录冒烟（补充，2026-11-15）

- 方式：真实 GUI 进程 + UIA 注入凭据 + 点登录按钮
- 结果：**PASS**——登录后自动切换 AccountPage，显示：
  - w***@qq.com（掩码）/ 兰蔻小黑瓶试用装 / 余额 0.00 元 / 永不过期
  - 流量 118.83 KB / 5.00 GB / 上次更新时间戳
- 登出按钮点击成功，进程清理
- 期间修复 2 个真实 bug：
  1. PanelClient body 加密 IV 与 x-salt 不一致（中间件解密必败）→ 统一 IV
  2. 登录成功后 LoginPage 不自动切 AccountPage → StateChanged 驱动导航
  3. UIA SetValue 不触发 PasswordChanged → PreLoginSync 回调（兼容自动化）
