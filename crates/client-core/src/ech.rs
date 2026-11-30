//! ECH 支持：精确域名 DoH 查询、受 DNS TTL 约束的缓存、有界重试与降级。

use std::time::{Duration, Instant};

use anyhow::{Context, Result};
use base64::Engine as _;
use rustls::client::EchConfig;
use rustls::crypto::aws_lc_rs::hpke::ALL_SUPPORTED_SUITES;
use rustls_pki_types::EchConfigListBytes;
use serde::{Deserialize, Serialize};
use tokio::sync::Mutex;

/// 按节点保存的最终 ECH 状态。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EchState {
    #[default]
    NotOffered,
    Accepted,
    Rejected,
    Grease,
    Offered,
    Degraded,
    FetchFailed,
    NoConfig,
}

impl EchState {
    /// 固定 IPC 字符串。
    #[must_use]
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Accepted => "accepted",
            Self::Rejected => "rejected",
            Self::NotOffered => "not_offered",
            Self::Grease => "grease",
            Self::Offered => "offered",
            Self::Degraded => "degraded",
            Self::FetchFailed => "fetch_failed",
            Self::NoConfig => "no_config",
        }
    }

    /// strict 仅允许最终 Accepted。
    #[must_use]
    pub const fn strict_usable(self) -> bool {
        matches!(self, Self::Accepted)
    }
}

/// 将 rustls 最终状态映射为固定五态。
#[must_use]
pub const fn state_from_rustls(status: rustls::client::EchStatus) -> EchState {
    match status {
        rustls::client::EchStatus::Accepted => EchState::Accepted,
        rustls::client::EchStatus::Rejected => EchState::Rejected,
        rustls::client::EchStatus::NotOffered => EchState::NotOffered,
        rustls::client::EchStatus::Grease => EchState::Grease,
        rustls::client::EchStatus::Offered => EchState::Offered,
    }
}

/// ECH 获取失败的固定内部类别。
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub enum FetchError {
    #[error("ECH DoH fetch failed")]
    FetchFailed,
    #[error("ECH config missing")]
    NoConfig,
}

/// 缓存最大刷新间隔。
fn refresh_interval() -> Duration {
    std::env::var("MCLOUD_ECH_TTL_SECS")
        .ok()
        .and_then(|value| value.parse::<u64>().ok())
        .map(Duration::from_secs)
        .unwrap_or(Duration::from_secs(300))
}

/// 强制重拉冷却，防止 DoH 风暴。
const REFETCH_COOLDOWN: Duration = Duration::from_secs(10);

struct CacheEntry {
    raw: Vec<u8>,
    config: EchConfig,
    fetched_at: Instant,
    ttl: Duration,
}

impl CacheEntry {
    fn is_valid(&self, now: Instant, maximum_ttl: Duration) -> bool {
        cache_ttl_is_valid(self.fetched_at, self.ttl, now, maximum_ttl)
    }
}

fn cache_ttl_is_valid(
    fetched_at: Instant,
    ttl: Duration,
    now: Instant,
    maximum_ttl: Duration,
) -> bool {
    now.saturating_duration_since(fetched_at) < ttl.min(maximum_ttl)
}

#[derive(Default)]
struct DomainState {
    cache: Option<CacheEntry>,
    degraded_until: Option<Instant>,
    last_refetch: Option<Instant>,
}

/// 按精确查询域名隔离的缓存与降级状态。
static ECH_STATE: Mutex<Option<Vec<(String, DomainState)>>> = Mutex::const_new(None);

/// 使指定域名的缓存失效。
pub async fn invalidate(query_name: &str) {
    let mut guard = ECH_STATE.lock().await;
    if let Some(entries) = guard.as_mut()
        && let Some((_, state)) = entries.iter_mut().find(|(name, _)| name == query_name)
    {
        state.cache = None;
    }
}

/// 获取 ECH config。`Ok(None)` 表示处于 auto 降级窗口。
///
/// # Errors
///
/// DoH 失败或没有 ECH 参数时返回固定类别，绝不把任意错误文本用于指标标签。
pub async fn get_ech_config(
    query_name: &str,
    force: bool,
) -> Result<Option<EchConfig>, FetchError> {
    let mut guard = ECH_STATE.lock().await;
    let entries = guard.get_or_insert_with(Vec::new);
    if !entries.iter().any(|(name, _)| name == query_name) {
        entries.push((query_name.to_owned(), DomainState::default()));
    }
    let state = entries
        .iter_mut()
        .find(|(name, _)| name == query_name)
        .map(|(_, state)| state)
        .ok_or(FetchError::NoConfig)?;
    let now = Instant::now();
    let maximum_ttl = refresh_interval();

    if let Some(until) = state.degraded_until {
        if now < until {
            return Ok(None);
        }
        state.degraded_until = None;
    }
    if let Some(cache) = &state.cache
        && !cache.is_valid(now, maximum_ttl)
    {
        state.cache = None;
    }
    if !force
        && let Some(cache) = &state.cache
        && cache.is_valid(now, maximum_ttl)
    {
        return Ok(Some(cache.config.clone()));
    }
    if force
        && let Some(last) = state.last_refetch
        && last.elapsed() < REFETCH_COOLDOWN
    {
        return Ok(state.cache.as_ref().map(|cache| cache.config.clone()));
    }
    if force {
        state.last_refetch = Some(now);
    }

    match fetch_ech_config(query_name).await {
        Ok(fetched) => {
            let config = fetched.config.clone();
            state.cache = Some(CacheEntry {
                raw: fetched.raw,
                config: fetched.config,
                fetched_at: now,
                ttl: fetched.ttl,
            });
            tracing::info!(query_name, "ECH config fetched");
            Ok(Some(config))
        }
        Err(error) => {
            tracing::warn!(query_name, ?error, "ECH config fetch failed");
            Err(error)
        }
    }
}

/// 返回当前缓存的原始 ECH 字节，用于判断重拉后是否变化。
pub async fn raw_of(query_name: &str) -> Option<Vec<u8>> {
    let guard = ECH_STATE.lock().await;
    guard
        .as_ref()?
        .iter()
        .find(|(name, _)| name == query_name)
        .and_then(|(_, state)| state.cache.as_ref())
        .map(|cache| cache.raw.clone())
}

/// 进入有界降级窗口；窗口过期后自动恢复尝试。
pub async fn degrade(query_name: &str) {
    let mut guard = ECH_STATE.lock().await;
    if let Some(entries) = guard.as_mut()
        && let Some((_, state)) = entries.iter_mut().find(|(name, _)| name == query_name)
    {
        state.degraded_until = Some(Instant::now() + refresh_interval());
    }
}

#[derive(Debug)]
struct FetchedEch {
    raw: Vec<u8>,
    config: EchConfig,
    ttl: Duration,
}

/// 解析 DoH JSON，并取包含 ECH 的 HTTPS Answer 的最小 TTL。
fn parse_ech_response(body: &[u8]) -> Result<FetchedEch> {
    let body: serde_json::Value = serde_json::from_slice(body).context("parse DoH JSON")?;
    let answers = body
        .get("Answer")
        .and_then(|answers| answers.as_array())
        .ok_or(FetchError::NoConfig)?;
    let mut minimum_ttl: Option<u64> = None;
    let mut found = None;
    for answer in answers {
        let data = answer
            .get("data")
            .and_then(|data| data.as_str())
            .unwrap_or("");
        let Some(start) = data.find("ech=\"") else {
            continue;
        };
        let rest = &data[start + 5..];
        let Some(end) = rest.find('"') else {
            return Err(anyhow::anyhow!("unterminated ech parameter"));
        };
        let ttl = answer
            .get("TTL")
            .and_then(serde_json::Value::as_u64)
            .ok_or(FetchError::FetchFailed)?;
        minimum_ttl = Some(minimum_ttl.map_or(ttl, |current| current.min(ttl)));
        let bytes = base64::engine::general_purpose::STANDARD
            .decode(&rest[..end])
            .context("decode ech base64")?;
        let config = EchConfig::new(
            EchConfigListBytes::from(bytes.clone()),
            ALL_SUPPORTED_SUITES,
        )
        .context("build EchConfig")?;
        found = Some((bytes, config));
    }
    let (raw, config) = found.ok_or(FetchError::NoConfig)?;
    let ttl = minimum_ttl.ok_or(FetchError::FetchFailed)?;
    Ok(FetchedEch {
        raw,
        config,
        ttl: Duration::from_secs(ttl),
    })
}

async fn fetch_ech_config(query_name: &str) -> Result<FetchedEch, FetchError> {
    let base = std::env::var("MCLOUD_DOH_OVERRIDE")
        .unwrap_or_else(|_| "https://dns.alidns.com/resolve".to_owned());
    let url = format!("{base}?name={query_name}&type=HTTPS");
    let response = crate::fetch::fetch_url(&url).await.map_err(|error| {
        tracing::warn!(query_name, %error, "ECH DoH request failed");
        FetchError::FetchFailed
    })?;
    parse_ech_response(&response).map_err(|error| {
        if error.downcast_ref::<FetchError>() == Some(&FetchError::NoConfig) {
            FetchError::NoConfig
        } else {
            tracing::warn!(query_name, %error, "ECH DoH response invalid");
            FetchError::FetchFailed
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strict_only_accepts_final_accepted_state() {
        for state in [
            EchState::Accepted,
            EchState::Rejected,
            EchState::NotOffered,
            EchState::Grease,
            EchState::Offered,
            EchState::Degraded,
            EchState::FetchFailed,
            EchState::NoConfig,
        ] {
            assert_eq!(state.strict_usable(), state == EchState::Accepted);
        }
    }

    #[test]
    fn rustls_statuses_map_to_five_states() {
        assert_eq!(
            state_from_rustls(rustls::client::EchStatus::Accepted),
            EchState::Accepted
        );
        assert_eq!(
            state_from_rustls(rustls::client::EchStatus::Rejected),
            EchState::Rejected
        );
        assert_eq!(
            state_from_rustls(rustls::client::EchStatus::NotOffered),
            EchState::NotOffered
        );
        assert_eq!(
            state_from_rustls(rustls::client::EchStatus::Grease),
            EchState::Grease
        );
        assert_eq!(
            state_from_rustls(rustls::client::EchStatus::Offered),
            EchState::Offered
        );
    }

    #[test]
    fn cache_ttl_never_exceeds_answer_ttl() {
        let fetched_at = Instant::now();
        assert!(cache_ttl_is_valid(
            fetched_at,
            Duration::from_secs(2),
            fetched_at,
            Duration::from_secs(300),
        ));
        assert!(!cache_ttl_is_valid(
            fetched_at,
            Duration::from_secs(2),
            fetched_at,
            Duration::ZERO,
        ));
        assert!(!cache_ttl_is_valid(
            fetched_at,
            Duration::from_secs(2),
            fetched_at + Duration::from_secs(3),
            Duration::from_secs(300),
        ));
    }

    #[test]
    fn missing_answer_is_no_config_and_missing_ttl_is_fetch_failed() {
        assert_eq!(
            parse_ech_response(br#"{"Answer":[]}"#)
                .unwrap_err()
                .downcast_ref::<FetchError>(),
            Some(&FetchError::NoConfig)
        );
        assert_eq!(
            parse_ech_response(br#"{"Answer":[{"data":"ech=\"AAAA\""}]}"#)
                .unwrap_err()
                .downcast_ref::<FetchError>(),
            Some(&FetchError::FetchFailed)
        );
    }
}
