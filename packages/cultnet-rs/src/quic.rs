use std::collections::BTreeMap;
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, mpsc as std_mpsc};
use std::time::Duration;

use anyhow::{Result, anyhow, bail};
use bytes::Bytes;
use cultnet_quic::{
    CULTNET_QUIC_ALPN, DEFAULT_MAX_FRAME_BYTES, PeerId, QuicConfig, QuicConnection, QuicEndpoint,
    RpkIdentity, TrustPolicy, read_framed, write_framed,
};
use tokio::sync::{mpsc as tokio_mpsc, oneshot, watch};

use crate::{
    CultNetMessage, CultNetReconnectPolicy, CultNetTransportChannel, CultNetTransportDelivery,
    CultNetTransportDescriptor, CultNetTransportFrame, CultNetTransportOrdering,
    CultNetTransportProfile, CultNetTransportProtocol, CultNetTransportStats,
    CultNetWireContract, GAMECULT_MEDIA_CHANNEL, GAMECULT_MEDIA_MAX_WIRE_BYTES,
    create_reconnect_policy, decode_cultnet_message_from_slice, encode_cultnet_message_to_vec,
};

pub const CULTNET_QUIC_SCHEME: &str = "cultnet+quic";
pub const CULTNET_QUIC_DEFAULT_MAX_PAYLOAD_BYTES: usize = DEFAULT_MAX_FRAME_BYTES;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultNetQuicEndpoint {
    pub host: String,
    pub port: u16,
    pub peer_id: Option<PeerId>,
}

impl CultNetQuicEndpoint {
    /// Parses a `cultnet+quic://host:port?peer-id=<64-hex>` endpoint, failing closed if `?peer-id=` is missing
    /// or if legacy `?cert-sha256=` is present.
    pub fn parse(endpoint: &str) -> Result<Self> {
        let parsed = Self::parse_allow_unpinned(endpoint)?;
        if parsed.peer_id.is_none() {
            bail!("QUIC endpoint {endpoint:?} is missing required ?peer-id=<64-hex> pin");
        }
        Ok(parsed)
    }

    /// Parses a `cultnet+quic://host:port` endpoint where `?peer-id=<64-hex>` is optional (for callers
    /// supplying an explicit `TrustPolicy` or `ServiceIdentityTrustAnchor`), while still refusing `?cert-sha256=`.
    pub fn parse_allow_unpinned(endpoint: &str) -> Result<Self> {
        parse_cultnet_quic_endpoint_inner(endpoint)
    }

    pub fn uri(&self) -> String {
        let authority = if self.host.contains(':') && !self.host.starts_with('[') {
            format!("[{}]:{}", self.host, self.port)
        } else {
            format!("{}:{}", self.host, self.port)
        };
        match self.peer_id {
            Some(peer_id) => format!("{CULTNET_QUIC_SCHEME}://{authority}?peer-id={}", peer_id.to_hex()),
            None => format!("{CULTNET_QUIC_SCHEME}://{authority}"),
        }
    }

    pub fn socket_addr(&self) -> Result<SocketAddr> {
        let host = if self.host.contains(':') && !self.host.starts_with('[') {
            format!("[{}]", self.host)
        } else {
            self.host.clone()
        };
        format!("{host}:{}", self.port)
            .to_socket_addrs()
            .map_err(|error| anyhow!("Invalid QUIC socket endpoint {}: {error}", self.uri()))?
            .next()
            .ok_or_else(|| anyhow!("QUIC socket endpoint {} did not resolve", self.uri()))
    }

    pub fn server_name(&self) -> &str {
        &self.host
    }
}

pub fn parse_cultnet_quic_endpoint(endpoint: &str) -> Result<CultNetQuicEndpoint> {
    CultNetQuicEndpoint::parse(endpoint)
}

pub fn parse_cultnet_quic_endpoint_allow_unpinned(endpoint: &str) -> Result<CultNetQuicEndpoint> {
    CultNetQuicEndpoint::parse_allow_unpinned(endpoint)
}

fn parse_cultnet_quic_endpoint_inner(endpoint: &str) -> Result<CultNetQuicEndpoint> {
    let trimmed = endpoint.trim();
    let prefix = "cultnet+quic://";
    if trimmed.len() < prefix.len() || !trimmed[..prefix.len()].eq_ignore_ascii_case(prefix) {
        bail!("QUIC endpoint must use the cultnet+quic:// scheme");
    }
    let rest = &trimmed[prefix.len()..];
    if rest.contains('#') {
        bail!("QUIC endpoint must not contain a URL fragment");
    }
    let (authority, query) = match rest.split_once('?') {
        Some((authority, query)) => (authority, Some(query)),
        None => (rest, None),
    };
    if authority.contains('/') {
        bail!("QUIC endpoint must not contain a path");
    }

    let (host, port_text) = if let Some(after_bracket) = authority.strip_prefix('[') {
        let (host, port_rest) = after_bracket
            .split_once(']')
            .ok_or_else(|| anyhow!("QUIC IPv6 endpoint must close the host bracket"))?;
        let port_text = port_rest
            .strip_prefix(':')
            .ok_or_else(|| anyhow!("QUIC endpoint must include a valid port"))?;
        (host.to_string(), port_text)
    } else {
        let (host, port_text) = authority
            .rsplit_once(':')
            .ok_or_else(|| anyhow!("QUIC endpoint must include a host and port"))?;
        if host.contains(':') {
            bail!("QUIC IPv6 endpoint host must be bracketed");
        }
        (host.to_string(), port_text)
    };

    if host.trim().is_empty() {
        bail!("QUIC endpoint host must not be empty");
    }
    let port = port_text
        .parse::<u16>()
        .map_err(|error| anyhow!("QUIC endpoint must include a valid port: {error}"))?;
    if port == 0 {
        bail!("QUIC endpoint port must be greater than zero");
    }

    let mut peer_id = None;
    if let Some(query) = query {
        if query.is_empty() {
            bail!("QUIC endpoint query string must not be empty");
        }
        for pair in query.split('&') {
            let (key, value) = pair
                .split_once('=')
                .ok_or_else(|| anyhow!("QUIC endpoint query parameter {pair:?} must be key=value"))?;
            match key {
                "cert-sha256" => {
                    bail!("legacy ?cert-sha256= pinning is refused; use ?peer-id=<64-hex>");
                }
                "peer-id" => {
                    if peer_id.is_some() {
                        bail!("QUIC endpoint must not specify ?peer-id= more than once");
                    }
                    let parsed = PeerId::from_hex(value).map_err(|error| {
                        anyhow!("QUIC endpoint ?peer-id= is invalid: {error}")
                    })?;
                    peer_id = Some(parsed);
                }
                other => {
                    bail!("unsupported QUIC endpoint query parameter {other:?}");
                }
            }
        }
    }

    Ok(CultNetQuicEndpoint {
        host,
        port,
        peer_id,
    })
}

#[derive(Clone, Debug)]
pub struct CultNetQuicSocketOptions {
    pub bind_host: Option<String>,
    pub bind_port: u16,
    pub identity: Option<Arc<RpkIdentity>>,
    pub trust_policy: Option<TrustPolicy>,
    pub alpn: Option<Vec<u8>>,
    pub max_frame_bytes: usize,
    pub max_idle_timeout: Option<Duration>,
    pub keep_alive_interval: Option<Duration>,
    pub transport_id: Option<String>,
    pub max_payload_bytes: Option<u32>,
    pub media_delivery: Option<CultNetTransportDelivery>,
    pub reconnect_policy: Option<CultNetReconnectPolicy>,
}

impl Default for CultNetQuicSocketOptions {
    fn default() -> Self {
        Self {
            bind_host: None,
            bind_port: 0,
            identity: None,
            trust_policy: None,
            alpn: None,
            max_frame_bytes: CULTNET_QUIC_DEFAULT_MAX_PAYLOAD_BYTES,
            max_idle_timeout: Some(Duration::from_secs(30)),
            keep_alive_interval: Some(Duration::from_secs(5)),
            transport_id: None,
            max_payload_bytes: None,
            media_delivery: None,
            reconnect_policy: None,
        }
    }
}

#[derive(Clone, Debug)]
pub struct CultNetQuicClientOptions {
    pub socket_options: CultNetQuicSocketOptions,
    pub connect_timeout: Duration,
}

impl Default for CultNetQuicClientOptions {
    fn default() -> Self {
        Self {
            socket_options: CultNetQuicSocketOptions::default(),
            connect_timeout: Duration::from_secs(5),
        }
    }
}

#[derive(Clone, Debug)]
pub struct CultNetQuicServerHubOptions {
    pub runtime_id: String,
    pub bind_host: Option<String>,
    pub bind_port: u16,
    pub identity: Option<Arc<RpkIdentity>>,
    pub client_trust: Option<TrustPolicy>,
    pub alpn: Option<Vec<u8>>,
    pub max_peers: usize,
    pub max_frame_bytes: usize,
    pub max_idle_timeout: Option<Duration>,
    pub keep_alive_interval: Option<Duration>,
    pub transport_id: Option<String>,
    pub max_payload_bytes: Option<u32>,
    pub media_delivery: Option<CultNetTransportDelivery>,
}

impl CultNetQuicServerHubOptions {
    pub fn new(runtime_id: impl Into<String>) -> Self {
        Self {
            runtime_id: runtime_id.into(),
            bind_host: None,
            bind_port: 0,
            identity: None,
            client_trust: None,
            alpn: None,
            max_peers: 256,
            max_frame_bytes: CULTNET_QUIC_DEFAULT_MAX_PAYLOAD_BYTES,
            max_idle_timeout: Some(Duration::from_secs(30)),
            keep_alive_interval: Some(Duration::from_secs(5)),
            transport_id: None,
            max_payload_bytes: None,
            media_delivery: None,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct QuicTransportProfileOptions {
    pub transport_id: Option<String>,
    pub host: Option<String>,
    pub port: Option<u16>,
    pub max_payload_bytes: Option<u32>,
    pub reconnect_policy: Option<CultNetReconnectPolicy>,
    pub media_delivery: Option<CultNetTransportDelivery>,
}

fn channel_payload_limit(channel_id: &str, session_limit: Option<usize>) -> Option<usize> {
    if channel_id == GAMECULT_MEDIA_CHANNEL {
        Some(session_limit.map_or(GAMECULT_MEDIA_MAX_WIRE_BYTES, |limit| {
            limit.min(GAMECULT_MEDIA_MAX_WIRE_BYTES)
        }))
    } else {
        session_limit
    }
}

pub fn create_quic_transport_profile(
    runtime_id: impl Into<String>,
    options: QuicTransportProfileOptions,
) -> CultNetTransportProfile {
    CultNetTransportProfile {
        schema_version: "cultnet.transport_profile.v0".to_string(),
        runtime_id: runtime_id.into(),
        transports: vec![CultNetTransportDescriptor {
            transport_id: options.transport_id.unwrap_or_else(|| "quic".to_string()),
            protocol: CultNetTransportProtocol::Quic,
            host: options.host,
            port: options.port,
            path: None,
            discovery_group: None,
            wire_contracts: Some(vec!["cultnet.schema.v0".to_string()]),
            reconnect_policy: Some(
                options
                    .reconnect_policy
                    .unwrap_or_else(|| create_reconnect_policy(Default::default())),
            ),
            channels: vec![
                CultNetTransportChannel {
                    channel_id: "schema".to_string(),
                    delivery: CultNetTransportDelivery::Reliable,
                    ordering: CultNetTransportOrdering::Ordered,
                    max_payload_bytes: options.max_payload_bytes,
                    max_fragment_bytes: None,
                    max_pending_reliable_packets: None,
                    reliable_expire_after_ms: None,
                },
                CultNetTransportChannel {
                    channel_id: "latest".to_string(),
                    delivery: CultNetTransportDelivery::Unreliable,
                    ordering: CultNetTransportOrdering::Sequenced,
                    max_payload_bytes: options.max_payload_bytes,
                    max_fragment_bytes: None,
                    max_pending_reliable_packets: None,
                    reliable_expire_after_ms: None,
                },
                CultNetTransportChannel {
                    channel_id: "realtime".to_string(),
                    delivery: CultNetTransportDelivery::Unreliable,
                    ordering: CultNetTransportOrdering::Unordered,
                    max_payload_bytes: options.max_payload_bytes,
                    max_fragment_bytes: None,
                    max_pending_reliable_packets: None,
                    reliable_expire_after_ms: None,
                },
                CultNetTransportChannel {
                    channel_id: GAMECULT_MEDIA_CHANNEL.to_string(),
                    delivery: options
                        .media_delivery
                        .unwrap_or(CultNetTransportDelivery::Unreliable),
                    ordering: CultNetTransportOrdering::Unordered,
                    max_payload_bytes: channel_payload_limit(
                        GAMECULT_MEDIA_CHANNEL,
                        options.max_payload_bytes.map(|limit| limit as usize),
                    )
                    .map(|limit| limit as u32),
                    max_fragment_bytes: None,
                    max_pending_reliable_packets: None,
                    reliable_expire_after_ms: None,
                },
            ],
        }],
    }
}

fn build_quic_config(
    alpn: Option<&[u8]>,
    max_idle_timeout: Option<Duration>,
    keep_alive_interval: Option<Duration>,
) -> QuicConfig {
    let mut cfg = QuicConfig::default();
    if let Some(alpn) = alpn {
        cfg.alpn = alpn.to_vec();
    } else {
        cfg.alpn = CULTNET_QUIC_ALPN.to_vec();
    }
    cfg.max_idle_timeout = max_idle_timeout;
    cfg.keep_alive_interval = keep_alive_interval;
    cfg
}

fn client_bind_ip(remote_addr: SocketAddr) -> IpAddr {
    match remote_addr {
        SocketAddr::V4(v4) if v4.ip().is_loopback() => IpAddr::V4(Ipv4Addr::LOCALHOST),
        SocketAddr::V4(_) => IpAddr::V4(Ipv4Addr::UNSPECIFIED),
        SocketAddr::V6(_) => IpAddr::V6(Ipv6Addr::UNSPECIFIED),
    }
}

fn resolve_bind_addr(host: Option<&str>, port: u16, default_ip: IpAddr) -> Result<SocketAddr> {
    match host {
        Some(host) => {
            let formatted = if host.contains(':') && !host.starts_with('[') {
                format!("[{host}]:{port}")
            } else {
                format!("{host}:{port}")
            };
            formatted
                .to_socket_addrs()
                .map_err(|error| anyhow!("invalid QUIC bind address {formatted:?}: {error}"))?
                .next()
                .ok_or_else(|| anyhow!("QUIC bind address {formatted:?} did not resolve"))
        }
        None => Ok(SocketAddr::new(default_ip, port)),
    }
}

fn create_scoped_runtime(name: &str) -> Result<tokio::runtime::Runtime> {
    tokio::runtime::Builder::new_multi_thread()
        .worker_threads(2)
        .enable_all()
        .thread_name(name)
        .build()
        .map_err(|error| anyhow!("failed to build scoped tokio runtime: {error}"))
}

fn resolve_client_trust(
    endpoint: &CultNetQuicEndpoint,
    explicit: Option<TrustPolicy>,
) -> Result<(TrustPolicy, Option<PeerId>)> {
    match (endpoint.peer_id, explicit) {
        (Some(pinned), None) => Ok((TrustPolicy::Pinned(pinned), Some(pinned))),
        (Some(pinned), Some(TrustPolicy::Pinned(explicit_pin))) => {
            if pinned != explicit_pin {
                bail!(
                    "QUIC endpoint ?peer-id={} disagrees with explicit pinned PeerId {}",
                    pinned,
                    explicit_pin
                );
            }
            Ok((TrustPolicy::Pinned(pinned), Some(pinned)))
        }
        (Some(pinned), Some(policy @ TrustPolicy::AllowList(_))) => {
            if !policy.is_allowed(pinned) {
                bail!("QUIC endpoint ?peer-id={pinned} is not in explicit TrustPolicy allowlist");
            }
            Ok((TrustPolicy::Pinned(pinned), Some(pinned)))
        }
        (Some(pinned), Some(TrustPolicy::AllowAnyRpk)) => {
            Ok((TrustPolicy::Pinned(pinned), Some(pinned)))
        }
        (None, Some(policy)) => {
            let expected = match &policy {
                TrustPolicy::Pinned(pin) => Some(*pin),
                _ => None,
            };
            Ok((policy, expected))
        }
        (None, None) => {
            bail!("QUIC client connection requires ?peer-id=<64-hex> or an explicit TrustPolicy")
        }
    }
}

fn is_reliable_channel(profile: &CultNetTransportProfile, channel_id: &str) -> bool {
    profile
        .transports
        .first()
        .and_then(|descriptor| {
            descriptor
                .channels
                .iter()
                .find(|channel| channel.channel_id == channel_id)
        })
        .map(|channel| channel.delivery == CultNetTransportDelivery::Reliable)
        .unwrap_or(channel_id == "schema")
}

enum PeerCmd {
    SendReliable(Vec<u8>, oneshot::Sender<Result<()>>),
    SendDatagram(Bytes, oneshot::Sender<Result<()>>),
    Flush(Duration, oneshot::Sender<Result<()>>),
    Close(Vec<u8>, oneshot::Sender<()>),
}

pub struct CultNetQuicReliableFlush {
    rx: oneshot::Receiver<Result<()>>,
}

impl CultNetQuicReliableFlush {
    pub fn try_poll(&mut self) -> Option<Result<()>> {
        match self.rx.try_recv() {
            Ok(result) => Some(result),
            Err(oneshot::error::TryRecvError::Empty) => None,
            Err(oneshot::error::TryRecvError::Closed) => {
                Some(Err(anyhow!("QUIC flush acknowledgement dropped")))
            }
        }
    }
}

enum ClientInbound {
    Frame(CultNetTransportFrame),
    Disconnected(Vec<u8>),
}

/// Synchronous CultNet QUIC client transport wrapping `cultnet_quic::QuicEndpoint` & `QuicConnection`
/// over a scoped Tokio runtime (shut down cleanly on Drop with zero leaked threads).
pub struct CultNetQuicTransportConnection {
    runtime: Option<tokio::runtime::Runtime>,
    endpoint: QuicEndpoint,
    connection: QuicConnection,
    local_addr: SocketAddr,
    local_peer_id: PeerId,
    remote_addr: SocketAddr,
    remote_peer_id: PeerId,
    pub profile: CultNetTransportProfile,
    outbound_tx: tokio_mpsc::UnboundedSender<PeerCmd>,
    inbound_rx: std_mpsc::Receiver<ClientInbound>,
    connected: Arc<AtomicBool>,
    disconnect_reason: Option<Vec<u8>>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    shutdown_tx: watch::Sender<bool>,
    driver_task: Option<tokio::task::JoinHandle<()>>,
}

impl CultNetQuicTransportConnection {
    pub fn connect(
        runtime_id: impl Into<String>,
        endpoint: &CultNetQuicEndpoint,
        options: CultNetQuicClientOptions,
    ) -> Result<Self> {
        let runtime_id = runtime_id.into();
        if runtime_id.trim().is_empty() {
            bail!("runtime_id must be non-empty");
        }
        if options.socket_options.max_frame_bytes == 0 {
            bail!("max_frame_bytes must be greater than zero");
        }

        let remote_addr = endpoint.socket_addr()?;
        let (trust_policy, expected_peer) =
            resolve_client_trust(endpoint, options.socket_options.trust_policy.clone())?;
        let identity = match options.socket_options.identity.clone() {
            Some(id) => id,
            None => Arc::new(RpkIdentity::generate()?),
        };
        let bind_addr = resolve_bind_addr(
            options.socket_options.bind_host.as_deref(),
            options.socket_options.bind_port,
            client_bind_ip(remote_addr),
        )?;
        let quic_cfg = build_quic_config(
            options.socket_options.alpn.as_deref(),
            options.socket_options.max_idle_timeout,
            options.socket_options.keep_alive_interval,
        );

        let rt = create_scoped_runtime("cultnet-quic-client")?;
        let (quic_endpoint, connection) = rt.block_on(async {
            let ep = QuicEndpoint::bind_client(bind_addr, Arc::clone(&identity), trust_policy, quic_cfg)?;
            let connect_fut = ep.connect(remote_addr, endpoint.server_name(), expected_peer);
            let conn = tokio::time::timeout(options.connect_timeout, connect_fut)
                .await
                .map_err(|_| {
                    anyhow!(
                        "timed out connecting QUIC client {runtime_id} to {}",
                        endpoint.uri()
                    )
                })??;
            Ok::<_, anyhow::Error>((ep, conn))
        })?;

        let local_addr = quic_endpoint.local_addr()?;
        let local_peer_id = quic_endpoint.local_peer_id();
        let remote_peer_id = connection.remote_peer_id();
        let remote_addr = connection.remote_addr();
        let max_payload_bytes = options
            .socket_options
            .max_payload_bytes
            .or(Some(options.socket_options.max_frame_bytes as u32));
        let profile = create_quic_transport_profile(
            runtime_id,
            QuicTransportProfileOptions {
                transport_id: options.socket_options.transport_id,
                host: Some(local_addr.ip().to_string()),
                port: Some(local_addr.port()),
                max_payload_bytes,
                reconnect_policy: options.socket_options.reconnect_policy,
                media_delivery: options.socket_options.media_delivery,
            },
        );

        let (outbound_tx, outbound_rx) = tokio_mpsc::unbounded_channel();
        let (inbound_tx, inbound_rx) = std_mpsc::channel();
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let connected = Arc::new(AtomicBool::new(true));
        let stats = Arc::new(Mutex::new(CultNetTransportStats::default()));

        let driver_task = rt.spawn(run_client_driver(
            connection.clone(),
            options.socket_options.max_frame_bytes,
            outbound_rx,
            inbound_tx,
            Arc::clone(&connected),
            Arc::clone(&stats),
            shutdown_rx,
        ));

        Ok(Self {
            runtime: Some(rt),
            endpoint: quic_endpoint,
            connection,
            local_addr,
            local_peer_id,
            remote_addr,
            remote_peer_id,
            profile,
            outbound_tx,
            inbound_rx,
            connected,
            disconnect_reason: None,
            stats,
            shutdown_tx,
            driver_task: Some(driver_task),
        })
    }

    pub fn connect_endpoint_str(
        runtime_id: impl Into<String>,
        endpoint: &str,
        options: CultNetQuicClientOptions,
    ) -> Result<Self> {
        let parsed = if options.socket_options.trust_policy.is_some() {
            CultNetQuicEndpoint::parse_allow_unpinned(endpoint)?
        } else {
            CultNetQuicEndpoint::parse(endpoint)?
        };
        Self::connect(runtime_id, &parsed, options)
    }

    pub fn local_addr(&self) -> Result<SocketAddr> {
        Ok(self.local_addr)
    }

    pub fn local_peer_id(&self) -> PeerId {
        self.local_peer_id
    }

    pub fn remote_addr(&self) -> SocketAddr {
        self.remote_addr
    }

    pub fn remote_peer_id(&self) -> PeerId {
        self.remote_peer_id
    }

    pub fn connected(&self) -> bool {
        self.connected.load(Ordering::SeqCst)
    }

    pub fn max_datagram_size(&self) -> Option<usize> {
        self.connection.max_datagram_size()
    }

    pub fn stats(&self) -> CultNetTransportStats {
        self.stats
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .clone()
    }

    pub fn disconnect_reason(&self) -> Option<&[u8]> {
        self.disconnect_reason.as_deref()
    }

    pub fn send(&mut self, channel_id: &str, payload: Vec<u8>) -> Result<()> {
        if !self.connected() {
            bail!("QUIC transport connection is closed");
        }
        let reliable = is_reliable_channel(&self.profile, channel_id);
        let (ack_tx, ack_rx) = oneshot::channel();
        let cmd = if reliable {
            PeerCmd::SendReliable(payload, ack_tx)
        } else {
            PeerCmd::SendDatagram(Bytes::from(payload), ack_tx)
        };
        self.outbound_tx
            .send(cmd)
            .map_err(|_| anyhow!("QUIC connection driver stopped"))?;
        let Some(rt) = self.runtime.as_ref() else {
            bail!("QUIC runtime already shut down");
        };
        rt.block_on(ack_rx)
            .map_err(|_| anyhow!("QUIC send acknowledgement dropped"))?
    }

    pub fn send_datagram(&mut self, payload: Vec<u8>) -> Result<()> {
        self.send(GAMECULT_MEDIA_CHANNEL, payload)
    }

    pub fn send_schema_message(&mut self, message: &CultNetMessage) -> Result<()> {
        let payload = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0)?;
        self.send("schema", payload)
    }

    pub fn begin_flush_reliable(&mut self, timeout: Duration) -> Result<CultNetQuicReliableFlush> {
        if !self.connected() {
            bail!("QUIC transport connection is closed");
        }
        let (ack_tx, ack_rx) = oneshot::channel();
        self.outbound_tx
            .send(PeerCmd::Flush(timeout, ack_tx))
            .map_err(|_| anyhow!("QUIC connection driver stopped"))?;
        Ok(CultNetQuicReliableFlush { rx: ack_rx })
    }

    pub fn flush_reliable(&mut self, timeout: Duration) -> Result<()> {
        let flush = self.begin_flush_reliable(timeout)?;
        let Some(rt) = self.runtime.as_ref() else {
            bail!("QUIC runtime already shut down");
        };
        rt.block_on(async {
            tokio::time::timeout(timeout, flush.rx)
                .await
                .map_err(|_| anyhow!("QUIC reliable flush timed out"))?
                .map_err(|_| anyhow!("QUIC flush acknowledgement dropped"))?
        })
    }

    pub fn receive_once(&mut self) -> Result<Option<CultNetTransportFrame>> {
        loop {
            match self.inbound_rx.try_recv() {
                Ok(ClientInbound::Frame(frame)) => return Ok(Some(frame)),
                Ok(ClientInbound::Disconnected(reason)) => {
                    self.connected.store(false, Ordering::SeqCst);
                    self.disconnect_reason = Some(reason);
                }
                Err(std_mpsc::TryRecvError::Empty) => return Ok(None),
                Err(std_mpsc::TryRecvError::Disconnected) => {
                    self.connected.store(false, Ordering::SeqCst);
                    return Ok(None);
                }
            }
        }
    }

    pub fn receive_once_timeout(&mut self, timeout: Duration) -> Result<Option<CultNetTransportFrame>> {
        if let Some(frame) = self.receive_once()? {
            return Ok(Some(frame));
        }
        if !self.connected() {
            return Ok(None);
        }
        match self.inbound_rx.recv_timeout(timeout) {
            Ok(ClientInbound::Frame(frame)) => Ok(Some(frame)),
            Ok(ClientInbound::Disconnected(reason)) => {
                self.connected.store(false, Ordering::SeqCst);
                self.disconnect_reason = Some(reason);
                Ok(None)
            }
            Err(std_mpsc::RecvTimeoutError::Timeout) => Ok(None),
            Err(std_mpsc::RecvTimeoutError::Disconnected) => {
                self.connected.store(false, Ordering::SeqCst);
                Ok(None)
            }
        }
    }

    pub fn receive_schema_message_once(&mut self) -> Result<Option<CultNetMessage>> {
        let Some(frame) = self.receive_once()? else {
            return Ok(None);
        };
        if frame.channel_id != "schema" {
            bail!(
                "Expected QUIC schema frame, received channel {}",
                frame.channel_id
            );
        }
        Ok(Some(decode_cultnet_message_from_slice(
            &frame.payload,
            CultNetWireContract::CultNetSchemaV0,
        )?))
    }

    pub fn disconnect(&mut self, reason: Vec<u8>) -> Result<()> {
        if !self.connected.swap(false, Ordering::SeqCst) {
            return Ok(());
        }
        self.disconnect_reason = Some(reason.clone());
        let (ack_tx, ack_rx) = oneshot::channel();
        if self.outbound_tx.send(PeerCmd::Close(reason, ack_tx)).is_ok() {
            if let Some(rt) = self.runtime.as_ref() {
                let _ = rt.block_on(async {
                    let _ = tokio::time::timeout(Duration::from_millis(500), ack_rx).await;
                    let _ = tokio::time::timeout(Duration::from_millis(500), self.endpoint.wait_idle()).await;
                });
            }
        }
        Ok(())
    }
}

impl Drop for CultNetQuicTransportConnection {
    fn drop(&mut self) {
        let _ = self.shutdown_tx.send(true);
        self.connection.close(0, b"drop");
        self.endpoint.close(0, b"drop");
        let task = self.driver_task.take();
        if let Some(rt) = self.runtime.take() {
            if tokio::runtime::Handle::try_current().is_err() {
                rt.block_on(async {
                    if let Some(handle) = task {
                        let _ = tokio::time::timeout(Duration::from_millis(500), handle).await;
                    }
                    let _ = tokio::time::timeout(Duration::from_millis(500), self.endpoint.wait_idle()).await;
                });
                rt.shutdown_timeout(Duration::from_secs(2));
            } else {
                rt.shutdown_background();
            }
        }
    }
}

async fn run_connection_driver(
    conn: QuicConnection,
    max_frame_bytes: usize,
    mut cmd_rx: tokio_mpsc::UnboundedReceiver<PeerCmd>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    mut shutdown_rx: watch::Receiver<bool>,
    mut on_frame: impl FnMut(CultNetTransportFrame),
) -> Vec<u8> {
    let (stream_frame_tx, mut stream_frame_rx) = tokio_mpsc::unbounded_channel::<Vec<u8>>();
    let mut reader_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    let mut flush_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    let mut schema_send = None;

    let close_reason = loop {
        tokio::select! {
            biased;
            _ = shutdown_rx.changed() => {
                if *shutdown_rx.borrow() {
                    conn.close(0, b"shutdown");
                    break b"shutdown".to_vec();
                }
            }
            Some(payload) = stream_frame_rx.recv() => {
                record_received_frame(&stats, "schema", payload, &mut on_frame);
            }
            accepted = conn.accept_bi() => {
                match accepted {
                    Ok((send, mut recv)) => {
                        if schema_send.is_none() {
                            schema_send = Some(send);
                        }
                        reader_tasks.retain(|handle| !handle.is_finished());
                        let tx = stream_frame_tx.clone();
                        reader_tasks.push(tokio::spawn(async move {
                            while let Ok(Some(frame)) = read_framed(&mut recv, max_frame_bytes).await {
                                if tx.send(frame).is_err() {
                                    break;
                                }
                            }
                        }));
                    }
                    Err(err) => break err.to_string().into_bytes(),
                }
            }
            datagram = conn.recv_datagram() => {
                match datagram {
                    Ok(bytes) => {
                        record_received_frame(&stats, GAMECULT_MEDIA_CHANNEL, bytes.to_vec(), &mut on_frame);
                    }
                    Err(err) => {
                        while let Ok((send, mut recv)) = conn.accept_bi().await {
                            drop(send);
                            reader_tasks.retain(|handle| !handle.is_finished());
                            let tx = stream_frame_tx.clone();
                            reader_tasks.push(tokio::spawn(async move {
                                while let Ok(Some(frame)) = read_framed(&mut recv, max_frame_bytes).await {
                                    if tx.send(frame).is_err() {
                                        break;
                                    }
                                }
                            }));
                        }
                        break err.to_string().into_bytes();
                    }
                }
            }
            cmd = cmd_rx.recv() => {
                match cmd {
                    Some(PeerCmd::SendReliable(payload, ack_tx)) => {
                        if payload.len() > max_frame_bytes {
                            let _ = ack_tx.send(Err(anyhow!(
                                "QUIC schema frame {} bytes exceeds max_frame_bytes {}",
                                payload.len(),
                                max_frame_bytes
                            )));
                            continue;
                        }
                        if schema_send.is_none() {
                            match conn.open_bi().await {
                                Ok((send, mut recv)) => {
                                    schema_send = Some(send);
                                    reader_tasks.retain(|handle| !handle.is_finished());
                                    let tx = stream_frame_tx.clone();
                                    reader_tasks.push(tokio::spawn(async move {
                                        while let Ok(Some(frame)) =
                                            read_framed(&mut recv, max_frame_bytes).await
                                        {
                                            if tx.send(frame).is_err() {
                                                break;
                                            }
                                        }
                                    }));
                                }
                                Err(error) => {
                                    let _ = ack_tx.send(Err(error.into()));
                                    continue;
                                }
                            }
                        }
                        let send = schema_send.as_mut().expect("schema_send initialized");
                        let res = write_framed(send, &payload).await;
                        if res.is_ok() {
                            if let Ok(mut s) = stats.lock() {
                                s.frames_sent += 1;
                                s.bytes_sent += payload.len() as u64;
                            }
                        } else {
                            schema_send = None;
                        }
                        let _ = ack_tx.send(res.map_err(Into::into));
                    }
                    Some(PeerCmd::SendDatagram(payload, ack_tx)) => {
                        let len = payload.len();
                        let res = conn.send_datagram(payload);
                        if res.is_ok() {
                            if let Ok(mut s) = stats.lock() {
                                s.frames_sent += 1;
                                s.bytes_sent += len as u64;
                            }
                        }
                        let _ = ack_tx.send(res.map_err(Into::into));
                    }
                    Some(PeerCmd::Flush(timeout, ack_tx)) => {
                        if let Some(mut send) = schema_send.take() {
                            let finish_res = send.finish();
                            flush_tasks.retain(|handle| !handle.is_finished());
                            flush_tasks.push(tokio::spawn(async move {
                                let res = match finish_res {
                                    Ok(()) => match tokio::time::timeout(timeout, send.stopped()).await {
                                        Ok(Ok(None)) => Ok(()),
                                        Ok(Ok(Some(code))) => Err(anyhow!(
                                            "QUIC reliable stream stopped by peer with code {code}"
                                        )),
                                        Ok(Err(error)) => {
                                            Err(anyhow!("QUIC reliable stream flush failed: {error}"))
                                        }
                                        Err(_) => Err(anyhow!("QUIC reliable flush timed out")),
                                    },
                                    Err(error) => {
                                        Err(anyhow!("QUIC reliable stream finish failed: {error}"))
                                    }
                                };
                                let _ = ack_tx.send(res);
                            }));
                        } else {
                            let _ = ack_tx.send(Ok(()));
                        }
                    }
                    Some(PeerCmd::Close(reason, ack_tx)) => {
                        conn.close(0, &reason);
                        let _ = ack_tx.send(());
                        break reason;
                    }
                    None => break b"closed".to_vec(),
                }
            }
            err = conn.closed() => {
                while let Ok((send, mut recv)) = conn.accept_bi().await {
                    drop(send);
                    reader_tasks.retain(|handle| !handle.is_finished());
                    let tx = stream_frame_tx.clone();
                    reader_tasks.push(tokio::spawn(async move {
                        while let Ok(Some(frame)) = read_framed(&mut recv, max_frame_bytes).await {
                            if tx.send(frame).is_err() {
                                break;
                            }
                        }
                    }));
                }
                break err.to_string().into_bytes();
            }
        }
    };

    drop(stream_frame_tx);
    for handle in flush_tasks {
        handle.abort();
    }
    for handle in reader_tasks {
        let _ = tokio::time::timeout(Duration::from_millis(100), handle).await;
    }
    while let Ok(payload) = stream_frame_rx.try_recv() {
        record_received_frame(&stats, "schema", payload, &mut on_frame);
    }
    close_reason
}

fn record_received_frame(
    stats: &Arc<Mutex<CultNetTransportStats>>,
    channel_id: &str,
    payload: Vec<u8>,
    on_frame: &mut impl FnMut(CultNetTransportFrame),
) {
    if let Ok(mut s) = stats.lock() {
        s.frames_received += 1;
        s.bytes_received += payload.len() as u64;
    }
    on_frame(CultNetTransportFrame {
        channel_id: channel_id.to_string(),
        payload,
    });
}

async fn run_client_driver(
    conn: QuicConnection,
    max_frame_bytes: usize,
    outbound_rx: tokio_mpsc::UnboundedReceiver<PeerCmd>,
    inbound_tx: std_mpsc::Sender<ClientInbound>,
    connected: Arc<AtomicBool>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    shutdown_rx: watch::Receiver<bool>,
) {
    let close_reason = run_connection_driver(conn, max_frame_bytes, outbound_rx, stats, shutdown_rx, |frame| {
        let _ = inbound_tx.send(ClientInbound::Frame(frame));
    })
    .await;
    connected.store(false, Ordering::SeqCst);
    let _ = inbound_tx.send(ClientInbound::Disconnected(close_reason));
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultNetQuicServerSessionContext {
    pub remote_addr: SocketAddr,
    pub remote_peer_id: PeerId,
    pub session_generation: u64,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum CultNetQuicServerEvent {
    Connected {
        session: CultNetQuicServerSessionContext,
    },
    Frame {
        session: CultNetQuicServerSessionContext,
        frame: CultNetTransportFrame,
    },
    Disconnected {
        session: CultNetQuicServerSessionContext,
        reason: Vec<u8>,
    },
}

struct ServerPeerHandle {
    context: CultNetQuicServerSessionContext,
    cmd_tx: tokio_mpsc::UnboundedSender<PeerCmd>,
}

/// Multi-peer QUIC server listener wrapping `cultnet_quic::QuicEndpoint` over a scoped Tokio runtime.
pub struct CultNetQuicServerHub {
    runtime: Option<tokio::runtime::Runtime>,
    endpoint: QuicEndpoint,
    local_addr: SocketAddr,
    local_peer_id: PeerId,
    endpoint_uri: String,
    pub profile: CultNetTransportProfile,
    events_rx: std_mpsc::Receiver<CultNetQuicServerEvent>,
    peers: Arc<Mutex<BTreeMap<u64, ServerPeerHandle>>>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    shutdown_tx: watch::Sender<bool>,
    accept_task: Option<tokio::task::JoinHandle<()>>,
}

impl CultNetQuicServerHub {
    pub fn new(options: CultNetQuicServerHubOptions) -> Result<Self> {
        if options.runtime_id.trim().is_empty() {
            bail!("runtime_id must be non-empty");
        }
        if options.max_peers == 0 {
            bail!("QUIC server hub max_peers must be greater than zero");
        }
        if options.max_frame_bytes == 0 {
            bail!("QUIC server hub max_frame_bytes must be greater than zero");
        }

        let identity = match options.identity {
            Some(id) => id,
            None => Arc::new(RpkIdentity::generate()?),
        };
        let client_trust = options
            .client_trust
            .unwrap_or_else(TrustPolicy::allow_any_rpk_insecure_opt_in);
        let bind_addr = resolve_bind_addr(
            options.bind_host.as_deref(),
            options.bind_port,
            IpAddr::V4(Ipv4Addr::LOCALHOST),
        )?;
        let quic_cfg = build_quic_config(
            options.alpn.as_deref(),
            options.max_idle_timeout,
            options.keep_alive_interval,
        );

        let rt = create_scoped_runtime("cultnet-quic-server")?;
        let endpoint = rt.block_on(async {
            QuicEndpoint::bind_server(bind_addr, Arc::clone(&identity), client_trust, quic_cfg)
        })?;
        let local_addr = endpoint.local_addr()?;
        let local_peer_id = endpoint.local_peer_id();
        let endpoint_uri = CultNetQuicEndpoint {
            host: local_addr.ip().to_string(),
            port: local_addr.port(),
            peer_id: Some(local_peer_id),
        }
        .uri();

        let max_payload_bytes = options
            .max_payload_bytes
            .or(Some(options.max_frame_bytes as u32));
        let profile = create_quic_transport_profile(
            options.runtime_id,
            QuicTransportProfileOptions {
                transport_id: options.transport_id,
                host: Some(local_addr.ip().to_string()),
                port: Some(local_addr.port()),
                max_payload_bytes,
                reconnect_policy: None,
                media_delivery: options.media_delivery,
            },
        );

        let (events_tx, events_rx) = std_mpsc::channel();
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let peers = Arc::new(Mutex::new(BTreeMap::new()));
        let stats = Arc::new(Mutex::new(CultNetTransportStats::default()));

        let accept_task = rt.spawn(run_server_accept_loop(
            endpoint.clone(),
            options.max_peers,
            options.max_frame_bytes,
            events_tx,
            Arc::clone(&peers),
            Arc::clone(&stats),
            shutdown_rx,
        ));

        Ok(Self {
            runtime: Some(rt),
            endpoint,
            local_addr,
            local_peer_id,
            endpoint_uri,
            profile,
            events_rx,
            peers,
            stats,
            shutdown_tx,
            accept_task: Some(accept_task),
        })
    }

    pub fn local_addr(&self) -> Result<SocketAddr> {
        Ok(self.local_addr)
    }

    pub fn local_peer_id(&self) -> PeerId {
        self.local_peer_id
    }

    pub fn endpoint_uri(&self) -> &str {
        &self.endpoint_uri
    }

    pub fn stats(&self) -> CultNetTransportStats {
        self.stats
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .clone()
    }

    pub fn sessions(&self) -> Vec<CultNetQuicServerSessionContext> {
        self.peers
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .values()
            .map(|peer| peer.context.clone())
            .collect()
    }

    pub fn session(&self, session_generation: u64) -> Option<CultNetQuicServerSessionContext> {
        self.peers
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .get(&session_generation)
            .map(|peer| peer.context.clone())
    }

    pub fn send(
        &mut self,
        session: &CultNetQuicServerSessionContext,
        channel_id: &str,
        payload: Vec<u8>,
    ) -> Result<()> {
        let cmd_tx = {
            let guard = self
                .peers
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            let peer = guard.get(&session.session_generation).ok_or_else(|| {
                anyhow!(
                    "QUIC server session generation {} is no longer active",
                    session.session_generation
                )
            })?;
            peer.cmd_tx.clone()
        };
        let reliable = is_reliable_channel(&self.profile, channel_id);
        let (ack_tx, ack_rx) = oneshot::channel();
        let cmd = if reliable {
            PeerCmd::SendReliable(payload, ack_tx)
        } else {
            PeerCmd::SendDatagram(Bytes::from(payload), ack_tx)
        };
        cmd_tx
            .send(cmd)
            .map_err(|_| anyhow!("QUIC peer driver stopped"))?;
        let Some(rt) = self.runtime.as_ref() else {
            bail!("QUIC server runtime already shut down");
        };
        rt.block_on(ack_rx)
            .map_err(|_| anyhow!("QUIC server send acknowledgement dropped"))?
    }

    pub fn send_schema_message(
        &mut self,
        session: &CultNetQuicServerSessionContext,
        message: &CultNetMessage,
    ) -> Result<()> {
        let payload = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0)?;
        self.send(session, "schema", payload)
    }

    pub fn disconnect(
        &mut self,
        session: &CultNetQuicServerSessionContext,
        reason: Vec<u8>,
    ) -> Result<bool> {
        let cmd_tx = {
            let guard = self
                .peers
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            guard
                .get(&session.session_generation)
                .map(|peer| peer.cmd_tx.clone())
        };
        let Some(cmd_tx) = cmd_tx else {
            return Ok(false);
        };
        let (ack_tx, ack_rx) = oneshot::channel();
        if cmd_tx.send(PeerCmd::Close(reason, ack_tx)).is_err() {
            return Ok(false);
        }
        if let Some(rt) = self.runtime.as_ref() {
            let _ = rt.block_on(async {
                tokio::time::timeout(Duration::from_millis(500), ack_rx).await
            });
        }
        Ok(true)
    }

    pub fn receive_event_once(&mut self) -> Result<Option<CultNetQuicServerEvent>> {
        match self.events_rx.try_recv() {
            Ok(event) => Ok(Some(event)),
            Err(std_mpsc::TryRecvError::Empty) => Ok(None),
            Err(std_mpsc::TryRecvError::Disconnected) => Ok(None),
        }
    }

    pub fn receive_event_timeout(
        &mut self,
        timeout: Duration,
    ) -> Result<Option<CultNetQuicServerEvent>> {
        match self.events_rx.recv_timeout(timeout) {
            Ok(event) => Ok(Some(event)),
            Err(std_mpsc::RecvTimeoutError::Timeout) => Ok(None),
            Err(std_mpsc::RecvTimeoutError::Disconnected) => Ok(None),
        }
    }
}

impl Drop for CultNetQuicServerHub {
    fn drop(&mut self) {
        let _ = self.shutdown_tx.send(true);
        self.endpoint.close(0, b"drop");
        let task = self.accept_task.take();
        if let Some(rt) = self.runtime.take() {
            if tokio::runtime::Handle::try_current().is_err() {
                rt.block_on(async {
                    if let Some(handle) = task {
                        let _ = tokio::time::timeout(Duration::from_millis(500), handle).await;
                    }
                    let _ = tokio::time::timeout(Duration::from_millis(500), self.endpoint.wait_idle()).await;
                });
                rt.shutdown_timeout(Duration::from_secs(2));
            } else {
                rt.shutdown_background();
            }
        }
    }
}

async fn run_server_accept_loop(
    endpoint: QuicEndpoint,
    max_peers: usize,
    max_frame_bytes: usize,
    events_tx: std_mpsc::Sender<CultNetQuicServerEvent>,
    peers: Arc<Mutex<BTreeMap<u64, ServerPeerHandle>>>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    mut shutdown_rx: watch::Receiver<bool>,
) {
    let mut next_generation: u64 = 1;
    let mut peer_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    loop {
        let incoming = tokio::select! {
            _ = shutdown_rx.changed() => {
                if *shutdown_rx.borrow() {
                    break;
                }
                continue;
            }
            accepted = endpoint.accept() => {
                match accepted {
                    Some(Ok(conn)) => conn,
                    Some(Err(_)) => continue,
                    None => break,
                }
            }
        };

        let generation = next_generation;
        next_generation = next_generation.saturating_add(1);
        let context = CultNetQuicServerSessionContext {
            remote_addr: incoming.remote_addr(),
            remote_peer_id: incoming.remote_peer_id(),
            session_generation: generation,
        };
        let (cmd_tx, cmd_rx) = tokio_mpsc::unbounded_channel();
        {
            let mut guard = peers.lock().unwrap_or_else(|p| p.into_inner());
            if guard.len() >= max_peers {
                incoming.close(1, b"max-peers");
                continue;
            }
            guard.insert(
                generation,
                ServerPeerHandle {
                    context: context.clone(),
                    cmd_tx,
                },
            );
        }
        let _ = events_tx.send(CultNetQuicServerEvent::Connected {
            session: context.clone(),
        });
        let handle = tokio::spawn(run_server_peer_driver(
            incoming,
            context,
            max_frame_bytes,
            cmd_rx,
            events_tx.clone(),
            Arc::clone(&peers),
            Arc::clone(&stats),
            shutdown_rx.clone(),
        ));
        peer_tasks.retain(|h| !h.is_finished());
        peer_tasks.push(handle);
    }

    for handle in peer_tasks {
        let _ = tokio::time::timeout(Duration::from_millis(200), handle).await;
    }
}

async fn run_server_peer_driver(
    conn: QuicConnection,
    context: CultNetQuicServerSessionContext,
    max_frame_bytes: usize,
    cmd_rx: tokio_mpsc::UnboundedReceiver<PeerCmd>,
    events_tx: std_mpsc::Sender<CultNetQuicServerEvent>,
    peers: Arc<Mutex<BTreeMap<u64, ServerPeerHandle>>>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    shutdown_rx: watch::Receiver<bool>,
) {
    let close_reason = run_connection_driver(conn, max_frame_bytes, cmd_rx, stats, shutdown_rx, |frame| {
        let _ = events_tx.send(CultNetQuicServerEvent::Frame {
            session: context.clone(),
            frame,
        });
    })
    .await;
    peers
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .remove(&context.session_generation);
    let _ = events_tx.send(CultNetQuicServerEvent::Disconnected {
        session: context,
        reason: close_reason,
    });
}
