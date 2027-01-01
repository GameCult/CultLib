use std::collections::{BTreeMap, VecDeque};
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, mpsc as std_mpsc};
use std::time::Duration;

use anyhow::{Result, anyhow, bail};
use bytes::{BufMut, Bytes, BytesMut};
use cultnet_quic::{
    CULTNET_QUIC_ALPN, CultNetQuicError, DEFAULT_MAX_FRAME_BYTES, PeerId, QuicConfig,
    QuicConnection, QuicEndpoint, RpkIdentity, TrustPolicy, read_framed, write_framed,
};
use tokio::sync::{Notify, Semaphore, mpsc as tokio_mpsc, oneshot, watch};

const BOUNDED_OUTBOUND_QUEUE: usize = 256;
const BOUNDED_INBOUND_QUEUE: usize = 1024;
const BOUNDED_STREAM_FRAME_QUEUE: usize = 256;
const MAX_CONCURRENT_HANDSHAKES: usize = 128;
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);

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

fn run_on_scoped_rt<T: Send + 'static>(
    rt: &tokio::runtime::Runtime,
    fut: impl std::future::Future<Output = T> + Send + 'static,
) -> Result<T> {
    if tokio::runtime::Handle::try_current().is_err() {
        Ok(rt.block_on(fut))
    } else {
        let (tx, rx) = std_mpsc::sync_channel(1);
        rt.spawn(async move {
            let _ = tx.send(fut.await);
        });
        rx.recv()
            .map_err(|_| anyhow!("scoped QUIC runtime task dropped"))
    }
}

/// Encodes a channel-tagged unreliable QUIC datagram (`[u8 len][channel_id UTF-8][payload]`)
/// for `CultNetQuicTransportConnection` / `CultNetQuicServerHub`.
///
/// Note: Low-level `cultnet-quic` and `GameCult.Networking.Quic` transports send raw unprefixed
/// RFC 9221 datagrams; this 1-byte length prefix preserves multi-channel routing (`"media"`,
/// `"realtime"`, `"latest"`) across `cultnet-rs` QUIC peers.
fn encode_datagram_frame(channel_id: &str, payload: &[u8]) -> Result<Bytes> {
    if channel_id.is_empty() || channel_id.len() > u8::MAX as usize {
        bail!("QUIC datagram channel_id must be 1..=255 bytes, got {}", channel_id.len());
    }
    let mut buf = BytesMut::with_capacity(1 + channel_id.len() + payload.len());
    buf.put_u8(channel_id.len() as u8);
    buf.extend_from_slice(channel_id.as_bytes());
    buf.extend_from_slice(payload);
    Ok(buf.freeze())
}

fn decode_datagram_frame(bytes: &[u8]) -> Option<(&str, &[u8])> {
    let ch_len = *bytes.first()? as usize;
    if ch_len == 0 || bytes.len() < 1 + ch_len {
        return None;
    }
    let channel_id = std::str::from_utf8(&bytes[1..1 + ch_len]).ok()?;
    Some((channel_id, &bytes[1 + ch_len..]))
}

#[derive(Copy, Clone, Eq, PartialEq)]
enum QueueEventKind {
    Data,
    Connected,
    Disconnected,
}

trait ClassifiedEvent {
    fn kind(&self) -> QueueEventKind;
}

struct BoundedEventQueueInner<T> {
    items: VecDeque<T>,
    data_count: usize,
    connected_count: usize,
    closed: bool,
}

struct BoundedEventQueue<T> {
    capacity: usize,
    inner: Mutex<BoundedEventQueueInner<T>>,
    item_notify: Notify,
    space_notify: Notify,
}

impl<T: ClassifiedEvent> BoundedEventQueue<T> {
    fn new(capacity: usize) -> Arc<Self> {
        Arc::new(Self {
            capacity,
            inner: Mutex::new(BoundedEventQueueInner {
                items: VecDeque::new(),
                data_count: 0,
                connected_count: 0,
                closed: false,
            }),
            item_notify: Notify::new(),
            space_notify: Notify::new(),
        })
    }

    fn is_closed(&self) -> bool {
        self.inner.lock().map(|g| g.closed).unwrap_or(true)
    }

    fn data_has_space(&self) -> bool {
        self.inner
            .lock()
            .map(|g| !g.closed && g.data_count < self.capacity)
            .unwrap_or(false)
    }

    fn connected_has_space(&self) -> bool {
        self.inner
            .lock()
            .map(|g| !g.closed && g.connected_count < self.capacity)
            .unwrap_or(false)
    }

    fn try_push_data(&self, item: T) -> std::result::Result<(), T> {
        let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if g.closed || g.data_count >= self.capacity {
            return Err(item);
        }
        g.data_count += 1;
        g.items.push_back(item);
        drop(g);
        self.item_notify.notify_waiters();
        Ok(())
    }

    fn try_push_connected(&self, item: T) -> std::result::Result<(), T> {
        let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if g.closed || g.connected_count >= self.capacity {
            return Err(item);
        }
        g.connected_count += 1;
        g.items.push_back(item);
        drop(g);
        self.item_notify.notify_waiters();
        Ok(())
    }

    fn push_lifecycle(&self, item: T) {
        let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        if g.closed {
            return;
        }
        g.items.push_back(item);
        drop(g);
        self.item_notify.notify_waiters();
    }

    fn pop_front_locked(g: &mut BoundedEventQueueInner<T>) -> Option<(T, bool)> {
        let item = g.items.pop_front()?;
        let notify_space = match item.kind() {
            QueueEventKind::Data => {
                g.data_count = g.data_count.saturating_sub(1);
                true
            }
            QueueEventKind::Connected => {
                g.connected_count = g.connected_count.saturating_sub(1);
                false
            }
            QueueEventKind::Disconnected => false,
        };
        Some((item, notify_space))
    }

    fn try_pop(&self) -> Option<T> {
        let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        let (item, notify_space) = Self::pop_front_locked(&mut g)?;
        drop(g);
        if notify_space {
            self.space_notify.notify_waiters();
        }
        Some(item)
    }

    async fn pop_timeout(&self, timeout: Duration) -> Option<T> {
        let deadline = tokio::time::Instant::now() + timeout;
        loop {
            let notified = self.item_notify.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();
            {
                let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
                if let Some((item, notify_space)) = Self::pop_front_locked(&mut g) {
                    drop(g);
                    if notify_space {
                        self.space_notify.notify_waiters();
                    }
                    return Some(item);
                }
                if g.closed {
                    return None;
                }
            }
            if tokio::time::timeout_at(deadline, notified).await.is_err() {
                return None;
            }
        }
    }

    fn close(&self) {
        let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        g.closed = true;
        drop(g);
        self.item_notify.notify_waiters();
        self.space_notify.notify_waiters();
    }
}

pub struct CultNetQuicReliableFlush {
    rx: oneshot::Receiver<Result<()>>,
}

impl CultNetQuicReliableFlush {
    pub fn try_poll(&mut self) -> Option<Result<()>> {
        match self.rx.try_recv() {
            Ok(res) => Some(res),
            Err(oneshot::error::TryRecvError::Empty) => None,
            Err(oneshot::error::TryRecvError::Closed) => {
                Some(Err(anyhow!("QUIC flush acknowledgement dropped")))
            }
        }
    }
}

enum PeerCmd {
    SendReliable(Vec<u8>, oneshot::Sender<Result<()>>),
    SendDatagram {
        wire: Bytes,
        payload_len: usize,
        ack: oneshot::Sender<Result<()>>,
    },
    Flush(Duration, oneshot::Sender<Result<()>>),
    Close(Vec<u8>, oneshot::Sender<()>),
}

enum ClientInbound {
    Frame(CultNetTransportFrame),
    Disconnected(Vec<u8>),
}

impl ClassifiedEvent for ClientInbound {
    fn kind(&self) -> QueueEventKind {
        match self {
            Self::Frame(_) => QueueEventKind::Data,
            Self::Disconnected(_) => QueueEventKind::Disconnected,
        }
    }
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
    outbound_tx: tokio_mpsc::Sender<PeerCmd>,
    inbound_queue: Arc<BoundedEventQueue<ClientInbound>>,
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
        let server_name = endpoint.server_name().to_string();
        let endpoint_uri = endpoint.uri();
        let runtime_id_for_err = runtime_id.clone();
        let connect_timeout = options.connect_timeout;
        let (quic_endpoint, connection) = run_on_scoped_rt(&rt, async move {
            let ep = QuicEndpoint::bind_client(bind_addr, Arc::clone(&identity), trust_policy, quic_cfg)?;
            let connect_fut = ep.connect(remote_addr, &server_name, expected_peer);
            let conn = tokio::time::timeout(connect_timeout, connect_fut)
                .await
                .map_err(|_| {
                    anyhow!(
                        "timed out connecting QUIC client {runtime_id_for_err} to {endpoint_uri}"
                    )
                })??;
            Ok::<_, anyhow::Error>((ep, conn))
        })??;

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

        let (outbound_tx, outbound_rx) = tokio_mpsc::channel(BOUNDED_OUTBOUND_QUEUE);
        let inbound_queue = BoundedEventQueue::new(BOUNDED_INBOUND_QUEUE);
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let connected = Arc::new(AtomicBool::new(true));
        let stats = Arc::new(Mutex::new(CultNetTransportStats::default()));

        let driver_task = rt.spawn(run_client_driver(
            connection.clone(),
            options.socket_options.max_frame_bytes,
            outbound_rx,
            Arc::clone(&inbound_queue),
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
            inbound_queue,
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
            let payload_len = payload.len();
            let wire = encode_datagram_frame(channel_id, &payload)?;
            PeerCmd::SendDatagram {
                wire,
                payload_len,
                ack: ack_tx,
            }
        };
        let tx = self.outbound_tx.clone();
        let Some(rt) = self.runtime.as_ref() else {
            bail!("QUIC runtime already shut down");
        };
        run_on_scoped_rt(rt, async move {
            tx.send(cmd)
                .await
                .map_err(|_| anyhow!("QUIC connection driver stopped"))?;
            ack_rx
                .await
                .map_err(|_| anyhow!("QUIC send acknowledgement dropped"))?
        })?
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
            .try_send(PeerCmd::Flush(timeout, ack_tx))
            .map_err(|err| match err {
                tokio_mpsc::error::TrySendError::Full(_) => {
                    anyhow!("QUIC outbound command queue is full (backpressure)")
                }
                tokio_mpsc::error::TrySendError::Closed(_) => {
                    anyhow!("QUIC connection driver stopped")
                }
            })?;
        Ok(CultNetQuicReliableFlush { rx: ack_rx })
    }

    pub fn flush_reliable(&mut self, timeout: Duration) -> Result<()> {
        let flush = self.begin_flush_reliable(timeout)?;
        let Some(rt) = self.runtime.as_ref() else {
            bail!("QUIC runtime already shut down");
        };
        run_on_scoped_rt(rt, async move {
            tokio::time::timeout(timeout, flush.rx)
                .await
                .map_err(|_| anyhow!("QUIC reliable flush timed out"))?
                .map_err(|_| anyhow!("QUIC flush acknowledgement dropped"))?
        })?
    }

    pub fn receive_once(&mut self) -> Result<Option<CultNetTransportFrame>> {
        loop {
            match self.inbound_queue.try_pop() {
                Some(ClientInbound::Frame(frame)) => return Ok(Some(frame)),
                Some(ClientInbound::Disconnected(reason)) => {
                    self.connected.store(false, Ordering::SeqCst);
                    self.disconnect_reason = Some(reason);
                }
                None => return Ok(None),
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
        let Some(rt) = self.runtime.as_ref() else {
            return Ok(None);
        };
        let queue = Arc::clone(&self.inbound_queue);
        let received = run_on_scoped_rt(rt, async move { queue.pop_timeout(timeout).await })?;
        match received {
            Some(ClientInbound::Frame(frame)) => Ok(Some(frame)),
            Some(ClientInbound::Disconnected(reason)) => {
                self.connected.store(false, Ordering::SeqCst);
                self.disconnect_reason = Some(reason);
                Ok(None)
            }
            None => Ok(None),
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
        let tx = self.outbound_tx.clone();
        let ep = self.endpoint.clone();
        if let Some(rt) = self.runtime.as_ref() {
            let _ = run_on_scoped_rt(rt, async move {
                if tx.send(PeerCmd::Close(reason, ack_tx)).await.is_ok() {
                    let _ = tokio::time::timeout(Duration::from_millis(500), ack_rx).await;
                    let _ = tokio::time::timeout(Duration::from_millis(500), ep.wait_idle()).await;
                }
            });
        }
        Ok(())
    }
}

impl Drop for CultNetQuicTransportConnection {
    fn drop(&mut self) {
        let _ = self.shutdown_tx.send(true);
        self.inbound_queue.close();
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

#[derive(Clone)]
enum FrameSink {
    Client(Arc<BoundedEventQueue<ClientInbound>>),
    Server {
        session: CultNetQuicServerSessionContext,
        queue: Arc<BoundedEventQueue<CultNetQuicServerEvent>>,
    },
}

impl FrameSink {
    fn is_closed(&self) -> bool {
        match self {
            Self::Client(q) => q.is_closed(),
            Self::Server { queue, .. } => queue.is_closed(),
        }
    }

    fn data_has_space(&self) -> bool {
        match self {
            Self::Client(q) => q.data_has_space(),
            Self::Server { queue, .. } => queue.data_has_space(),
        }
    }

    fn space_notified(&self) -> tokio::sync::futures::Notified<'_> {
        match self {
            Self::Client(q) => q.space_notify.notified(),
            Self::Server { queue, .. } => queue.space_notify.notified(),
        }
    }

    fn try_push_data(&self, frame: CultNetTransportFrame) -> std::result::Result<(), CultNetTransportFrame> {
        match self {
            Self::Client(q) => q.try_push_data(ClientInbound::Frame(frame)).map_err(|event| match event {
                ClientInbound::Frame(frame) => frame,
                ClientInbound::Disconnected(_) => unreachable!(),
            }),
            Self::Server { session, queue } => queue
                .try_push_data(CultNetQuicServerEvent::Frame {
                    session: session.clone(),
                    frame,
                })
                .map_err(|event| match event {
                    CultNetQuicServerEvent::Frame { frame, .. } => frame,
                    _ => unreachable!(),
                }),
        }
    }
}

fn spawn_stream_reader(
    mut recv: cultnet_quic::quinn::RecvStream,
    max_frame_bytes: usize,
    tx: tokio_mpsc::Sender<Vec<u8>>,
    mut cancel_rx: watch::Receiver<bool>,
) -> tokio::task::JoinHandle<()> {
    tokio::spawn(async move {
        loop {
            if *cancel_rx.borrow() {
                break;
            }
            let frame_opt = tokio::select! {
                biased;
                _ = cancel_rx.changed() => break,
                res = read_framed(&mut recv, max_frame_bytes) => match res {
                    Ok(opt) => opt,
                    Err(_) => break,
                }
            };
            let Some(frame) = frame_opt else {
                break;
            };
            tokio::select! {
                biased;
                _ = cancel_rx.changed() => break,
                res = tx.send(frame) => {
                    if res.is_err() {
                        break;
                    }
                }
            }
        }
    })
}

async fn run_connection_driver(
    conn: QuicConnection,
    max_frame_bytes: usize,
    mut cmd_rx: tokio_mpsc::Receiver<PeerCmd>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    mut shutdown_rx: watch::Receiver<bool>,
    sink: FrameSink,
) -> Vec<u8> {
    let (stream_frame_tx, mut stream_frame_rx) =
        tokio_mpsc::channel::<Vec<u8>>(BOUNDED_STREAM_FRAME_QUEUE);
    let (reader_cancel_tx, reader_cancel_rx) = watch::channel(false);
    let mut reader_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    let mut flush_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    let mut schema_send = None;
    let mut datagrams_enabled = conn.max_datagram_size().is_some();
    let mut pending_reliable: Option<Vec<u8>> = None;

    let close_reason = loop {
        // Register & enable space_notified BEFORE checking data_has_space() or calling try_push_data()
        // so concurrent consumer pops cannot slip a notify_waiters() between the check and waiting.
        let space_notified = sink.space_notified();
        tokio::pin!(space_notified);
        space_notified.as_mut().enable();

        if *shutdown_rx.borrow() || sink.is_closed() {
            conn.close(0, b"shutdown");
            break b"shutdown".to_vec();
        }

        if let Some(payload) = pending_reliable.take() {
            let payload_len = payload.len();
            let frame = CultNetTransportFrame {
                channel_id: "schema".to_string(),
                payload,
            };
            match sink.try_push_data(frame) {
                Ok(()) => record_received_stats(&stats, payload_len),
                Err(rejected) => pending_reliable = Some(rejected.payload),
            }
        }

        let data_space = sink.data_has_space();
        let can_recv_stream = pending_reliable.is_none() && data_space;
        let wait_for_space = pending_reliable.is_some() || !data_space;

        tokio::select! {
            _ = shutdown_rx.changed() => {
                if *shutdown_rx.borrow() {
                    conn.close(0, b"shutdown");
                    break b"shutdown".to_vec();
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
                                Ok((send, recv)) => {
                                    schema_send = Some(send);
                                    reader_tasks.retain(|handle| !handle.is_finished());
                                    reader_tasks.push(spawn_stream_reader(
                                        recv,
                                        max_frame_bytes,
                                        stream_frame_tx.clone(),
                                        reader_cancel_rx.clone(),
                                    ));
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
                    Some(PeerCmd::SendDatagram { wire, payload_len, ack }) => {
                        let res = conn.send_datagram(wire);
                        if res.is_ok() {
                            if let Ok(mut s) = stats.lock() {
                                s.frames_sent += 1;
                                s.bytes_sent += payload_len as u64;
                            }
                        }
                        let _ = ack.send(res.map_err(Into::into));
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
                    None => {
                        conn.close(0, b"closed");
                        break b"closed".to_vec();
                    }
                }
            }
            err = conn.closed() => {
                break err.to_string().into_bytes();
            }
            _ = &mut space_notified, if wait_for_space => {
                continue;
            }
            Some(payload) = stream_frame_rx.recv(), if can_recv_stream => {
                let payload_len = payload.len();
                let frame = CultNetTransportFrame {
                    channel_id: "schema".to_string(),
                    payload,
                };
                match sink.try_push_data(frame) {
                    Ok(()) => record_received_stats(&stats, payload_len),
                    Err(rejected) => pending_reliable = Some(rejected.payload),
                }
            }
            accepted_bi = conn.accept_bi() => {
                match accepted_bi {
                    Ok((send, recv)) => {
                        if schema_send.is_none() {
                            schema_send = Some(send);
                        }
                        reader_tasks.retain(|handle| !handle.is_finished());
                        reader_tasks.push(spawn_stream_reader(
                            recv,
                            max_frame_bytes,
                            stream_frame_tx.clone(),
                            reader_cancel_rx.clone(),
                        ));
                    }
                    Err(err) => break err.to_string().into_bytes(),
                }
            }
            accepted_uni = conn.accept_uni() => {
                match accepted_uni {
                    Ok(recv) => {
                        reader_tasks.retain(|handle| !handle.is_finished());
                        reader_tasks.push(spawn_stream_reader(
                            recv,
                            max_frame_bytes,
                            stream_frame_tx.clone(),
                            reader_cancel_rx.clone(),
                        ));
                    }
                    Err(err) => break err.to_string().into_bytes(),
                }
            }
            datagram = conn.recv_datagram(), if datagrams_enabled => {
                match datagram {
                    Ok(bytes) => {
                        if let Some((channel_id, payload)) = decode_datagram_frame(&bytes) {
                            let payload_vec = payload.to_vec();
                            let payload_len = payload_vec.len();
                            let frame = CultNetTransportFrame {
                                channel_id: channel_id.to_string(),
                                payload: payload_vec,
                            };
                            if sink.try_push_data(frame).is_ok() {
                                record_received_stats(&stats, payload_len);
                            } else if let Ok(mut s) = stats.lock() {
                                s.packets_dropped += 1;
                            }
                        } else if let Ok(mut s) = stats.lock() {
                            s.packets_dropped += 1;
                        }
                    }
                    Err(CultNetQuicError::DatagramsUnavailable) => {
                        datagrams_enabled = false;
                    }
                    Err(err) => break err.to_string().into_bytes(),
                }
            }
        }
    };

    for handle in flush_tasks {
        handle.abort();
    }
    drop(stream_frame_tx);

    // Drain all reliable frames cleanly before pushing Disconnected unless the whole hub/client
    // is shutting down (or the queue was closed).
    while !*shutdown_rx.borrow() && !sink.is_closed() {
        if pending_reliable.is_none() {
            tokio::select! {
                biased;
                _ = shutdown_rx.changed() => {
                    if *shutdown_rx.borrow() {
                        break;
                    }
                }
                recv_opt = stream_frame_rx.recv() => {
                    match recv_opt {
                        Some(payload) => pending_reliable = Some(payload),
                        None => break,
                    }
                }
            }
        }
        if let Some(payload) = pending_reliable.take() {
            let space_notified = sink.space_notified();
            tokio::pin!(space_notified);
            space_notified.as_mut().enable();

            let payload_len = payload.len();
            let frame = CultNetTransportFrame {
                channel_id: "schema".to_string(),
                payload,
            };
            match sink.try_push_data(frame) {
                Ok(()) => record_received_stats(&stats, payload_len),
                Err(rejected) => {
                    if *shutdown_rx.borrow() || sink.is_closed() {
                        break;
                    }
                    pending_reliable = Some(rejected.payload);
                    tokio::select! {
                        biased;
                        _ = shutdown_rx.changed() => {
                            if *shutdown_rx.borrow() {
                                break;
                            }
                        }
                        _ = &mut space_notified => {}
                    }
                }
            }
        }
    }

    let _ = reader_cancel_tx.send(true);
    for handle in reader_tasks {
        if tokio::time::timeout(Duration::from_millis(50), handle)
            .await
            .is_err()
        {
            // Timed out reader will finish once connection closes.
        }
    }
    close_reason
}

fn record_received_stats(stats: &Arc<Mutex<CultNetTransportStats>>, payload_len: usize) {
    if let Ok(mut s) = stats.lock() {
        s.frames_received += 1;
        s.bytes_received += payload_len as u64;
    }
}

async fn run_client_driver(
    conn: QuicConnection,
    max_frame_bytes: usize,
    outbound_rx: tokio_mpsc::Receiver<PeerCmd>,
    inbound_queue: Arc<BoundedEventQueue<ClientInbound>>,
    connected: Arc<AtomicBool>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    shutdown_rx: watch::Receiver<bool>,
) {
    let sink = FrameSink::Client(Arc::clone(&inbound_queue));
    let close_reason =
        run_connection_driver(conn, max_frame_bytes, outbound_rx, stats, shutdown_rx, sink).await;
    connected.store(false, Ordering::SeqCst);
    inbound_queue.push_lifecycle(ClientInbound::Disconnected(close_reason));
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

impl ClassifiedEvent for CultNetQuicServerEvent {
    fn kind(&self) -> QueueEventKind {
        match self {
            Self::Frame { .. } => QueueEventKind::Data,
            Self::Connected { .. } => QueueEventKind::Connected,
            Self::Disconnected { .. } => QueueEventKind::Disconnected,
        }
    }
}

struct ServerPeerHandle {
    context: CultNetQuicServerSessionContext,
    cmd_tx: tokio_mpsc::Sender<PeerCmd>,
}

/// Multi-peer QUIC server listener wrapping `cultnet_quic::QuicEndpoint` over a scoped Tokio runtime.
pub struct CultNetQuicServerHub {
    runtime: Option<tokio::runtime::Runtime>,
    endpoint: QuicEndpoint,
    local_addr: SocketAddr,
    local_peer_id: PeerId,
    endpoint_uri: String,
    pub profile: CultNetTransportProfile,
    events_queue: Arc<BoundedEventQueue<CultNetQuicServerEvent>>,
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
        let client_trust = options.client_trust.unwrap_or_else(TrustPolicy::new);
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
        let endpoint = run_on_scoped_rt(&rt, async move {
            QuicEndpoint::bind_server(bind_addr, Arc::clone(&identity), client_trust, quic_cfg)
        })??;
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

        let events_queue = BoundedEventQueue::new(BOUNDED_INBOUND_QUEUE);
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let peers = Arc::new(Mutex::new(BTreeMap::new()));
        let stats = Arc::new(Mutex::new(CultNetTransportStats::default()));

        let accept_task = rt.spawn(run_server_accept_loop(
            endpoint.clone(),
            options.max_peers,
            options.max_frame_bytes,
            Arc::clone(&events_queue),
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
            events_queue,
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

    pub fn revoke_peer(&self, peer_id: PeerId) -> bool {
        let revoked = self.endpoint.revoke_peer(peer_id);
        let to_close: Vec<tokio_mpsc::Sender<PeerCmd>> = self
            .peers
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .values()
            .filter(|peer| peer.context.remote_peer_id == peer_id)
            .map(|peer| peer.cmd_tx.clone())
            .collect();
        for tx in to_close {
            let (ack_tx, _) = oneshot::channel();
            let _ = tx.try_send(PeerCmd::Close(b"peer trust revoked".to_vec(), ack_tx));
        }
        revoked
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
            let payload_len = payload.len();
            let wire = encode_datagram_frame(channel_id, &payload)?;
            PeerCmd::SendDatagram {
                wire,
                payload_len,
                ack: ack_tx,
            }
        };
        let Some(rt) = self.runtime.as_ref() else {
            bail!("QUIC server runtime already shut down");
        };
        run_on_scoped_rt(rt, async move {
            cmd_tx
                .send(cmd)
                .await
                .map_err(|_| anyhow!("QUIC peer driver stopped"))?;
            ack_rx
                .await
                .map_err(|_| anyhow!("QUIC server send acknowledgement dropped"))?
        })?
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
        if let Some(rt) = self.runtime.as_ref() {
            let sent = run_on_scoped_rt(rt, async move {
                if cmd_tx.send(PeerCmd::Close(reason, ack_tx)).await.is_err() {
                    return false;
                }
                let _ = tokio::time::timeout(Duration::from_millis(500), ack_rx).await;
                true
            })?;
            return Ok(sent);
        }
        Ok(false)
    }

    pub fn receive_event_once(&mut self) -> Result<Option<CultNetQuicServerEvent>> {
        Ok(self.events_queue.try_pop())
    }

    pub fn receive_event_timeout(
        &mut self,
        timeout: Duration,
    ) -> Result<Option<CultNetQuicServerEvent>> {
        if let Some(evt) = self.receive_event_once()? {
            return Ok(Some(evt));
        }
        let Some(rt) = self.runtime.as_ref() else {
            return Ok(None);
        };
        let queue = Arc::clone(&self.events_queue);
        run_on_scoped_rt(rt, async move { queue.pop_timeout(timeout).await })
    }
}

impl Drop for CultNetQuicServerHub {
    fn drop(&mut self) {
        let _ = self.shutdown_tx.send(true);
        self.events_queue.close();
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
    events_queue: Arc<BoundedEventQueue<CultNetQuicServerEvent>>,
    peers: Arc<Mutex<BTreeMap<u64, ServerPeerHandle>>>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    mut shutdown_rx: watch::Receiver<bool>,
) {
    let next_generation = Arc::new(AtomicU64::new(1));
    let handshake_sem = Arc::new(Semaphore::new(MAX_CONCURRENT_HANDSHAKES));
    let mut peer_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    loop {
        let incoming = tokio::select! {
            _ = shutdown_rx.changed() => {
                if *shutdown_rx.borrow() {
                    break;
                }
                continue;
            }
            accepted = endpoint.accept_incoming() => {
                match accepted {
                    Some(inc) => inc,
                    None => break,
                }
            }
        };

        let at_peer_cap = peers
            .lock()
            .map(|guard| guard.len() >= max_peers)
            .unwrap_or(true);
        if at_peer_cap || !events_queue.connected_has_space() {
            incoming.refuse();
            continue;
        }
        let Ok(permit) = handshake_sem.clone().try_acquire_owned() else {
            incoming.refuse();
            continue;
        };

        let ep_hs = endpoint.clone();
        let next_gen_hs = Arc::clone(&next_generation);
        let events_queue_hs = Arc::clone(&events_queue);
        let peers_hs = Arc::clone(&peers);
        let stats_hs = Arc::clone(&stats);
        let shutdown_hs = shutdown_rx.clone();

        let handle = tokio::spawn(async move {
            let mut shutdown_hs = shutdown_hs;
            let hs_res = tokio::select! {
                biased;
                _ = shutdown_hs.changed() => {
                    drop(permit);
                    return;
                }
                res = tokio::time::timeout(HANDSHAKE_TIMEOUT, QuicEndpoint::finish_incoming(incoming)) => res,
            };
            drop(permit);

            let Ok(Ok(conn)) = hs_res else {
                return;
            };
            ep_hs.track_connection(&conn);
            if let Some(trust) = ep_hs.client_trust()
                && !trust.is_allowed(conn.remote_peer_id())
            {
                conn.close(0, b"peer trust revoked");
                return;
            }

            let generation = next_gen_hs.fetch_add(1, Ordering::Relaxed);
            let context = CultNetQuicServerSessionContext {
                remote_addr: conn.remote_addr(),
                remote_peer_id: conn.remote_peer_id(),
                session_generation: generation,
            };
            let (cmd_tx, cmd_rx) = tokio_mpsc::channel(BOUNDED_OUTBOUND_QUEUE);
            {
                let mut guard = peers_hs.lock().unwrap_or_else(|p| p.into_inner());
                if guard.len() >= max_peers || *shutdown_hs.borrow() {
                    conn.close(1, b"max-peers");
                    return;
                }
                if events_queue_hs
                    .try_push_connected(CultNetQuicServerEvent::Connected {
                        session: context.clone(),
                    })
                    .is_err()
                {
                    conn.close(1, b"accept-queue-saturated");
                    return;
                }
                guard.insert(
                    generation,
                    ServerPeerHandle {
                        context: context.clone(),
                        cmd_tx,
                    },
                );
            }
            run_server_peer_driver(
                conn,
                context,
                max_frame_bytes,
                cmd_rx,
                events_queue_hs,
                peers_hs,
                stats_hs,
                shutdown_hs,
            )
            .await;
        });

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
    cmd_rx: tokio_mpsc::Receiver<PeerCmd>,
    events_queue: Arc<BoundedEventQueue<CultNetQuicServerEvent>>,
    peers: Arc<Mutex<BTreeMap<u64, ServerPeerHandle>>>,
    stats: Arc<Mutex<CultNetTransportStats>>,
    shutdown_rx: watch::Receiver<bool>,
) {
    let sink = FrameSink::Server {
        session: context.clone(),
        queue: Arc::clone(&events_queue),
    };
    let close_reason =
        run_connection_driver(conn, max_frame_bytes, cmd_rx, stats, shutdown_rx, sink).await;
    peers
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .remove(&context.session_generation);
    events_queue.push_lifecycle(CultNetQuicServerEvent::Disconnected {
        session: context,
        reason: close_reason,
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_session(generation: u64) -> CultNetQuicServerSessionContext {
        CultNetQuicServerSessionContext {
            remote_addr: "127.0.0.1:1234".parse().unwrap(),
            remote_peer_id: PeerId::from_bytes([generation as u8; 32]),
            session_generation: generation,
        }
    }

    #[tokio::test]
    async fn bounded_event_queue_returns_rejected_data_caps_connected_and_keeps_disconnected() {
        let queue = BoundedEventQueue::<CultNetQuicServerEvent>::new(4);

        // Connected is capped at capacity (4) while Disconnected remains unconditional.
        for g in 1..=4_u64 {
            assert!(queue
                .try_push_connected(CultNetQuicServerEvent::Connected {
                    session: test_session(g),
                })
                .is_ok());
            queue.push_lifecycle(CultNetQuicServerEvent::Disconnected {
                session: test_session(g),
                reason: b"bye".to_vec(),
            });
        }
        assert!(!queue.connected_has_space());
        let rejected_conn = queue.try_push_connected(CultNetQuicServerEvent::Connected {
            session: test_session(5),
        });
        assert!(rejected_conn.is_err());

        // Data frames are capped independently at capacity (4) and return Err(event) on overflow.
        for i in 0..4_u8 {
            assert!(queue
                .try_push_data(CultNetQuicServerEvent::Frame {
                    session: test_session(1),
                    frame: CultNetTransportFrame {
                        channel_id: "schema".to_string(),
                        payload: vec![i],
                    },
                })
                .is_ok());
        }
        assert!(!queue.data_has_space());
        let overflow_frame = CultNetQuicServerEvent::Frame {
            session: test_session(1),
            frame: CultNetTransportFrame {
                channel_id: "schema".to_string(),
                payload: vec![99],
            },
        };
        let returned = queue.try_push_data(overflow_frame.clone()).unwrap_err();
        assert_eq!(returned, overflow_frame);

        // Enable space_notify BEFORE checking data_has_space, then pop until a Frame frees space.
        let space_notified = queue.space_notify.notified();
        tokio::pin!(space_notified);
        space_notified.as_mut().enable();
        assert!(!queue.data_has_space());

        // Pop 4 Connected + 4 Disconnected (lifecycle only, should not free data space yet).
        for _ in 0..8 {
            assert!(queue.try_pop().is_some());
        }
        assert!(queue.connected_has_space());
        assert!(!queue.data_has_space());

        // Popping one Frame wakes space_notify and restores data + connected slots.
        assert!(matches!(queue.try_pop(), Some(CultNetQuicServerEvent::Frame { .. })));
        space_notified.await;
        assert!(queue.data_has_space());
        assert!(queue.try_push_data(overflow_frame).is_ok());
    }
}
