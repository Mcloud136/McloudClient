//! 出站：VLESS/WS/TLS/mlkem 代理出站，以及 DIRECT 直连出站。

use std::{net::IpAddr, sync::Arc};

use anyhow::{Context, Result, bail};
use futures::{SinkExt, StreamExt};
use rustls::{
    ClientConfig, DigitallySignedStruct, SignatureScheme,
    client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier},
    pki_types::{CertificateDer, ServerName, UnixTime},
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, DuplexStream},
    net::TcpStream,
    task::JoinHandle,
};
use tokio_tungstenite::{
    Connector, WebSocketStream, client_async_tls_with_config,
    tungstenite::{Message, client::IntoClientRequest, http::HeaderValue},
};
use v2node_proto::encryption::{self, ClientEncryptionConfig};

use crate::{
    profile::Proxy,
    socks5::{Target, TargetAddr},
};

/// 统一出站流类型（代理出站是内存双工流，DIRECT 出站是 TCP 流）。
pub trait AsyncReadWrite: AsyncRead + AsyncWrite + Unpin + Send {}

impl<T: AsyncRead + AsyncWrite + Unpin + Send> AsyncReadWrite for T {}

/// VLESS 命令字：TCP 代理。
const VLESS_CMD_TCP: u8 = 1;
/// VLESS 命令字：UDP 中继（一条连接绑定一个目标）。
const VLESS_CMD_UDP: u8 = 2;

/// 建立到节点的 VLESS TCP 连接，返回明文流与需要保活的 pump 任务。
///
/// # Errors
///
/// WebSocket/TLS 连接失败、加密握手失败或 VLESS 响应头异常时返回错误。
pub async fn connect_proxy(
    proxy: &Proxy,
    target: &Target,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    connect_vless(proxy, target, VLESS_CMD_TCP).await
}

/// 建立到节点的 VLESS UDP 连接（`command=2`）。
///
/// 服务端会把这条连接上收到的每个 `length + payload` 数据报发往
/// 请求头里指定的同一个目标，因此调用方需要按目标分别建连。
///
/// # Errors
///
/// WebSocket/TLS 连接失败、加密握手失败或 VLESS 响应头异常时返回错误。
pub async fn connect_proxy_udp(
    proxy: &Proxy,
    target: &Target,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    connect_vless(proxy, target, VLESS_CMD_UDP).await
}

async fn connect_vless(
    proxy: &Proxy,
    target: &Target,
    command: u8,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    // URL 用 servername 构建（决定 TLS SNI），TCP 连接走 server（优选域名）。
    let sni_host = proxy.servername.as_deref().unwrap_or(&proxy.server);
    let scheme = if proxy.tls { "wss" } else { "ws" };
    let path = proxy.ws_path();
    let path = if path.starts_with('/') {
        path.to_owned()
    } else {
        format!("/{path}")
    };
    let url = format!("{scheme}://{sni_host}:{}{path}", proxy.port);
    let mut request = url.clone().into_client_request()?;
    request
        .headers_mut()
        .insert("Host", HeaderValue::from_str(&proxy.ws_host())?);
    request
        .headers_mut()
        .insert("User-Agent", HeaderValue::from_static("client-core/0.1"));

    // 手动 TCP 连接到 server（优选域名），TLS SNI 用 servername。
    let tcp = TcpStream::connect((&*proxy.server, proxy.port))
        .await
        .context("tcp connect to preferred server")?;
    tcp.set_nodelay(true).context("set nodelay")?;

    let (app, ws_pump) = if proxy.tls {
        let ech_enabled = proxy.ech_opts.as_ref().is_some_and(|e| e.enable);
        if ech_enabled {
            // ECH 启用：手动握手读取 ech_status；被拒绝时重拉/重试/有界降级。
            let query_name = proxy
                .ech_opts
                .as_ref()
                .and_then(|e| e.query_server_name.as_deref())
                .unwrap_or(sni_host);
            let server_name = ServerName::try_from(sni_host.to_owned())
                .context("parse servername for ECH TLS")?;

            let ech_config = crate::ech::get_ech_config(query_name, false).await;
            let mut tls_stream = None;
            if let Some(cfg) = ech_config.clone() {
                let connector =
                    tokio_rustls::TlsConnector::from(Arc::new(ech_tls_config(proxy, cfg)?));
                match connector.connect(server_name.clone(), tcp).await {
                    Ok(s) => tls_stream = Some(s),
                    Err(error) => {
                        tracing::warn!(proxy = %proxy.name, %error, "ECH rejected, invalidating and refetching");
                        crate::ech::invalidate(query_name).await;
                        let old_raw = crate::ech::raw_of(query_name).await;
                        let new_cfg = crate::ech::get_ech_config(query_name, true).await;
                        let changed = match (&old_raw, &new_cfg) {
                            (Some(old), Some(_)) => {
                                crate::ech::raw_of(query_name).await.as_deref()
                                    != Some(old.as_slice())
                            }
                            _ => true,
                        };
                        if changed && let Some(cfg2) = new_cfg {
                            let tcp2 = TcpStream::connect((&*proxy.server, proxy.port))
                                .await
                                .context("tcp reconnect for ECH retry")?;
                            tcp2.set_nodelay(true).ok();
                            let connector2 = tokio_rustls::TlsConnector::from(Arc::new(
                                ech_tls_config(proxy, cfg2)?,
                            ));
                            if let Ok(s) = connector2.connect(server_name.clone(), tcp2).await {
                                tls_stream = Some(s);
                            }
                        }
                        if tls_stream.is_none() {
                            crate::ech::degrade(query_name).await;
                            crate::ech::set_last_status(crate::metrics::ECH_REJECTED);
                            tracing::warn!(proxy = %proxy.name, "ECH still rejected, bounded downgrade to plain TLS");
                        }
                    }
                }
            }

            if let Some(s) = tls_stream {
                let ech_status = s.get_ref().1.ech_status();
                let code = match ech_status {
                    rustls::client::EchStatus::Accepted => crate::metrics::ECH_ACCEPTED,
                    rustls::client::EchStatus::Rejected => crate::metrics::ECH_REJECTED,
                    _ => crate::metrics::ECH_NOT_OFFERED,
                };
                crate::ech::set_last_status(code);
                if matches!(ech_status, rustls::client::EchStatus::Accepted) {
                    tracing::info!(proxy = %proxy.name, "ECH accepted, outer SNI encrypted");
                }
                let (ws, _) = tokio_tungstenite::client_async(request, s)
                    .await
                    .context("websocket over ECH TLS")?;
                ws_to_io(ws, 16384)
            } else {
                // 降级：普通 TLS（SNI 明文），新 TCP。
                let tcp3 = TcpStream::connect((&*proxy.server, proxy.port))
                    .await
                    .context("tcp reconnect for plain fallback")?;
                tcp3.set_nodelay(true).ok();
                let connector = if proxy.skip_cert_verify {
                    Some(Connector::Rustls(Arc::new(
                        plain_tls_config(true).context("crypto provider not installed")?,
                    )))
                } else {
                    None
                };
                let (ws, _) = client_async_tls_with_config(request, tcp3, None, connector)
                    .await
                    .context("websocket plain fallback")?;
                ws_to_io(ws, 16384)
            }
        } else {
            let connector = if proxy.skip_cert_verify {
                Some(Connector::Rustls(Arc::new(
                    plain_tls_config(true).context("crypto provider not installed")?,
                )))
            } else {
                None
            };
            let (ws, _) = client_async_tls_with_config(request, tcp, None, connector)
                .await
                .context("websocket connect")?;
            ws_to_io(ws, 16384)
        }
    } else {
        let (ws, _) = client_async_tls_with_config(request, tcp, None, None)
            .await
            .context("websocket connect")?;
        ws_to_io(ws, 16384)
    };

    let mut pumps = vec![ws_pump];
    let mut plain = if let Some(encryption) = &proxy.encryption {
        let enc_config =
            ClientEncryptionConfig::parse(encryption).context("parse encryption config")?;
        let (plain, enc_pump) = encryption::client_handshake(app, &enc_config)
            .await
            .context("client encryption handshake")?;
        pumps.push(enc_pump);
        plain
    } else {
        app
    };

    let header = vless_header(&proxy.uuid, target, command)?;
    plain
        .write_all(&header)
        .await
        .context("write VLESS request header")?;
    plain.flush().await?;

    let mut response = [0u8; 2];
    plain
        .read_exact(&mut response)
        .await
        .context("read VLESS response header")?;
    if response != [0u8, 0u8] {
        bail!("bad VLESS response header {response:?}");
    }
    Ok((Box::new(plain), pumps))
}

/// 直连目标（`DIRECT` 策略）。
///
/// # Errors
///
/// 目标连接失败时返回错误。
pub async fn connect_direct(target: &Target) -> Result<Box<dyn AsyncReadWrite>> {
    let stream = match &target.addr {
        TargetAddr::Domain(domain) => TcpStream::connect((domain.as_str(), target.port)).await,
        TargetAddr::Ip(ip) => TcpStream::connect((*ip, target.port)).await,
    }
    .context("direct connect")?;
    stream.set_nodelay(true).context("set nodelay")?;
    Ok(Box::new(stream))
}

fn vless_header(uuid: &str, target: &Target, command: u8) -> Result<Vec<u8>> {
    let uuid = uuid::Uuid::parse_str(uuid).context("parse uuid")?;
    let mut data = Vec::with_capacity(1 + 16 + 1 + 1 + 2 + 1 + 16);
    data.push(0); // version
    data.extend_from_slice(uuid.as_bytes());
    data.push(0); // addon length
    data.push(command);
    data.extend_from_slice(&target.port.to_be_bytes());
    match &target.addr {
        TargetAddr::Ip(IpAddr::V4(ip)) => {
            data.push(1);
            data.extend_from_slice(&ip.octets());
        }
        TargetAddr::Domain(domain) => {
            let len = u8::try_from(domain.len()).context("target domain too long")?;
            data.push(2);
            data.push(len);
            data.extend_from_slice(domain.as_bytes());
        }
        TargetAddr::Ip(IpAddr::V6(ip)) => {
            data.push(3);
            data.extend_from_slice(&ip.octets());
        }
    }
    Ok(data)
}

fn ws_to_io<S>(mut ws: WebSocketStream<S>, capacity: usize) -> (DuplexStream, JoinHandle<()>)
where
    S: AsyncRead + AsyncWrite + Unpin + Send + 'static,
{
    let (app, pump) = tokio::io::duplex(capacity);
    let (mut pump_reader, mut pump_writer) = tokio::io::split(pump);
    let join = tokio::spawn(async move {
        let mut buffer = vec![0u8; capacity.max(1024)];
        loop {
            tokio::select! {
                message = ws.next() => {
                    match message {
                        Some(Ok(Message::Binary(data))) => {
                            if pump_writer.write_all(&data).await.is_err() { break; }
                        }
                        Some(Ok(Message::Text(text))) => {
                            if pump_writer.write_all(text.as_str().as_bytes()).await.is_err() { break; }
                        }
                        Some(Ok(Message::Ping(data))) => {
                            let _ = ws.send(Message::Pong(data)).await;
                        }
                        Some(Ok(Message::Close(_))) | None => break,
                        Some(Ok(_)) => {}
                        Some(Err(_)) => break,
                    }
                }
                read = pump_reader.read(&mut buffer) => {
                    match read {
                        Ok(0) => {
                            let _ = ws.send(Message::Close(None)).await;
                            break;
                        }
                        Ok(read) => {
                            if ws.send(Message::Binary(buffer[..read].to_vec().into())).await.is_err() { break; }
                        }
                        Err(_) => break,
                    }
                }
            }
        }
        let _ = pump_writer.shutdown().await;
    });
    (app, join)
}

/// 构建启用 ECH 的 TLS 配置。
fn ech_tls_config(proxy: &Proxy, ech_config: rustls::client::EchConfig) -> Result<ClientConfig> {
    let provider = rustls::crypto::CryptoProvider::get_default()
        .context("crypto provider not installed at startup")?
        .clone();
    let builder = ClientConfig::builder_with_provider(provider)
        .with_ech(ech_config.into())
        .context("build ECH TLS config")?;
    Ok(if proxy.skip_cert_verify {
        builder
            .dangerous()
            .with_custom_certificate_verifier(Arc::new(NoVerify))
            .with_no_client_auth()
    } else {
        let mut roots = rustls::RootCertStore::empty();
        roots.add_parsable_certificates(rustls_native_certs::load_native_certs().certs);
        builder.with_root_certificates(roots).with_no_client_auth()
    })
}

/// 普通 TLS 配置（不启用 ECH）。provider 未安装时返回 None，由调用方转为连接错误。
fn plain_tls_config(skip_cert_verify: bool) -> Option<ClientConfig> {
    let provider = rustls::crypto::CryptoProvider::get_default()?.clone();
    let builder = ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .ok()?;
    Some(if skip_cert_verify {
        builder
            .dangerous()
            .with_custom_certificate_verifier(Arc::new(NoVerify))
            .with_no_client_auth()
    } else {
        let mut roots = rustls::RootCertStore::empty();
        roots.add_parsable_certificates(rustls_native_certs::load_native_certs().certs);
        builder.with_root_certificates(roots).with_no_client_auth()
    })
}

/// 仅测试用：跳过证书校验。
#[derive(Debug)]
struct NoVerify;

impl ServerCertVerifier for NoVerify {
    fn verify_server_cert(
        &self,
        _end_entity: &CertificateDer<'_>,
        _intermediates: &[CertificateDer<'_>],
        _server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        Ok(ServerCertVerified::assertion())
    }

    fn verify_tls12_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }

    fn verify_tls13_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        rustls::crypto::CryptoProvider::get_default()
            .map(|provider| {
                provider
                    .signature_verification_algorithms
                    .supported_schemes()
            })
            .unwrap_or_default()
    }
}
