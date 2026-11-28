//! The RUDP subscription client against a scripted peer (a real RUDP session on a loopback socket that replays the
//! C#-written `database-subscription` vector), and against a live C# subscription server when asked to.

use cultmesh_rs::{CultMeshRudpSubscriptionClient, CultMeshRudpSubscriptionOptions, CultMeshSubscriptionEvent};
use cultnet_rs::{
    Change, CultNetErrorCode, CultNetMessage, CultNetRudpSocketMode, CultNetRudpSocketTransportConnection,
    CultNetRudpSocketTransportOptions, CultNetWireContract, DatabaseChangeKind, Selection, SubscriptionEvent,
    decode_cultnet_message_from_slice, decode_rudp_packet, encode_cultnet_message_to_vec,
};
use pretty_assertions::assert_eq;
use std::net::{SocketAddr, UdpSocket};
use std::sync::mpsc::{self, Receiver, Sender};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

enum PeerCommand {
    Send(Vec<u8>),
    /// Ends the session and waits for a new Connect.
    Disconnect,
    /// Reads nothing and answers nothing (no pong, no ack) until `Disconnect`: a peer that died without a goodbye.
    Stall,
    Stop,
}

/// A peer that accepts RUDP connects on a loopback socket and reports every schema message it receives.
struct Peer {
    addr: SocketAddr,
    commands: Sender<PeerCommand>,
    received: Receiver<CultNetMessage>,
    thread: Option<JoinHandle<()>>,
}

impl Peer {
    fn start() -> Self {
        let socket = UdpSocket::bind("127.0.0.1:0").unwrap();
        let addr = socket.local_addr().unwrap();
        let (commands, command_rx) = mpsc::channel();
        let (received_tx, received) = mpsc::channel();
        let thread = thread::spawn(move || serve(socket, command_rx, received_tx));
        Self { addr, commands, received, thread: Some(thread) }
    }

    fn send(&self, message: &CultNetMessage) {
        let payload = encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0).unwrap();
        self.commands.send(PeerCommand::Send(payload)).unwrap();
    }

    fn send_raw(&self, payload: Vec<u8>) {
        self.commands.send(PeerCommand::Send(payload)).unwrap();
    }

    fn stall(&self) {
        self.commands.send(PeerCommand::Stall).unwrap();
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

fn serve(socket: UdpSocket, commands: Receiver<PeerCommand>, received: Sender<CultNetMessage>) {
    socket.set_read_timeout(Some(Duration::from_millis(2))).unwrap();
    'sessions: loop {
        // The client's connection id is its own epoch: read it from the Connect before the session exists.
        let mut wire = vec![0_u8; 65_535];
        let (length, _) = loop {
            match commands.try_recv() {
                Ok(PeerCommand::Stop) | Err(mpsc::TryRecvError::Disconnected) => return,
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
                    PeerCommand::Stall => loop {
                        match commands.recv() {
                            Ok(PeerCommand::Disconnect) => continue 'sessions,
                            Ok(PeerCommand::Stop) | Err(_) => return,
                            Ok(_) => {}
                        }
                    },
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
        CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Commit { changes, .. }) => {
            changes.iter().map(|Change { record_key, .. }| record_key.as_str()).collect()
        }
        other => panic!("expected a commit, got {other:?}"),
    }
}

fn faulted(event: &CultMeshSubscriptionEvent) -> &str {
    match event {
        CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Faulted { reason }) => reason,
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
    let events = drain_events(&client, 4);
    let CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { subscription_id, documents }) = &events[0]
    else {
        panic!("{events:?}")
    };
    assert_eq!(subscription_id, "sub-1");
    assert_eq!(documents.iter().map(|d| d.record_key.as_str()).collect::<Vec<_>>(), ["a", "b"]);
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
    assert!(events.iter().all(|e| matches!(e, CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { .. }))));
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
    let events = drain_events(&client, 1);
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { .. })));
}

#[test]
fn the_peer_going_away_is_one_disconnected_and_resubscribe_all_reconnects() {
    let peer = Peer::start();
    let client = CultMeshRudpSubscriptionClient::connect(options(&peer)).unwrap();
    client.subscribe("sub-1", vector_selection()).unwrap();
    let (message_id, _) = peer.subscribe_id();
    peer.send(&snapshot_answering(&message_id));
    assert_eq!(drain_events(&client, 1).len(), 1);

    peer.disconnect();
    let events = drain_events(&client, 1);
    assert!(
        matches!(&events[0], CultMeshSubscriptionEvent::Disconnected { reason } if reason.contains("scripted-goodbye")),
        "{events:?}"
    );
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
    let mut options = options(&peer);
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
    let before = thread_count();
    let started = Instant::now();
    drop(client);
    assert!(started.elapsed() < Duration::from_secs(2), "drop joins promptly");
    assert!(matches!(peer.next(), CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "one"));
    assert!(peer.received.recv_timeout(Duration::from_millis(300)).is_err(), "nothing else is sent");
    if cfg!(target_os = "linux") {
        assert!(thread_count() < before, "the pump thread is gone with its handle");
    }
}

fn thread_count() -> usize {
    std::fs::read_dir("/proc/self/task").map(|tasks| tasks.count()).unwrap_or(usize::MAX)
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
    peer.send(&single_change("c1", "sub-1")); // three: at the bound
    peer.send(&single_change("c2", "sub-1")); // four: past it
    peer.send(&single_change("c3", "sub-1"));
    thread::sleep(Duration::from_millis(400)); // the caller is not draining
    let events = client.try_drain();
    assert_eq!(events.len(), 3, "{events:?}");
    assert!(matches!(&events[0], CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { .. })));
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
    assert!(matches!(&drain_events(&client, 1)[0], CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { .. })));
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
    matches!(event, CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { subscription_id, .. }) if subscription_id == "live")
}

fn commit_sizes(events: &[CultMeshSubscriptionEvent]) -> Vec<usize> {
    events
        .iter()
        .filter_map(|e| match e {
            CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Commit { changes, .. }) => Some(changes.len()),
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
    assert!(matches!(&drain_events(&client, 1)[0], CultMeshSubscriptionEvent::Subscription(SubscriptionEvent::Snapshot { .. })));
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
