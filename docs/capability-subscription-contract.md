# 自研客户端私有订阅能力字段契约

## 传输

- 请求头：`X-Mcloud-Client: McloudClient`
- 响应：`Cache-Control: no-store`
- 仅认证后的自研客户端订阅返回能力秘密。
- 通用 ClashMeta/Singbox 订阅不得包含能力秘密。

## 字段位置

能力元数据与秘密放在每个 VLESS 代理的 `capability` 字段中；不得使用与代理无关联的顶层列表。

```yaml
proxies:
  - name: HK-1
    type: vless
    server: hk1.example.com
    port: 443
    uuid: <USER_UUID>
    network: ws
    tls: true
    servername: hk1.example.com
    ws-opts:
      path: /cdn-api
      headers:
        Host: hk1.example.com
    capability:
      mode: required
      header: X-Wxmuma-Capability
      kid: k2026-01
      secret: BASE64URL_32_BYTE_SECRET
      secret_ref: node-10
      node_id: 10
      ttl_sec: 300
      skew_sec: 120
```

## 语义

- `node_id` 是实际运行 v2node-rust 的父/主节点 ID，不是优选子节点 ID。
- 同一主节点的所有优选子节点共享 `secret_ref`、`kid`、`secret` 与 `node_id`。
- `secret` 只存在于私有订阅响应和客户端受保护存储中。
- `managed-profile.json` 只保存 `secret_ref` 与非秘密元数据。
- 内核通过独立 IPC 接收秘密，仅驻留内存。

## 兼容

- 旧版自研客户端忽略未知 `capability` 字段。
- 通用第三方客户端不得收到该字段。
- 缺少 `secret` 的 required 配置必须失败关闭。
