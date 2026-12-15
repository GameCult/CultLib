use std::sync::Arc;
use std::time::Duration;

use quinn::crypto::rustls::{QuicClientConfig, QuicServerConfig};
use quinn::{ClientConfig as QuinnClientConfig, ServerConfig as QuinnServerConfig, TransportConfig, VarInt};

use crate::error::CultNetQuicError;
use crate::identity::{RpkIdentity, RpkVerifier, StaticRpkResolver, TrustPolicy};

/// Default ALPN protocol identifier for CultNet QUIC v1.
pub const CULTNET_QUIC_ALPN: &[u8] = b"cultnet-quic-v1";

/// Shared QUIC transport and TLS 1.3 RPK configuration.
#[derive(Clone, Debug)]
pub struct QuicConfig {
    /// Application-Layer Protocol Negotiation identifier.
    pub alpn: Vec<u8>,
    /// Idle timeout before a silent connection closes.
    pub max_idle_timeout: Option<Duration>,
    /// Optional keep-alive ping interval.
    pub keep_alive_interval: Option<Duration>,
    /// RFC 9221 datagram receive buffer capacity in bytes (`None` disables incoming datagrams).
    pub datagram_receive_buffer_size: Option<usize>,
    /// RFC 9221 datagram send buffer capacity in bytes.
    pub datagram_send_buffer_size: usize,
    /// Maximum concurrent inbound bidirectional streams.
    pub max_concurrent_bidi_streams: u32,
    /// Maximum concurrent inbound unidirectional streams.
    pub max_concurrent_uni_streams: u32,
}

impl Default for QuicConfig {
    fn default() -> Self {
        Self {
            alpn: CULTNET_QUIC_ALPN.to_vec(),
            max_idle_timeout: Some(Duration::from_secs(30)),
            keep_alive_interval: Some(Duration::from_secs(5)),
            datagram_receive_buffer_size: Some(64 * 1024),
            datagram_send_buffer_size: 1024 * 1024,
            max_concurrent_bidi_streams: 256,
            max_concurrent_uni_streams: 256,
        }
    }
}

impl QuicConfig {
    /// Builds a `quinn::TransportConfig` with RFC 9221 datagram buffers and stream limits.
    pub fn build_transport_config(&self) -> Result<Arc<TransportConfig>, CultNetQuicError> {
        let mut transport = TransportConfig::default();
        if let Some(idle) = self.max_idle_timeout {
            let idle_varint = quinn::IdleTimeout::try_from(idle).map_err(|e| {
                CultNetQuicError::TlsConfig(format!("invalid max_idle_timeout: {e}"))
            })?;
            transport.max_idle_timeout(Some(idle_varint));
        } else {
            transport.max_idle_timeout(None);
        }
        transport.keep_alive_interval(self.keep_alive_interval);
        transport.datagram_receive_buffer_size(self.datagram_receive_buffer_size);
        transport.datagram_send_buffer_size(self.datagram_send_buffer_size);
        transport.max_concurrent_bidi_streams(VarInt::from_u32(self.max_concurrent_bidi_streams));
        transport.max_concurrent_uni_streams(VarInt::from_u32(self.max_concurrent_uni_streams));
        Ok(Arc::new(transport))
    }

    /// Builds a `quinn::ServerConfig` enforcing mutual TLS 1.3 RFC 7250 RPK authentication.
    #[allow(deprecated)] // Spec pins ring 0.17 / rustls 0.23 ring provider rather than aws-lc-rs.
    pub fn build_quinn_server_config(
        &self,
        identity: &RpkIdentity,
        client_trust: TrustPolicy,
    ) -> Result<QuinnServerConfig, CultNetQuicError> {
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let verifier = Arc::new(RpkVerifier::new(client_trust));
        let resolver = Arc::new(StaticRpkResolver::new(identity.certified_key()));

        let mut rustls_cfg = rustls::ServerConfig::builder_with_provider(provider)
            .with_protocol_versions(&[&rustls::version::TLS13])
            .map_err(|e| CultNetQuicError::TlsConfig(e.to_string()))?
            .with_client_cert_verifier(verifier)
            .with_cert_resolver(resolver);
        rustls_cfg.alpn_protocols = vec![self.alpn.clone()];
        // Disable TLS 1.3 session resumption/tickets so TrustPolicy revocations always re-run RpkVerifier.
        rustls_cfg.session_storage = Arc::new(rustls::server::NoServerSessionStorage {});
        rustls_cfg.send_tls13_tickets = 0;

        let quic_tls = QuicServerConfig::try_from(rustls_cfg)
            .map_err(|e| CultNetQuicError::TlsConfig(e.to_string()))?;
        let mut server_cfg = QuinnServerConfig::with_crypto(Arc::new(quic_tls));
        server_cfg.transport_config(self.build_transport_config()?);
        Ok(server_cfg)
    }

    /// Builds a `quinn::ClientConfig` enforcing mutual TLS 1.3 RFC 7250 RPK authentication.
    #[allow(deprecated)] // Spec pins ring 0.17 / rustls 0.23 ring provider rather than aws-lc-rs.
    pub fn build_quinn_client_config(
        &self,
        identity: &RpkIdentity,
        server_trust: TrustPolicy,
    ) -> Result<QuinnClientConfig, CultNetQuicError> {
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let verifier = Arc::new(RpkVerifier::new(server_trust));
        let resolver = Arc::new(StaticRpkResolver::new(identity.certified_key()));

        let mut rustls_cfg = rustls::ClientConfig::builder_with_provider(provider)
            .with_protocol_versions(&[&rustls::version::TLS13])
            .map_err(|e| CultNetQuicError::TlsConfig(e.to_string()))?
            .dangerous()
            .with_custom_certificate_verifier(verifier)
            .with_client_cert_resolver(resolver);
        rustls_cfg.alpn_protocols = vec![self.alpn.clone()];
        // Disable client-side TLS 1.3 PSK/ticket resumption so server RPK pinning/verification always executes.
        rustls_cfg.resumption = rustls::client::Resumption::disabled();

        let quic_tls = QuicClientConfig::try_from(rustls_cfg)
            .map_err(|e| CultNetQuicError::TlsConfig(e.to_string()))?;
        let mut client_cfg = QuinnClientConfig::new(Arc::new(quic_tls));
        client_cfg.transport_config(self.build_transport_config()?);
        Ok(client_cfg)
    }
}
