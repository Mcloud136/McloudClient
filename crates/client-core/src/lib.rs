//! `client-core` 库入口。
//!
//! 数据面各模块在此对外暴露，供未来的 sidecar、集成测试与嵌入式调用复用。
//! 二进制入口仍在 `main.rs`，二者共享同一套模块，避免逻辑分叉。

pub mod app;
pub mod capability;
pub mod config;
pub mod context;
pub mod contract;
pub mod dns;
pub mod ech;
pub mod error;
pub mod fetch;
pub mod geo;
pub mod health;
pub mod httpproxy;
pub mod ipc;
pub mod ipc_transport;
pub mod logging;
pub mod metrics;
pub mod network;
pub mod outbound;
pub mod profile;
pub mod protocol;
pub mod redact;
pub mod relay;
pub mod reload;
pub mod router;
pub mod rules;
pub mod service;
pub mod socks5;
pub mod udp;

pub use error::IpcError;
pub use ipc_transport::{EventSink, Handler, IpcTransport};
pub use protocol::{ErrorBody, MAX_FRAME, Message, VERSION};
