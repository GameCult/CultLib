use std::collections::HashSet;
use std::fmt;
use std::str::FromStr;
use std::sync::{Arc, RwLock};

use ring::digest::{SHA256, digest};
use ring::rand::{SecureRandom, SystemRandom};
use ring::signature::{Ed25519KeyPair, KeyPair};
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::crypto::{CryptoProvider, verify_tls13_signature_with_raw_key};
use rustls::pki_types::{
    CertificateDer, ServerName, SubjectPublicKeyInfoDer, UnixTime,
};
use rustls::server::danger::{ClientCertVerified, ClientCertVerifier};
use rustls::sign::{CertifiedKey, Signer, SigningKey};
use rustls::{
    CertificateError, DigitallySignedStruct, DistinguishedName, Error as RustlsError,
    PeerIncompatible, SignatureAlgorithm, SignatureScheme,
};
use zeroize::Zeroizing;

use crate::error::CultNetQuicError;

/// ASN.1 DER prefix for an RFC 8410 Ed25519 `SubjectPublicKeyInfo` (12 bytes).
///
/// ```text
/// 30 2a             SEQUENCE (42 bytes)
///   30 05           SEQUENCE (5 bytes) - AlgorithmIdentifier
///     06 03 2b6570  OID 1.3.101.112 (id-Ed25519)
///   03 21 00        BIT STRING (33 bytes, 0 unused bits)
/// ```
pub const ED25519_SPKI_PREFIX: [u8; 12] = [
    0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00,
];

/// Exact byte length of an RFC 8410 Ed25519 `SubjectPublicKeyInfo` DER structure.
pub const ED25519_SPKI_LEN: usize = 44;

/// ASN.1 DER prefix for an RFC 8410 Ed25519 PKCS#8 v1 `PrivateKeyInfo` (16 bytes).
const ED25519_PKCS8_V1_PREFIX: [u8; 16] = [
    0x30, 0x2e, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20,
];

/// Stable 32-byte peer identifier: `SHA-256(RFC 8410 Ed25519 44-byte SPKI DER)`.
#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct PeerId(pub [u8; 32]);

impl PeerId {
    /// Wraps raw 32 SHA-256 digest bytes as a [`PeerId`].
    #[must_use]
    pub const fn from_bytes(bytes: [u8; 32]) -> Self {
        Self(bytes)
    }

    /// Returns the raw 32-byte SHA-256 digest.
    #[must_use]
    pub const fn as_bytes(&self) -> &[u8; 32] {
        &self.0
    }

    /// Validates an RFC 8410 Ed25519 44-byte SPKI DER buffer and hashes it with SHA-256.
    pub fn from_spki_der(spki_der: &[u8]) -> Result<Self, CultNetQuicError> {
        validate_ed25519_spki_der(spki_der)?;
        let hash = digest(&SHA256, spki_der);
        let mut out = [0u8; 32];
        out.copy_from_slice(hash.as_ref());
        Ok(Self(out))
    }

    /// Constructs the RFC 8410 SPKI DER for a raw 32-byte Ed25519 public key and hashes it.
    #[must_use]
    pub fn from_ed25519_pubkey(pubkey: &[u8; 32]) -> Self {
        let spki = encode_ed25519_spki(pubkey);
        let hash = digest(&SHA256, &spki);
        let mut out = [0u8; 32];
        out.copy_from_slice(hash.as_ref());
        Self(out)
    }

    /// Encodes the [`PeerId`] as 64 lowercase hexadecimal characters.
    #[must_use]
    pub fn to_hex(&self) -> String {
        const HEX: &[u8; 16] = b"0123456789abcdef";
        let mut out = String::with_capacity(64);
        for &b in &self.0 {
            out.push(HEX[(b >> 4) as usize] as char);
            out.push(HEX[(b & 0x0f) as usize] as char);
        }
        out
    }

    /// Decodes a 64-character hexadecimal string into a [`PeerId`].
    pub fn from_hex(hex: &str) -> Result<Self, CultNetQuicError> {
        let s = hex.trim();
        if s.len() != 64 {
            return Err(CultNetQuicError::InvalidPeerId(format!(
                "expected 64 hex chars, got {}",
                s.len()
            )));
        }
        let mut out = [0u8; 32];
        let bytes = s.as_bytes();
        for i in 0..32 {
            let hi = decode_nibble(bytes[i * 2])?;
            let lo = decode_nibble(bytes[i * 2 + 1])?;
            out[i] = (hi << 4) | lo;
        }
        Ok(Self(out))
    }
}

fn decode_nibble(b: u8) -> Result<u8, CultNetQuicError> {
    match b {
        b'0'..=b'9' => Ok(b - b'0'),
        b'a'..=b'f' => Ok(b - b'a' + 10),
        b'A'..=b'F' => Ok(b - b'A' + 10),
        _ => Err(CultNetQuicError::InvalidPeerId(format!(
            "invalid hex byte 0x{b:02x}"
        ))),
    }
}

impl fmt::Debug for PeerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "PeerId({})", &self.to_hex()[..16])
    }
}

impl fmt::Display for PeerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.to_hex())
    }
}

impl FromStr for PeerId {
    type Err = CultNetQuicError;

    fn from_str(s: &str) -> Result<Self, Self::Err> {
        Self::from_hex(s)
    }
}

/// Validates that `spki_der` is a 44-byte RFC 8410 Ed25519 `SubjectPublicKeyInfo`.
pub fn validate_ed25519_spki_der(spki_der: &[u8]) -> Result<(), CultNetQuicError> {
    if spki_der.len() != ED25519_SPKI_LEN {
        return Err(CultNetQuicError::InvalidSpki(format!(
            "expected {ED25519_SPKI_LEN} bytes, got {}",
            spki_der.len()
        )));
    }
    if spki_der[..ED25519_SPKI_PREFIX.len()] != ED25519_SPKI_PREFIX {
        return Err(CultNetQuicError::InvalidSpki(
            "SPKI header does not match RFC 8410 Ed25519 prefix".to_string(),
        ));
    }
    Ok(())
}

/// Encodes a raw 32-byte Ed25519 public key into a 44-byte RFC 8410 SPKI DER array.
#[must_use]
pub fn encode_ed25519_spki(pubkey: &[u8; 32]) -> [u8; ED25519_SPKI_LEN] {
    let mut spki = [0u8; ED25519_SPKI_LEN];
    spki[..12].copy_from_slice(&ED25519_SPKI_PREFIX);
    spki[12..].copy_from_slice(pubkey);
    spki
}

/// Ed25519 Raw Public Key identity for TLS 1.3 (RFC 7250).
///
/// The private seed material is held in [`Zeroizing`] memory and scrubbed on drop.
pub struct RpkIdentity {
    seed: Zeroizing<[u8; 32]>,
    key_pair: Arc<Ed25519KeyPair>,
    public_key: [u8; 32],
    spki_der: [u8; ED25519_SPKI_LEN],
    peer_id: PeerId,
}

impl RpkIdentity {
    /// Generates a fresh Ed25519 RPK identity from the OS CSPRNG.
    pub fn generate() -> Result<Self, CultNetQuicError> {
        let mut seed = Zeroizing::new([0u8; 32]);
        SystemRandom::new()
            .fill(seed.as_mut())
            .map_err(|_| CultNetQuicError::InvalidKey("OS CSPRNG fill failed".to_string()))?;
        Self::from_seed(*seed)
    }

    /// Derives an Ed25519 RPK identity deterministically from a 32-byte seed.
    ///
    /// Produces the exact same 32-byte Ed25519 public key as `ed25519_dalek::SigningKey::from_bytes(&seed)`.
    pub fn from_seed(seed: [u8; 32]) -> Result<Self, CultNetQuicError> {
        let seed = Zeroizing::new(seed);
        let key_pair = Ed25519KeyPair::from_seed_unchecked(seed.as_ref())
            .map_err(|e| CultNetQuicError::InvalidKey(format!("ring rejected seed: {e}")))?;
        let mut public_key = [0u8; 32];
        let pk_slice = key_pair.public_key().as_ref();
        if pk_slice.len() != 32 {
            return Err(CultNetQuicError::InvalidKey(format!(
                "unexpected Ed25519 public key length {}",
                pk_slice.len()
            )));
        }
        public_key.copy_from_slice(pk_slice);
        let spki_der = encode_ed25519_spki(&public_key);
        let peer_id = PeerId::from_spki_der(&spki_der)?;
        Ok(Self {
            seed,
            key_pair: Arc::new(key_pair),
            public_key,
            spki_der,
            peer_id,
        })
    }

    /// Parses an RFC 8410 Ed25519 PKCS#8 v1 (48-byte) or v2 DER private key.
    pub fn from_pkcs8_der(pkcs8_der: &[u8]) -> Result<Self, CultNetQuicError> {
        // First verify ring accepts the PKCS#8 document (either v1 or v2).
        let _kp = Ed25519KeyPair::from_pkcs8_maybe_unchecked(pkcs8_der)
            .map_err(|e| CultNetQuicError::InvalidKey(format!("invalid PKCS#8 DER: {e}")))?;
        // Extract the 32-byte seed from RFC 8410 PKCS#8 v1 or v2 structure.
        let seed = extract_ed25519_seed_from_pkcs8(pkcs8_der)?;
        Self::from_seed(*seed)
    }

    /// Returns the raw 32-byte Ed25519 private seed.
    #[must_use]
    pub fn seed_bytes(&self) -> &[u8; 32] {
        &self.seed
    }

    /// Returns the raw 32-byte Ed25519 public key.
    #[must_use]
    pub const fn public_key_bytes(&self) -> &[u8; 32] {
        &self.public_key
    }

    /// Returns the 44-byte RFC 8410 Ed25519 `SubjectPublicKeyInfo` DER encoding.
    #[must_use]
    pub const fn spki_der(&self) -> &[u8; ED25519_SPKI_LEN] {
        &self.spki_der
    }

    /// Returns the [`PeerId`] (`SHA-256(spki_der)`).
    #[must_use]
    pub const fn peer_id(&self) -> PeerId {
        self.peer_id
    }

    /// Encodes the identity as a 48-byte RFC 8410 PKCS#8 v1 DER private key.
    #[must_use]
    pub fn to_pkcs8_v1_der(&self) -> Zeroizing<Vec<u8>> {
        let mut der = Zeroizing::new(Vec::with_capacity(48));
        der.extend_from_slice(&ED25519_PKCS8_V1_PREFIX);
        der.extend_from_slice(self.seed.as_ref());
        der
    }

    /// Builds a `rustls` [`CertifiedKey`] containing the 44-byte RPK SPKI DER and Ed25519 signer.
    pub(crate) fn certified_key(&self) -> Arc<CertifiedKey> {
        let cert = CertificateDer::from(self.spki_der.to_vec());
        let signing_key: Arc<dyn SigningKey> = Arc::new(Ed25519SigningKey {
            key_pair: Arc::clone(&self.key_pair),
        });
        Arc::new(CertifiedKey::new(vec![cert], signing_key))
    }
}

impl fmt::Debug for RpkIdentity {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("RpkIdentity")
            .field("peer_id", &self.peer_id)
            .finish_non_exhaustive()
    }
}

fn extract_ed25519_seed_from_pkcs8(der: &[u8]) -> Result<Zeroizing<[u8; 32]>, CultNetQuicError> {
    if der.len() == 48 && der[..16] == ED25519_PKCS8_V1_PREFIX {
        let mut seed = Zeroizing::new([0u8; 32]);
        seed.copy_from_slice(&der[16..48]);
        return Ok(seed);
    }
    // RFC 8410 PKCS#8 v2 (OneAsymmetricKey) as generated by ring::signature::Ed25519KeyPair::generate_pkcs8:
    // 30 53 02 01 01 30 05 06 03 2b 65 70 04 22 04 20 <32-byte seed> a1 23 03 21 00 <32-byte pubkey>
    // Or 30 51 ... when short/variant header: look for algorithm OID 06 03 2b 65 70 followed by 04 22 04 20 <32 bytes>.
    const MARKER: [u8; 9] = [0x06, 0x03, 0x2b, 0x65, 0x70, 0x04, 0x22, 0x04, 0x20];
    if let Some(pos) = der.windows(MARKER.len()).position(|w| w == MARKER) {
        let seed_start = pos + MARKER.len();
        if der.len() >= seed_start + 32 {
            let mut seed = Zeroizing::new([0u8; 32]);
            seed.copy_from_slice(&der[seed_start..seed_start + 32]);
            return Ok(seed);
        }
    }
    Err(CultNetQuicError::InvalidKey(
        "could not extract 32-byte Ed25519 seed from PKCS#8 DER".to_string(),
    ))
}

#[derive(Debug)]
struct Ed25519SigningKey {
    key_pair: Arc<Ed25519KeyPair>,
}

impl SigningKey for Ed25519SigningKey {
    fn choose_scheme(&self, offered: &[SignatureScheme]) -> Option<Box<dyn Signer>> {
        if offered.contains(&SignatureScheme::ED25519) {
            Some(Box::new(Ed25519Signer {
                key_pair: Arc::clone(&self.key_pair),
            }))
        } else {
            None
        }
    }

    fn algorithm(&self) -> SignatureAlgorithm {
        SignatureAlgorithm::ED25519
    }
}

#[derive(Debug)]
struct Ed25519Signer {
    key_pair: Arc<Ed25519KeyPair>,
}

impl Signer for Ed25519Signer {
    fn sign(&self, message: &[u8]) -> Result<Vec<u8>, RustlsError> {
        Ok(self.key_pair.sign(message).as_ref().to_vec())
    }

    fn scheme(&self) -> SignatureScheme {
        SignatureScheme::ED25519
    }
}

/// Explicit RPK peer verification policy.
///
/// Defaults to fail-closed (`AllowList` with an empty set). Allowing arbitrary RPKs
/// requires explicit opt-in via [`TrustPolicy::allow_any_rpk_insecure_opt_in`].
#[derive(Clone, Debug)]
pub enum TrustPolicy {
    /// Pin exactly one remote [`PeerId`].
    Pinned(PeerId),
    /// Dynamic thread-safe allowlist of permitted [`PeerId`]s.
    AllowList(Arc<RwLock<HashSet<PeerId>>>),
    /// Explicit opt-in: accept any valid Ed25519 RFC 7250 Raw Public Key.
    AllowAnyRpk,
}

impl Default for TrustPolicy {
    fn default() -> Self {
        Self::allow_list(std::iter::empty())
    }
}

impl TrustPolicy {
    /// Creates a fail-closed empty allowlist trust policy.
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    /// Pins a single expected [`PeerId`].
    #[must_use]
    pub const fn pinned(peer_id: PeerId) -> Self {
        Self::Pinned(peer_id)
    }

    /// Creates a live [`RwLock<HashSet<PeerId>>`] allowlist initialized with `peers`.
    #[must_use]
    pub fn allow_list(peers: impl IntoIterator<Item = PeerId>) -> Self {
        let set: HashSet<PeerId> = peers.into_iter().collect();
        Self::AllowList(Arc::new(RwLock::new(set)))
    }

    /// Explicit opt-in that accepts any cryptographically valid Ed25519 Raw Public Key.
    #[must_use]
    pub const fn allow_any_rpk_insecure_opt_in() -> Self {
        Self::AllowAnyRpk
    }

    /// Adds a peer to an [`TrustPolicy::AllowList`]; returns `false` if policy is not an allowlist.
    pub fn allow_peer(&self, peer_id: PeerId) -> bool {
        match self {
            Self::AllowList(set) => {
                if let Ok(mut guard) = set.write() {
                    guard.insert(peer_id);
                    true
                } else {
                    false
                }
            }
            _ => false,
        }
    }

    /// Removes a peer from an [`TrustPolicy::AllowList`]; returns `false` if policy is not an allowlist.
    pub fn revoke_peer(&self, peer_id: PeerId) -> bool {
        match self {
            Self::AllowList(set) => {
                if let Ok(mut guard) = set.write() {
                    guard.remove(&peer_id);
                    true
                } else {
                    false
                }
            }
            _ => false,
        }
    }

    /// Updates allowlist membership for `peer_id`.
    pub fn set_peer_allowed(&self, peer_id: PeerId, allowed: bool) -> bool {
        if allowed {
            self.allow_peer(peer_id)
        } else {
            self.revoke_peer(peer_id)
        }
    }

    /// Checks whether `peer_id` is authorized by this policy (fail-closed on poisoned lock).
    #[must_use]
    pub fn is_allowed(&self, peer_id: PeerId) -> bool {
        match self {
            Self::Pinned(expected) => *expected == peer_id,
            Self::AllowList(set) => set.read().map(|g| g.contains(&peer_id)).unwrap_or(false),
            Self::AllowAnyRpk => true,
        }
    }
}

/// Mutual TLS 1.3 RFC 7250 Raw Public Key verifier for both `rustls` clients and servers.
#[derive(Debug)]
pub struct RpkVerifier {
    policy: TrustPolicy,
    provider: Arc<CryptoProvider>,
}

impl RpkVerifier {
    /// Creates an [`RpkVerifier`] backed by the given [`TrustPolicy`] and `ring` crypto provider.
    #[must_use]
    #[allow(deprecated)] // Spec pins ring 0.17 / rustls 0.23 ring provider rather than aws-lc-rs.
    pub fn new(policy: TrustPolicy) -> Self {
        Self {
            policy,
            provider: Arc::new(rustls::crypto::ring::default_provider()),
        }
    }

    /// Returns a reference to the underlying [`TrustPolicy`].
    #[must_use]
    pub const fn policy(&self) -> &TrustPolicy {
        &self.policy
    }

    fn verify_rpk_spki(
        &self,
        end_entity: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
    ) -> Result<(), RustlsError> {
        if !intermediates.is_empty() {
            return Err(RustlsError::InvalidCertificate(
                CertificateError::ApplicationVerificationFailure,
            ));
        }
        let peer_id = PeerId::from_spki_der(end_entity.as_ref()).map_err(|_| {
            RustlsError::InvalidCertificate(CertificateError::BadEncoding)
        })?;
        if !self.policy.is_allowed(peer_id) {
            return Err(RustlsError::InvalidCertificate(
                CertificateError::ApplicationVerificationFailure,
            ));
        }
        Ok(())
    }

    fn verify_raw_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, RustlsError> {
        verify_tls13_signature_with_raw_key(
            message,
            &SubjectPublicKeyInfoDer::from(cert.as_ref()),
            dss,
            &self.provider.signature_verification_algorithms,
        )
    }
}

impl ServerCertVerifier for RpkVerifier {
    fn verify_server_cert(
        &self,
        end_entity: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
        _server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, RustlsError> {
        self.verify_rpk_spki(end_entity, intermediates)?;
        Ok(ServerCertVerified::assertion())
    }

    fn verify_tls12_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, RustlsError> {
        Err(RustlsError::PeerIncompatible(PeerIncompatible::Tls12NotOffered))
    }

    fn verify_tls13_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, RustlsError> {
        self.verify_raw_signature(message, cert, dss)
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        vec![SignatureScheme::ED25519]
    }

    fn requires_raw_public_keys(&self) -> bool {
        true
    }
}

impl ClientCertVerifier for RpkVerifier {
    fn root_hint_subjects(&self) -> &[DistinguishedName] {
        &[]
    }

    fn verify_client_cert(
        &self,
        end_entity: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
        _now: UnixTime,
    ) -> Result<ClientCertVerified, RustlsError> {
        self.verify_rpk_spki(end_entity, intermediates)?;
        Ok(ClientCertVerified::assertion())
    }

    fn verify_tls12_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, RustlsError> {
        Err(RustlsError::PeerIncompatible(PeerIncompatible::Tls12NotOffered))
    }

    fn verify_tls13_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, RustlsError> {
        self.verify_raw_signature(message, cert, dss)
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        vec![SignatureScheme::ED25519]
    }

    fn client_auth_mandatory(&self) -> bool {
        true
    }

    fn requires_raw_public_keys(&self) -> bool {
        true
    }
}

/// Resolves a single RPK [`CertifiedKey`] for `rustls` servers and clients with `only_raw_public_keys() == true`.
#[derive(Debug)]
pub(crate) struct StaticRpkResolver {
    key: Arc<CertifiedKey>,
}

impl StaticRpkResolver {
    pub(crate) fn new(key: Arc<CertifiedKey>) -> Self {
        Self { key }
    }
}

impl rustls::server::ResolvesServerCert for StaticRpkResolver {
    fn resolve(&self, _client_hello: rustls::server::ClientHello<'_>) -> Option<Arc<CertifiedKey>> {
        Some(Arc::clone(&self.key))
    }

    fn only_raw_public_keys(&self) -> bool {
        true
    }
}

impl rustls::client::ResolvesClientCert for StaticRpkResolver {
    fn resolve(
        &self,
        _root_hint_subjects: &[&[u8]],
        _sigschemes: &[SignatureScheme],
    ) -> Option<Arc<CertifiedKey>> {
        Some(Arc::clone(&self.key))
    }

    fn has_certs(&self) -> bool {
        true
    }

    fn only_raw_public_keys(&self) -> bool {
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use ed25519_dalek::SigningKey;

    #[test]
    fn rpk_seed_matches_ed25519_dalek_and_derives_consistent_peer_id() {
        let seed: [u8; 32] = [
            0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee,
            0xff, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0a, 0x0b, 0x0c, 0x0d,
            0x0e, 0x0f, 0x10, 0x11,
        ];
        let dalek_signing = SigningKey::from_bytes(&seed);
        let dalek_pub = dalek_signing.verifying_key().to_bytes();

        let identity = RpkIdentity::from_seed(seed).expect("seed should construct RpkIdentity");
        assert_eq!(identity.public_key_bytes(), &dalek_pub);
        assert_eq!(identity.spki_der().len(), ED25519_SPKI_LEN);
        assert_eq!(&identity.spki_der()[..12], &ED25519_SPKI_PREFIX);
        assert_eq!(&identity.spki_der()[12..], &dalek_pub);

        let peer_from_spki =
            PeerId::from_spki_der(identity.spki_der()).expect("SPKI DER should hash to PeerId");
        let peer_from_pub = PeerId::from_ed25519_pubkey(&dalek_pub);
        assert_eq!(identity.peer_id(), peer_from_spki);
        assert_eq!(peer_from_spki, peer_from_pub);
        assert_ne!(peer_from_spki, PeerId::from_bytes([0u8; 32]));

        let hex = peer_from_spki.to_hex();
        assert_eq!(hex.len(), 64);
        let parsed = PeerId::from_hex(&hex).expect("hex round-trip should succeed");
        assert_eq!(parsed, peer_from_spki);

        let pkcs8 = identity.to_pkcs8_v1_der();
        let reloaded = RpkIdentity::from_pkcs8_der(&pkcs8).expect("PKCS#8 v1 should reload");
        assert_eq!(reloaded.peer_id(), identity.peer_id());
        assert_eq!(reloaded.public_key_bytes(), identity.public_key_bytes());
    }
}
