//! 内核计数器与有界连接分段指标；只暴露固定枚举，不记录地址或域名。

use std::{
    collections::{BTreeMap, VecDeque},
    sync::Arc,
    sync::Mutex,
    sync::atomic::{AtomicU64, Ordering},
    time::{Duration, Instant},
};

use serde::{Deserialize, Serialize};

use crate::{ech::EchState, network::AddressFamily};

const RECENT_CAPACITY: usize = 256;

/// 固定连接结果/错误分类。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ConnectionError {
    Success,
    DnsTimeout,
    DnsFailed,
    TcpTimeout,
    TlsTimeout,
    TlsFailed,
    EchFetchFailed,
    NoEchConfig,
    WsRejected,
    CapabilityRejected,
    VlessFailed,
    AlpnRejected,
    EchRejected,
    ConnectFailed,
    Cancelled,
    Unknown,
}

impl ConnectionError {
    /// 稳定 IPC 枚举值。
    #[must_use]
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Success => "success",
            Self::DnsTimeout => "dns_timeout",
            Self::DnsFailed => "dns_failed",
            Self::TcpTimeout => "tcp_timeout",
            Self::TlsTimeout => "tls_timeout",
            Self::TlsFailed => "tls_failed",
            Self::EchFetchFailed => "ech_fetch_failed",
            Self::NoEchConfig => "ech_no_config",
            Self::WsRejected => "ws_rejected",
            Self::CapabilityRejected => "capability_rejected",
            Self::VlessFailed => "vless_failed",
            Self::AlpnRejected => "alpn_rejected",
            Self::EchRejected => "ech_rejected",
            Self::ConnectFailed => "connect_failed",
            Self::Cancelled => "cancelled",
            Self::Unknown => "unknown",
        }
    }
}

/// 单次连接的可观测快照。
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct ConnectionRecord {
    pub node_id: Option<u64>,
    pub route_kind: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dns_duration_ms: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tcp_connect_duration_ms: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tls_handshake_duration_ms: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub ws_upgrade_duration_ms: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub vless_auth_duration_ms: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub first_byte_duration_ms: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub address_family: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub alpn: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub ech_status: Option<EchState>,
    pub connect_result: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct StageSummary {
    pub count: u64,
    pub p50_ms: f64,
    pub p95_ms: f64,
    pub p99_ms: f64,
}

/// 内存环形/聚合指标，经现有 IPC metrics 暴露。
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
pub struct ConnectionMetricsSnapshot {
    pub total: u64,
    pub succeeded: u64,
    pub failed: u64,
    pub results: BTreeMap<String, u64>,
    pub stages: BTreeMap<String, StageSummary>,
    pub node_ech_status: BTreeMap<String, String>,
    pub recent: Vec<ConnectionRecord>,
}

#[derive(Debug, Default)]
struct ConnectionStore {
    total: u64,
    succeeded: u64,
    failed: u64,
    results: BTreeMap<String, u64>,
    recent: VecDeque<ConnectionRecord>,
    node_ech: BTreeMap<u64, EchState>,
}

/// 进程内计数器与连接指标存储。
#[derive(Debug, Default)]
pub struct KernelMetrics {
    connections_total: AtomicU64,
    connections_active: AtomicU64,
    bytes_up: AtomicU64,
    bytes_down: AtomicU64,
    connections: Mutex<ConnectionStore>,
}

impl KernelMetrics {
    /// 累加两个方向的观测字节数。
    pub fn add_bytes(&self, up: u64, down: u64) {
        if up > 0 {
            self.bytes_up.fetch_add(up, Ordering::Relaxed);
        }
        if down > 0 {
            self.bytes_down.fetch_add(down, Ordering::Relaxed);
        }
    }

    /// 返回 `(total, active, bytes_up, bytes_down)`。
    #[must_use]
    pub fn snapshot(&self) -> (u64, u64, u64, u64) {
        (
            self.connections_total.load(Ordering::Relaxed),
            self.connections_active.load(Ordering::Relaxed),
            self.bytes_up.load(Ordering::Relaxed),
            self.bytes_down.load(Ordering::Relaxed),
        )
    }

    /// 记录一次连接；ECH 状态按稳定节点 ID 独立更新。
    pub fn record_connection(&self, record: ConnectionRecord) {
        let mut store = self
            .connections
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        store.total += 1;
        if record.connect_result == ConnectionError::Success.as_str() {
            store.succeeded += 1;
        } else {
            store.failed += 1;
        }
        *store
            .results
            .entry(record.connect_result.to_owned())
            .or_default() += 1;
        if let (Some(node_id), Some(status)) = (record.node_id, record.ech_status) {
            store.node_ech.insert(node_id, status);
        }
        if store.recent.len() == RECENT_CAPACITY {
            store.recent.pop_front();
        }
        store.recent.push_back(record);
    }

    /// 有界环形快照与固定枚举聚合。
    #[must_use]
    pub fn connection_snapshot(&self) -> ConnectionMetricsSnapshot {
        let store = self
            .connections
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        let stages = stage_summaries(&store.recent);
        ConnectionMetricsSnapshot {
            total: store.total,
            succeeded: store.succeeded,
            failed: store.failed,
            results: store.results.clone(),
            stages,
            node_ech_status: store
                .node_ech
                .iter()
                .map(|(node_id, status)| (node_id.to_string(), status.as_str().to_owned()))
                .collect(),
            recent: store.recent.iter().cloned().collect(),
        }
    }
}

type StageSelector = (&'static str, fn(&ConnectionRecord) -> Option<f64>);

fn stage_summaries(records: &VecDeque<ConnectionRecord>) -> BTreeMap<String, StageSummary> {
    let selectors: [StageSelector; 6] = [
        ("dns_duration_ms", |record| record.dns_duration_ms),
        ("tcp_connect_duration_ms", |record| {
            record.tcp_connect_duration_ms
        }),
        ("tls_handshake_duration_ms", |record| {
            record.tls_handshake_duration_ms
        }),
        ("ws_upgrade_duration_ms", |record| {
            record.ws_upgrade_duration_ms
        }),
        ("vless_auth_duration_ms", |record| {
            record.vless_auth_duration_ms
        }),
        ("first_byte_duration_ms", |record| {
            record.first_byte_duration_ms
        }),
    ];
    selectors
        .into_iter()
        .map(|(name, select)| {
            let mut values = records.iter().filter_map(select).collect::<Vec<_>>();
            values.sort_by(f64::total_cmp);
            (
                name.to_owned(),
                StageSummary {
                    count: values.len() as u64,
                    p50_ms: percentile(&values, 0.50),
                    p95_ms: percentile(&values, 0.95),
                    p99_ms: percentile(&values, 0.99),
                },
            )
        })
        .collect()
}

fn percentile(sorted: &[f64], quantile: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let index = ((sorted.len() - 1) as f64 * quantile).round() as usize;
    sorted[index.min(sorted.len() - 1)]
}

/// 连接阶段记录器；未显式完成时 Drop 记为 unknown，避免提前返回丢失失败样本。
#[derive(Debug)]
pub struct ConnectionRecorder {
    metrics: Arc<KernelMetrics>,
    node_id: Option<u64>,
    route_kind: &'static str,
    started: Instant,
    dns: Option<Duration>,
    tcp: Option<Duration>,
    tls: Duration,
    ws: Option<Duration>,
    vless: Option<Duration>,
    address_family: Option<&'static str>,
    alpn: Option<&'static str>,
    ech_status: Option<EchState>,
    finished: bool,
}

impl ConnectionRecorder {
    /// 为代理节点或 DIRECT 创建记录器。
    #[must_use]
    pub fn new(
        metrics: Arc<KernelMetrics>,
        node_id: Option<u64>,
        route_kind: &'static str,
    ) -> Self {
        Self {
            metrics,
            node_id,
            route_kind,
            started: Instant::now(),
            dns: None,
            tcp: None,
            tls: Duration::ZERO,
            ws: None,
            vless: None,
            address_family: None,
            alpn: None,
            ech_status: None,
            finished: false,
        }
    }

    /// 记录 DNS 阶段。
    pub fn set_dns(&mut self, duration: Duration) {
        self.dns = Some(duration);
    }

    /// 记录 TCP 阶段。
    pub fn set_tcp(&mut self, duration: Duration) {
        self.tcp = Some(duration);
    }

    /// 累加 TLS 阶段（包含 ECH 重试）。
    pub fn add_tls(&mut self, duration: Duration) {
        self.tls += duration;
    }

    /// 记录 WS Upgrade 阶段。
    pub fn set_ws(&mut self, duration: Duration) {
        self.ws = Some(duration);
    }

    /// 记录 VLESS 首包阶段。
    pub fn set_vless(&mut self, duration: Duration) {
        self.vless = Some(duration);
    }

    /// 记录胜出地址族。
    pub fn set_address_family(&mut self, family: AddressFamily) {
        self.address_family = Some(match family {
            AddressFamily::V4 => "ipv4",
            AddressFamily::V6 => "ipv6",
        });
    }

    /// 记录最终 ALPN；只允许固定协议名。
    pub fn set_alpn(&mut self, alpn: &'static str) {
        self.alpn = Some(alpn);
    }

    /// 记录该节点最终 ECH 状态。
    pub fn set_ech(&mut self, status: EchState) {
        self.ech_status = Some(status);
    }

    /// 完成记录并写入环形指标。
    pub fn finish(&mut self, result: Result<(), ConnectionError>) {
        if self.finished {
            return;
        }
        self.finished = true;
        let result = match result {
            Ok(()) => ConnectionError::Success,
            Err(error) => {
                tracing::debug!(error = error.as_str(), "connection attempt failed");
                error
            }
        };
        let elapsed = self.started.elapsed();
        let record = ConnectionRecord {
            node_id: self.node_id,
            route_kind: self.route_kind.to_owned(),
            dns_duration_ms: self.dns.map(duration_ms),
            tcp_connect_duration_ms: self.tcp.map(duration_ms),
            tls_handshake_duration_ms: (result == ConnectionError::Success
                || self.tls > Duration::ZERO)
                .then(|| duration_ms(self.tls)),
            ws_upgrade_duration_ms: self.ws.map(duration_ms),
            vless_auth_duration_ms: self.vless.map(duration_ms),
            first_byte_duration_ms: (result == ConnectionError::Success)
                .then(|| duration_ms(elapsed)),
            address_family: self.address_family.map(str::to_owned),
            alpn: self.alpn.map(str::to_owned),
            ech_status: self.ech_status,
            connect_result: result.as_str().to_owned(),
        };
        self.metrics.record_connection(record);
    }
}

impl Drop for ConnectionRecorder {
    fn drop(&mut self) {
        self.finish(Err(ConnectionError::Unknown));
    }
}

fn duration_ms(duration: Duration) -> f64 {
    duration.as_secs_f64() * 1_000.0
}

/// 连接关闭时自动减少活跃计数，覆盖所有提前返回路径。
#[derive(Debug)]
pub struct ActiveGuard {
    metrics: Arc<KernelMetrics>,
}

impl Drop for ActiveGuard {
    fn drop(&mut self) {
        self.metrics
            .connections_active
            .fetch_sub(1, Ordering::Relaxed);
    }
}

/// 记录一次新接受的 SOCKS5 连接，返回 RAII guard。
#[must_use]
pub fn on_accept(metrics: &Arc<KernelMetrics>) -> ActiveGuard {
    metrics.connections_total.fetch_add(1, Ordering::Relaxed);
    metrics.connections_active.fetch_add(1, Ordering::Relaxed);
    ActiveGuard {
        metrics: Arc::clone(metrics),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn active_count_returns_to_zero_on_drop() {
        let metrics = Arc::new(KernelMetrics::default());
        let guard = on_accept(&metrics);
        assert_eq!(metrics.snapshot(), (1, 1, 0, 0));
        drop(guard);
        assert_eq!(metrics.snapshot(), (1, 0, 0, 0));
    }

    #[test]
    fn byte_counters_accumulate() {
        let metrics = KernelMetrics::default();
        metrics.add_bytes(100, 0);
        metrics.add_bytes(0, 2048);
        metrics.add_bytes(0, 0);
        assert_eq!(metrics.snapshot(), (0, 0, 100, 2048));
    }

    #[test]
    fn segmented_metrics_are_bounded_and_node_ech_is_independent() {
        let metrics = Arc::new(KernelMetrics::default());
        for node_id in [1, 2] {
            let mut recorder =
                ConnectionRecorder::new(Arc::clone(&metrics), Some(node_id), "proxy");
            recorder.set_dns(Duration::from_millis(3));
            recorder.set_tcp(Duration::from_millis(5));
            recorder.add_tls(Duration::from_millis(7));
            recorder.set_ws(Duration::from_millis(11));
            recorder.set_vless(Duration::from_millis(13));
            recorder.set_address_family(AddressFamily::V4);
            recorder.set_alpn("http/1.1");
            recorder.set_ech(if node_id == 1 {
                EchState::Accepted
            } else {
                EchState::Rejected
            });
            recorder.finish(Ok(()));
        }
        for _ in 0..RECENT_CAPACITY {
            ConnectionRecorder::new(Arc::clone(&metrics), None, "direct")
                .finish(Err(ConnectionError::TcpTimeout));
        }
        let snapshot = metrics.connection_snapshot();
        assert_eq!(snapshot.total, RECENT_CAPACITY as u64 + 2);
        assert_eq!(snapshot.recent.len(), RECENT_CAPACITY);
        assert_eq!(snapshot.stages["dns_duration_ms"].count, 0);
        assert_eq!(snapshot.node_ech_status["1"], "accepted");
        assert_eq!(snapshot.node_ech_status["2"], "rejected");
        let encoded = serde_json::to_string(&snapshot).expect("metrics");
        assert!(!encoded.contains("example.com"));
        assert!(!encoded.contains("127.0.0.1"));
    }
}
