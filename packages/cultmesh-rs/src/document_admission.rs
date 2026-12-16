use anyhow::Result;
use cultnet_rs::{
    CultNetErrorCode, CultNetErrorDetails, CultNetMessage, CultNetRawDocumentRecord,
    CultNetWireContract, encode_cultnet_message_to_vec, message_id_digest,
    missing_required_write_field, readable_message_id, write_content_hash,
};
use std::collections::HashMap;
use std::ops::ControlFlow;
use std::time::{Instant, SystemTime, UNIX_EPOCH};

/// The shortest message id CultNet encodes: one character. A snapshot request
/// can carry no shorter id, so no response to it can be smaller.
pub const SHORTEST_MESSAGE_ID: &str = "0";

/// How many consecutive refused frames of one kind a session may send before it is ended: undecodable
/// frames (reset by any frame that decodes) and refused deletes (reset by any decoded non-delete).
/// Fewer are answered with a typed refusal and the session is kept; the cap that reaches this number
/// is answered too, then the session ends. The same number is the cap in every runtime.
pub const MAX_CONSECUTIVE_REFUSED_FRAMES: u32 = 8;

/// The longest `messageId` a receipt session may send, in UTF-8 bytes.
pub const MAX_MESSAGE_ID_BYTES: usize = 256;

/// Capability strings advertised in `cultnet.hello.v0` for write-receipt framing.
pub const WRITE_ADMITTED_VERSION: &str = "cultnet.write_admitted.v0";
pub const ERROR_V1_VERSION: &str = "cultnet.error.v1";

/// The most answered writes a receipt-capable session remembers; a session at the limit refuses new writes
/// (`WriteLimitReached`) rather than forget an id it promised to answer idempotently.
pub const MAX_REMEMBERED_WRITES_PER_SESSION: usize = 1024;

/// What one remembered write is charged: the digests of its id and content, and its answer.
pub const REMEMBERED_ENTRY_BYTES: usize = 32 + 32 + 1;

/// A raw document plus the receipt fact owned by the receiving process.
///
/// `document.payload` is the exact byte vector decoded from the CultNet raw
/// record. The trusted receipt time lives beside the sender-owned record so the
/// transport never rewrites its metadata or payload.
#[derive(Clone, Debug, PartialEq)]
pub struct CultMeshRawDocumentReceipt<K> {
    pub session: K,
    pub message_id: String,
    pub transport_sequence: u32,
    pub received_at_unix_millis: u64,
    pub document: CultNetRawDocumentRecord,
}

/// The caller-visible query for a read-only raw snapshot.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultMeshSnapshotQuery<K> {
    pub session: K,
    pub message_id: String,
    pub requested_at_unix_millis: u64,
    pub schema_ids: Option<Vec<String>>,
    pub record_keys: Option<Vec<String>>,
}

/// Caller-owned admission/persistence port for received raw documents.
pub trait CultMeshRawDocumentSink<K> {
    /// Whether this put may be written, decided without writing it. A receipt-capable session asks it only
    /// the first time it sees a message id; a resend is answered from what the session remembers
    /// (write-receipt.md, rule 5). A legacy session asks it only for a put whose `storedAt` is no stamp, so the
    /// authority's refusal comes before the stamp's. The default admits everything and leaves the decision to
    /// `accept_raw_document`.
    fn authorize_raw_document(&mut self, _receipt: &CultMeshRawDocumentReceipt<K>) -> Result<()> {
        Ok(())
    }

    /// Commits the document. `Ok` means committed and visible to readers: a receipt-capable peer is told
    /// `write_admitted` on the strength of it, so a sink that has only queued the write must not return `Ok`.
    fn accept_raw_document(&mut self, receipt: CultMeshRawDocumentReceipt<K>) -> Result<()>;
}

impl<K, F> CultMeshRawDocumentSink<K> for F
where
    F: FnMut(CultMeshRawDocumentReceipt<K>) -> Result<()>,
{
    fn accept_raw_document(&mut self, receipt: CultMeshRawDocumentReceipt<K>) -> Result<()> {
        self(receipt)
    }
}

/// Caller-owned catalog port for serving raw snapshot requests.
///
/// The caller decides which records the requester may see. CultMesh preserves
/// those records as raw CultNet documents and does not interpret their schemas.
pub trait CultMeshSnapshotSource<K> {
    fn raw_snapshot(
        &mut self,
        query: &CultMeshSnapshotQuery<K>,
    ) -> Result<Vec<CultNetRawDocumentRecord>>;

    /// The record this source would serve for a received put's `document`.
    ///
    /// The server admits a put only if a snapshot response carrying this record
    /// alone fits its limits, so a source that serves a different shape than it
    /// receives (dropping provenance, or adding its own) overrides this to keep
    /// admission exact. The default serves the record as received. An error
    /// refuses the put as `SnapshotSourceFailed`.
    fn served_record(
        &mut self,
        document: &CultNetRawDocumentRecord,
    ) -> Result<CultNetRawDocumentRecord> {
        Ok(document.clone())
    }
}

impl<K, F> CultMeshSnapshotSource<K> for F
where
    F: FnMut(&CultMeshSnapshotQuery<K>) -> Result<Vec<CultNetRawDocumentRecord>>,
{
    fn raw_snapshot(
        &mut self,
        query: &CultMeshSnapshotQuery<K>,
    ) -> Result<Vec<CultNetRawDocumentRecord>> {
        self(query)
    }
}

/// Trusted local clocks for receipt facts and transport maintenance.
///
/// Receipt time is wall time. Expiry and resend decisions use the monotonic
/// value, so a wall-clock correction cannot resurrect or pin a session.
pub trait CultMeshServerClock {
    fn now_unix_millis(&self) -> u64;
    fn now_monotonic_millis(&self) -> u64;
}

#[derive(Clone, Debug)]
pub struct CultMeshSystemClock {
    monotonic_origin: Instant,
}

impl Default for CultMeshSystemClock {
    fn default() -> Self {
        Self {
            monotonic_origin: Instant::now(),
        }
    }
}

impl CultMeshServerClock for CultMeshSystemClock {
    fn now_unix_millis(&self) -> u64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis()
            .try_into()
            .unwrap_or(u64::MAX)
    }

    fn now_monotonic_millis(&self) -> u64 {
        self.monotonic_origin
            .elapsed()
            .as_millis()
            .try_into()
            .unwrap_or(u64::MAX)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum CultMeshApplicationOperation {
    DocumentPutRaw,
    DocumentDelete,
    SnapshotRequest,
    /// A schema frame that did not decode as any CultNet message; there is no message id to name.
    Unreadable,
}

/// Why the server refused an application message.
///
/// `Display` gives the operator-facing sentence; match on the variant to act on
/// the cause.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum CultMeshRejectionReason {
    /// The caller's sink refused the document. Carries the sink's error text.
    SinkRefused(String),
    /// The document could never be served: a snapshot response carrying it
    /// alone, as the snapshot source would serve it (`served_record`) and under
    /// the shortest message id CultNet allows, would exceed `max_snapshot_response_bytes`
    /// (or RUDP fragment bounds). It was not offered to the sink.
    DocumentUnservable {
        response_bytes: usize,
        max_snapshot_response_bytes: usize,
        fragment_count: usize,
        max_fragment_count: usize,
    },
    /// The caller's snapshot source failed. Carries its error text.
    SnapshotSourceFailed(String),
    SnapshotTooManyDocuments {
        documents: usize,
        max_snapshot_documents: usize,
    },
    SnapshotResponseTooLarge {
        response_bytes: usize,
        max_snapshot_response_bytes: usize,
    },
    /// A snapshot response could not be encoded. Carries the encoder's error text.
    ResponseEncodingFailed(String),
    /// The server's retained payload budget cannot hold the response.
    PayloadBudgetFull,
    /// The session could not queue the response. Carries the session's error text.
    ResponseQueueFailed(String),
    /// A packet or frame of the response could not be sent to the peer.
    ResponseSendFailed(&'static str),
    /// The server has no delete path, so every delete is refused. Nothing reached the sink.
    DeleteNotSupported,
    /// A schema frame did not decode as a CultNet message. Carries the decoder's error text.
    MessageUnreadable(String),
    /// A receipt-capable session sent a message id it already used for a write with other content
    /// (write-receipt.md, rule 5). Nothing reached the sink; the first write's state is unchanged.
    MessageIdReused,
    /// A receipt-capable session already remembers `MAX_REMEMBERED_WRITES_PER_SESSION` writes and takes no new
    /// id. Nothing reached the sink.
    WriteLimitReached,
    /// A receipt-capable session sent a message id over `MAX_MESSAGE_ID_BYTES`. Nothing was remembered.
    MessageIdTooLong,
    /// A receipt-capable session sent a write on an unreliable channel, where no answer could be owed once.
    ChannelNotReliable,
    /// A receipt-capable session's put or delete has a null or missing `document`.
    DocumentMissing,
    /// A receipt-capable session's put or delete has a null or missing `schemaId`.
    SchemaIdMissing,
    /// A put's `storedAt` is not a stamp (`cultcache_rs::is_stored_at_stamp`). It is judged after the sink's
    /// authorization and before the document is measured or the sink commits it: nothing is minted or stored.
    StoredAtNotStamp,
}

impl std::fmt::Display for CultMeshRejectionReason {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::SinkRefused(error) | Self::SnapshotSourceFailed(error) => f.write_str(error),
            Self::DeleteNotSupported => f.write_str("the server does not take deletes"),
            Self::MessageUnreadable(error) => write!(f, "message could not be read: {error}"),
            Self::MessageIdReused => f.write_str("the message id was already used for different content"),
            Self::WriteLimitReached => f.write_str("the session remembers as many writes as it will"),
            Self::MessageIdTooLong => f.write_str("the message id is longer than 256 bytes"),
            Self::ChannelNotReliable => {
                f.write_str("a receipt session's write arrived on an unreliable channel")
            }
            Self::DocumentMissing => f.write_str("the write has no document"),
            Self::SchemaIdMissing => f.write_str("the write has no schemaId"),
            Self::StoredAtNotStamp => f.write_str("the document's storedAt is not a stamp"),
            Self::DocumentUnservable {
                response_bytes,
                max_snapshot_response_bytes,
                fragment_count,
                max_fragment_count,
            } => write!(
                f,
                "document can never be served: its snapshot response is {response_bytes} bytes in {fragment_count} fragments; limits are {max_snapshot_response_bytes} bytes and {max_fragment_count} fragments"
            ),
            Self::SnapshotTooManyDocuments {
                documents,
                max_snapshot_documents,
            } => write!(
                f,
                "snapshot returned {documents} documents; limit is {max_snapshot_documents}"
            ),
            Self::SnapshotResponseTooLarge {
                response_bytes,
                max_snapshot_response_bytes,
            } => write!(
                f,
                "snapshot response is {response_bytes} bytes; limit is {max_snapshot_response_bytes}"
            ),
            Self::ResponseEncodingFailed(error) => {
                write!(f, "snapshot response could not be encoded: {error}")
            }
            Self::PayloadBudgetFull => f.write_str("retained payload budget is full"),
            Self::ResponseQueueFailed(error) => {
                write!(f, "snapshot response could not be queued: {error}")
            }
            Self::ResponseSendFailed(code) => {
                write!(f, "snapshot response could not be sent: {code}")
            }
        }
    }
}

/// The texts a refused peer is sent, one per rejection variant. They are fixed:
/// a sink's or source's error text can quote what a peer sent, so it stays with
/// the caller that receives the rejection and never reaches the wire.
pub(crate) const REFUSAL_TEXTS: [&str; 18] = [
    "the catalog refused the document",
    "the document can never be served",
    "the snapshot source failed",
    "the snapshot has too many documents",
    "the snapshot response is too large",
    "the snapshot response could not be encoded",
    "the retained payload budget is full",
    "the snapshot response could not be queued",
    "the snapshot response could not be sent",
    "the server does not take deletes",
    "the message could not be read",
    "the message id was already used for different content",
    "the session's remembered-write limit is full",
    "messageId exceeds 256 bytes",
    "receipt sessions require the reliable channel",
    "document is required",
    "schemaId is required",
    "document must carry a storedAt stamp",
];

impl CultMeshRejectionReason {
    /// The fixed text the refused peer is sent for this variant.
    pub(crate) fn refusal_text(&self) -> &'static str {
        REFUSAL_TEXTS[usize::from(self.refusal_index())]
    }

    /// The reason a remembered refusal replays as. Its payload (a sink's text, a size) is not remembered: the
    /// peer is only ever sent the variant's fixed text, and the caller's rejection is reported once, at first sight.
    pub(crate) fn from_refusal_index(index: u8) -> Self {
        match index {
            0 => Self::SinkRefused(String::new()),
            1 => Self::DocumentUnservable {
                response_bytes: 0,
                max_snapshot_response_bytes: 0,
                fragment_count: 0,
                max_fragment_count: 0,
            },
            2 => Self::SnapshotSourceFailed(String::new()),
            3 => Self::SnapshotTooManyDocuments {
                documents: 0,
                max_snapshot_documents: 0,
            },
            4 => Self::SnapshotResponseTooLarge {
                response_bytes: 0,
                max_snapshot_response_bytes: 0,
            },
            5 => Self::ResponseEncodingFailed(String::new()),
            6 => Self::PayloadBudgetFull,
            7 => Self::ResponseQueueFailed(String::new()),
            8 => Self::ResponseSendFailed(""),
            9 => Self::DeleteNotSupported,
            10 => Self::MessageUnreadable(String::new()),
            11 => Self::MessageIdReused,
            12 => Self::WriteLimitReached,
            13 => Self::MessageIdTooLong,
            14 => Self::ChannelNotReliable,
            15 => Self::DocumentMissing,
            16 => Self::SchemaIdMissing,
            _ => Self::StoredAtNotStamp,
        }
    }

    pub(crate) fn refusal_index(&self) -> u8 {
        match self {
            Self::SinkRefused(_) => 0,
            Self::DocumentUnservable { .. } => 1,
            Self::SnapshotSourceFailed(_) => 2,
            Self::SnapshotTooManyDocuments { .. } => 3,
            Self::SnapshotResponseTooLarge { .. } => 4,
            Self::ResponseEncodingFailed(_) => 5,
            Self::PayloadBudgetFull => 6,
            Self::ResponseQueueFailed(_) => 7,
            Self::ResponseSendFailed(_) => 8,
            Self::DeleteNotSupported => 9,
            Self::MessageUnreadable(_) => 10,
            Self::MessageIdReused => 11,
            Self::WriteLimitReached => 12,
            Self::MessageIdTooLong => 13,
            Self::ChannelNotReliable => 14,
            Self::DocumentMissing => 15,
            Self::SchemaIdMissing => 16,
            Self::StoredAtNotStamp => 17,
        }
    }
}

/// The typed `write_not_authorized` refusal for a put whose record is `record_key`, as C#
/// `CultNetErrorMessage.ForRemoteWriteRefused` builds it: code, and `details` naming the record.
pub(crate) fn write_refused_message(record_key: &str, reason: &str) -> CultNetMessage {
    CultNetMessage::Error {
        error: format!("write_not_authorized: {reason}"),
        code: Some(CultNetErrorCode::WriteNotAuthorized),
        details: Some(CultNetErrorDetails {
            field: Some("recordKey".into()),
            value: Some(record_key.into()),
            as_of: None,
            current: None,
        }),
    }
}

/// The typed `message_invalid` refusal naming the request `field` at fault, as C#
/// `CultNetErrorMessage.ForMessageInvalid` builds it.
pub(crate) fn message_invalid_message(field: &str, reason: &str) -> CultNetMessage {
    CultNetMessage::Error {
        error: format!("message_invalid: {reason}"),
        code: Some(CultNetErrorCode::MessageInvalid),
        details: Some(CultNetErrorDetails {
            field: Some(field.into()),
            value: None,
            as_of: None,
            current: None,
        }),
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultMeshApplicationRejection<K> {
    pub session: K,
    pub operation: CultMeshApplicationOperation,
    pub message_id: String,
    /// The record a rejected put or delete concerned; `None` for a snapshot request or an unreadable frame.
    /// A sink or delete refusal names it to the peer.
    pub record_key: Option<String>,
    pub reason: CultMeshRejectionReason,
}

impl<K> CultMeshApplicationRejection<K> {
    /// What the refused peer is sent: a refused put or delete is a typed `write_not_authorized` naming
    /// the record, an unreadable frame a typed `message_invalid` naming `message`; every other rejection
    /// is the variant's fixed text, untyped. None carries the sink's, source's or decoder's own text.
    ///
    /// A receipt-capable session is sent `cultnet.error.v1` naming the refused message's id; any other
    /// session the v0 error it has always been sent.
    pub(crate) fn refusal_message(&self, receipts: bool) -> CultNetMessage {
        let refusal = self.v0_refusal_message();
        match refusal {
            CultNetMessage::Error {
                error,
                code,
                details,
            } if receipts => CultNetMessage::ErrorV1 {
                error,
                code,
                details,
                message_id: Some(self.message_id.clone()).filter(|id| !id.is_empty()),
            },
            other => other,
        }
    }

    pub(crate) fn v0_refusal_message(&self) -> CultNetMessage {
        let text = self.reason.refusal_text();
        match (&self.reason, &self.record_key) {
            (
                CultMeshRejectionReason::SinkRefused(_)
                | CultMeshRejectionReason::DeleteNotSupported,
                Some(record_key),
            ) => write_refused_message(record_key, text),
            (CultMeshRejectionReason::MessageUnreadable(_), _) => {
                message_invalid_message("message", text)
            }
            (CultMeshRejectionReason::MessageIdReused, _) => {
                message_invalid_message("messageId", text)
            }
            (CultMeshRejectionReason::MessageIdTooLong, _) => {
                message_invalid_message("messageId", text)
            }
            (CultMeshRejectionReason::DocumentMissing, _) => {
                message_invalid_message("document", text)
            }
            (CultMeshRejectionReason::SchemaIdMissing, _) => {
                message_invalid_message("schemaId", text)
            }
            (CultMeshRejectionReason::StoredAtNotStamp, _) => {
                message_invalid_message("document", text)
            }
            (CultMeshRejectionReason::ChannelNotReliable, _) => {
                message_invalid_message("channel", text)
            }
            (CultMeshRejectionReason::WriteLimitReached, _) => CultNetMessage::Error {
                error: format!("limit_reached: {text}"),
                code: Some(CultNetErrorCode::LimitReached),
                details: Some(CultNetErrorDetails::default()),
            },
            _ => CultNetMessage::Error {
                error: text.into(),
                code: None,
                details: None,
            },
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum CultMeshPollOutcome<K> {
    Idle,
    Handled,
    ApplicationRejected(CultMeshApplicationRejection<K>),
}

pub(crate) fn write_rejection<K>(
    session: K,
    operation: CultMeshApplicationOperation,
    message_id: &str,
    record_key: &str,
    reason: CultMeshRejectionReason,
) -> CultMeshApplicationRejection<K> {
    CultMeshApplicationRejection {
        session,
        operation,
        message_id: message_id.to_owned(),
        record_key: Some(record_key.to_owned()),
        reason,
    }
}

/// What the server remembers of a write it answered: digests only, so an entry costs
/// `REMEMBERED_ENTRY_BYTES` whatever the id or payload size. The answer's body is rebuilt from the resend,
/// whose content hash has been checked equal to the original's.
#[derive(Clone, Copy)]
pub(crate) struct RememberedWrite {
    pub(crate) content_hash: [u8; 32],
    pub(crate) answer: StoredAnswer,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum StoredAnswer {
    Admitted,
    /// A refusal, by its `REFUSAL_TEXTS` index (`CultMeshRejectionReason::refusal_index`).
    Refused(u8),
}

/// Server-wide budget tracking remembered writes across all live sessions.
#[derive(Clone, Copy, Debug)]
pub(crate) struct RememberedWriteBudget {
    pub(crate) remembered_writes: usize,
    pub(crate) max_remembered_write_bytes: usize,
}

impl RememberedWriteBudget {
    pub(crate) fn new(max_remembered_write_bytes: usize) -> Self {
        Self {
            remembered_writes: 0,
            max_remembered_write_bytes,
        }
    }

    pub(crate) fn is_full(&self) -> bool {
        self.remembered_writes
            .checked_add(1)
            .and_then(|entries| entries.checked_mul(REMEMBERED_ENTRY_BYTES))
            .is_none_or(|bytes| bytes > self.max_remembered_write_bytes)
    }
}

/// Shared `write-receipt.md` session state: capability negotiation, consecutive refusal tracking,
/// and bounded idempotent write dedupe/replay.
pub(crate) struct SessionWriteTracker {
    pub(crate) undecodable_frames_in_a_row: u32,
    pub(crate) refused_deletes_in_a_row: u32,
    pub(crate) receipts: bool,
    pub(crate) capability_settled: bool,
    pub(crate) answered_writes: HashMap<[u8; 32], RememberedWrite>,
    pub(crate) limit_refusals: HashMap<[u8; 32], [u8; 32]>,
    pub(crate) limit_overflowed: bool,
}

impl SessionWriteTracker {
    pub(crate) fn new() -> Self {
        Self {
            undecodable_frames_in_a_row: 0,
            refused_deletes_in_a_row: 0,
            receipts: false,
            capability_settled: false,
            answered_writes: HashMap::new(),
            limit_refusals: HashMap::new(),
            limit_overflowed: false,
        }
    }

    pub(crate) fn release_budget(&self, budget: &mut RememberedWriteBudget) {
        budget.remembered_writes -= self.answered_writes.len();
    }

    pub(crate) fn settle_capability_from_write(&mut self) {
        self.capability_settled = true;
    }

    pub(crate) fn record_frame_streak(&mut self, is_unreadable: bool, is_delete: bool) -> u32 {
        self.undecodable_frames_in_a_row = if is_unreadable {
            self.undecodable_frames_in_a_row + 1
        } else {
            0
        };
        if is_delete {
            self.refused_deletes_in_a_row += 1;
        } else if !is_unreadable {
            self.refused_deletes_in_a_row = 0;
        }
        if is_unreadable {
            self.undecodable_frames_in_a_row
        } else {
            self.refused_deletes_in_a_row
        }
    }

    /// Processes a client `cultnet.hello.v0` message once per session. Returns `Some(hello)` to
    /// send back when receipt framing is negotiated.
    pub(crate) fn handle_hello(
        &mut self,
        supported_message_versions: &Option<Vec<String>>,
        server_runtime_id: &str,
    ) -> Option<CultNetMessage> {
        if self.capability_settled {
            return None;
        }
        let listed = |version: &str| {
            supported_message_versions
                .iter()
                .flatten()
                .any(|candidate| candidate == version)
        };
        self.capability_settled = true;
        self.receipts = listed(WRITE_ADMITTED_VERSION) && listed(ERROR_V1_VERSION);
        if !self.receipts {
            return None;
        }
        Some(CultNetMessage::Hello {
            runtime_id: server_runtime_id.into(),
            runtime_kind: "cultmesh-rs".into(),
            agent_id: None,
            role: None,
            display_name: None,
            supported_document_types: None,
            supported_mutation_contracts: None,
            supported_message_versions: Some(vec![
                WRITE_ADMITTED_VERSION.into(),
                ERROR_V1_VERSION.into(),
            ]),
            transport_profiles: None,
            supports_schema_catalog: None,
        })
    }

    /// Looks up a write by `id_digest`. `Continue` means a first sighting that fits both bounds.
    /// `Break(Ok(msg))` means a replay answer to send reliably; `Break(Err(rej))` means a refusal
    /// (`MessageIdReused` or `WriteLimitReached`).
    pub(crate) fn check_write_replay_or_limit<K>(
        &mut self,
        budget: &RememberedWriteBudget,
        id_digest: [u8; 32],
        content_hash: [u8; 32],
        admitted: &CultNetMessage,
        rejection: &impl Fn(CultMeshRejectionReason) -> CultMeshApplicationRejection<K>,
    ) -> ControlFlow<std::result::Result<CultNetMessage, CultMeshApplicationRejection<K>>> {
        let prior = self.answered_writes.get(&id_digest).copied().or_else(|| {
            self.limit_refusals.get(&id_digest).map(|&content_hash| RememberedWrite {
                content_hash,
                answer: StoredAnswer::Refused(CultMeshRejectionReason::WriteLimitReached.refusal_index()),
            })
        });
        let session_full = self.answered_writes.len() >= MAX_REMEMBERED_WRITES_PER_SESSION;
        let refusal_room = self.limit_refusals.len() < MAX_REMEMBERED_WRITES_PER_SESSION;
        let overflowed = self.limit_overflowed;
        let budget_full = budget.is_full();
        ControlFlow::Break(match prior {
            Some(remembered) if remembered.content_hash == content_hash => {
                Ok(match remembered.answer {
                    StoredAnswer::Admitted => admitted.clone(),
                    StoredAnswer::Refused(index) => {
                        rejection(CultMeshRejectionReason::from_refusal_index(index))
                            .refusal_message(true)
                    }
                })
            }
            Some(_) => Err(rejection(CultMeshRejectionReason::MessageIdReused)),
            None if session_full || budget_full || overflowed => {
                if refusal_room {
                    self.limit_refusals.insert(id_digest, content_hash);
                } else {
                    self.limit_overflowed = true;
                }
                Err(rejection(CultMeshRejectionReason::WriteLimitReached))
            }
            None => return ControlFlow::Continue(()),
        })
    }

    pub(crate) fn remember(
        &mut self,
        budget: &mut RememberedWriteBudget,
        id_digest: [u8; 32],
        content_hash: [u8; 32],
        answer: StoredAnswer,
    ) {
        if self
            .answered_writes
            .insert(id_digest, RememberedWrite { content_hash, answer })
            .is_none()
        {
            budget.remembered_writes += 1;
        }
    }
}

/// Evaluates whether a put may be committed and commits it via `sink`.
///
/// When `fragment_limit` is `Some((max_fragment_bytes, max_fragment_count))` (RUDP), `fragment_count` is
/// checked against `max_fragment_count`. On QUIC reliable streams (`None`), `fragment_count = 1` and
/// `max_fragment_count = 1`, checking only `max_snapshot_response_bytes`.
pub(crate) fn admit_put<K, S, Q>(
    sink: &mut S,
    snapshot_source: &mut Q,
    receipt: CultMeshRawDocumentReceipt<K>,
    authorize: bool,
    max_snapshot_response_bytes: usize,
    fragment_limit: Option<(usize, usize)>,
) -> std::result::Result<(), CultMeshRejectionReason>
where
    S: CultMeshRawDocumentSink<K>,
    Q: CultMeshSnapshotSource<K>,
{
    let stamped = cultcache_rs::is_stored_at_stamp(&receipt.document.stored_at);
    // The authority speaks first. A legacy session's sink decides at `accept_raw_document`, so it is asked here
    // only when the stamp is bad: an ungranted peer is refused `write_not_authorized`, not told its stamp is wrong.
    if authorize || !stamped {
        if let Err(error) = sink.authorize_raw_document(&receipt) {
            return Err(CultMeshRejectionReason::SinkRefused(format!("{error:#}")));
        }
    }
    // A peer's put is stored under the stamp it carries, so one that is no stamp is refused before anything is
    // measured, minted or handed to the sink.
    if !stamped {
        return Err(CultMeshRejectionReason::StoredAtNotStamp);
    }
    let document = &receipt.document;
    let served = snapshot_source
        .served_record(document)
        .map_err(|error| CultMeshRejectionReason::SnapshotSourceFailed(format!("{error:#}")))?;
    let alone = CultNetMessage::SnapshotResponseRaw {
        message_id: SHORTEST_MESSAGE_ID.into(),
        documents: vec![served],
    };
    let response_bytes = encode_snapshot_response(&alone)
        .map_err(CultMeshRejectionReason::ResponseEncodingFailed)?
        .len();
    let (fragment_count, max_fragment_count) = match fragment_limit {
        Some((max_fragment_bytes, max_fragments)) => {
            (response_bytes.div_ceil(max_fragment_bytes).max(1), max_fragments)
        }
        None => (1, 1),
    };
    if response_bytes > max_snapshot_response_bytes || fragment_count > max_fragment_count {
        return Err(CultMeshRejectionReason::DocumentUnservable {
            response_bytes,
            max_snapshot_response_bytes,
            fragment_count,
            max_fragment_count,
        });
    }
    sink.accept_raw_document(receipt)
        .map_err(|error| CultMeshRejectionReason::SinkRefused(format!("{error:#}")))
}

/// Evaluates a `SnapshotRequest` against `snapshot_source` and encodes the response payload.
pub(crate) fn build_snapshot_response<K: Clone, Q: CultMeshSnapshotSource<K>>(
    snapshot_source: &mut Q,
    query: &CultMeshSnapshotQuery<K>,
    max_snapshot_documents: usize,
    max_snapshot_response_bytes: usize,
) -> std::result::Result<Vec<u8>, CultMeshApplicationRejection<K>> {
    let documents = snapshot_source.raw_snapshot(query).map_err(|error| {
        CultMeshApplicationRejection {
            session: query.session.clone(),
            operation: CultMeshApplicationOperation::SnapshotRequest,
            message_id: query.message_id.clone(),
            record_key: None,
            reason: CultMeshRejectionReason::SnapshotSourceFailed(format!("{error:#}")),
        }
    })?;
    if documents.len() > max_snapshot_documents {
        return Err(CultMeshApplicationRejection {
            session: query.session.clone(),
            operation: CultMeshApplicationOperation::SnapshotRequest,
            message_id: query.message_id.clone(),
            record_key: None,
            reason: CultMeshRejectionReason::SnapshotTooManyDocuments {
                documents: documents.len(),
                max_snapshot_documents,
            },
        });
    }
    let response = CultNetMessage::SnapshotResponseRaw {
        message_id: query.message_id.clone(),
        documents,
    };
    let payload = encode_snapshot_response(&response).map_err(|error| {
        CultMeshApplicationRejection {
            session: query.session.clone(),
            operation: CultMeshApplicationOperation::SnapshotRequest,
            message_id: query.message_id.clone(),
            record_key: None,
            reason: CultMeshRejectionReason::ResponseEncodingFailed(error),
        }
    })?;
    if payload.len() > max_snapshot_response_bytes {
        return Err(CultMeshApplicationRejection {
            session: query.session.clone(),
            operation: CultMeshApplicationOperation::SnapshotRequest,
            message_id: query.message_id.clone(),
            record_key: None,
            reason: CultMeshRejectionReason::SnapshotResponseTooLarge {
                response_bytes: payload.len(),
                max_snapshot_response_bytes,
            },
        });
    }
    Ok(payload)
}

/// Decodes an unreadable schema frame rejection, inspecting missing required fields for receipt sessions.
pub(crate) fn rejection_for_unreadable<K>(
    session: K,
    payload: &[u8],
    error: anyhow::Error,
    receipt_session: bool,
) -> CultMeshApplicationRejection<K> {
    let missing = if receipt_session {
        missing_required_write_field(payload)
    } else {
        None
    };
    CultMeshApplicationRejection {
        session,
        operation: match missing {
            Some(("put", _)) => CultMeshApplicationOperation::DocumentPutRaw,
            Some(_) => CultMeshApplicationOperation::DocumentDelete,
            None => CultMeshApplicationOperation::Unreadable,
        },
        message_id: readable_message_id(payload).unwrap_or_default(),
        record_key: None,
        reason: match missing {
            Some((_, "document")) => CultMeshRejectionReason::DocumentMissing,
            Some(_) => CultMeshRejectionReason::SchemaIdMissing,
            None => CultMeshRejectionReason::MessageUnreadable(format!("{error:#}")),
        },
    }
}

/// Computes content hash for a `put` or `delete`, wrapping encoding errors as `CultMeshApplicationRejection`.
pub(crate) fn checked_write_content_hash<K: Clone>(
    operation: &str,
    schema_id: &str,
    record_key: &str,
    payload: Option<&[u8]>,
    rejection: &impl Fn(CultMeshRejectionReason) -> CultMeshApplicationRejection<K>,
) -> std::result::Result<[u8; 32], CultMeshApplicationRejection<K>> {
    write_content_hash(operation, schema_id, record_key, payload)
        .map_err(|error| rejection(CultMeshRejectionReason::ResponseEncodingFailed(format!("{error:#}"))))
}

/// The one encoder for a snapshot response, shared by the snapshot path and by
/// put admission so the size a put is judged by is the size it would be served at.
pub(crate) fn encode_snapshot_response(response: &CultNetMessage) -> std::result::Result<Vec<u8>, String> {
    encode_cultnet_message_to_vec(response, CultNetWireContract::CultNetSchemaV0)
        .map_err(|error| format!("{error:#}"))
}

pub(crate) fn decode_unreliable_write_rejection<K>(
    session: K,
    payload: &[u8],
) -> Option<CultMeshApplicationRejection<K>> {
    let message =
        cultnet_rs::decode_cultnet_message_from_slice(payload, CultNetWireContract::CultNetSchemaV0)
            .ok()?;
    let (operation, message_id, record_key) = match message {
        CultNetMessage::DocumentPutRaw {
            message_id,
            document,
        } => (
            CultMeshApplicationOperation::DocumentPutRaw,
            message_id,
            document.record_key,
        ),
        CultNetMessage::DocumentDelete {
            message_id,
            record_key,
            ..
        } => (
            CultMeshApplicationOperation::DocumentDelete,
            message_id,
            record_key,
        ),
        _ => return None,
    };
    Some(write_rejection(
        session,
        operation,
        &message_id,
        &record_key,
        CultMeshRejectionReason::ChannelNotReliable,
    ))
}

pub(crate) fn message_id_hash(message_id: &str) -> [u8; 32] {
    message_id_digest(message_id)
}
