use crate::document_admission::{
    CultMeshRawDocumentSink, CultMeshSnapshotSource, MAX_MESSAGE_ID_BYTES,
    REMEMBERED_ENTRY_BYTES, RememberedWriteBudget, SHORTEST_MESSAGE_ID, SessionWriteTracker,
    StoredAnswer, admit_put, build_snapshot_response, checked_write_content_hash,
    decode_unreliable_write_rejection, encode_snapshot_response, message_id_hash,
    rejection_for_unreadable, write_rejection,
};
#[cfg(test)]
use crate::document_admission::{message_invalid_message, write_refused_message};
pub(crate) use crate::document_admission::REFUSAL_TEXTS;
pub use crate::document_admission::{
    CultMeshApplicationOperation as CultMeshRudpApplicationOperation,
    CultMeshApplicationRejection, CultMeshPollOutcome, CultMeshRawDocumentReceipt,
    CultMeshRejectionReason as CultMeshRudpRejectionReason,
    CultMeshServerClock as CultMeshRudpServerClock, CultMeshSnapshotQuery,
    MAX_CONSECUTIVE_REFUSED_FRAMES,
};
use anyhow::{Result, anyhow};
use cultnet_rs::{
    CultNetMessage, CultNetRawDocumentRecord, CultNetRudpPacket, CultNetRudpPacketType,
    CultNetRudpSendOptions, CultNetRudpSession, CultNetRudpSessionOptions, CultNetWireContract,
    decode_cultnet_message_from_slice, decode_rudp_packet, encode_cultnet_message_to_vec,
    encode_rudp_packet, is_permanent_send_error, send_error_code,
};
use std::collections::BTreeMap;
#[cfg(test)]
use std::collections::BTreeSet;
use std::io::ErrorKind;
use std::net::{SocketAddr, UdpSocket};
use std::ops::ControlFlow;
use std::time::Duration;

const MAX_UDP_DATAGRAM_BYTES: usize = 65_535;
/// The most fragments one RUDP message can carry: its fragment count is a u16.
const MAX_FRAGMENTS_PER_MESSAGE: usize = u16::MAX as usize;

/// How long a session whose capped frame was answered waits for the peer to acknowledge the answer
/// before it ends anyway.
const CAPPED_ANSWER_GRACE_MILLIS: u64 = 2_000;

/// The transport identity of one remote CultNet RUDP session.
///
/// Connection identifiers are scoped to a remote socket address. Two clients
/// may therefore use the same connection identifier without sharing ordering,
/// acknowledgement, resend, or fragment state.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct CultMeshRudpSessionKey {
    pub remote_addr: SocketAddr,
    pub connection_id: u32,
}

pub type CultMeshRudpRawDocumentReceipt = CultMeshRawDocumentReceipt<CultMeshRudpSessionKey>;
pub type CultMeshRudpSnapshotQuery = CultMeshSnapshotQuery<CultMeshRudpSessionKey>;
pub type CultMeshRudpApplicationRejection = CultMeshApplicationRejection<CultMeshRudpSessionKey>;
pub type CultMeshRudpPollOutcome = CultMeshPollOutcome<CultMeshRudpSessionKey>;

/// Caller-owned admission/persistence port for received RUDP raw documents.
pub trait CultMeshRudpRawDocumentSink {
    fn authorize_raw_document(&mut self, _receipt: &CultMeshRudpRawDocumentReceipt) -> Result<()> {
        Ok(())
    }

    fn accept_raw_document(&mut self, receipt: CultMeshRudpRawDocumentReceipt) -> Result<()>;
}

impl<F> CultMeshRudpRawDocumentSink for F
where
    F: FnMut(CultMeshRudpRawDocumentReceipt) -> Result<()>,
{
    fn accept_raw_document(&mut self, receipt: CultMeshRudpRawDocumentReceipt) -> Result<()> {
        self(receipt)
    }
}

/// Caller-owned catalog port for serving RUDP raw snapshot requests.
pub trait CultMeshRudpSnapshotSource {
    fn raw_snapshot(
        &mut self,
        query: &CultMeshRudpSnapshotQuery,
    ) -> Result<Vec<CultNetRawDocumentRecord>>;

    fn served_record(
        &mut self,
        document: &CultNetRawDocumentRecord,
    ) -> Result<CultNetRawDocumentRecord> {
        Ok(document.clone())
    }
}

impl<F> CultMeshRudpSnapshotSource for F
where
    F: FnMut(&CultMeshRudpSnapshotQuery) -> Result<Vec<CultNetRawDocumentRecord>>,
{
    fn raw_snapshot(
        &mut self,
        query: &CultMeshRudpSnapshotQuery,
    ) -> Result<Vec<CultNetRawDocumentRecord>> {
        self(query)
    }
}

struct RudpSinkAdapter<'a, S>(&'a mut S);

impl<S: CultMeshRudpRawDocumentSink> CultMeshRawDocumentSink<CultMeshRudpSessionKey>
    for RudpSinkAdapter<'_, S>
{
    fn authorize_raw_document(&mut self, receipt: &CultMeshRudpRawDocumentReceipt) -> Result<()> {
        self.0.authorize_raw_document(receipt)
    }

    fn accept_raw_document(&mut self, receipt: CultMeshRudpRawDocumentReceipt) -> Result<()> {
        self.0.accept_raw_document(receipt)
    }
}

struct RudpSourceAdapter<'a, Q>(&'a mut Q);

impl<Q: CultMeshRudpSnapshotSource> CultMeshSnapshotSource<CultMeshRudpSessionKey>
    for RudpSourceAdapter<'_, Q>
{
    fn raw_snapshot(
        &mut self,
        query: &CultMeshRudpSnapshotQuery,
    ) -> Result<Vec<CultNetRawDocumentRecord>> {
        self.0.raw_snapshot(query)
    }

    fn served_record(
        &mut self,
        document: &CultNetRawDocumentRecord,
    ) -> Result<CultNetRawDocumentRecord> {
        self.0.served_record(document)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultMeshRudpDocumentServerOptions {
    pub max_sessions: usize,
    pub session_idle_timeout: Duration,
    pub session_max_lifetime: Duration,
    pub max_admitted_payload_bytes: usize,
    pub max_admitted_payload_bytes_per_session: usize,
    pub max_snapshot_response_bytes: usize,
    pub max_snapshot_documents: usize,
    pub resend_delay: Duration,
    pub max_pending_reliable_packets_per_session: usize,
    pub max_fragment_bytes: usize,
    pub max_remembered_write_bytes: usize,
}

impl CultMeshRudpDocumentServerOptions {
    pub const REMEMBERED_ENTRY_BYTES: usize = REMEMBERED_ENTRY_BYTES;
}

impl Default for CultMeshRudpDocumentServerOptions {
    fn default() -> Self {
        Self {
            max_sessions: 64,
            session_idle_timeout: Duration::from_secs(30),
            session_max_lifetime: Duration::from_secs(15 * 60),
            max_admitted_payload_bytes: 32 * 1024 * 1024,
            max_admitted_payload_bytes_per_session: 4 * 1024 * 1024,
            max_snapshot_response_bytes: 1024 * 1024,
            max_snapshot_documents: 4096,
            resend_delay: Duration::from_millis(50),
            max_pending_reliable_packets_per_session: 1024,
            max_fragment_bytes: 1200,
            max_remembered_write_bytes: 32 * 1024 * 1024,
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct CultMeshRudpMaintenance {
    pub sessions_expired: usize,
    pub packets_resent: usize,
}

/// How a refusal sent on a live session fared.
enum Answered {
    Sent,
    Unsendable(std::io::Error),
    Unqueueable,
}

/// Why a session ends before its peer is done with it.
enum SessionEnd {
    Refused,
    Rejected(CultNetMessage),
    Unsendable(std::io::Error),
    LocalFailure,
}

struct SessionEntry {
    session: CultNetRudpSession,
    created_at_monotonic_millis: u64,
    last_activity_monotonic_millis: u64,
    inbound_in_flight_bytes: usize,
    outbound_snapshot_in_flight_bytes: usize,
    outbound_snapshot_packets: Vec<(u32, usize)>,
    untracked_queued_snapshot_bytes: usize,
    ending_deadline_monotonic_millis: Option<u64>,
    tracker: SessionWriteTracker,
}

impl SessionEntry {
    fn in_flight_payload_bytes(&self) -> usize {
        self.inbound_in_flight_bytes
            .saturating_add(self.outbound_snapshot_in_flight_bytes)
    }

    fn reconcile_outbound_snapshot_bytes(&mut self) {
        if self.outbound_snapshot_in_flight_bytes == 0 {
            return;
        }
        if self.session.outstanding_reliable_packet_count() == 0 {
            self.outbound_snapshot_packets.clear();
            self.untracked_queued_snapshot_bytes = 0;
            self.outbound_snapshot_in_flight_bytes = 0;
            return;
        }
        if self.session.queued_reliable_packet_count() == 0 {
            self.untracked_queued_snapshot_bytes = 0;
        }
        let pending = self.session.pending_reliable_sequences();
        self.outbound_snapshot_packets
            .retain(|(seq, _)| pending.contains(seq));
        let tracked: usize = self
            .outbound_snapshot_packets
            .iter()
            .map(|(_, bytes)| *bytes)
            .sum();
        self.outbound_snapshot_in_flight_bytes =
            tracked.saturating_add(self.untracked_queued_snapshot_bytes);
    }

    fn promote_tracked_snapshot_packets(&mut self, promoted: &[CultNetRudpPacket]) {
        if self.untracked_queued_snapshot_bytes == 0 || promoted.is_empty() {
            return;
        }
        for packet in promoted {
            if self.untracked_queued_snapshot_bytes == 0 {
                break;
            }
            let moved = packet.payload.len().min(self.untracked_queued_snapshot_bytes);
            if moved > 0 {
                self.untracked_queued_snapshot_bytes -= moved;
                self.outbound_snapshot_packets.push((packet.sequence, moved));
            }
        }
    }
}

/// A synchronous, multi-session CultNet RUDP raw-document server.
pub struct CultMeshRudpDocumentServer<S, Q, C> {
    socket: UdpSocket,
    sessions: BTreeMap<CultMeshRudpSessionKey, SessionEntry>,
    sink: S,
    snapshot_source: Q,
    clock: C,
    options: CultMeshRudpDocumentServerOptions,
    budget: RememberedWriteBudget,
    packets_dropped: u64,
    send_failures: u64,
    #[cfg(test)]
    failing_peers: BTreeSet<SocketAddr>,
    #[cfg(test)]
    unsendable_after: BTreeMap<SocketAddr, usize>,
}

impl<S, Q, C> CultMeshRudpDocumentServer<S, Q, C>
where
    S: CultMeshRudpRawDocumentSink,
    Q: CultMeshRudpSnapshotSource,
    C: CultMeshRudpServerClock,
{
    pub fn new(
        socket: UdpSocket,
        sink: S,
        snapshot_source: Q,
        clock: C,
        options: CultMeshRudpDocumentServerOptions,
    ) -> Result<Self> {
        validate_options(&options)?;
        socket.local_addr().map_err(|error| {
            anyhow!("CultMesh RUDP server requires a bound UDP socket: {error}")
        })?;
        socket.set_nonblocking(true)?;
        let budget = RememberedWriteBudget::new(options.max_remembered_write_bytes);
        Ok(Self {
            socket,
            sessions: BTreeMap::new(),
            sink,
            snapshot_source,
            clock,
            options,
            budget,
            packets_dropped: 0,
            send_failures: 0,
            #[cfg(test)]
            failing_peers: BTreeSet::new(),
            #[cfg(test)]
            unsendable_after: BTreeMap::new(),
        })
    }

    pub fn packets_dropped(&self) -> u64 {
        self.packets_dropped
    }

    pub fn send_failures(&self) -> u64 {
        self.send_failures
    }

    pub fn local_addr(&self) -> Result<SocketAddr> {
        Ok(self.socket.local_addr()?)
    }

    pub fn session_count(&self) -> usize {
        self.sessions.len()
    }

    pub fn poll_once(&mut self) -> Result<CultMeshRudpPollOutcome> {
        self.maintain()?;
        let mut wire = vec![0_u8; MAX_UDP_DATAGRAM_BYTES];
        let (received, remote_addr) = match self.socket.recv_from(&mut wire) {
            Ok(value) => value,
            Err(error)
                if matches!(
                    error.kind(),
                    ErrorKind::WouldBlock | ErrorKind::ConnectionReset
                ) =>
            {
                return Ok(CultMeshRudpPollOutcome::Idle);
            }
            Err(error) => return Err(error.into()),
        };
        wire.truncate(received);

        let packet = match decode_rudp_packet(&wire) {
            Ok(packet) => packet,
            Err(_) => {
                self.packets_dropped += 1;
                return Ok(CultMeshRudpPollOutcome::Handled);
            }
        };
        let now_unix = self.clock.now_unix_millis();
        let now_monotonic = self.clock.now_monotonic_millis();
        let key = CultMeshRudpSessionKey {
            remote_addr,
            connection_id: packet.connection_id,
        };

        if packet.packet_type == CultNetRudpPacketType::Connect {
            if !self.accept_connection(key, &packet, now_monotonic)? {
                self.packets_dropped += 1;
            }
            return Ok(CultMeshRudpPollOutcome::Handled);
        }

        if !self.sessions.contains_key(&key) {
            self.packets_dropped += 1;
            return Ok(CultMeshRudpPollOutcome::Handled);
        }
        let is_schema_data =
            packet.packet_type == CultNetRudpPacketType::Data && packet.channel_id == "schema";
        if is_schema_data && !packet.reliable {
            if let Some(entry) = self.sessions.get_mut(&key) {
                entry.last_activity_monotonic_millis = now_monotonic;
            }
            return self.refuse_unreliable_write(key, &packet.payload);
        }
        let refuse_sequenced = is_schema_data && packet.sequenced && self.receipts(key);
        let payload_charge = if packet.packet_type == CultNetRudpPacketType::Data {
            packet.payload.len()
        } else {
            0
        };
        if !self.payload_budget_allows(key, payload_charge) {
            if self.receipts(key) {
                self.end_session(key, SessionEnd::Refused)?;
            }
            return Ok(CultMeshRudpPollOutcome::Handled);
        }

        let first_receipt = packet.reliable
            && self
                .sessions
                .get(&key)
                .is_some_and(|entry| !entry.session.has_received(packet.sequence));
        let result = {
            let entry = self
                .sessions
                .get_mut(&key)
                .expect("checked session must remain present");
            entry.last_activity_monotonic_millis = now_monotonic;
            entry.inbound_in_flight_bytes =
                entry.inbound_in_flight_bytes.saturating_add(payload_charge);
            entry.session.receive(&packet, now_monotonic)
        };
        let result = match result {
            Ok(result) => result,
            Err(_) => {
                self.end_session(key, SessionEnd::Refused)?;
                self.packets_dropped += 1;
                return Ok(CultMeshRudpPollOutcome::Handled);
            }
        };
        if let Some(entry) = self.sessions.get_mut(&key) {
            entry.promote_tracked_snapshot_packets(&result.ready_to_send);
            entry.reconcile_outbound_snapshot_bytes();
            // Per-fragment-set and ordered-hold memory are bounded inside `CultNetRudpSession`
            // (via `set_max_payload_bytes` and internal fragment/ordered-hold caps), while
            // delivered `"schema"` frames are charged against `inbound_in_flight_bytes` below.
            entry.inbound_in_flight_bytes =
                entry.inbound_in_flight_bytes.saturating_sub(payload_charge);
        }

        let mut unsendable = match result.reply {
            Some(mut reply) => {
                if self
                    .sessions
                    .get(&key)
                    .is_some_and(|entry| entry.ending_deadline_monotonic_millis.is_some())
                {
                    reply.ack = 0;
                    reply.ack_mask = 0;
                }
                self.send_packet(key.remote_addr, &reply)?
            }
            None => None,
        };

        if result.disconnected {
            self.drop_session(key);
            return Ok(CultMeshRudpPollOutcome::Handled);
        }

        if unsendable.is_none()
            && self
                .sessions
                .get(&key)
                .is_some_and(|entry| entry.ending_deadline_monotonic_millis.is_none())
        {
            for ready in &result.ready_to_send {
                if let Some(error) = self.send_packet(key.remote_addr, ready)? {
                    unsendable = Some(error);
                    break;
                }
            }
        }

        let mut kept_rejection = None;
        if refuse_sequenced
            && first_receipt
            && self
                .sessions
                .get(&key)
                .is_some_and(|entry| entry.session.has_received(packet.sequence))
            && packet.fragment_count == 0
            && !result
                .delivered
                .iter()
                .any(|frame| frame.channel_id == "schema" && frame.sequence == packet.sequence)
        {
            if let CultMeshRudpPollOutcome::ApplicationRejected(rejection) =
                self.refuse_unreliable_write(key, &packet.payload)?
            {
                kept_rejection = Some(rejection);
            }
        }
        for frame in result.delivered {
            let frame_bytes = frame.payload.len();
            if frame.channel_id != "schema" {
                continue;
            }
            if !self.payload_budget_allows(key, frame_bytes) {
                if self.receipts(key) {
                    self.end_session(key, SessionEnd::Refused)?;
                    break;
                }
                continue;
            }
            if let Some(entry) = self.sessions.get_mut(&key) {
                entry.inbound_in_flight_bytes =
                    entry.inbound_in_flight_bytes.saturating_add(frame_bytes);
            }
            if refuse_sequenced && sequence_at_or_before(frame.sequence, packet.sequence) {
                if let CultMeshRudpPollOutcome::ApplicationRejected(rejection) =
                    self.refuse_unreliable_write(key, &frame.payload)?
                {
                    kept_rejection = Some(rejection);
                }
                self.release_inbound_payload(key, frame_bytes);
                continue;
            }
            if self
                .sessions
                .get(&key)
                .is_some_and(|entry| entry.ending_deadline_monotonic_millis.is_some())
            {
                self.release_inbound_payload(key, frame_bytes);
                break;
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
                Ok(message) => self.deliver_application_message(
                    key,
                    frame.sequence,
                    message,
                    now_unix,
                    now_monotonic,
                ),
                Err(error) => Ok(Some(rejection_for_unreadable(
                    key,
                    &frame.payload,
                    error,
                    receipt_session,
                ))),
            };
            self.release_inbound_payload(key, frame_bytes);
            let rejection = deliver_result?;
            if let Some(rejection) = rejection {
                if (is_unreadable || is_delete)
                    && run.is_some_and(|run| run < MAX_CONSECUTIVE_REFUSED_FRAMES)
                {
                    let refusal = rejection.refusal_message(self.receipts(key));
                    match self.send_on_live_session(key, &refusal, self.receipts(key))? {
                        Answered::Sent => {}
                        Answered::Unsendable(error) => unsendable = Some(error),
                        Answered::Unqueueable => {
                            self.end_session(key, SessionEnd::LocalFailure)?;
                            return Ok(CultMeshRudpPollOutcome::ApplicationRejected(rejection));
                        }
                    }
                    kept_rejection = Some(rejection);
                    continue;
                }
                if matches!(
                    rejection.operation,
                    CultMeshRudpApplicationOperation::DocumentPutRaw
                        | CultMeshRudpApplicationOperation::DocumentDelete
                ) && self.receipts(key)
                    && !matches!(
                        rejection.reason,
                        CultMeshRudpRejectionReason::ResponseSendFailed(_)
                    )
                {
                    let refusal = rejection.refusal_message(true);
                    match self.send_on_live_session(key, &refusal, true)? {
                        Answered::Sent => {}
                        Answered::Unsendable(error) => unsendable = Some(error),
                        Answered::Unqueueable => {
                            self.end_session(key, SessionEnd::LocalFailure)?;
                            return Ok(CultMeshRudpPollOutcome::ApplicationRejected(rejection));
                        }
                    }
                    kept_rejection = Some(rejection);
                    continue;
                }
                if (is_unreadable || is_delete)
                    && run.is_some()
                    && !matches!(
                        rejection.reason,
                        CultMeshRudpRejectionReason::ResponseSendFailed(_)
                    )
                {
                    let refusal = rejection.refusal_message(self.receipts(key));
                    let packets = match self.sessions.remove(&key) {
                        Some(mut entry) => {
                            let packets =
                                self.refusal_packets(&mut entry.session, &refusal, true);
                            if !packets.is_empty() {
                                entry.ending_deadline_monotonic_millis =
                                    Some(now_monotonic.saturating_add(CAPPED_ANSWER_GRACE_MILLIS));
                            }
                            self.sessions.insert(key, entry);
                            packets
                        }
                        None => Vec::new(),
                    };
                    if packets.is_empty() {
                        self.end_session(key, SessionEnd::Rejected(refusal))?;
                        return Ok(CultMeshRudpPollOutcome::ApplicationRejected(rejection));
                    }
                    for mut packet in packets {
                        packet.ack = 0;
                        packet.ack_mask = 0;
                        if let Some(error) = self.send_packet(key.remote_addr, &packet)? {
                            unsendable = Some(error);
                            break;
                        }
                    }
                    kept_rejection = Some(rejection);
                    break;
                }
                if !matches!(
                    rejection.reason,
                    CultMeshRudpRejectionReason::ResponseSendFailed(_)
                ) {
                    self.end_session(
                        key,
                        SessionEnd::Rejected(rejection.refusal_message(self.receipts(key))),
                    )?;
                }
                return Ok(CultMeshRudpPollOutcome::ApplicationRejected(rejection));
            }
        }

        let answering_capped_frame = self
            .sessions
            .get(&key)
            .is_some_and(|entry| entry.ending_deadline_monotonic_millis.is_some());
        if packet.reliable && unsendable.is_none() && !answering_capped_frame {
            let ack = self
                .sessions
                .get_mut(&key)
                .ok_or_else(|| anyhow!("CultMesh RUDP session disappeared before ACK"))?
                .session
                .create_ack();
            unsendable = self.send_packet(key.remote_addr, &ack)?;
        }
        if let Some(error) = unsendable {
            self.end_session(key, SessionEnd::Unsendable(error))?;
        }
        self.end_answered_sessions()?;
        Ok(match kept_rejection {
            Some(rejection) => CultMeshRudpPollOutcome::ApplicationRejected(rejection),
            None => CultMeshRudpPollOutcome::Handled,
        })
    }

    fn refuse_unreliable_write(
        &mut self,
        key: CultMeshRudpSessionKey,
        payload: &[u8],
    ) -> Result<CultMeshRudpPollOutcome> {
        if !self.receipts(key) {
            return Ok(CultMeshRudpPollOutcome::Handled);
        }
        let Some(rejection) = decode_unreliable_write_rejection(key, payload) else {
            return Ok(CultMeshRudpPollOutcome::Handled);
        };
        let refusal = rejection.refusal_message(true);
        match self.send_on_live_session(key, &refusal, true)? {
            Answered::Sent => {}
            Answered::Unsendable(error) => self.end_session(key, SessionEnd::Unsendable(error))?,
            Answered::Unqueueable => self.end_session(key, SessionEnd::LocalFailure)?,
        }
        Ok(CultMeshRudpPollOutcome::ApplicationRejected(rejection))
    }

    pub fn maintain(&mut self) -> Result<CultMeshRudpMaintenance> {
        let now = self.clock.now_monotonic_millis();
        let idle_timeout_ms = duration_millis(self.options.session_idle_timeout);
        let lifetime_ms = duration_millis(self.options.session_max_lifetime);
        let before = self.sessions.len();
        let budget = &mut self.budget;
        self.sessions.retain(|_, entry| {
            let live = now.saturating_sub(entry.last_activity_monotonic_millis) <= idle_timeout_ms
                && now.saturating_sub(entry.created_at_monotonic_millis) <= lifetime_ms;
            if !live {
                entry.tracker.release_budget(budget);
            }
            live
        });
        let expired = before - self.sessions.len();
        self.end_answered_sessions()?;

        let mut resends = Vec::new();
        for (key, entry) in &mut self.sessions {
            for mut packet in entry.session.due_resends(now) {
                if entry.ending_deadline_monotonic_millis.is_some() {
                    packet.ack = 0;
                    packet.ack_mask = 0;
                }
                resends.push((*key, packet));
            }
            entry.reconcile_outbound_snapshot_bytes();
        }
        for (key, packet) in &resends {
            if !self.sessions.contains_key(key) {
                continue;
            }
            if let Some(error) = self.send_packet(key.remote_addr, packet)? {
                self.end_session(*key, SessionEnd::Unsendable(error))?;
            }
        }
        Ok(CultMeshRudpMaintenance {
            sessions_expired: expired,
            packets_resent: resends.len(),
        })
    }

    fn end_answered_sessions(&mut self) -> Result<()> {
        let now = self.clock.now_monotonic_millis();
        let due: Vec<CultMeshRudpSessionKey> = self
            .sessions
            .iter()
            .filter(|(_, entry)| {
                entry.ending_deadline_monotonic_millis.is_some_and(|deadline| {
                    entry.session.outstanding_reliable_packet_count() == 0 || now >= deadline
                })
            })
            .map(|(key, _)| *key)
            .collect();
        for key in due {
            self.end_session(key, SessionEnd::Refused)?;
        }
        Ok(())
    }

    fn accept_connection(
        &mut self,
        key: CultMeshRudpSessionKey,
        packet: &CultNetRudpPacket,
        now: u64,
    ) -> Result<bool> {
        if self
            .sessions
            .get(&key)
            .is_some_and(|entry| entry.ending_deadline_monotonic_millis.is_some())
        {
            return Ok(false);
        }
        if let Some(entry) = self.sessions.get_mut(&key)
            && entry.session.connect_repeats(packet)
        {
            entry.last_activity_monotonic_millis = now;
            let reply = match entry.session.accept_connect(packet, now, Vec::new()) {
                Ok(reply) => reply,
                Err(_) => {
                    self.end_session(key, SessionEnd::Refused)?;
                    return Ok(false);
                }
            };
            if let Some(error) = self.send_packet(key.remote_addr, &reply)? {
                self.end_session(key, SessionEnd::Unsendable(error))?;
                return Ok(false);
            }
            return Ok(true);
        }

        if !self.sessions.contains_key(&key) && self.sessions.len() >= self.options.max_sessions {
            return Ok(false);
        }

        let mut session = CultNetRudpSession::new(CultNetRudpSessionOptions {
            connection_id: key.connection_id,
            initial_sequence: None,
            resend_delay_ms: duration_millis(self.options.resend_delay),
            max_pending_reliable_packets: Some(
                self.options.max_pending_reliable_packets_per_session,
            ),
        });
        session.set_max_payload_bytes(Some(
            self.options.max_admitted_payload_bytes_per_session,
        ));
        let accept = match session.accept_connect(packet, now, Vec::new()) {
            Ok(reply) => reply,
            Err(_) => return Ok(false),
        };
        if self.send_packet(key.remote_addr, &accept)?.is_some() {
            return Ok(false);
        }
        if self.sessions.contains_key(&key) {
            self.drop_session(key);
        }
        self.sessions.insert(
            key,
            SessionEntry {
                session,
                created_at_monotonic_millis: now,
                last_activity_monotonic_millis: now,
                inbound_in_flight_bytes: 0,
                outbound_snapshot_in_flight_bytes: 0,
                outbound_snapshot_packets: Vec::new(),
                untracked_queued_snapshot_bytes: 0,
                ending_deadline_monotonic_millis: None,
                tracker: SessionWriteTracker::new(),
            },
        );
        Ok(true)
    }

    fn deliver_application_message(
        &mut self,
        key: CultMeshRudpSessionKey,
        transport_sequence: u32,
        message: CultNetMessage,
        now_unix: u64,
        now: u64,
    ) -> Result<Option<CultMeshRudpApplicationRejection>> {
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
                        CultMeshRudpApplicationOperation::DocumentPutRaw,
                        &message_id,
                        &record_key,
                        reason,
                    )
                };
                let receipt = CultMeshRudpRawDocumentReceipt {
                    session: key,
                    message_id: message_id.clone(),
                    transport_sequence,
                    received_at_unix_millis: now_unix,
                    document,
                };
                if !receipts {
                    return Ok(self.admit_put(receipt, false).err().map(rejection));
                }
                let admitted = CultNetMessage::WriteAdmitted {
                    message_id: message_id.clone(),
                    operation: "put".into(),
                    schema_id: receipt.document.schema_id.clone(),
                    record_key: receipt.document.record_key.clone(),
                };
                if message_id.len() > MAX_MESSAGE_ID_BYTES {
                    return Ok(Some(rejection(CultMeshRudpRejectionReason::MessageIdTooLong)));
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
                            Ok(answer) => self.answer_sent(key, now, &answer, &rejection),
                            Err(rej) => Ok(Some(rej)),
                        };
                    }
                }
                match self.admit_put(receipt, true) {
                    Ok(()) => {
                        self.remember(key, id_digest, content_hash, StoredAnswer::Admitted);
                        return self.answer_sent(key, now, &admitted, &rejection);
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
                let hello = self.sessions.get_mut(&key).and_then(|entry| {
                    entry
                        .tracker
                        .handle_hello(&supported_message_versions, "cultmesh-rs-rudp-document-server")
                });
                if let Some(hello) = hello {
                    self.send_reliable_schema(key, now, &hello);
                }
            }
            CultNetMessage::SnapshotRequest {
                message_id,
                schema_ids,
                record_keys,
            } => {
                let query = CultMeshRudpSnapshotQuery {
                    session: key,
                    message_id: message_id.clone(),
                    requested_at_unix_millis: now_unix,
                    schema_ids,
                    record_keys,
                };
                let mut source = RudpSourceAdapter(&mut self.snapshot_source);
                let payload = match build_snapshot_response(
                    &mut source,
                    &query,
                    self.options.max_snapshot_documents,
                    self.options.max_snapshot_response_bytes,
                ) {
                    Ok(payload) => payload,
                    Err(rejection) => return Ok(Some(rejection)),
                };
                if !self.payload_budget_allows(key, payload.len()) {
                    return Ok(Some(CultMeshRudpApplicationRejection {
                        session: key,
                        operation: CultMeshRudpApplicationOperation::SnapshotRequest,
                        message_id,
                        record_key: None,
                        reason: CultMeshRudpRejectionReason::PayloadBudgetFull,
                    }));
                }
                let payload_bytes = payload.len();
                let entry = self
                    .sessions
                    .get_mut(&key)
                    .ok_or_else(|| anyhow!("CultMesh RUDP session disappeared before response"))?;
                let packets = match entry.session.send_many(
                    "schema",
                    payload,
                    CultNetRudpSendOptions {
                        reliable: true,
                        ordered: true,
                        sequenced: false,
                        now_ms: now,
                        reliable_expire_after_ms: None,
                    },
                    Some(self.options.max_fragment_bytes),
                ) {
                    Ok(packets) => packets,
                    Err(error) => {
                        return Ok(Some(CultMeshRudpApplicationRejection {
                            session: key,
                            operation: CultMeshRudpApplicationOperation::SnapshotRequest,
                            message_id,
                            record_key: None,
                            reason: CultMeshRudpRejectionReason::ResponseQueueFailed(format!(
                                "{error:#}"
                            )),
                        }));
                    }
                };
                let tracked_bytes: usize = packets.iter().map(|packet| packet.payload.len()).sum();
                entry
                    .outbound_snapshot_packets
                    .extend(packets.iter().map(|packet| (packet.sequence, packet.payload.len())));
                entry.untracked_queued_snapshot_bytes = entry
                    .untracked_queued_snapshot_bytes
                    .saturating_add(payload_bytes.saturating_sub(tracked_bytes));
                entry.outbound_snapshot_in_flight_bytes = entry
                    .outbound_snapshot_in_flight_bytes
                    .saturating_add(payload_bytes);
                for packet in &packets {
                    if let Some(error) = self.send_packet(key.remote_addr, packet)? {
                        let code = send_error_code(&error);
                        self.end_session(key, SessionEnd::Unsendable(error))?;
                        return Ok(Some(CultMeshRudpApplicationRejection {
                            session: key,
                            operation: CultMeshRudpApplicationOperation::SnapshotRequest,
                            message_id,
                            record_key: None,
                            reason: CultMeshRudpRejectionReason::ResponseSendFailed(code),
                        }));
                    }
                }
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
                        CultMeshRudpApplicationOperation::DocumentDelete,
                        &message_id,
                        &record_key,
                        reason,
                    )
                };
                if !self.receipts(key) {
                    return Ok(Some(rejection(CultMeshRudpRejectionReason::DeleteNotSupported)));
                }
                if message_id.len() > MAX_MESSAGE_ID_BYTES {
                    return Ok(Some(rejection(CultMeshRudpRejectionReason::MessageIdTooLong)));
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
                            Ok(answer) => self.answer_sent(key, now, &answer, &rejection),
                            Err(rej) => Ok(Some(rej)),
                        };
                    }
                }
                let refused = rejection(CultMeshRudpRejectionReason::DeleteNotSupported);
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

    fn remember(
        &mut self,
        key: CultMeshRudpSessionKey,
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

    fn drop_session(&mut self, key: CultMeshRudpSessionKey) -> Option<SessionEntry> {
        let entry = self.sessions.remove(&key)?;
        entry.tracker.release_budget(&mut self.budget);
        Some(entry)
    }

    fn answer_sent(
        &mut self,
        key: CultMeshRudpSessionKey,
        now: u64,
        answer: &CultNetMessage,
        rejection: &impl Fn(CultMeshRudpRejectionReason) -> CultMeshRudpApplicationRejection,
    ) -> Result<Option<CultMeshRudpApplicationRejection>> {
        if self.send_reliable_schema(key, now, answer) {
            return Ok(None);
        }
        self.end_session(key, SessionEnd::LocalFailure)?;
        Ok(Some(rejection(
            CultMeshRudpRejectionReason::ResponseSendFailed("the write answer could not be sent"),
        )))
    }

    fn admit_put(
        &mut self,
        receipt: CultMeshRudpRawDocumentReceipt,
        authorize: bool,
    ) -> std::result::Result<(), CultMeshRudpRejectionReason> {
        let max_fragments = self.max_fragments_per_response();
        let max_fragment_bytes = self.options.max_fragment_bytes;
        let max_snapshot_response_bytes = self.options.max_snapshot_response_bytes;
        let mut sink = RudpSinkAdapter(&mut self.sink);
        let mut source = RudpSourceAdapter(&mut self.snapshot_source);
        admit_put(
            &mut sink,
            &mut source,
            receipt,
            authorize,
            max_snapshot_response_bytes,
            Some((max_fragment_bytes, max_fragments)),
        )
    }

    fn send_reliable_schema(
        &mut self,
        key: CultMeshRudpSessionKey,
        now: u64,
        message: &CultNetMessage,
    ) -> bool {
        let Ok(payload) = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0)
        else {
            return false;
        };
        let max_fragment_bytes = self.options.max_fragment_bytes;
        let Some(entry) = self.sessions.get_mut(&key) else {
            return false;
        };
        let Ok(packets) = entry.session.send_many(
            "schema",
            payload,
            CultNetRudpSendOptions {
                reliable: true,
                ordered: true,
                sequenced: false,
                now_ms: now,
                reliable_expire_after_ms: None,
            },
            Some(max_fragment_bytes),
        ) else {
            return false;
        };
        packets
            .iter()
            .all(|packet| matches!(self.send_packet(key.remote_addr, packet), Ok(None)))
    }

    fn send_on_live_session(
        &mut self,
        key: CultMeshRudpSessionKey,
        refusal: &CultNetMessage,
        reliable: bool,
    ) -> Result<Answered> {
        let Some(mut entry) = self.sessions.remove(&key) else {
            return Ok(Answered::Sent);
        };
        let packets = self.refusal_packets(&mut entry.session, refusal, reliable);
        self.sessions.insert(key, entry);
        if packets.is_empty() {
            return Ok(Answered::Unqueueable);
        }
        for packet in &packets {
            if let Some(error) = self.send_packet(key.remote_addr, packet)? {
                return Ok(Answered::Unsendable(error));
            }
        }
        Ok(Answered::Sent)
    }

    fn end_session(&mut self, key: CultMeshRudpSessionKey, end: SessionEnd) -> Result<()> {
        let Some(mut entry) = self.drop_session(key) else {
            return Ok(());
        };
        let local_failure = matches!(end, SessionEnd::LocalFailure);
        let (refusal, mut unsendable) = match end {
            SessionEnd::Refused => (Vec::new(), None),
            SessionEnd::Rejected(refusal) => {
                (self.refusal_packets(&mut entry.session, &refusal, false), None)
            }
            SessionEnd::Unsendable(error) => (Vec::new(), Some(error)),
            SessionEnd::LocalFailure => (Vec::new(), None),
        };
        entry.session.reset_peer_state();
        let nothing = entry.session.create_ack();
        for mut packet in refusal {
            packet.ack = nothing.ack;
            packet.ack_mask = nothing.ack_mask;
            if let Some(error) = self.send_packet(key.remote_addr, &packet)? {
                unsendable = Some(error);
                break;
            }
        }
        let goodbye = match (&unsendable, local_failure) {
            (Some(error), _) => entry.session.end_unsendable_session(error),
            (None, true) => entry.session.end_local_failure_session(),
            (None, false) => entry.session.end_refused_session(),
        };
        self.send_packet(key.remote_addr, &goodbye)?;
        Ok(())
    }

    fn receipts(&self, key: CultMeshRudpSessionKey) -> bool {
        self.sessions
            .get(&key)
            .is_some_and(|entry| entry.tracker.receipts)
    }

    fn refusal_packets(
        &self,
        session: &mut CultNetRudpSession,
        refusal: &CultNetMessage,
        reliable: bool,
    ) -> Vec<CultNetRudpPacket> {
        encode_cultnet_message_to_vec(refusal, CultNetWireContract::CultNetSchemaV0)
            .and_then(|payload| {
                session.send_many(
                    "schema",
                    payload,
                    CultNetRudpSendOptions {
                        reliable,
                        ordered: reliable,
                        sequenced: false,
                        now_ms: self.clock.now_monotonic_millis(),
                        reliable_expire_after_ms: None,
                    },
                    Some(self.options.max_fragment_bytes),
                )
            })
            .unwrap_or_default()
    }

    fn max_fragments_per_response(&self) -> usize {
        MAX_FRAGMENTS_PER_MESSAGE.min(self.options.max_pending_reliable_packets_per_session)
    }

    fn release_inbound_payload(&mut self, key: CultMeshRudpSessionKey, bytes: usize) {
        if let Some(entry) = self.sessions.get_mut(&key) {
            entry.inbound_in_flight_bytes = entry.inbound_in_flight_bytes.saturating_sub(bytes);
        }
    }

    fn payload_budget_allows(&self, key: CultMeshRudpSessionKey, bytes: usize) -> bool {
        let Some(session_bytes) = self
            .sessions
            .get(&key)
            .map(SessionEntry::in_flight_payload_bytes)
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
                total.checked_add(entry.in_flight_payload_bytes())
            })
            .and_then(|total| total.checked_add(bytes))
            .is_some_and(|total| total <= self.options.max_admitted_payload_bytes)
    }

    fn send_packet(
        &mut self,
        remote_addr: SocketAddr,
        packet: &CultNetRudpPacket,
    ) -> Result<Option<std::io::Error>> {
        let wire = encode_rudp_packet(packet)?;
        match self.send_datagram(&wire, remote_addr) {
            Ok(_) => {}
            Err(error) if is_permanent_send_error(&error) => return Ok(Some(error)),
            Err(_) => self.send_failures += 1,
        }
        Ok(None)
    }

    fn send_datagram(&mut self, wire: &[u8], remote_addr: SocketAddr) -> std::io::Result<usize> {
        #[cfg(test)]
        {
            match self.unsendable_after.get(&remote_addr).copied() {
                Some(0) => {
                    self.unsendable_after.remove(&remote_addr);
                    return Err(std::io::Error::from(ErrorKind::InvalidInput));
                }
                Some(remaining) => {
                    self.unsendable_after.insert(remote_addr, remaining - 1);
                }
                None => {}
            }
            if self.failing_peers.contains(&remote_addr) {
                return Err(std::io::Error::other("injected send failure"));
            }
        }
        self.socket.send_to(wire, remote_addr)
    }
}

#[cfg(test)]
mod send_failure_tests;

fn sequence_at_or_before(sequence: u32, mark: u32) -> bool {
    mark.wrapping_sub(sequence) < 1 << 31
}

fn validate_options(options: &CultMeshRudpDocumentServerOptions) -> Result<()> {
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
    if options.resend_delay.is_zero() {
        return Err(anyhow!("resend_delay must be greater than zero"));
    }
    if options.max_pending_reliable_packets_per_session == 0 {
        return Err(anyhow!(
            "max_pending_reliable_packets_per_session must be greater than zero"
        ));
    }
    if options.max_fragment_bytes == 0 {
        return Err(anyhow!("max_fragment_bytes must be greater than zero"));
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
    let max_fragments =
        MAX_FRAGMENTS_PER_MESSAGE.min(options.max_pending_reliable_packets_per_session);
    if empty.div_ceil(options.max_fragment_bytes) > max_fragments {
        return Err(anyhow!(
            "max_fragment_bytes and max_pending_reliable_packets_per_session cannot carry an empty snapshot response"
        ));
    }
    Ok(())
}

fn duration_millis(duration: Duration) -> u64 {
    duration.as_millis().try_into().unwrap_or(u64::MAX)
}

#[cfg(test)]
mod tests {
    use super::*;

    const WRITE_NOT_AUTHORIZED_HEX: &str = "85AD736368656D6156657273696F6EB063756C746E65742E6572726F722E7630A56572726F72D92177726974655F6E6F745F617574686F72697A65643A206E6F74206772616E746564AB726F7574696E6748696E74C0A4636F6465B477726974655F6E6F745F617574686F72697A6564A764657461696C7384A56669656C64A97265636F72644B6579A576616C7565A8736F6D653A6B6579A461734F66C0A763757272656E74C0";
    const MESSAGE_INVALID_HEX: &str = "85AD736368656D6156657273696F6EB063756C746E65742E6572726F722E7630A56572726F72D93E6D6573736167655F696E76616C69643A2052617720707574206D65737361676573206D75737420636F6E7461696E206120646F63756D656E74206D61702EAB726F7574696E6748696E74C0A4636F6465AF6D6573736167655F696E76616C6964A764657461696C7384A56669656C64A8646F63756D656E74A576616C7565C0A461734F66C0A763757272656E74C0";

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|byte| format!("{byte:02X}")).collect()
    }

    #[test]
    fn the_sink_refusal_is_the_pinned_write_not_authorized_bytes() {
        let bytes = encode_cultnet_message_to_vec(
            &write_refused_message("some:key", "not granted"),
            CultNetWireContract::CultNetSchemaV0,
        )
        .unwrap();
        assert_eq!(hex(&bytes), WRITE_NOT_AUTHORIZED_HEX);
    }

    #[test]
    fn the_unreadable_refusal_is_the_pinned_message_invalid_bytes() {
        let bytes = encode_cultnet_message_to_vec(
            &message_invalid_message("document", "Raw put messages must contain a document map."),
            CultNetWireContract::CultNetSchemaV0,
        )
        .unwrap();
        assert_eq!(hex(&bytes), MESSAGE_INVALID_HEX);
    }

    #[test]
    fn sequence_order_holds_across_the_wrap_and_beyond_the_receive_window() {
        assert!(sequence_at_or_before(7, 7));
        assert!(sequence_at_or_before(100, 5_200));
        assert!(!sequence_at_or_before(5_200, 100));
        assert!(sequence_at_or_before(u32::MAX - 1, 1));
        assert!(!sequence_at_or_before(1, u32::MAX - 1));
        assert!(sequence_at_or_before(u32::MAX, 0));
        assert!(!sequence_at_or_before(0, u32::MAX));
        assert!(sequence_at_or_before(0, (1 << 31) - 1));
        assert!(!sequence_at_or_before(0, 1 << 31));
    }
}
