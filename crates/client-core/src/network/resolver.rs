//! 保留操作系统解析策略的地址解析。

use std::net::{IpAddr, SocketAddr};

use anyhow::{Context, Result};
use tokio::net::lookup_host;

/// 使用 OS resolver 解析主机与端口；IP 字面量直接返回。
///
/// # Errors
///
/// 系统解析失败或没有返回任何地址时返回错误。
pub async fn resolve(host: &str, port: u16) -> Result<Vec<SocketAddr>> {
    if let Ok(ip) = host.parse::<IpAddr>() {
        return Ok(vec![SocketAddr::new(ip, port)]);
    }
    let addresses = lookup_host((host, port))
        .await
        .with_context(|| format!("resolve {host}:{port}"))?
        .collect::<Vec<_>>();
    if addresses.is_empty() {
        anyhow::bail!("resolver returned no addresses for {host}:{port}");
    }
    Ok(addresses)
}
