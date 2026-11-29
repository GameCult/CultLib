//! A live `cultnet.database_subscribe.v1` subscription over RUDP, for a caller that cannot block on the network.
//!
//! One background thread owns the RUDP session and the cultnet-rs [`SubscriptionAssembler`]; the caller's handle
//! only queues commands and drains events. RUDP acknowledgements and resends keep their cadence while the caller is
//! idle, which is why this is a thread and not a method the caller must tick.
//!
//! Lifetime: [`close`](CultMeshRudpSubscriptionClient::close) unsubscribes each live id, waits up to 500 ms for the
//! peer to acknowledge, disconnects, joins the thread and returns whether the acknowledgement arrived. Dropping the
//! client does the same without the wait: best effort, the unsubscribes are sent and the peer's answer is not
//! awaited. Either way no thread outlives its handle, and a reconnect in progress is abandoned at its next poll
//! instead of waiting out `connect_timeout`. A closed or failed session is an event ([`CultMeshSubscriptionEvent::Disconnected`]), never a hang;
//! after it the thread reads nothing and waits for `resubscribe_all` or the drop.
//!
//! Wake: a consumer that cannot poll `try_drain` on a timer connects with
//! [`connect_with_wake`](CultMeshRudpSubscriptionClient::connect_with_wake) and blocks on whatever its closure
//! feeds (a channel, a condvar, an OS event loop). The closure carries no data: it says "drain now". It runs on the
//! pump thread after the event is in the queue and counted, so a `try_drain` made inside or after the call sees the
//! event; once per delivered event (a snapshot, a commit, `Faulted`, `Disconnected`), not once per batch, so
//! coalescing is the consumer's; and it must not block, because a slow wake delays the pump and so RUDP acks and
//! resends. A panic in it is caught and discarded, payload included even when the payload's own drop panics: the
//! pump survives and the event stays queued. (Under `panic = "abort"` a panicking wake aborts the process: nothing
//! can catch it.) It may call `try_drain`, `subscribe`, `unsubscribe` or `resubscribe_all`. The closure exists
//! before the client does, so it reaches the client through a `Weak` (or a slot filled after `connect_with_wake`
//! returns) and should hold it only weakly: if the owner drops its handle while the wake holds an upgraded one,
//! the wake's handle is the last, and `Drop` then runs on the pump thread. There it signals the pump to end and
//! does not join (a thread cannot join itself), so the pump ends once the wake returns. A wake that held a strong
//! handle for good would keep the client, and so the pump, alive forever.
//!
//! The wake runs once more when the pump thread ends, after `close` or `Drop` has sent the unsubscribes and the
//! goodbye, and never again. Both consume the client, so by then there is nothing left to `try_drain`: that last
//! wake only releases a consumer blocked on its own wait (on another thread, within the bounds above: 500 ms of
//! acknowledgement wait, a poll interval, and a reconnect abandoned at its next poll), which learns the client is
//! gone from its own handle, a `Weak` that no longer upgrades. What the pump had queued ends with the client.
//!
//! Bounds: the assembler bounds what it holds of incomplete commits and faults the connection past that. What the
//! caller has not drained is bounded too, by [`CultMeshRudpSubscriptionOptions::max_undrained`], counted in
//! documents and changes, those still waiting in the pump for their rows included: a caller that stops draining
//! past it gets a [`CultMeshSubscriptionEvent::Faulted`], delivery
//! stops, and [`resubscribe_all`](CultMeshRudpSubscriptionClient::resubscribe_all) starts over from fresh
//! snapshots. Memory never grows without bound.
//!
//! Member rows: a consumer decodes a record by member name, so every delivered record carries the rows of its
//! schema ([`RecordWithRows`]). The pump asks the peer for them with `schema_catalog_request{includeMembers}` the
//! first time it meets a (`schemaId`, `schemaContentHash`) pair and keeps the answer by that pair: the hash is
//! computed over the rows, so an entry cannot go stale unnoticed, and it is compared here as an opaque string. Events
//! whose rows are not yet known wait in the pump, in arrival order, behind the one catalog request in flight, and are
//! delivered when the answer arrives; the answer, a refusal, or
//! [`catalog_timeout`](CultMeshRudpSubscriptionOptions::catalog_timeout) releases them. They count toward
//! `max_undrained`. A record whose rows the peer does not serve is delivered with [`MemberRows::NoMembers`] and the
//! reason, never dropped and never decoded by position.

use super::{connect_rudp_client, recognised_refusal};
use anyhow::{Result, anyhow};
use cultnet_rs::{
    CultNetMessage, CultNetRudpReliableSendReceipt, CultNetRudpReliableSendStatus, CultNetRudpSocketTransportConnection,
    CultNetSchemaDescriptor, CultNetSchemaMember, CultNetWireContract, DatabaseChangeKind, Selection,
    SelectionDocumentRecord, SubscriptionAssembler, SubscriptionEvent, decode_cultnet_message_from_slice,
    encode_cultnet_message_to_vec,
};
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fmt;
use std::net::SocketAddr;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, Sender, TryRecvError};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

/// How a subscription client reaches its peer.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultMeshRudpSubscriptionOptions {
    pub target: SocketAddr,
    pub runtime_id: String,
    /// How long `connect` (and a reconnecting `resubscribe_all`) waits for the peer to accept.
    pub connect_timeout: Duration,
    /// The pump's cadence: how long it waits on the socket, and so how soon it sees a command.
    pub poll_interval: Duration,
    pub resend_delay_ms: u64,
    /// The RUDP connection id every packet carries. `None` picks a fresh one per connection, which a CultMesh
    /// catalog adopts; a peer that serves one fixed id is reached only by naming it. The default C#
    /// `RudpCultNetSchemaServer` serves `0x43554c54`, so against it `None` times out connecting (the error says so).
    pub connection_id: Option<u32>,
    /// A ping goes to the peer this often while the session is quiet, so a live peer's pong keeps the idle clock
    /// reset. The C# transport offers `Ping` but never sends one itself; this client does.
    pub keepalive_interval: Duration,
    /// A session in which no packet arrives for this long ends as `Disconnected`, and `resubscribe_all` opens a
    /// fresh one. The C# transport's `CheckTimeout(timeoutMs)` is the same rule, but its caller must drive it and
    /// no default exists there; this one is stated here.
    pub idle_timeout: Duration,
    /// The most documents and changes that may sit undrained, or wait in the pump for their member rows, before the
    /// subscription faults. A single snapshot larger than this always faults, however promptly it is drained.
    pub max_undrained: usize,
    /// How long events wait for a catalog answer. Past it the records waiting on it are delivered with
    /// [`NoMembersReason::CatalogTimedOut`], and a later record of the same schema asks again once this long has
    /// passed since (a timeout never latches for the session).
    pub catalog_timeout: Duration,
}

impl CultMeshRudpSubscriptionOptions {
    pub fn new(target: SocketAddr, runtime_id: impl Into<String>) -> Self {
        Self {
            target,
            runtime_id: runtime_id.into(),
            connect_timeout: Duration::from_secs(5),
            poll_interval: Duration::from_millis(5),
            keepalive_interval: Duration::from_secs(2),
            idle_timeout: Duration::from_secs(10),
            resend_delay_ms: 50,
            connection_id: None,
            max_undrained: 1_000_000,
            catalog_timeout: Duration::from_secs(5),
        }
    }
}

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
            Self::NotInCatalog => f.write_str("the peer's schema catalog has no descriptor for the record's schema"),
            Self::MembersAbsent => f.write_str("the peer's schema descriptor carries no member rows"),
            Self::ContentHashDiffers { served } => {
                write!(f, "the peer serves member rows for content hash '{served}', not the record's")
            }
            Self::CatalogRefused { detail } => write!(f, "the peer refused the schema catalog request{detail}"),
            Self::CatalogTimedOut => f.write_str("the schema catalog request was not answered in time"),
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
    Snapshot { subscription_id: String, documents: Vec<RecordWithRows> },
    /// One change, or every change of one commit in arrival order; a partial commit is never delivered.
    Commit { subscription_id: String, changes: Vec<RowChange> },
    /// The connection's replica no longer matches its source. Nothing more is delivered until `resubscribe_all`.
    Faulted { reason: String },
    /// The session ended or failed. Delivered once; nothing follows until `resubscribe_all` reconnects.
    Disconnected { reason: String },
}

/// The one weight of an event: its documents or changes, at least one. It is counted when the event is admitted,
/// travels with the event to the consumer's queue, and is released when drained.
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
        SubscriptionEvent::Commit { changes, .. } => changes.iter().filter_map(|change| change.document.as_ref()).collect(),
        SubscriptionEvent::Faulted { .. } => Vec::new(),
    }
}

fn subscription_of(event: &SubscriptionEvent) -> Option<&str> {
    match event {
        SubscriptionEvent::Snapshot { subscription_id, .. } | SubscriptionEvent::Commit { subscription_id, .. } => {
            Some(subscription_id)
        }
        SubscriptionEvent::Faulted { .. } => None,
    }
}

type SchemaKey = (String, String);

/// The one catalog request in flight and the (schemaId, hash) pairs it was sent for.
struct Awaiting {
    message_id: String,
    keys: BTreeSet<SchemaKey>,
    sent: Instant,
}

enum Command {
    Subscribe(String, Selection),
    Unsubscribe(String),
    Resubscribe,
    /// Ends the session. With `wait`, first waits (bounded) for the unsubscribes to be acknowledged; without it,
    /// sends them and goes. The pump thread's result says whether they were acknowledged.
    Close { wait: bool },
}

/// A live subscription connection. Methods return without waiting on the peer, except `connect`, which waits up to
/// `connect_timeout`, and `close`, which waits up to 500 ms for the unsubscribes to be acknowledged.
pub struct CultMeshRudpSubscriptionClient {
    commands: Sender<Command>,
    events: Mutex<Receiver<(CultMeshSubscriptionEvent, usize)>>,
    undrained: Arc<AtomicUsize>,
    #[cfg(feature = "test-hooks")]
    pump_alive: std::sync::Weak<()>,
    closing: Arc<AtomicBool>,
    pump: Option<JoinHandle<bool>>,
}

impl CultMeshRudpSubscriptionClient {
    /// Connects (blocking up to `connect_timeout`) and starts the pump thread. Nothing signals the caller when an
    /// event arrives: it polls `try_drain`. See [`connect_with_wake`](Self::connect_with_wake) to block instead.
    pub fn connect(options: CultMeshRudpSubscriptionOptions) -> Result<Self> {
        Self::start(options, None)
    }

    /// As `connect`, and `wake` is called on the pump thread once for every event it queues (after the event is
    /// queued, so `try_drain` already holds it) and once more when the pump thread ends after `close` or `Drop`.
    /// The closure is installed before the pump starts, so no event is queued without it. It carries no data, must
    /// not block, and may call this client's methods; a panic in it is caught and discarded. The module docs state
    /// the whole contract.
    pub fn connect_with_wake(
        options: CultMeshRudpSubscriptionOptions,
        wake: impl Fn() + Send + Sync + 'static,
    ) -> Result<Self> {
        Self::start(options, Some(Arc::new(wake)))
    }

    fn start(options: CultMeshRudpSubscriptionOptions, wake: Option<Arc<dyn Fn() + Send + Sync>>) -> Result<Self> {
        if options.runtime_id.trim().is_empty() {
            return Err(anyhow!("runtime_id must be non-empty"));
        }
        let session = open(&options, &|| false)?;
        let closing = Arc::new(AtomicBool::new(false));
        let (commands, command_rx) = mpsc::channel();
        let (event_tx, events) = mpsc::channel();
        let undrained = Arc::new(AtomicUsize::new(0));
        #[cfg(feature = "test-hooks")]
        let alive = Arc::new(());
        #[cfg(feature = "test-hooks")]
        let pump_alive = Arc::downgrade(&alive);
        let pump = Pump {
            closing: closing.clone(),
            options,
            session: Some(session),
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
            .name("cultmesh-rudp-subscription".into())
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

    /// A weak handle that upgrades while this client's own pump thread exists, and never after it has been joined.
    /// Only under the `test-hooks` feature, which this crate's own tests enable: not part of the API a consumer
    /// builds against.
    #[cfg(feature = "test-hooks")]
    pub fn pump_liveness(&self) -> std::sync::Weak<()> {
        self.pump_alive.clone()
    }

    /// The weight (documents and changes) delivered and not yet drained, which `max_undrained` bounds. Only under
    /// the `test-hooks` feature, which this crate's own tests enable: not part of the API a consumer builds against.
    #[cfg(feature = "test-hooks")]
    pub fn undrained_weight(&self) -> usize {
        self.undrained.load(Ordering::SeqCst)
    }

    /// Queues a subscribe with a snapshot and returns; the snapshot arrives as an event. Subscribing an id that is
    /// live replaces it. While the session is disconnected or faulted the subscription is kept and sent by
    /// `resubscribe_all`.
    pub fn subscribe(&self, subscription_id: impl Into<String>, selection: Selection) -> Result<()> {
        self.send(Command::Subscribe(subscription_id.into(), selection))
    }

    /// Queues an unsubscribe and forgets the subscription, so `resubscribe_all` no longer resends it.
    pub fn unsubscribe(&self, subscription_id: impl Into<String>) -> Result<()> {
        self.send(Command::Unsubscribe(subscription_id.into()))
    }

    /// After a `Faulted` or `Disconnected` event: reconnects if the session ended, starts the assembler over, and
    /// resends every subscription with a fresh message id. Each is answered by a new snapshot, which replaces what
    /// the consumer held for that id.
    pub fn resubscribe_all(&self) -> Result<()> {
        self.send(Command::Resubscribe)
    }

    /// Everything delivered since the last call, in order. Never blocks.
    pub fn try_drain(&self) -> Vec<CultMeshSubscriptionEvent> {
        let events = self.events.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        let (drained, weights): (Vec<_>, Vec<usize>) = events.try_iter().unzip();
        self.undrained.fetch_sub(weights.iter().sum(), Ordering::SeqCst);
        drained
    }

    fn send(&self, command: Command) -> Result<()> {
        self.commands.send(command).map_err(|_| anyhow!("the subscription pump has stopped"))
    }
}

impl CultMeshRudpSubscriptionClient {
    /// The explicit shutdown: unsubscribes each live id, waits up to 500 ms for the peer to acknowledge, ends the
    /// session and joins the pump thread. Returns whether the acknowledgement arrived; `false` says the peer may
    /// still hold the subscriptions until its own idle timeout. A reconnect in progress is abandoned at once, and
    /// then there is nothing to acknowledge.
    pub fn close(mut self) -> bool {
        self.closing.store(true, Ordering::SeqCst);
        let _ = self.commands.send(Command::Close { wait: true });
        self.pump.take().is_some_and(|pump| pump.join().unwrap_or(false))
    }
}

/// Best effort: sends the unsubscribes and stops the pump thread without waiting for the peer. Use
/// [`close`](CultMeshRudpSubscriptionClient::close) to learn whether the peer acknowledged.
impl Drop for CultMeshRudpSubscriptionClient {
    fn drop(&mut self) {
        self.closing.store(true, Ordering::SeqCst);
        let _ = self.commands.send(Command::Close { wait: false });
        if let Some(pump) = self.pump.take() {
            // The last handle can be dropped by a wake, on the pump thread, which cannot join itself: the Close
            // just sent ends the pump once that wake returns.
            if pump.thread().id() != thread::current().id() {
                let _ = pump.join();
            }
        }
    }
}

fn open(options: &CultMeshRudpSubscriptionOptions, cancelled: &dyn Fn() -> bool) -> Result<CultNetRudpSocketTransportConnection> {
    connect_rudp_client(
        options.target,
        &options.runtime_id,
        options.connect_timeout,
        options.poll_interval,
        options.resend_delay_ms,
        "cultmesh-rudp-subscription-client",
        options.connection_id,
        cancelled,
    )
}

/// The most frames one pump pass reads before it looks at commands again.
const FRAMES_PER_PASS: usize = 64;
/// The longest peer-supplied goodbye text an event carries.
const REASON_CHARS: usize = 200;
/// The longest `close` waits for its unsubscribes to be acknowledged.
const CLOSE_ACK_WAIT: Duration = Duration::from_millis(500);

struct Pump {
    /// Set by `close` and `Drop` before they send `Close`: a reconnect in progress gives up at its next poll
    /// instead of waiting out `connect_timeout`.
    closing: Arc<AtomicBool>,
    options: CultMeshRudpSubscriptionOptions,
    /// `None` after the session ended: the pump reads nothing and waits for a command.
    session: Option<CultNetRudpSocketTransportConnection>,
    assembler: SubscriptionAssembler,
    /// Member rows by (schemaId, schemaContentHash); an entry is immutable for its hash. A stated absence is kept
    /// too, so a missing row is not refetched in a loop; absences end with the session, rows never do.
    rows: BTreeMap<SchemaKey, Result<Arc<[CultNetSchemaMember]>, NoMembersReason>>,
    /// Assembled events whose rows are not all known yet, in arrival order, and their weight.
    pending: VecDeque<SubscriptionEvent>,
    pending_weight: usize,
    /// The catalog requests in flight; their keys are not asked for again.
    awaiting: Vec<Awaiting>,
    /// When a pair whose request timed out may be asked for again. Not an absence: the record that arrives after
    /// this passes asks afresh.
    backoff: BTreeMap<SchemaKey, Instant>,
    /// Held for as long as the pump thread runs; see `pump_liveness`.
    #[cfg(feature = "test-hooks")]
    _alive: Arc<()>,
    /// What `resubscribe_all` resends. The assembler owns what is live; it holds no selections.
    subscriptions: BTreeMap<String, Selection>,
    receipts: Vec<CultNetRudpReliableSendReceipt>,
    epoch: u32,
    last_ping: Instant,
    sent: u64,
    commands: Receiver<Command>,
    events: Sender<(CultMeshSubscriptionEvent, usize)>,
    undrained: Arc<AtomicUsize>,
    /// Called after an event is queued and once when the pump ends; see the module docs.
    wake: Option<Arc<dyn Fn() + Send + Sync>>,
}

impl Pump {
    /// Returns whether `close` found every unsubscribe acknowledged; `false` when it was not asked to wait.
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
                let message = CultNetMessage::DatabaseUnsubscribe { message_id: self.next_message_id(), subscription_id: id };
                self.transmit(&message);
            }
            Command::Resubscribe => self.resubscribe(),
            Command::Close { .. } => unreachable!("handled by the loop"),
        }
    }

    /// The one subscribe path: the first subscribe and every resubscribe send through here, each with a fresh
    /// message id. A faulted assembler refuses, and the subscription waits for `resubscribe_all`.
    fn begin(&mut self, id: &str) {
        let Some(selection) = self.subscriptions.get(id).cloned() else { return };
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
            consumer_runtime_id: Some(self.options.runtime_id.clone()),
            body_ids: None,
            supported_body_transports: None,
        };
        self.transmit(&message);
    }

    fn resubscribe(&mut self) {
        // A session that has been silent past the idle timeout is dead, though no goodbye said so: it is not
        // reused for the resend.
        if self.session.as_mut().is_some_and(|session| session.check_timeout(idle_ms(&self.options))) {
            self.session = None;
        }
        if self.session.is_none() {
            match open(&self.options, &|| self.closing.load(Ordering::SeqCst)) {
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

    /// One pass over the session: resends, frames, receipts, goodbye.
    fn service(&mut self) {
        let Some(session) = self.session.as_mut() else { return };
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
        if failure.is_none() && self.last_ping.elapsed() >= self.options.keepalive_interval {
            self.last_ping = Instant::now();
            if let Err(error) = session.ping(Vec::new()) {
                failure = Some(error.to_string());
            }
        }
        if failure.is_none() && session.check_timeout(idle_ms(&self.options)) {
            failure = Some(format!("no packet from the peer for {:?}", self.options.idle_timeout));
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

    /// A frame that does not decode is the sender's business: dropped, as the transport drops a malformed datagram.
    fn receive(&mut self, payload: &[u8]) {
        let Ok(message) = decode_cultnet_message_from_slice(payload, CultNetWireContract::CultNetSchemaV0) else { return };
        let events = match message {
            CultNetMessage::SchemaCatalogResponse { message_id, schemas } => {
                self.catalog_answered(&message_id, schemas);
                return;
            }
            CultNetMessage::ErrorV1 { error, message_id: Some(id), .. } if self.awaiting.iter().any(|a| a.message_id == id) => {
                let detail = recognised_refusal(&error);
                return self.catalog_refused(&id, detail);
            }
            CultNetMessage::Error { error, .. } => self.assembler.refused(None, &recognised_refusal(&error)),
            CultNetMessage::ErrorV1 { error, message_id, .. } => {
                self.assembler.refused(message_id.as_deref(), &recognised_refusal(&error))
            }
            other => self.assembler.accept(other),
        };
        for event in events {
            self.admit(event);
        }
        self.release();
    }

    /// Past `max_undrained` (delivered but undrained, plus waiting for rows) the event is not queued: the connection
    /// faults instead, once, and the consumer resubscribes for a snapshot.
    fn admit(&mut self, event: SubscriptionEvent) {
        let weight = event_weight(&event);
        let fault = matches!(event, SubscriptionEvent::Faulted { .. });
        let held = self.undrained.load(Ordering::SeqCst).saturating_add(self.pending_weight);
        if !fault && held.saturating_add(weight) > self.options.max_undrained {
            let reason = format!(
                "the consumer left more than {} documents and changes undrained; drain, then resubscribe",
                self.options.max_undrained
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

    /// Delivers pending events in order while their rows are known. Whatever the waiting events lack, across all
    /// of them and not already asked for, goes out in one catalog request, so that N unseen schemas wait one
    /// timeout, not N.
    fn release(&mut self) {
        let lacking: BTreeSet<SchemaKey> =
            self.pending.iter().flat_map(documents_of).filter_map(|d| self.lookup(d).err()).collect();
        let unasked: BTreeSet<SchemaKey> =
            lacking.into_iter().filter(|key| !self.awaiting.iter().any(|a| a.keys.contains(key))).collect();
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

    /// The rows for a document, or the (schemaId, hash) pair that must be fetched to know them.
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

    /// The one join of a record to its rows, for snapshot documents and commit changes alike. A pair not yet
    /// known takes `unknown`.
    fn join(&self, document: SelectionDocumentRecord, unknown: &NoMembersReason) -> RecordWithRows {
        let members = self.lookup(&document).unwrap_or_else(|_| MemberRows::NoMembers(unknown.clone()));
        RecordWithRows { document, members }
    }

    fn deliver(&mut self, event: SubscriptionEvent, unknown: &NoMembersReason) {
        let weight = event_weight(&event);
        let event = match event {
            SubscriptionEvent::Snapshot { subscription_id, documents } => CultMeshSubscriptionEvent::Snapshot {
                subscription_id,
                documents: documents.into_iter().map(|document| self.join(document, unknown)).collect(),
            },
            SubscriptionEvent::Commit { subscription_id, changes } => CultMeshSubscriptionEvent::Commit {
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
        self.awaiting.push(Awaiting { message_id: message_id.clone(), keys, sent: Instant::now() });
        let message = CultNetMessage::SchemaCatalogRequest {
            message_id,
            include_schema_json: None,
            include_members: Some(true),
            schema_ids: Some(schema_ids.into_iter().collect()),
            kinds: None,
        };
        self.transmit(&message);
    }

    /// The answer to a request in flight: every pair it asked for is settled, by its rows or by the stated reason
    /// it has none. An answer to nothing in flight is ignored.
    fn catalog_answered(&mut self, message_id: &str, schemas: Vec<CultNetSchemaDescriptor>) {
        let Some(at) = self.awaiting.iter().position(|a| a.message_id == message_id) else { return };
        let awaiting = self.awaiting.remove(at);
        for descriptor in &schemas {
            if let Some(members) = descriptor.members.as_ref().filter(|members| !members.is_empty()) {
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
                Some(d) if d.content_hash != hash => NoMembersReason::ContentHashDiffers { served: d.content_hash.clone() },
                Some(_) => NoMembersReason::MembersAbsent,
            };
            self.rows.insert((id, hash), Err(reason));
        }
        self.release();
    }

    /// The peer refused the request: its pairs are absent for this session.
    fn catalog_refused(&mut self, message_id: &str, detail: String) {
        let Some(at) = self.awaiting.iter().position(|a| a.message_id == message_id) else { return };
        for key in self.awaiting.remove(at).keys {
            self.rows.insert(key, Err(NoMembersReason::CatalogRefused { detail: detail.clone() }));
        }
        self.release();
    }

    /// A request past `catalog_timeout` is given up: its records are delivered without rows, and its pairs may be
    /// asked for again by a record arriving once the same time has passed.
    fn expire_requests(&mut self) {
        let timeout = self.options.catalog_timeout;
        let (expired, live): (Vec<_>, Vec<_>) =
            std::mem::take(&mut self.awaiting).into_iter().partition(|a| a.sent.elapsed() >= timeout);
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
        self.pending.retain(|event| subscription_of(event) != Some(subscription_id));
        if self.pending.len() != before {
            self.pending_weight = self.pending.iter().map(event_weight).sum();
        }
    }

    fn push(&self, event: CultMeshSubscriptionEvent, weight: usize) {
        self.undrained.fetch_add(weight, Ordering::SeqCst);
        let _ = self.events.send((event, weight));
        self.notify();
    }

    /// Runs the wake, if any. A panic in it is the consumer's, and the pump survives it.
    fn notify(&self) {
        if let Some(wake) = &self.wake {
            // The payload is dropped inside its own catch: a payload whose drop panics must not end the pump.
            if let Err(payload) = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| wake())) {
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(move || drop(payload)));
            }
        }
    }

    fn next_message_id(&mut self) -> String {
        self.sent += 1;
        format!("{}-{:08x}-{}", self.options.runtime_id, self.epoch, self.sent)
    }

    /// Sends one reliable frame; a failed send ends the session.
    fn transmit(&mut self, message: &CultNetMessage) {
        let Some(session) = self.session.as_mut() else { return };
        let result = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0)
            .and_then(|payload| session.send_reliable("schema", payload));
        match result {
            Ok(receipt) => self.receipts.push(receipt),
            Err(error) => self.disconnected(format!("send failed: {error}")),
        }
    }

    /// Forgets acknowledged sends; a send the session gave up on is a lost session.
    fn invalidated(&mut self) -> Option<String> {
        let session = self.session.as_ref()?;
        let mut lost = false;
        self.receipts.retain(|receipt| match session.reliable_send_status(receipt) {
            CultNetRudpReliableSendStatus::Acknowledged => false,
            CultNetRudpReliableSendStatus::Invalidated => {
                lost = true;
                false
            }
            CultNetRudpReliableSendStatus::Pending => true,
        });
        lost.then(|| "a reliable send was invalidated".to_owned())
    }

    fn disconnected(&mut self, reason: String) {
        if self.session.take().is_some() {
            self.receipts.clear();
            self.awaiting.clear();
            // Records already received are delivered, with the stated reason they have no rows, not dropped.
            while let Some(event) = self.pending.pop_front() {
                self.pending_weight -= event_weight(&event);
                self.deliver(event, &NoMembersReason::SessionEnded);
            }
            self.push(CultMeshSubscriptionEvent::Disconnected { reason }, 1);
        }
    }

    /// Unsubscribes every live id and ends the session. With `wait`, first waits up to `CLOSE_ACK_WAIT` for every
    /// outstanding reliable send to be acknowledged (resending a lost one), since nothing resends after the goodbye.
    /// Says whether they all were; with no wait, `false`.
    fn close(&mut self, wait: bool) -> bool {
        let ids: Vec<_> = self.subscriptions.keys().cloned().collect();
        for id in ids {
            let message = CultNetMessage::DatabaseUnsubscribe { message_id: self.next_message_id(), subscription_id: id };
            self.transmit(&message);
        }
        if wait {
            let deadline = Instant::now() + CLOSE_ACK_WAIT;
            while self.session.is_some() && !self.receipts.is_empty() && Instant::now() < deadline {
                self.service();
                thread::sleep(self.options.poll_interval);
            }
        }
        let acknowledged = wait && self.session.is_some() && self.receipts.is_empty();
        if let Some(session) = self.session.as_mut() {
            let _ = session.disconnect(b"subscription-closed".to_vec());
        }
        acknowledged
    }
}

fn idle_ms(options: &CultMeshRudpSubscriptionOptions) -> u64 {
    options.idle_timeout.as_millis() as u64
}

fn goodbye_text(reason: &[u8]) -> String {
    let text: String = String::from_utf8_lossy(reason).chars().take(REASON_CHARS).collect();
    format!("the peer ended the session: {text}")
}
