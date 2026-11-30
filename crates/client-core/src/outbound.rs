//! 出站：VLESS/WS/TLS/mlkem 代理出站，以及 DIRECT 直连出站。

use std::{net::IpAddr, sync::Arc, time::Instant};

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
    WebSocketStream, client_async,
    tungstenite::{
        Message,
        http::{HeaderName, HeaderValue, Request},
    },
};
use v2node_proto::encryption::{self, ClientEncryptionConfig};

use crate::{
    capability::{
        CapabilitySecrets, TokenRequest, generate_token, generate_websocket_key, secret_for_proxy,
    },
    ech::{EchState, state_from_rustls},
    metrics::{ConnectionError, ConnectionRecorder, KernelMetrics},
    network,
    profile::{EchMode, EchOpts, Proxy},
    socks5::{Target, TargetAddr},
};

/// 统一出站流类型（代理出站是内存双工流，DIRECT 出站是 TCP 流）。
pub trait AsyncReadWrite: AsyncRead + AsyncWrite + Unpin + Send {}

impl<T: AsyncRead + AsyncWrite + Unpin + Send> AsyncReadWrite for T {}

const VLESS_CMD_TCP: u8 = 1;
const VLESS_CMD_UDP: u8 = 2;
const HTTP_11: &str = "http/1.1";

#[derive(Debug)]
struct ClassifiedError {
    class: ConnectionError,
    source: anyhow::Error,
}

impl std::fmt::Display for ClassifiedError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        self.source.fmt(formatter)
    }
}

impl std::error::Error for ClassifiedError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        self.source.source()
    }
}

fn classified(class: ConnectionError, error: impl Into<anyhow::Error>) -> anyhow::Error {
    anyhow::Error::new(ClassifiedError {
        class,
        source: error.into(),
    })
}

fn error_class(error: &anyhow::Error) -> ConnectionError {
    error
        .downcast_ref::<ClassifiedError>()
        .map_or(ConnectionError::Unknown, |error| error.class)
}

/// 建立到节点的 VLESS TCP 连接。
///
/// # Errors
///
/// WebSocket/TLS 连接失败、加密握手失败或 VLESS 响应头异常时返回错误。
pub async fn connect_proxy(
    proxy: &Proxy,
    target: &Target,
    capability_secrets: &CapabilitySecrets,
    metrics: Arc<KernelMetrics>,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    connect_vless(proxy, target, VLESS_CMD_TCP, capability_secrets, metrics).await
}

/// 建立到节点的 VLESS UDP 连接（`command=2`）。
///
/// # Errors
///
/// WebSocket/TLS 连接失败、加密握手失败或 VLESS 响应头异常时返回错误。
pub async fn connect_proxy_udp(
    proxy: &Proxy,
    target: &Target,
    capability_secrets: &CapabilitySecrets,
    metrics: Arc<KernelMetrics>,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    connect_vless(proxy, target, VLESS_CMD_UDP, capability_secrets, metrics).await
}

async fn connect_vless(
    proxy: &Proxy,
    target: &Target,
    command: u8,
    capability_secrets: &CapabilitySecrets,
    metrics: Arc<KernelMetrics>,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    let mut recorder = ConnectionRecorder::new(metrics, Some(proxy.node_key()), "proxy");
    let result =
        connect_vless_inner(proxy, target, command, capability_secrets, &mut recorder).await;
    match &result {
        Ok(_) => recorder.finish(Ok(())),
        Err(error) => recorder.finish(Err(error_class(error))),
    }
    result
}

async fn connect_vless_inner(
    proxy: &Proxy,
    target: &Target,
    command: u8,
    capability_secrets: &CapabilitySecrets,
    recorder: &mut ConnectionRecorder,
) -> Result<(Box<dyn AsyncReadWrite>, Vec<JoinHandle<()>>)> {
    proxy.validate()?;
    let sni_host = proxy.servername.as_deref().unwrap_or(&proxy.server);
    let (app, ws_pump) = open_websocket(proxy, sni_host, capability_secrets, recorder).await?;
    let mut pumps = vec![ws_pump];
    let vless_started = Instant::now();
    let mut plain = if let Some(encryption) = &proxy.encryption {
        let enc_config = ClientEncryptionConfig::parse(encryption)
            .context("parse encryption config")
            .map_err(|error| classified(ConnectionError::VlessFailed, error))?;
        let (plain, enc_pump) = encryption::client_handshake(app, &enc_config)
            .await
            .context("client encryption handshake")
            .map_err(|error| classified(ConnectionError::VlessFailed, error))?;
        pumps.push(enc_pump);
        plain
    } else {
        app
    };

    let header = vless_header(&proxy.uuid, target, command)
        .map_err(|error| classified(ConnectionError::VlessFailed, error))?;
    plain
        .write_all(&header)
        .await
        .context("write VLESS request header")
        .map_err(|error| classified(ConnectionError::VlessFailed, error))?;
    plain
        .flush()
        .await
        .map_err(|error| classified(ConnectionError::VlessFailed, error))?;

    let mut response = [0u8; 2];
    plain
        .read_exact(&mut response)
        .await
        .context("read VLESS response header")
        .map_err(|error| classified(ConnectionError::VlessFailed, error))?;
    if response != [0u8, 0u8] {
        return Err(classified(
            ConnectionError::VlessFailed,
            anyhow::anyhow!("bad VLESS response header {response:?}"),
        ));
    }
    recorder.set_vless(vless_started.elapsed());
    Ok((Box::new(plain), pumps))
}

async fn open_websocket(
    proxy: &Proxy,
    sni_host: &str,
    capability_secrets: &CapabilitySecrets,
    recorder: &mut ConnectionRecorder,
) -> Result<(DuplexStream, JoinHandle<()>)> {
    if !proxy.tls && proxy.require_alpn {
        return Err(classified(
            ConnectionError::AlpnRejected,
            anyhow::anyhow!("require_alpn needs TLS"),
        ));
    }
    let (stream, ()) = if proxy.tls {
        let stream = establish_tls(proxy, sni_host, recorder).await?;
        (Box::new(stream) as Box<dyn AsyncReadWrite>, ())
    } else {
        let connected = connect_tcp(proxy, recorder).await?;
        (Box::new(connected.stream) as Box<dyn AsyncReadWrite>, ())
    };
    let request = websocket_request(proxy, capability_secrets)?;
    let upgrade_started = Instant::now();
    let result = client_async(request, stream).await;
    let duration = upgrade_started.elapsed();
    match result {
        Ok((websocket, _)) => {
            recorder.set_ws(duration);
            Ok(ws_to_io(websocket, 16384))
        }
        Err(error) => {
            let class = match &error {
                tokio_tungstenite::tungstenite::Error::Http(response)
                    if response.status()
                        == tokio_tungstenite::tungstenite::http::StatusCode::NOT_FOUND =>
                {
                    ConnectionError::CapabilityRejected
                }
                _ => ConnectionError::WsRejected,
            };
            Err(classified(class, error))
        }
    }
}

async fn establish_tls(
    proxy: &Proxy,
    sni_host: &str,
    recorder: &mut ConnectionRecorder,
) -> Result<tokio_rustls::client::TlsStream<TcpStream>> {
    let server_name = ServerName::try_from(sni_host.to_owned())
        .map_err(|error| classified(ConnectionError::TlsFailed, error))?;
    let mode = proxy
        .ech_opts
        .as_ref()
        .map_or(EchMode::Off, EchOpts::effective_mode);
    if mode == EchMode::Off {
        let tcp = connect_tcp(proxy, recorder).await?.stream;
        return tls_handshake(proxy, server_name, tcp, None, recorder).await;
    }

    let query_name = proxy
        .ech_opts
        .as_ref()
        .and_then(|options| options.query_server_name.as_deref())
        .unwrap_or(sni_host);
    let initial = initial_ech_config(
        crate::ech::get_ech_config(query_name, false).await,
        mode,
        recorder,
    )?;
    if initial.is_none() {
        return auto_plain_fallback(proxy, server_name, query_name, recorder).await;
    }

    let mut current = initial;
    let max_attempts = if mode == EchMode::Strict { 0 } else { 1 };
    for attempt in 0..=max_attempts {
        let Some(config) = current.take() else {
            break;
        };
        if attempt > 0 {
            let old_raw = crate::ech::raw_of(query_name).await;
            crate::ech::invalidate(query_name).await;
            match crate::ech::get_ech_config(query_name, true).await {
                Ok(Some(new_config)) => {
                    let new_raw = crate::ech::raw_of(query_name).await;
                    if old_raw.is_some() && old_raw == new_raw {
                        break;
                    }
                    current = Some(new_config);
                }
                Ok(None) | Err(crate::ech::FetchError::NoConfig) => {
                    recorder.set_ech(EchState::NoConfig);
                    break;
                }
                Err(crate::ech::FetchError::FetchFailed) => {
                    recorder.set_ech(EchState::FetchFailed);
                    break;
                }
            }
            let Some(new_config) = current.take() else {
                break;
            };
            let tcp = connect_tcp(proxy, recorder).await?.stream;
            match tls_handshake(proxy, server_name.clone(), tcp, Some(new_config), recorder).await {
                Ok(stream) => return Ok(stream),
                Err(error) => {
                    tracing::warn!(proxy = %proxy.name, %error, "ECH retry failed");
                }
            }
            continue;
        }

        let tcp = match connect_tcp(proxy, recorder).await {
            Ok(connected) => connected.stream,
            Err(error) => return Err(error),
        };
        match tls_handshake(proxy, server_name.clone(), tcp, Some(config), recorder).await {
            Ok(stream) => {
                let status = state_from_rustls(stream.get_ref().1.ech_status());
                recorder.set_ech(status);
                if ech_status_usable(status, mode)? {
                    return Ok(stream);
                }
            }
            Err(error) => {
                recorder.set_ech(EchState::NotOffered);
                tracing::warn!(proxy = %proxy.name, %error, "ECH handshake failed");
                if mode == EchMode::Strict {
                    return Err(error);
                }
            }
        }
    }
    auto_plain_fallback(proxy, server_name, query_name, recorder).await
}

async fn auto_plain_fallback(
    proxy: &Proxy,
    server_name: ServerName<'static>,
    query_name: &str,
    recorder: &mut ConnectionRecorder,
) -> Result<tokio_rustls::client::TlsStream<TcpStream>> {
    recorder.set_ech(EchState::Degraded);
    crate::ech::degrade(query_name).await;
    tracing::warn!(proxy = %proxy.name, "ECH bounded downgrade to plain TLS");
    let tcp = connect_tcp(proxy, recorder).await?.stream;
    tls_handshake(proxy, server_name, tcp, None, recorder).await
}

fn initial_ech_config(
    result: Result<Option<rustls::client::EchConfig>, crate::ech::FetchError>,
    mode: EchMode,
    recorder: &mut ConnectionRecorder,
) -> Result<Option<rustls::client::EchConfig>> {
    match result {
        Ok(config) => Ok(config),
        Err(crate::ech::FetchError::FetchFailed) => {
            recorder.set_ech(EchState::FetchFailed);
            if mode == EchMode::Strict {
                return Err(classified(
                    ConnectionError::EchFetchFailed,
                    anyhow::anyhow!("ECH config fetch failed"),
                ));
            }
            Ok(None)
        }
        Err(crate::ech::FetchError::NoConfig) => {
            recorder.set_ech(EchState::NoConfig);
            if mode == EchMode::Strict {
                return Err(classified(
                    ConnectionError::NoEchConfig,
                    anyhow::anyhow!("ECH config missing"),
                ));
            }
            Ok(None)
        }
    }
}

fn ech_status_usable(status: EchState, mode: EchMode) -> Result<bool> {
    if status.strict_usable() {
        return Ok(true);
    }
    if mode == EchMode::Strict {
        return Err(classified(
            ConnectionError::EchRejected,
            anyhow::anyhow!("strict ECH final state is {}", status.as_str()),
        ));
    }
    Ok(false)
}

async fn connect_tcp(
    proxy: &Proxy,
    recorder: &mut ConnectionRecorder,
) -> Result<network::ConnectedTcp> {
    let result =
        network::connect_tcp(&proxy.server, proxy.port, proxy.happy_eyeballs_config()?).await;
    match result {
        Ok(connected) => {
            recorder.set_dns(connected.timings.dns);
            recorder.set_tcp(connected.timings.tcp);
            recorder.set_address_family(connected.address_family);
            Ok(connected)
        }
        Err(error) => {
            let context = format!("{error:#}");
            let class = if context.contains("resolve ") || context.contains("resolver") {
                ConnectionError::DnsFailed
            } else {
                ConnectionError::ConnectFailed
            };
            Err(classified(class, error))
        }
    }
}

async fn tls_handshake(
    proxy: &Proxy,
    server_name: ServerName<'static>,
    tcp: TcpStream,
    ech_config: Option<rustls::client::EchConfig>,
    recorder: &mut ConnectionRecorder,
) -> Result<tokio_rustls::client::TlsStream<TcpStream>> {
    let config = tls_config(proxy, ech_config)
        .map_err(|error| classified(ConnectionError::TlsFailed, error))?;
    let connector = tokio_rustls::TlsConnector::from(Arc::new(config));
    let started = Instant::now();
    let result = connector.connect(server_name, tcp).await;
    recorder.add_tls(started.elapsed());
    let stream = result.map_err(|error| classified(ConnectionError::TlsFailed, error))?;
    let alpn = validate_alpn(proxy, stream.get_ref().1.alpn_protocol())?;
    if let Some(alpn) = alpn {
        recorder.set_alpn(alpn);
    }
    Ok(stream)
}

fn validate_alpn(proxy: &Proxy, negotiated: Option<&[u8]>) -> Result<Option<&'static str>> {
    match negotiated {
        Some(protocol) if protocol == b"http/1.1" => Ok(Some(HTTP_11)),
        Some(_) => Err(classified(
            ConnectionError::AlpnRejected,
            anyhow::anyhow!("negotiated ALPN is not HTTP/1.1"),
        )),
        None if proxy.require_alpn => Err(classified(
            ConnectionError::AlpnRejected,
            anyhow::anyhow!("endpoint requires ALPN but none was negotiated"),
        )),
        None => Ok(None),
    }
}

/// 为一次握手自行构造最终 Request，并在字段确定后注入 capability token。
fn websocket_request(proxy: &Proxy, capability_secrets: &CapabilitySecrets) -> Result<Request<()>> {
    proxy.validate()?;
    if let Some(metadata) = &proxy.capability {
        metadata.validate()?;
    }
    let secret = secret_for_proxy(proxy.capability.as_ref(), capability_secrets)?;
    if secret.is_some() && !proxy.tls {
        bail!("capability tokens require TLS WebSocket (wss)");
    }

    let path = proxy.ws_path();
    let path = if path.starts_with('/') {
        path.to_owned()
    } else {
        format!("/{path}")
    };
    let host = proxy.ws_host();
    let key = generate_websocket_key()?;
    let scheme = if proxy.tls { "wss" } else { "ws" };
    let uri = format!("{scheme}://{host}{path}");
    let mut builder = Request::builder()
        .method("GET")
        .uri(uri)
        .header("Host", HeaderValue::from_str(&host)?)
        .header("Connection", "Upgrade")
        .header("Upgrade", "websocket")
        .header("Sec-WebSocket-Version", "13")
        .header("Sec-WebSocket-Key", HeaderValue::from_str(&key)?);
    for (name, value) in proxy.effective_http_headers() {
        builder = builder.header(name, HeaderValue::from_str(&value)?);
    }

    if let (Some(metadata), Some(secret)) = (proxy.capability.as_ref(), secret) {
        let scheme = if proxy.tls { "wss" } else { "ws" };
        let token = generate_token(
            &secret,
            metadata,
            TokenRequest {
                method: "GET",
                scheme,
                host: &host,
                raw_request_target: &path,
                sec_websocket_key: &key,
            },
            crate::capability::now_unix()?,
        )?;
        let header_name = HeaderName::from_bytes(metadata.header.as_bytes())?;
        builder = builder.header(header_name, HeaderValue::from_str(&token)?);
    }
    builder
        .body(())
        .map_err(|error| anyhow::anyhow!("build websocket request: {error}"))
}

/// 直连目标（`DIRECT` 策略）。
///
/// # Errors
///
/// 目标连接失败时返回错误。
pub async fn connect_direct(
    target: &Target,
    metrics: Arc<KernelMetrics>,
) -> Result<Box<dyn AsyncReadWrite>> {
    let mut recorder = ConnectionRecorder::new(metrics, None, "direct");
    let result = async {
        let (host, port) = match &target.addr {
            TargetAddr::Domain(domain) => (domain.clone(), target.port),
            TargetAddr::Ip(ip) => (ip.to_string(), target.port),
        };
        let connected = network::connect_tcp(
            host.as_str(),
            port,
            crate::network::HappyEyeballsConfig::default(),
        )
        .await
        .map_err(|error| {
            let context = format!("{error:#}");
            let class = if context.contains("resolve ") || context.contains("resolver") {
                ConnectionError::DnsFailed
            } else {
                ConnectionError::ConnectFailed
            };
            classified(class, error)
        })?;
        recorder.set_dns(connected.timings.dns);
        recorder.set_tcp(connected.timings.tcp);
        recorder.set_address_family(connected.address_family);
        Ok(Box::new(connected.stream) as Box<dyn AsyncReadWrite>)
    }
    .await;
    match &result {
        Ok(_) => recorder.finish(Ok(())),
        Err(error) => recorder.finish(Err(error_class(error))),
    }
    result
}

fn vless_header(uuid: &str, target: &Target, command: u8) -> Result<Vec<u8>> {
    let uuid = uuid::Uuid::parse_str(uuid).context("parse uuid")?;
    let mut data = Vec::with_capacity(1 + 16 + 1 + 1 + 2 + 1 + 16);
    data.push(0);
    data.extend_from_slice(uuid.as_bytes());
    data.push(0);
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
                            if ws.send(Message::Pong(data)).await.is_err() { break; }
                        }
                        Some(Ok(Message::Close(_))) | None => break,
                        Some(Ok(_)) => {}
                        Some(Err(_)) => break,
                    }
                }
                read = pump_reader.read(&mut buffer) => {
                    match read {
                        Ok(0) => {
                            if ws.send(Message::Close(None)).await.is_err() { break; }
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

/// 普通 TLS 与 ECH TLS 共用显式配置构造，始终设置 ALPN。
fn tls_config(
    proxy: &Proxy,
    ech_config: Option<rustls::client::EchConfig>,
) -> Result<ClientConfig> {
    let provider = rustls::crypto::CryptoProvider::get_default()
        .context("crypto provider not installed at startup")?
        .clone();
    let builder = ClientConfig::builder_with_provider(provider);
    let builder = if let Some(config) = ech_config {
        builder
            .with_ech(config.into())
            .context("build ECH TLS config")?
    } else {
        builder
            .with_safe_default_protocol_versions()
            .context("unsafe TLS protocol versions")?
    };
    let mut config = if proxy.skip_cert_verify {
        builder
            .dangerous()
            .with_custom_certificate_verifier(Arc::new(NoVerify))
            .with_no_client_auth()
    } else {
        let mut roots = rustls::RootCertStore::empty();
        roots.add_parsable_certificates(rustls_native_certs::load_native_certs().certs);
        builder.with_root_certificates(roots).with_no_client_auth()
    };
    config.alpn_protocols = proxy.alpn_protocols();
    Ok(config)
}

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

#[cfg(test)]
mod tests {
    use std::collections::HashMap;

    use base64::{Engine as _, engine::general_purpose::STANDARD};

    use super::*;
    use crate::{
        capability::{CapabilitySecretInput, verify_token_binding},
        profile::{CapabilityMetadata, CapabilityMode, HttpHeaders, WsOpts},
    };

    const SECRET: &str = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    fn ensure_provider() {
        static ONCE: std::sync::Once = std::sync::Once::new();
        ONCE.call_once(|| {
            let _ = rustls::crypto::aws_lc_rs::default_provider().install_default();
        });
    }

    fn proxy(mode: CapabilityMode) -> Proxy {
        Proxy {
            name: "hk2".to_owned(),
            kind: "vless".to_owned(),
            server: "hk2.example.com".to_owned(),
            port: 443,
            uuid: "11111111-1111-1111-1111-111111111111".to_owned(),
            network: "ws".to_owned(),
            tls: true,
            servername: Some("hk2.example.com".to_owned()),
            encryption: None,
            ws_opts: Some(WsOpts {
                path: "/cdn-api?x=1".to_owned(),
                headers: HashMap::from([("Host".to_owned(), "HK2.Example.COM.:443".to_owned())]),
            }),
            ech_opts: None,
            alpn: Vec::new(),
            require_alpn: false,
            happy_eyeballs: None,
            http_headers: HttpHeaders::default(),
            capability: Some(CapabilityMetadata {
                mode,
                header: "X-Wxmuma-Capability".to_owned(),
                kid: "k2026-01".to_owned(),
                ttl_sec: 300,
                skew_sec: 120,
                node_id: 10,
                secret_ref: Some("node-10".to_owned()),
            }),
            skip_cert_verify: false,
        }
    }

    fn injected_secrets() -> CapabilitySecrets {
        let secrets = CapabilitySecrets::default();
        secrets
            .replace(vec![CapabilitySecretInput {
                secret_ref: "node-10".to_owned(),
                kid: "k2026-01".to_owned(),
                secret: SECRET.to_owned(),
            }])
            .expect("inject");
        secrets
    }

    #[test]
    fn final_request_fields_and_capability_signature_match() {
        let proxy = proxy(CapabilityMode::Required);
        let secrets = injected_secrets();
        let request = websocket_request(&proxy, &secrets).expect("request");
        assert_eq!(request.method(), "GET");
        assert_eq!(request.uri().scheme_str(), Some("wss"));
        assert_eq!(
            request.uri().authority().map(|value| value.as_str()),
            Some("HK2.Example.COM.:443")
        );
        assert_eq!(
            request.uri().path_and_query().expect("target").as_str(),
            "/cdn-api?x=1"
        );
        assert_eq!(request.headers()["host"], "HK2.Example.COM.:443");
        assert_eq!(request.headers()["connection"], "Upgrade");
        assert_eq!(request.headers()["upgrade"], "websocket");
        assert_eq!(request.headers()["sec-websocket-version"], "13");
        let key = request.headers()["sec-websocket-key"]
            .to_str()
            .expect("key");
        assert_eq!(STANDARD.decode(key).expect("base64").len(), 16);
        assert_eq!(
            request
                .headers()
                .get_all("x-wxmuma-capability")
                .iter()
                .count(),
            1
        );
        assert!(
            request.headers()["user-agent"]
                .to_str()
                .expect("ua")
                .starts_with("McloudClient/")
        );
        let token = request.headers()["x-wxmuma-capability"]
            .to_str()
            .expect("token");
        let secret = secrets.get("node-10").expect("secret");
        verify_token_binding(
            token,
            &secret,
            proxy.capability.as_ref().expect("metadata"),
            TokenRequest {
                method: request.method().as_str(),
                scheme: "wss",
                host: request.headers()["host"].to_str().expect("host"),
                raw_request_target: request.uri().path_and_query().expect("target").as_str(),
                sec_websocket_key: key,
            },
            crate::capability::now_unix().expect("clock"),
            120,
        )
        .expect("signature covers final request");
    }

    #[test]
    fn every_request_gets_a_new_key_and_token() {
        let proxy = proxy(CapabilityMode::Required);
        let secrets = injected_secrets();
        let first = websocket_request(&proxy, &secrets).expect("first");
        let second = websocket_request(&proxy, &secrets).expect("second");
        assert_ne!(
            first.headers()["sec-websocket-key"],
            second.headers()["sec-websocket-key"]
        );
        assert_ne!(
            first.headers()["x-wxmuma-capability"],
            second.headers()["x-wxmuma-capability"]
        );
    }

    #[test]
    fn off_and_optional_without_secret_keep_legacy_request() {
        let secrets = CapabilitySecrets::default();
        for mode in [CapabilityMode::Off, CapabilityMode::Optional] {
            let request = websocket_request(&proxy(mode), &secrets).expect("request");
            assert!(!request.headers().contains_key("x-wxmuma-capability"));
            assert!(request.headers().contains_key("sec-websocket-key"));
        }
    }

    #[test]
    fn required_without_secret_fails_before_connect() {
        let error = websocket_request(
            &proxy(CapabilityMode::Required),
            &CapabilitySecrets::default(),
        )
        .expect_err("required must fail closed");
        assert!(error.to_string().contains("required capability secret"));
    }

    #[test]
    fn header_policy_defaults_and_omission_do_not_impersonate_browser() {
        let mut proxy = proxy(CapabilityMode::Off);
        let request = websocket_request(&proxy, &CapabilitySecrets::default()).expect("request");
        assert!(!request.headers().contains_key("origin"));
        assert!(!request.headers().contains_key("accept-language"));
        assert!(
            !request.headers()["user-agent"]
                .to_str()
                .expect("ua")
                .contains("Chrome")
        );
        proxy.http_headers = HttpHeaders {
            user_agent: None,
            origin: Some("https://client.example".to_owned()),
            accept_language: Some("zh-CN".to_owned()),
        };
        let request = websocket_request(&proxy, &CapabilitySecrets::default()).expect("request");
        assert!(!request.headers().contains_key("user-agent"));
        assert_eq!(request.headers()["origin"], "https://client.example");
        assert_eq!(request.headers()["accept-language"], "zh-CN");
    }

    #[test]
    fn header_whitelist_rejects_protocol_and_injection_headers() {
        for header in [
            "Content-Length",
            "Connection",
            "X-Custom",
            "Sec-WebSocket-Key",
        ] {
            let mut proxy = proxy(CapabilityMode::Off);
            proxy
                .ws_opts
                .as_mut()
                .expect("ws")
                .headers
                .insert(header.to_owned(), "x".to_owned());
            assert!(proxy.validate().is_err(), "{header}");
        }
        let mut proxy = proxy(CapabilityMode::Off);
        proxy.http_headers.origin = Some("https://ok\r\nX-Evil: 1".to_owned());
        assert!(proxy.validate().is_err());
        proxy.http_headers.origin = Some("https://ok\0bad".to_owned());
        assert!(proxy.validate().is_err());
    }

    #[test]
    fn alpn_policy_defaults_and_rejects_unsupported_protocols() {
        let mut proxy = proxy(CapabilityMode::Off);
        assert_eq!(proxy.alpn_protocols(), vec![b"http/1.1".to_vec()]);
        proxy.alpn = vec!["h2".to_owned()];
        assert!(proxy.validate().is_err());
        proxy.alpn = vec!["http/1.1".to_owned(), "http/1.1".to_owned()];
        assert!(proxy.validate().is_err());
    }

    #[test]
    fn missing_alpn_obeys_endpoint_policy() {
        let mut proxy = proxy(CapabilityMode::Off);
        assert!(validate_alpn(&proxy, None).expect("default").is_none());
        proxy.require_alpn = true;
        assert_eq!(
            error_class(&validate_alpn(&proxy, None).expect_err("required")),
            ConnectionError::AlpnRejected
        );
        assert_eq!(
            validate_alpn(&proxy, Some(b"h2"))
                .unwrap_err()
                .downcast_ref::<ClassifiedError>()
                .expect("class")
                .class,
            ConnectionError::AlpnRejected
        );
        assert_eq!(
            validate_alpn(&proxy, Some(b"http/1.1")).expect("h1"),
            Some(HTTP_11)
        );
    }

    #[test]
    fn plain_and_ech_configs_both_advertise_http11() {
        ensure_provider();
        let mut proxy = proxy(CapabilityMode::Off);
        assert_eq!(
            tls_config(&proxy, None).expect("plain").alpn_protocols,
            vec![b"http/1.1".to_vec()]
        );
        let ech = test_ech_config();
        assert_eq!(
            tls_config(&proxy, Some(ech)).expect("ech").alpn_protocols,
            vec![b"http/1.1".to_vec()]
        );
        proxy.alpn = vec!["http/1.1".to_owned()];
        assert_eq!(
            tls_config(&proxy, None).expect("explicit").alpn_protocols,
            vec![b"http/1.1".to_vec()]
        );
    }

    #[test]
    fn strict_ech_fetch_failures_fail_closed_and_record_state() {
        for (error, class, state) in [
            (
                crate::ech::FetchError::FetchFailed,
                ConnectionError::EchFetchFailed,
                EchState::FetchFailed,
            ),
            (
                crate::ech::FetchError::NoConfig,
                ConnectionError::NoEchConfig,
                EchState::NoConfig,
            ),
        ] {
            let metrics = Arc::new(KernelMetrics::default());
            let mut recorder = ConnectionRecorder::new(metrics.clone(), Some(10), "proxy");
            let error = initial_ech_config(Err(error), EchMode::Strict, &mut recorder)
                .expect_err("strict fetch failure");
            assert_eq!(error_class(&error), class);
            recorder.finish(Err(class));
            assert_eq!(
                metrics.connection_snapshot().node_ech_status["10"],
                state.as_str()
            );
        }
    }

    #[test]
    fn strict_ech_rejects_every_non_accepted_final_state() {
        for state in [
            EchState::Rejected,
            EchState::NotOffered,
            EchState::Grease,
            EchState::Offered,
            EchState::Degraded,
            EchState::FetchFailed,
            EchState::NoConfig,
        ] {
            let error = ech_status_usable(state, EchMode::Strict).expect_err("strict final state");
            assert_eq!(error_class(&error), ConnectionError::EchRejected);
            assert!(!ech_status_usable(state, EchMode::Auto).expect("auto fallback"));
        }
        assert!(ech_status_usable(EchState::Accepted, EchMode::Strict).expect("accepted"));
    }

    fn test_ech_config() -> rustls::client::EchConfig {
        let list = STANDARD
            .decode("AED+DQA8AAAgACAxoIJyV36iDlfFRmqE+ho2PxXE0EISPfUUJYKCy6T8VwAIAAEAAQABAAOACWxvY2FsaG9zdAAA")
            .expect("ECH vector");
        rustls::client::EchConfig::new(
            rustls_pki_types::EchConfigListBytes::from(list),
            rustls::crypto::aws_lc_rs::hpke::ALL_SUPPORTED_SUITES,
        )
        .expect("valid test ECH config")
    }
}
