//! 全局运行上下文。
//!
//! 路由器需要支持**热重载**（订阅内容变化时原子替换），因此不能简单
//! 地以 `Arc<Router>` 传给各模块。这里用 [`ArcSwap`] 做无锁原子替换：
//! 读路径（每个连接一次）无锁，写路径（配置更新）极少发生。
//!
//! 替换路由器时同步重启健康检查任务——否则旧任务会继续用旧成员探测，
//! 结果写进新路由器的健康表，造成选路错乱。

use std::sync::{Arc, Mutex};
#[cfg(test)]
use std::time::Duration;

use arc_swap::ArcSwap;
use tokio::sync::Mutex as AsyncMutex;
use tokio::task::JoinHandle;

use crate::{
    capability::CapabilitySecrets, dns::FakeIp, health, metrics::KernelMetrics, router::Router,
};

/// 进程内共享状态。
pub struct AppContext {
    router: ArcSwap<Router>,
    /// fake-ip 池（跨配置重载保留，避免已连接的客户端反查失败）。
    pub fakeip: Arc<FakeIp>,
    /// 连接与字节计数器，供 IPC `metrics` 读取。
    pub metrics: Arc<KernelMetrics>,
    /// capability 秘密仅驻留内存；按 secret_ref 原子替换，绝不写 profile。
    pub capability_secrets: CapabilitySecrets,
    health_tasks: Mutex<Vec<JoinHandle<()>>>,
    /// 配置变更临界区：覆盖 IPC reload/apply_profile 与定时 reload。
    config_change: AsyncMutex<()>,
}

impl AppContext {
    /// 用初始路由器构造，并启动健康检查。
    #[must_use]
    pub fn new(router: Router, fakeip: Arc<FakeIp>) -> Arc<Self> {
        let context = Arc::new(Self {
            router: ArcSwap::from_pointee(router),
            fakeip,
            metrics: Arc::new(KernelMetrics::default()),
            capability_secrets: CapabilitySecrets::default(),
            health_tasks: Mutex::new(Vec::new()),
            config_change: AsyncMutex::new(()),
        });
        context.restart_health();
        context
    }

    /// 取当前路由器（无锁原子读）。
    #[must_use]
    pub fn router(&self) -> Arc<Router> {
        self.router.load_full()
    }

    /// 获取配置变更锁；调用方应覆盖拉取、校验、持久化与路由替换全过程。
    pub async fn lock_config_change(&self) -> tokio::sync::MutexGuard<'_, ()> {
        self.config_change.lock().await
    }

    /// 原子替换路由器，并按新配置重启健康检查。
    ///
    /// 用户手动锁定的节点选择会迁移到新路由器；新配置中已不存在的成员自动丢弃。
    pub fn replace_router(self: &Arc<Self>, router: Router) {
        tracing::info!(rules = router.rule_count(), "router reloaded");
        let previous = self.router.load_full();
        router.inherit_selections(&previous);
        self.router.store(Arc::new(router));
        self.restart_health();
    }

    /// 中止旧探测任务，按当前路由器重新启动。
    fn restart_health(self: &Arc<Self>) {
        let mut guard = match self.health_tasks.lock() {
            Ok(guard) => guard,
            Err(error) => {
                tracing::warn!(%error, "health task registry poisoned");
                return;
            }
        };
        for task in guard.drain(..) {
            task.abort();
        }
        let specs = self.router.load().health_specs();
        if specs.is_empty() {
            return;
        }
        guard.extend(health::spawn_all(Arc::clone(self), specs));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{dns::FakeIp, geo::GeoData, reload};

    #[tokio::test]
    async fn config_change_lock_serializes_writers() {
        let router = reload::build_router(
            br#"{"proxies":[],"proxy-groups":[],"rules":["MATCH,DIRECT"]}"#,
            Arc::new(GeoData::default()),
        )
        .expect("router");
        let context = AppContext::new(router, Arc::new(FakeIp::default()));
        let first = context.lock_config_change().await;
        let second_context = Arc::clone(&context);
        let mut second = tokio::spawn(async move {
            let _guard = second_context.lock_config_change().await;
        });
        assert!(!second.is_finished());
        drop(first);
        tokio::time::timeout(Duration::from_secs(1), &mut second)
            .await
            .expect("second writer acquires lock")
            .expect("writer task");
    }
}
