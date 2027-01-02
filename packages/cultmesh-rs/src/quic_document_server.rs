use crate::document_admission::{
    CultMeshApplicationOperation, CultMeshApplicationRejection, CultMeshPollOutcome,
    CultMeshRawDocumentReceipt, CultMeshRawDocumentSink, CultMeshRejectionReason,
    CultMeshServerClock, CultMeshSnapshotQuery, CultMeshSnapshotSource, MAX_CONSECUTIVE_REFUSED_FRAMES,
    MAX_MESSAGE_ID_BYTES, REMEMBERED_ENTRY_BYTES, RememberedWriteBudget, SHORTEST_MESSAGE_ID,
    SessionWriteTracker, StoredAnswer, admit_put, build_snapshot_response,
    checked_write_content_hash, decode_unreliable_write_rejection, encode_snapshot_response,
    message_id_hash, rejection_for_unreadable, write_rejection,
};
use crate::subscription_core::{
    CultMeshSubscriptionEvent, SubscriptionClientCore, SubscriptionPumpConfig,
    SubscriptionTransport,
};
use anyhow::{Result, anyhow};
use cultnet_quic::{PeerId, RpkIdentity, TrustPolicy};
use cultnet_rs::{
    CultNetMessage, CultNetQuicClientOptions, CultNetQuicReliableFlush, CultNetQuicServerEvent,
    CultNetQuicServerHub, CultNetQuicServerHubOptions, CultNetQuicServerSessionContext,
    CultNetQuicSocketOptions, CultNetQuicTransportConnection, CultNetTransportDelivery,
    CultNetTransportFrame, CultNetWireContract, Selection, decode_cultnet_message_from_slice,
    encode_cultnet_message_to_vec,
};
use std::collections::BTreeMap;
use std::net::SocketAddr;
use std::ops::ControlFlow;
use std::sync::Arc;
use std::time::Duration;

/// The transport identity of one remote CultNet QUIC session, authenticated by its TLS 1.3 RFC 7250 RPK `PeerId`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct CultMeshQuicSessionKey {
    pub remote_addr: SocketAddr,
    pub remote_peer_id: PeerId,
    pub session_generation: u64,
}

pub type CultMeshQuicRawDocumentReceipt = CultMeshRawDocumentReceipt<CultMeshQuicSessionKey>;
pub type CultMeshQuicSnapshotQuery = CultMeshSnapshotQuery<CultMeshQuicSessionKey>;
pub type CultMeshQuicApplicationOperation = CultMeshApplicationOperation;
pub type CultMeshQuicRejectionReason = CultMeshRejectionReason;
pub type CultMeshQuicApplicationRejection = CultMeshApplicationRejection<CultMeshQuicSessionKey>;
pub type CultMeshQuicPollOutcome = CultMeshPollOutcome<CultMeshQuicSessionKey>;

#[derive(Clone, Debug)]
pub struct CultMeshQuicDocumentServerOptions {
    pub runtime_id: String,
    pub bind_host: Option<String>,
    pub bind_port: u16,
    pub identity: Option<Arc<RpkIdentity>>,
    /// Client RPK trust policy. `None` fails closed (`TrustPolicy::new()` empty allowlist).
    pub client_trust: Option<TrustPolicy>,
    pub alpn: Option<Vec<u8>>,
    pub max_sessions: usize,
    pub session_idle_timeout: Duration,
    pub session_max_lifetime: Duration,
    pub max_admitted_payload_bytes: usize,
    pub max_admitted_payload_bytes_per_session: usize,
    pub max_snapshot_response_bytes: usize,
    pub max_snapshot_documents: usize,
    pub max_remembered_write_bytes: usize,
}

impl CultMeshQuicDocumentServerOptions {
    pub const REMEMBERED_ENTRY_BYTES: usize = REMEMBERED_ENTRY_BYTES;
}

impl Default for CultMeshQuicDocumentServerOptions {
    fn default() -> Self {
        Self {
            runtime_id: "cultmesh-rs-quic-document-server".to_string(),
            bind_host: Some("127.0.0.1".to_string()),
            bind_port: 0,
            identity: None,
            client_trust: None,
            alpn: None,
            max_sessions: 64,
            session_idle_timeout: Duration::from_secs(30),
            session_max_lifetime: Duration::from_secs(15 * 60),
            max_admitted_payload_bytes: 32 * 1024 * 1024,
            max_admitted_payload_bytes_per_session: 4 * 1024 * 1024,
            max_snapshot_response_bytes: 1024 * 1024,
            max_snapshot_documents: 4096,
            max_remembered_write_bytes: 32 * 1024 * 1024,
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct CultMeshQuicMaintenance {
    pub sessions_expired: usize,
}

const REFUSAL_CLOSE_GRACE_MILLIS: u64 = 10;

struct QuicSessionEntry {
    hub_session: CultNetQuicServerSessionContext,
    created_at_monotonic_millis: u64,
    last_activity_monotonic_millis: u64,
    ending_deadline_monotonic_millis: Option<u64>,
    admitted_payload_bytes: usize,
    tracker: SessionWriteTracker,
}

/// A synchronous, multi-session CultNet QUIC raw-document server backed by `CultNetQuicServerHub`
/// (`cultnet-quic`) and shared `document_admission` write-receipt/snapshot logic.
pub struct CultMeshQuicDocumentServer<S, Q, C> {
    hub: CultNetQuicServerHub,
    sessions: BTreeMap<CultMeshQuicSessionKey, QuicSessionEntry>,
    sink: S,
    snapshot_source: Q,
    clock: C,
    options: CultMeshQuicDocumentServerOptions,
    budget: RememberedWriteBudget,
}

impl<S, Q, C> CultMeshQuicDocumentServer<S, Q, C>
where
    S: CultMeshRawDocumentSink<CultMeshQuicSessionKey>,
    Q: CultMeshSnapshotSource<CultMeshQuicSessionKey>,
    C: CultMeshServerClock,
{
    pub fn new(
        sink: S,
        snapshot_source: Q,
        clock: C,
        options: CultMeshQuicDocumentServerOptions,
    ) -> Result<Self> {
        validate_quic_options(&options)?;
        let client_trust = options.client_trust.clone().unwrap_or_else(TrustPolicy::new);
        let hub_options = CultNetQuicServerHubOptions {
            runtime_id: options.runtime_id.clone(),
            bind_host: options.bind_host.clone(),
            bind_port: options.bind_port,
            identity: options.identity.clone(),
            client_trust: Some(client_trust),
            alpn: options.alpn.clone(),
            max_peers: options.max_sessions,
            max_frame_bytes: options.max_admitted_payload_bytes_per_session.max(options.max_snapshot_response_bytes),
            max_idle_timeout: Some(options.session_idle_timeout),
            keep_alive_interval: Some(Duration::from_secs(5)),
            transport_id: None,
            max_payload_bytes: None,
            media_delivery: None,
        };
        let hub = CultNetQuicServerHub::new(hub_options)?;
        let budget = RememberedWriteBudget::new(options.max_remembered_write_bytes);
        Ok(Self {
            hub,
            sessions: BTreeMap::new(),
            sink,
            snapshot_source,
            clock,
            options,
            budget,
        })
    }

    pub fn local_addr(&self) -> Result<SocketAddr> {
        self.hub.local_addr()
    }

    pub fn local_peer_id(&self) -> PeerId {
        self.hub.local_peer_id()
    }

    pub fn endpoint_uri(&self) -> &str {
        self.hub.endpoint_uri()
    }

    pub fn session_count(&self) -> usize {
        self.sessions.len()
    }

    pub fn poll_once(&mut self) -> Result<CultMeshQuicPollOutcome> {
        self.maintain()?;
        let Some(event) = self.hub.receive_event_once()? else {
            return Ok(CultMeshQuicPollOutcome::Idle);
        };
        let now_unix = self.clock.now_unix_millis();
        let now_monotonic = self.clock.now_monotonic_millis();

        match event {
            CultNetQuicServerEvent::Connected { session } => {
                if self.sessions.len() >= self.options.max_sessions {
                    let _ = self.hub.disconnect(&session, b"max-sessions".to_vec());
                    return Ok(CultMeshQuicPollOutcome::Handled);
                }
                let key = session_key(&session);
                self.sessions.insert(
                    key,
                    QuicSessionEntry {
                        hub_session: session,
                        created_at_monotonic_millis: now_monotonic,
                        last_activity_monotonic_millis: now_monotonic,
                        ending_deadline_monotonic_millis: None,
                        admitted_payload_bytes: 0,
                        tracker: SessionWriteTracker::new(),
                    },
                );
                Ok(CultMeshQuicPollOutcome::Handled)
            }
            CultNetQuicServerEvent::Disconnected { session, .. } => {
                self.drop_session(session_key(&session));
                Ok(CultMeshQuicPollOutcome::Handled)
            }
            CultNetQuicServerEvent::Frame {
                session,
                frame,
                delivery,
            } => {
                let key = session_key(&session);
                let Some(entry) = self.sessions.get_mut(&key) else {
                    return Ok(CultMeshQuicPollOutcome::Handled);
                };
                if entry.ending_deadline_monotonic_millis.is_some() {
                    return Ok(CultMeshQuicPollOutcome::Handled);
                }
                entry.last_activity_monotonic_millis = now_monotonic;
                if delivery != CultNetTransportDelivery::Reliable || frame.channel_id != "schema" {
                    return self.refuse_unreliable_write(key, &frame.payload);
                }
                let charge = frame.payload.len();
                if !self.payload_budget_allows(key, charge) {
                    if self.receipts(key) {
                        self.close_session(key, b"payload-budget-full");
                    }
                    return Ok(CultMeshQuicPollOutcome::Handled);
                }
                if let Some(entry) = self.sessions.get_mut(&key) {
                    entry.admitted_payload_bytes =
                        entry.admitted_payload_bytes.saturating_add(charge);
                }

                let decoded = decode_cultnet_message_from_slice(
                    &frame.payload,
                    CultNetWireContract::CultNetSchemaV0,
                );
                let receipt_session = self.receipts(key);
                let (is_unreadable, is_delete) = (
                    decoded.is_err(),
                    !receipt_session && matches!(decoded, Ok(CultNetMessage::DocumentDelete { .. })),
                );
                let run = self
                    .sessions
                    .get_mut(&key)
                    .map(|entry| entry.tracker.record_frame_streak(is_unreadable, is_delete));

                let deliver_result = match decoded {
                    Ok(message) => self.deliver_application_message(key, message, now_unix),
                    Err(error) => Ok(Some(rejection_for_unreadable(
                        key,
                        &frame.payload,
                        error,
                        receipt_session,
                    ))),
                };
                self.release_payload_budget(key, charge);
                let rejection = deliver_result?;

                if let Some(rejection) = rejection {
                    if (is_unreadable || is_delete)
                        && run.is_some_and(|run| run < MAX_CONSECUTIVE_REFUSED_FRAMES)
                    {
                        let refusal = rejection.refusal_message(self.receipts(key));
                        if !self.send_reliable_schema(key, &refusal) {
                            self.close_session(key, b"local-failure");
                        }
                        return Ok(CultMeshQuicPollOutcome::ApplicationRejected(rejection));
                    }
                    if matches!(
                        rejection.operation,
                        CultMeshQuicApplicationOperation::DocumentPutRaw
                            | CultMeshQuicApplicationOperation::DocumentDelete
                    ) && self.receipts(key)
                        && !matches!(
                            rejection.reason,
                            CultMeshQuicRejectionReason::ResponseSendFailed(_)
                        )
                    {
                        let refusal = rejection.refusal_message(true);
                        if !self.send_reliable_schema(key, &refusal) {
                            self.close_session(key, b"local-failure");
                        }
                        return Ok(CultMeshQuicPollOutcome::ApplicationRejected(rejection));
                    }
                    if !matches!(
                        rejection.reason,
                        CultMeshQuicRejectionReason::ResponseSendFailed(_)
                    ) {
                        let refusal = rejection.refusal_message(self.receipts(key));
                        if self.send_reliable_schema(key, &refusal) {
                            if let Some(entry) = self.sessions.get_mut(&key) {
                                entry.ending_deadline_monotonic_millis =
                                    Some(now_monotonic.saturating_add(REFUSAL_CLOSE_GRACE_MILLIS));
                            }
                        } else {
                            self.close_session(key, b"session-refused");
                        }
                    }
                    return Ok(CultMeshQuicPollOutcome::ApplicationRejected(rejection));
                }

                Ok(CultMeshQuicPollOutcome::Handled)
            }
        }
    }

    pub fn maintain(&mut self) -> Result<CultMeshQuicMaintenance> {
        let now = self.clock.now_monotonic_millis();
        let idle_timeout_ms = duration_millis(self.options.session_idle_timeout);
        let lifetime_ms = duration_millis(self.options.session_max_lifetime);
        let mut expired_keys = Vec::new();
        let mut refused_keys = Vec::new();
        for (key, entry) in &self.sessions {
            if entry
                .ending_deadline_monotonic_millis
                .is_some_and(|deadline| now >= deadline)
            {
                refused_keys.push(*key);
            } else if now.saturating_sub(entry.last_activity_monotonic_millis) > idle_timeout_ms
                || now.saturating_sub(entry.created_at_monotonic_millis) > lifetime_ms
            {
                expired_keys.push(*key);
            }
        }
        let sessions_expired = expired_keys.len();
        for key in expired_keys {
            self.close_session(key, b"session-expired");
        }
        for key in refused_keys {
            self.close_session(key, b"session-refused");
        }
        Ok(CultMeshQuicMaintenance { sessions_expired })
    }

    fn refuse_unreliable_write(
        &mut self,
        key: CultMeshQuicSessionKey,
        payload: &[u8],
    ) -> Result<CultMeshQuicPollOutcome> {
        if !self.receipts(key) {
            return Ok(CultMeshQuicPollOutcome::Handled);
        }
        let Some(rejection) = decode_unreliable_write_rejection(key, payload) else {
            return Ok(CultMeshQuicPollOutcome::Handled);
        };
        let refusal = rejection.refusal_message(true);
        if !self.send_reliable_schema(key, &refusal) {
            self.close_session(key, b"local-failure");
        }
        Ok(CultMeshQuicPollOutcome::ApplicationRejected(rejection))
    }

    fn deliver_application_message(
        &mut self,
        key: CultMeshQuicSessionKey,
        message: CultNetMessage,
        now_unix: u64,
    ) -> Result<Option<CultMeshQuicApplicationRejection>> {
        match message {
            CultNetMessage::DocumentPutRaw {
                message_id,
                document,
            } => {
                if let Some(entry) = self.sessions.get_mut(&key) {
                    entry.tracker.settle_capability_from_write();
                }
                let receipts = self.receipts(key);
                let record_key = document.record_key.clone();
                let rejection = |reason| {
                    write_rejection(
                        key,
                        CultMeshQuicApplicationOperation::DocumentPutRaw,
                        &message_id,
                        &record_key,
                        reason,
                    )
                };
                let receipt = CultMeshQuicRawDocumentReceipt {
                    session: key,
                    message_id: message_id.clone(),
                    transport_sequence: 0,
                    received_at_unix_millis: now_unix,
                    document,
                };
                if !receipts {
                    return Ok(admit_put(
                        &mut self.sink,
                        &mut self.snapshot_source,
                        receipt,
                        false,
                        self.options.max_snapshot_response_bytes,
                        None,
                    )
                    .err()
                    .map(rejection));
                }
                let admitted = CultNetMessage::WriteAdmitted {
                    message_id: message_id.clone(),
                    operation: "put".into(),
                    schema_id: receipt.document.schema_id.clone(),
                    record_key: receipt.document.record_key.clone(),
                };
                if message_id.len() > MAX_MESSAGE_ID_BYTES {
                    return Ok(Some(rejection(CultMeshQuicRejectionReason::MessageIdTooLong)));
                }
                let content_hash = match checked_write_content_hash(
                    "put",
                    &receipt.document.schema_id,
                    &receipt.document.record_key,
                    Some(&receipt.document.payload),
                    &rejection,
                ) {
                    Ok(hash) => hash,
                    Err(rej) => return Ok(Some(rej)),
                };
                let id_digest = message_id_hash(&message_id);
                if let Some(flow) = self.sessions.get_mut(&key).map(|entry| {
                    entry.tracker.check_write_replay_or_limit(
                        &self.budget,
                        id_digest,
                        content_hash,
                        &admitted,
                        &rejection,
                    )
                }) {
                    if let ControlFlow::Break(outcome) = flow {
                        return match outcome {
                            Ok(answer) => Ok(self.answer_sent(key, &answer, &rejection)),
                            Err(rej) => Ok(Some(rej)),
                        };
                    }
                }
                match admit_put(
                    &mut self.sink,
                    &mut self.snapshot_source,
                    receipt,
                    true,
                    self.options.max_snapshot_response_bytes,
                    None,
                ) {
                    Ok(()) => {
                        self.remember(key, id_digest, content_hash, StoredAnswer::Admitted);
                        return Ok(self.answer_sent(key, &admitted, &rejection));
                    }
                    Err(reason) => {
                        let refused = rejection(reason);
                        self.remember(
                            key,
                            id_digest,
                            content_hash,
                            StoredAnswer::Refused(refused.reason.refusal_index()),
                        );
                        return Ok(Some(refused));
                    }
                }
            }
            CultNetMessage::Hello {
                supported_message_versions,
                ..
            } => {
                let server_runtime_id = self.options.runtime_id.clone();
                let hello = self.sessions.get_mut(&key).and_then(|entry| {
                    entry
                        .tracker
                        .handle_hello(&supported_message_versions, &server_runtime_id)
                });
                if let Some(hello) = hello {
                    let _ = self.send_reliable_schema(key, &hello);
                }
            }
            CultNetMessage::SnapshotRequest {
                message_id,
                schema_ids,
                record_keys,
            } => {
                let query = CultMeshQuicSnapshotQuery {
                    session: key,
                    message_id: message_id.clone(),
                    requested_at_unix_millis: now_unix,
                    schema_ids,
                    record_keys,
                };
                let payload = match build_snapshot_response(
                    &mut self.snapshot_source,
                    &query,
                    self.options.max_snapshot_documents,
                    self.options.max_snapshot_response_bytes,
                ) {
                    Ok(payload) => payload,
                    Err(rejection) => return Ok(Some(rejection)),
                };
                if !self.payload_budget_allows(key, payload.len()) {
                    return Ok(Some(CultMeshQuicApplicationRejection {
                        session: key,
                        operation: CultMeshQuicApplicationOperation::SnapshotRequest,
                        message_id,
                        record_key: None,
                        reason: CultMeshQuicRejectionReason::PayloadBudgetFull,
                    }));
                }
                let payload_bytes = payload.len();
                let hub_session = {
                    let entry = self
                        .sessions
                        .get_mut(&key)
                        .ok_or_else(|| anyhow!("CultMesh QUIC session disappeared before response"))?;
                    entry.admitted_payload_bytes =
                        entry.admitted_payload_bytes.saturating_add(payload_bytes);
                    entry.hub_session.clone()
                };
                if let Err(_) = self.hub.send(&hub_session, "schema", payload) {
                    self.close_session(key, b"snapshot-send-failed");
                    return Ok(Some(CultMeshQuicApplicationRejection {
                        session: key,
                        operation: CultMeshQuicApplicationOperation::SnapshotRequest,
                        message_id,
                        record_key: None,
                        reason: CultMeshQuicRejectionReason::ResponseSendFailed("send_failed"),
                    }));
                }
                self.release_payload_budget(key, payload_bytes);
            }
            CultNetMessage::DocumentDelete {
                message_id,
                schema_id,
                record_key,
            } => {
                if let Some(entry) = self.sessions.get_mut(&key) {
                    entry.tracker.settle_capability_from_write();
                }
                let rejection = |reason| {
                    write_rejection(
                        key,
                        CultMeshQuicApplicationOperation::DocumentDelete,
                        &message_id,
                        &record_key,
                        reason,
                    )
                };
                if !self.receipts(key) {
                    return Ok(Some(rejection(CultMeshQuicRejectionReason::DeleteNotSupported)));
                }
                if message_id.len() > MAX_MESSAGE_ID_BYTES {
                    return Ok(Some(rejection(CultMeshQuicRejectionReason::MessageIdTooLong)));
                }
                let content_hash = match checked_write_content_hash(
                    "delete",
                    &schema_id,
                    &record_key,
                    None,
                    &rejection,
                ) {
                    Ok(hash) => hash,
                    Err(rej) => return Ok(Some(rej)),
                };
                let id_digest = message_id_hash(&message_id);
                let would_admit = CultNetMessage::WriteAdmitted {
                    message_id: message_id.clone(),
                    operation: "delete".into(),
                    schema_id: schema_id.clone(),
                    record_key: record_key.clone(),
                };
                if let Some(flow) = self.sessions.get_mut(&key).map(|entry| {
                    entry.tracker.check_write_replay_or_limit(
                        &self.budget,
                        id_digest,
                        content_hash,
                        &would_admit,
                        &rejection,
                    )
                }) {
                    if let ControlFlow::Break(outcome) = flow {
                        return match outcome {
                            Ok(answer) => Ok(self.answer_sent(key, &answer, &rejection)),
                            Err(rej) => Ok(Some(rej)),
                        };
                    }
                }
                let refused = rejection(CultMeshQuicRejectionReason::DeleteNotSupported);
                self.remember(
                    key,
                    id_digest,
                    content_hash,
                    StoredAnswer::Refused(refused.reason.refusal_index()),
                );
                return Ok(Some(refused));
            }
            _ => {}
        }
        Ok(None)
    }

    fn answer_sent(
        &mut self,
        key: CultMeshQuicSessionKey,
        answer: &CultNetMessage,
        rejection: &impl Fn(CultMeshQuicRejectionReason) -> CultMeshQuicApplicationRejection,
    ) -> Option<CultMeshQuicApplicationRejection> {
        if self.send_reliable_schema(key, answer) {
            return None;
        }
        self.close_session(key, b"local-failure");
        Some(rejection(
            CultMeshQuicRejectionReason::ResponseSendFailed("the write answer could not be sent"),
        ))
    }

    fn send_reliable_schema(
        &mut self,
        key: CultMeshQuicSessionKey,
        message: &CultNetMessage,
    ) -> bool {
        let Ok(payload) = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0)
        else {
            return false;
        };
        let Some(entry) = self.sessions.get(&key) else {
            return false;
        };
        let hub_session = entry.hub_session.clone();
        self.hub.send(&hub_session, "schema", payload).is_ok()
    }

    fn remember(
        &mut self,
        key: CultMeshQuicSessionKey,
        id_digest: [u8; 32],
        content_hash: [u8; 32],
        answer: StoredAnswer,
    ) {
        if let Some(entry) = self.sessions.get_mut(&key) {
            entry
                .tracker
                .remember(&mut self.budget, id_digest, content_hash, answer);
        }
    }

    fn drop_session(&mut self, key: CultMeshQuicSessionKey) -> Option<QuicSessionEntry> {
        let entry = self.sessions.remove(&key)?;
        entry.tracker.release_budget(&mut self.budget);
        Some(entry)
    }

    fn close_session(&mut self, key: CultMeshQuicSessionKey, reason: &[u8]) {
        if let Some(entry) = self.drop_session(key) {
            let _ = self.hub.disconnect(&entry.hub_session, reason.to_vec());
        }
    }

    fn receipts(&self, key: CultMeshQuicSessionKey) -> bool {
        self.sessions
            .get(&key)
            .is_some_and(|entry| entry.tracker.receipts)
    }

    fn release_payload_budget(&mut self, key: CultMeshQuicSessionKey, bytes: usize) {
        if let Some(entry) = self.sessions.get_mut(&key) {
            entry.admitted_payload_bytes = entry.admitted_payload_bytes.saturating_sub(bytes);
        }
    }

    fn payload_budget_allows(&self, key: CultMeshQuicSessionKey, bytes: usize) -> bool {
        let Some(session_bytes) = self
            .sessions
            .get(&key)
            .map(|entry| entry.admitted_payload_bytes)
        else {
            return false;
        };
        if session_bytes
            .checked_add(bytes)
            .is_none_or(|total| total > self.options.max_admitted_payload_bytes_per_session)
        {
            return false;
        }
        self.sessions
            .values()
            .try_fold(0_usize, |total, entry| {
                total.checked_add(entry.admitted_payload_bytes)
            })
            .and_then(|total| total.checked_add(bytes))
            .is_some_and(|total| total <= self.options.max_admitted_payload_bytes)
    }
}

fn session_key(session: &CultNetQuicServerSessionContext) -> CultMeshQuicSessionKey {
    CultMeshQuicSessionKey {
        remote_addr: session.remote_addr,
        remote_peer_id: session.remote_peer_id,
        session_generation: session.session_generation,
    }
}

fn validate_quic_options(options: &CultMeshQuicDocumentServerOptions) -> Result<()> {
    if options.runtime_id.trim().is_empty() {
        return Err(anyhow!("runtime_id must be non-empty"));
    }
    if options.max_sessions == 0 {
        return Err(anyhow!("max_sessions must be greater than zero"));
    }
    if options.session_idle_timeout.is_zero() {
        return Err(anyhow!("session_idle_timeout must be greater than zero"));
    }
    if options.session_max_lifetime.is_zero() {
        return Err(anyhow!("session_max_lifetime must be greater than zero"));
    }
    if options.max_remembered_write_bytes == 0 {
        return Err(anyhow!("max_remembered_write_bytes must be greater than zero"));
    }
    if options.max_admitted_payload_bytes == 0 {
        return Err(anyhow!(
            "max_admitted_payload_bytes must be greater than zero"
        ));
    }
    if options.max_admitted_payload_bytes_per_session == 0
        || options.max_admitted_payload_bytes_per_session > options.max_admitted_payload_bytes
    {
        return Err(anyhow!(
            "per-session admitted payload limit must be non-zero and no larger than the server limit"
        ));
    }
    if options.max_snapshot_response_bytes == 0
        || options.max_snapshot_response_bytes > options.max_admitted_payload_bytes_per_session
    {
        return Err(anyhow!(
            "snapshot response limit must be non-zero and fit in one session's payload budget"
        ));
    }
    if options.max_snapshot_documents == 0 {
        return Err(anyhow!("max_snapshot_documents must be greater than zero"));
    }
    let empty = encode_snapshot_response(&CultNetMessage::SnapshotResponseRaw {
        message_id: SHORTEST_MESSAGE_ID.into(),
        documents: Vec::new(),
    })
    .map_err(|error| anyhow!(error))?
    .len();
    if empty > options.max_snapshot_response_bytes {
        return Err(anyhow!(
            "max_snapshot_response_bytes cannot hold an empty snapshot response"
        ));
    }
    Ok(())
}

fn duration_millis(duration: Duration) -> u64 {
    duration.as_millis().try_into().unwrap_or(u64::MAX)
}

/// How a QUIC subscription client reaches its peer (`cultnet+quic://host:port?peer-id=<64-hex>`).
#[derive(Clone, Debug)]
pub struct CultMeshQuicSubscriptionOptions {
    pub endpoint: String,
    pub runtime_id: String,
    pub identity: Option<Arc<RpkIdentity>>,
    pub trust_policy: Option<TrustPolicy>,
    pub alpn: Option<Vec<u8>>,
    pub connect_timeout: Duration,
    pub poll_interval: Duration,
    pub keepalive_interval: Duration,
    pub idle_timeout: Duration,
    pub max_undrained: usize,
    pub catalog_timeout: Duration,
}

impl CultMeshQuicSubscriptionOptions {
    pub fn new(endpoint: impl Into<String>, runtime_id: impl Into<String>) -> Self {
        Self {
            endpoint: endpoint.into(),
            runtime_id: runtime_id.into(),
            identity: None,
            trust_policy: None,
            alpn: None,
            connect_timeout: Duration::from_secs(5),
            poll_interval: Duration::from_millis(5),
            keepalive_interval: Duration::from_secs(2),
            idle_timeout: Duration::from_secs(10),
            max_undrained: 4_096,
            catalog_timeout: Duration::from_secs(5),
        }
    }
}

/// A live `cultnet.database_subscribe.v1` subscription over QUIC sharing [`SubscriptionClientCore`].
pub struct CultMeshQuicSubscriptionClient(SubscriptionClientCore);

impl CultMeshQuicSubscriptionClient {
    pub fn connect(options: CultMeshQuicSubscriptionOptions) -> Result<Self> {
        Self::start(options, None)
    }

    pub fn connect_with_wake(
        options: CultMeshQuicSubscriptionOptions,
        wake: impl Fn() + Send + Sync + 'static,
    ) -> Result<Self> {
        Self::start(options, Some(Arc::new(wake)))
    }

    fn start(
        options: CultMeshQuicSubscriptionOptions,
        wake: Option<Arc<dyn Fn() + Send + Sync>>,
    ) -> Result<Self> {
        if options.runtime_id.trim().is_empty() {
            return Err(anyhow!("runtime_id must be non-empty"));
        }
        let session = open_quic_subscription(&options, &|| false)?;
        let config = SubscriptionPumpConfig {
            runtime_id: options.runtime_id.clone(),
            poll_interval: options.poll_interval,
            keepalive_interval: options.keepalive_interval,
            idle_timeout: options.idle_timeout,
            max_undrained: options.max_undrained,
            catalog_timeout: options.catalog_timeout,
        };
        let opener =
            Box::new(move |cancelled: &dyn Fn() -> bool| open_quic_subscription(&options, cancelled));
        let core = SubscriptionClientCore::start(
            config,
            session,
            opener,
            wake,
            "cultmesh-quic-subscription",
        )?;
        Ok(Self(core))
    }

    #[cfg(feature = "test-hooks")]
    pub fn pump_liveness(&self) -> std::sync::Weak<()> {
        self.0.pump_liveness()
    }

    #[cfg(feature = "test-hooks")]
    pub fn undrained_weight(&self) -> usize {
        self.0.undrained_weight()
    }

    pub fn subscribe(&self, subscription_id: impl Into<String>, selection: Selection) -> Result<()> {
        self.0.subscribe(subscription_id.into(), selection)
    }

    pub fn unsubscribe(&self, subscription_id: impl Into<String>) -> Result<()> {
        self.0.unsubscribe(subscription_id.into())
    }

    pub fn resubscribe_all(&self) -> Result<()> {
        self.0.resubscribe_all()
    }

    pub fn try_drain(&self) -> Vec<CultMeshSubscriptionEvent> {
        self.0.try_drain()
    }

    pub fn close(self) -> bool {
        self.0.close()
    }
}

struct QuicSubscriptionTransport {
    conn: CultNetQuicTransportConnection,
    poll_interval: Duration,
    flush_timeout: Duration,
    wait_once: bool,
}

impl SubscriptionTransport for QuicSubscriptionTransport {
    type Receipt = CultNetQuicReliableFlush;

    fn poll_resends(&mut self) -> Result<()> {
        self.wait_once = true;
        Ok(())
    }

    fn receive_once(&mut self) -> Result<Option<CultNetTransportFrame>> {
        if self.wait_once {
            self.wait_once = false;
            self.conn.receive_once_timeout(self.poll_interval)
        } else {
            self.conn.receive_once()
        }
    }

    fn disconnect_reason(&self) -> Option<&[u8]> {
        self.conn.disconnect_reason()
    }

    fn send_keepalive(&mut self) -> Result<()> {
        if self.conn.connected() {
            Ok(())
        } else {
            Err(anyhow!("QUIC subscription transport closed"))
        }
    }

    fn check_idle_timeout(&mut self, _timeout: Duration) -> Option<String> {
        if self.conn.connected() {
            None
        } else {
            let reason = self
                .conn
                .disconnect_reason()
                .map(|b| String::from_utf8_lossy(b).into_owned())
                .unwrap_or_else(|| "QUIC connection closed".to_string());
            Some(reason)
        }
    }

    fn send_reliable_schema(&mut self, payload: Vec<u8>) -> Result<Self::Receipt> {
        self.conn.send("schema", payload)?;
        self.conn.begin_flush_reliable(self.flush_timeout)
    }

    fn check_receipts(&mut self, receipts: &mut Vec<Self::Receipt>) -> Option<String> {
        let mut failure: Option<String> = None;
        receipts.retain_mut(|receipt| match receipt.try_poll() {
            None => true,
            Some(Ok(())) => false,
            Some(Err(error)) => {
                if failure.is_none() {
                    failure = Some(error.to_string());
                }
                false
            }
        });
        failure
    }

    fn disconnect(&mut self, reason: Vec<u8>) -> Result<()> {
        let _ = self.conn.flush_reliable(Duration::from_millis(200));
        self.conn.disconnect(reason)
    }
}

fn open_quic_subscription(
    options: &CultMeshQuicSubscriptionOptions,
    cancelled: &dyn Fn() -> bool,
) -> Result<QuicSubscriptionTransport> {
    if cancelled() {
        return Err(anyhow!(
            "connecting CultMesh QUIC client {} was cancelled",
            options.runtime_id
        ));
    }
    let endpoint =
        crate::resolve_quic_endpoint_inner(&options.endpoint, options.trust_policy.is_some())?;
    let client_options = CultNetQuicClientOptions {
        socket_options: CultNetQuicSocketOptions {
            identity: options.identity.clone(),
            trust_policy: options.trust_policy.clone(),
            alpn: options.alpn.clone(),
            max_idle_timeout: Some(options.idle_timeout),
            keep_alive_interval: Some(options.keepalive_interval),
            ..Default::default()
        },
        connect_timeout: options.connect_timeout,
    };
    let conn = CultNetQuicTransportConnection::connect(&options.runtime_id, &endpoint, client_options)?;
    Ok(QuicSubscriptionTransport {
        conn,
        poll_interval: options.poll_interval,
        flush_timeout: options.idle_timeout.max(Duration::from_secs(2)),
        wait_once: true,
    })
}
