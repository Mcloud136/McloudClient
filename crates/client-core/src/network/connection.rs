//! 节点、DIRECT 与 HTTP 共用的 TCP 连接层。

use std::{net::SocketAddr, time::Duration};

use anyhow::{Context, Result};
use tokio::net::TcpStream;

use super::{
    happy_eyeballs::{self, AddressFamily, HappyEyeballsConfig},
    resolver,
};

/// 固定连接错误分类；不携带对端文本或地址。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ConnectError {
    DnsTimeout,
    TcpTimeout,
    ConnectFailed,
    Cancelled,
    Unknown,
}

impl ConnectError {
    /// 稳定的 IPC 枚举值。
    #[must_use]
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::DnsTimeout => "dns_timeout",
            Self::TcpTimeout => "tcp_timeout",
            Self::ConnectFailed => "connect_failed",
            Self::Cancelled => "cancelled",
            Self::Unknown => "unknown",
        }
    }
}

/// 一次 TCP 建连的分段耗时。
#[derive(Debug, Clone, Copy, Default)]
pub struct TcpTimings {
    pub dns: Duration,
    pub tcp: Duration,
}

/// 已建立的 TCP 连接与固定枚举观测值。
#[derive(Debug)]
pub struct ConnectedTcp {
    pub stream: TcpStream,
    pub timings: TcpTimings,
    pub address_family: AddressFamily,
}

/// 使用 OS resolver + Happy Eyeballs 建立 TCP 连接。
///
/// # Errors
///
/// DNS 或全部候选地址连接失败时返回固定分类错误。
pub async fn connect_tcp(
    host: &str,
    port: u16,
    config: HappyEyeballsConfig,
) -> Result<ConnectedTcp> {
    let dns_started = std::time::Instant::now();
    let addresses = resolver::resolve(host, port).await?;
    let dns = dns_started.elapsed();
    let tcp_started = std::time::Instant::now();
    let (stream, address) = happy_eyeballs::connect(&addresses, config)
        .await
        .context("tcp connect")?;
    let tcp = tcp_started.elapsed();
    stream.set_nodelay(true).context("set tcp_nodelay")?;
    Ok(ConnectedTcp {
        stream,
        timings: TcpTimings { dns, tcp },
        address_family: address.ip().into(),
    })
}

/// 保留给调用方的地址类型别名，避免泄露具体地址到指标层。
pub type CandidateAddress = SocketAddr;
