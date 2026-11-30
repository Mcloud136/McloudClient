//! 网络连接层：OS resolver、Happy Eyeballs 和统一 TCP 建连。

pub mod connection;
pub mod happy_eyeballs;
pub mod resolver;

pub use connection::{ConnectError, ConnectedTcp, TcpTimings, connect_tcp};
pub use happy_eyeballs::{AddressFamily, HappyEyeballsConfig};
