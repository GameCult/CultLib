use std::collections::{BTreeMap, VecDeque};
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, mpsc as std_mpsc};
use std::time::Duration;

use anyhow::{Result, anyhow, bail};
use bytes::{BufMut, Bytes, BytesMut};
use cultnet_quic::{
    CultNetQuicError, DEFAULT_MAX_FRAME_BYTES, PeerId, QuicConfig, QuicConnection, QuicEndpoint,
    RpkIdentity, TrustPolicy, write_framed,
};
use tokio::sync::{Notify, OwnedSemaphorePermit, Semaphore, mpsc as tokio_mpsc, oneshot, watch};

const BOUNDED_OUTBOUND_QUEUE: usize = 256;
const BOUNDED_INBOUND_QUEUE: usize = 1024;
const MAX_PEER_INBOUND_QUEUE: usize = 512;
const BOUNDED_STREAM_FRAME_QUEUE: usize = 256;
const MAX_CONCURRENT_STREAM_READERS_PER_PEER: usize = 64;
const MAX_STREAM_READER_BUFFER_BYTES_PER_PEER: usize = 32 * 1024 * 1024;
const OUTBOUND_WRITE_TIMEOUT: Duration = Duration::from_secs(5);
const HUB_CMD_ACK_TIMEOUT: Duration = Duration::from_secs(6);
const MAX_CONCURRENT_HANDSHAKES: usize = 128;
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);

/// Distinct ALPN for `cultnet-rs`'s higher-level channel-muxed QUIC transport (`[u8 len][ch][payload]`),
/// preventing cross-protocol handshakes with raw `cultnet-quic-v1` RFC 9221 datagram peers.
pub const CULTNET_QUIC_MUX_ALPN: &[u8] = b"cultnet-quic-mux-v1";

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
        cfg.alpn = CULTNET_QUIC_MUX_ALPN.to_vec();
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
    fn peer_key(&self) -> u64;
}

struct BoundedEventQueueInner<T> {
    items: VecDeque<T>,
    data_count: usize,
    per_peer_data_counts: BTreeMap<u64, usize>,
    connected_count: usize,
    closed: bool,
}

struct BoundedEventQueue<T> {
    capacity: usize,
    per_peer_capacity: usize,
    inner: Mutex<BoundedEventQueueInner<T>>,
    item_notify: Notify,
    space_notify: Notify,
}

impl<T: ClassifiedEvent> BoundedEventQueue<T> {
    fn new(capacity: usize, per_peer_capacity: usize) -> Arc<Self> {
        Arc::new(Self {
            capacity,
            per_peer_capacity: per_peer_capacity.min(capacity).max(1),
            inner: Mutex::new(BoundedEventQueueInner {
                items: VecDeque::new(),
                data_count: 0,
                per_peer_data_counts: BTreeMap::new(),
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

    fn data_has_space(&self, peer_key: u64) -> bool {
        self.inner
            .lock()
            .map(|g| {
                !g.closed
                    && g.data_count < self.capacity
                    && g.per_peer_data_counts.get(&peer_key).copied().unwrap_or(0)
                        < self.per_peer_capacity
            })
            .unwrap_or(false)
    }

    fn connected_has_space(&self) -> bool {
        self.inner
            .lock()
            .map(|g| !g.closed && g.connected_count < self.capacity)
            .unwrap_or(false)
    }

    fn try_push_data(&self, item: T) -> std::result::Result<(), T> {
        let peer_key = item.peer_key();
        let mut g = self.inner.lock().unwrap_or_else(|p| p.into_inner());
        let peer_count = g.per_peer_data_counts.get(&peer_key).copied().unwrap_or(0);
        if g.closed || g.data_count >= self.capacity || peer_count >= self.per_peer_capacity {
            return Err(item);
        }
        g.data_count += 1;
        g.per_peer_data_counts.insert(peer_key, peer_count + 1);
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
                let peer_key = item.peer_key();
                if let Some(count) = g.per_peer_data_counts.get_mut(&peer_key) {
                    *count = count.saturating_sub(1);
                    if *count == 0 {
                        g.per_peer_data_counts.remove(&peer_key);
                    }
                }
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

    fn peer_key(&self) -> u64 {
        0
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
        let inbound_queue = BoundedEventQueue::new(BOUNDED_INBOUND_QUEUE, BOUNDED_INBOUND_QUEUE);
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

    fn peer_key(&self) -> u64 {
        match self {
            Self::Client(_) => 0,
            Self::Server { session, .. } => session.session_generation,
        }
    }

    fn data_has_space(&self) -> bool {
        let key = self.peer_key();
        match self {
            Self::Client(q) => q.data_has_space(key),
            Self::Server { queue, .. } => queue.data_has_space(key),
        }
    }

    fn space_notified(&self) -> tokio::sync::futures::Notified<'_> {
        match self {
            Self::Client(q) => q.space_notify.notified(),
            Self::Server { queue, .. } => queue.space_notify.notified(),
        }
    }

    fn is_client(&self) -> bool {
        matches!(self, Self::Client(_))
    }

    fn try_push_data(
        &self,
        frame: CultNetTransportFrame,
        delivery: CultNetTransportDelivery,
    ) -> std::result::Result<(), CultNetTransportFrame> {
        match self {
            Self::Client(q) => q.try_push_data(ClientInbound::Frame(frame)).map_err(|event| match event {
                ClientInbound::Frame(frame) => frame,
                ClientInbound::Disconnected(_) => unreachable!(),
            }),
            Self::Server { session, queue } => queue
                .try_push_data(CultNetQuicServerEvent::Frame {
                    session: session.clone(),
                    frame,
                    delivery,
                })
                .map_err(|event| match event {
                    CultNetQuicServerEvent::Frame { frame, .. } => frame,
                    _ => unreachable!(),
                }),
        }
    }
}

struct QueuedStreamFrame {
    payload: Vec<u8>,
    _byte_permit: OwnedSemaphorePermit,
}

enum StreamWriterCmd {
    Write {
        payload: Vec<u8>,
        ack: oneshot::Sender<Result<()>>,
    },
    Flush {
        timeout: Duration,
        ack: oneshot::Sender<Result<()>>,
    },
}

async fn read_framed_bounded(
    recv: &mut cultnet_quic::quinn::RecvStream,
    max_frame_bytes: usize,
    byte_budget: &Arc<Semaphore>,
    max_byte_budget: usize,
    cancel_rx: &mut watch::Receiver<bool>,
) -> std::result::Result<Option<(Vec<u8>, OwnedSemaphorePermit)>, ()> {
    let mut header = [0u8; 4];
    let mut filled = 0usize;
    while filled < 4 {
        let res = tokio::select! {
            biased;
            _ = cancel_rx.changed() => return Ok(None),
            r = recv.read(&mut header[filled..]) => r,
        };
        match res {
            Ok(Some(n)) => filled += n,
            Ok(None) => {
                if filled == 0 {
                    return Ok(None);
                }
                return Err(());
            }
            Err(_) => return Err(()),
        }
    }
    let len = u32::from_be_bytes(header) as usize;
    if len > max_frame_bytes {
        return Err(());
    }
    let needed = len.min(max_byte_budget).min(u32::MAX as usize) as u32;
    let byte_permit = tokio::select! {
        biased;
        _ = cancel_rx.changed() => return Ok(None),
        res = Arc::clone(byte_budget).acquire_many_owned(needed) => match res {
            Ok(permit) => permit,
            Err(_) => return Err(()),
        }
    };
    if len == 0 {
        return Ok(Some((Vec::new(), byte_permit)));
    }
    const CHUNK_BYTES: usize = 64 * 1024;
    let mut payload = Vec::new();
    let mut remaining = len;
    while remaining > 0 {
        let step = remaining.min(CHUNK_BYTES);
        let cur = payload.len();
        payload.resize(cur + step, 0);
        let res = tokio::select! {
            biased;
            _ = cancel_rx.changed() => return Ok(None),
            r = recv.read(&mut payload[cur..cur + step]) => r,
        };
        match res {
            Ok(Some(n)) => {
                payload.truncate(cur + n);
                remaining -= n;
            }
            Ok(None) | Err(_) => return Err(()),
        }
    }
    Ok(Some((payload, byte_permit)))
}

fn try_spawn_stream_reader(
    mut recv: cultnet_quic::quinn::RecvStream,
    max_frame_bytes: usize,
    tx: tokio_mpsc::Sender<QueuedStreamFrame>,
    reader_slots: &Arc<Semaphore>,
    byte_budget: &Arc<Semaphore>,
    max_byte_budget: usize,
    mut cancel_rx: watch::Receiver<bool>,
) -> Option<tokio::task::JoinHandle<()>> {
    let Ok(slot_permit) = Arc::clone(reader_slots).try_acquire_owned() else {
        let _ = recv.stop(cultnet_quic::quinn::VarInt::from_u32(0));
        return None;
    };
    let byte_budget = Arc::clone(byte_budget);
    Some(tokio::spawn(async move {
        let _slot_permit = slot_permit;
        loop {
            if *cancel_rx.borrow() {
                break;
            }
            let Ok(Some((frame, byte_permit))) = read_framed_bounded(
                &mut recv,
                max_frame_bytes,
                &byte_budget,
                max_byte_budget,
                &mut cancel_rx,
            )
            .await
            else {
                break;
            };
            let queued = QueuedStreamFrame {
                payload: frame,
                _byte_permit: byte_permit,
            };
            tokio::select! {
                biased;
                _ = cancel_rx.changed() => break,
                res = tx.send(queued) => {
                    if res.is_err() {
                        break;
                    }
                }
            }
        }
    }))
}

#[allow(clippy::too_many_arguments)]
async fn run_stream_writer(
    conn: QuicConnection,
    max_frame_bytes: usize,
    mut writer_rx: tokio_mpsc::Receiver<StreamWriterCmd>,
    mut adopted_send_rx: tokio_mpsc::Receiver<cultnet_quic::quinn::SendStream>,
    stream_frame_tx: tokio_mpsc::Sender<QueuedStreamFrame>,
    reader_slots: Arc<Semaphore>,
    byte_budget: Arc<Semaphore>,
    max_byte_budget: usize,
    reader_cancel_rx: watch::Receiver<bool>,
    mut writer_cancel_rx: watch::Receiver<bool>,
    stats: Arc<Mutex<CultNetTransportStats>>,
) {
    let mut schema_send: Option<cultnet_quic::quinn::SendStream> = None;
    loop {
        if *writer_cancel_rx.borrow() {
            break;
        }
        let cmd = tokio::select! {
            biased;
            _ = writer_cancel_rx.changed() => break,
            cmd = writer_rx.recv() => match cmd {
                Some(cmd) => cmd,
                None => break,
            }
        };
        match cmd {
            StreamWriterCmd::Write { payload, ack } => {
                if payload.len() > max_frame_bytes {
                    let _ = ack.send(Err(anyhow!(
                        "QUIC schema frame {} bytes exceeds max_frame_bytes {}",
                        payload.len(),
                        max_frame_bytes
                    )));
                    continue;
                }
                if schema_send.is_none()
                    && let Ok(adopted) = adopted_send_rx.try_recv()
                {
                    schema_send = Some(adopted);
                }
                if schema_send.is_none() {
                    let open_res = tokio::select! {
                        biased;
                        _ = writer_cancel_rx.changed() => break,
                        res = conn.open_bi() => res,
                    };
                    match open_res {
                        Ok((send, recv)) => {
                            schema_send = Some(send);
                            let _ = try_spawn_stream_reader(
                                recv,
                                max_frame_bytes,
                                stream_frame_tx.clone(),
                                &reader_slots,
                                &byte_budget,
                                max_byte_budget,
                                reader_cancel_rx.clone(),
                            );
                        }
                        Err(error) => {
                            let _ = ack.send(Err(error.into()));
                            continue;
                        }
                    }
                }
                let send = schema_send.as_mut().expect("schema_send initialized");
                let payload_len = payload.len();
                let write_res = tokio::select! {
                    biased;
                    _ = writer_cancel_rx.changed() => {
                        let _ = send.reset(cultnet_quic::quinn::VarInt::from_u32(1));
                        let _ = ack.send(Err(anyhow!("QUIC connection closed")));
                        break;
                    }
                    res = tokio::time::timeout(OUTBOUND_WRITE_TIMEOUT, write_framed(send, &payload)) => match res {
                        Ok(r) => r.map_err(anyhow::Error::from),
                        Err(_) => Err(anyhow!("QUIC outbound stream write timed out")),
                    }
                };
                if write_res.is_ok() {
                    if let Ok(mut s) = stats.lock() {
                        s.frames_sent += 1;
                        s.bytes_sent += payload_len as u64;
                    }
                } else {
                    if let Some(mut failed_send) = schema_send.take() {
                        let _ = failed_send.reset(cultnet_quic::quinn::VarInt::from_u32(1));
                    }
                }
                let _ = ack.send(write_res);
            }
            StreamWriterCmd::Flush { timeout, ack } => {
                if let Some(mut send) = schema_send.take() {
                    let flush_timeout = timeout.min(OUTBOUND_WRITE_TIMEOUT);
                    let res = match send.finish() {
                        Ok(()) => {
                            tokio::select! {
                                biased;
                                _ = writer_cancel_rx.changed() => {
                                    let _ = send.reset(cultnet_quic::quinn::VarInt::from_u32(1));
                                    Err(anyhow!("QUIC connection closed"))
                                }
                                stopped = tokio::time::timeout(flush_timeout, send.stopped()) => match stopped {
                                    Ok(Ok(None)) => Ok(()),
                                    Ok(Ok(Some(code))) => Err(anyhow!(
                                        "QUIC reliable stream stopped by peer with code {code}"
                                    )),
                                    Ok(Err(error)) => {
                                        let _ = send.reset(cultnet_quic::quinn::VarInt::from_u32(1));
                                        Err(anyhow!("QUIC reliable stream flush failed: {error}"))
                                    }
                                    Err(_) => {
                                        let _ = send.reset(cultnet_quic::quinn::VarInt::from_u32(1));
                                        Err(anyhow!("QUIC reliable flush timed out"))
                                    }
                                }
                            }
                        }
                        Err(error) => {
                            let _ = send.reset(cultnet_quic::quinn::VarInt::from_u32(1));
                            Err(anyhow!("QUIC reliable stream finish failed: {error}"))
                        }
                    };
                    let _ = ack.send(res);
                } else {
                    let _ = ack.send(Ok(()));
                }
            }
        }
    }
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
        tokio_mpsc::channel::<QueuedStreamFrame>(BOUNDED_STREAM_FRAME_QUEUE);
    let (reader_cancel_tx, reader_cancel_rx) = watch::channel(false);
    let (writer_cancel_tx, writer_cancel_rx) = watch::channel(false);
    let (writer_tx, writer_rx) = tokio_mpsc::channel::<StreamWriterCmd>(BOUNDED_OUTBOUND_QUEUE);
    let (adopted_send_tx, adopted_send_rx) = tokio_mpsc::channel::<cultnet_quic::quinn::SendStream>(8);
    let reader_slots = Arc::new(Semaphore::new(MAX_CONCURRENT_STREAM_READERS_PER_PEER));
    let max_byte_budget = MAX_STREAM_READER_BUFFER_BYTES_PER_PEER.max(max_frame_bytes);
    let byte_budget = Arc::new(Semaphore::new(max_byte_budget));

    let mut writer_task = tokio::spawn(run_stream_writer(
        conn.clone(),
        max_frame_bytes,
        writer_rx,
        adopted_send_rx,
        stream_frame_tx.clone(),
        Arc::clone(&reader_slots),
        Arc::clone(&byte_budget),
        max_byte_budget,
        reader_cancel_rx.clone(),
        writer_cancel_rx,
        Arc::clone(&stats),
    ));

    let mut reader_tasks: Vec<tokio::task::JoinHandle<()>> = Vec::new();
    let mut datagrams_enabled = conn.max_datagram_size().is_some();
    let mut pending_reliable: Option<QueuedStreamFrame> = None;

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

        if let Some(queued) = pending_reliable.take() {
            let payload_len = queued.payload.len();
            let frame = CultNetTransportFrame {
                channel_id: "schema".to_string(),
                payload: queued.payload,
            };
            if let Err(rejected) = sink.try_push_data(frame, CultNetTransportDelivery::Reliable) {
                pending_reliable = Some(QueuedStreamFrame {
                    payload: rejected.payload,
                    _byte_permit: queued._byte_permit,
                });
            } else {
                record_received_stats(&stats, payload_len);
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
                        match writer_tx.try_send(StreamWriterCmd::Write { payload, ack: ack_tx }) {
                            Ok(()) => {}
                            Err(tokio_mpsc::error::TrySendError::Full(StreamWriterCmd::Write { ack, .. })) => {
                                let _ = ack.send(Err(anyhow!("QUIC outbound stream queue is full (backpressure)")));
                            }
                            Err(tokio_mpsc::error::TrySendError::Closed(StreamWriterCmd::Write { ack, .. })) => {
                                let _ = ack.send(Err(anyhow!("QUIC outbound writer stopped")));
                            }
                            _ => unreachable!(),
                        }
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
                        match writer_tx.try_send(StreamWriterCmd::Flush { timeout, ack: ack_tx }) {
                            Ok(()) => {}
                            Err(tokio_mpsc::error::TrySendError::Full(StreamWriterCmd::Flush { ack, .. })) => {
                                let _ = ack.send(Err(anyhow!("QUIC outbound stream queue is full (backpressure)")));
                            }
                            Err(tokio_mpsc::error::TrySendError::Closed(StreamWriterCmd::Flush { ack, .. })) => {
                                let _ = ack.send(Err(anyhow!("QUIC outbound writer stopped")));
                            }
                            _ => unreachable!(),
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
            Some(queued) = stream_frame_rx.recv(), if can_recv_stream => {
                let payload_len = queued.payload.len();
                let frame = CultNetTransportFrame {
                    channel_id: "schema".to_string(),
                    payload: queued.payload,
                };
                if let Err(rejected) = sink.try_push_data(frame, CultNetTransportDelivery::Reliable) {
                    pending_reliable = Some(QueuedStreamFrame {
                        payload: rejected.payload,
                        _byte_permit: queued._byte_permit,
                    });
                } else {
                    record_received_stats(&stats, payload_len);
                }
            }
            accepted_bi = conn.accept_bi() => {
                match accepted_bi {
                    Ok((send, recv)) => {
                        let _ = adopted_send_tx.try_send(send);
                        reader_tasks.retain(|handle| !handle.is_finished());
                        if let Some(h) = try_spawn_stream_reader(
                            recv,
                            max_frame_bytes,
                            stream_frame_tx.clone(),
                            &reader_slots,
                            &byte_budget,
                            max_byte_budget,
                            reader_cancel_rx.clone(),
                        ) {
                            reader_tasks.push(h);
                        }
                    }
                    Err(err) => break err.to_string().into_bytes(),
                }
            }
            accepted_uni = conn.accept_uni() => {
                match accepted_uni {
                    Ok(recv) => {
                        reader_tasks.retain(|handle| !handle.is_finished());
                        if let Some(h) = try_spawn_stream_reader(
                            recv,
                            max_frame_bytes,
                            stream_frame_tx.clone(),
                            &reader_slots,
                            &byte_budget,
                            max_byte_budget,
                            reader_cancel_rx.clone(),
                        ) {
                            reader_tasks.push(h);
                        }
                    }
                    Err(err) => break err.to_string().into_bytes(),
                }
            }
            datagram = conn.recv_datagram(), if datagrams_enabled => {
                match datagram {
                    Ok(bytes) => {
                        if let Some((channel_id, payload)) = decode_datagram_frame(&bytes) {
                            if sink.is_client() && channel_id == "schema" {
                                if let Ok(mut s) = stats.lock() {
                                    s.packets_dropped += 1;
                                }
                            } else {
                                let payload_vec = payload.to_vec();
                                let payload_len = payload_vec.len();
                                let frame = CultNetTransportFrame {
                                    channel_id: channel_id.to_string(),
                                    payload: payload_vec,
                                };
                                if sink.try_push_data(frame, CultNetTransportDelivery::Unreliable).is_ok() {
                                    record_received_stats(&stats, payload_len);
                                } else if let Ok(mut s) = stats.lock() {
                                    s.packets_dropped += 1;
                                }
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

    let _ = writer_cancel_tx.send(true);
    let draining = !*shutdown_rx.borrow() && !sink.is_closed();
    if !draining {
        let _ = reader_cancel_tx.send(true);
    }
    if tokio::time::timeout(Duration::from_millis(50), &mut writer_task)
        .await
        .is_err()
    {
        writer_task.abort();
    }
    drop(stream_frame_tx);

    // Drain all reliable frames cleanly before pushing Disconnected unless the whole hub/client
    // is shutting down (or the queue was closed). Since `conn` is already closed, reader tasks
    // will finish reading buffered stream bytes to EOF/ConnectionClosed and exit on their own.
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
                        Some(queued) => pending_reliable = Some(queued),
                        None => break,
                    }
                }
            }
        }
        if let Some(queued) = pending_reliable.take() {
            let space_notified = sink.space_notified();
            tokio::pin!(space_notified);
            space_notified.as_mut().enable();

            let payload_len = queued.payload.len();
            let frame = CultNetTransportFrame {
                channel_id: "schema".to_string(),
                payload: queued.payload,
            };
            match sink.try_push_data(frame, CultNetTransportDelivery::Reliable) {
                Ok(()) => record_received_stats(&stats, payload_len),
                Err(rejected) => {
                    if *shutdown_rx.borrow() || sink.is_closed() {
                        break;
                    }
                    pending_reliable = Some(QueuedStreamFrame {
                        payload: rejected.payload,
                        _byte_permit: queued._byte_permit,
                    });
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
    let reader_deadline = tokio::time::Instant::now() + Duration::from_millis(50);
    for mut handle in reader_tasks {
        if tokio::time::timeout_at(reader_deadline, &mut handle)
            .await
            .is_err()
        {
            handle.abort();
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
        delivery: CultNetTransportDelivery,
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

    fn peer_key(&self) -> u64 {
        match self {
            Self::Frame { session, .. }
            | Self::Connected { session }
            | Self::Disconnected { session, .. } => session.session_generation,
        }
    }
}

struct ServerPeerHandle {
    context: CultNetQuicServerSessionContext,
    cmd_tx: tokio_mpsc::Sender<PeerCmd>,
    conn: QuicConnection,
    peer_cancel_tx: watch::Sender<bool>,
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

        let events_queue = BoundedEventQueue::new(BOUNDED_INBOUND_QUEUE, MAX_PEER_INBOUND_QUEUE);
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
        cmd_tx.try_send(cmd).map_err(|err| match err {
            tokio_mpsc::error::TrySendError::Full(_) => {
                anyhow!("QUIC peer outbound command queue is full (backpressure)")
            }
            tokio_mpsc::error::TrySendError::Closed(_) => {
                anyhow!("QUIC peer driver stopped")
            }
        })?;
        run_on_scoped_rt(rt, async move {
            tokio::time::timeout(HUB_CMD_ACK_TIMEOUT, ack_rx)
                .await
                .map_err(|_| anyhow!("QUIC server send timed out awaiting peer driver"))?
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
        let peer_handle = {
            let guard = self
                .peers
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            guard.get(&session.session_generation).map(|peer| {
                (
                    peer.cmd_tx.clone(),
                    peer.conn.clone(),
                    peer.peer_cancel_tx.clone(),
                )
            })
        };
        let Some((cmd_tx, conn, peer_cancel_tx)) = peer_handle else {
            return Ok(false);
        };
        let (ack_tx, ack_rx) = oneshot::channel();
        match cmd_tx.try_send(PeerCmd::Close(reason.clone(), ack_tx)) {
            Ok(()) => {
                if let Some(rt) = self.runtime.as_ref() {
                    let _ = run_on_scoped_rt(rt, async move {
                        let _ = tokio::time::timeout(Duration::from_millis(500), ack_rx).await;
                    });
                }
                Ok(true)
            }
            Err(tokio_mpsc::error::TrySendError::Full(_)) => {
                conn.close(0, &reason);
                let _ = peer_cancel_tx.send(true);
                Ok(true)
            }
            Err(tokio_mpsc::error::TrySendError::Closed(_)) => Ok(false),
        }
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
            let (peer_cancel_tx, mut peer_cancel_rx) = watch::channel(false);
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
                        conn: conn.clone(),
                        peer_cancel_tx,
                    },
                );
            }
            let (combined_shutdown_tx, combined_shutdown_rx) = watch::channel(*shutdown_hs.borrow());
            let forward_cancel = tokio::spawn(async move {
                loop {
                    tokio::select! {
                        res = shutdown_hs.changed() => {
                            if res.is_err() || *shutdown_hs.borrow_and_update() {
                                let _ = combined_shutdown_tx.send(true);
                                break;
                            }
                        }
                        res = peer_cancel_rx.changed() => {
                            if res.is_err() || *peer_cancel_rx.borrow_and_update() {
                                let _ = combined_shutdown_tx.send(true);
                                break;
                            }
                        }
                    }
                }
            });
            run_server_peer_driver(
                conn,
                context,
                max_frame_bytes,
                cmd_rx,
                events_queue_hs,
                peers_hs,
                stats_hs,
                combined_shutdown_rx,
            )
            .await;
            forward_cancel.abort();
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
        let queue = BoundedEventQueue::<CultNetQuicServerEvent>::new(4, 4);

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
                    delivery: CultNetTransportDelivery::Reliable,
                })
                .is_ok());
        }
        assert!(!queue.data_has_space(1));
        let overflow_frame = CultNetQuicServerEvent::Frame {
            session: test_session(1),
            frame: CultNetTransportFrame {
                channel_id: "schema".to_string(),
                payload: vec![99],
            },
            delivery: CultNetTransportDelivery::Reliable,
        };
        let returned = queue.try_push_data(overflow_frame.clone()).unwrap_err();
        assert_eq!(returned, overflow_frame);

        // Enable space_notify BEFORE checking data_has_space, then pop until a Frame frees space.
        let space_notified = queue.space_notify.notified();
        tokio::pin!(space_notified);
        space_notified.as_mut().enable();
        assert!(!queue.data_has_space(1));

        // Pop 4 Connected + 4 Disconnected (lifecycle only, should not free data space yet).
        for _ in 0..8 {
            assert!(queue.try_pop().is_some());
        }
        assert!(queue.connected_has_space());
        assert!(!queue.data_has_space(1));

        // Popping one Frame wakes space_notify and restores data + connected slots.
        assert!(matches!(queue.try_pop(), Some(CultNetQuicServerEvent::Frame { .. })));
        space_notified.await;
        assert!(queue.data_has_space(1));
        assert!(queue.try_push_data(overflow_frame).is_ok());
    }

    #[tokio::test]
    async fn bounded_event_queue_per_peer_quota_prevents_starvation() {
        let queue = BoundedEventQueue::<CultNetQuicServerEvent>::new(4, 2);
        for i in 0..2_u8 {
            assert!(queue
                .try_push_data(CultNetQuicServerEvent::Frame {
                    session: test_session(1),
                    frame: CultNetTransportFrame {
                        channel_id: "schema".to_string(),
                        payload: vec![i],
                    },
                    delivery: CultNetTransportDelivery::Reliable,
                })
                .is_ok());
        }
        assert!(!queue.data_has_space(1));
        assert!(queue.data_has_space(2));
        assert!(queue
            .try_push_data(CultNetQuicServerEvent::Frame {
                session: test_session(2),
                frame: CultNetTransportFrame {
                    channel_id: "schema".to_string(),
                    payload: vec![42],
                },
                delivery: CultNetTransportDelivery::Reliable,
            })
            .is_ok());
    }
}
