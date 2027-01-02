use std::net::SocketAddr;
use std::sync::{Arc, Mutex};

use bytes::Bytes;
use quinn::{Connection, Endpoint, RecvStream, SendStream, VarInt};
use rustls::pki_types::CertificateDer;

use crate::config::QuicConfig;
use crate::error::CultNetQuicError;
use crate::identity::{PeerId, RpkIdentity, TrustPolicy};

/// 4-byte big-endian length-prefix header matching `packages/cultnet-rs/src/framing.rs`.
pub const FRAME_HEADER_BYTES: usize = 4;

/// Default maximum length-prefixed frame size (16 MiB).
pub const DEFAULT_MAX_FRAME_BYTES: usize = 16 * 1024 * 1024;

/// Encodes `payload` with a 4-byte big-endian length prefix matching `cultnet-rs::framing::encode_frame`.
pub fn encode_frame(payload: &[u8]) -> Result<Vec<u8>, CultNetQuicError> {
    let len: u32 = payload.len().try_into().map_err(|_| CultNetQuicError::FrameTooLarge {
        size: payload.len(),
        max: u32::MAX as usize,
    })?;
    let total_len = FRAME_HEADER_BYTES
        .checked_add(payload.len())
        .ok_or(CultNetQuicError::FrameTooLarge {
            size: payload.len(),
            max: usize::MAX - FRAME_HEADER_BYTES,
        })?;
    let mut frame = Vec::with_capacity(total_len);
    frame.extend_from_slice(&len.to_be_bytes());
    frame.extend_from_slice(payload);
    Ok(frame)
}

/// Incremental 4-byte big-endian length-prefixed message framer matching `cultnet-rs`.
#[derive(Clone, Debug)]
pub struct LengthPrefixedMessageFramer {
    buffer: Vec<u8>,
    read_offset: usize,
    max_frame_bytes: usize,
}

impl Default for LengthPrefixedMessageFramer {
    fn default() -> Self {
        Self::with_max_frame_bytes(DEFAULT_MAX_FRAME_BYTES)
    }
}

impl LengthPrefixedMessageFramer {
    /// Creates an empty framer buffer with the default 16 MiB maximum frame size.
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    /// Creates an empty framer buffer enforcing `max_frame_bytes`.
    #[must_use]
    pub fn with_max_frame_bytes(max_frame_bytes: usize) -> Self {
        Self {
            buffer: Vec::new(),
            read_offset: 0,
            max_frame_bytes: max_frame_bytes.max(1),
        }
    }

    /// Returns the configured maximum frame payload size in bytes.
    #[must_use]
    pub const fn max_frame_bytes(&self) -> usize {
        self.max_frame_bytes
    }

    /// Returns the number of currently buffered incomplete bytes.
    #[must_use]
    pub fn buffered_bytes(&self) -> usize {
        self.buffer.len().saturating_sub(self.read_offset)
    }

    fn compact_if_needed(&mut self) {
        if self.read_offset == self.buffer.len() {
            self.buffer.clear();
            self.read_offset = 0;
        } else if self.read_offset >= 64 * 1024 && self.read_offset * 2 >= self.buffer.len() {
            self.buffer.drain(0..self.read_offset);
            self.read_offset = 0;
        }
    }

    fn reset_buffer(&mut self) {
        self.buffer.clear();
        self.read_offset = 0;
    }

    /// Appends a stream chunk and extracts all complete decoded frames, failing closed on oversized lengths.
    pub fn push(&mut self, chunk: impl AsRef<[u8]>) -> Result<Vec<Vec<u8>>, CultNetQuicError> {
        let mut remaining = chunk.as_ref();
        let mut frames = Vec::new();

        while !remaining.is_empty() || self.buffered_bytes() >= FRAME_HEADER_BYTES {
            let buffered = self.buffered_bytes();
            if buffered < FRAME_HEADER_BYTES {
                let take = remaining.len().min(FRAME_HEADER_BYTES - buffered);
                self.buffer.extend_from_slice(&remaining[..take]);
                remaining = &remaining[take..];
                if self.buffered_bytes() < FRAME_HEADER_BYTES {
                    break;
                }
            }

            let hdr = &self.buffer[self.read_offset..self.read_offset + FRAME_HEADER_BYTES];
            let payload_len = u32::from_be_bytes([hdr[0], hdr[1], hdr[2], hdr[3]]) as usize;
            if payload_len > self.max_frame_bytes {
                let max = self.max_frame_bytes;
                self.reset_buffer();
                return Err(CultNetQuicError::FrameTooLarge {
                    size: payload_len,
                    max,
                });
            }
            let Some(total_len) = FRAME_HEADER_BYTES.checked_add(payload_len) else {
                let max = self.max_frame_bytes;
                self.reset_buffer();
                return Err(CultNetQuicError::FrameTooLarge {
                    size: payload_len,
                    max,
                });
            };

            let current_buffered = self.buffered_bytes();
            if current_buffered < total_len {
                let needed = total_len - current_buffered;
                if remaining.len() < needed {
                    self.buffer.extend_from_slice(remaining);
                    break;
                }
                self.buffer.extend_from_slice(&remaining[..needed]);
                remaining = &remaining[needed..];
            }

            let payload_start = self.read_offset + FRAME_HEADER_BYTES;
            let payload_end = self.read_offset + total_len;
            frames.push(self.buffer[payload_start..payload_end].to_vec());
            self.read_offset = payload_end;
            self.compact_if_needed();
        }

        self.compact_if_needed();
        Ok(frames)
    }
}

/// Writes one 4-byte big-endian length-prefixed frame to a QUIC stream.
pub async fn write_framed(send: &mut SendStream, payload: &[u8]) -> Result<(), CultNetQuicError> {
    let frame = encode_frame(payload)?;
    send.write_all(&frame).await?;
    Ok(())
}

/// Reads one 4-byte big-endian length-prefixed frame from a QUIC stream (`Ok(None)` on clean FIN).
pub async fn read_framed(
    recv: &mut RecvStream,
    max_frame_bytes: usize,
) -> Result<Option<Vec<u8>>, CultNetQuicError> {
    let mut header = [0u8; FRAME_HEADER_BYTES];
    let mut filled = 0;
    while filled < FRAME_HEADER_BYTES {
        match recv.read(&mut header[filled..]).await {
            Ok(Some(n)) => filled += n,
            Ok(None) => {
                if filled == 0 {
                    return Ok(None);
                }
                return Err(CultNetQuicError::UnexpectedEof);
            }
            Err(e) => return Err(CultNetQuicError::Io(std::io::Error::other(e))),
        }
    }
    let len = u32::from_be_bytes(header) as usize;
    if len > max_frame_bytes {
        return Err(CultNetQuicError::FrameTooLarge {
            size: len,
            max: max_frame_bytes,
        });
    }
    if len == 0 {
        return Ok(Some(Vec::new()));
    }
    const PROGRESSIVE_READ_CHUNK_BYTES: usize = 64 * 1024;
    let mut payload = Vec::new();
    let mut remaining = len;
    while remaining > 0 {
        let step = remaining.min(PROGRESSIVE_READ_CHUNK_BYTES);
        let cur = payload.len();
        payload.resize(cur + step, 0);
        match recv.read(&mut payload[cur..cur + step]).await {
            Ok(Some(n)) => {
                payload.truncate(cur + n);
                remaining -= n;
            }
            Ok(None) => return Err(CultNetQuicError::UnexpectedEof),
            Err(e) => return Err(CultNetQuicError::Io(std::io::Error::other(e))),
        }
    }
    Ok(Some(payload))
}

/// Local QUIC endpoint supporting server, client, or dual-peer RPK operation.
#[derive(Clone)]
pub struct QuicEndpoint {
    endpoint: Endpoint,
    identity: Arc<RpkIdentity>,
    config: QuicConfig,
    client_trust: Option<TrustPolicy>,
    server_trust: Option<TrustPolicy>,
    active_connections: Arc<Mutex<Vec<(PeerId, Connection)>>>,
}

impl QuicEndpoint {
    /// Binds a server-only QUIC endpoint authenticating clients against `client_trust`.
    pub fn bind_server(
        bind_addr: SocketAddr,
        identity: Arc<RpkIdentity>,
        client_trust: TrustPolicy,
        config: QuicConfig,
    ) -> Result<Self, CultNetQuicError> {
        let server_cfg = config.build_quinn_server_config(&identity, client_trust.clone())?;
        let endpoint = Endpoint::server(server_cfg, bind_addr)?;
        Ok(Self {
            endpoint,
            identity,
            config,
            client_trust: Some(client_trust),
            server_trust: None,
            active_connections: Arc::new(Mutex::new(Vec::new())),
        })
    }

    /// Binds a client-only QUIC endpoint verifying servers against `server_trust`.
    pub fn bind_client(
        bind_addr: SocketAddr,
        identity: Arc<RpkIdentity>,
        server_trust: TrustPolicy,
        config: QuicConfig,
    ) -> Result<Self, CultNetQuicError> {
        let client_cfg = config.build_quinn_client_config(&identity, server_trust.clone())?;
        let mut endpoint = Endpoint::client(bind_addr)?;
        endpoint.set_default_client_config(client_cfg);
        Ok(Self {
            endpoint,
            identity,
            config,
            client_trust: None,
            server_trust: Some(server_trust),
            active_connections: Arc::new(Mutex::new(Vec::new())),
        })
    }

    /// Binds a dual-peer QUIC endpoint capable of both accepting and initiating RPK connections.
    pub fn bind_dual(
        bind_addr: SocketAddr,
        identity: Arc<RpkIdentity>,
        client_trust: TrustPolicy,
        server_trust: TrustPolicy,
        config: QuicConfig,
    ) -> Result<Self, CultNetQuicError> {
        let server_cfg = config.build_quinn_server_config(&identity, client_trust.clone())?;
        let client_cfg = config.build_quinn_client_config(&identity, server_trust.clone())?;
        let mut endpoint = Endpoint::server(server_cfg, bind_addr)?;
        endpoint.set_default_client_config(client_cfg);
        Ok(Self {
            endpoint,
            identity,
            config,
            client_trust: Some(client_trust),
            server_trust: Some(server_trust),
            active_connections: Arc::new(Mutex::new(Vec::new())),
        })
    }

    /// Returns the bound local socket address.
    pub fn local_addr(&self) -> Result<SocketAddr, CultNetQuicError> {
        Ok(self.endpoint.local_addr()?)
    }

    /// Returns this endpoint's local [`PeerId`].
    #[must_use]
    pub fn local_peer_id(&self) -> PeerId {
        self.identity.peer_id()
    }

    /// Returns the inbound client [`TrustPolicy`], if server accept is enabled.
    #[must_use]
    pub const fn client_trust(&self) -> Option<&TrustPolicy> {
        self.client_trust.as_ref()
    }

    /// Returns the default outbound server [`TrustPolicy`], if configured.
    #[must_use]
    pub const fn server_trust(&self) -> Option<&TrustPolicy> {
        self.server_trust.as_ref()
    }

    /// Returns whether `peer_id` is currently allowed by the endpoint's server trust policy (if configured).
    #[must_use]
    pub fn is_peer_allowed(&self, peer_id: PeerId) -> bool {
        self.server_trust
            .as_ref()
            .is_none_or(|policy| policy.is_allowed(peer_id))
    }

    /// Records an active connection on this endpoint for revocation tracking.
    pub fn track_connection(&self, conn: &QuicConnection) {
        if let Ok(mut guard) = self.active_connections.lock() {
            guard.retain(|(_, c)| c.close_reason().is_none());
            guard.push((conn.remote_peer_id(), conn.inner().clone()));
        }
    }

    /// Revokes `peer_id` from the endpoint's inbound trust allowlist and closes any active connections from that peer.
    pub fn revoke_peer(&self, peer_id: PeerId) -> bool {
        let revoked = self
            .client_trust
            .as_ref()
            .is_some_and(|policy| policy.revoke_peer(peer_id));
        if let Ok(mut guard) = self.active_connections.lock() {
            guard.retain(|(pid, conn)| {
                if *pid == peer_id {
                    conn.close(VarInt::from_u32(0), b"peer trust revoked");
                    false
                } else {
                    conn.close_reason().is_none()
                }
            });
        }
        revoked
    }

    /// Accepts the next inbound connection and completes its mutual RPK handshake.
    pub async fn accept(&self) -> Option<Result<QuicConnection, CultNetQuicError>> {
        let incoming = self.endpoint.accept().await?;
        let conn = match Self::finish_incoming(incoming).await {
            Ok(conn) => conn,
            Err(err) => return Some(Err(err)),
        };
        Some(self.admit_accepted(conn))
    }

    /// Validates post-handshake trust policy and tracks an already-completed inbound connection.
    pub fn admit_accepted(&self, conn: QuicConnection) -> Result<QuicConnection, CultNetQuicError> {
        self.track_connection(&conn);
        if let Some(ref trust) = self.client_trust
            && !trust.is_allowed(conn.remote_peer_id())
        {
            conn.close(0, b"peer trust revoked");
            if let Ok(mut guard) = self.active_connections.lock() {
                guard.retain(|(_, c)| c.stable_id() != conn.stable_id());
            }
            return Err(CultNetQuicError::UntrustedPeer(
                conn.remote_peer_id().to_hex(),
            ));
        }
        Ok(conn)
    }

    /// Awaits the next raw `quinn::Incoming` connection without awaiting its TLS handshake.
    pub async fn accept_incoming(&self) -> Option<quinn::Incoming> {
        self.endpoint.accept().await
    }

    /// Completes the mutual RPK handshake for a previously accepted `quinn::Incoming`.
    pub async fn finish_incoming(
        incoming: quinn::Incoming,
    ) -> Result<QuicConnection, CultNetQuicError> {
        match incoming.await {
            Ok(conn) => QuicConnection::from_quinn(conn),
            Err(err) => Err(CultNetQuicError::Connection(err)),
        }
    }

    /// Connects to `remote_addr` (`server_name` for SNI/TLS) and optionally pins `expected_peer`.
    pub async fn connect(
        &self,
        remote_addr: SocketAddr,
        server_name: &str,
        expected_peer: Option<PeerId>,
    ) -> Result<QuicConnection, CultNetQuicError> {
        let connecting = if let Some(peer) = expected_peer {
            let client_cfg = self
                .config
                .build_quinn_client_config(&self.identity, TrustPolicy::Pinned(peer))?;
            self.endpoint
                .connect_with(client_cfg, remote_addr, server_name)?
        } else {
            self.endpoint.connect(remote_addr, server_name)?
        };
        let conn = connecting.await?;
        let quic_conn = QuicConnection::from_quinn(conn)?;
        self.track_connection(&quic_conn);
        if expected_peer.is_none()
            && let Some(ref trust) = self.server_trust
            && !trust.is_allowed(quic_conn.remote_peer_id())
        {
            quic_conn.close(0, b"peer trust revoked");
            if let Ok(mut guard) = self.active_connections.lock() {
                guard.retain(|(_, c)| c.stable_id() != quic_conn.stable_id());
            }
            return Err(CultNetQuicError::UntrustedPeer(
                quic_conn.remote_peer_id().to_hex(),
            ));
        }
        Ok(quic_conn)
    }

    /// Closes all active connections on this endpoint immediately.
    pub fn close(&self, error_code: u64, reason: &[u8]) {
        self.endpoint
            .close(VarInt::from_u64(error_code).unwrap_or(VarInt::MAX), reason);
    }

    /// Waits for all connections on this endpoint to shut down cleanly.
    pub async fn wait_idle(&self) {
        self.endpoint.wait_idle().await;
    }

    /// Exposes the underlying `quinn::Endpoint` for advanced callers.
    #[must_use]
    pub const fn inner(&self) -> &Endpoint {
        &self.endpoint
    }
}

/// Authenticated QUIC connection with verified remote RPK [`PeerId`] and RFC 9221 datagrams.
#[derive(Clone, Debug)]
pub struct QuicConnection {
    conn: Connection,
    remote_peer_id: PeerId,
    remote_spki_der: Vec<u8>,
}

impl QuicConnection {
    pub(crate) fn from_quinn(conn: Connection) -> Result<Self, CultNetQuicError> {
        let boxed = conn
            .peer_identity()
            .ok_or(CultNetQuicError::MissingPeerIdentity)?;
        let certs = boxed
            .downcast::<Vec<CertificateDer<'static>>>()
            .map_err(|_| CultNetQuicError::MissingPeerIdentity)?;
        if certs.len() != 1 {
            return Err(CultNetQuicError::InvalidSpki(format!(
                "expected 1 raw public key, got {}",
                certs.len()
            )));
        }
        let spki_der = certs[0].as_ref().to_vec();
        let remote_peer_id = PeerId::from_spki_der(&spki_der)?;
        Ok(Self {
            conn,
            remote_peer_id,
            remote_spki_der: spki_der,
        })
    }

    /// Returns the verified remote [`PeerId`] derived from the TLS 1.3 RPK handshake.
    #[must_use]
    pub const fn remote_peer_id(&self) -> PeerId {
        self.remote_peer_id
    }

    /// Returns the verified remote peer's 44-byte RFC 8410 Ed25519 SPKI DER bytes.
    #[must_use]
    pub fn remote_spki_der(&self) -> &[u8] {
        &self.remote_spki_der
    }

    /// Returns the remote socket address.
    #[must_use]
    pub fn remote_addr(&self) -> SocketAddr {
        self.conn.remote_address()
    }

    /// Returns `quinn`'s monotonic connection index for diagnostics.
    #[must_use]
    pub fn stable_id(&self) -> usize {
        self.conn.stable_id()
    }

    /// Returns the maximum RFC 9221 unreliable datagram payload size currently permitted.
    #[must_use]
    pub fn max_datagram_size(&self) -> Option<usize> {
        self.conn.max_datagram_size()
    }

    /// Sends an unreliable RFC 9221 datagram, failing closed if datagrams are disabled or payload exceeds `max_datagram_size()`.
    pub fn send_datagram(&self, payload: Bytes) -> Result<(), CultNetQuicError> {
        let max = self
            .conn
            .max_datagram_size()
            .ok_or(CultNetQuicError::DatagramsUnavailable)?;
        if payload.len() > max {
            return Err(CultNetQuicError::DatagramTooLarge {
                size: payload.len(),
                max,
            });
        }
        self.conn.send_datagram(payload).map_err(|e| match e {
            quinn::SendDatagramError::TooLarge => CultNetQuicError::DatagramTooLarge {
                size: max + 1,
                max,
            },
            quinn::SendDatagramError::UnsupportedByPeer
            | quinn::SendDatagramError::Disabled => CultNetQuicError::DatagramsUnavailable,
            quinn::SendDatagramError::ConnectionLost(ce) => CultNetQuicError::Connection(ce),
        })
    }

    /// Receives the next RFC 9221 unreliable datagram.
    pub async fn recv_datagram(&self) -> Result<Bytes, CultNetQuicError> {
        Ok(self.conn.read_datagram().await?)
    }

    /// Opens a reliable outbound bidirectional QUIC stream.
    pub async fn open_bi(&self) -> Result<(SendStream, RecvStream), CultNetQuicError> {
        Ok(self.conn.open_bi().await?)
    }

    /// Accepts an inbound reliable bidirectional QUIC stream.
    pub async fn accept_bi(&self) -> Result<(SendStream, RecvStream), CultNetQuicError> {
        Ok(self.conn.accept_bi().await?)
    }

    /// Opens a reliable outbound unidirectional QUIC stream.
    pub async fn open_uni(&self) -> Result<SendStream, CultNetQuicError> {
        Ok(self.conn.open_uni().await?)
    }

    /// Accepts an inbound reliable unidirectional QUIC stream.
    pub async fn accept_uni(&self) -> Result<RecvStream, CultNetQuicError> {
        Ok(self.conn.accept_uni().await?)
    }

    /// Resolves with the terminal [`quinn::ConnectionError`] once the connection closes.
    pub async fn closed(&self) -> quinn::ConnectionError {
        self.conn.closed().await
    }

    /// Initiates immediate QUIC connection close with an application error code and UTF-8 reason.
    pub fn close(&self, error_code: u64, reason: &[u8]) {
        self.conn
            .close(VarInt::from_u64(error_code).unwrap_or(VarInt::MAX), reason);
    }

    /// Exposes the underlying `quinn::Connection`.
    #[must_use]
    pub const fn inner(&self) -> &Connection {
        &self.conn
    }
}
