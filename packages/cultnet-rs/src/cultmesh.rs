use anyhow::Result;
use anyhow::anyhow;
use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use chrono::DateTime;
use chrono::SecondsFormat;
use chrono::Utc;
use hmac::Hmac;
use hmac::Mac;
use serde::Deserialize;
use serde::Serialize;
use sha2::Sha256;
use std::collections::BTreeMap;
use std::collections::BTreeSet;
use std::fmt;
use std::net::IpAddr;
use std::net::Ipv4Addr;
use std::net::Ipv6Addr;
use std::net::SocketAddr;
use std::net::ToSocketAddrs;
use std::net::UdpSocket;
use std::sync::Arc;
use std::thread;
use std::time::Duration;
use std::time::Instant;
use zeroize::Zeroizing;

use crate::CultNetQuicClientOptions;
use crate::CultNetQuicEndpoint;
use crate::CultNetQuicServerHub;
use crate::CultNetQuicServerHubOptions;
use crate::CultNetQuicSocketOptions;
use crate::CultNetQuicTransportConnection;
use crate::CultNetRudpSocketMode;
use crate::CultNetRudpSocketTransportConnection;
use crate::CultNetRudpSocketTransportOptions;
use crate::CultNetSchemaRegistry;
use crate::CultNetShardCatalog;
use crate::builtin_schema_registry;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultMeshPeerCard {
    pub peer_id: String,
    pub verse_id: String,
    pub endpoints: Vec<String>,
    pub roles: Vec<String>,
    pub shard_ids: Vec<String>,
    pub authority_lease_id: Option<String>,
}

impl CultMeshPeerCard {
    pub fn new(
        peer_id: impl Into<String>,
        verse_id: impl Into<String>,
        endpoints: impl IntoIterator<Item = impl Into<String>>,
    ) -> Self {
        Self {
            peer_id: peer_id.into(),
            verse_id: verse_id.into(),
            endpoints: endpoints.into_iter().map(Into::into).collect(),
            roles: Vec::new(),
            shard_ids: Vec::new(),
            authority_lease_id: None,
        }
    }

    pub fn with_roles(mut self, roles: impl IntoIterator<Item = impl Into<String>>) -> Self {
        self.roles = roles.into_iter().map(Into::into).collect();
        self
    }

    pub fn with_shard_ids(
        mut self,
        shard_ids: impl IntoIterator<Item = impl Into<String>>,
    ) -> Self {
        self.shard_ids = shard_ids.into_iter().map(Into::into).collect();
        self
    }

    pub fn with_authority_lease_id(mut self, authority_lease_id: impl Into<String>) -> Self {
        self.authority_lease_id = Some(authority_lease_id.into());
        self
    }

    pub fn rudp_endpoint(&self) -> Result<CultNetRudpEndpoint> {
        let endpoint = self
            .endpoints
            .iter()
            .find(|endpoint| endpoint.to_ascii_lowercase().starts_with("rudp://"))
            .ok_or_else(|| anyhow!("Peer {} does not advertise a RUDP endpoint", self.peer_id))?;
        CultMesh::parse_rudp_endpoint(endpoint)
    }

    pub fn quic_endpoint(&self) -> Result<CultNetQuicEndpoint> {
        let endpoint = self
            .endpoints
            .iter()
            .find(|endpoint| endpoint.to_ascii_lowercase().starts_with("cultnet+quic://"))
            .ok_or_else(|| anyhow!("Peer {} does not advertise a QUIC endpoint", self.peer_id))?;
        CultMesh::parse_quic_endpoint(endpoint)
    }
}

#[derive(Clone, Debug, Default)]
pub struct CultMeshPeerCatalog {
    peers: BTreeMap<String, CultMeshPeerCard>,
}

impl CultMeshPeerCatalog {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn upsert(&mut self, peer: CultMeshPeerCard) -> Result<()> {
        require_non_empty(&peer.peer_id, "peer.peer_id")?;
        require_non_empty(&peer.verse_id, "peer.verse_id")?;
        self.peers.insert(peer.peer_id.clone(), peer);
        Ok(())
    }

    pub fn get(&self, peer_id: &str) -> Option<&CultMeshPeerCard> {
        self.peers.get(peer_id)
    }

    pub fn peers(&self) -> Vec<CultMeshPeerCard> {
        self.peers.values().cloned().collect()
    }

    pub fn find(&self, verse_id: &str, role: Option<&str>) -> Vec<CultMeshPeerCard> {
        self.peers
            .values()
            .filter(|peer| {
                peer.verse_id == verse_id
                    && role.is_none_or(|role| peer.roles.iter().any(|value| value == role))
            })
            .cloned()
            .collect()
    }

    pub fn find_authorized(
        &self,
        verse_id: &str,
        role: &str,
        leases: &CultMeshAuthorityLeaseCatalog,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
    ) -> Vec<CultMeshPeerCard> {
        self.find(verse_id, Some(role))
            .into_iter()
            .filter(|peer| leases.is_authorized(peer, role, shard_id, at))
            .collect()
    }

    pub fn first_authorized(
        &self,
        verse_id: &str,
        role: &str,
        leases: &CultMeshAuthorityLeaseCatalog,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
    ) -> Option<CultMeshPeerCard> {
        self.find_authorized(verse_id, role, leases, shard_id, at)
            .into_iter()
            .next()
    }
}

type HmacSha256 = Hmac<Sha256>;

const AUTHORITY_LEASE_PAYLOAD_VERSION: &str = "cultmesh.authority_lease.v1";

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CultMeshAuthorityLease {
    pub lease_id: String,
    pub verse_id: String,
    pub peer_id: String,
    #[serde(default)]
    pub roles: Vec<String>,
    #[serde(default)]
    pub shard_ids: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub issuer_runtime_id: Option<String>,
    pub valid_from: DateTime<Utc>,
    pub expires_at: DateTime<Utc>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub authority_epoch: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub signature: Option<String>,
    #[serde(default)]
    pub revoked: bool,
}

impl CultMeshAuthorityLease {
    pub fn signature_payload(&self) -> Result<Vec<u8>> {
        let valid_from = self.valid_from.to_rfc3339_opts(SecondsFormat::Millis, true);
        let expires_at = self.expires_at.to_rfc3339_opts(SecondsFormat::Millis, true);
        let issuer = self.issuer_runtime_id.as_deref().unwrap_or("local");
        let epoch = self.authority_epoch.unwrap_or(0);
        let payload = (
            AUTHORITY_LEASE_PAYLOAD_VERSION,
            self.lease_id.as_str(),
            self.verse_id.as_str(),
            self.peer_id.as_str(),
            self.roles.as_slice(),
            valid_from.as_str(),
            expires_at.as_str(),
            self.shard_ids.as_slice(),
            issuer,
            epoch,
        );
        Ok(rmp_serde::to_vec(&payload)?)
    }

    pub fn covers(
        &self,
        peer: &CultMeshPeerCard,
        role: &str,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
    ) -> bool {
        !self.revoked
            && !role.trim().is_empty()
            && at >= self.valid_from
            && at < self.expires_at
            && self.verse_id == peer.verse_id
            && self.peer_id == peer.peer_id
            && peer.authority_lease_id.as_deref() == Some(self.lease_id.as_str())
            && self.roles.iter().any(|value| value == role)
            && peer.roles.iter().any(|value| value == role)
            && shard_id.is_none_or(|shard_id| {
                shard_id.trim().is_empty()
                    || self.shard_ids.is_empty()
                    || self.shard_ids.iter().any(|value| value == shard_id)
            })
    }
}

pub trait CultMeshAuthorityLeaseVerifier: Send + Sync {
    fn verify(&self, lease: &CultMeshAuthorityLease) -> bool;
}

#[derive(Clone)]
pub struct CultMeshHmacAuthorityLeaseVerifier {
    keys_by_issuer: BTreeMap<String, Zeroizing<Vec<u8>>>,
}

impl fmt::Debug for CultMeshHmacAuthorityLeaseVerifier {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let issuers: Vec<&str> = self.keys_by_issuer.keys().map(String::as_str).collect();
        f.debug_struct("CultMeshHmacAuthorityLeaseVerifier")
            .field("issuers", &issuers)
            .finish()
    }
}

impl CultMeshHmacAuthorityLeaseVerifier {
    pub fn new<I, K, V>(keys_by_issuer: I) -> Result<Self>
    where
        I: IntoIterator<Item = (K, V)>,
        K: Into<String>,
        V: AsRef<[u8]>,
    {
        let mut map = BTreeMap::new();
        for (issuer, key) in keys_by_issuer {
            let issuer = issuer.into();
            require_non_empty(&issuer, "issuer")?;
            let secret = key.as_ref();
            if secret.is_empty() || secret.iter().all(|byte| byte.is_ascii_whitespace()) {
                return Err(anyhow!(
                    "CultMesh HMAC authority lease secret for issuer '{issuer}' must not be empty or whitespace-only"
                ));
            }
            map.insert(issuer, Zeroizing::new(secret.to_vec()));
        }
        Ok(Self {
            keys_by_issuer: map,
        })
    }

    pub fn sign(&self, lease: &CultMeshAuthorityLease) -> Result<String> {
        let issuer = lease.issuer_runtime_id.as_deref().unwrap_or("local");
        let key = self
            .keys_by_issuer
            .get(issuer)
            .ok_or_else(|| anyhow!("No HMAC lease key registered for issuer '{issuer}'"))?;
        let payload = lease.signature_payload()?;
        let mut mac = <HmacSha256 as Mac>::new_from_slice(key.as_slice())?;
        mac.update(&payload);
        let digest = mac.finalize().into_bytes();
        let encoded = URL_SAFE_NO_PAD.encode(digest);
        Ok(format!("hmac-sha256:{encoded}"))
    }

    pub fn issue(&self, mut lease: CultMeshAuthorityLease) -> Result<CultMeshAuthorityLease> {
        lease.signature = Some(self.sign(&lease)?);
        Ok(lease)
    }
}

impl CultMeshAuthorityLeaseVerifier for CultMeshHmacAuthorityLeaseVerifier {
    fn verify(&self, lease: &CultMeshAuthorityLease) -> bool {
        let Some(encoded_tag) = lease
            .signature
            .as_deref()
            .and_then(|sig| sig.strip_prefix("hmac-sha256:"))
        else {
            return false;
        };
        let Ok(decoded_tag) = URL_SAFE_NO_PAD.decode(encoded_tag) else {
            return false;
        };
        let issuer = lease.issuer_runtime_id.as_deref().unwrap_or("local");
        let Some(key) = self.keys_by_issuer.get(issuer) else {
            return false;
        };
        let Ok(payload) = lease.signature_payload() else {
            return false;
        };
        let Ok(mut mac) = <HmacSha256 as Mac>::new_from_slice(key.as_slice()) else {
            return false;
        };
        mac.update(&payload);
        mac.verify_slice(&decoded_tag).is_ok()
    }
}

/// Fail-closed authority lease catalog.
///
/// Monotonic `authority_epoch` is tracked per `(verse_id, peer_id)` scope to match
/// C#/TS/Kotlin/Python parity. When rotating or taking over a peer with a new lease,
/// explicitly call `revoke(old_lease_id)` (or advance `authority_epoch`).
#[derive(Clone)]
pub struct CultMeshAuthorityLeaseCatalog {
    leases: BTreeMap<String, CultMeshAuthorityLease>,
    revoked_lease_ids: BTreeSet<String>,
    max_epoch_by_scope: BTreeMap<(String, String), u64>,
    verifier: Option<Arc<dyn CultMeshAuthorityLeaseVerifier>>,
    require_verified_signatures: bool,
    allow_unsigned_local_leases: bool,
}

impl fmt::Debug for CultMeshAuthorityLeaseCatalog {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CultMeshAuthorityLeaseCatalog")
            .field("lease_count", &self.leases.len())
            .field("revoked_count", &self.revoked_lease_ids.len())
            .field("has_verifier", &self.verifier.is_some())
            .field(
                "require_verified_signatures",
                &self.require_verified_signatures,
            )
            .field(
                "allow_unsigned_local_leases",
                &self.allow_unsigned_local_leases,
            )
            .finish()
    }
}

impl Default for CultMeshAuthorityLeaseCatalog {
    fn default() -> Self {
        Self::new()
    }
}

impl CultMeshAuthorityLeaseCatalog {
    pub fn new() -> Self {
        Self {
            leases: BTreeMap::new(),
            revoked_lease_ids: BTreeSet::new(),
            max_epoch_by_scope: BTreeMap::new(),
            verifier: None,
            require_verified_signatures: true,
            allow_unsigned_local_leases: false,
        }
    }

    pub fn with_verifier<V: CultMeshAuthorityLeaseVerifier + 'static>(verifier: V) -> Self {
        Self::with_shared_verifier(Arc::new(verifier))
    }

    pub fn with_shared_verifier(verifier: Arc<dyn CultMeshAuthorityLeaseVerifier>) -> Self {
        Self {
            verifier: Some(verifier),
            ..Self::new()
        }
    }

    pub fn unsigned_local_dev() -> Self {
        Self {
            require_verified_signatures: false,
            allow_unsigned_local_leases: true,
            ..Self::new()
        }
    }

    pub fn with_require_verified_signatures(mut self, require: bool) -> Self {
        self.require_verified_signatures = require;
        self
    }

    pub fn with_allow_unsigned_local_leases(mut self, allow: bool) -> Self {
        self.allow_unsigned_local_leases = allow;
        self
    }

    pub fn revoke(&mut self, lease_id: &str) -> Result<bool> {
        require_non_empty(lease_id, "lease_id")?;
        self.revoked_lease_ids.insert(lease_id.to_string());
        if let Some(lease) = self.leases.get_mut(lease_id) {
            lease.revoked = true;
            Ok(true)
        } else {
            Ok(false)
        }
    }

    pub fn is_revoked(&self, lease_id: &str) -> bool {
        self.revoked_lease_ids.contains(lease_id)
    }

    pub fn max_epoch_for(&self, verse_id: &str, peer_id: &str) -> Option<u64> {
        self.max_epoch_by_scope
            .get(&(verse_id.to_string(), peer_id.to_string()))
            .copied()
    }

    pub fn upsert(&mut self, lease: CultMeshAuthorityLease) -> Result<()> {
        require_non_empty(&lease.lease_id, "lease.lease_id")?;
        require_non_empty(&lease.verse_id, "lease.verse_id")?;
        require_non_empty(&lease.peer_id, "lease.peer_id")?;
        if let Some(issuer) = lease.issuer_runtime_id.as_deref() {
            require_non_empty(issuer, "lease.issuer_runtime_id")?;
        }
        if lease.expires_at <= lease.valid_from {
            return Err(anyhow!(
                "CultMesh authority lease expiry must be after valid_from"
            ));
        }
        if lease.revoked {
            return Err(anyhow!(
                "CultMesh authority lease cannot be upserted with revoked=true; call revoke(lease_id) instead"
            ));
        }

        // Verify signature and epoch policy before mutating catalog state.
        if let Some(verifier) = &self.verifier {
            let has_sig = lease
                .signature
                .as_deref()
                .is_some_and(|sig| !sig.trim().is_empty());
            if !has_sig || !verifier.verify(&lease) {
                return Err(anyhow!(
                    "CultMesh authority lease failed signature verification"
                ));
            }
        } else if self.require_verified_signatures || !self.allow_unsigned_local_leases {
            return Err(anyhow!(
                "CultMesh authority lease catalog requires a signature verifier unless unsigned local leases are explicitly enabled"
            ));
        }

        let require_epoch = self.verifier.is_some()
            || self.require_verified_signatures
            || !self.allow_unsigned_local_leases;
        if require_epoch && lease.authority_epoch.is_none() {
            return Err(anyhow!(
                "CultMesh authority lease requires authority_epoch unless unsigned local leases are enabled without signature verification"
            ));
        }

        if self.revoked_lease_ids.contains(&lease.lease_id) {
            return Err(anyhow!(
                "CultMesh authority lease {} was revoked and cannot be re-upserted",
                lease.lease_id
            ));
        }

        if let Some(existing) = self.leases.get(&lease.lease_id)
            && (existing.verse_id != lease.verse_id || existing.peer_id != lease.peer_id)
        {
            return Err(anyhow!(
                "CultMesh authority lease {} cannot rebind from ({}, {}) to ({}, {})",
                lease.lease_id,
                existing.verse_id,
                existing.peer_id,
                lease.verse_id,
                lease.peer_id
            ));
        }

        let scope_key = (lease.verse_id.clone(), lease.peer_id.clone());
        if let Some(&previous_epoch) = self.max_epoch_by_scope.get(&scope_key)
            && lease
                .authority_epoch
                .is_none_or(|epoch| epoch < previous_epoch)
        {
            return Err(anyhow!(
                "CultMesh authority lease authority_epoch must not regress"
            ));
        }
        if let Some(existing_epoch) = self
            .leases
            .get(&lease.lease_id)
            .and_then(|existing| existing.authority_epoch)
            && lease
                .authority_epoch
                .is_none_or(|epoch| epoch < existing_epoch)
        {
            return Err(anyhow!(
                "CultMesh authority lease authority_epoch must not regress"
            ));
        }

        if let Some(epoch) = lease.authority_epoch {
            let entry = self.max_epoch_by_scope.entry(scope_key).or_insert(epoch);
            *entry = (*entry).max(epoch);
        }
        self.leases.insert(lease.lease_id.clone(), lease);
        Ok(())
    }

    pub fn get(&self, lease_id: &str) -> Option<&CultMeshAuthorityLease> {
        self.leases.get(lease_id)
    }

    pub fn leases(&self) -> Vec<CultMeshAuthorityLease> {
        self.leases.values().cloned().collect()
    }

    pub fn is_authorized(
        &self,
        peer: &CultMeshPeerCard,
        role: &str,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
    ) -> bool {
        if role.trim().is_empty() {
            return false;
        }
        let Some(lease_id) = peer.authority_lease_id.as_deref() else {
            return false;
        };
        let Some(lease) = self.leases.get(lease_id) else {
            return false;
        };
        if lease.revoked || self.revoked_lease_ids.contains(&lease.lease_id) {
            return false;
        }
        let scope_key = (lease.verse_id.clone(), lease.peer_id.clone());
        if let Some(&max_epoch) = self.max_epoch_by_scope.get(&scope_key)
            && lease.authority_epoch.is_none_or(|epoch| epoch < max_epoch)
        {
            return false;
        }
        let require_epoch = self.verifier.is_some()
            || self.require_verified_signatures
            || !self.allow_unsigned_local_leases;
        if require_epoch && lease.authority_epoch.is_none() {
            return false;
        }
        if let Some(verifier) = &self.verifier {
            let has_sig = lease
                .signature
                .as_deref()
                .is_some_and(|sig| !sig.trim().is_empty());
            if !has_sig || !verifier.verify(lease) {
                return false;
            }
        } else if self.require_verified_signatures || !self.allow_unsigned_local_leases {
            return false;
        }
        lease.covers(peer, role, shard_id, at)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultNetRudpEndpoint {
    pub host: String,
    pub port: u16,
}

impl CultNetRudpEndpoint {
    pub fn uri(&self) -> String {
        if self.host.contains(':') && !self.host.starts_with('[') {
            format!("rudp://[{}]:{}", self.host, self.port)
        } else {
            format!("rudp://{}:{}", self.host, self.port)
        }
    }

    pub fn socket_addr(&self) -> Result<SocketAddr> {
        format!("{}:{}", socket_host(&self.host), self.port)
            .to_socket_addrs()
            .map_err(|error| anyhow!("Invalid RUDP socket endpoint {}: {error}", self.uri()))?
            .next()
            .ok_or_else(|| anyhow!("RUDP socket endpoint {} did not resolve", self.uri()))
    }
}

#[derive(Clone, Debug)]
pub struct CultMeshRudpSocketOptions {
    /// Local address to bind. Unset, a server binds loopback, and a client binds
    /// loopback for a loopback endpoint and the unspecified address of the
    /// endpoint's family otherwise, so it can reach a remote host.
    pub bind_host: Option<String>,
    pub bind_port: u16,
    pub read_timeout: Option<Duration>,
    pub initial_sequence: Option<u32>,
    pub resend_delay_ms: u64,
    pub max_payload_bytes: Option<u32>,
    pub max_fragment_bytes: Option<u32>,
    pub max_pending_reliable_packets: Option<u32>,
}

impl Default for CultMeshRudpSocketOptions {
    fn default() -> Self {
        Self {
            bind_host: None,
            bind_port: 0,
            read_timeout: Some(Duration::from_millis(20)),
            initial_sequence: None,
            resend_delay_ms: 250,
            max_payload_bytes: None,
            max_fragment_bytes: None,
            max_pending_reliable_packets: None,
        }
    }
}

#[derive(Clone, Debug)]
pub struct CultMeshRudpClientOptions {
    pub socket_options: CultMeshRudpSocketOptions,
    pub connect_payload: Vec<u8>,
    pub connect_timeout: Duration,
    pub poll_interval: Duration,
}

impl Default for CultMeshRudpClientOptions {
    fn default() -> Self {
        Self {
            socket_options: CultMeshRudpSocketOptions::default(),
            connect_payload: Vec::new(),
            connect_timeout: Duration::from_secs(1),
            poll_interval: Duration::from_millis(5),
        }
    }
}

pub struct CultMesh;

impl CultMesh {
    pub fn create_schema_registry() -> CultNetSchemaRegistry {
        CultNetSchemaRegistry::new()
    }

    pub fn create_builtin_schema_registry() -> Result<CultNetSchemaRegistry> {
        builtin_schema_registry()
    }

    pub fn create_shard_catalog() -> CultNetShardCatalog {
        CultNetShardCatalog::new()
    }

    pub fn create_peer_catalog() -> CultMeshPeerCatalog {
        CultMeshPeerCatalog::new()
    }

    pub fn create_authority_lease_catalog() -> CultMeshAuthorityLeaseCatalog {
        CultMeshAuthorityLeaseCatalog::new()
    }

    pub fn create_verified_authority_lease_catalog<V: CultMeshAuthorityLeaseVerifier + 'static>(
        verifier: V,
    ) -> CultMeshAuthorityLeaseCatalog {
        CultMeshAuthorityLeaseCatalog::with_verifier(verifier)
    }

    pub fn parse_rudp_endpoint(endpoint: &str) -> Result<CultNetRudpEndpoint> {
        cultnet_rudp_endpoint(endpoint)
    }

    pub fn parse_quic_endpoint(endpoint: &str) -> Result<CultNetQuicEndpoint> {
        CultNetQuicEndpoint::parse(endpoint)
    }

    pub fn create_quic_server(
        runtime_id: impl Into<String>,
        options: CultNetQuicSocketOptions,
    ) -> Result<CultNetQuicServerHub> {
        CultNetQuicServerHub::new(CultNetQuicServerHubOptions {
            runtime_id: runtime_id.into(),
            bind_host: options.bind_host,
            bind_port: options.bind_port,
            identity: options.identity,
            client_trust: options.trust_policy,
            alpn: options.alpn,
            max_peers: 256,
            max_frame_bytes: options.max_frame_bytes,
            max_idle_timeout: options.max_idle_timeout,
            keep_alive_interval: options.keep_alive_interval,
            transport_id: options.transport_id,
            max_payload_bytes: options.max_payload_bytes,
            media_delivery: options.media_delivery,
        })
    }

    pub fn create_quic_client(
        runtime_id: impl Into<String>,
        endpoint: &CultNetQuicEndpoint,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        CultNetQuicTransportConnection::connect(runtime_id, endpoint, options)
    }

    pub fn create_quic_client_for_endpoint(
        runtime_id: impl Into<String>,
        endpoint: &str,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        CultNetQuicTransportConnection::connect_endpoint_str(runtime_id, endpoint, options)
    }

    pub fn create_quic_client_for_peer(
        runtime_id: impl Into<String>,
        peer: &CultMeshPeerCard,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        let endpoint = peer.quic_endpoint()?;
        Self::create_quic_client(runtime_id, &endpoint, options)
    }

    pub fn create_quic_client_for_authorized_peer(
        runtime_id: impl Into<String>,
        peers: &CultMeshPeerCatalog,
        leases: &CultMeshAuthorityLeaseCatalog,
        verse_id: &str,
        role: &str,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        let peer = peers
            .first_authorized(verse_id, role, leases, shard_id, at)
            .ok_or_else(|| {
                anyhow!("No authorized QUIC peer for role {role} in Verse {verse_id}")
            })?;
        Self::create_quic_client_for_peer(runtime_id, &peer, options)
    }

    pub fn connect_quic_client(
        runtime_id: impl Into<String>,
        endpoint: &CultNetQuicEndpoint,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        Self::create_quic_client(runtime_id, endpoint, options)
    }

    pub fn connect_quic_client_for_endpoint(
        runtime_id: impl Into<String>,
        endpoint: &str,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        Self::create_quic_client_for_endpoint(runtime_id, endpoint, options)
    }

    pub fn connect_quic_client_for_peer(
        runtime_id: impl Into<String>,
        peer: &CultMeshPeerCard,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        Self::create_quic_client_for_peer(runtime_id, peer, options)
    }

    pub fn connect_quic_client_for_authorized_peer(
        runtime_id: impl Into<String>,
        peers: &CultMeshPeerCatalog,
        leases: &CultMeshAuthorityLeaseCatalog,
        verse_id: &str,
        role: &str,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
        options: CultNetQuicClientOptions,
    ) -> Result<CultNetQuicTransportConnection> {
        Self::create_quic_client_for_authorized_peer(
            runtime_id, peers, leases, verse_id, role, shard_id, at, options,
        )
    }

    pub fn create_rudp_server(
        runtime_id: impl Into<String>,
        connection_id: u32,
        options: CultMeshRudpSocketOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let bind_host = options.bind_host.as_deref().unwrap_or("127.0.0.1");
        let socket = bind_rudp_socket(bind_host, &options)?;
        CultNetRudpSocketTransportConnection::new(CultNetRudpSocketTransportOptions {
            media_reliable_expire_after_ms: None,
            media_delivery: None,
            runtime_id: runtime_id.into(),
            socket,
            mode: CultNetRudpSocketMode::Server,
            remote_addr: None,
            connection_id,
            initial_sequence: options.initial_sequence,
            resend_delay_ms: options.resend_delay_ms,
            transport_id: None,
            max_payload_bytes: options.max_payload_bytes,
            max_fragment_bytes: options.max_fragment_bytes,
            max_pending_reliable_packets: options.max_pending_reliable_packets,
            reconnect_policy: None,
        })
    }

    pub fn create_rudp_client(
        runtime_id: impl Into<String>,
        connection_id: u32,
        endpoint: &CultNetRudpEndpoint,
        options: CultMeshRudpSocketOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let remote_addr = endpoint.socket_addr()?;
        let bind_host = match options.bind_host.as_deref() {
            Some(host) => host.to_string(),
            None => client_bind_ip(remote_addr).to_string(),
        };
        let socket = bind_rudp_socket(&bind_host, &options)?;
        CultNetRudpSocketTransportConnection::new(CultNetRudpSocketTransportOptions {
            media_reliable_expire_after_ms: None,
            media_delivery: None,
            runtime_id: runtime_id.into(),
            socket,
            mode: CultNetRudpSocketMode::Client,
            remote_addr: Some(remote_addr),
            connection_id,
            initial_sequence: options.initial_sequence,
            resend_delay_ms: options.resend_delay_ms,
            transport_id: None,
            max_payload_bytes: options.max_payload_bytes,
            max_fragment_bytes: options.max_fragment_bytes,
            max_pending_reliable_packets: options.max_pending_reliable_packets,
            reconnect_policy: None,
        })
    }

    pub fn create_rudp_client_for_endpoint(
        runtime_id: impl Into<String>,
        connection_id: u32,
        endpoint: &str,
        options: CultMeshRudpSocketOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let endpoint = Self::parse_rudp_endpoint(endpoint)?;
        Self::create_rudp_client(runtime_id, connection_id, &endpoint, options)
    }

    pub fn create_rudp_client_for_peer(
        runtime_id: impl Into<String>,
        connection_id: u32,
        peer: &CultMeshPeerCard,
        options: CultMeshRudpSocketOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let endpoint = peer.rudp_endpoint()?;
        Self::create_rudp_client(runtime_id, connection_id, &endpoint, options)
    }

    pub fn create_rudp_client_for_authorized_peer(
        runtime_id: impl Into<String>,
        connection_id: u32,
        peers: &CultMeshPeerCatalog,
        leases: &CultMeshAuthorityLeaseCatalog,
        verse_id: &str,
        role: &str,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
        options: CultMeshRudpSocketOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let peer = peers
            .first_authorized(verse_id, role, leases, shard_id, at)
            .ok_or_else(|| {
                anyhow!("No authorized RUDP peer for role {role} in Verse {verse_id}")
            })?;
        Self::create_rudp_client_for_peer(runtime_id, connection_id, &peer, options)
    }

    pub fn connect_rudp_client(
        runtime_id: impl Into<String>,
        connection_id: u32,
        endpoint: &CultNetRudpEndpoint,
        options: CultMeshRudpClientOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let runtime_id = runtime_id.into();
        let mut client = Self::create_rudp_client(
            runtime_id.clone(),
            connection_id,
            endpoint,
            options.socket_options,
        )?;
        client.connect(options.connect_payload)?;
        let deadline = Instant::now() + options.connect_timeout;
        while Instant::now() < deadline {
            let _ = client.receive_once()?;
            client.poll_resends()?;
            if client.connected() {
                return Ok(client);
            }
            thread::sleep(options.poll_interval);
        }
        if client.connected() {
            return Ok(client);
        }
        Err(anyhow!(
            "Timed out waiting for RUDP client {runtime_id} to connect"
        ))
    }

    pub fn connect_rudp_client_for_endpoint(
        runtime_id: impl Into<String>,
        connection_id: u32,
        endpoint: &str,
        options: CultMeshRudpClientOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let endpoint = Self::parse_rudp_endpoint(endpoint)?;
        Self::connect_rudp_client(runtime_id, connection_id, &endpoint, options)
    }

    pub fn connect_rudp_client_for_peer(
        runtime_id: impl Into<String>,
        connection_id: u32,
        peer: &CultMeshPeerCard,
        options: CultMeshRudpClientOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let endpoint = peer.rudp_endpoint()?;
        Self::connect_rudp_client(runtime_id, connection_id, &endpoint, options)
    }

    pub fn connect_rudp_client_for_authorized_peer(
        runtime_id: impl Into<String>,
        connection_id: u32,
        peers: &CultMeshPeerCatalog,
        leases: &CultMeshAuthorityLeaseCatalog,
        verse_id: &str,
        role: &str,
        shard_id: Option<&str>,
        at: DateTime<Utc>,
        options: CultMeshRudpClientOptions,
    ) -> Result<CultNetRudpSocketTransportConnection> {
        let peer = peers
            .first_authorized(verse_id, role, leases, shard_id, at)
            .ok_or_else(|| {
                anyhow!("No authorized RUDP peer for role {role} in Verse {verse_id}")
            })?;
        Self::connect_rudp_client_for_peer(runtime_id, connection_id, &peer, options)
    }
}

pub fn cultnet_rudp_endpoint(endpoint: &str) -> Result<CultNetRudpEndpoint> {
    let scheme = "rudp://";
    if endpoint.len() < scheme.len() || !endpoint[..scheme.len()].eq_ignore_ascii_case(scheme) {
        return Err(anyhow!("RUDP endpoint must use the rudp scheme"));
    }
    let rest = &endpoint[scheme.len()..];
    let (host, port_text) = if let Some(rest) = rest.strip_prefix('[') {
        let (host, port_rest) = rest
            .split_once(']')
            .ok_or_else(|| anyhow!("RUDP IPv6 endpoint must close the host bracket"))?;
        let port_text = port_rest
            .strip_prefix(':')
            .ok_or_else(|| anyhow!("RUDP endpoint must include a valid port"))?;
        (host.to_string(), port_text)
    } else {
        let (host, port_text) = rest
            .rsplit_once(':')
            .ok_or_else(|| anyhow!("RUDP endpoint must include a host and port"))?;
        if host.contains(':') {
            return Err(anyhow!("RUDP IPv6 endpoint host must be bracketed"));
        }
        (host.to_string(), port_text)
    };
    require_non_empty(&host, "rudp host")?;
    let port = port_text
        .parse::<u16>()
        .map_err(|error| anyhow!("RUDP endpoint must include a valid port: {error}"))?;
    if port == 0 {
        return Err(anyhow!("RUDP endpoint port must be greater than zero"));
    }
    Ok(CultNetRudpEndpoint { host, port })
}

/// A socket bound to loopback cannot send off the host on Windows, so a client
/// keeps loopback only when its peer is on loopback.
fn client_bind_ip(remote_addr: SocketAddr) -> IpAddr {
    match (remote_addr.ip().is_loopback(), remote_addr) {
        (true, SocketAddr::V4(_)) => IpAddr::V4(Ipv4Addr::LOCALHOST),
        (true, SocketAddr::V6(_)) => IpAddr::V6(Ipv6Addr::LOCALHOST),
        (false, SocketAddr::V4(_)) => IpAddr::V4(Ipv4Addr::UNSPECIFIED),
        (false, SocketAddr::V6(_)) => IpAddr::V6(Ipv6Addr::UNSPECIFIED),
    }
}

fn bind_rudp_socket(bind_host: &str, options: &CultMeshRudpSocketOptions) -> Result<UdpSocket> {
    let socket = UdpSocket::bind(format!(
        "{}:{}",
        socket_host(bind_host),
        options.bind_port
    ))?;
    socket.set_read_timeout(options.read_timeout)?;
    Ok(socket)
}

fn socket_host(host: &str) -> String {
    if host.contains(':') && !host.starts_with('[') {
        format!("[{host}]")
    } else {
        host.to_string()
    }
}

fn require_non_empty(value: &str, field: &str) -> Result<()> {
    if value.trim().is_empty() {
        return Err(anyhow!("CultMesh {field} must not be empty"));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::Duration;
    use chrono::TimeZone;

    fn sample_peer(lease_id: &str) -> CultMeshPeerCard {
        CultMeshPeerCard::new("peer-1", "public", ["rudp://127.0.0.1:4100"])
            .with_roles(["shard-primary"])
            .with_shard_ids(["players"])
            .with_authority_lease_id(lease_id)
    }

    fn sample_unsigned_lease(valid_from: DateTime<Utc>) -> CultMeshAuthorityLease {
        CultMeshAuthorityLease {
            lease_id: "lease:peer-1".to_string(),
            verse_id: "public".to_string(),
            peer_id: "peer-1".to_string(),
            roles: vec!["shard-primary".to_string()],
            shard_ids: vec!["players".to_string()],
            issuer_runtime_id: Some("odin".to_string()),
            valid_from,
            expires_at: valid_from + Duration::hours(1),
            authority_epoch: Some(1),
            signature: None,
            revoked: false,
        }
    }

    #[test]
    fn cross_runtime_hmac_v1_golden_vector_matches_ts_and_kotlin() -> Result<()> {
        let verifier =
            CultMeshHmacAuthorityLeaseVerifier::new([("kotlin-authority", "secret-hmac-key")])?;
        let valid_from = Utc.with_ymd_and_hms(2026, 6, 15, 0, 0, 0).single().unwrap();
        let expires_at = Utc.with_ymd_and_hms(2026, 6, 15, 1, 0, 0).single().unwrap();
        let lease = CultMeshAuthorityLease {
            lease_id: "lease:peer-1".to_string(),
            verse_id: "public".to_string(),
            peer_id: "peer-1".to_string(),
            roles: vec!["shard-primary".to_string()],
            shard_ids: vec!["players".to_string()],
            issuer_runtime_id: Some("kotlin-authority".to_string()),
            valid_from,
            expires_at,
            authority_epoch: Some(1),
            signature: None,
            revoked: false,
        };

        let payload = lease.signature_payload()?;
        let decoded: (
            String,
            String,
            String,
            String,
            Vec<String>,
            String,
            String,
            Vec<String>,
            String,
            u64,
        ) = rmp_serde::from_slice(&payload)?;
        assert_eq!(decoded.0, "cultmesh.authority_lease.v1");
        assert_eq!(decoded.5, "2026-06-15T00:00:00.000Z");
        assert_eq!(decoded.6, "2026-06-15T01:00:00.000Z");
        assert_eq!(decoded.8, "kotlin-authority");
        assert_eq!(decoded.9, 1);

        let sig = verifier.sign(&lease)?;
        assert_eq!(
            sig,
            "hmac-sha256:m37rWQTAxnomceqv07SFWb-LuPZ6zGLgVxYot_OmOeU"
        );
        let issued = verifier.issue(lease)?;
        assert!(verifier.verify(&issued));
        Ok(())
    }

    #[test]
    fn signature_payload_defaults_local_issuer_and_epoch_zero() -> Result<()> {
        let valid_from = Utc.with_ymd_and_hms(2026, 6, 15, 0, 0, 0).single().unwrap();
        let lease = CultMeshAuthorityLease {
            issuer_runtime_id: None,
            authority_epoch: None,
            ..sample_unsigned_lease(valid_from)
        };
        let payload = lease.signature_payload()?;
        let decoded: (
            String,
            String,
            String,
            String,
            Vec<String>,
            String,
            String,
            Vec<String>,
            String,
            u64,
        ) = rmp_serde::from_slice(&payload)?;
        assert_eq!(decoded.8, "local");
        assert_eq!(decoded.9, 0);
        Ok(())
    }

    #[test]
    fn catalog_fails_closed_by_default_and_rejects_unsigned_and_wrong_key_leases() -> Result<()> {
        let now = Utc::now();
        let peer = sample_peer("lease:peer-1");
        let unsigned = sample_unsigned_lease(now - Duration::seconds(5));

        let mut default_catalog = CultMesh::create_authority_lease_catalog();
        assert!(default_catalog.upsert(unsigned.clone()).is_err());
        assert!(!default_catalog.is_authorized(&peer, "shard-primary", Some("players"), now));

        // Enabling allow_unsigned_local_leases alone without disabling require_verified_signatures still fails closed.
        let mut half_opt_in =
            CultMeshAuthorityLeaseCatalog::new().with_allow_unsigned_local_leases(true);
        assert!(half_opt_in.upsert(unsigned.clone()).is_err());

        // Explicit unsigned local dev opt-in permits unsigned local leases.
        let mut dev_catalog = CultMeshAuthorityLeaseCatalog::unsigned_local_dev();
        dev_catalog.upsert(CultMeshAuthorityLease {
            authority_epoch: None,
            ..unsigned.clone()
        })?;
        assert!(dev_catalog.is_authorized(&peer, "shard-primary", Some("players"), now));

        let verifier = CultMeshHmacAuthorityLeaseVerifier::new([("odin", "correct-secret")])?;
        let wrong_verifier =
            CultMeshHmacAuthorityLeaseVerifier::new([("odin", "wrong-secret")])?;
        let mut verified = CultMesh::create_verified_authority_lease_catalog(verifier.clone());

        assert!(verified.upsert(unsigned.clone()).is_err());
        let wrong_sig = wrong_verifier.issue(unsigned.clone())?;
        assert!(verified.upsert(wrong_sig).is_err());
        assert!(!verified.is_authorized(&peer, "shard-primary", Some("players"), now));

        // Forged poison with MAX epoch must not pollute max_epoch_by_scope or revoked_lease_ids.
        let forged_poison = CultMeshAuthorityLease {
            authority_epoch: Some(u64::MAX),
            signature: Some("hmac-sha256:forged".to_string()),
            ..unsigned.clone()
        };
        assert!(verified.upsert(forged_poison).is_err());
        assert_eq!(verified.max_epoch_for("public", "peer-1"), None);

        let valid = verifier.issue(unsigned)?;
        verified.upsert(valid)?;
        assert!(verified.is_authorized(&peer, "shard-primary", Some("players"), now));
        Ok(())
    }

    #[test]
    fn verifier_rejects_any_tampered_lease_field() -> Result<()> {
        let now = Utc.with_ymd_and_hms(2026, 6, 15, 0, 30, 0).single().unwrap();
        let verifier = CultMeshHmacAuthorityLeaseVerifier::new([("odin", "lease-secret")])?;
        let signed = verifier.issue(sample_unsigned_lease(now - Duration::minutes(10)))?;
        assert!(verifier.verify(&signed));

        let mut tampered_lease_id = signed.clone();
        tampered_lease_id.lease_id = "lease:other".to_string();
        assert!(!verifier.verify(&tampered_lease_id));

        let mut tampered_verse = signed.clone();
        tampered_verse.verse_id = "private".to_string();
        assert!(!verifier.verify(&tampered_verse));

        let mut tampered_peer = signed.clone();
        tampered_peer.peer_id = "peer-2".to_string();
        assert!(!verifier.verify(&tampered_peer));

        let mut tampered_role = signed.clone();
        tampered_role.roles.push("schema".to_string());
        assert!(!verifier.verify(&tampered_role));

        let mut tampered_shard = signed.clone();
        tampered_shard.shard_ids = vec!["inventory".to_string()];
        assert!(!verifier.verify(&tampered_shard));

        let mut tampered_issuer = signed.clone();
        tampered_issuer.issuer_runtime_id = Some("other-issuer".to_string());
        assert!(!verifier.verify(&tampered_issuer));

        let mut tampered_valid_from = signed.clone();
        tampered_valid_from.valid_from -= Duration::seconds(1);
        assert!(!verifier.verify(&tampered_valid_from));

        let mut tampered_expires_at = signed.clone();
        tampered_expires_at.expires_at += Duration::seconds(1);
        assert!(!verifier.verify(&tampered_expires_at));

        let mut tampered_epoch = signed.clone();
        tampered_epoch.authority_epoch = Some(2);
        assert!(!verifier.verify(&tampered_epoch));

        Ok(())
    }

    #[test]
    fn covers_checks_revoked_and_matching_lease_id() -> Result<()> {
        let now = Utc::now();
        let peer = sample_peer("lease:peer-1");
        let lease = sample_unsigned_lease(now - Duration::minutes(1));
        assert!(lease.covers(&peer, "shard-primary", Some("players"), now));

        let revoked_lease = CultMeshAuthorityLease {
            revoked: true,
            ..lease.clone()
        };
        assert!(!revoked_lease.covers(&peer, "shard-primary", Some("players"), now));

        let mismatched_peer = sample_peer("lease:different");
        assert!(!lease.covers(&mismatched_peer, "shard-primary", Some("players"), now));

        let no_lease_peer = CultMeshPeerCard::new("peer-1", "public", ["rudp://127.0.0.1:4100"])
            .with_roles(["shard-primary"]);
        assert!(!lease.covers(&no_lease_peer, "shard-primary", Some("players"), now));
        Ok(())
    }

    #[test]
    fn catalog_enforces_revocation_tombstones_and_missing_epoch_and_monotonic_epoch() -> Result<()>
    {
        let now = Utc::now();
        let peer_v1 = sample_peer("lease:peer-1-e1");
        let peer_v2 = sample_peer("lease:peer-1-e2");
        let verifier = CultMeshHmacAuthorityLeaseVerifier::new([("odin", "lease-secret")])?;
        let mut catalog = CultMesh::create_verified_authority_lease_catalog(verifier.clone());

        // Missing authority_epoch rejected when !allow_unsigned_local_leases.
        let missing_epoch = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:peer-1-none".to_string(),
            authority_epoch: None,
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        assert!(catalog.upsert(missing_epoch).is_err());

        // Upserting revoked=true rejected.
        let pre_revoked = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:peer-1-revoked".to_string(),
            revoked: true,
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        assert!(catalog.upsert(pre_revoked).is_err());

        // Epoch 1 admitted.
        let lease_e1 = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:peer-1-e1".to_string(),
            authority_epoch: Some(1),
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        catalog.upsert(lease_e1.clone())?;
        assert!(catalog.is_authorized(&peer_v1, "shard-primary", Some("players"), now));

        // Epoch 2 for same (verse_id, peer_id) advances max_epoch_by_scope to 2.
        // Both subsequent downgraded upsert AND is_authorized on the older lease_e1 must fail!
        let lease_e2 = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:peer-1-e2".to_string(),
            authority_epoch: Some(2),
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        catalog.upsert(lease_e2.clone())?;
        assert!(catalog.is_authorized(&peer_v2, "shard-primary", Some("players"), now));
        assert!(!catalog.is_authorized(&peer_v1, "shard-primary", Some("players"), now));
        assert!(catalog.upsert(lease_e1).is_err());

        // Rebinding lease_id to a different (verse_id, peer_id) is rejected.
        let rebound = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:peer-1-e2".to_string(),
            peer_id: "peer-other".to_string(),
            authority_epoch: Some(3),
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        assert!(catalog.upsert(rebound).is_err());

        // Revoking lease_e2 fails closed in is_authorized, marks stored lease revoked=true, and blocks re-upsert via tombstone.
        assert!(catalog.revoke("lease:peer-1-e2")?);
        assert!(catalog.is_revoked("lease:peer-1-e2"));
        assert!(catalog.get("lease:peer-1-e2").expect("lease remains inspectable").revoked);
        assert!(!catalog.is_authorized(&peer_v2, "shard-primary", Some("players"), now));
        let reissued_same_id = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:peer-1-e2".to_string(),
            authority_epoch: Some(3),
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        assert!(catalog.upsert(reissued_same_id).is_err());

        Ok(())
    }

    #[test]
    fn negative_verifier_and_revocation_edge_cases_fail_closed() -> Result<()> {
        // 1. Empty / whitespace-only issuer secrets are rejected.
        assert!(CultMeshHmacAuthorityLeaseVerifier::new([("odin", "")]).is_err());
        assert!(CultMeshHmacAuthorityLeaseVerifier::new([("odin", "   \t\r\n")]).is_err());

        let now = Utc::now();
        let verifier = CultMeshHmacAuthorityLeaseVerifier::new([("odin", "valid-secret")])?;
        let valid = verifier.issue(sample_unsigned_lease(now - Duration::minutes(1)))?;
        let valid_sig = valid.signature.as_ref().unwrap();
        let tag_only = valid_sig.strip_prefix("hmac-sha256:").unwrap();

        // 2. Uppercase prefix, padded base64, and whitespace-padded signatures are rejected.
        let mut upper_prefix = valid.clone();
        upper_prefix.signature = Some(format!("HMAC-SHA256:{tag_only}"));
        assert!(!verifier.verify(&upper_prefix));

        let mut base64_padded = valid.clone();
        base64_padded.signature = Some(format!("{valid_sig}="));
        assert!(!verifier.verify(&base64_padded));

        let mut trailing_ws = valid.clone();
        trailing_ws.signature = Some(format!("{valid_sig} "));
        assert!(!verifier.verify(&trailing_ws));

        let mut leading_ws = valid.clone();
        leading_ws.signature = Some(format!(" {valid_sig}"));
        assert!(!verifier.verify(&leading_ws));

        // 3. Whitespace-only lease_id to revoke() fails; revoking an unknown lease_id returns Ok(false)
        //    and blocks any subsequent upsert of that lease_id.
        let mut catalog = CultMesh::create_verified_authority_lease_catalog(verifier.clone());
        assert!(catalog.revoke("   ").is_err());
        assert!(!catalog.revoke("lease:peer-1")?);
        assert!(catalog.is_revoked("lease:peer-1"));
        assert!(catalog.upsert(valid).is_err());

        // 4. with_verifier(v).with_allow_unsigned_local_leases(true) still enforces authority_epoch.
        let mut verified_with_allow_unsigned =
            CultMeshAuthorityLeaseCatalog::with_verifier(verifier.clone())
                .with_allow_unsigned_local_leases(true);
        let no_epoch = verifier.issue(CultMeshAuthorityLease {
            lease_id: "lease:no-epoch".to_string(),
            authority_epoch: None,
            ..sample_unsigned_lease(now - Duration::minutes(1))
        })?;
        assert!(verified_with_allow_unsigned.upsert(no_epoch).is_err());

        Ok(())
    }

    #[test]
    fn lease_serde_defaults_handle_omitted_optional_fields() -> Result<()> {
        let json = r#"{
            "leaseId": "lease:json",
            "verseId": "public",
            "peerId": "peer-1",
            "roles": ["schema"],
            "validFrom": "2026-06-15T00:00:00Z",
            "expiresAt": "2026-06-15T01:00:00Z"
        }"#;
        let lease: CultMeshAuthorityLease = serde_json::from_str(json)?;
        assert_eq!(lease.shard_ids, Vec::<String>::new());
        assert_eq!(lease.issuer_runtime_id, None);
        assert_eq!(lease.authority_epoch, None);
        assert_eq!(lease.signature, None);
        assert!(!lease.revoked);

        let packed = rmp_serde::to_vec_named(&lease)?;
        let unpacked: CultMeshAuthorityLease = rmp_serde::from_slice(&packed)?;
        assert_eq!(unpacked, lease);
        Ok(())
    }

    #[test]
    fn custom_verifier_trait_seam_controls_authorization() -> Result<()> {
        struct PrefixVerifier(&'static str);
        impl CultMeshAuthorityLeaseVerifier for PrefixVerifier {
            fn verify(&self, lease: &CultMeshAuthorityLease) -> bool {
                lease
                    .signature
                    .as_deref()
                    .is_some_and(|sig| sig.starts_with(self.0))
            }
        }

        let now = Utc::now();
        let peer = sample_peer("lease:peer-1");
        let mut catalog = CultMesh::create_verified_authority_lease_catalog(PrefixVerifier("ed25519:"));
        let mut lease = sample_unsigned_lease(now - Duration::minutes(1));
        lease.signature = Some("ed25519:stub-sig".to_string());
        catalog.upsert(lease)?;
        assert!(catalog.is_authorized(&peer, "shard-primary", Some("players"), now));
        Ok(())
    }
}
