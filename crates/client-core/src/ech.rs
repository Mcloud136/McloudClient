//! ECH（Encrypted Client Hello）支持：DoH 查询 + 缓存 + 拒绝后重拉/有界降级 + 自动恢复。
//!
//! 防止 TLS SNI 明文泄露。CF 站点的 ECH 公钥通过 DNS HTTPS 记录发布。
//! 握手被拒绝时：使缓存失效并强制重拉；配置变化则用新配置重试；
//! 仍被拒绝（或配置未变）则有界降级明文保连接，并在后续周期自动尝试恢复 ECH。

use std::sync::atomic::{AtomicU8, Ordering};
use std::time::{Duration, Instant};

use anyhow::{Context, Result, bail};
use base64::Engine as _;
use rustls::client::EchConfig;
use rustls::crypto::aws_lc_rs::hpke::ALL_SUPPORTED_SUITES;
use rustls_pki_types::EchConfigListBytes;
use tokio::sync::Mutex;

/// 最近一次 ECH 协商状态（全局，供 IPC metrics 暴露）。
static LAST_ECH_STATUS: AtomicU8 = AtomicU8::new(crate::metrics::ECH_UNKNOWN);

/// 记录最近一次 ECH 协商状态。
pub fn set_last_status(status: u8) {
    LAST_ECH_STATUS.store(status, Ordering::Relaxed);
}

/// 最近一次 ECH 协商状态编码。
#[must_use]
pub fn last_status() -> u8 {
    LAST_ECH_STATUS.load(Ordering::Relaxed)
}

/// ECH 缓存刷新间隔（测试可用 MCLOUD_ECH_TTL_SECS 覆盖）。
fn refresh_interval() -> Duration {
    std::env::var("MCLOUD_ECH_TTL_SECS")
        .ok()
        .and_then(|v| v.parse::<u64>().ok())
        .map(Duration::from_secs)
        .unwrap_or(Duration::from_secs(300))
}

/// 拒绝后强制重拉的冷却间隔，防止 DoH 风暴。
const REFETCH_COOLDOWN: Duration = Duration::from_secs(10);

/// 缓存条目：原始 ECH 字节（供比较）+ 解析后的 config + 获取时间。
struct CacheEntry {
    raw: Vec<u8>,
    config: EchConfig,
    fetched_at: Instant,
}

/// 单域名状态：缓存 + 降级截止 + 上次重拉时间。
#[derive(Default)]
struct DomainState {
    cache: Option<CacheEntry>,
    degraded_until: Option<Instant>,
    last_refetch: Option<Instant>,
}

/// 全局 ECH 状态（按 query_server_name 分键）。
static ECH_STATE: Mutex<Option<Vec<(String, DomainState)>>> = Mutex::const_new(None);

/// 使指定域名的缓存失效（握手被拒绝时调用），下次获取强制重拉。
pub async fn invalidate(query_name: &str) {
    let mut guard = ECH_STATE.lock().await;
    if let Some(entries) = guard.as_mut()
        && let Some((_, st)) = entries.iter_mut().find(|(n, _)| n == query_name)
    {
        st.cache = None;
    }
}

/// 获取指定域名的 ECH config。
/// `force` 为 true 时绕过缓存强制重拉（受冷却限制）。
/// 返回 None 表示应降级为普通 TLS（DoH 失败或处于降级窗口）。
pub async fn get_ech_config(query_name: &str, force: bool) -> Option<EchConfig> {
    let mut guard = ECH_STATE.lock().await;
    let entries = guard.get_or_insert_with(Vec::new);
    if !entries.iter().any(|(n, _)| n == query_name) {
        entries.push((query_name.to_owned(), DomainState::default()));
    }
    let st = entries
        .iter_mut()
        .find(|(n, _)| n == query_name)
        .map(|(_, s)| s)
        .expect("entry inserted above");

    let now = Instant::now();

    // 降级窗口内：直接明文（不尝试 ECH），窗口过期后自动恢复尝试。
    if let Some(until) = st.degraded_until {
        if now < until {
            return None;
        }
        st.degraded_until = None;
    }

    // 缓存有效且非强制：直接返回。
    if !force
        && let Some(c) = &st.cache
        && c.fetched_at.elapsed() < refresh_interval()
    {
        return Some(c.config.clone());
    }

    // 强制重拉受冷却限制；冷却内返回旧缓存（若有）。
    if force
        && let Some(last) = st.last_refetch
        && last.elapsed() < REFETCH_COOLDOWN
    {
        return st.cache.as_ref().map(|c| c.config.clone());
    }
    if force {
        st.last_refetch = Some(now);
    }

    match fetch_ech_config(query_name).await {
        Ok((raw, config)) => {
            st.cache = Some(CacheEntry {
                raw,
                config: config.clone(),
                fetched_at: now,
            });
            tracing::info!(query_name, "ECH config fetched");
            Some(config)
        }
        Err(error) => {
            tracing::warn!(query_name, error = ?error, "ECH DoH fetch failed, falling back to plain TLS");
            st.cache.as_ref().map(|c| c.config.clone())
        }
    }
}

/// 返回当前缓存的原始 ECH 字节（供重拉后比较配置是否变化）。
pub async fn raw_of(query_name: &str) -> Option<Vec<u8>> {
    let guard = ECH_STATE.lock().await;
    guard
        .as_ref()
        .and_then(|e| e.iter().find(|(n, _)| n == query_name))
        .and_then(|(_, s)| s.cache.as_ref())
        .map(|c| c.raw.clone())
}

/// 进入有界降级窗口：期间明文保连接，窗口过期后自动恢复尝试 ECH。
pub async fn degrade(query_name: &str) {
    let mut guard = ECH_STATE.lock().await;
    if let Some(entries) = guard.as_mut()
        && let Some((_, st)) = entries.iter_mut().find(|(n, _)| n == query_name)
    {
        st.degraded_until = Some(Instant::now() + refresh_interval());
    }
}

/// DoH 查询 HTTPS 记录，提取 ech 参数，返回 (原始字节, EchConfig)。
async fn fetch_ech_config(query_name: &str) -> Result<(Vec<u8>, EchConfig)> {
    // 测试覆盖：MCLOUD_DOH_OVERRIDE 指向本地 DoH（用于模拟 ECH Rejected）。
    let base = std::env::var("MCLOUD_DOH_OVERRIDE")
        .unwrap_or_else(|_| "https://dns.alidns.com/resolve".to_owned());
    let url = format!("{base}?name={query_name}&type=HTTPS");
    let response = crate::fetch::fetch_url(&url)
        .await
        .context("DoH HTTPS query")?;
    let body: serde_json::Value = serde_json::from_slice(&response).context("parse DoH JSON")?;

    let answers = body
        .get("Answer")
        .and_then(|a| a.as_array())
        .context("DoH response has no Answer")?;

    for answer in answers {
        let data = answer.get("data").and_then(|d| d.as_str()).unwrap_or("");
        if let Some(start) = data.find("ech=\"") {
            let rest = &data[start + 5..];
            if let Some(end) = rest.find('"') {
                let bytes = base64::engine::general_purpose::STANDARD
                    .decode(&rest[..end])
                    .context("decode ech base64")?;
                let config = EchConfig::new(
                    EchConfigListBytes::from(bytes.clone()),
                    ALL_SUPPORTED_SUITES,
                )
                .context("build EchConfig")?;
                return Ok((bytes, config));
            }
        }
    }
    bail!("no ech parameter in HTTPS record for {query_name}")
}
