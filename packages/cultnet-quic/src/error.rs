use thiserror::Error;

/// Errors returned by the `cultnet-quic` core transport, identity, and framing layers.
#[derive(Debug, Error)]
pub enum CultNetQuicError {
    #[error("invalid Ed25519 seed or PKCS#8 DER key: {0}")]
    InvalidKey(String),

    #[error("invalid RFC 8410 Ed25519 SPKI DER: {0}")]
    InvalidSpki(String),

    #[error("invalid PeerId hex string: {0}")]
    InvalidPeerId(String),

    #[error("TLS configuration error: {0}")]
    TlsConfig(String),

    #[error("QUIC I/O or endpoint error: {0}")]
    Io(#[from] std::io::Error),

    #[error("QUIC connect error: {0}")]
    Connect(#[from] quinn::ConnectError),

    #[error("QUIC connection error: {0}")]
    Connection(#[from] quinn::ConnectionError),

    #[error("peer rejected by RPK trust policy: {0}")]
    UntrustedPeer(String),

    #[error("missing verified peer RPK identity")]
    MissingPeerIdentity,

    #[error("RFC 9221 datagrams are disabled or unsupported by peer")]
    DatagramsUnavailable,

    #[error("RFC 9221 datagram payload ({size} bytes) exceeds max_datagram_size ({max} bytes)")]
    DatagramTooLarge { size: usize, max: usize },

    #[error("frame payload exceeds maximum allowed size ({size} > {max})")]
    FrameTooLarge { size: usize, max: usize },

    #[error("unexpected EOF while reading QUIC stream")]
    UnexpectedEof,

    #[error("QUIC stream write error: {0}")]
    Write(#[from] quinn::WriteError),

    #[error("QUIC stream read error: {0}")]
    Read(#[from] quinn::ReadExactError),
}
