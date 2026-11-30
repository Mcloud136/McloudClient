//! Clash 风格 profile（JSON）模型。
//!
//! Clash YAML 由 `script/clash2profile.py` 转成等价 JSON 后由本模块解析；
//! Rust 侧不引入 YAML 依赖（构建环境 crates.io 不可达）。

use std::{
    collections::{HashMap, HashSet},
    hash::{Hash, Hasher},
};

use serde::{Deserialize, Serialize};

/// 顶层 profile：代理、策略组、规则。
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
pub struct Profile {
    #[serde(default)]
    pub proxies: Vec<Proxy>,
    #[serde(rename = "proxy-groups", default)]
    pub proxy_groups: Vec<ProxyGroup>,
    #[serde(rename = "rule-providers", default)]
    pub rule_providers: HashMap<String, RuleProvider>,
    #[serde(default)]
    pub rules: Vec<String>,
}

/// 规则集（Clash `rule-providers` 的本地化形态）。
///
/// 上游的 `type: http` 由 `script/clash2profile.py` 预先下载并转换成
/// 纯文本规则文件，Rust 侧只读本地文件（构建环境无法稳定访问外网）。
#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct RuleProvider {
    /// 规则集类型：`domain` / `ipcidr` / `classical`。
    pub behavior: String,
    /// 本地规则文件路径。
    pub path: String,
}

/// 能力令牌模式。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum CapabilityMode {
    /// 不附带能力令牌，保持旧行为。
    #[default]
    Off,
    /// 有已注入秘密时附带，否则保持旧客户端行为。
    Optional,
    /// 必须附带有效令牌；缺少秘密时失败关闭。
    Required,
}

/// 非秘密 capability 元数据；秘密通过独立 IPC 按 `secret_ref` 注入。
#[derive(Debug, Clone, PartialEq, Eq, Deserialize, Serialize)]
pub struct CapabilityMetadata {
    #[serde(default)]
    pub mode: CapabilityMode,
    #[serde(default = "default_capability_header")]
    pub header: String,
    #[serde(default)]
    pub kid: String,
    #[serde(default = "default_capability_ttl", alias = "max_ttl_sec")]
    pub ttl_sec: u64,
    #[serde(default = "default_capability_skew", alias = "clock_skew_sec")]
    pub skew_sec: u64,
    #[serde(default)]
    pub node_id: u32,
    /// 指向 GUI 受保护存储中的秘密；本身不是秘密。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub secret_ref: Option<String>,
}

impl Default for CapabilityMetadata {
    fn default() -> Self {
        Self {
            mode: CapabilityMode::default(),
            header: default_capability_header(),
            kid: String::new(),
            ttl_sec: default_capability_ttl(),
            skew_sec: default_capability_skew(),
            node_id: 0,
            secret_ref: None,
        }
    }
}

impl CapabilityMetadata {
    /// 校验非秘密元数据；header 不得覆盖 WebSocket 协议字段。
    ///
    /// # Errors
    ///
    /// 字段长度、header 语法或保留 header 名称非法时返回错误。
    pub fn validate(&self) -> std::result::Result<(), crate::capability::CapabilityError> {
        use crate::capability::CapabilityError;

        if (self.mode != CapabilityMode::Off && self.kid.is_empty())
            || self.kid.len() > 64
            || self
                .kid
                .bytes()
                .any(|byte| matches!(byte, b'\r' | b'\n' | 0))
            || self.ttl_sec == 0
            || self.ttl_sec > 3_600
            || self.skew_sec > 3_600
        {
            return Err(CapabilityError::InvalidMetadata);
        }
        if self.header.is_empty()
            || self.header.len() > 64
            || !self
                .header
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || b"!#$%&'*+-.^_`|~".contains(&byte))
            || [
                "host",
                "connection",
                "upgrade",
                "sec-websocket-key",
                "sec-websocket-version",
                "sec-websocket-protocol",
                "content-length",
                "transfer-encoding",
            ]
            .iter()
            .any(|reserved| self.header.eq_ignore_ascii_case(reserved))
        {
            return Err(CapabilityError::InvalidHeader);
        }
        if let Some(secret_ref) = &self.secret_ref
            && (secret_ref.is_empty()
                || secret_ref.len() > 128
                || !secret_ref.bytes().all(|byte| {
                    byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.' | b':')
                }))
        {
            return Err(CapabilityError::InvalidSecretRef);
        }
        Ok(())
    }
}

fn default_capability_header() -> String {
    "X-Wxmuma-Capability".to_owned()
}

fn default_capability_ttl() -> u64 {
    300
}

fn default_capability_skew() -> u64 {
    120
}

/// 单个出站（当前仅支持 VLESS + WS + TLS）。
#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct Proxy {
    pub name: String,
    #[serde(rename = "type")]
    pub kind: String,
    pub server: String,
    pub port: u16,
    #[serde(default)]
    pub uuid: String,
    #[serde(default)]
    pub network: String,
    #[serde(default)]
    pub tls: bool,
    #[serde(default)]
    pub servername: Option<String>,
    #[serde(default)]
    pub encryption: Option<String>,
    #[serde(rename = "ws-opts", default)]
    pub ws_opts: Option<WsOpts>,
    #[serde(rename = "ech-opts", default)]
    pub ech_opts: Option<EchOpts>,
    /// TLS ALPN；缺省仅协商 HTTP/1.1。
    #[serde(default)]
    pub alpn: Vec<String>,
    /// 无 ALPN 协商结果时是否拒绝连接；生产端点默认允许以兼容旧入口。
    #[serde(rename = "require-alpn", default)]
    pub require_alpn: bool,
    /// RFC 8305 Happy Eyeballs 可调参数；缺省使用 RFC 起点。
    #[serde(rename = "happy-eyeballs", default)]
    pub happy_eyeballs: Option<HappyEyeballsOptions>,
    /// 非秘密 HTTP 头白名单策略。
    #[serde(rename = "http-headers", default)]
    pub http_headers: HttpHeaders,
    /// 自研客户端私有 capability 元数据；绝不包含秘密。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub capability: Option<CapabilityMetadata>,
    #[serde(rename = "skip-cert-verify", default)]
    pub skip_cert_verify: bool,
}

/// ECH 策略。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum EchMode {
    #[default]
    Off,
    Auto,
    Strict,
}

/// ECH（Encrypted Client Hello）配置，防止 TLS SNI 明文泄露。
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
pub struct EchOpts {
    /// 兼容旧订阅；未提供 `mode` 时据此选择 auto/off。
    #[serde(default)]
    pub enable: bool,
    /// 显式策略，优先于 `enable`。
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub mode: Option<EchMode>,
    /// DoH 查询目标（如 `cloudflare-ech.com`），缺省用 servername。
    #[serde(rename = "query-server-name", default)]
    pub query_server_name: Option<String>,
}

impl EchOpts {
    /// 返回实际生效的策略。
    #[must_use]
    pub fn effective_mode(&self) -> EchMode {
        self.mode.unwrap_or(if self.enable {
            EchMode::Auto
        } else {
            EchMode::Off
        })
    }
}

/// 允许的自定义 HTTP 头；`None` 表示省略。默认只发送真实产品 UA。
#[derive(Debug, Clone, PartialEq, Eq, Deserialize, Serialize)]
pub struct HttpHeaders {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub user_agent: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub origin: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub accept_language: Option<String>,
}

impl Default for HttpHeaders {
    fn default() -> Self {
        Self {
            user_agent: Some(default_user_agent()),
            origin: None,
            accept_language: None,
        }
    }
}

fn default_user_agent() -> String {
    format!("McloudClient/{}", env!("CARGO_PKG_VERSION"))
}

/// Happy Eyeballs 覆盖值；单位均为毫秒。
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
pub struct HappyEyeballsOptions {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub resolution_delay_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub attempt_delay_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub minimum_attempt_delay_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub maximum_attempt_delay_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub first_address_family_count: Option<usize>,
}

/// WebSocket 传输参数。
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
pub struct WsOpts {
    #[serde(default)]
    pub path: String,
    #[serde(default)]
    pub headers: HashMap<String, String>,
}

/// 策略组。
#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct ProxyGroup {
    pub name: String,
    #[serde(rename = "type")]
    pub kind: String,
    #[serde(default)]
    pub proxies: Vec<String>,
    /// 健康检查地址（`url-test` / `fallback` 使用；支持 `http://` 与 `https://`）。
    #[serde(default)]
    pub url: Option<String>,
    /// 健康检查间隔（秒），缺省 300。
    #[serde(default)]
    pub interval: Option<u64>,
    /// `url-test` 的容差（毫秒）：新节点需优于当前最优该值才切换，避免抖动。
    #[serde(default)]
    pub tolerance: Option<u64>,
}

/// 健康检查任务规格（由 profile 派生，交给 `health` 模块执行）。
#[derive(Debug, Clone)]
pub struct HealthSpec {
    /// 策略组名。
    pub group: String,
    /// 组类型：`url-test` / `fallback`。
    pub kind: String,
    /// 探测地址。
    pub url: String,
    /// 探测间隔。
    pub interval: std::time::Duration,
    /// 容差（毫秒）。
    pub tolerance: u64,
    /// 组成员（已递归展开为真实代理）。
    pub members: Vec<Proxy>,
}

impl Proxy {
    /// 校验传输策略；白名单外、协议占用头和注入字符均在加载配置时拒绝。
    ///
    /// # Errors
    ///
    /// ALPN、HTTP 头或 ECH 查询名非法时返回错误。
    pub fn validate(&self) -> anyhow::Result<()> {
        if self.alpn.is_empty() {
            // 缺省值由访问器提供。
        } else if !self.tls
            || self.alpn.iter().any(|protocol| protocol != "http/1.1")
            || self.alpn.iter().collect::<HashSet<_>>().len() != self.alpn.len()
        {
            anyhow::bail!("proxy {} has unsupported ALPN policy", self.name);
        }
        let mut seen = HashSet::new();
        for (name, value) in self.ws_headers() {
            let lower = name.to_ascii_lowercase();
            if !seen.insert(lower.clone()) {
                anyhow::bail!("proxy {} has duplicate HTTP header", self.name);
            }
            if lower != "host"
                && !matches!(lower.as_str(), "user-agent" | "origin" | "accept-language")
            {
                anyhow::bail!("proxy {} has disallowed HTTP header", self.name);
            }
            validate_http_header(name, value)?;
        }
        for value in [
            &self.http_headers.user_agent,
            &self.http_headers.origin,
            &self.http_headers.accept_language,
        ]
        .into_iter()
        .flatten()
        {
            validate_http_header("value", value)?;
        }
        if let Some(opts) = &self.ech_opts
            && let Some(query) = &opts.query_server_name
        {
            validate_http_header("query-server-name", query)?;
        }
        self.happy_eyeballs_config()?;
        Ok(())
    }

    /// 构造经验证的 Happy Eyeballs 参数。
    ///
    /// # Errors
    ///
    /// 延迟边界或地址族数量非法时返回错误。
    pub fn happy_eyeballs_config(&self) -> anyhow::Result<crate::network::HappyEyeballsConfig> {
        use std::time::Duration;
        let mut config = crate::network::HappyEyeballsConfig::default();
        if let Some(options) = &self.happy_eyeballs {
            if let Some(value) = options.resolution_delay_ms {
                config.resolution_delay = Duration::from_millis(value);
            }
            if let Some(value) = options.attempt_delay_ms {
                config.attempt_delay = Duration::from_millis(value);
            }
            if let Some(value) = options.minimum_attempt_delay_ms {
                config.minimum_attempt_delay = Duration::from_millis(value);
            }
            if let Some(value) = options.maximum_attempt_delay_ms {
                config.maximum_attempt_delay = Duration::from_millis(value);
            }
            if let Some(value) = options.first_address_family_count {
                config.first_address_family_count = value;
            }
        }
        if config.first_address_family_count == 0
            || config.first_address_family_count > 16
            || config.minimum_attempt_delay > config.maximum_attempt_delay
        {
            anyhow::bail!("proxy {} has invalid happy-eyeballs policy", self.name);
        }
        Ok(config)
    }

    /// 生效 ALPN；当前 WS 适配器只支持 HTTP/1.1。
    #[must_use]
    pub fn alpn_protocols(&self) -> Vec<Vec<u8>> {
        if self.alpn.is_empty() {
            vec![b"http/1.1".to_vec()]
        } else {
            self.alpn
                .iter()
                .map(|value| value.as_bytes().to_vec())
                .collect()
        }
    }

    /// WS 头迭代器；Host 用于协议构造，其余三类必须命中白名单。
    pub fn ws_headers(&self) -> impl Iterator<Item = (&String, &String)> {
        self.ws_opts.iter().flat_map(|opts| opts.headers.iter())
    }

    /// 稳定的内部节点 ID；仅由服务地址计算，不暴露域名或用户可读名称。
    #[must_use]
    pub fn node_key(&self) -> u64 {
        let mut hasher = std::collections::hash_map::DefaultHasher::new();
        self.server.to_ascii_lowercase().hash(&mut hasher);
        self.port.hash(&mut hasher);
        hasher.finish()
    }

    /// 返回生效的白名单头（真实 UA、可选 Origin、可选 Accept-Language）。
    #[must_use]
    pub fn effective_http_headers(&self) -> Vec<(&'static str, String)> {
        let mut headers = Vec::new();
        if let Some(value) = &self.http_headers.user_agent {
            headers.push(("user-agent", value.clone()));
        }
        if let Some(value) = &self.http_headers.origin {
            headers.push(("origin", value.clone()));
        }
        if let Some(value) = &self.http_headers.accept_language {
            headers.push(("accept-language", value.clone()));
        }
        headers
    }

    /// WS 请求路径，缺省 `/`。
    #[must_use]
    pub fn ws_path(&self) -> &str {
        match &self.ws_opts {
            Some(opts) if !opts.path.is_empty() => &opts.path,
            _ => "/",
        }
    }

    /// WS Host 头：`ws-opts.headers.Host` 优先，其次 `servername`，最后 `server`。
    #[must_use]
    pub fn ws_host(&self) -> String {
        if let Some(opts) = &self.ws_opts
            && let Some(host) = opts
                .headers
                .get("Host")
                .or_else(|| opts.headers.get("host"))
        {
            return host.clone();
        }
        self.servername
            .clone()
            .unwrap_or_else(|| self.server.clone())
    }
}

fn validate_http_header(name: &str, value: &str) -> anyhow::Result<()> {
    if name.is_empty()
        || !name
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || b"!#$%&'*+-.^_`|~".contains(&byte))
        || value.bytes().any(|byte| {
            matches!(byte, b'\r' | b'\n' | 0) || (byte < 0x20 && byte != b'\t') || byte == 0x7f
        })
    {
        anyhow::bail!("invalid HTTP header name or value");
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_minimal_profile() {
        let json = r#"{
            "proxies": [{
                "name": "hk2", "type": "vless", "server": "hk2.example.com", "port": 443,
                "uuid": "11111111-1111-1111-1111-111111111111", "network": "ws", "tls": true,
                "servername": "hk2.example.com",
                "ws-opts": {"path": "/cdn-api", "headers": {"Host": "hk2.example.com"}}
            }],
            "proxy-groups": [{"name": "proxy", "type": "select", "proxies": ["hk2"]}],
            "rules": ["DOMAIN-SUFFIX,example.com,proxy", "MATCH,proxy"]
        }"#;
        let profile: Profile = serde_json::from_str(json).unwrap();
        assert_eq!(profile.proxies.len(), 1);
        assert_eq!(profile.proxies[0].ws_path(), "/cdn-api");
        assert_eq!(profile.proxies[0].ws_host(), "hk2.example.com");
        assert_eq!(profile.proxy_groups.len(), 1);
        assert_eq!(profile.rules.len(), 2);
    }

    #[test]
    fn capability_metadata_roundtrips_but_secret_field_is_dropped() {
        let secret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
        let json = format!(
            r#"{{
                "name":"hk2","type":"vless","server":"hk2.example.com","port":443,
                "uuid":"11111111-1111-1111-1111-111111111111","network":"ws","tls":true,
                "capability":{{
                    "mode":"required","header":"X-Wxmuma-Capability","kid":"k2026-01",
                    "ttl_sec":300,"skew_sec":120,"node_id":10,"secret_ref":"node-10",
                    "secret":"{secret}"
                }}
            }}"#
        );
        let proxy: Proxy = serde_json::from_str(&json).expect("parse proxy");
        let encoded = serde_json::to_string(&proxy).expect("serialize proxy");
        let debug = format!("{proxy:?}");
        assert!(encoded.contains("node-10"));
        assert!(encoded.contains("required"));
        assert!(!encoded.contains(secret));
        assert!(!debug.contains(secret));
        assert!(!encoded.contains("\"secret\""));
    }
}
