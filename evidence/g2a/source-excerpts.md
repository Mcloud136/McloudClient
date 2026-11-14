# G2a 源码证据摘录（审查 E5）

> 来源：生产面板 PHP 源码 + 中间件 bundle（只读核实，2026-11-15）。
> 不含内网拓扑/主机别名/真实凭据。

## 中间件白名单机制（airbuddy-security dist/index.js）

```js
// genPathnameMap：只为白名单路径预计算 SHA-1 哈希映射
async function genPathnameMap() {
  const results = await Promise.all(originalPathnameList.map(async (pathname) => {
    return [pathname, await crypto.subtle.digest("SHA-1", encoder.encode(`${pathname}#${password}`))];
  }));
  return results.reduce((acc, [pathname, hash]) => {
    acc[`/${Buffer.from(hash).toString("hex")}`] = pathname;
    return acc;
  }, {});
}
// parsePathname：白名单外路径哈希无法还原 → 原样转发 → 后端 404
function parsePathname(path) {
  const url = new URL(path, domain);
  return pathnameMap[url.pathname] || path;
}
```

白名单 37 条（含 login/info/getSubscribe/logout/guest-config；**不含 checkLogin**）。
`/passport/auth/check` 在白名单但后端无此路由 → 404。

## 转发头处理

```js
// 请求：剥离 x-salt/x-origin-content-type/host 等；Authorization 透传
const removeHeaders = ["x-salt","content-length","x-origin-content-type","host",...];
// 响应：omitHeaders 不含 subscription-userinfo（自定义头透传）
const omitHeaders = ["vary","transfer-encoding","content-length","content-encoding","set-cookie"];
```

## 错误语义（AuthController.php / AuthenticatesRole.php）

```php
// 密码错误：500（非 401）
abort(500, __('Incorrect email or password'));
// 锁定：429，5 次/60 分钟（v2board.php password_limit_count/expire）
abort(429, __('There are too many password errors, please try again after :minute minutes.', [...]));
// 鉴权失败：403
abort(403, '未登录或登陆已过期');
abort(403, '账号已被封禁');
```

## 会话语义（AuthService.php）

```php
private const USER_AUTH_TTL = 86400;      // 24h
private const ADMIN_AUTH_TTL = 1800;      // 30min
private const JWT_USER_CACHE_TTL = 900;   // 15min 校验缓存
// login：addSession（不互踢，多端共存）
// logout：removeAllSession → clearUserSessions(userId)（全设备吊销）
```

## 语言包（zh-CN.json）

```json
"Incorrect email or password": "邮箱或密码错误",
"There are too many password errors, please try again after :minute minutes.": "密码错误次数过多，请 :minute 分钟后再试"
```

## content-language 实测结论

直连后端/容器内 fetch：en-US 生效。经中间件完整链路：不生效（两次实测仍中文）。
→ 客户端不能强制消息语言，分类用状态码+双语关键词。