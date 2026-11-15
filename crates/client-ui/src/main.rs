//! McloudClient Slint UI 入口。
//!
//! 复刻 FlClash 的 Material 布局（仪表盘卡片 + 代理页组网格选路），
//! 数据面复用 client-core 内核（经命名管道 IPC）。

use std::sync::Arc;

use client_core::ipc_transport::IpcTransport;
use client_core::ipc_transport::pipe::PipeClient;
use serde_json::{Value, json};
use slint::{ModelRc, VecModel};

// Slint 代码生成器对纯 Rust 组件嵌入会产出 todo!()（生成代码，非手写），局部豁免。
#[allow(clippy::todo)]
mod ui {
    slint::include_modules!();
}
use ui::*;

const PIPE: &str = r"\\.\pipe\mcloud-client";

fn main() -> Result<(), slint::PlatformError> {
    let app = AppWindow::new()?;

    let rt = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
        .expect("tokio runtime");

    // 选路回调：点击节点芯片 → select_node。
    let weak = app.as_weak();
    app.on_select_node(move |group, node| {
        let weak = weak.clone();
        let group = group.to_string();
        let node = node.to_string();
        std::thread::spawn(move || {
            let rt = tokio::runtime::Builder::new_current_thread()
                .enable_all()
                .build()
                .unwrap();
            rt.block_on(async {
                if let Ok(client) = PipeClient::connect(PIPE).await {
                    let _ = client
                        .request("select_node", json!({ "group": group, "node": node }))
                        .await;
                }
            });
            let _ = weak.upgrade_in_event_loop(|app| app.set_status("已选路".into()));
        });
    });

    // 后台轮询：metrics + nodes → 仪表盘 + 代理页。
    let weak = app.as_weak();
    rt.spawn(async move {
        let client = match PipeClient::connect(PIPE).await {
            Ok(c) => Arc::new(c),
            Err(_) => {
                let _ = weak.upgrade_in_event_loop(|app| {
                    app.set_status("内核未运行".into());
                    load_sample(&app);
                });
                return;
            }
        };
        loop {
            let metrics = client.request("metrics", json!({})).await.ok();
            let nodes = client.request("nodes", json!({})).await.ok();
            let _ = weak.upgrade_in_event_loop(move |app| {
                if let Some(m) = &metrics {
                    apply_metrics(&app, m);
                }
                if let Some(n) = &nodes {
                    apply_nodes(&app, n);
                }
            });
            tokio::time::sleep(std::time::Duration::from_secs(3)).await;
        }
    });

    app.run()
}

fn apply_metrics(app: &AppWindow, m: &Value) {
    let up = m["bytes_up"].as_u64().unwrap_or(0);
    let down = m["bytes_down"].as_u64().unwrap_or(0);
    app.set_status("已连接".into());
    app.set_up(fmt_bytes(up).into());
    app.set_down(fmt_bytes(down).into());
}

fn apply_nodes(app: &AppWindow, n: &Value) {
    let mut groups: Vec<ProxyGroup> = Vec::new();
    if let Some(gs) = n["groups"].as_array() {
        for g in gs {
            let name = g["name"].as_str().unwrap_or("").to_string();
            let kind = g["kind"].as_str().unwrap_or("").to_string();
            let current = g["selected"].as_str().unwrap_or("").to_string();
            let mut nodes: Vec<ProxyNode> = Vec::new();
            if let Some(ms) = g["members"].as_array() {
                for mem in ms {
                    let mn = mem.as_str().unwrap_or("").to_string();
                    nodes.push(ProxyNode {
                        selected: mn == current,
                        name: mn.into(),
                        delay: "--".into(),
                    });
                }
            }
            let rows = chunk3(nodes);
            groups.push(ProxyGroup {
                name: name.into(),
                kind: kind.into(),
                current: current.into(),
                rows: ModelRc::new(VecModel::from(
                    rows.into_iter()
                        .map(|r| ModelRc::new(VecModel::from(r)))
                        .collect::<Vec<_>>(),
                )),
            });
        }
    }
    app.set_groups(ModelRc::new(VecModel::from(groups)));
}

fn chunk3(nodes: Vec<ProxyNode>) -> Vec<Vec<ProxyNode>> {
    nodes.chunks(3).map(|c| c.to_vec()).collect()
}

fn load_sample(app: &AppWindow) {
    let names = ["HK-1", "HK-2", "HK-3", "HK-4", "USA-1", "USA-2"];
    let nodes: Vec<ProxyNode> = names
        .iter()
        .enumerate()
        .map(|(i, n)| ProxyNode {
            name: (*n).into(),
            delay: format!("{}ms", 180 + i * 10).into(),
            selected: i == 0,
        })
        .collect();
    let g = ProxyGroup {
        name: "⚡ 最优节点".into(),
        kind: "url-test".into(),
        current: "HK-1".into(),
        rows: ModelRc::new(VecModel::from(
            chunk3(nodes)
                .into_iter()
                .map(|r| ModelRc::new(VecModel::from(r)))
                .collect::<Vec<_>>(),
        )),
    };
    app.set_groups(ModelRc::new(VecModel::from(vec![g])));
}

fn fmt_bytes(b: u64) -> String {
    match b {
        b if b >= 1 << 30 => format!("{:.1}G", b as f64 / (1 << 30) as f64),
        b if b >= 1 << 20 => format!("{:.1}M", b as f64 / (1 << 20) as f64),
        b if b >= 1 << 10 => format!("{:.1}K", b as f64 / (1 << 10) as f64),
        b => format!("{b}B"),
    }
}
