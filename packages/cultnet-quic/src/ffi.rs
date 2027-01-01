#![allow(clippy::missing_safety_doc)] // C ABI safety contracts live in include/cultnet_quic.h.

use std::cell::RefCell;
use std::collections::{HashMap, HashSet, VecDeque};
use std::ffi::{CStr, c_char, c_void};
use std::mem::{offset_of, size_of};
use std::net::SocketAddr;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, Instant};

use bytes::Bytes;
use quinn::{RecvStream, SendStream, VarInt};
use tokio::runtime::{Builder as TokioRuntimeBuilder, Runtime as TokioRuntime};
use tokio::sync::{Notify, Semaphore, mpsc, watch};

use crate::config::QuicConfig;
use crate::identity::{ED25519_SPKI_LEN, PeerId, RpkIdentity, TrustPolicy};
use crate::transport::{QuicConnection, QuicEndpoint};

pub const CULTNET_QUIC_OK: i32 = 0;
pub const CULTNET_QUIC_EVENT_DELIVERED: i32 = 1;
pub const CULTNET_QUIC_BUFFER_TOO_SMALL: i32 = 2;
pub const CULTNET_QUIC_ERR_BAD_CALL: i32 = -1;
pub const CULTNET_QUIC_ERR_BAD_ARGUMENT: i32 = -2;
pub const CULTNET_QUIC_ERR_BACKPRESSURE: i32 = -3;
pub const CULTNET_QUIC_ERR_INTERNAL_BASE: i32 = -1000;

pub const CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED: u32 = 1;
pub const CULTNET_QUIC_EVENT_CONNECTION_CONNECTED: u32 = 2;
pub const CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN: u32 = 3;
pub const CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED: u32 = 4;
pub const CULTNET_QUIC_EVENT_STREAM_OPENED: u32 = 5;
pub const CULTNET_QUIC_EVENT_STREAM_DATA: u32 = 6;
pub const CULTNET_QUIC_EVENT_STREAM_CLOSED: u32 = 7;
pub const CULTNET_QUIC_EVENT_ENDPOINT_CLOSED: u32 = 8;

pub const CULTNET_QUIC_FLAG_NONE: u32 = 0;
pub const CULTNET_QUIC_FLAG_FIN: u32 = 1;
pub const CULTNET_QUIC_FLAG_UNIDIRECTIONAL: u32 = 2;

pub const CULTNET_QUIC_ENDPOINT_CLIENT_ONLY: u32 = 0;
pub const CULTNET_QUIC_ENDPOINT_ENABLE_SERVER: u32 = 1;

pub const CULTNET_QUIC_TRUST_ALLOW_LIST: u32 = 0;
pub const CULTNET_QUIC_TRUST_ALLOW_ANY_RPK: u32 = 1;

const MAX_DATA_QUEUE_EVENTS: usize = 4096;
const MAX_CONN_DATA_QUEUE_EVENTS: usize = 512;
const MAX_LIFECYCLE_NEW_WORK_THRESHOLD: usize = 3584;
const MAX_STREAM_OUTBOUND_QUEUE: usize = 256;
const MAX_STREAM_OUTBOUND_BYTES: usize = 4 * 1024 * 1024;
const MAX_CONCURRENT_HANDSHAKES: usize = 128;
const MAX_ENDPOINT_CONNECTIONS: usize = 1024;
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);
const GRACEFUL_CLOSE_TIMEOUT: Duration = Duration::from_secs(5);
const MAX_ALLOW_LIST_COUNT: usize = 1_048_576;
const STREAM_READ_CHUNK_BYTES: usize = 64 * 1024;

thread_local! {
    static LAST_FFI_ERROR: RefCell<String> = const { RefCell::new(String::new()) };
}

fn set_last_error(msg: impl Into<String>) {
    let s = msg.into();
    LAST_FFI_ERROR.with(|cell| {
        *cell.borrow_mut() = s;
    });
}

fn clear_last_error() {
    LAST_FFI_ERROR.with(|cell| {
        cell.borrow_mut().clear();
    });
}

fn get_last_error() -> String {
    LAST_FFI_ERROR.with(|cell| cell.borrow().clone())
}

/// 80-byte C ABI event matching `include/cultnet_quic.h`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct CultNetQuicEvent {
    pub event_type: u32,
    pub flags: u32,
    pub endpoint_id: u64,
    pub connection_id: u64,
    pub stream_id: u64,
    pub code: u64,
    pub payload_length: i32,
    pub reserved: i32,
    pub peer_id: [u8; 32],
}

const _: () = assert!(size_of::<CultNetQuicEvent>() == 80);
const _: () = assert!(offset_of!(CultNetQuicEvent, event_type) == 0);
const _: () = assert!(offset_of!(CultNetQuicEvent, flags) == 4);
const _: () = assert!(offset_of!(CultNetQuicEvent, endpoint_id) == 8);
const _: () = assert!(offset_of!(CultNetQuicEvent, connection_id) == 16);
const _: () = assert!(offset_of!(CultNetQuicEvent, stream_id) == 24);
const _: () = assert!(offset_of!(CultNetQuicEvent, code) == 32);
const _: () = assert!(offset_of!(CultNetQuicEvent, payload_length) == 40);
const _: () = assert!(offset_of!(CultNetQuicEvent, reserved) == 44);
const _: () = assert!(offset_of!(CultNetQuicEvent, peer_id) == 48);

#[derive(Clone, Copy, PartialEq, Eq)]
enum EventQueueKind {
    Data,
    LifecycleNewWork,
    LifecycleTerminal,
}

struct QueuedEvent {
    header: CultNetQuicEvent,
    payload: Vec<u8>,
    kind: EventQueueKind,
}

#[derive(Default)]
struct EventQueueState {
    events: VecDeque<QueuedEvent>,
    data_event_count: usize,
    new_work_lifecycle_count: usize,
    per_conn_data_events: HashMap<u64, usize>,
    closing: bool,
}

#[derive(Default)]
struct InFlightGate {
    closing: bool,
    count: usize,
}

#[derive(Default)]
struct EndpointLifecycleState {
    closed: bool,
    connections: HashSet<u64>,
}

struct EndpointEntry {
    endpoint_id: u64,
    endpoint: QuicEndpoint,
    client_trust: TrustPolicy,
    cancel_tx: watch::Sender<bool>,
    state: Mutex<EndpointLifecycleState>,
}

#[derive(Default)]
struct ConnectionLifecycleState {
    shutdown_emitted: bool,
    streams: HashMap<u64, Arc<StreamEntry>>,
}

struct ConnectionEntry {
    endpoint_id: u64,
    connection_id: u64,
    endpoint_entry: Arc<EndpointEntry>,
    conn: Mutex<Option<QuicConnection>>,
    peer_id: Mutex<Option<PeerId>>,
    cancel_tx: watch::Sender<bool>,
    state: Mutex<ConnectionLifecycleState>,
}

struct OutboundBytesReservation {
    counter: Arc<AtomicUsize>,
    bytes: usize,
}

impl Drop for OutboundBytesReservation {
    fn drop(&mut self) {
        if self.bytes > 0 {
            self.counter.fetch_sub(self.bytes, Ordering::AcqRel);
        }
    }
}

struct StreamOutboundWrite {
    data: Bytes,
    fin: bool,
    _reservation: OutboundBytesReservation,
}

struct StreamEntry {
    endpoint_id: u64,
    connection_id: u64,
    stream_id: u64,
    conn_entry: Arc<ConnectionEntry>,
    tx: Mutex<Option<mpsc::Sender<StreamOutboundWrite>>>,
    outbound_bytes: Arc<AtomicUsize>,
    closed_emitted: AtomicBool,
    local_close_tx: watch::Sender<bool>,
    abort_code: AtomicU64,
    cancel_tx: watch::Sender<bool>,
}

struct RuntimeInner {
    tokio_rt: Mutex<Option<TokioRuntime>>,
    next_id: AtomicU64,
    queue: Mutex<EventQueueState>,
    queue_cv: Condvar,
    space_notify: Notify,
    shutdown_cancel: watch::Sender<bool>,
    endpoints: Mutex<HashMap<u64, Arc<EndpointEntry>>>,
    connections: Mutex<HashMap<u64, Arc<ConnectionEntry>>>,
    streams: Mutex<HashMap<u64, Arc<StreamEntry>>>,
}

struct RuntimeHandle {
    inner: Arc<RuntimeInner>,
    gate: Mutex<InFlightGate>,
    quiesce_cv: Condvar,
}

struct InFlightGuard<'a> {
    handle: &'a RuntimeHandle,
    inner: Arc<RuntimeInner>,
}

impl Drop for InFlightGuard<'_> {
    fn drop(&mut self) {
        let mut gate = self.handle.gate.lock().unwrap_or_else(|e| e.into_inner());
        gate.count = gate.count.saturating_sub(1);
        if gate.closing && gate.count == 0 {
            self.handle.quiesce_cv.notify_all();
        }
    }
}

impl RuntimeHandle {
    fn enter(&self) -> Option<InFlightGuard<'_>> {
        let mut gate = self.gate.lock().unwrap_or_else(|e| e.into_inner());
        if gate.closing {
            return None;
        }
        gate.count += 1;
        Some(InFlightGuard {
            handle: self,
            inner: Arc::clone(&self.inner),
        })
    }
}

impl RuntimeInner {
    fn next_id(&self) -> u64 {
        self.next_id.fetch_add(1, Ordering::Relaxed)
    }

    fn is_lifecycle_queue_saturated(&self) -> bool {
        let q = self.queue.lock().unwrap_or_else(|e| e.into_inner());
        q.closing || q.new_work_lifecycle_count >= MAX_LIFECYCLE_NEW_WORK_THRESHOLD
    }

    fn try_push_lifecycle_event(&self, header: CultNetQuicEvent, payload: Vec<u8>) -> bool {
        let mut q = self.queue.lock().unwrap_or_else(|e| e.into_inner());
        if q.closing || q.new_work_lifecycle_count >= MAX_LIFECYCLE_NEW_WORK_THRESHOLD {
            return false;
        }
        q.new_work_lifecycle_count += 1;
        q.events.push_back(QueuedEvent {
            header,
            payload,
            kind: EventQueueKind::LifecycleNewWork,
        });
        self.queue_cv.notify_all();
        true
    }

    /// Terminal lifecycle events (`CONNECTION_SHUTDOWN`, `STREAM_CLOSED`, `ENDPOINT_CLOSED`)
    /// are never dropped so every open host handle receives its terminal cleanup event.
    fn push_terminal_lifecycle_event(&self, header: CultNetQuicEvent, payload: Vec<u8>) {
        let mut q = self.queue.lock().unwrap_or_else(|e| e.into_inner());
        if q.closing {
            return;
        }
        q.events.push_back(QueuedEvent {
            header,
            payload,
            kind: EventQueueKind::LifecycleTerminal,
        });
        self.queue_cv.notify_all();
    }

    async fn push_data_event(
        &self,
        conn_entry: &ConnectionEntry,
        stream_entry: Option<&StreamEntry>,
        mut extra_cancel_rx: Option<&mut watch::Receiver<bool>>,
        header: CultNetQuicEvent,
        payload: Vec<u8>,
    ) -> bool {
        let mut runtime_cancel_rx = self.shutdown_cancel.subscribe();
        let mut conn_cancel_rx = conn_entry.cancel_tx.subscribe();
        let mut stream_cancel_rx = stream_entry.map(|se| se.cancel_tx.subscribe());
        loop {
            if *runtime_cancel_rx.borrow()
                || *conn_cancel_rx.borrow()
                || stream_cancel_rx.as_ref().is_some_and(|rx| *rx.borrow())
                || extra_cancel_rx.as_deref().is_some_and(|rx| *rx.borrow())
            {
                return false;
            }
            let space_fut = self.space_notify.notified();
            tokio::pin!(space_fut);
            space_fut.as_mut().enable();
            {
                // Lock order: conn_entry.state -> self.queue (matches emit_connection_shutdown_internal
                // and emit_stream_closed_once) so shutdown/stream-closed and data enqueue are atomic.
                let conn_state = conn_entry.state.lock().unwrap_or_else(|e| e.into_inner());
                if conn_state.shutdown_emitted {
                    return false;
                }
                if let Some(se) = stream_entry
                    && se.closed_emitted.load(Ordering::Acquire)
                {
                    return false;
                }
                let mut q = self.queue.lock().unwrap_or_else(|e| e.into_inner());
                if q.closing {
                    return false;
                }
                let conn_queued = q
                    .per_conn_data_events
                    .get(&conn_entry.connection_id)
                    .copied()
                    .unwrap_or(0);
                if q.data_event_count < MAX_DATA_QUEUE_EVENTS
                    && conn_queued < MAX_CONN_DATA_QUEUE_EVENTS
                {
                    q.data_event_count += 1;
                    *q.per_conn_data_events
                        .entry(conn_entry.connection_id)
                        .or_insert(0) += 1;
                    q.events.push_back(QueuedEvent {
                        header,
                        payload,
                        kind: EventQueueKind::Data,
                    });
                    self.queue_cv.notify_all();
                    return true;
                }
            }
            tokio::select! {
                biased;
                res = runtime_cancel_rx.changed() => {
                    if res.is_err() || *runtime_cancel_rx.borrow_and_update() {
                        return false;
                    }
                }
                res = conn_cancel_rx.changed() => {
                    if res.is_err() || *conn_cancel_rx.borrow_and_update() {
                        return false;
                    }
                }
                abort = async {
                    let rx = stream_cancel_rx.as_mut().unwrap();
                    rx.changed().await.is_err() || *rx.borrow_and_update()
                }, if stream_cancel_rx.is_some() => {
                    if abort {
                        return false;
                    }
                }
                abort = async {
                    let rx = extra_cancel_rx.as_deref_mut().unwrap();
                    rx.changed().await.is_err() || *rx.borrow_and_update()
                }, if extra_cancel_rx.is_some() => {
                    if abort {
                        return false;
                    }
                }
                _ = &mut space_fut => {}
            }
        }
    }
}

unsafe fn enter_runtime<'a>(runtime: *mut c_void) -> Option<InFlightGuard<'a>> {
    if runtime.is_null() {
        return None;
    }
    let handle = unsafe { &*(runtime as *const RuntimeHandle) };
    handle.enter()
}

fn cstr_to_str<'a>(ptr: *const c_char) -> Result<&'a str, i32> {
    if ptr.is_null() {
        return Err(CULTNET_QUIC_ERR_BAD_CALL);
    }
    unsafe { CStr::from_ptr(ptr) }
        .to_str()
        .map_err(|_| CULTNET_QUIC_ERR_BAD_ARGUMENT)
}

fn emit_stream_closed_once(inner: &RuntimeInner, entry: &StreamEntry, code: u64) {
    let mut conn_state = entry
        .conn_entry
        .state
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    if entry.closed_emitted.swap(true, Ordering::AcqRel) {
        return;
    }
    conn_state.streams.remove(&entry.stream_id);
    if let Ok(mut streams) = inner.streams.lock() {
        streams.remove(&entry.stream_id);
    }
    let _ = entry.cancel_tx.send(true);
    if let Ok(mut tx_guard) = entry.tx.lock() {
        *tx_guard = None;
    }
    if !conn_state.shutdown_emitted {
        inner.push_terminal_lifecycle_event(
            CultNetQuicEvent {
                event_type: CULTNET_QUIC_EVENT_STREAM_CLOSED,
                flags: CULTNET_QUIC_FLAG_NONE,
                endpoint_id: entry.endpoint_id,
                connection_id: entry.connection_id,
                stream_id: entry.stream_id,
                code,
                payload_length: 0,
                reserved: 0,
                peer_id: [0u8; 32],
            },
            Vec::new(),
        );
    }
}

fn emit_connection_shutdown_internal(
    inner: &RuntimeInner,
    entry: &ConnectionEntry,
    code: u64,
    reason: &str,
    prune_from_endpoint: bool,
) {
    let wire_code = VarInt::from_u64(code).unwrap_or(VarInt::MAX).into_inner();
    {
        let mut conn_state = entry.state.lock().unwrap_or_else(|e| e.into_inner());
        if conn_state.shutdown_emitted {
            return;
        }
        conn_state.shutdown_emitted = true;
        let drained_streams = std::mem::take(&mut conn_state.streams);
        for (sid, se) in drained_streams {
            if let Ok(mut streams) = inner.streams.lock() {
                streams.remove(&sid);
            }
            if !se.closed_emitted.swap(true, Ordering::AcqRel) {
                se.abort_code.store(wire_code, Ordering::Release);
                let _ = se.cancel_tx.send(true);
                if let Ok(mut tx_guard) = se.tx.lock() {
                    *tx_guard = None;
                }
                inner.push_terminal_lifecycle_event(
                    CultNetQuicEvent {
                        event_type: CULTNET_QUIC_EVENT_STREAM_CLOSED,
                        flags: CULTNET_QUIC_FLAG_NONE,
                        endpoint_id: se.endpoint_id,
                        connection_id: se.connection_id,
                        stream_id: se.stream_id,
                        code: wire_code,
                        payload_length: 0,
                        reserved: 0,
                        peer_id: [0u8; 32],
                    },
                    Vec::new(),
                );
            }
        }
        if let Ok(mut conns) = inner.connections.lock() {
            conns.remove(&entry.connection_id);
        }
        let _ = entry.cancel_tx.send(true);
        if let Ok(guard) = entry.conn.lock()
            && let Some(ref c) = *guard
        {
            c.close(wire_code, reason.as_bytes());
        }
        let peer_bytes = entry
            .peer_id
            .lock()
            .ok()
            .and_then(|p| *p)
            .map(|p| *p.as_bytes())
            .unwrap_or([0u8; 32]);
        inner.push_terminal_lifecycle_event(
            CultNetQuicEvent {
                event_type: CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN,
                flags: CULTNET_QUIC_FLAG_NONE,
                endpoint_id: entry.endpoint_id,
                connection_id: entry.connection_id,
                stream_id: 0,
                code: wire_code,
                payload_length: reason.len() as i32,
                reserved: 0,
                peer_id: peer_bytes,
            },
            reason.as_bytes().to_vec(),
        );
    }
    if prune_from_endpoint {
        let mut ep_state = entry
            .endpoint_entry
            .state
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        ep_state.connections.remove(&entry.connection_id);
    }
}

fn emit_connection_shutdown_once(
    inner: &RuntimeInner,
    entry: &ConnectionEntry,
    code: u64,
    reason: &str,
) {
    emit_connection_shutdown_internal(inner, entry, code, reason, true);
}

fn close_endpoint_entry(inner: &RuntimeInner, entry: &EndpointEntry) {
    let mut ep_state = entry.state.lock().unwrap_or_else(|e| e.into_inner());
    if ep_state.closed {
        return;
    }
    ep_state.closed = true;
    if let Ok(mut eps) = inner.endpoints.lock() {
        eps.remove(&entry.endpoint_id);
    }
    let _ = entry.cancel_tx.send(true);
    let conn_ids = std::mem::take(&mut ep_state.connections);
    for cid in conn_ids {
        let conn_entry = inner
            .connections
            .lock()
            .ok()
            .and_then(|map| map.get(&cid).cloned());
        if let Some(ce) = conn_entry {
            emit_connection_shutdown_internal(inner, &ce, 0, "endpoint closed", false);
        }
    }
    entry.endpoint.close(0, b"endpoint closed");
    inner.push_terminal_lifecycle_event(
        CultNetQuicEvent {
            event_type: CULTNET_QUIC_EVENT_ENDPOINT_CLOSED,
            flags: CULTNET_QUIC_FLAG_NONE,
            endpoint_id: entry.endpoint_id,
            connection_id: 0,
            stream_id: 0,
            code: 0,
            payload_length: 0,
            reserved: 0,
            peer_id: [0u8; 32],
        },
        Vec::new(),
    );
}

fn spawn_on_runtime<F>(inner: &RuntimeInner, fut: F)
where
    F: std::future::Future<Output = ()> + Send + 'static,
{
    if let Ok(guard) = inner.tokio_rt.lock()
        && let Some(ref rt) = *guard
    {
        rt.spawn(fut);
    }
}

fn register_inbound_stream(
    inner: &Arc<RuntimeInner>,
    conn_entry: &Arc<ConnectionEntry>,
    mut send: Option<SendStream>,
    mut recv: RecvStream,
    unidirectional: bool,
) {
    let (stream_entry, rx, cancel_rx) = {
        let mut conn_state = conn_entry.state.lock().unwrap_or_else(|e| e.into_inner());
        if conn_state.shutdown_emitted || *conn_entry.cancel_tx.borrow() {
            return;
        }
        let stream_id = inner.next_id();
        let flags = if unidirectional {
            CULTNET_QUIC_FLAG_UNIDIRECTIONAL
        } else {
            CULTNET_QUIC_FLAG_NONE
        };
        // Emit STREAM_OPENED under conn_state lock before inserting or spawning pumps.
        if !inner.try_push_lifecycle_event(
            CultNetQuicEvent {
                event_type: CULTNET_QUIC_EVENT_STREAM_OPENED,
                flags,
                endpoint_id: conn_entry.endpoint_id,
                connection_id: conn_entry.connection_id,
                stream_id,
                code: 0,
                payload_length: 0,
                reserved: 0,
                peer_id: [0u8; 32],
            },
            Vec::new(),
        ) {
            drop(conn_state);
            let _ = recv.stop(VarInt::from_u32(0));
            if let Some(ref mut s) = send {
                let _ = s.reset(VarInt::from_u32(0));
            }
            return;
        }

        let (cancel_tx, cancel_rx) = watch::channel(false);
        let (local_close_tx, _) = watch::channel(false);
        let (tx, rx) = if send.is_some() {
            let (s, r) = mpsc::channel::<StreamOutboundWrite>(MAX_STREAM_OUTBOUND_QUEUE);
            (Some(s), Some(r))
        } else {
            (None, None)
        };
        let stream_entry = Arc::new(StreamEntry {
            endpoint_id: conn_entry.endpoint_id,
            connection_id: conn_entry.connection_id,
            stream_id,
            conn_entry: Arc::clone(conn_entry),
            tx: Mutex::new(tx),
            outbound_bytes: Arc::new(AtomicUsize::new(0)),
            closed_emitted: AtomicBool::new(false),
            local_close_tx,
            abort_code: AtomicU64::new(0),
            cancel_tx,
        });
        conn_state
            .streams
            .insert(stream_id, Arc::clone(&stream_entry));
        if let Ok(mut streams) = inner.streams.lock() {
            streams.insert(stream_id, Arc::clone(&stream_entry));
        }

        (stream_entry, rx, cancel_rx)
    };

    let inner_clone = Arc::clone(inner);
    spawn_on_runtime(inner, async move {
        drive_stream(inner_clone, stream_entry, send, Some(recv), rx, cancel_rx).await;
    });
}

#[derive(Clone, Copy, Debug)]
enum SendOutcome {
    Finished,
    Stopped(u64),
    Error(u64),
    Cancelled,
}

#[derive(Clone, Copy, Debug)]
enum RecvOutcome {
    CleanFin,
    Reset(u64),
    Error(u64),
    Cancelled,
}

async fn drive_stream_send(
    entry: Arc<StreamEntry>,
    mut send: SendStream,
    mut rx: mpsc::Receiver<StreamOutboundWrite>,
    mut cancel_rx: watch::Receiver<bool>,
    mut peer_reset_rx: watch::Receiver<bool>,
    mut local_close_rx: watch::Receiver<bool>,
) -> SendOutcome {
    let mut graceful_deadline: Option<tokio::time::Instant> = if *local_close_rx.borrow() {
        Some(tokio::time::Instant::now() + GRACEFUL_CLOSE_TIMEOUT)
    } else {
        None
    };

    loop {
        if *cancel_rx.borrow() {
            let code = entry.abort_code.load(Ordering::Acquire);
            let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
            return SendOutcome::Cancelled;
        }
        if *peer_reset_rx.borrow() {
            return SendOutcome::Cancelled;
        }
        if graceful_deadline.is_some_and(|dl| tokio::time::Instant::now() >= dl) {
            let _ = send.reset(VarInt::from_u32(0));
            return SendOutcome::Cancelled;
        }
        tokio::select! {
            biased;
            res = cancel_rx.changed() => {
                if res.is_err() || *cancel_rx.borrow() {
                    let code = entry.abort_code.load(Ordering::Acquire);
                    let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                    return SendOutcome::Cancelled;
                }
            }
            res = peer_reset_rx.changed() => {
                if res.is_err() || *peer_reset_rx.borrow() {
                    return SendOutcome::Cancelled;
                }
            }
            res = local_close_rx.changed(), if graceful_deadline.is_none() => {
                if res.is_ok() && *local_close_rx.borrow_and_update() {
                    graceful_deadline = Some(tokio::time::Instant::now() + GRACEFUL_CLOSE_TIMEOUT);
                }
            }
            _ = async { tokio::time::sleep_until(graceful_deadline.unwrap()).await }, if graceful_deadline.is_some() => {
                let _ = send.reset(VarInt::from_u32(0));
                return SendOutcome::Cancelled;
            }
            cmd = rx.recv() => {
                match cmd {
                    Some(StreamOutboundWrite { data, fin, _reservation }) => {
                        if *cancel_rx.borrow() {
                            let code = entry.abort_code.load(Ordering::Acquire);
                            let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                            return SendOutcome::Cancelled;
                        }
                        if !data.is_empty() {
                            let write_res = if let Some(dl) = graceful_deadline {
                                tokio::select! {
                                    biased;
                                    res = cancel_rx.changed() => {
                                        let _ = res;
                                        let code = entry.abort_code.load(Ordering::Acquire);
                                        let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                                        return SendOutcome::Cancelled;
                                    }
                                    _ = tokio::time::sleep_until(dl) => {
                                        let _ = send.reset(VarInt::from_u32(0));
                                        return SendOutcome::Cancelled;
                                    }
                                    r = send.write_all(&data) => r,
                                }
                            } else {
                                tokio::select! {
                                    biased;
                                    res = cancel_rx.changed() => {
                                        let _ = res;
                                        let code = entry.abort_code.load(Ordering::Acquire);
                                        let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                                        return SendOutcome::Cancelled;
                                    }
                                    res = local_close_rx.changed() => {
                                        if res.is_ok() && *local_close_rx.borrow_and_update() {
                                            let dl = tokio::time::Instant::now() + GRACEFUL_CLOSE_TIMEOUT;
                                            graceful_deadline = Some(dl);
                                            tokio::select! {
                                                biased;
                                                res2 = cancel_rx.changed() => {
                                                    let _ = res2;
                                                    let code = entry.abort_code.load(Ordering::Acquire);
                                                    let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                                                    return SendOutcome::Cancelled;
                                                }
                                                _ = tokio::time::sleep_until(dl) => {
                                                    let _ = send.reset(VarInt::from_u32(0));
                                                    return SendOutcome::Cancelled;
                                                }
                                                r = send.write_all(&data) => r,
                                            }
                                        } else {
                                            send.write_all(&data).await
                                        }
                                    }
                                    r = send.write_all(&data) => r,
                                }
                            };
                            if write_res.is_err() {
                                return SendOutcome::Error(1);
                            }
                        }
                        if *cancel_rx.borrow() {
                            let code = entry.abort_code.load(Ordering::Acquire);
                            let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                            return SendOutcome::Cancelled;
                        }
                        if fin {
                            let _ = send.finish();
                            return SendOutcome::Finished;
                        }
                    }
                    None => {
                        if *cancel_rx.borrow() {
                            let code = entry.abort_code.load(Ordering::Acquire);
                            let _ = send.reset(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                            return SendOutcome::Cancelled;
                        }
                        // Graceful close: all queued writes drained; ensure FIN is sent.
                        let _ = send.finish();
                        return SendOutcome::Finished;
                    }
                }
            }
            stopped_res = send.stopped() => {
                match stopped_res {
                    Ok(Some(code)) => return SendOutcome::Stopped(code.into_inner()),
                    Ok(None) => return SendOutcome::Finished,
                    Err(_) => return SendOutcome::Error(1),
                }
            }
        }
    }
}

async fn drive_stream_recv(
    inner: Arc<RuntimeInner>,
    entry: Arc<StreamEntry>,
    mut recv: RecvStream,
    mut cancel_rx: watch::Receiver<bool>,
    mut local_recv_cancel: watch::Receiver<bool>,
) -> RecvOutcome {
    let mut buf = vec![0u8; STREAM_READ_CHUNK_BYTES];
    loop {
        if *cancel_rx.borrow() {
            let code = entry.abort_code.load(Ordering::Acquire);
            let _ = recv.stop(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
            return RecvOutcome::Cancelled;
        }
        if *local_recv_cancel.borrow() {
            let _ = recv.stop(VarInt::from_u32(0));
            return RecvOutcome::Cancelled;
        }
        tokio::select! {
            biased;
            res = cancel_rx.changed() => {
                if res.is_err() || *cancel_rx.borrow() {
                    let code = entry.abort_code.load(Ordering::Acquire);
                    let _ = recv.stop(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                    return RecvOutcome::Cancelled;
                }
            }
            res = local_recv_cancel.changed() => {
                if res.is_err() || *local_recv_cancel.borrow() {
                    let _ = recv.stop(VarInt::from_u32(0));
                    return RecvOutcome::Cancelled;
                }
            }
            read_res = recv.read(&mut buf) => {
                match read_res {
                    Ok(Some(n)) => {
                        let ok = inner.push_data_event(
                            &entry.conn_entry,
                            Some(&entry),
                            Some(&mut local_recv_cancel),
                            CultNetQuicEvent {
                                event_type: CULTNET_QUIC_EVENT_STREAM_DATA,
                                flags: CULTNET_QUIC_FLAG_NONE,
                                endpoint_id: entry.endpoint_id,
                                connection_id: entry.connection_id,
                                stream_id: entry.stream_id,
                                code: 0,
                                payload_length: n as i32,
                                reserved: 0,
                                peer_id: [0u8; 32],
                            },
                            buf[..n].to_vec(),
                        ).await;
                        if !ok {
                            if *cancel_rx.borrow() {
                                let code = entry.abort_code.load(Ordering::Acquire);
                                let _ = recv.stop(VarInt::from_u64(code).unwrap_or(VarInt::MAX));
                            } else if *local_recv_cancel.borrow() {
                                let _ = recv.stop(VarInt::from_u32(0));
                            }
                            return RecvOutcome::Cancelled;
                        }
                    }
                    Ok(None) => {
                        let ok = inner.push_data_event(
                            &entry.conn_entry,
                            Some(&entry),
                            Some(&mut local_recv_cancel),
                            CultNetQuicEvent {
                                event_type: CULTNET_QUIC_EVENT_STREAM_DATA,
                                flags: CULTNET_QUIC_FLAG_FIN,
                                endpoint_id: entry.endpoint_id,
                                connection_id: entry.connection_id,
                                stream_id: entry.stream_id,
                                code: 0,
                                payload_length: 0,
                                reserved: 0,
                                peer_id: [0u8; 32],
                            },
                            Vec::new(),
                        ).await;
                        if !ok {
                            return RecvOutcome::Cancelled;
                        }
                        return RecvOutcome::CleanFin;
                    }
                    Err(quinn::ReadError::Reset(code)) => {
                        return RecvOutcome::Reset(code.into_inner());
                    }
                    Err(_) => {
                        return RecvOutcome::Error(1);
                    }
                }
            }
        }
    }
}

async fn drive_stream(
    inner: Arc<RuntimeInner>,
    entry: Arc<StreamEntry>,
    send: Option<SendStream>,
    recv: Option<RecvStream>,
    rx: Option<mpsc::Receiver<StreamOutboundWrite>>,
    cancel_rx: watch::Receiver<bool>,
) {
    let (peer_reset_tx, peer_reset_rx) = watch::channel(false);
    let (local_recv_cancel_tx, local_recv_cancel_rx) = watch::channel(false);

    let send_fut = async {
        match (send, rx) {
            (Some(s), Some(r)) => {
                drive_stream_send(
                    Arc::clone(&entry),
                    s,
                    r,
                    cancel_rx.clone(),
                    peer_reset_rx,
                    entry.local_close_tx.subscribe(),
                )
                .await
            }
            _ => SendOutcome::Finished,
        }
    };
    let recv_fut = async {
        match recv {
            Some(r) => {
                drive_stream_recv(
                    Arc::clone(&inner),
                    Arc::clone(&entry),
                    r,
                    cancel_rx.clone(),
                    local_recv_cancel_rx,
                )
                .await
            }
            None => RecvOutcome::CleanFin,
        }
    };

    tokio::pin!(send_fut);
    tokio::pin!(recv_fut);

    let mut local_close_rx = entry.local_close_tx.subscribe();
    let mut local_recv_cancelled = false;
    let mut send_outcome: Option<SendOutcome> = None;
    let mut recv_outcome: Option<RecvOutcome> = None;

    while send_outcome.is_none() || recv_outcome.is_none() {
        if send_outcome.is_some() && !local_recv_cancelled && *local_close_rx.borrow() {
            local_recv_cancelled = true;
            let _ = local_recv_cancel_tx.send(true);
        }

        tokio::select! {
            so = &mut send_fut, if send_outcome.is_none() => {
                send_outcome = Some(so);
                if !local_recv_cancelled && *local_close_rx.borrow() {
                    local_recv_cancelled = true;
                    let _ = local_recv_cancel_tx.send(true);
                }
            }
            ro = &mut recv_fut, if recv_outcome.is_none() => {
                recv_outcome = Some(ro);
                if matches!(ro, RecvOutcome::Reset(_) | RecvOutcome::Error(_)) {
                    // Peer reset/closed its stream half: wake any idle local sender so STREAM_CLOSED fires promptly.
                    if let Ok(mut streams) = inner.streams.lock() {
                        streams.remove(&entry.stream_id);
                    }
                    if let Ok(mut tx_guard) = entry.tx.lock() {
                        *tx_guard = None;
                    }
                    let _ = peer_reset_tx.send(true);
                }
            }
            res = local_close_rx.changed(), if send_outcome.is_some() && recv_outcome.is_none() && !local_recv_cancelled => {
                if res.is_err() || *local_close_rx.borrow_and_update() {
                    local_recv_cancelled = true;
                    let _ = local_recv_cancel_tx.send(true);
                }
            }
        }
    }

    let close_code = match (
        send_outcome.unwrap_or(SendOutcome::Finished),
        recv_outcome.unwrap_or(RecvOutcome::CleanFin),
    ) {
        (_, RecvOutcome::Reset(c)) => c,
        (SendOutcome::Stopped(c), _) => c,
        (_, RecvOutcome::Error(c)) => c,
        (SendOutcome::Error(c), _) => c,
        _ => 0,
    };
    emit_stream_closed_once(&inner, &entry, close_code);
}

fn shutdown_details_from_quinn_error(err: &quinn::ConnectionError) -> (u64, String) {
    match err {
        quinn::ConnectionError::ApplicationClosed(app) => (
            app.error_code.into_inner(),
            String::from_utf8_lossy(&app.reason).into_owned(),
        ),
        quinn::ConnectionError::ConnectionClosed(frame) => {
            let reason = if frame.reason.is_empty() {
                format!("connection closed ({:?})", frame.error_code)
            } else {
                String::from_utf8_lossy(&frame.reason).into_owned()
            };
            (u64::from(frame.error_code), reason)
        }
        other => (1, other.to_string()),
    }
}

async fn drive_connection(
    inner: Arc<RuntimeInner>,
    entry: Arc<ConnectionEntry>,
    quic_conn: QuicConnection,
) {
    let mut cancel_rx = entry.cancel_tx.subscribe();

    let inner_dg = Arc::clone(&inner);
    let entry_dg = Arc::clone(&entry);
    let conn_dg = quic_conn.clone();
    let mut dg_cancel = entry.cancel_tx.subscribe();
    let dg_task = tokio::spawn(async move {
        loop {
            if *dg_cancel.borrow() {
                break;
            }
            tokio::select! {
                biased;
                res = dg_cancel.changed() => {
                    if res.is_err() || *dg_cancel.borrow() {
                        break;
                    }
                }
                res = conn_dg.recv_datagram() => {
                    match res {
                        Ok(bytes) => {
                            let ok = inner_dg.push_data_event(
                                &entry_dg,
                                None,
                                None,
                                CultNetQuicEvent {
                                    event_type: CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED,
                                    flags: CULTNET_QUIC_FLAG_NONE,
                                    endpoint_id: entry_dg.endpoint_id,
                                    connection_id: entry_dg.connection_id,
                                    stream_id: 0,
                                    code: 0,
                                    payload_length: bytes.len() as i32,
                                    reserved: 0,
                                    peer_id: [0u8; 32],
                                },
                                bytes.to_vec(),
                            ).await;
                            if !ok {
                                break;
                            }
                        }
                        Err(_) => break,
                    }
                }
            }
        }
    });

    let inner_bi = Arc::clone(&inner);
    let entry_bi = Arc::clone(&entry);
    let conn_bi = quic_conn.clone();
    let mut bi_cancel = entry.cancel_tx.subscribe();
    let bi_task = tokio::spawn(async move {
        loop {
            if *bi_cancel.borrow() {
                break;
            }
            tokio::select! {
                biased;
                res = bi_cancel.changed() => {
                    if res.is_err() || *bi_cancel.borrow() {
                        break;
                    }
                }
                res = conn_bi.accept_bi() => {
                    match res {
                        Ok((send, recv)) => {
                            register_inbound_stream(&inner_bi, &entry_bi, Some(send), recv, false);
                        }
                        Err(_) => break,
                    }
                }
            }
        }
    });

    let inner_uni = Arc::clone(&inner);
    let entry_uni = Arc::clone(&entry);
    let conn_uni = quic_conn.clone();
    let mut uni_cancel = entry.cancel_tx.subscribe();
    let uni_task = tokio::spawn(async move {
        loop {
            if *uni_cancel.borrow() {
                break;
            }
            tokio::select! {
                biased;
                res = uni_cancel.changed() => {
                    if res.is_err() || *uni_cancel.borrow() {
                        break;
                    }
                }
                res = conn_uni.accept_uni() => {
                    match res {
                        Ok(recv) => {
                            register_inbound_stream(&inner_uni, &entry_uni, None, recv, true);
                        }
                        Err(_) => break,
                    }
                }
            }
        }
    });

    let (code, reason) = if *cancel_rx.borrow() {
        (0, "closed locally".to_string())
    } else {
        tokio::select! {
            biased;
            res = cancel_rx.changed() => {
                let _ = res;
                (0, "closed locally".to_string())
            }
            err = quic_conn.closed() => shutdown_details_from_quinn_error(&err),
        }
    };

    let _ = entry.cancel_tx.send(true);
    let _ = tokio::join!(dg_task, bi_task, uni_task);
    emit_connection_shutdown_once(&inner, &entry, code, &reason);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_runtime_open(out_runtime: *mut *mut c_void) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        if out_runtime.is_null() {
            set_last_error("out_runtime pointer must not be null");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        unsafe { *out_runtime = std::ptr::null_mut() };

        let tokio_rt = match TokioRuntimeBuilder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .thread_name("cultnet-quic-tokio")
            .build()
        {
            Ok(rt) => rt,
            Err(e) => {
                set_last_error(format!("failed to create Tokio runtime: {e}"));
                return CULTNET_QUIC_ERR_INTERNAL_BASE;
            }
        };

        let (shutdown_cancel, _) = watch::channel(false);
        let inner = Arc::new(RuntimeInner {
            tokio_rt: Mutex::new(Some(tokio_rt)),
            next_id: AtomicU64::new(1),
            queue: Mutex::new(EventQueueState::default()),
            queue_cv: Condvar::new(),
            space_notify: Notify::new(),
            shutdown_cancel,
            endpoints: Mutex::new(HashMap::new()),
            connections: Mutex::new(HashMap::new()),
            streams: Mutex::new(HashMap::new()),
        });

        let handle = Box::new(RuntimeHandle {
            inner,
            gate: Mutex::new(InFlightGate::default()),
            quiesce_cv: Condvar::new(),
        });
        unsafe { *out_runtime = Box::into_raw(handle) as *mut c_void };
        CULTNET_QUIC_OK
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_runtime_close(runtime: *mut c_void) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if runtime.is_null() {
            return;
        }
        let handle_ref = unsafe { &*(runtime as *const RuntimeHandle) };

        {
            let mut gate = handle_ref.gate.lock().unwrap_or_else(|e| e.into_inner());
            gate.closing = true;
        }
        {
            let mut q = handle_ref.inner.queue.lock().unwrap_or_else(|e| e.into_inner());
            q.closing = true;
            handle_ref.inner.queue_cv.notify_all();
        }
        let _ = handle_ref.inner.shutdown_cancel.send(true);
        handle_ref.inner.space_notify.notify_waiters();

        {
            let mut gate = handle_ref.gate.lock().unwrap_or_else(|e| e.into_inner());
            while gate.count > 0 {
                gate = handle_ref
                    .quiesce_cv
                    .wait(gate)
                    .unwrap_or_else(|e| e.into_inner());
            }
        }

        // All in-flight host calls have returned and future calls are gated off.
        let eps: Vec<Arc<EndpointEntry>> = handle_ref
            .inner
            .endpoints
            .lock()
            .map(|mut map| map.drain().map(|(_, v)| v).collect())
            .unwrap_or_default();
        for ep in eps {
            close_endpoint_entry(&handle_ref.inner, &ep);
        }
        if let Ok(mut rt_guard) = handle_ref.inner.tokio_rt.lock()
            && let Some(rt) = rt_guard.take()
        {
            rt.shutdown_timeout(Duration::from_secs(5));
        }

        let boxed = unsafe { Box::from_raw(runtime as *mut RuntimeHandle) };
        drop(boxed);
    }));
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_generate_seed(out_seed_32: *mut u8) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        if out_seed_32.is_null() {
            set_last_error("out_seed_32 pointer must not be null");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        match RpkIdentity::generate() {
            Ok(id) => {
                let dst = unsafe { slice::from_raw_parts_mut(out_seed_32, 32) };
                dst.copy_from_slice(id.seed_bytes());
                CULTNET_QUIC_OK
            }
            Err(e) => {
                set_last_error(e.to_string());
                CULTNET_QUIC_ERR_INTERNAL_BASE
            }
        }
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_peer_id_from_seed(
    seed_32: *const u8,
    out_peer_id_32: *mut u8,
    out_spki_der_44: *mut u8,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        if seed_32.is_null() || out_peer_id_32.is_null() {
            set_last_error("seed_32 and out_peer_id_32 pointers must not be null");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        let mut seed = [0u8; 32];
        let src = unsafe { slice::from_raw_parts(seed_32, 32) };
        seed.copy_from_slice(src);
        let identity = match RpkIdentity::from_seed(seed) {
            Ok(id) => id,
            Err(e) => {
                set_last_error(e.to_string());
                return CULTNET_QUIC_ERR_BAD_ARGUMENT;
            }
        };
        let out_pid = unsafe { slice::from_raw_parts_mut(out_peer_id_32, 32) };
        out_pid.copy_from_slice(identity.peer_id().as_bytes());
        if !out_spki_der_44.is_null() {
            let out_spki = unsafe { slice::from_raw_parts_mut(out_spki_der_44, ED25519_SPKI_LEN) };
            out_spki.copy_from_slice(identity.spki_der());
        }
        CULTNET_QUIC_OK
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_endpoint_open(
    runtime: *mut c_void,
    bind_addr_utf8: *const c_char,
    seed_32: *const u8,
    flags: u32,
    trust_mode: u32,
    allow_list_peer_ids: *const u8,
    allow_list_count: i32,
    out_endpoint_id: *mut u64,
    out_bound_port: *mut u16,
    alpn_utf8: *const c_char,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if out_endpoint_id.is_null() || seed_32.is_null() || allow_list_count < 0 {
            set_last_error("invalid endpoint_open arguments");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        if allow_list_count > 0 && allow_list_peer_ids.is_null() {
            set_last_error("allow_list_peer_ids pointer must not be null when allow_list_count > 0");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        unsafe { *out_endpoint_id = 0 };
        if !out_bound_port.is_null() {
            unsafe { *out_bound_port = 0 };
        }

        let bind_str = if bind_addr_utf8.is_null() {
            "0.0.0.0:0"
        } else {
            match cstr_to_str(bind_addr_utf8) {
                Ok(s) if !s.trim().is_empty() => s.trim(),
                Ok(_) => "0.0.0.0:0",
                Err(code) => {
                    set_last_error("invalid UTF-8 bind address");
                    return code;
                }
            }
        };
        let bind_addr: SocketAddr = match bind_str.parse() {
            Ok(addr) => addr,
            Err(e) => {
                set_last_error(format!("invalid bind address '{bind_str}': {e}"));
                return CULTNET_QUIC_ERR_BAD_ARGUMENT;
            }
        };

        let mut config = QuicConfig::default();
        if !alpn_utf8.is_null() {
            let alpn = match cstr_to_str(alpn_utf8) {
                Ok(s) => s.trim(),
                Err(code) => {
                    set_last_error("invalid UTF-8 ALPN");
                    return code;
                }
            };
            if !alpn.is_empty() {
                if alpn.len() > 255 {
                    set_last_error("ALPN exceeds maximum length of 255 UTF-8 bytes");
                    return CULTNET_QUIC_ERR_BAD_ARGUMENT;
                }
                config.alpn = alpn.as_bytes().to_vec();
            }
        }

        let mut seed = [0u8; 32];
        seed.copy_from_slice(unsafe { slice::from_raw_parts(seed_32, 32) });
        let identity = match RpkIdentity::from_seed(seed) {
            Ok(id) => Arc::new(id),
            Err(e) => {
                set_last_error(e.to_string());
                return CULTNET_QUIC_ERR_BAD_ARGUMENT;
            }
        };

        let trust = match trust_mode {
            CULTNET_QUIC_TRUST_ALLOW_LIST => {
                let count = allow_list_count as usize;
                let Some(byte_len) = count
                    .checked_mul(32)
                    .filter(|&len| len <= isize::MAX as usize)
                else {
                    set_last_error("allow_list_count overflows byte length");
                    return CULTNET_QUIC_ERR_BAD_ARGUMENT;
                };
                if count > MAX_ALLOW_LIST_COUNT {
                    set_last_error(format!(
                        "allow_list_count {count} exceeds maximum {MAX_ALLOW_LIST_COUNT}"
                    ));
                    return CULTNET_QUIC_ERR_BAD_ARGUMENT;
                }
                let mut peers = Vec::new();
                if count > 0 {
                    if peers.try_reserve_exact(count).is_err() {
                        set_last_error("allow_list_count allocation failed");
                        return CULTNET_QUIC_ERR_BAD_ARGUMENT;
                    }
                    let raw = unsafe { slice::from_raw_parts(allow_list_peer_ids, byte_len) };
                    for &pid in raw.as_chunks::<32>().0 {
                        peers.push(PeerId::from_bytes(pid));
                    }
                }
                TrustPolicy::allow_list(peers)
            }
            CULTNET_QUIC_TRUST_ALLOW_ANY_RPK => TrustPolicy::allow_any_rpk_insecure_opt_in(),
            _ => {
                set_last_error(format!("unknown trust_mode {trust_mode}"));
                return CULTNET_QUIC_ERR_BAD_ARGUMENT;
            }
        };

        let enable_server = (flags & CULTNET_QUIC_ENDPOINT_ENABLE_SERVER) != 0;

        let bind_res = {
            let rt_guard = guard.inner.tokio_rt.lock().unwrap_or_else(|e| e.into_inner());
            let Some(ref rt) = *rt_guard else {
                return CULTNET_QUIC_ERR_BAD_CALL;
            };
            let _enter = rt.enter();
            if enable_server {
                QuicEndpoint::bind_dual(bind_addr, identity, trust.clone(), trust.clone(), config)
            } else {
                QuicEndpoint::bind_client(bind_addr, identity, trust.clone(), config)
            }
        };

        let endpoint = match bind_res {
            Ok(ep) => ep,
            Err(e) => {
                set_last_error(e.to_string());
                return CULTNET_QUIC_ERR_INTERNAL_BASE - 1;
            }
        };
        let bound_port = match endpoint.local_addr() {
            Ok(addr) => addr.port(),
            Err(e) => {
                endpoint.close(0, b"local_addr failed");
                set_last_error(e.to_string());
                return CULTNET_QUIC_ERR_INTERNAL_BASE - 2;
            }
        };

        let endpoint_id = guard.inner.next_id();
        let (cancel_tx, mut cancel_rx) = watch::channel(false);
        let ep_entry = Arc::new(EndpointEntry {
            endpoint_id,
            endpoint: endpoint.clone(),
            client_trust: trust,
            cancel_tx,
            state: Mutex::new(EndpointLifecycleState::default()),
        });
        if let Ok(mut eps) = guard.inner.endpoints.lock() {
            eps.insert(endpoint_id, Arc::clone(&ep_entry));
        }

        if enable_server {
            let inner_clone = Arc::clone(&guard.inner);
            let ep_clone = Arc::clone(&ep_entry);
            let handshake_sem = Arc::new(Semaphore::new(MAX_CONCURRENT_HANDSHAKES));
            spawn_on_runtime(&guard.inner, async move {
                loop {
                    tokio::select! {
                        incoming_opt = ep_clone.endpoint.accept_incoming() => {
                            let Some(incoming) = incoming_opt else {
                                break;
                            };
                            let (ep_closed, at_conn_cap) = ep_clone
                                .state
                                .lock()
                                .map(|s| (s.closed, s.connections.len() >= MAX_ENDPOINT_CONNECTIONS))
                                .unwrap_or((true, true));
                            if ep_closed {
                                incoming.refuse();
                                break;
                            }
                            if at_conn_cap || inner_clone.is_lifecycle_queue_saturated() {
                                incoming.refuse();
                                continue;
                            }
                            let Ok(permit) = handshake_sem.clone().try_acquire_owned() else {
                                incoming.refuse();
                                continue;
                            };
                            let inner_hs = Arc::clone(&inner_clone);
                            let ep_hs = Arc::clone(&ep_clone);
                            spawn_on_runtime(&inner_clone, async move {
                                let hs_res = tokio::time::timeout(
                                    HANDSHAKE_TIMEOUT,
                                    QuicEndpoint::finish_incoming(incoming),
                                )
                                .await;
                                drop(permit);
                                let Ok(Ok(quic_conn)) = hs_res else {
                                    // Timed out or rejected inbound handshake (e.g. allowlist / bad RPK).
                                    return;
                                };
                                let (_conn_id, conn_entry) = {
                                    let mut ep_state = ep_hs.state.lock().unwrap_or_else(|e| e.into_inner());
                                    if ep_state.closed || ep_state.connections.len() >= MAX_ENDPOINT_CONNECTIONS {
                                        quic_conn.close(1, b"server busy");
                                        return;
                                    }
                                    let remote_pid = quic_conn.remote_peer_id();
                                    if !ep_hs.client_trust.is_allowed(remote_pid) {
                                        quic_conn.close(0, b"peer trust revoked");
                                        return;
                                    }
                                    let conn_id = inner_hs.next_id();
                                    let remote_spki = quic_conn.remote_spki_der().to_vec();
                                    if !inner_hs.try_push_lifecycle_event(
                                        CultNetQuicEvent {
                                            event_type: CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
                                            flags: CULTNET_QUIC_FLAG_NONE,
                                            endpoint_id: ep_hs.endpoint_id,
                                            connection_id: conn_id,
                                            stream_id: 0,
                                            code: 0,
                                            payload_length: remote_spki.len() as i32,
                                            reserved: 0,
                                            peer_id: *remote_pid.as_bytes(),
                                        },
                                        remote_spki,
                                    ) {
                                        quic_conn.close(1, b"lifecycle queue saturated");
                                        return;
                                    }
                                    let (conn_cancel_tx, _) = watch::channel(false);
                                    let conn_entry = Arc::new(ConnectionEntry {
                                        endpoint_id: ep_hs.endpoint_id,
                                        connection_id: conn_id,
                                        endpoint_entry: Arc::clone(&ep_hs),
                                        conn: Mutex::new(Some(quic_conn.clone())),
                                        peer_id: Mutex::new(Some(remote_pid)),
                                        cancel_tx: conn_cancel_tx,
                                        state: Mutex::new(ConnectionLifecycleState::default()),
                                    });
                                    ep_state.connections.insert(conn_id);
                                    if let Ok(mut conns) = inner_hs.connections.lock() {
                                        conns.insert(conn_id, Arc::clone(&conn_entry));
                                    }
                                    (conn_id, conn_entry)
                                };
                                drive_connection(inner_hs, conn_entry, quic_conn).await;
                            });
                        }
                        res = cancel_rx.changed() => {
                            if res.is_err() || *cancel_rx.borrow() {
                                break;
                            }
                        }
                    }
                }
            });
        }

        unsafe { *out_endpoint_id = endpoint_id };
        if !out_bound_port.is_null() {
            unsafe { *out_bound_port = bound_port };
        }
        CULTNET_QUIC_OK
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_endpoint_set_peer_allowed(
    runtime: *mut c_void,
    endpoint_id: u64,
    peer_id_32: *const u8,
    allowed: i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if endpoint_id == 0 || peer_id_32.is_null() {
            set_last_error("invalid endpoint_id or null peer_id_32");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        let ep = guard
            .inner
            .endpoints
            .lock()
            .ok()
            .and_then(|map| map.get(&endpoint_id).cloned());
        let Some(ep) = ep else {
            set_last_error("unknown endpoint_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let mut pid = [0u8; 32];
        pid.copy_from_slice(unsafe { slice::from_raw_parts(peer_id_32, 32) });
        let target_peer = PeerId::from_bytes(pid);
        let is_allowed = allowed != 0;
        if ep.client_trust.set_peer_allowed(target_peer, is_allowed) {
            if !is_allowed {
                let conn_ids: Vec<u64> = ep
                    .state
                    .lock()
                    .map(|s| s.connections.iter().copied().collect())
                    .unwrap_or_default();
                let to_close: Vec<Arc<ConnectionEntry>> = {
                    let conns_guard = guard.inner.connections.lock().ok();
                    conn_ids
                        .into_iter()
                        .filter_map(|cid| conns_guard.as_ref().and_then(|m| m.get(&cid).cloned()))
                        .filter(|ce| {
                            ce.peer_id
                                .lock()
                                .ok()
                                .and_then(|p| *p)
                                .is_some_and(|p| p == target_peer)
                        })
                        .collect()
                };
                for ce in to_close {
                    emit_connection_shutdown_once(&guard.inner, &ce, 0, "peer trust revoked");
                }
            }
            CULTNET_QUIC_OK
        } else {
            set_last_error("endpoint trust policy is not an allowlist");
            CULTNET_QUIC_ERR_BAD_ARGUMENT
        }
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_endpoint_close(runtime: *mut c_void, endpoint_id: u64) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            return;
        };
        if endpoint_id == 0 {
            return;
        }
        let ep = guard
            .inner
            .endpoints
            .lock()
            .ok()
            .and_then(|map| map.get(&endpoint_id).cloned());
        if let Some(ep) = ep {
            close_endpoint_entry(&guard.inner, &ep);
        }
    }));
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_connection_open(
    runtime: *mut c_void,
    endpoint_id: u64,
    remote_addr_utf8: *const c_char,
    server_name_utf8: *const c_char,
    expected_peer_id_32: *const u8,
    out_connection_id: *mut u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if endpoint_id == 0 || out_connection_id.is_null() {
            set_last_error("invalid endpoint_id or null out_connection_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        unsafe { *out_connection_id = 0 };

        let remote_str = match cstr_to_str(remote_addr_utf8) {
            Ok(s) => s.trim(),
            Err(code) => {
                set_last_error("invalid or null remote address");
                return code;
            }
        };
        let remote_addr: SocketAddr = match remote_str.parse() {
            Ok(addr) => addr,
            Err(e) => {
                set_last_error(format!("invalid remote address '{remote_str}': {e}"));
                return CULTNET_QUIC_ERR_BAD_ARGUMENT;
            }
        };
        let server_name = if server_name_utf8.is_null() {
            "cultnet.local".to_string()
        } else {
            match cstr_to_str(server_name_utf8) {
                Ok(s) if !s.trim().is_empty() => s.trim().to_string(),
                Ok(_) => "cultnet.local".to_string(),
                Err(code) => {
                    set_last_error("invalid UTF-8 server_name");
                    return code;
                }
            }
        };
        let expected_peer = if expected_peer_id_32.is_null() {
            None
        } else {
            let mut pid = [0u8; 32];
            pid.copy_from_slice(unsafe { slice::from_raw_parts(expected_peer_id_32, 32) });
            Some(PeerId::from_bytes(pid))
        };

        if guard.inner.is_lifecycle_queue_saturated() {
            set_last_error("lifecycle event queue saturated");
            return CULTNET_QUIC_ERR_BACKPRESSURE;
        }
        let ep = guard
            .inner
            .endpoints
            .lock()
            .ok()
            .and_then(|map| map.get(&endpoint_id).cloned());
        let Some(ep) = ep else {
            set_last_error("unknown endpoint_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let (conn_id, conn_entry, mut cancel_rx) = {
            let mut ep_state = ep.state.lock().unwrap_or_else(|e| e.into_inner());
            if ep_state.closed {
                set_last_error("endpoint is closed");
                return CULTNET_QUIC_ERR_BAD_CALL;
            }
            if ep_state.connections.len() >= MAX_ENDPOINT_CONNECTIONS {
                set_last_error("endpoint connection limit reached");
                return CULTNET_QUIC_ERR_BACKPRESSURE;
            }
            let conn_id = guard.inner.next_id();
            let (cancel_tx, cancel_rx) = watch::channel(false);
            let conn_entry = Arc::new(ConnectionEntry {
                endpoint_id,
                connection_id: conn_id,
                endpoint_entry: Arc::clone(&ep),
                conn: Mutex::new(None),
                peer_id: Mutex::new(None),
                cancel_tx,
                state: Mutex::new(ConnectionLifecycleState::default()),
            });
            ep_state.connections.insert(conn_id);
            if let Ok(mut conns) = guard.inner.connections.lock() {
                conns.insert(conn_id, Arc::clone(&conn_entry));
            }
            (conn_id, conn_entry, cancel_rx)
        };

        let inner_clone = Arc::clone(&guard.inner);
        let ep_clone = Arc::clone(&ep);
        let entry_clone = Arc::clone(&conn_entry);
        spawn_on_runtime(&guard.inner, async move {
            let connect_res = tokio::select! {
                res = tokio::time::timeout(
                    HANDSHAKE_TIMEOUT,
                    ep_clone.endpoint.connect(remote_addr, &server_name, expected_peer),
                ) => Some(res),
                changed = cancel_rx.changed() => {
                    let _ = changed;
                    None
                }
            };
            match connect_res {
                None => {
                    emit_connection_shutdown_once(&inner_clone, &entry_clone, 0, "closed locally");
                }
                Some(Err(_elapsed)) => {
                    emit_connection_shutdown_once(
                        &inner_clone,
                        &entry_clone,
                        1,
                        "connection handshake timed out",
                    );
                }
                Some(Ok(Err(err))) => {
                    let reason = err.to_string();
                    emit_connection_shutdown_once(&inner_clone, &entry_clone, 1, &reason);
                }
                Some(Ok(Ok(quic_conn))) => {
                    {
                        let conn_state = entry_clone.state.lock().unwrap_or_else(|e| e.into_inner());
                        if *cancel_rx.borrow() || conn_state.shutdown_emitted {
                            drop(conn_state);
                            quic_conn.close(0, b"closed locally");
                            emit_connection_shutdown_once(
                                &inner_clone,
                                &entry_clone,
                                0,
                                "closed locally",
                            );
                            return;
                        }
                        let remote_pid = quic_conn.remote_peer_id();
                        let remote_spki = quic_conn.remote_spki_der().to_vec();
                        if let Ok(mut g) = entry_clone.conn.lock() {
                            *g = Some(quic_conn.clone());
                        }
                        if let Ok(mut p) = entry_clone.peer_id.lock() {
                            *p = Some(remote_pid);
                        }
                        if expected_peer.is_none() && !ep_clone.endpoint.is_peer_allowed(remote_pid) {
                            drop(conn_state);
                            quic_conn.close(0, b"peer trust revoked");
                            emit_connection_shutdown_once(
                                &inner_clone,
                                &entry_clone,
                                0,
                                "peer trust revoked",
                            );
                            return;
                        }
                        if !inner_clone.try_push_lifecycle_event(
                            CultNetQuicEvent {
                                event_type: CULTNET_QUIC_EVENT_CONNECTION_CONNECTED,
                                flags: CULTNET_QUIC_FLAG_NONE,
                                endpoint_id,
                                connection_id: conn_id,
                                stream_id: 0,
                                code: 0,
                                payload_length: remote_spki.len() as i32,
                                reserved: 0,
                                peer_id: *remote_pid.as_bytes(),
                            },
                            remote_spki,
                        ) {
                            drop(conn_state);
                            quic_conn.close(1, b"lifecycle queue saturated");
                            emit_connection_shutdown_once(
                                &inner_clone,
                                &entry_clone,
                                1,
                                "lifecycle queue saturated",
                            );
                            return;
                        }
                    }
                    drive_connection(inner_clone, entry_clone, quic_conn).await;
                }
            }
        });

        unsafe { *out_connection_id = conn_id };
        CULTNET_QUIC_OK
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_connection_close(
    runtime: *mut c_void,
    connection_id: u64,
    error_code: u64,
    reason_utf8: *const c_char,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            return;
        };
        if connection_id == 0 {
            return;
        }
        let reason = if reason_utf8.is_null() {
            "closed"
        } else {
            cstr_to_str(reason_utf8).unwrap_or("closed")
        };
        let entry = guard
            .inner
            .connections
            .lock()
            .ok()
            .and_then(|map| map.get(&connection_id).cloned());
        if let Some(entry) = entry {
            emit_connection_shutdown_once(&guard.inner, &entry, error_code, reason);
        }
    }));
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_connection_max_datagram_size(
    runtime: *mut c_void,
    connection_id: u64,
    out_max_size: *mut i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if connection_id == 0 || out_max_size.is_null() {
            set_last_error("invalid connection_id or null out_max_size");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        unsafe { *out_max_size = 0 };
        let entry = guard
            .inner
            .connections
            .lock()
            .ok()
            .and_then(|map| map.get(&connection_id).cloned());
        let Some(entry) = entry else {
            set_last_error("unknown connection_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let conn_opt = entry.conn.lock().ok().and_then(|g| g.clone());
        let Some(conn) = conn_opt else {
            set_last_error("connection handshake has not completed");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        match conn.max_datagram_size() {
            Some(max) => {
                unsafe { *out_max_size = max.min(i32::MAX as usize) as i32 };
                CULTNET_QUIC_OK
            }
            None => {
                set_last_error("RFC 9221 datagrams unavailable on this connection");
                CULTNET_QUIC_ERR_INTERNAL_BASE - 3
            }
        }
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_connection_send_datagram(
    runtime: *mut c_void,
    connection_id: u64,
    payload: *const u8,
    length: i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if connection_id == 0 || length < 0 || (length > 0 && payload.is_null()) {
            set_last_error("invalid send_datagram arguments");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        let entry = guard
            .inner
            .connections
            .lock()
            .ok()
            .and_then(|map| map.get(&connection_id).cloned());
        let Some(entry) = entry else {
            set_last_error("unknown connection_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let conn_opt = entry.conn.lock().ok().and_then(|g| g.clone());
        let Some(conn) = conn_opt else {
            set_last_error("connection handshake has not completed");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let bytes = if length == 0 {
            Bytes::new()
        } else {
            Bytes::copy_from_slice(unsafe { slice::from_raw_parts(payload, length as usize) })
        };
        match conn.send_datagram(bytes) {
            Ok(()) => CULTNET_QUIC_OK,
            Err(e @ crate::error::CultNetQuicError::DatagramTooLarge { .. }) => {
                set_last_error(e.to_string());
                CULTNET_QUIC_ERR_BAD_ARGUMENT
            }
            Err(e) => {
                set_last_error(e.to_string());
                CULTNET_QUIC_ERR_INTERNAL_BASE - 4
            }
        }
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_stream_open(
    runtime: *mut c_void,
    connection_id: u64,
    bidirectional: i32,
    out_stream_id: *mut u64,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if connection_id == 0 || out_stream_id.is_null() {
            set_last_error("invalid connection_id or null out_stream_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        unsafe { *out_stream_id = 0 };

        if guard.inner.is_lifecycle_queue_saturated() {
            set_last_error("lifecycle event queue saturated");
            return CULTNET_QUIC_ERR_BACKPRESSURE;
        }
        let entry = guard
            .inner
            .connections
            .lock()
            .ok()
            .and_then(|map| map.get(&connection_id).cloned());
        let Some(conn_entry) = entry else {
            set_last_error("unknown connection_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let conn_opt = conn_entry.conn.lock().ok().and_then(|g| g.clone());
        let Some(quic_conn) = conn_opt else {
            set_last_error("connection handshake has not completed");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };

        let (stream_id, stream_entry, rx, cancel_rx) = {
            let mut conn_state = conn_entry.state.lock().unwrap_or_else(|e| e.into_inner());
            if conn_state.shutdown_emitted {
                set_last_error("connection is closed");
                return CULTNET_QUIC_ERR_BAD_CALL;
            }
            let stream_id = guard.inner.next_id();
            let (tx, rx) = mpsc::channel::<StreamOutboundWrite>(MAX_STREAM_OUTBOUND_QUEUE);
            let (cancel_tx, cancel_rx) = watch::channel(false);
            let (local_close_tx, _) = watch::channel(false);
            let stream_entry = Arc::new(StreamEntry {
                endpoint_id: conn_entry.endpoint_id,
                connection_id,
                stream_id,
                conn_entry: Arc::clone(&conn_entry),
                tx: Mutex::new(Some(tx)),
                outbound_bytes: Arc::new(AtomicUsize::new(0)),
                closed_emitted: AtomicBool::new(false),
                local_close_tx,
                abort_code: AtomicU64::new(0),
                cancel_tx,
            });
            conn_state
                .streams
                .insert(stream_id, Arc::clone(&stream_entry));
            if let Ok(mut streams) = guard.inner.streams.lock() {
                streams.insert(stream_id, Arc::clone(&stream_entry));
            }
            (stream_id, stream_entry, rx, cancel_rx)
        };

        let inner_clone = Arc::clone(&guard.inner);
        let is_bidi = bidirectional != 0;
        spawn_on_runtime(&guard.inner, async move {
            if is_bidi {
                match quic_conn.open_bi().await {
                    Ok((send, recv)) => {
                        drive_stream(
                            inner_clone,
                            stream_entry,
                            Some(send),
                            Some(recv),
                            Some(rx),
                            cancel_rx,
                        )
                        .await;
                    }
                    Err(_) => {
                        emit_stream_closed_once(&inner_clone, &stream_entry, 1);
                    }
                }
            } else {
                match quic_conn.open_uni().await {
                    Ok(send) => {
                        drive_stream(
                            inner_clone,
                            stream_entry,
                            Some(send),
                            None,
                            Some(rx),
                            cancel_rx,
                        )
                        .await;
                    }
                    Err(_) => {
                        emit_stream_closed_once(&inner_clone, &stream_entry, 1);
                    }
                }
            }
        });

        unsafe { *out_stream_id = stream_id };
        CULTNET_QUIC_OK
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_stream_send(
    runtime: *mut c_void,
    stream_id: u64,
    payload: *const u8,
    length: i32,
    fin: i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if stream_id == 0 || length < 0 || (length > 0 && payload.is_null()) {
            set_last_error("invalid stream_send arguments");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        let stream_entry = guard
            .inner
            .streams
            .lock()
            .ok()
            .and_then(|map| map.get(&stream_id).cloned());
        let Some(stream_entry) = stream_entry else {
            set_last_error("unknown or closed stream_id");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        let data_len = length as usize;
        if data_len > MAX_STREAM_OUTBOUND_BYTES {
            set_last_error(format!(
                "stream send payload ({data_len} bytes) exceeds MAX_STREAM_OUTBOUND_BYTES ({MAX_STREAM_OUTBOUND_BYTES} bytes)"
            ));
            return CULTNET_QUIC_ERR_BAD_ARGUMENT;
        }
        let mut tx_guard = stream_entry.tx.lock().unwrap_or_else(|e| e.into_inner());
        let Some(ref tx) = *tx_guard else {
            set_last_error("cannot send on closed, FIN-finished, or inbound unidirectional stream");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if data_len > 0
            && stream_entry
                .outbound_bytes
                .fetch_update(Ordering::AcqRel, Ordering::Acquire, |cur| {
                    cur.checked_add(data_len)
                        .filter(|&next| next <= MAX_STREAM_OUTBOUND_BYTES)
                })
                .is_err()
        {
            return CULTNET_QUIC_ERR_BACKPRESSURE;
        }
        let reservation = OutboundBytesReservation {
            counter: Arc::clone(&stream_entry.outbound_bytes),
            bytes: data_len,
        };
        let data = if data_len == 0 {
            Bytes::new()
        } else {
            Bytes::copy_from_slice(unsafe { slice::from_raw_parts(payload, data_len) })
        };
        let send_fin = fin != 0;
        match tx.try_send(StreamOutboundWrite {
            data,
            fin: send_fin,
            _reservation: reservation,
        }) {
            Ok(()) => {
                if send_fin {
                    *tx_guard = None;
                }
                CULTNET_QUIC_OK
            }
            Err(mpsc::error::TrySendError::Full(_)) => CULTNET_QUIC_ERR_BACKPRESSURE,
            Err(mpsc::error::TrySendError::Closed(_)) => {
                *tx_guard = None;
                set_last_error("stream send channel closed");
                CULTNET_QUIC_ERR_BAD_CALL
            }
        }
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_stream_close(
    runtime: *mut c_void,
    stream_id: u64,
    error_code: u64,
) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            return;
        };
        if stream_id == 0 {
            return;
        }
        let stream_entry = guard
            .inner
            .streams
            .lock()
            .ok()
            .and_then(|mut map| map.remove(&stream_id));
        if let Some(entry) = stream_entry {
            if error_code == 0 {
                // Graceful close: drop tx so drive_stream_send drains all queued writes + FIN.
                if let Ok(mut tx_guard) = entry.tx.lock() {
                    *tx_guard = None;
                }
                let _ = entry.local_close_tx.send(true);
            } else {
                let wire_code = VarInt::from_u64(error_code).unwrap_or(VarInt::MAX).into_inner();
                entry.abort_code.store(wire_code, Ordering::Release);
                let _ = entry.cancel_tx.send(true);
                if let Ok(mut tx_guard) = entry.tx.lock() {
                    *tx_guard = None;
                }
                emit_stream_closed_once(&guard.inner, &entry, wire_code);
            }
        }
    }));
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_next_event(
    runtime: *mut c_void,
    timeout_ms: i32,
    out_event: *mut CultNetQuicEvent,
    payload: *mut u8,
    payload_capacity: i32,
    out_required: *mut i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        clear_last_error();
        let Some(guard) = (unsafe { enter_runtime(runtime) }) else {
            set_last_error("invalid or closed runtime handle");
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if out_event.is_null() || payload_capacity < 0 || (payload_capacity > 0 && payload.is_null())
        {
            set_last_error("invalid next_event arguments");
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        if !out_required.is_null() {
            unsafe { *out_required = 0 };
        }

        let deadline = if timeout_ms > 0 {
            Some(Instant::now() + Duration::from_millis(timeout_ms as u64))
        } else {
            None
        };

        let mut q = guard.inner.queue.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            if let Some(front) = q.events.front() {
                let needed = front.payload.len();
                if !out_required.is_null() {
                    unsafe { *out_required = needed as i32 };
                }
                if needed > payload_capacity as usize {
                    return CULTNET_QUIC_BUFFER_TOO_SMALL;
                }
                let popped = q.events.pop_front().expect("checked front");
                let mut hdr = popped.header;
                hdr.payload_length = needed as i32;
                unsafe { *out_event = hdr };
                if needed > 0 {
                    let dst = unsafe { slice::from_raw_parts_mut(payload, needed) };
                    dst.copy_from_slice(&popped.payload);
                }
                match popped.kind {
                    EventQueueKind::Data => {
                        q.data_event_count = q.data_event_count.saturating_sub(1);
                        let cid = popped.header.connection_id;
                        if let Some(cnt) = q.per_conn_data_events.get_mut(&cid) {
                            *cnt = cnt.saturating_sub(1);
                            if *cnt == 0 {
                                q.per_conn_data_events.remove(&cid);
                            }
                        }
                        guard.inner.space_notify.notify_waiters();
                    }
                    EventQueueKind::LifecycleNewWork => {
                        q.new_work_lifecycle_count = q.new_work_lifecycle_count.saturating_sub(1);
                    }
                    EventQueueKind::LifecycleTerminal => {}
                }
                return CULTNET_QUIC_EVENT_DELIVERED;
            }

            if q.closing {
                return CULTNET_QUIC_OK;
            }
            if timeout_ms == 0 {
                return CULTNET_QUIC_OK;
            }
            if let Some(dl) = deadline {
                let now = Instant::now();
                if now >= dl {
                    return CULTNET_QUIC_OK;
                }
                let (next_q, wait_res) = guard
                    .inner
                    .queue_cv
                    .wait_timeout(q, dl - now)
                    .unwrap_or_else(|e| e.into_inner());
                q = next_q;
                if wait_res.timed_out() && q.events.is_empty() {
                    return CULTNET_QUIC_OK;
                }
            } else {
                q = guard
                    .inner
                    .queue_cv
                    .wait(q)
                    .unwrap_or_else(|e| e.into_inner());
            }
        }
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn cultnet_quic_last_error(
    runtime: *mut c_void,
    destination: *mut c_char,
    capacity: i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(_guard) = (unsafe { enter_runtime(runtime) }) else {
            return CULTNET_QUIC_ERR_BAD_CALL;
        };
        if destination.is_null() || capacity <= 0 {
            return CULTNET_QUIC_ERR_BAD_CALL;
        }
        let msg = get_last_error();
        let bytes = msg.as_bytes();
        let copy_len = bytes.len().min((capacity as usize).saturating_sub(1));
        let dst = unsafe { slice::from_raw_parts_mut(destination as *mut u8, capacity as usize) };
        if copy_len > 0 {
            dst[..copy_len].copy_from_slice(&bytes[..copy_len]);
        }
        dst[copy_len] = 0;
        copy_len as i32
    }))
    .unwrap_or(CULTNET_QUIC_ERR_INTERNAL_BASE)
}
