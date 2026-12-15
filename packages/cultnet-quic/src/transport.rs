use std::net::SocketAddr;
use std::sync::Arc;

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
    let mut frame = Vec::with_capacity(FRAME_HEADER_BYTES + payload.len());
    frame.extend_from_slice(&len.to_be_bytes());
    frame.extend_from_slice(payload);
    Ok(frame)
}

/// Incremental 4-byte big-endian length-prefixed message framer matching `cultnet-rs`.
#[derive(Clone, Debug, Default)]
pub struct LengthPrefixedMessageFramer {
    buffer: Vec<u8>,
}

impl LengthPrefixedMessageFramer {
    /// Creates an empty framer buffer.
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    /// Appends a stream chunk and extracts all complete decoded frames.
    pub fn push(&mut self, chunk: impl AsRef<[u8]>) -> Vec<Vec<u8>> {
        self.buffer.extend_from_slice(chunk.as_ref());
        let mut frames = Vec::new();
        loop {
            if self.buffer.len() < FRAME_HEADER_BYTES {
                break;
            }
            let payload_len = u32::from_be_bytes([
                self.buffer[0],
                self.buffer[1],
                self.buffer[2],
                self.buffer[3],
            ]) as usize;
            let total_len = FRAME_HEADER_BYTES.saturating_add(payload_len);
            if self.buffer.len() < total_len {
                break;
            }
            frames.push(self.buffer[FRAME_HEADER_BYTES..total_len].to_vec());
            self.buffer.drain(0..total_len);
        }
        frames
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
    let mut payload = vec![0u8; len];
    if len > 0 {
        recv.read_exact(&mut payload).await?;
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

    /// Accepts the next inbound connection and completes its mutual RPK handshake.
    pub async fn accept(&self) -> Option<Result<QuicConnection, CultNetQuicError>> {
        let incoming = self.endpoint.accept().await?;
        Some(Self::finish_incoming(incoming).await)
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
        QuicConnection::from_quinn(conn)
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
