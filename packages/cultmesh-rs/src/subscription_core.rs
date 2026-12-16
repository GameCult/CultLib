//! Shared `cultnet.database_subscribe.v1` subscription pump and client handle parameterized over
//! [`SubscriptionTransport`]. Both `CultMeshRudpSubscriptionClient` and
//! `CultMeshQuicSubscriptionClient` drive this single state machine.

use super::recognised_refusal;
use anyhow::{Result, anyhow};
use cultnet_rs::{
    CultNetMessage, CultNetSchemaDescriptor, CultNetSchemaMember, CultNetTransportFrame,
    CultNetWireContract, DatabaseChangeKind, Selection, SelectionDocumentRecord,
    SubscriptionAssembler, SubscriptionEvent, decode_cultnet_message_from_slice,
    encode_cultnet_message_to_vec,
};
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fmt;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender, TryRecvError};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

/// Why a record arrived without its member rows.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum NoMembersReason {
    /// The record names no `schemaContentHash`, so no rows can be keyed for it.
    RecordNamesNoHash,
    /// The catalog answered without a descriptor for the record's schema id.
    NotInCatalog,
    /// The descriptor carries no member rows: a peer that predates `includeMembers`, or a schema with none.
    MembersAbsent,
    /// The catalog serves rows for another content hash than the record names.
    ContentHashDiffers { served: String },
    /// The peer refused the catalog request (the text only when it is a recognised refusal).
    CatalogRefused { detail: String },
    /// No answer came within `catalog_timeout`.
    CatalogTimedOut,
    /// The session ended while the record waited for its rows.
    SessionEnded,
}

impl fmt::Display for NoMembersReason {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::RecordNamesNoHash => f.write_str("the record names no schema content hash"),
            Self::NotInCatalog => {
                f.write_str("the peer's schema catalog has no descriptor for the record's schema")
            }
            Self::MembersAbsent => f.write_str("the peer's schema descriptor carries no member rows"),
            Self::ContentHashDiffers { served } => {
                write!(
                    f,
                    "the peer serves member rows for content hash '{served}', not the record's"
                )
            }
            Self::CatalogRefused { detail } => {
                write!(f, "the peer refused the schema catalog request{detail}")
            }
            Self::CatalogTimedOut => {
                f.write_str("the schema catalog request was not answered in time")
            }
            Self::SessionEnded => f.write_str("the session ended before the member rows arrived"),
        }
    }
}

/// The member rows of a record's schema, or the stated reason there are none. A consumer that cannot decode by name
/// refuses on `NoMembers`; it never decodes the payload by position.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum MemberRows {
    Served(Arc<[CultNetSchemaMember]>),
    NoMembers(NoMembersReason),
}

impl MemberRows {
    pub fn rows(&self) -> Option<&[CultNetSchemaMember]> {
        match self {
            Self::Served(rows) => Some(rows),
            Self::NoMembers(_) => None,
        }
    }
}

/// A delivered record with the member rows of its schema.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RecordWithRows {
    pub document: SelectionDocumentRecord,
    pub members: MemberRows,
}

/// One change of a commit. `record` is `None` for a removal, which has no document.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RowChange {
    pub kind: DatabaseChangeKind,
    pub record_key: String,
    pub schema_id: String,
    pub record: Option<RecordWithRows>,
}

/// What a subscription client delivers: the assembler's events with each record joined to its rows, and the end of
/// the session.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum CultMeshSubscriptionEvent {
    /// The answer to a subscribe.
    Snapshot {
        subscription_id: String,
        documents: Vec<RecordWithRows>,
    },
    /// One change, or every change of one commit in arrival order; a partial commit is never delivered.
    Commit {
        subscription_id: String,
        changes: Vec<RowChange>,
    },
    /// The connection's replica no longer matches its source. Nothing more is delivered until `resubscribe_all`.
    Faulted { reason: String },
    /// The session ended or failed. Delivered once; nothing follows until `resubscribe_all` reconnects.
    Disconnected { reason: String },
}

pub(crate) trait SubscriptionTransport: Send + 'static {
    type Receipt: Send + 'static;

    fn poll_resends(&mut self) -> Result<()>;
    fn receive_once(&mut self) -> Result<Option<CultNetTransportFrame>>;
    fn disconnect_reason(&self) -> Option<&[u8]>;
    fn send_keepalive(&mut self) -> Result<()>;
    fn check_idle_timeout(&mut self, timeout: Duration) -> Option<String>;
    fn send_reliable_schema(&mut self, payload: Vec<u8>) -> Result<Self::Receipt>;
    fn check_receipts(&mut self, receipts: &mut Vec<Self::Receipt>) -> Option<String>;
    fn disconnect(&mut self, reason: Vec<u8>) -> Result<()>;
}

pub(crate) struct SubscriptionPumpConfig {
    pub(crate) runtime_id: String,
    pub(crate) poll_interval: Duration,
    pub(crate) keepalive_interval: Duration,
    pub(crate) idle_timeout: Duration,
    pub(crate) max_undrained: usize,
    pub(crate) catalog_timeout: Duration,
}

pub(crate) struct SubscriptionClientCore {
    commands: Sender<Command>,
    events: Mutex<Receiver<(CultMeshSubscriptionEvent, usize)>>,
    undrained: Arc<AtomicUsize>,
    #[cfg(feature = "test-hooks")]
    pump_alive: std::sync::Weak<()>,
    closing: Arc<AtomicBool>,
    pump: Option<JoinHandle<bool>>,
}

impl SubscriptionClientCore {
    pub(crate) fn start<T: SubscriptionTransport>(
        config: SubscriptionPumpConfig,
        initial_session: T,
        opener: Box<dyn Fn(&dyn Fn() -> bool) -> Result<T> + Send>,
        wake: Option<Arc<dyn Fn() + Send + Sync>>,
        thread_name: &str,
    ) -> Result<Self> {
        let closing = Arc::new(AtomicBool::new(false));
        let (commands, command_rx) = mpsc::channel();
        let (event_tx, events) = mpsc::channel();
        let undrained = Arc::new(AtomicUsize::new(0));
        #[cfg(feature = "test-hooks")]
        let alive = Arc::new(());
        #[cfg(feature = "test-hooks")]
        let pump_alive = Arc::downgrade(&alive);
        let pump = SubscriptionPumpCore {
            closing: closing.clone(),
            config,
            session: Some(initial_session),
            opener,
            assembler: SubscriptionAssembler::new(),
            rows: BTreeMap::new(),
            pending: VecDeque::new(),
            pending_weight: 0,
            awaiting: Vec::new(),
            backoff: BTreeMap::new(),
            #[cfg(feature = "test-hooks")]
            _alive: alive,
            subscriptions: BTreeMap::new(),
            receipts: Vec::new(),
            epoch: super::fresh_rudp_connection_epoch(),
            last_ping: Instant::now(),
            sent: 0,
            commands: command_rx,
            events: event_tx,
            undrained: undrained.clone(),
            wake,
        };
        let pump = thread::Builder::new()
            .name(thread_name.into())
            .spawn(move || pump.run())?;
        Ok(Self {
            commands,
            events: Mutex::new(events),
            undrained,
            #[cfg(feature = "test-hooks")]
            pump_alive,
            closing,
            pump: Some(pump),
        })
    }

    #[cfg(feature = "test-hooks")]
    pub(crate) fn pump_liveness(&self) -> std::sync::Weak<()> {
        self.pump_alive.clone()
    }

    #[cfg(feature = "test-hooks")]
    pub(crate) fn undrained_weight(&self) -> usize {
        self.undrained.load(Ordering::SeqCst)
    }

    pub(crate) fn subscribe(&self, subscription_id: String, selection: Selection) -> Result<()> {
        self.send(Command::Subscribe(subscription_id, selection))
    }

    pub(crate) fn unsubscribe(&self, subscription_id: String) -> Result<()> {
        self.send(Command::Unsubscribe(subscription_id))
    }

    pub(crate) fn resubscribe_all(&self) -> Result<()> {
        self.send(Command::Resubscribe)
    }

    pub(crate) fn try_drain(&self) -> Vec<CultMeshSubscriptionEvent> {
        let events = self
            .events
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let (drained, weights): (Vec<_>, Vec<usize>) = events.try_iter().unzip();
        self.undrained
            .fetch_sub(weights.iter().sum(), Ordering::SeqCst);
        drained
    }

    pub(crate) fn close(mut self) -> bool {
        self.closing.store(true, Ordering::SeqCst);
        let _ = self.commands.send(Command::Close { wait: true });
        self.pump
            .take()
            .is_some_and(|pump| pump.join().unwrap_or(false))
    }

    fn send(&self, command: Command) -> Result<()> {
        self.commands
            .send(command)
            .map_err(|_| anyhow!("the subscription pump has stopped"))
    }
}

impl Drop for SubscriptionClientCore {
    fn drop(&mut self) {
        self.closing.store(true, Ordering::SeqCst);
        let _ = self.commands.send(Command::Close { wait: false });
        if let Some(pump) = self.pump.take() {
            if pump.thread().id() != thread::current().id() {
                let _ = pump.join();
            }
        }
    }
}

fn event_weight(event: &SubscriptionEvent) -> usize {
    match event {
        SubscriptionEvent::Snapshot { documents, .. } => documents.len().max(1),
        SubscriptionEvent::Commit { changes, .. } => changes.len().max(1),
        SubscriptionEvent::Faulted { .. } => 1,
    }
}

fn documents_of(event: &SubscriptionEvent) -> Vec<&SelectionDocumentRecord> {
    match event {
        SubscriptionEvent::Snapshot { documents, .. } => documents.iter().collect(),
        SubscriptionEvent::Commit { changes, .. } => {
            changes.iter().filter_map(|change| change.document.as_ref()).collect()
        }
        SubscriptionEvent::Faulted { .. } => Vec::new(),
    }
}

fn subscription_of(event: &SubscriptionEvent) -> Option<&str> {
    match event {
        SubscriptionEvent::Snapshot {
            subscription_id, ..
        }
        | SubscriptionEvent::Commit {
            subscription_id, ..
        } => Some(subscription_id),
        SubscriptionEvent::Faulted { .. } => None,
    }
}

type SchemaKey = (String, String);

struct Awaiting {
    message_id: String,
    keys: BTreeSet<SchemaKey>,
    sent: Instant,
}

enum Command {
    Subscribe(String, Selection),
    Unsubscribe(String),
    Resubscribe,
    Close { wait: bool },
}

const FRAMES_PER_PASS: usize = 64;
const REASON_CHARS: usize = 200;
const CLOSE_ACK_WAIT: Duration = Duration::from_millis(500);

struct SubscriptionPumpCore<T: SubscriptionTransport> {
    closing: Arc<AtomicBool>,
    config: SubscriptionPumpConfig,
    session: Option<T>,
    opener: Box<dyn Fn(&dyn Fn() -> bool) -> Result<T> + Send>,
    assembler: SubscriptionAssembler,
    rows: BTreeMap<SchemaKey, Result<Arc<[CultNetSchemaMember]>, NoMembersReason>>,
    pending: VecDeque<SubscriptionEvent>,
    pending_weight: usize,
    awaiting: Vec<Awaiting>,
    backoff: BTreeMap<SchemaKey, Instant>,
    #[cfg(feature = "test-hooks")]
    _alive: Arc<()>,
    subscriptions: BTreeMap<String, Selection>,
    receipts: Vec<T::Receipt>,
    epoch: u32,
    last_ping: Instant,
    sent: u64,
    commands: Receiver<Command>,
    events: Sender<(CultMeshSubscriptionEvent, usize)>,
    undrained: Arc<AtomicUsize>,
    wake: Option<Arc<dyn Fn() + Send + Sync>>,
}

impl<T: SubscriptionTransport> SubscriptionPumpCore<T> {
    fn run(mut self) -> bool {
        loop {
            let command = if self.session.is_some() {
                match self.commands.try_recv() {
                    Ok(command) => Some(command),
                    Err(TryRecvError::Empty) => None,
                    Err(TryRecvError::Disconnected) => Some(Command::Close { wait: false }),
                }
            } else {
                match self.commands.recv_timeout(Duration::from_secs(3600)) {
                    Ok(command) => Some(command),
                    Err(RecvTimeoutError::Timeout) => None,
                    Err(RecvTimeoutError::Disconnected) => Some(Command::Close { wait: false }),
                }
            };
            match command {
                Some(Command::Close { wait }) => {
                    let acknowledged = self.close(wait);
                    self.notify();
                    return acknowledged;
                }
                Some(command) => self.apply(command),
                None => self.service(),
            }
        }
    }

    fn apply(&mut self, command: Command) {
        match command {
            Command::Subscribe(id, selection) => {
                if self.subscriptions.insert(id.clone(), selection).is_some() {
                    self.assembler.end(&id);
                    self.drop_pending(&id);
                }
                self.begin(&id);
            }
            Command::Unsubscribe(id) => {
                self.subscriptions.remove(&id);
                self.assembler.end(&id);
                self.drop_pending(&id);
                let message = CultNetMessage::DatabaseUnsubscribe {
                    message_id: self.next_message_id(),
                    subscription_id: id,
                };
                self.transmit(&message);
            }
            Command::Resubscribe => self.resubscribe(),
            Command::Close { .. } => unreachable!("handled by the loop"),
        }
    }

    fn begin(&mut self, id: &str) {
        let Some(selection) = self.subscriptions.get(id).cloned() else {
            return;
        };
        if self.session.is_none() {
            return;
        }
        let message_id = self.next_message_id();
        if self.assembler.begin(id, &message_id).is_err() {
            return;
        }
        let message = CultNetMessage::DatabaseSubscribeV1 {
            message_id,
            subscription_id: id.to_owned(),
            selection,
            include_snapshot: true,
            consumer_runtime_id: Some(self.config.runtime_id.clone()),
            body_ids: None,
            supported_body_transports: None,
        };
        self.transmit(&message);
    }

    fn resubscribe(&mut self) {
        let idle = self.config.idle_timeout;
        if self
            .session
            .as_mut()
            .is_some_and(|session| session.check_idle_timeout(idle).is_some())
        {
            self.session = None;
        }
        if self.session.is_none() {
            match (self.opener)(&|| self.closing.load(Ordering::SeqCst)) {
                Ok(session) => {
                    self.session = Some(session);
                    self.last_ping = Instant::now();
                }
                Err(error) => {
                    let reason = format!("reconnect failed: {error}");
                    return self.push(CultMeshSubscriptionEvent::Disconnected { reason }, 1);
                }
            }
        }
        self.assembler.reset();
        self.receipts.clear();
        self.pending.clear();
        self.pending_weight = 0;
        self.awaiting.clear();
        self.backoff.clear();
        self.rows.retain(|_, rows| rows.is_ok());
        let ids: Vec<_> = self.subscriptions.keys().cloned().collect();
        for id in ids {
            self.begin(&id);
        }
    }

    fn service(&mut self) {
        let Some(session) = self.session.as_mut() else {
            return;
        };
        let mut frames = Vec::new();
        let mut failure = None;
        if let Err(error) = session.poll_resends() {
            failure = Some(error.to_string());
        }
        while failure.is_none() && frames.len() < FRAMES_PER_PASS {
            match session.receive_once() {
                Ok(Some(frame)) => frames.push(frame),
                Ok(None) => break,
                Err(error) => failure = Some(error.to_string()),
            }
        }
        if failure.is_none() {
            failure = session.disconnect_reason().map(goodbye_text);
        }
        if failure.is_none() && self.last_ping.elapsed() >= self.config.keepalive_interval {
            self.last_ping = Instant::now();
            if let Err(error) = session.send_keepalive() {
                failure = Some(error.to_string());
            }
        }
        if failure.is_none() {
            failure = session.check_idle_timeout(self.config.idle_timeout);
        }
        for frame in frames {
            if frame.channel_id == "schema" {
                self.receive(&frame.payload);
            }
        }
        if failure.is_none() {
            failure = self.invalidated();
        }
        if failure.is_none() {
            self.expire_requests();
        }
        if let Some(reason) = failure {
            self.disconnected(reason);
        }
    }

    fn receive(&mut self, payload: &[u8]) {
        let Ok(message) =
            decode_cultnet_message_from_slice(payload, CultNetWireContract::CultNetSchemaV0)
        else {
            return;
        };
        let events = match message {
            CultNetMessage::SchemaCatalogResponse {
                message_id,
                schemas,
            } => {
                self.catalog_answered(&message_id, schemas);
                return;
            }
            CultNetMessage::ErrorV1 {
                error,
                message_id: Some(id),
                ..
            } if self.awaiting.iter().any(|a| a.message_id == id) => {
                let detail = recognised_refusal(&error);
                return self.catalog_refused(&id, detail);
            }
            CultNetMessage::Error { error, .. } => {
                self.assembler.refused(None, &recognised_refusal(&error))
            }
            CultNetMessage::ErrorV1 {
                error, message_id, ..
            } => self
                .assembler
                .refused(message_id.as_deref(), &recognised_refusal(&error)),
            other => self.assembler.accept(other),
        };
        for event in events {
            self.admit(event);
        }
        self.release();
    }

    fn admit(&mut self, event: SubscriptionEvent) {
        let weight = event_weight(&event);
        let fault = matches!(event, SubscriptionEvent::Faulted { .. });
        let held = self
            .undrained
            .load(Ordering::SeqCst)
            .saturating_add(self.pending_weight);
        if !fault && held.saturating_add(weight) > self.config.max_undrained {
            let reason = format!(
                "the consumer left more than {} documents and changes undrained; drain, then resubscribe",
                self.config.max_undrained
            );
            self.pending.clear();
            self.pending_weight = 0;
            for fault in self.assembler.latch_fault(reason) {
                self.pending_weight += event_weight(&fault);
                self.pending.push_back(fault);
            }
            return;
        }
        self.pending_weight += weight;
        self.pending.push_back(event);
    }

    fn release(&mut self) {
        let lacking: BTreeSet<SchemaKey> = self
            .pending
            .iter()
            .flat_map(documents_of)
            .filter_map(|d| self.lookup(d).err())
            .collect();
        let unasked: BTreeSet<SchemaKey> = lacking
            .into_iter()
            .filter(|key| !self.awaiting.iter().any(|a| a.keys.contains(key)))
            .collect();
        if !unasked.is_empty() {
            self.request_catalog(unasked);
        }
        while let Some(front) = self.pending.front() {
            if documents_of(front).into_iter().any(|d| self.lookup(d).is_err()) {
                return;
            }
            let event = self.pending.pop_front().expect("front was just read");
            self.pending_weight -= event_weight(&event);
            self.deliver(event, &NoMembersReason::SessionEnded);
        }
    }

    fn lookup(&self, document: &SelectionDocumentRecord) -> Result<MemberRows, SchemaKey> {
        let Some(hash) = &document.schema_content_hash else {
            return Ok(MemberRows::NoMembers(NoMembersReason::RecordNamesNoHash));
        };
        let key = (document.schema_id.clone(), hash.clone());
        match self.rows.get(&key) {
            Some(Ok(rows)) => Ok(MemberRows::Served(rows.clone())),
            Some(Err(reason)) => Ok(MemberRows::NoMembers(reason.clone())),
            None if self.backoff.get(&key).is_some_and(|until| Instant::now() < *until) => {
                Ok(MemberRows::NoMembers(NoMembersReason::CatalogTimedOut))
            }
            None => Err(key),
        }
    }

    fn join(&self, document: SelectionDocumentRecord, unknown: &NoMembersReason) -> RecordWithRows {
        let members = self
            .lookup(&document)
            .unwrap_or_else(|_| MemberRows::NoMembers(unknown.clone()));
        RecordWithRows { document, members }
    }

    fn deliver(&mut self, event: SubscriptionEvent, unknown: &NoMembersReason) {
        let weight = event_weight(&event);
        let event = match event {
            SubscriptionEvent::Snapshot {
                subscription_id,
                documents,
            } => CultMeshSubscriptionEvent::Snapshot {
                subscription_id,
                documents: documents
                    .into_iter()
                    .map(|document| self.join(document, unknown))
                    .collect(),
            },
            SubscriptionEvent::Commit {
                subscription_id,
                changes,
            } => CultMeshSubscriptionEvent::Commit {
                subscription_id,
                changes: changes
                    .into_iter()
                    .map(|change| RowChange {
                        kind: change.kind,
                        record_key: change.record_key,
                        schema_id: change.schema_id,
                        record: change.document.map(|document| self.join(document, unknown)),
                    })
                    .collect(),
            },
            SubscriptionEvent::Faulted { reason } => CultMeshSubscriptionEvent::Faulted { reason },
        };
        self.push(event, weight);
    }

    fn request_catalog(&mut self, keys: BTreeSet<SchemaKey>) {
        let message_id = self.next_message_id();
        let schema_ids: BTreeSet<String> = keys.iter().map(|(id, _)| id.clone()).collect();
        self.awaiting.push(Awaiting {
            message_id: message_id.clone(),
            keys,
            sent: Instant::now(),
        });
        let message = CultNetMessage::SchemaCatalogRequest {
            message_id,
            include_schema_json: None,
            include_members: Some(true),
            schema_ids: Some(schema_ids.into_iter().collect()),
            kinds: None,
        };
        self.transmit(&message);
    }

    fn catalog_answered(&mut self, message_id: &str, schemas: Vec<CultNetSchemaDescriptor>) {
        let Some(at) = self.awaiting.iter().position(|a| a.message_id == message_id) else {
            return;
        };
        let awaiting = self.awaiting.remove(at);
        for descriptor in &schemas {
            if let Some(members) = descriptor
                .members
                .as_ref()
                .filter(|members| !members.is_empty())
            {
                let key = (descriptor.schema_id.clone(), descriptor.content_hash.clone());
                self.rows.insert(key, Ok(members.as_slice().into()));
            }
        }
        for (id, hash) in awaiting.keys {
            if self.rows.contains_key(&(id.clone(), hash.clone())) {
                continue;
            }
            let reason = match schemas.iter().find(|d| d.schema_id == id) {
                None => NoMembersReason::NotInCatalog,
                Some(d) if d.content_hash != hash => NoMembersReason::ContentHashDiffers {
                    served: d.content_hash.clone(),
                },
                Some(_) => NoMembersReason::MembersAbsent,
            };
            self.rows.insert((id, hash), Err(reason));
        }
        self.release();
    }

    fn catalog_refused(&mut self, message_id: &str, detail: String) {
        let Some(at) = self.awaiting.iter().position(|a| a.message_id == message_id) else {
            return;
        };
        for key in self.awaiting.remove(at).keys {
            self.rows.insert(
                key,
                Err(NoMembersReason::CatalogRefused {
                    detail: detail.clone(),
                }),
            );
        }
        self.release();
    }

    fn expire_requests(&mut self) {
        let timeout = self.config.catalog_timeout;
        let (expired, live): (Vec<_>, Vec<_>) = std::mem::take(&mut self.awaiting)
            .into_iter()
            .partition(|a| a.sent.elapsed() >= timeout);
        self.awaiting = live;
        if expired.is_empty() {
            return;
        }
        let until = Instant::now() + timeout;
        for key in expired.into_iter().flat_map(|a| a.keys) {
            self.backoff.insert(key, until);
        }
        self.release();
    }

    fn drop_pending(&mut self, subscription_id: &str) {
        let before = self.pending.len();
        self.pending
            .retain(|event| subscription_of(event) != Some(subscription_id));
        if self.pending.len() != before {
            self.pending_weight = self.pending.iter().map(event_weight).sum();
        }
    }

    fn push(&self, event: CultMeshSubscriptionEvent, weight: usize) {
        self.undrained.fetch_add(weight, Ordering::SeqCst);
        let _ = self.events.send((event, weight));
        self.notify();
    }

    fn notify(&self) {
        if let Some(wake) = &self.wake {
            if let Err(payload) = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| wake())) {
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(move || {
                    drop(payload)
                }));
            }
        }
    }

    fn next_message_id(&mut self) -> String {
        self.sent += 1;
        format!("{}-{:08x}-{}", self.config.runtime_id, self.epoch, self.sent)
    }

    fn transmit(&mut self, message: &CultNetMessage) {
        let Some(session) = self.session.as_mut() else {
            return;
        };
        let result = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0)
            .and_then(|payload| session.send_reliable_schema(payload));
        match result {
            Ok(receipt) => self.receipts.push(receipt),
            Err(error) => self.disconnected(format!("send failed: {error}")),
        }
    }

    fn invalidated(&mut self) -> Option<String> {
        let session = self.session.as_mut()?;
        session.check_receipts(&mut self.receipts)
    }

    fn disconnected(&mut self, reason: String) {
        if self.session.take().is_some() {
            self.receipts.clear();
            self.awaiting.clear();
            while let Some(event) = self.pending.pop_front() {
                self.pending_weight -= event_weight(&event);
                self.deliver(event, &NoMembersReason::SessionEnded);
            }
            self.push(CultMeshSubscriptionEvent::Disconnected { reason }, 1);
        }
    }

    fn close(&mut self, wait: bool) -> bool {
        let ids: Vec<_> = self.subscriptions.keys().cloned().collect();
        for id in ids {
            let message = CultNetMessage::DatabaseUnsubscribe {
                message_id: self.next_message_id(),
                subscription_id: id,
            };
            self.transmit(&message);
        }
        if wait {
            let deadline = Instant::now() + CLOSE_ACK_WAIT;
            while self.session.is_some() && !self.receipts.is_empty() && Instant::now() < deadline {
                self.service();
                thread::sleep(self.config.poll_interval);
            }
        }
        let acknowledged = wait && self.session.is_some() && self.receipts.is_empty();
        if let Some(session) = self.session.as_mut() {
            let _ = session.disconnect(b"subscription-closed".to_vec());
        }
        acknowledged
    }
}

fn goodbye_text(reason: &[u8]) -> String {
    let text: String = String::from_utf8_lossy(reason)
        .chars()
        .take(REASON_CHARS)
        .collect();
    format!("the peer ended the session: {text}")
}
