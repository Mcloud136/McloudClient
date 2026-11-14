//! ECH（Encrypted Client Hello）支持：DoH 查询 + 缓存 + rustls 集成。
//!
//! 防止 TLS SNI 明文泄露。CF 站点的 ECH 公钥通过 DNS HTTPS 记录发布，
//! 客户端启动时预取、定期刷新、查询失败时降级为普通 TLS。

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

/// 缓存条目：ECH config + 获取时间。
struct CacheEntry {
    config: EchConfig,
    fetched_at: Instant,
}

/// 全局 ECH 缓存（按 query_server_name 分键）。
static ECH_CACHE: Mutex<Option<Vec<(String, CacheEntry)>>> = Mutex::const_new(None);

/// 获取指定域名的 ECH config（缓存优先，过期则刷新）。
/// 返回 None 表示 DoH 查询失败，调用方应降级为普通 TLS。
pub async fn get_ech_config(query_name: &str) -> Option<EchConfig> {
    let mut cache = ECH_CACHE.lock().await;
    let entries = cache.get_or_insert_with(Vec::new);

    // 查缓存
    if let Some((_, entry)) = entries.iter().find(|(name, _)| name == query_name)
        && entry.fetched_at.elapsed() < refresh_interval()
    {
        return Some(entry.config.clone());
    }

    // DoH 查询
    match fetch_ech_config(query_name).await {
        Ok(config) => {
            entries.retain(|(name, _)| name != query_name);
            entries.push((
                query_name.to_owned(),
                CacheEntry {
                    config: config.clone(),
                    fetched_at: Instant::now(),
                },
            ));
            tracing::info!(query_name, "ECH config fetched");
            Some(config)
        }
        Err(error) => {
            tracing::warn!(query_name, error = ?error, "ECH DoH fetch failed, falling back to plain TLS");
            // 过期缓存仍可用（降级优于无 ECH）
            entries
                .iter()
                .find(|(name, _)| name == query_name)
                .map(|(_, entry)| entry.config.clone())
        }
    }
}

/// DoH 查询 HTTPS 记录，提取 ech 参数，构建 EchConfig。
async fn fetch_ech_config(query_name: &str) -> Result<EchConfig> {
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
        // 提取 ech="..." 参数
        if let Some(start) = data.find("ech=\"") {
            let rest = &data[start + 5..];
            if let Some(end) = rest.find('"') {
                let b64 = &rest[..end];
                let bytes = base64::engine::general_purpose::STANDARD
                    .decode(b64)
                    .context("decode ech base64")?;
                let config_list = EchConfigListBytes::from(bytes);
                let config =
                    EchConfig::new(config_list, ALL_SUPPORTED_SUITES).context("build EchConfig")?;
                return Ok(config);
            }
        }
    }
    bail!("no ech parameter in HTTPS record for {query_name}")
}
