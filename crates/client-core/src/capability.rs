//! WebSocket Upgrade capability token v1 的客户端生成与校验。
//!
//! 协议字段顺序与 ADR-capability-token.md 一致。秘密只存在于
//! [`CapabilitySecrets`] 的原子内存快照中，不进入 [`crate::profile::Profile`]。

use std::{
    collections::HashMap,
    sync::Arc,
    time::{SystemTime, UNIX_EPOCH},
};

use arc_swap::ArcSwap;
use base64::{
    Engine as _, engine::general_purpose::STANDARD, engine::general_purpose::URL_SAFE_NO_PAD,
};
use ring::{
    hmac,
    rand::{SecureRandom, SystemRandom},
};
use serde::Deserialize;
use zeroize::ZeroizeOnDrop;

use crate::profile::CapabilityMetadata;

const VERSION: u8 = 1;
const DOMAIN_SEPARATOR: &[u8] = b"wxmuma-capability/v1\0";
const SECRET_LEN: usize = 32;
const NONCE_LEN: usize = 16;
const MAX_TTL_SEC: i64 = 3_600;
const MAX_SECRETS: usize = 256;

/// 能力令牌生成/校验错误；消息不得包含秘密或完整令牌。
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
pub enum CapabilityError {
    #[error("invalid capability metadata")]
    InvalidMetadata,
    #[error("invalid capability header name")]
    InvalidHeader,
    #[error("invalid capability kid")]
    InvalidKid,
    #[error("invalid capability secret")]
    InvalidSecret,
    #[error("invalid normalized host")]
    InvalidHost,
    #[error("invalid request target")]
    InvalidRequestTarget,
    #[error("invalid websocket key")]
    InvalidWebSocketKey,
    #[error("invalid token payload")]
    InvalidPayload,
    #[error("invalid token mac")]
    InvalidMac,
    #[error("capability token binding mismatch")]
    BindingMismatch,
    #[error("capability token outside time window")]
    OutsideTimeWindow,
    #[error("required capability secret is not injected")]
    MissingSecret,
    #[error("random generation failed")]
    Randomness,
    #[error("system clock is before unix epoch")]
    Clock,
    #[error("too many capability secrets")]
    TooManySecrets,
    #[error("duplicate capability secret_ref")]
    DuplicateSecretRef,
    #[error("invalid secret_ref")]
    InvalidSecretRef,
}

/// IPC 注入项。故意不实现 `Debug` / `Serialize`，避免意外输出秘密。
#[derive(Deserialize)]
pub struct CapabilitySecretInput {
    pub secret_ref: String,
    pub kid: String,
    pub secret: String,
}

/// 单节点 HMAC 秘密。Drop 时清零字节；调试输出只显示非秘密 `kid`。
#[derive(ZeroizeOnDrop)]
pub struct CapabilitySecret {
    kid: String,
    bytes: [u8; SECRET_LEN],
}

impl std::fmt::Debug for CapabilitySecret {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter
            .debug_struct("CapabilitySecret")
            .field("kid", &self.kid)
            .field("secret", &"[REDACTED]")
            .finish()
    }
}

impl CapabilitySecret {
    fn from_base64url(kid: &str, encoded: &str) -> Result<Self, CapabilityError> {
        validate_kid(kid)?;
        let bytes = URL_SAFE_NO_PAD
            .decode(encoded)
            .map_err(|_| CapabilityError::InvalidSecret)?;
        let bytes: [u8; SECRET_LEN] = bytes
            .try_into()
            .map_err(|_| CapabilityError::InvalidSecret)?;
        Ok(Self {
            kid: kid.to_owned(),
            bytes,
        })
    }

    #[must_use]
    pub fn kid(&self) -> &str {
        &self.kid
    }
}

/// 按 `secret_ref` 索引的内存秘密快照；替换是原子操作。
#[derive(Clone, Default)]
pub struct CapabilitySecrets {
    inner: Arc<ArcSwap<HashMap<String, Arc<CapabilitySecret>>>>,
}

impl CapabilitySecrets {
    /// 用一批 IPC 注入项完整替换当前快照；任一项非法时保留旧快照。
    ///
    /// # Errors
    ///
    /// 数量、引用、kid 或秘密格式非法时返回错误。
    pub fn replace(&self, inputs: Vec<CapabilitySecretInput>) -> Result<usize, CapabilityError> {
        if inputs.len() > MAX_SECRETS {
            return Err(CapabilityError::TooManySecrets);
        }
        let mut next = HashMap::with_capacity(inputs.len());
        for input in inputs {
            validate_secret_ref(&input.secret_ref)?;
            if next.contains_key(&input.secret_ref) {
                return Err(CapabilityError::DuplicateSecretRef);
            }
            let secret = CapabilitySecret::from_base64url(&input.kid, &input.secret)?;
            next.insert(input.secret_ref, Arc::new(secret));
        }
        let count = next.len();
        self.inner.store(Arc::new(next));
        Ok(count)
    }

    /// 查找秘密；返回 `Arc` 以避免复制 HMAC 密钥字节。
    #[must_use]
    pub fn get(&self, secret_ref: &str) -> Option<Arc<CapabilitySecret>> {
        self.inner.load().get(secret_ref).cloned()
    }

    /// 当前快照中的秘密数量。
    #[must_use]
    pub fn len(&self) -> usize {
        self.inner.load().len()
    }

    /// 当前快照是否为空。
    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }
}

/// 解析节点元数据并选择本次握手是否附带令牌。
///
/// - `off`：永远不附带；
/// - `optional`：有引用且已注入时附带，否则保持旧客户端行为；
/// - `required`：缺少元数据引用或秘密时失败关闭。
///
/// # Errors
///
/// `required` 模式缺少秘密时返回 [`CapabilityError::MissingSecret`]。
pub fn secret_for_proxy(
    metadata: Option<&CapabilityMetadata>,
    secrets: &CapabilitySecrets,
) -> Result<Option<Arc<CapabilitySecret>>, CapabilityError> {
    let Some(metadata) = metadata else {
        return Ok(None);
    };
    match metadata.mode {
        crate::profile::CapabilityMode::Off => Ok(None),
        crate::profile::CapabilityMode::Optional => Ok(metadata
            .secret_ref
            .as_deref()
            .and_then(|secret_ref| secrets.get(secret_ref))),
        crate::profile::CapabilityMode::Required => metadata
            .secret_ref
            .as_deref()
            .and_then(|secret_ref| secrets.get(secret_ref))
            .map(Some)
            .ok_or(CapabilityError::MissingSecret),
    }
}

/// 生成 16 字节 CSPRNG 随机数的标准 Base64 WebSocket Key。
///
/// # Errors
///
/// 系统随机数生成失败时返回错误。
pub fn generate_websocket_key() -> Result<String, CapabilityError> {
    let mut bytes = [0u8; 16];
    SystemRandom::new()
        .fill(&mut bytes)
        .map_err(|_| CapabilityError::Randomness)?;
    Ok(STANDARD.encode(bytes))
}

fn generate_nonce() -> Result<[u8; NONCE_LEN], CapabilityError> {
    let mut bytes = [0u8; NONCE_LEN];
    SystemRandom::new()
        .fill(&mut bytes)
        .map_err(|_| CapabilityError::Randomness)?;
    Ok(bytes)
}

pub(crate) fn now_unix() -> Result<i64, CapabilityError> {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| CapabilityError::Clock)?
        .as_secs()
        .try_into()
        .map_err(|_| CapabilityError::Clock)
}

/// 绑定到最终 WebSocket Request 的字段。
#[derive(Clone, Copy)]
pub struct TokenRequest<'a> {
    pub method: &'a str,
    pub scheme: &'a str,
    pub host: &'a str,
    pub raw_request_target: &'a str,
    pub sec_websocket_key: &'a str,
}

/// 为最终 Request 生成 `v1.payload.mac` 令牌。
///
/// # Errors
///
/// 元数据、Host、path 或 WebSocket Key 非法时返回错误。
pub fn generate_token(
    secret: &CapabilitySecret,
    metadata: &CapabilityMetadata,
    request: TokenRequest<'_>,
    now: i64,
) -> Result<String, CapabilityError> {
    let nonce = generate_nonce()?;
    generate_token_with_nonce(secret, metadata, request, now, nonce)
}

fn mac_input(signed: &str) -> Vec<u8> {
    let mut input = Vec::with_capacity(DOMAIN_SEPARATOR.len() + signed.len());
    input.extend_from_slice(DOMAIN_SEPARATOR);
    input.extend_from_slice(signed.as_bytes());
    input
}

fn generate_token_with_nonce(
    secret: &CapabilitySecret,
    metadata: &CapabilityMetadata,
    request: TokenRequest<'_>,
    now: i64,
    nonce: [u8; NONCE_LEN],
) -> Result<String, CapabilityError> {
    metadata.validate()?;
    if secret.kid != metadata.kid {
        return Err(CapabilityError::InvalidKid);
    }
    let normalized_host = normalize_host(request.host)?;
    validate_request_target(request.raw_request_target)?;
    let websocket_key = validate_websocket_key(request.sec_websocket_key)?;
    if request.method != "GET" || request.scheme != "wss" {
        return Err(CapabilityError::BindingMismatch);
    }
    let ttl = i64::try_from(metadata.ttl_sec).map_err(|_| CapabilityError::InvalidMetadata)?;
    let exp = now
        .checked_add(ttl)
        .ok_or(CapabilityError::InvalidMetadata)?;
    if exp <= now || exp - now > MAX_TTL_SEC {
        return Err(CapabilityError::InvalidMetadata);
    }

    let mut payload = Vec::with_capacity(160);
    payload.push(VERSION);
    put_u8_bytes(&mut payload, metadata.kid.as_bytes())?;
    payload.extend_from_slice(&metadata.node_id.to_be_bytes());
    put_u8_bytes(&mut payload, request.method.as_bytes())?;
    put_u8_bytes(&mut payload, request.scheme.as_bytes())?;
    put_u16_bytes(&mut payload, normalized_host.as_bytes())?;
    put_u16_bytes(&mut payload, request.raw_request_target.as_bytes())?;
    put_u8_bytes(&mut payload, &websocket_key)?;
    payload.extend_from_slice(&now.to_be_bytes());
    payload.extend_from_slice(&exp.to_be_bytes());
    put_u8_bytes(&mut payload, &nonce)?;

    let payload_b64 = URL_SAFE_NO_PAD.encode(payload);
    let signed = format!("v1.{payload_b64}");
    let key = hmac::Key::new(hmac::HMAC_SHA256, &secret.bytes);
    let tag = hmac::sign(&key, &mac_input(&signed));
    Ok(format!("{signed}.{}", URL_SAFE_NO_PAD.encode(tag.as_ref())))
}

/// 校验令牌与最终 Request 的绑定、时间窗和 HMAC。
///
/// 该函数不实现服务端 nonce 原子消费，仅用于客户端自测与调用方校验。
///
/// # Errors
///
/// 编码、绑定、时间窗或 MAC 校验失败时返回错误。
pub fn verify_token_binding(
    token: &str,
    secret: &CapabilitySecret,
    metadata: &CapabilityMetadata,
    request: TokenRequest<'_>,
    now: i64,
    skew: i64,
) -> Result<(), CapabilityError> {
    metadata.validate()?;
    let mut parts = token.split('.');
    if parts.next() != Some("v1") {
        return Err(CapabilityError::InvalidPayload);
    }
    let payload_b64 = parts.next().ok_or(CapabilityError::InvalidPayload)?;
    let mac_b64 = parts.next().ok_or(CapabilityError::InvalidPayload)?;
    if parts.next().is_some() {
        return Err(CapabilityError::InvalidPayload);
    }
    let signed = format!("v1.{payload_b64}");
    let key = hmac::Key::new(hmac::HMAC_SHA256, &secret.bytes);
    let mac = URL_SAFE_NO_PAD
        .decode(mac_b64)
        .map_err(|_| CapabilityError::InvalidMac)?;
    hmac::verify(&key, &mac_input(&signed), &mac).map_err(|_| CapabilityError::InvalidMac)?;

    let payload = URL_SAFE_NO_PAD
        .decode(payload_b64)
        .map_err(|_| CapabilityError::InvalidPayload)?;
    let claims = decode_payload(&payload)?;
    if claims.version != VERSION
        || claims.kid != metadata.kid
        || secret.kid != metadata.kid
        || claims.node_id != metadata.node_id
        || claims.method != request.method
        || claims.scheme != request.scheme
        || claims.normalized_host != normalize_host(request.host)?
        || claims.raw_request_target != request.raw_request_target
        || claims.sec_websocket_key != validate_websocket_key(request.sec_websocket_key)?
    {
        return Err(CapabilityError::BindingMismatch);
    }
    validate_request_target(&claims.raw_request_target)?;
    let latest = now
        .checked_add(skew)
        .ok_or(CapabilityError::OutsideTimeWindow)?;
    let earliest = now
        .checked_sub(skew)
        .ok_or(CapabilityError::OutsideTimeWindow)?;
    if claims.iat > latest || claims.exp < earliest {
        return Err(CapabilityError::OutsideTimeWindow);
    }
    if claims.exp <= claims.iat || claims.exp - claims.iat > MAX_TTL_SEC {
        return Err(CapabilityError::OutsideTimeWindow);
    }
    Ok(())
}

struct TokenClaims {
    version: u8,
    kid: String,
    node_id: u32,
    method: String,
    scheme: String,
    normalized_host: String,
    raw_request_target: String,
    sec_websocket_key: Vec<u8>,
    iat: i64,
    exp: i64,
}

fn decode_payload(payload: &[u8]) -> Result<TokenClaims, CapabilityError> {
    let mut reader = PayloadReader { bytes: payload };
    let version = reader.u8()?;
    let kid = reader.string(1)?;
    let node_id = reader.u32()?;
    let method = reader.string(1)?;
    let scheme = reader.string(1)?;
    let normalized_host = reader.string(2)?;
    let raw_request_target = reader.string(2)?;
    let sec_websocket_key = reader.bytes(1)?;
    let iat = reader.i64()?;
    let exp = reader.i64()?;
    let nonce = reader.bytes(1)?;
    if !reader.is_empty() || nonce.len() != NONCE_LEN {
        return Err(CapabilityError::InvalidPayload);
    }
    Ok(TokenClaims {
        version,
        kid,
        node_id,
        method,
        scheme,
        normalized_host,
        raw_request_target,
        sec_websocket_key,
        iat,
        exp,
    })
}

struct PayloadReader<'a> {
    bytes: &'a [u8],
}

impl PayloadReader<'_> {
    fn take(&mut self, len: usize) -> Result<&[u8], CapabilityError> {
        if len > self.bytes.len() {
            return Err(CapabilityError::InvalidPayload);
        }
        let (head, tail) = self.bytes.split_at(len);
        self.bytes = tail;
        Ok(head)
    }

    fn u8(&mut self) -> Result<u8, CapabilityError> {
        Ok(self.take(1)?[0])
    }

    fn u32(&mut self) -> Result<u32, CapabilityError> {
        Ok(u32::from_be_bytes(
            self.take(4)?
                .try_into()
                .map_err(|_| CapabilityError::InvalidPayload)?,
        ))
    }

    fn i64(&mut self) -> Result<i64, CapabilityError> {
        Ok(i64::from_be_bytes(
            self.take(8)?
                .try_into()
                .map_err(|_| CapabilityError::InvalidPayload)?,
        ))
    }

    fn bytes(&mut self, prefix_len: usize) -> Result<Vec<u8>, CapabilityError> {
        let len = match prefix_len {
            1 => usize::from(self.u8()?),
            2 => usize::from(u16::from_be_bytes(
                self.take(2)?
                    .try_into()
                    .map_err(|_| CapabilityError::InvalidPayload)?,
            )),
            _ => return Err(CapabilityError::InvalidPayload),
        };
        Ok(self.take(len)?.to_vec())
    }

    fn string(&mut self, prefix_len: usize) -> Result<String, CapabilityError> {
        String::from_utf8(self.bytes(prefix_len)?).map_err(|_| CapabilityError::InvalidPayload)
    }

    fn is_empty(&self) -> bool {
        self.bytes.is_empty()
    }
}

/// 将 ASCII DNS 名规范化为 ADR v1 接受的形式。
///
/// # Errors
///
/// IP literal、用户信息、非 443 端口、空白或非法 DNS 标签时返回错误。
pub fn normalize_host(host: &str) -> Result<String, CapabilityError> {
    if host.is_empty()
        || host.len() > 253
        || !host.is_ascii()
        || host.chars().any(char::is_whitespace)
        || host.contains([',', '@', '/', '\\', '[', ']'])
    {
        return Err(CapabilityError::InvalidHost);
    }
    let host = if let Some(without_port) = host.strip_suffix(":443") {
        without_port
    } else if host.contains(':') {
        return Err(CapabilityError::InvalidHost);
    } else {
        host
    };
    let host = host.strip_suffix('.').unwrap_or(host);
    if host.is_empty() || host.parse::<std::net::IpAddr>().is_ok() {
        return Err(CapabilityError::InvalidHost);
    }
    for label in host.split('.') {
        if label.is_empty()
            || label.len() > 63
            || label.starts_with('-')
            || label.ends_with('-')
            || !label
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || byte == b'-')
        {
            return Err(CapabilityError::InvalidHost);
        }
    }
    Ok(host.to_ascii_lowercase())
}

fn validate_kid(kid: &str) -> Result<(), CapabilityError> {
    if kid.is_empty() || kid.len() > 64 || kid.bytes().any(|byte| matches!(byte, b'\r' | b'\n' | 0))
    {
        return Err(CapabilityError::InvalidKid);
    }
    Ok(())
}

fn validate_secret_ref(secret_ref: &str) -> Result<(), CapabilityError> {
    if secret_ref.is_empty()
        || secret_ref.len() > 128
        || !secret_ref
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.' | b':'))
    {
        return Err(CapabilityError::InvalidSecretRef);
    }
    Ok(())
}

fn validate_request_target(target: &str) -> Result<(), CapabilityError> {
    if !target.starts_with('/')
        || target.len() > u16::MAX as usize
        || target
            .bytes()
            .any(|byte| byte <= 0x20 || byte == 0x7f || byte == b'#')
    {
        return Err(CapabilityError::InvalidRequestTarget);
    }
    Ok(())
}

fn validate_websocket_key(key: &str) -> Result<Vec<u8>, CapabilityError> {
    let decoded = STANDARD
        .decode(key)
        .map_err(|_| CapabilityError::InvalidWebSocketKey)?;
    if decoded.len() != 16 {
        return Err(CapabilityError::InvalidWebSocketKey);
    }
    Ok(decoded)
}

fn put_u8_bytes(output: &mut Vec<u8>, bytes: &[u8]) -> Result<(), CapabilityError> {
    let len = u8::try_from(bytes.len()).map_err(|_| CapabilityError::InvalidPayload)?;
    output.push(len);
    output.extend_from_slice(bytes);
    Ok(())
}

fn put_u16_bytes(output: &mut Vec<u8>, bytes: &[u8]) -> Result<(), CapabilityError> {
    let len = u16::try_from(bytes.len()).map_err(|_| CapabilityError::InvalidPayload)?;
    output.extend_from_slice(&len.to_be_bytes());
    output.extend_from_slice(bytes);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile::CapabilityMode;

    const SECRET: &str = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
    const KEY: &str = "AAECAwQFBgcICQoLDA0ODw==";
    const PAYLOAD: &str = "AQhrMjAyNi0wMQAAAAoDR0VUA3dzcwAPaGsyLmV4YW1wbGUuY29tAAwvY2RuLWFwaT94PTEQAAECAwQFBgcICQoLDA0ODwAAAABrDMkAAAAAAGsMyiwQ8PHy8_T19vf4-fr7_P3-_w";
    const MAC: &str = "W0UBcECv5kBsONuFMxaNjBGcensSx1ydRsFUCrba578";

    fn metadata() -> CapabilityMetadata {
        CapabilityMetadata {
            mode: CapabilityMode::Required,
            header: "X-Wxmuma-Capability".to_owned(),
            kid: "k2026-01".to_owned(),
            ttl_sec: 300,
            skew_sec: 120,
            node_id: 10,
            secret_ref: Some("node-10".to_owned()),
        }
    }

    fn request() -> TokenRequest<'static> {
        TokenRequest {
            method: "GET",
            scheme: "wss",
            host: "hk2.example.com",
            raw_request_target: "/cdn-api?x=1",
            sec_websocket_key: KEY,
        }
    }

    #[test]
    fn adr_fixed_vector_matches_exactly() {
        let secret = CapabilitySecret::from_base64url("k2026-01", SECRET).expect("secret");
        let token = generate_token_with_nonce(
            &secret,
            &metadata(),
            request(),
            1_796_000_000,
            [
                0xf0, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa, 0xfb, 0xfc, 0xfd,
                0xfe, 0xff,
            ],
        )
        .expect("token");
        assert_eq!(token, format!("v1.{PAYLOAD}.{MAC}"));
    }

    #[test]
    fn generated_token_verifies_against_final_request() {
        let secret = CapabilitySecret::from_base64url("k2026-01", SECRET).expect("secret");
        let token = generate_token(&secret, &metadata(), request(), 1_796_000_000).expect("token");
        verify_token_binding(&token, &secret, &metadata(), request(), 1_796_000_100, 120)
            .expect("verify");
        let changed = TokenRequest {
            raw_request_target: "/cdn-api?x=2",
            ..request()
        };
        assert_eq!(
            verify_token_binding(&token, &secret, &metadata(), changed, 1_796_000_100, 120),
            Err(CapabilityError::BindingMismatch)
        );
    }

    #[test]
    fn normalizes_dns_host_and_rejects_ambiguous_hosts() {
        assert_eq!(
            normalize_host("HK2.Example.COM.:443").expect("normalize"),
            "hk2.example.com"
        );
        for host in [
            "127.0.0.1",
            "[::1]",
            "user@example.com",
            "example.com:444",
            "example.com,evil.test",
            "example.com ",
            "-bad.example",
            "bad-.example",
            "example..com",
        ] {
            assert_eq!(
                normalize_host(host),
                Err(CapabilityError::InvalidHost),
                "{host}"
            );
        }
    }

    #[test]
    fn secret_modes_are_off_optional_and_fail_closed_required() {
        let secrets = CapabilitySecrets::default();
        let mut optional = metadata();
        optional.mode = CapabilityMode::Optional;
        assert!(
            secret_for_proxy(Some(&optional), &secrets)
                .expect("optional")
                .is_none()
        );

        secrets
            .replace(vec![CapabilitySecretInput {
                secret_ref: "node-10".to_owned(),
                kid: "k2026-01".to_owned(),
                secret: SECRET.to_owned(),
            }])
            .expect("inject");
        assert!(
            secret_for_proxy(Some(&optional), &secrets)
                .expect("optional")
                .is_some()
        );

        let mut off = metadata();
        off.mode = CapabilityMode::Off;
        assert!(
            secret_for_proxy(Some(&off), &secrets)
                .expect("off")
                .is_none()
        );

        secrets.replace(Vec::new()).expect("clear");
        assert!(matches!(
            secret_for_proxy(Some(&metadata()), &secrets),
            Err(CapabilityError::MissingSecret)
        ));
    }

    #[test]
    fn secret_debug_is_redacted_and_invalid_injection_keeps_old_snapshot() {
        let secrets = CapabilitySecrets::default();
        secrets
            .replace(vec![CapabilitySecretInput {
                secret_ref: "node-10".to_owned(),
                kid: "k2026-01".to_owned(),
                secret: SECRET.to_owned(),
            }])
            .expect("inject");
        let debug = format!("{:?}", secrets.get("node-10").expect("secret"));
        assert!(!debug.contains(SECRET));
        assert!(debug.contains("[REDACTED]"));
        assert_eq!(
            secrets.replace(vec![CapabilitySecretInput {
                secret_ref: "bad ref".to_owned(),
                kid: "k2026-01".to_owned(),
                secret: SECRET.to_owned(),
            }]),
            Err(CapabilityError::InvalidSecretRef)
        );
        assert_eq!(secrets.len(), 1);
    }
}
