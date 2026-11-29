//! The RUDP subscription client against a scripted peer (a real RUDP session on a loopback socket that replays the
//! C#-written `database-subscription` vector), and against a live C# subscription server when asked to.

use cultmesh_rs::{
    CultMeshRudpSubscriptionClient, CultMeshRudpSubscriptionOptions, CultMeshSubscriptionEvent, MemberRows, NoMembersReason,
    RowChange,
};
use cultnet_rs::{
    CultNetErrorCode, CultNetMessage, CultNetRudpSocketMode, CultNetRudpSocketTransportConnection,
    CultNetRudpSocketTransportOptions, CultNetSchemaDescriptor, CultNetSchemaKind, CultNetSchemaMember, CultNetWireContract,
    DatabaseChangeKind, Selection, decode_cultnet_message_from_slice, decode_rudp_packet, encode_cultnet_message_to_vec,
};
use pretty_assertions::assert_eq;
use std::net::{SocketAddr, UdpSocket};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{self, Receiver, Sender, SyncSender};
use std::sync::{Arc, Condvar, Mutex, OnceLock, Weak};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

enum PeerCommand {
    Send(Vec<u8>),
    /// Ends the session and waits for a new Connect.
    Disconnect,
    /// Reads nothing and answers nothing (no pong, no ack) until `Disconnect`: a peer that died without a goodbye.
    Stall,
    /// Between sessions, reads and answers no Connect, but reports each one it sees, until `Disconnect`: a peer that
    /// is unreachable while a client tries to reconnect.
    Refuse,
    Stop,
}

/// What the peer's thread says about itself, so a test waits for a fact and not for a sleep.
#[derive(Debug, PartialEq, Eq)]
enum PeerEvent {
    /// `Stall` has taken effect: the peer reads nothing from now on.
    Stalled,
    /// `Refuse` has taken effect: no Connect sent from now on is answered.
    Refusing,
    /// A Connect arrived while refusing.
    ConnectSeen,
    /// The client ended the session and said why.
    Goodbye(Vec<u8>),
}

/// A peer that accepts RUDP connects on a loopback socket and reports every schema message it receives.
struct Peer {
    addr: SocketAddr,
    commands: Sender<PeerCommand>,
    received: Receiver<CultNetMessage>,
    events: Receiver<PeerEvent>,
    thread: Option<JoinHandle<()>>,
}

impl Peer {
    fn start() -> Self {
        let socket = UdpSocket::bind("127.0.0.1:0").unwrap();
        let addr = socket.local_addr().unwrap();
        let (commands, command_rx) = mpsc::channel();
        let (received_tx, received) = mpsc::channel();
        let (event_tx, events) = mpsc::channel();
        let thread = thread::spawn(move || serve(socket, command_rx, received_tx, event_tx));
        Self { addr, commands, received, events, thread: Some(thread) }
    }

    fn send(&self, message: &CultNetMessage) {
        let payload = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0).unwrap();
        self.commands.send(PeerCommand::Send(payload)).unwrap();
    }

    fn send_raw(&self, payload: Vec<u8>) {
        self.commands.send(PeerCommand::Send(payload)).unwrap();
    }

    /// Returns once the peer's thread has entered the stall, so what the test does next meets a peer that is
    /// silent, not one that has not yet read the command.
    fn stall(&self) {
        self.commands.send(PeerCommand::Stall).unwrap();
        self.expect(PeerEvent::Stalled);
    }

    fn expect(&self, expected: PeerEvent) {
        let event = self.events.recv_timeout(Duration::from_secs(5)).expect("the peer reported an event");
        assert_eq!(event, expected);
    }

    /// Returns once the peer is refusing Connects, so none sent after it returns is answered.
    fn refuse_connects(&self) {
        self.commands.send(PeerCommand::Refuse).unwrap();
        self.expect(PeerEvent::Refusing);
    }

    fn disconnect(&self) {
        self.commands.send(PeerCommand::Disconnect).unwrap();
    }

    fn next(&self) -> CultNetMessage {
        self.received.recv_timeout(Duration::from_secs(5)).expect("the peer received a message")
    }

    fn subscribe_id(&self) -> (String, String) {
        match self.next() {
            CultNetMessage::DatabaseSubscribeV1 { message_id, subscription_id, include_snapshot, .. } => {
                assert!(include_snapshot);
                (message_id, subscription_id)
            }
            other => panic!("expected a subscribe, got {other:?}"),
        }
    }
}

impl Drop for Peer {
    fn drop(&mut self) {
        let _ = self.commands.send(PeerCommand::Stop);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

fn serve(
    socket: UdpSocket,
    commands: Receiver<PeerCommand>,
    received: Sender<CultNetMessage>,
    events: Sender<PeerEvent>,
) {
    socket.set_read_timeout(Some(Duration::from_millis(2))).unwrap();
    'sessions: loop {
        // The client's connection id is its own epoch: read it from the Connect before the session exists.
        let mut wire = vec![0_u8; 65_535];
        let (length, _) = loop {
            match commands.try_recv() {
                Ok(PeerCommand::Stop) | Err(mpsc::TryRecvError::Disconnected) => return,
                Ok(PeerCommand::Refuse) => {
                    let _ = events.send(PeerEvent::Refusing);
                    loop {
                        match commands.try_recv() {
                            Ok(PeerCommand::Stop) | Err(mpsc::TryRecvError::Disconnected) => return,
                            Ok(PeerCommand::Disconnect) => continue 'sessions,
                            _ => {}
                        }
                        if let Ok((length, _)) = socket.recv_from(&mut wire) {
                            if decode_rudp_packet(&wire[..length])
                                .is_ok_and(|packet| packet.packet_type == cultnet_rs::CultNetRudpPacketType::Connect)
                            {
                                let _ = events.send(PeerEvent::ConnectSeen);
                            }
                        }
                    }
                }
                _ => {}
            }
            if let Ok(found) = socket.peek_from(&mut wire) {
                break found;
            }
        };
        // Only a Connect starts a session; whatever else is waiting (a dead session's pings and resends) is dropped.
        let packet = match decode_rudp_packet(&wire[..length]) {
            Ok(packet) if packet.packet_type == cultnet_rs::CultNetRudpPacketType::Connect => packet,
            _ => {
                let _ = socket.recv_from(&mut wire);
                continue;
            }
        };
        let mut session = CultNetRudpSocketTransportConnection::new(CultNetRudpSocketTransportOptions {
            media_delivery: None,
            runtime_id: "scripted-peer".into(),
            socket: socket.try_clone().unwrap(),
            mode: CultNetRudpSocketMode::Server,
            remote_addr: None,
            connection_id: packet.connection_id,
            initial_sequence: Some(1),
            resend_delay_ms: 10,
            transport_id: None,
            max_payload_bytes: None,
            max_fragment_bytes: Some(1200),
            max_pending_reliable_packets: Some(1024),
            media_reliable_expire_after_ms: None,
            reconnect_policy: None,
        })
        .unwrap();
        let mut said_goodbye = false;
        loop {
            while let Ok(command) = commands.try_recv() {
                match command {
                    PeerCommand::Send(payload) => {
                        session.send("schema", payload).unwrap();
                    }
                    PeerCommand::Disconnect => {
                        session.disconnect(b"scripted-goodbye".to_vec()).unwrap();
                        continue 'sessions;
                    }
                    PeerCommand::Stall => {
                        let _ = events.send(PeerEvent::Stalled);
                        loop {
                            match commands.recv() {
                                Ok(PeerCommand::Disconnect) => continue 'sessions,
                                Ok(PeerCommand::Stop) | Err(_) => return,
                                Ok(_) => {}
                            }
                        }
                    }
                    PeerCommand::Refuse => {}
                    PeerCommand::Stop => return,
                }
            }
            while let Ok(Some(frame)) = session.receive_once() {
                if frame.channel_id == "schema" {
                    if let Ok(message) = decode_cultnet_message_from_slice(&frame.payload, CultNetWireContract::CultNetSchemaV0) {
                        let _ = received.send(message);
                    }
                }
            }
            if let Some(reason) = session.disconnect_reason().filter(|_| !said_goodbye) {
                said_goodbye = true;
                let _ = events.send(PeerEvent::Goodbye(reason.to_vec()));
            }
            session.poll_resends().unwrap();
        }
    }
}

fn options(peer: &Peer) -> CultMeshRudpSubscriptionOptions {
    let mut options = CultMeshRudpSubscriptionOptions::new(peer.addr, "subscription-test");
    options.poll_interval = Duration::from_millis(2);
    options.resend_delay_ms = 10;
    options
}

/// Options for a test that ends the session. The peer's goodbye is one unreliable datagram that may never arrive, so
/// `Disconnected` must come either from it or from the client's own idle timeout, which these options make short.
fn options_ending_sessions(peer: &Peer) -> CultMeshRudpSubscriptionOptions {
    let mut options = options(peer);
    options.keepalive_interval = Duration::from_millis(100);
    options.idle_timeout = Duration::from_millis(800);
    options
}

fn disconnect_reason(event: &CultMeshSubscriptionEvent) -> &str {
    match event {
        CultMeshSubscriptionEvent::Disconnected { reason } => reason,
        other => panic!("expected a disconnect, got {other:?}"),
    }
}

/// The C#-written session, one message per entry: subscribe, snapshot, a single change, a two-change commit (two
/// messages), a removal.
fn session() -> Vec<Vec<u8>> {
    use serde::Deserialize;
    let path = concat!(env!("CARGO_MANIFEST_DIR"), "/../../tests/vectors/database-subscription/session.msgpack");
    let bytes = std::fs::read(path).expect("the vector is committed");
    let mut cursor = std::io::Cursor::new(bytes.as_slice());
    let mut out = Vec::new();
    while (cursor.position() as usize) < bytes.len() {
        let start = cursor.position() as usize;
        let mut de = rmp_serde::Deserializer::new(&mut cursor);
        serde::de::IgnoredAny::deserialize(&mut de).expect("a msgpack value");
        out.push(bytes[start..cursor.position() as usize].to_vec());
    }
    out
}

fn decode(bytes: &[u8]) -> CultNetMessage {
    decode_cultnet_message_from_slice(bytes, CultNetWireContract::CultNetSchemaV0).unwrap()
}

fn vector_selection() -> Selection {
    match decode(&session()[0]) {
        CultNetMessage::DatabaseSubscribeV1 { selection, .. } => selection,
        other => panic!("{other:?}"),
    }
}

/// The vector's snapshot, answering `message_id`.
fn snapshot_answering(answered: &str) -> CultNetMessage {
    let mut message = decode(&session()[1]);
    let CultNetMessage::SnapshotResponseRawV1 { message_id, .. } = &mut message else { panic!("{message:?}") };
    *message_id = answered.into();
    message
}

fn change_part(message_id: &str, subscription: &str, commit: &str) -> CultNetMessage {
    CultNetMessage::DatabaseChangeRaw {
        message_id: message_id.into(),
        subscription_id: subscription.into(),
        change_kind: DatabaseChangeKind::Removed,
        document: None,
        record_key: Some("k".into()),
        schema_id: Some("note".into()),
        commit_id: Some(commit.into()),
        commit_count: Some(2),
    }
}

fn single_change(message_id: &str, subscription: &str) -> CultNetMessage {
    CultNetMessage::DatabaseChangeRaw {
        message_id: message_id.into(),
        subscription_id: subscription.into(),
        change_kind: DatabaseChangeKind::Removed,
        document: None,
        record_key: Some("k".into()),
        schema_id: Some("note".into()),
        commit_id: None,
        commit_count: None,
    }
}

/// The schema id and content hash every record of the vector names.
fn vector_schema() -> (String, String) {
    match decode(&session()[1]) {
        CultNetMessage::SnapshotResponseRawV1 { documents, .. } => {
            let document = &documents.expect("the vector snapshot has documents")[0];
            (document.schema_id.clone(), document.schema_content_hash.clone().expect("the vector names a hash"))
        }
        other => panic!("{other:?}"),
    }
}

fn member(slot: u32, name: &str) -> CultNetSchemaMember {
    CultNetSchemaMember {
        slot,
        name: name.into(),
        type_name: "string".into(),
        is_reference: false,
        is_many: false,
        target_schema_name: None,
        is_name: slot == 0,
        index_alias: None,
    }
}

fn vector_members() -> Vec<CultNetSchemaMember> {
    vec![member(0, "id"), member(1, "title")]
}

fn descriptor(schema_id: &str, hash: &str, members: Option<Vec<CultNetSchemaMember>>) -> CultNetSchemaDescriptor {
    CultNetSchemaDescriptor {
        schema_id: schema_id.into(),
        kind: CultNetSchemaKind::DocumentPayload,
        schema_version: None,
        document_type: None,
        title: None,
        wire_contracts: vec![CultNetWireContract::CultNetSchemaV0],
        content_hash: hash.into(),
        schema_json: None,
        members,
    }
}

/// The next message the peer receives, which must be a catalog request that asks for members: its id and schema ids.
fn catalog_request(peer: &Peer) -> (String, Vec<String>) {
    match peer.next() {
        CultNetMessage::SchemaCatalogRequest { message_id, include_members, schema_ids, .. } => {
            assert_eq!(include_members, Some(true));
            (message_id, schema_ids.expect("the request names the schemas it needs"))
        }
        other => panic!("expected a catalog request, got {other:?}"),
    }
}

fn answer_catalog(peer: &Peer, message_id: &str, schemas: Vec<CultNetSchemaDescriptor>) {
    peer.send(&CultNetMessage::SchemaCatalogResponse { message_id: message_id.into(), schemas });
}

/// Answers the next catalog request with the vector schema's rows.
fn serve_rows(peer: &Peer) {
    let (message_id, ids) = catalog_request(peer);
    let (schema_id, hash) = vector_schema();
    assert_eq!(ids, [schema_id.clone()]);
    answer_catalog(peer, &message_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
}

fn no_more_requests(peer: &Peer) {
    assert!(peer.received.recv_timeout(Duration::from_millis(200)).is_err(), "no further request");
}

fn served(rows: Vec<CultNetSchemaMember>) -> MemberRows {
    MemberRows::Served(rows.into())
}

/// A copy of the vector's first change message with its own id, naming `hash` when given.
fn change_naming(message_id: &str, hash: Option<&str>) -> CultNetMessage {
    let mut message = decode(&session()[2]);
    let CultNetMessage::DatabaseChangeRaw { message_id: id, document: Some(document), .. } = &mut message else {
        panic!("{message:?}")
    };
    *id = message_id.into();
    if let Some(hash) = hash {
        document.schema_content_hash = Some(hash.into());
    }
    message
}

fn commit_rows(event: &CultMeshSubscriptionEvent) -> Vec<&MemberRows> {
    match event {
        CultMeshSubscriptionEvent::Commit { changes, .. } => {
            changes.iter().map(|c| &c.record.as_ref().expect("a document").members).collect()
        }
        other => panic!("expected a commit, got {other:?}"),
    }
}

fn snapshot_rows(event: &CultMeshSubscriptionEvent) -> Vec<&MemberRows> {
    match event {
        CultMeshSubscriptionEvent::Snapshot { documents, .. } => documents.iter().map(|d| &d.members).collect(),
        other => panic!("expected a snapshot, got {other:?}"),
    }
}

/// Subscribes, answers the snapshot and returns once the client has delivered it with its rows served.
fn subscribed(peer: &Peer, client: &CultMeshRudpSubscriptionClient) {
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    serve_rows(peer);
    assert_eq!(drain_events(client, 1).len(), 1);
}

/// Drains until `count` events have arrived, or fails after five seconds.
fn drain_events(client: &CultMeshRudpSubscriptionClient, count: usize) -> Vec<CultMeshSubscriptionEvent> {
    let deadline = Instant::now() + Duration::from_secs(5);
    let mut events = Vec::new();
    while events.len() < count && Instant::now() < deadline {
        events.extend(client.try_drain());
        thread::sleep(Duration::from_millis(2));
    }
    assert_eq!(events.len(), count, "{events:?}");
    events
}

fn quiet(client: &CultMeshRudpSubscriptionClient) {
    thread::sleep(Duration::from_millis(150));
    assert_eq!(client.try_drain(), vec![]);
}

fn keys(event: &CultMeshSubscriptionEvent) -> Vec<&str> {
    match event {
        CultMeshSubscriptionEvent::Commit { changes, .. } => {
            changes.iter().map(|RowChange { record_key, .. }| record_key.as_str()).collect()
        }
        other => panic!("expected a commit, got {other:?}"),
    }
}

fn faulted(event: &CultMeshSubscriptionEvent) -> &str {
    match event {
        CultMeshSubscriptionEvent::Faulted { reason } => reason,
        other => panic!("expected a fault, got {other:?}"),
    }
}

#[test]
fn subscribe_and_try_drain_return_at_once_against_a_peer_that_never_answers() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    assert_eq!(client.try_drain(), vec![]);
    let started = Instant::now();
    client.subscribe("sub-1", vector_selection()).unwrap();
    assert_eq!(client.try_drain(), vec![]);
    client.unsubscribe("never-made").unwrap();
    client.resubscribe_all().unwrap();
    assert!(started.elapsed() < Duration::from_millis(100), "{:?}", started.elapsed());
    let (_, subscription_id) = peer.subscribe_id();
    assert_eq!(subscription_id, "sub-1");
}

#[test]
fn the_vector_session_yields_a_snapshot_two_commits_and_a_removal_in_order() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    for bytes in session().into_iter().skip(2) {
        peer.send_raw(bytes);
    }
    serve_rows(&peer);
    let events = drain_events(&client, 4);
    let CultMeshSubscriptionEvent::Snapshot { subscription_id, documents } = &events[0] else { panic!("{events:?}") };
    assert_eq!(subscription_id, "sub-1");
    assert_eq!(documents.iter().map(|d| d.document.record_key.as_str()).collect::<Vec<_>>(), ["a", "b"]);
    // Rows joined: every snapshot document and every changed document carries the catalog's rows.
    assert_eq!(snapshot_rows(&events[0]), [&served(vector_members()), &served(vector_members())]);
    assert_eq!(commit_rows(&events[1]), [&served(vector_members())]);
    assert_eq!(commit_rows(&events[2]), [&served(vector_members()), &served(vector_members())]);
    let CultMeshSubscriptionEvent::Commit { changes, .. } = &events[3] else { panic!("{events:?}") };
    assert_eq!(changes[0].record, None, "a removal has no document and so no rows");
    // One request served the whole session: the rows are cached by (schema id, hash).
    no_more_requests(&peer);
    assert_eq!(keys(&events[1]), ["c"]);
    assert_eq!(keys(&events[2]), ["a", "b"]);
    assert_eq!(keys(&events[3]), ["c"]);
    quiet(&client);
}

#[test]
fn a_sixty_fifth_incomplete_commit_faults_then_nothing_and_resubscribe_all_snapshots_every_live_id() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("one", vector_selection()).unwrap();
    client.subscribe("two", vector_selection()).unwrap();
    let mut first = [peer.subscribe_id(), peer.subscribe_id()];
    first.sort_by(|a, b| a.1.cmp(&b.1));
    for (message_id, _) in &first {
        peer.send(&snapshot_answering(message_id));
    }
    serve_rows(&peer);
    assert_eq!(drain_events(&client, 2).len(), 2);
    for index in 0..65 {
        peer.send(&change_part(&format!("m{index}"), "one", &format!("c{index}")));
    }
    let events = drain_events(&client, 1);
    assert_eq!(faulted(&events[0]), "CultNet subscription 'one': more than 64 commits are incomplete at once.");
    peer.send(&single_change("after", "one"));
    quiet(&client);

    client.resubscribe_all().unwrap();
    let mut again = [peer.subscribe_id(), peer.subscribe_id()];
    again.sort_by(|a, b| a.1.cmp(&b.1));
    assert_eq!(again.iter().map(|(_, id)| id.as_str()).collect::<Vec<_>>(), ["one", "two"]);
    assert!(again.iter().all(|(id, _)| first.iter().all(|(old, _)| old != id)), "fresh message ids");
    for (message_id, _) in &again {
        peer.send(&snapshot_answering(message_id));
    }
    let events = drain_events(&client, 2);
    assert!(events.iter().all(|e| matches!(e, CultMeshSubscriptionEvent::Snapshot { .. })));
    no_more_requests(&peer);
}

#[test]
fn an_error_answering_a_subscribe_is_a_fault_and_only_a_recognised_text_is_quoted() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&CultNetMessage::ErrorV1 {
        error: "the catalog refused the document".into(),
        code: Some(CultNetErrorCode::LimitReached),
        details: None,
        message_id: Some(message_id.clone()),
    });
    let events = drain_events(&client, 1);
    assert_eq!(faulted(&events[0]), "CultNet subscription 'sub-1' was refused by the peer: the catalog refused the document.");
    // Answered, so a snapshot for the refused subscribe is nobody's.
    peer.send(&snapshot_answering(&message_id));
    quiet(&client);

    client.resubscribe_all().unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&CultNetMessage::ErrorV1 {
        error: "CANARY-secret".into(),
        code: None,
        details: None,
        message_id: Some(message_id),
    });
    let events = drain_events(&client, 1);
    assert_eq!(faulted(&events[0]), "CultNet subscription 'sub-1' was refused by the peer.");
}

#[test]
fn an_error_without_a_request_id_faults_the_outstanding_subscribe() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.send(&CultNetMessage::Error { error: "the snapshot source failed".into(), code: None, details: None });
    let events = drain_events(&client, 1);
    assert_eq!(faulted(&events[0]), "CultNet subscription was refused by the peer: the snapshot source failed.");
}

#[test]
fn an_error_for_something_else_leaves_the_subscription_alone() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&CultNetMessage::ErrorV1 { error: "x".into(), code: None, details: None, message_id: Some("other".into()) });
    peer.send(&snapshot_answering(&message_id));
    serve_rows(&peer);
    let events = drain_events(&client, 1);
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Snapshot { .. }));
}

#[test]
fn the_peer_going_away_is_one_disconnected_and_resubscribe_all_reconnects() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options_ending_sessions(&peer)).unwrap();
    subscribed(&peer, &client);

    peer.disconnect();
    let events = drain_events(&client, 1);
    let reason = disconnect_reason(&events[0]);
    assert!(reason.contains("scripted-goodbye") || reason.contains("no packet"), "{events:?}");
    quiet(&client);
    // A subscribe while disconnected is kept, not lost and not a hang.
    client.subscribe("late", vector_selection()).unwrap();
    quiet(&client);

    client.resubscribe_all().unwrap();
    let mut again = [peer.subscribe_id(), peer.subscribe_id()];
    again.sort_by(|a, b| a.1.cmp(&b.1));
    assert_eq!(again.iter().map(|(_, id)| id.as_str()).collect::<Vec<_>>(), ["late", "sub-1"]);
    for (message_id, _) in &again {
        peer.send(&snapshot_answering(message_id));
    }
    assert_eq!(drain_events(&client, 2).len(), 2);
}

#[test]
fn a_reconnect_to_a_peer_that_is_gone_is_a_disconnected_not_a_hang() {
    let peer = Peer::start();
    let mut options = options_ending_sessions(&peer);
    options.connect_timeout = Duration::from_millis(200);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.disconnect();
    drain_events(&client, 1);
    drop(peer);
    client.resubscribe_all().unwrap();
    let events = drain_events(&client, 1);
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Disconnected { reason } if reason.starts_with("reconnect failed")), "{events:?}");
}

#[test]
fn dropping_the_client_unsubscribes_each_live_id_and_stops_its_thread() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("one", vector_selection()).unwrap();
    client.subscribe("two", vector_selection()).unwrap();
    client.unsubscribe("two").unwrap();
    peer.subscribe_id();
    peer.subscribe_id();
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "two"));
    // An unsubscribed id is forgotten: not resent, not unsubscribed again.
    client.resubscribe_all().unwrap();
    assert_eq!(peer.subscribe_id().1, "one");
    let pump = client.pump_liveness();
    assert!(pump.upgrade().is_some(), "the pump thread runs while its handle lives");
    let started = Instant::now();
    assert!(client.close(), "a live peer acknowledges the unsubscribe");
    assert!(started.elapsed() < Duration::from_secs(2), "close returns promptly");
    assert!(pump.upgrade().is_none(), "close has joined the pump thread when it returns");
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "one"));
    assert!(peer.received.recv_timeout(Duration::from_millis(300)).is_err(), "nothing else is sent");
}

#[test]
fn what_the_caller_leaves_undrained_is_bounded_and_past_it_the_subscription_faults() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.max_undrained = 3;
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id)); // two documents
    serve_rows(&peer);
    peer.send(&single_change("c1", "sub-1")); // three: at the bound
    peer.send(&single_change("c2", "sub-1")); // four: past it
    peer.send(&single_change("c3", "sub-1"));
    thread::sleep(Duration::from_millis(400)); // the caller is not draining
    let events = client.try_drain();
    assert_eq!(events.len(), 3, "{events:?}");
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Snapshot { .. }));
    assert_eq!(keys(&events[1]), ["k"]);
    assert_eq!(
        faulted(&events[2]),
        "the consumer left more than 3 documents and changes undrained; drain, then resubscribe"
    );
    peer.send(&single_change("c4", "sub-1"));
    quiet(&client);

    client.resubscribe_all().unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    assert!(matches!(&drain_events(&client, 1)[0], CultMeshSubscriptionEvent::Snapshot { .. }));
}

struct Csharp {
    child: std::process::Child,
    port: u16,
}

impl Csharp {
    /// The interop peer, built once and run directly (not through `dotnet run`, whose host would outlive a kill of
    /// it), in its `rudp-subscription-serve` mode. `port` None binds any port.
    fn start(port: Option<u16>) -> Self {
        use std::io::{BufRead, BufReader};
        use std::process::{Command, Stdio};
        let project = concat!(env!("CARGO_MANIFEST_DIR"), "/../../tests/GameCult.Networking.InteropPeer");
        let out = concat!(env!("CARGO_MANIFEST_DIR"), "/target/interop-peer");
        let build = Command::new("dotnet")
            .args(["build", project, "-c", "Release", "-v", "q", "--nologo", "-o", out])
            .status()
            .expect("dotnet builds the interop peer");
        assert!(build.success());
        let dll = format!("{out}/GameCult.Networking.InteropPeer.dll");
        let mut command = Command::new("dotnet");
        command.args([dll.as_str(), "rudp-subscription-serve"]);
        if let Some(port) = port {
            command.args(["--port", &port.to_string()]);
        }
        let mut child = command.stdin(Stdio::piped()).stdout(Stdio::piped()).spawn().expect("dotnet runs the interop peer");
        let mut lines = BufReader::new(child.stdout.take().unwrap()).lines();
        let mut said = Vec::new();
        let port = loop {
            let line = lines.next().unwrap_or_else(|| panic!("the peer ended without announcing its port; it said {said:?}")).unwrap();
            if let Some(rest) = line.strip_prefix("listening ") {
                break rest.trim().parse::<u16>().unwrap();
            }
            said.push(line);
        };
        Self { child, port }
    }

    /// Ends the process with no goodbye on the wire.
    fn kill(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Drop for Csharp {
    fn drop(&mut self) {
        self.kill();
    }
}

fn is_snapshot(event: &CultMeshSubscriptionEvent) -> bool {
    matches!(event, CultMeshSubscriptionEvent::Snapshot { subscription_id, .. } if subscription_id == "live")
}

fn commit_sizes(events: &[CultMeshSubscriptionEvent]) -> Vec<usize> {
    events
        .iter()
        .filter_map(|e| match e {
            CultMeshSubscriptionEvent::Commit { changes, .. } => Some(changes.len()),
            _ => None,
        })
        .collect()
}

/// Drains until `done` holds for what has arrived, or fails after `seconds`.
fn drain_until(
    client: &CultMeshRudpSubscriptionClient,
    seconds: u64,
    done: impl Fn(&[CultMeshSubscriptionEvent]) -> bool,
) -> Vec<CultMeshSubscriptionEvent> {
    let deadline = Instant::now() + Duration::from_secs(seconds);
    let mut events = Vec::new();
    while Instant::now() < deadline && !done(&events) {
        events.extend(client.try_drain());
        thread::sleep(Duration::from_millis(10));
    }
    assert!(done(&events), "{events:?}");
    events
}

/// A real C# subscription server over RUDP: the snapshot and a two-change commit arrive; the server then dies with no
/// goodbye, the client says `Disconnected` within its idle timeout, and once a server is back on the same port
/// `resubscribe_all` handshakes afresh and the snapshot arrives again.
#[test]
#[ignore = "needs dotnet and the C# interop peer; run with `cargo test --test rudp_subscription -- --ignored`"]
fn live_csharp_subscription() {
    let mut csharp = Csharp::start(None);
    let port = csharp.port;
    let mut options = CultMeshRudpSubscriptionOptions::new(SocketAddr::from(([127, 0, 0, 1], port)), "rust-subscriber");
    options.connect_timeout = Duration::from_secs(10);
    options.connection_id = Some(0x4355_4c54);
    options.keepalive_interval = Duration::from_millis(200);
    options.idle_timeout = Duration::from_secs(1);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("live", Selection::default()).unwrap();
    let events = drain_until(&client, 30, |events| commit_sizes(events).contains(&2));
    assert!(is_snapshot(&events[0]), "{events:?}");
    assert_eq!(commit_sizes(&events), [1, 2], "{events:?}");
    // Every record arrives with the member rows the C# catalog serves for its schema, so it decodes by name.
    for event in events.iter().filter(|e| matches!(e, CultMeshSubscriptionEvent::Commit { .. })) {
        for rows in commit_rows(event) {
            let names: Vec<_> = rows.rows().unwrap_or_else(|| panic!("no rows: {rows:?}")).iter().map(|m| m.name.as_str()).collect();
            assert_eq!(names, ["Text"], "{events:?}");
        }
    }

    csharp.kill();
    let started = Instant::now();
    let events = drain_until(&client, 10, |events| !events.is_empty());
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Disconnected { reason } if reason.contains("no packet")), "{events:?}");
    assert!(started.elapsed() < Duration::from_secs(5), "{:?}", started.elapsed());
    quiet(&client);

    let _restarted = Csharp::start(Some(port));
    client.resubscribe_all().unwrap();
    let events = drain_until(&client, 30, |events| commit_sizes(events).contains(&2));
    assert!(is_snapshot(&events[0]), "{events:?}");
}

/// A peer that goes silent without a goodbye is a `Disconnected` after the idle timeout, and `resubscribe_all` then
/// handshakes afresh.
#[test]
fn a_silent_peer_is_disconnected_after_the_idle_timeout_and_resubscribe_all_handshakes_afresh() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.keepalive_interval = Duration::from_millis(50);
    options.idle_timeout = Duration::from_millis(400);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.stall();
    let started = Instant::now();
    let events = drain_events(&client, 1);
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Disconnected { reason } if reason.contains("no packet")), "{events:?}");
    assert!(started.elapsed() >= Duration::from_millis(300), "not before the idle timeout: {:?}", started.elapsed());
    quiet(&client);
    peer.disconnect();
    client.resubscribe_all().unwrap();
    let (message_id, subscription_id) = peer.subscribe_id();
    assert_eq!(subscription_id, "sub-1");
    peer.send(&snapshot_answering(&message_id));
    serve_rows(&peer);
    assert!(matches!(&drain_events(&client, 1)[0], CultMeshSubscriptionEvent::Snapshot { .. }));
}

/// A live peer's pongs keep a quiet session open past the idle timeout.
#[test]
fn a_quiet_but_live_peer_is_not_disconnected() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.keepalive_interval = Duration::from_millis(50);
    options.idle_timeout = Duration::from_millis(400);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    thread::sleep(Duration::from_millis(1200));
    assert_eq!(client.try_drain(), vec![]);
}

#[test]
fn an_unseen_content_hash_holds_later_events_behind_one_catalog_request_and_releases_them_in_order() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    subscribed(&peer, &client);
    let (schema_id, _) = vector_schema();
    let other_rows = vec![member(0, "id"), member(1, "title"), member(2, "added")];

    peer.send(&change_naming("known", None));
    assert_eq!(commit_rows(&drain_events(&client, 1)[0]), [&served(vector_members())], "known rows deliver at once");
    no_more_requests(&peer);

    peer.send(&change_naming("held-new", Some("hash-two")));
    peer.send(&change_naming("held-old", None));
    peer.send(&change_naming("held-new-again", Some("hash-two")));
    let (message_id, ids) = catalog_request(&peer);
    assert_eq!(ids, [schema_id.clone()]);
    quiet(&client);
    no_more_requests(&peer);

    answer_catalog(&peer, &message_id, vec![descriptor(&schema_id, "hash-two", Some(other_rows.clone()))]);
    let events = drain_events(&client, 3);
    // Arrival order, each with the rows of its own hash; the first hash's rows were not re-requested.
    assert_eq!(commit_rows(&events[0]), [&served(other_rows.clone())]);
    assert_eq!(commit_rows(&events[1]), [&served(vector_members())]);
    assert_eq!(commit_rows(&events[2]), [&served(other_rows)]);
    no_more_requests(&peer);
}

/// A server that answers a catalog request in one of the ways that leave a record without rows.
fn delivered_without_rows(answer: impl FnOnce(&Peer, &str, &str, &str)) -> (Vec<CultMeshSubscriptionEvent>, Peer) {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.catalog_timeout = Duration::from_millis(300);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    let (request_id, _) = catalog_request(&peer);
    let (schema_id, hash) = vector_schema();
    answer(&peer, &request_id, &schema_id, &hash);
    let mut events = drain_events(&client, 1);
    // The next record of that schema is settled the same way, without a second request.
    peer.send(&change_naming("again", None));
    events.extend(drain_events(&client, 1));
    no_more_requests(&peer);
    (events, peer)
}

fn assert_absent(events: &[CultMeshSubscriptionEvent], reason: NoMembersReason) {
    let absent = MemberRows::NoMembers(reason);
    assert_eq!(snapshot_rows(&events[0]), [&absent, &absent], "documents arrive, never dropped: {events:?}");
    assert_eq!(commit_rows(&events[1]), [&absent]);
}

#[test]
fn a_server_without_member_rows_yields_documents_with_a_stated_absence() {
    // An old server: the descriptor has no `members`.
    let (events, _peer) = delivered_without_rows(|peer, request, schema, hash| {
        answer_catalog(peer, request, vec![descriptor(schema, hash, None)]);
    });
    assert_absent(&events, NoMembersReason::MembersAbsent);
    // The same, a server that answers `members: []`.
    let (events, _peer) = delivered_without_rows(|peer, request, schema, hash| {
        answer_catalog(peer, request, vec![descriptor(schema, hash, Some(vec![]))]);
    });
    assert_absent(&events, NoMembersReason::MembersAbsent);
}

#[test]
fn a_schema_the_catalog_lacks_or_serves_under_another_hash_is_a_stated_absence_not_a_guess() {
    let (events, _peer) = delivered_without_rows(|peer, request, _, _| answer_catalog(peer, request, vec![]));
    assert_absent(&events, NoMembersReason::NotInCatalog);
    // Rows for another hash are never taken for this record's.
    let (events, _peer) = delivered_without_rows(|peer, request, schema, _| {
        answer_catalog(peer, request, vec![descriptor(schema, "some-other-hash", Some(vector_members()))]);
    });
    assert_absent(&events, NoMembersReason::ContentHashDiffers { served: "some-other-hash".into() });
}

#[test]
fn a_refused_or_unanswered_catalog_request_releases_the_records_without_rows() {
    let (events, _peer) = delivered_without_rows(|peer, request, _, _| {
        peer.send(&CultNetMessage::ErrorV1 {
            error: "CANARY-secret".into(),
            code: None,
            details: None,
            message_id: Some(request.into()),
        });
    });
    assert_absent(&events, NoMembersReason::CatalogRefused { detail: String::new() });
    let (events, _peer) = delivered_without_rows(|_, _, _, _| {});
    assert_absent(&events, NoMembersReason::CatalogTimedOut);
}

#[test]
fn a_record_that_names_no_hash_is_delivered_without_rows_and_asks_for_nothing() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    let mut snapshot = snapshot_answering(&message_id);
    let CultNetMessage::SnapshotResponseRawV1 { documents, .. } = &mut snapshot else { panic!("{snapshot:?}") };
    documents.iter_mut().flatten().for_each(|d| d.schema_content_hash = None);
    peer.send(&snapshot);
    let absent = MemberRows::NoMembers(NoMembersReason::RecordNamesNoHash);
    assert_eq!(snapshot_rows(&drain_events(&client, 1)[0]), [&absent, &absent]);
    no_more_requests(&peer);
}

#[test]
fn records_waiting_for_rows_when_the_session_ends_are_delivered_not_dropped() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options_ending_sessions(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    catalog_request(&peer);
    peer.disconnect();
    let events = drain_events(&client, 2);
    let ended = MemberRows::NoMembers(NoMembersReason::SessionEnded);
    assert_eq!(snapshot_rows(&events[0]), [&ended, &ended]);
    assert!(matches!(&events[1], CultMeshSubscriptionEvent::Disconnected { .. }), "{events:?}");
}

#[test]
fn events_waiting_for_rows_count_toward_the_undrained_bound() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.max_undrained = 3;
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id)); // two documents, held: no answer comes
    peer.send(&single_change("c1", "sub-1")); // three
    peer.send(&single_change("c2", "sub-1")); // four: past the bound
    let events = drain_events(&client, 1);
    assert_eq!(
        faulted(&events[0]),
        "the consumer left more than 3 documents and changes undrained; drain, then resubscribe"
    );
}

#[test]
fn only_the_answer_to_the_request_in_flight_releases_waiting_events() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    let (request_id, _) = catalog_request(&peer);
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, "someone-elses-request", vec![descriptor(&schema_id, &hash, Some(vec![member(0, "stray")]))]);
    quiet(&client);
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
    assert_eq!(snapshot_rows(&drain_events(&client, 1)[0]), [&served(vector_members()), &served(vector_members())]);
}

#[test]
fn an_unsubscribed_id_forgets_the_events_waiting_for_rows() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    let (request_id, _) = catalog_request(&peer);
    client.unsubscribe("sub-1").unwrap();
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { .. }));
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
    quiet(&client);
}

#[test]
fn a_new_session_asks_again_for_rows_that_were_absent_but_keeps_the_rows_it_has() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    let (request_id, _) = catalog_request(&peer);
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, None)]); // an old server
    assert_eq!(drain_events(&client, 1).len(), 1);

    // The server was upgraded: after resubscribing, the absence is not remembered.
    client.resubscribe_all().unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    serve_rows(&peer);
    assert_eq!(snapshot_rows(&drain_events(&client, 1)[0]), [&served(vector_members()), &served(vector_members())]);

    // Rows already held are kept across the resubscribe.
    client.resubscribe_all().unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    assert_eq!(drain_events(&client, 1).len(), 1);
    no_more_requests(&peer);
}

/// Both ways a session ends. A peer's goodbye is one unreliable datagram: when it arrives the client says so at
/// once, however long its idle timeout; when it is lost (here: never sent) the client's own idle timeout ends the
/// session. Neither test needs the other's datagram.
#[test]
fn a_goodbye_that_arrives_ends_the_session_at_once() {
    let peer = Peer::start();
    // A goodbye may be lost on a loaded host; the claim is that one which arrives is not waited out, so a lost one is
    // tried again on a fresh session, and only five losses in a row fail.
    for _ in 0..5 {
        let mut options = options(&peer);
        options.idle_timeout = Duration::from_secs(30);
        let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
        client.subscribe("sub-1", vector_selection()).unwrap();
        peer.subscribe_id();
        peer.disconnect();
        let deadline = Instant::now() + Duration::from_secs(2);
        let mut events = Vec::new();
        while events.is_empty() && Instant::now() < deadline {
            events = client.try_drain();
            thread::sleep(Duration::from_millis(5));
        }
        if let Some(event) = events.first() {
            assert!(disconnect_reason(event).contains("scripted-goodbye"), "{events:?}");
            return;
        }
    }
    panic!("no goodbye arrived in five sessions");
}

#[test]
fn a_goodbye_that_never_arrives_is_the_idle_timeout() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options_ending_sessions(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.stall(); // the peer is gone and said nothing
    let started = Instant::now();
    let events = drain_events(&client, 1);
    assert!(disconnect_reason(&events[0]).contains("no packet"), "{events:?}");
    assert!(started.elapsed() >= Duration::from_millis(600), "not before the idle timeout: {:?}", started.elapsed());
}

/// A change of the vector naming another schema (and the hash of its own).
fn change_for_schema(message_id: &str, schema_id: &str) -> CultNetMessage {
    let mut message = change_naming(message_id, None);
    let CultNetMessage::DatabaseChangeRaw { document: Some(document), .. } = &mut message else { panic!("{message:?}") };
    document.schema_id = schema_id.into();
    message
}

#[test]
fn unseen_schemas_behind_a_silent_peer_wait_one_timeout_not_one_each() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.catalog_timeout = Duration::from_millis(500);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    let mut snapshot = snapshot_answering(&message_id);
    let CultNetMessage::SnapshotResponseRawV1 { documents, .. } = &mut snapshot else { panic!("{snapshot:?}") };
    for (index, document) in documents.iter_mut().flatten().enumerate() {
        document.schema_id = format!("schema-{index}");
    }
    let started = Instant::now();
    peer.send(&snapshot);
    peer.send(&change_for_schema("later", "schema-9"));
    let (_, mut first) = catalog_request(&peer);
    first.sort();
    assert_eq!(first, ["schema-0", "schema-1"], "one request lists every unseen schema of the event");
    let (_, second) = catalog_request(&peer);
    assert_eq!(second, ["schema-9"], "a later unseen schema is asked for at once, not after the first times out");
    let events = drain_events(&client, 2);
    assert!(started.elapsed() < Duration::from_millis(900), "{:?}", started.elapsed());
    let absent = MemberRows::NoMembers(NoMembersReason::CatalogTimedOut);
    assert_eq!(snapshot_rows(&events[0]), [&absent, &absent]);
    assert_eq!(commit_rows(&events[1]), [&absent]);
}

#[test]
fn a_catalog_timeout_is_not_latched_a_later_record_asks_again() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.catalog_timeout = Duration::from_millis(300);
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    catalog_request(&peer); // never answered
    let absent = MemberRows::NoMembers(NoMembersReason::CatalogTimedOut);
    assert_eq!(snapshot_rows(&drain_events(&client, 1)[0]), [&absent, &absent]);
    // Within the backoff the pair is not asked for again.
    peer.send(&change_naming("soon", None));
    assert_eq!(commit_rows(&drain_events(&client, 1)[0]), [&absent]);
    no_more_requests(&peer);
    // After it a record asks afresh, and the answer is served.
    thread::sleep(Duration::from_millis(350));
    peer.send(&change_naming("after", None));
    serve_rows(&peer);
    assert_eq!(commit_rows(&drain_events(&client, 1)[0]), [&served(vector_members())]);
}

#[test]
fn an_error_for_another_request_does_not_release_events_waiting_for_rows() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    let (request_id, _) = catalog_request(&peer);
    peer.send(&CultNetMessage::ErrorV1 { error: "x".into(), code: None, details: None, message_id: Some("other".into()) });
    quiet(&client);
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
    assert_eq!(snapshot_rows(&drain_events(&client, 1)[0]), [&served(vector_members()), &served(vector_members())]);
}

#[test]
fn unsubscribing_releases_the_weight_of_the_events_it_forgets() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.max_undrained = 3;
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    client.subscribe("one", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    let mut snapshot = snapshot_answering(&message_id);
    let CultNetMessage::SnapshotResponseRawV1 { .. } = &snapshot else { panic!() };
    peer.send(&snapshot); // two documents wait for rows
    let (request_id, _) = catalog_request(&peer);
    client.unsubscribe("one").unwrap();
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { .. }));
    client.subscribe("two", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    if let CultNetMessage::SnapshotResponseRawV1 { message_id: id, .. } = &mut snapshot {
        *id = message_id;
    }
    peer.send(&snapshot); // two more: with the forgotten two still counted this would be four, past the bound
    peer.send(&single_change("c", "two")); // three
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
    let events = drain_events(&client, 2);
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Snapshot { subscription_id, .. } if subscription_id == "two"), "{events:?}");
    assert_eq!(keys(&events[1]), ["k"]);
}

#[test]
fn close_waits_for_the_acknowledgement_and_says_when_it_does_not_come() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.stall(); // returns once the peer reads nothing and acknowledges nothing
    let started = Instant::now();
    assert!(!client.close(), "no acknowledgement came");
    let waited = started.elapsed();
    assert!(waited >= Duration::from_millis(400), "close waited for the acknowledgement: {waited:?}");
    assert!(waited < Duration::from_secs(2), "and only a bounded time: {waited:?}");
}

#[test]
fn drop_does_not_wait_for_a_peer_that_acknowledges_nothing() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.stall();
    let pump = client.pump_liveness();
    let started = Instant::now();
    drop(client);
    assert!(started.elapsed() < Duration::from_millis(300), "{:?}", started.elapsed());
    assert!(pump.upgrade().is_none(), "the thread still stops");
}

/// A client whose session ended and whose `resubscribe_all` is inside its reconnect to a peer that answers nothing,
/// proven so: the peer has seen the client's Connect, and the client would wait out `connect_timeout` (3 s) for an
/// answer that never comes.
fn reconnecting_to_a_silent_peer() -> (Peer, CultMeshRudpSubscriptionClient) {
    reconnecting_with(|options| CultMeshRudpSubscriptionClient::connect(options).unwrap())
}

/// `reconnecting_to_a_silent_peer` for a client the caller connects (with a wake, say).
fn reconnecting_with(
    connect: impl FnOnce(CultMeshRudpSubscriptionOptions) -> CultMeshRudpSubscriptionClient,
) -> (Peer, CultMeshRudpSubscriptionClient) {
    let peer = Peer::start();
    let mut options = options_ending_sessions(&peer);
    options.connect_timeout = Duration::from_secs(3);
    let client = connect(options);
    subscribed(&peer, &client);
    peer.disconnect();
    drain_events(&client, 1);
    peer.refuse_connects();
    client.resubscribe_all().unwrap();
    peer.expect(PeerEvent::ConnectSeen);
    (peer, client)
}

#[test]
fn close_stays_within_its_bound_while_the_pump_reconnects_to_a_silent_peer() {
    let (_peer, client) = reconnecting_to_a_silent_peer();
    let started = Instant::now();
    assert!(!client.close(), "there is no session whose unsubscribes could have been acknowledged");
    assert!(started.elapsed() < Duration::from_millis(300), "{:?}", started.elapsed());
}

#[test]
fn drop_does_not_wait_for_a_reconnect_to_a_silent_peer() {
    let (_peer, client) = reconnecting_to_a_silent_peer();
    let pump = client.pump_liveness();
    let started = Instant::now();
    drop(client);
    assert!(started.elapsed() < Duration::from_millis(300), "{:?}", started.elapsed());
    assert!(pump.upgrade().is_none(), "the thread still stops");
}

#[test]
fn drop_sends_an_unsubscribe_for_each_live_id() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("one", vector_selection()).unwrap();
    client.subscribe("two", vector_selection()).unwrap();
    client.subscribe("gone", vector_selection()).unwrap();
    client.unsubscribe("gone").unwrap();
    for _ in 0..3 {
        peer.subscribe_id();
    }
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "gone"));
    drop(client);
    let mut unsubscribed: Vec<String> = (0..2)
        .map(|_| match peer.next() {
            CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } => subscription_id,
            other => panic!("expected an unsubscribe, got {other:?}"),
        })
        .collect();
    unsubscribed.sort();
    assert_eq!(unsubscribed, ["one", "two"]);
    peer.expect(PeerEvent::Goodbye(b"subscription-closed".to_vec()));
    assert!(peer.received.recv_timeout(Duration::from_millis(300)).is_err(), "nothing else is sent");
}

#[test]
fn close_returns_when_the_acknowledgement_arrives_and_says_goodbye() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    let started = Instant::now();
    assert!(client.close());
    assert!(started.elapsed() < Duration::from_millis(450), "it does not wait out its 500 ms: {:?}", started.elapsed());
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "sub-1"));
    peer.expect(PeerEvent::Goodbye(b"subscription-closed".to_vec()));
}

#[test]
fn close_reports_false_once_the_session_has_ended() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options_ending_sessions(&peer)).unwrap();
    subscribed(&peer, &client);
    peer.disconnect();
    drain_events(&client, 1);
    let started = Instant::now();
    assert!(!client.close(), "no peer holds a session whose unsubscribes could be acknowledged");
    assert!(started.elapsed() < Duration::from_millis(300), "{:?}", started.elapsed());
}

#[test]
fn draining_releases_the_weight_of_every_document_in_an_event() {
    let peer = Peer::start();
    let mut options = options(&peer);
    options.max_undrained = 3;
    let client = CultMeshRudpSubscriptionClient::connect(options).unwrap();
    subscribed(&peer, &client);
    // A two-change commit weighs two. If draining released one per event, each round would leave one more
    // counted and the third would pass the bound of three.
    for round in 0..4 {
        peer.send(&change_part(&format!("a{round}"), "sub-1", &format!("c{round}")));
        peer.send(&change_part(&format!("b{round}"), "sub-1", &format!("c{round}")));
        assert_eq!(keys(&drain_events(&client, 1)[0]), ["k", "k"], "round {round}");
    }
}

#[test]
fn a_refused_subscribe_is_a_fault_while_a_catalog_request_is_in_flight() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    client.subscribe("sub-2", vector_selection()).unwrap();
    let mut ids = [peer.subscribe_id(), peer.subscribe_id()];
    ids.sort_by(|a, b| a.1.cmp(&b.1));
    peer.send(&snapshot_answering(&ids[0].0));
    let (request_id, _) = catalog_request(&peer); // in flight, not yet answered
    peer.send(&CultNetMessage::ErrorV1 { error: "x".into(), code: None, details: None, message_id: Some(ids[1].0.clone()) });
    // The fault queues behind the snapshot that waits for its rows.
    quiet(&client);
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
    let events = drain_events(&client, 2);
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Snapshot { subscription_id, .. } if subscription_id == "sub-1"), "{events:?}");
    assert_eq!(faulted(&events[1]), "CultNet subscription 'sub-2' was refused by the peer.");
}

/// The wakes a client's closure has run, counted after it has signalled its token, so a test waits for a fact (the
/// n-th wake has happened) and not for a sleep.
#[derive(Default)]
struct Wakes {
    count: Mutex<usize>,
    changed: Condvar,
}

impl Wakes {
    fn bump(&self) {
        *self.count.lock().unwrap() += 1;
        self.changed.notify_all();
    }

    fn get(&self) -> usize {
        *self.count.lock().unwrap()
    }

    fn wait_for(&self, wakes: usize) {
        let guard = self.count.lock().unwrap();
        let (guard, timeout) = self.changed.wait_timeout_while(guard, Duration::from_secs(5), |count| *count < wakes).unwrap();
        assert!(!timeout.timed_out(), "expected {wakes} wakes, saw {}", *guard);
    }
}

/// A wake that stores one token in a one-slot channel (a permit that survives until a waiter takes it) and counts
/// itself.
fn counting_wake() -> (impl Fn() + Send + Sync + 'static, Arc<Wakes>, Receiver<()>) {
    let (token, tokens): (SyncSender<()>, Receiver<()>) = mpsc::sync_channel(1);
    let wakes = Arc::new(Wakes::default());
    let counted = wakes.clone();
    let wake = move || {
        let _ = token.try_send(());
        counted.bump();
    };
    (wake, wakes, tokens)
}

type Reports = Receiver<Vec<CultMeshSubscriptionEvent>>;

/// A client whose wake runs `also` and then drains the client, and reports what the drain held, one report per wake.
/// Every event is queued before its wake runs and the pump is the only thing that queues, so a wake's drain holds
/// exactly the event it was called for. The wake holds the client weakly and lets go of it before it reports, so a
/// test that has read a report owns the last strong handle.
fn draining_client(
    options: CultMeshRudpSubscriptionOptions,
    also: impl Fn(&CultMeshRudpSubscriptionClient) + Send + Sync + 'static,
) -> (Arc<CultMeshRudpSubscriptionClient>, Reports) {
    let slot: Arc<OnceLock<Weak<CultMeshRudpSubscriptionClient>>> = Arc::new(OnceLock::new());
    let (report, reports) = mpsc::channel();
    let wake_slot = slot.clone();
    let client = Arc::new(
        CultMeshRudpSubscriptionClient::connect_with_wake(options, move || {
            let events = {
                let Some(client) = wake_slot.get().and_then(Weak::upgrade) else { return };
                also(&client);
                client.try_drain()
            };
            let _ = report.send(events);
        })
        .unwrap(),
    );
    slot.set(Arc::downgrade(&client)).unwrap();
    (client, reports)
}

fn report(reports: &Reports) -> Vec<CultMeshSubscriptionEvent> {
    reports.recv_timeout(Duration::from_secs(5)).expect("a wake reported")
}

/// Subscribes, answers the snapshot with its rows and returns once the wake for the snapshot has reported it.
fn subscribed_via_wake(peer: &Peer, client: &CultMeshRudpSubscriptionClient, reports: &Reports) {
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    serve_rows(peer);
    let held = report(reports);
    assert!(matches!(held.as_slice(), [CultMeshSubscriptionEvent::Snapshot { .. }]), "{held:?}");
}

/// A thread that says it is about to block and then blocks on `tokens`, with the instant it was released (`None`
/// when it timed out instead).
fn blocked_waiter(tokens: Receiver<()>) -> (Receiver<()>, JoinHandle<Option<Instant>>) {
    let (about_to_block, ready) = mpsc::channel();
    let waiter = thread::spawn(move || {
        about_to_block.send(()).unwrap();
        tokens.recv_timeout(Duration::from_secs(5)).ok().map(|()| Instant::now())
    });
    (ready, waiter)
}

#[test]
fn a_wake_runs_after_the_event_is_queued() {
    let peer = Peer::start();
    let (client, reports) = draining_client(options(&peer), |_| {});
    subscribed_via_wake(&peer, &client, &reports);
}

#[test]
fn a_wake_before_the_wait_is_not_lost() {
    let peer = Peer::start();
    // The wake drains what the pump has queued into an inbox and then stores a permit: what a consumer that waits
    // on the permit and then reads the inbox sees is exactly what the queue held when the wake ran.
    let inbox: Arc<Mutex<Vec<CultMeshSubscriptionEvent>>> = Arc::default();
    let (token, tokens) = mpsc::sync_channel::<()>(1);
    let wakes = Arc::new(Wakes::default());
    let slot: Arc<OnceLock<Weak<CultMeshRudpSubscriptionClient>>> = Arc::new(OnceLock::new());
    let (wake_inbox, wake_wakes, wake_slot) = (inbox.clone(), wakes.clone(), slot.clone());
    let client = Arc::new(
        CultMeshRudpSubscriptionClient::connect_with_wake(options(&peer), move || {
            let events = {
                let Some(client) = wake_slot.get().and_then(Weak::upgrade) else { return };
                client.try_drain()
            };
            wake_inbox.lock().unwrap().extend(events);
            let _ = token.try_send(());
            wake_wakes.bump();
        })
        .unwrap(),
    );
    slot.set(Arc::downgrade(&client)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    serve_rows(&peer);
    tokens.recv_timeout(Duration::from_secs(5)).expect("the snapshot woke");
    let held = std::mem::take(&mut *inbox.lock().unwrap());
    assert!(matches!(held.as_slice(), [CultMeshSubscriptionEvent::Snapshot { .. }]), "{held:?}");
    // The next event lands, and its wake has run, before the consumer waits at all: the permit is stored, and the
    // inbox the wake filled holds the event.
    peer.send(&single_change("later", "sub-1"));
    wakes.wait_for(2);
    let started = Instant::now();
    tokens.recv_timeout(Duration::from_secs(5)).expect("the stored wake is still there");
    assert!(started.elapsed() < Duration::from_millis(500), "{:?}", started.elapsed());
    let held = std::mem::take(&mut *inbox.lock().unwrap());
    assert_eq!(held.iter().map(keys).collect::<Vec<_>>(), [["k"]]);
}

#[test]
fn a_wake_runs_once_per_delivered_event_and_none_for_a_catalog_request_in_flight() {
    let peer = Peer::start();
    let (client, reports) = draining_client(options(&peer), |_| {});
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    let (request_id, _) = catalog_request(&peer);
    assert!(reports.try_recv().is_err(), "the snapshot waits for its rows and has not been delivered");
    for bytes in session().into_iter().skip(2) {
        peer.send_raw(bytes);
    }
    let (schema_id, hash) = vector_schema();
    answer_catalog(&peer, &request_id, vec![descriptor(&schema_id, &hash, Some(vector_members()))]);
    let held: Vec<_> = (0..4).map(|_| report(&reports)).collect();
    assert_eq!(held.iter().map(Vec::len).collect::<Vec<_>>(), [1, 1, 1, 1], "one event, one wake: {held:?}");
    assert!(matches!(held[0][0], CultMeshSubscriptionEvent::Snapshot { .. }), "{held:?}");
    assert_eq!(keys(&held[1][0]), ["c"]);
    assert_eq!(keys(&held[2][0]), ["a", "b"]);
    assert_eq!(keys(&held[3][0]), ["c"]);
    assert!(reports.try_recv().is_err(), "no wake past the last event");
}

#[test]
fn a_disconnect_wakes_once_and_the_drain_holds_it() {
    let peer = Peer::start();
    let (client, reports) = draining_client(options_ending_sessions(&peer), |_| {});
    subscribed_via_wake(&peer, &client, &reports);
    peer.disconnect();
    let held = report(&reports);
    assert_eq!(held.len(), 1, "{held:?}");
    disconnect_reason(&held[0]);
    assert!(reports.try_recv().is_err(), "one disconnect, one wake");
}

#[test]
fn a_fault_wakes_once_and_the_drain_holds_it() {
    let peer = Peer::start();
    let (client, reports) = draining_client(options(&peer), |_| {});
    subscribed_via_wake(&peer, &client, &reports);
    for index in 0..65 {
        peer.send(&change_part(&format!("m{index}"), "sub-1", &format!("c{index}")));
    }
    let held = report(&reports);
    assert_eq!(held.len(), 1, "{held:?}");
    assert_eq!(faulted(&held[0]), "CultNet subscription 'sub-1': more than 64 commits are incomplete at once.");
    assert!(reports.try_recv().is_err(), "the incomplete commits woke nothing, and the fault woke once");
}

#[test]
fn close_wakes_a_blocked_waiter_after_the_acknowledgement_wait() {
    let peer = Peer::start();
    let (wake, wakes, tokens) = counting_wake();
    let client = CultMeshRudpSubscriptionClient::connect_with_wake(options(&peer), wake).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.stall();
    let (ready, waiter) = blocked_waiter(tokens);
    ready.recv_timeout(Duration::from_secs(5)).unwrap();
    let started = Instant::now();
    assert!(!client.close(), "no acknowledgement came");
    let released = waiter.join().unwrap().expect("the pump's last wake released the waiter");
    let after = released.duration_since(started);
    assert!(after >= Duration::from_millis(400), "the wake comes after the pump ends, not before: {after:?}");
    assert!(after < Duration::from_millis(750), "within the acknowledgement wait and a quarter second: {after:?}");
    assert_eq!(wakes.get(), 1, "the one wake is the last one");
}

#[test]
fn close_wakes_a_blocked_waiter_promptly_against_a_live_peer() {
    let peer = Peer::start();
    let (wake, wakes, tokens) = counting_wake();
    let client = CultMeshRudpSubscriptionClient::connect_with_wake(options(&peer), wake).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    let (ready, waiter) = blocked_waiter(tokens);
    ready.recv_timeout(Duration::from_secs(5)).unwrap();
    let started = Instant::now();
    assert!(client.close());
    let released = waiter.join().unwrap().expect("the pump's last wake released the waiter");
    assert!(released.duration_since(started) < Duration::from_secs(2), "{:?}", released.duration_since(started));
    assert_eq!(wakes.get(), 1);
}

#[test]
fn drop_wakes_a_blocked_waiter_once_and_nothing_follows() {
    let peer = Peer::start();
    let (wake, wakes, tokens) = counting_wake();
    let client = CultMeshRudpSubscriptionClient::connect_with_wake(options(&peer), wake).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    peer.subscribe_id();
    peer.stall();
    let pump = client.pump_liveness();
    let (ready, waiter) = blocked_waiter(tokens);
    ready.recv_timeout(Duration::from_secs(5)).unwrap();
    let started = Instant::now();
    drop(client);
    let released = waiter.join().unwrap().expect("the pump's last wake released the waiter");
    assert!(released.duration_since(started) < Duration::from_millis(300), "{:?}", released.duration_since(started));
    assert!(pump.upgrade().is_none(), "the thread has ended");
    assert_eq!(wakes.get(), 1, "joined, so the count is final");
    peer.send(&single_change("late", "sub-1"));
    thread::sleep(Duration::from_millis(200));
    assert_eq!(wakes.get(), 1, "nothing wakes after the last wake");
}

#[test]
fn close_during_a_reconnect_wakes_a_blocked_waiter_within_the_same_bound() {
    let (wake, wakes, tokens) = counting_wake();
    let (_peer, client) = reconnecting_with(|options| CultMeshRudpSubscriptionClient::connect_with_wake(options, wake).unwrap());
    // The snapshot and the disconnect have each woken and been drained; their stored token is not this test's wake.
    wakes.wait_for(2);
    while tokens.try_recv().is_ok() {}
    let before = wakes.get();
    let (ready, waiter) = blocked_waiter(tokens);
    ready.recv_timeout(Duration::from_secs(5)).unwrap();
    let started = Instant::now();
    assert!(!client.close());
    let released = waiter.join().unwrap().expect("the pump's last wake released the waiter");
    assert!(released.duration_since(started) < Duration::from_millis(300), "{:?}", released.duration_since(started));
    assert_eq!(wakes.get(), before + 2, "the abandoned reconnect's Disconnected woke, and then the pump's last wake");
}

#[test]
fn a_panicking_wake_does_not_stop_the_pump() {
    let peer = Peer::start();
    let (counted, wakes, _tokens) = counting_wake();
    let calls = AtomicUsize::new(0);
    let wake = move || {
        if calls.fetch_add(1, Ordering::SeqCst) == 0 {
            panic!("the first wake panics");
        }
        counted();
    };
    let client = CultMeshRudpSubscriptionClient::connect_with_wake(options_ending_sessions(&peer), wake).unwrap();
    subscribed(&peer, &client); // the snapshot was queued before its wake panicked
    peer.send(&single_change("later", "sub-1"));
    wakes.wait_for(1);
    assert_eq!(keys(&drain_events(&client, 1)[0]), ["k"]);
    peer.disconnect();
    wakes.wait_for(2);
    disconnect_reason(&drain_events(&client, 1)[0]);
}

#[test]
fn a_wake_may_drain_unsubscribe_and_resubscribe_without_deadlock() {
    let peer = Peer::start();
    let once = AtomicBool::new(false);
    let (client, reports) = draining_client(options(&peer), move |client| {
        if !once.swap(true, Ordering::SeqCst) {
            client.unsubscribe("other").unwrap();
            client.resubscribe_all().unwrap();
        }
    });
    subscribed_via_wake(&peer, &client, &reports);
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "other"));
    let (message_id, subscription_id) = peer.subscribe_id();
    assert_eq!(subscription_id, "sub-1", "the pump went on to resend the subscription");
    peer.send(&snapshot_answering(&message_id));
    let held = report(&reports);
    assert!(matches!(held.as_slice(), [CultMeshSubscriptionEvent::Snapshot { .. }]), "{held:?}");
    let client = Arc::try_unwrap(client).ok().expect("no wake holds the client");
    assert!(client.close(), "and the pump still shuts down");
}

#[test]
fn the_last_handle_dropped_on_the_pump_thread_ends_the_pump_cleanly() {
    let peer = Peer::start();
    let slot: Arc<OnceLock<Weak<CultMeshRudpSubscriptionClient>>> = Arc::new(OnceLock::new());
    let (upgraded, upgraded_seen) = mpsc::channel();
    let (owner_dropped, owner_dropped_seen) = mpsc::channel::<()>();
    let owner_dropped_seen = Mutex::new(owner_dropped_seen);
    let finished = Arc::new(AtomicBool::new(false));
    let first = AtomicBool::new(true);
    let (wake_slot, wake_finished) = (slot.clone(), finished.clone());
    let client = Arc::new(
        CultMeshRudpSubscriptionClient::connect_with_wake(options(&peer), move || {
            if !first.swap(false, Ordering::SeqCst) {
                return;
            }
            let Some(held) = wake_slot.get().and_then(Weak::upgrade) else { return };
            upgraded.send(()).unwrap();
            owner_dropped_seen.lock().unwrap().recv_timeout(Duration::from_secs(5)).expect("the owner dropped its handle");
            // The owner's handle is gone: this is the last one, and it drops on the pump thread.
            drop(held);
            wake_finished.store(true, Ordering::SeqCst);
        })
        .unwrap(),
    );
    slot.set(Arc::downgrade(&client)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    serve_rows(&peer);
    upgraded_seen.recv_timeout(Duration::from_secs(5)).expect("the wake upgraded its handle");
    drop(client);
    owner_dropped.send(()).unwrap();
    // The pump ends after the wake returns: it sends the unsubscribes and the goodbye.
    peer.expect(PeerEvent::Goodbye(b"subscription-closed".to_vec()));
    assert!(finished.load(Ordering::SeqCst), "the wake ran to its end: dropping the last handle did not panic");
}

/// A panic payload whose own drop panics.
struct PayloadBomb;

impl Drop for PayloadBomb {
    fn drop(&mut self) {
        panic!("the payload's drop panics");
    }
}

#[test]
fn a_wake_that_panics_with_a_payload_whose_drop_panics_does_not_stop_the_pump() {
    let peer = Peer::start();
    let (counted, wakes, _tokens) = counting_wake();
    let calls = AtomicUsize::new(0);
    let wake = move || {
        if calls.fetch_add(1, Ordering::SeqCst) == 0 {
            std::panic::panic_any(PayloadBomb);
        }
        counted();
    };
    let client = CultMeshRudpSubscriptionClient::connect_with_wake(options(&peer), wake).unwrap();
    let pump = client.pump_liveness();
    subscribed(&peer, &client); // the snapshot was queued before its wake panicked
    peer.send(&single_change("later", "sub-1"));
    wakes.wait_for(1);
    assert!(pump.upgrade().is_some(), "the pump is alive");
    assert_eq!(keys(&drain_events(&client, 1)[0]), ["k"]);
}

#[test]
fn the_event_is_counted_before_its_wake_runs() {
    let peer = Peer::start();
    let (weights, seen) = mpsc::channel();
    let (client, reports) = draining_client(options(&peer), move |client| {
        let _ = weights.send(client.undrained_weight());
    });
    subscribed_via_wake(&peer, &client, &reports);
    assert_eq!(seen.recv_timeout(Duration::from_secs(5)).unwrap(), 2, "the snapshot's two documents");
    peer.send(&single_change("later", "sub-1"));
    assert_eq!(keys(&report(&reports)[0]), ["k"]);
    assert_eq!(seen.recv_timeout(Duration::from_secs(5)).unwrap(), 1, "the one change");
}
