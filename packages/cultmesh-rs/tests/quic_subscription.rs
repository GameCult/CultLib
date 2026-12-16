use cultmesh_rs::{
    CultMeshQuicSubscriptionClient, CultMeshQuicSubscriptionOptions, CultMeshSubscriptionEvent,
    MemberRows, NoMembersReason,
};
use cultnet_rs::{
    CultNetMessage, CultNetQuicServerEvent, CultNetQuicServerHub, CultNetQuicServerHubOptions,
    CultNetQuicServerSessionContext, CultNetSchemaDescriptor, CultNetSchemaKind,
    CultNetSchemaMember, CultNetWireContract, DatabaseChangeKind, Selection,
    decode_cultnet_message_from_slice,
};
use pretty_assertions::assert_eq;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::{self, Receiver, Sender};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

enum PeerCommand {
    Send(CultNetMessage),
    Disconnect,
    Stop,
}

struct QuicPeer {
    endpoint: String,
    commands: Sender<PeerCommand>,
    received: Receiver<CultNetMessage>,
    thread: Option<JoinHandle<()>>,
}

impl QuicPeer {
    fn start() -> Self {
        let hub = CultNetQuicServerHub::new(CultNetQuicServerHubOptions::new("quic-sub-peer"))
            .unwrap();
        let endpoint = hub.endpoint_uri().to_string();
        let (commands, cmd_rx) = mpsc::channel();
        let (rx_tx, received) = mpsc::channel();
        let thread = thread::spawn(move || serve(hub, cmd_rx, rx_tx));
        Self {
            endpoint,
            commands,
            received,
            thread: Some(thread),
        }
    }

    fn send(&self, message: CultNetMessage) {
        self.commands.send(PeerCommand::Send(message)).unwrap();
    }

    fn disconnect(&self) {
        self.commands.send(PeerCommand::Disconnect).unwrap();
    }

    fn next(&self) -> CultNetMessage {
        self.received
            .recv_timeout(Duration::from_secs(5))
            .expect("peer received schema message")
    }
}

impl Drop for QuicPeer {
    fn drop(&mut self) {
        let _ = self.commands.send(PeerCommand::Stop);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

fn serve(
    mut hub: CultNetQuicServerHub,
    commands: Receiver<PeerCommand>,
    received: Sender<CultNetMessage>,
) {
    let mut active: Option<CultNetQuicServerSessionContext> = None;
    loop {
        while let Ok(cmd) = commands.try_recv() {
            match cmd {
                PeerCommand::Send(msg) => {
                    if let Some(session) = active.as_ref() {
                        let _ = hub.send_schema_message(session, &msg);
                    }
                }
                PeerCommand::Disconnect => {
                    if let Some(session) = active.take() {
                        let _ = hub.disconnect(&session, b"peer-reset".to_vec());
                    }
                }
                PeerCommand::Stop => return,
            }
        }
        if let Ok(Some(event)) = hub.receive_event_timeout(Duration::from_millis(10)) {
            match event {
                CultNetQuicServerEvent::Connected { session } => {
                    active = Some(session);
                }
                CultNetQuicServerEvent::Frame { frame, .. } => {
                    if frame.channel_id == "schema" {
                        if let Ok(msg) = decode_cultnet_message_from_slice(
                            &frame.payload,
                            CultNetWireContract::CultNetSchemaV0,
                        ) {
                            let _ = received.send(msg);
                        }
                    }
                }
                CultNetQuicServerEvent::Disconnected { session, .. } => {
                    if active
                        .as_ref()
                        .is_some_and(|s| s.session_generation == session.session_generation)
                    {
                        active = None;
                    }
                }
            }
        }
    }
}

struct WakeGate {
    count: AtomicUsize,
    lock: Mutex<usize>,
    cv: Condvar,
}

impl WakeGate {
    fn new() -> Arc<Self> {
        Arc::new(Self {
            count: AtomicUsize::new(0),
            lock: Mutex::new(0),
            cv: Condvar::new(),
        })
    }

    fn signal(&self) {
        self.count.fetch_add(1, Ordering::SeqCst);
        let mut g = self.lock.lock().unwrap();
        *g += 1;
        self.cv.notify_all();
    }

    fn wait_until<T>(&self, mut check: impl FnMut() -> Option<T>) -> T {
        let deadline = Instant::now() + Duration::from_secs(5);
        let mut g = self.lock.lock().unwrap();
        loop {
            if let Some(v) = check() {
                return v;
            }
            let remaining = deadline.saturating_duration_since(Instant::now());
            assert!(!remaining.is_zero(), "timed out waiting for subscription event");
            let (next_g, _) = self.cv.wait_timeout(g, remaining).unwrap();
            g = next_g;
        }
    }
}

fn session_messages() -> Vec<CultNetMessage> {
    use serde::Deserialize;
    let path = concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../../tests/vectors/database-subscription/session.msgpack"
    );
    let bytes = std::fs::read(path).expect("database-subscription vector is committed");
    let mut cursor = std::io::Cursor::new(bytes.as_slice());
    let mut out = Vec::new();
    while (cursor.position() as usize) < bytes.len() {
        let start = cursor.position() as usize;
        let mut de = rmp_serde::Deserializer::new(&mut cursor);
        serde::de::IgnoredAny::deserialize(&mut de).expect("msgpack frame");
        let frame = &bytes[start..cursor.position() as usize];
        out.push(
            decode_cultnet_message_from_slice(frame, CultNetWireContract::CultNetSchemaV0)
                .unwrap(),
        );
    }
    out
}

fn vector_selection(msgs: &[CultNetMessage]) -> Selection {
    match &msgs[0] {
        CultNetMessage::DatabaseSubscribeV1 { selection, .. } => selection.clone(),
        other => panic!("expected DatabaseSubscribeV1, got {other:?}"),
    }
}

fn snapshot_answering(msgs: &[CultNetMessage], answered: &str) -> (CultNetMessage, String, String) {
    let mut snapshot = msgs[1].clone();
    let CultNetMessage::SnapshotResponseRawV1 {
        message_id,
        documents,
        ..
    } = &mut snapshot
    else {
        panic!("expected SnapshotResponseRawV1");
    };
    *message_id = answered.into();
    let doc = &documents.as_ref().expect("vector snapshot has documents")[0];
    let schema_id = doc.schema_id.clone();
    let hash = doc.schema_content_hash.clone().expect("vector names hash");
    (snapshot, schema_id, hash)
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

#[test]
fn quic_subscription_delivers_snapshot_commit_member_rows_wake_and_clean_close() {
    let vectors = session_messages();
    let peer = QuicPeer::start();
    let gate = WakeGate::new();
    let wake_gate = Arc::clone(&gate);

    let client = CultMeshQuicSubscriptionClient::connect_with_wake(
        CultMeshQuicSubscriptionOptions::new(&peer.endpoint, "quic-sub-client"),
        move || wake_gate.signal(),
    )
    .unwrap();
    let liveness = client.pump_liveness();
    assert!(liveness.upgrade().is_some());

    client
        .subscribe("sub-1", vector_selection(&vectors))
        .unwrap();

    let (sub_msg_id, sub_id) = match peer.next() {
        CultNetMessage::DatabaseSubscribeV1 {
            message_id,
            subscription_id,
            ..
        } => (message_id, subscription_id),
        other => panic!("expected DatabaseSubscribeV1, got {other:?}"),
    };
    assert_eq!(sub_id, "sub-1");

    let (snapshot_msg, schema_id, hash) = snapshot_answering(&vectors, &sub_msg_id);
    peer.send(snapshot_msg);

    // Pump requests member rows for (schema_id, hash).
    let cat_msg_id = match peer.next() {
        CultNetMessage::SchemaCatalogRequest {
            message_id,
            include_members,
            schema_ids,
            ..
        } => {
            assert_eq!(include_members, Some(true));
            assert_eq!(schema_ids, Some(vec![schema_id.clone()]));
            message_id
        }
        other => panic!("expected SchemaCatalogRequest, got {other:?}"),
    };
    let members = vec![member(0, "id"), member(1, "title")];
    peer.send(CultNetMessage::SchemaCatalogResponse {
        message_id: cat_msg_id,
        schemas: vec![CultNetSchemaDescriptor {
            schema_id: schema_id.clone(),
            kind: CultNetSchemaKind::DocumentPayload,
            schema_version: None,
            document_type: None,
            title: None,
            wire_contracts: vec![CultNetWireContract::CultNetSchemaV0],
            content_hash: hash,
            schema_json: None,
            members: Some(members.clone()),
        }],
    });

    let snap = gate.wait_until(|| client.try_drain().into_iter().next());
    match snap {
        CultMeshSubscriptionEvent::Snapshot {
            subscription_id,
            documents,
        } => {
            assert_eq!(subscription_id, "sub-1");
            assert!(!documents.is_empty());
            assert_eq!(documents[0].members, MemberRows::Served(members.clone().into()));
        }
        other => panic!("expected Snapshot, got {other:?}"),
    }

    // Deliver a DatabaseChangeRaw update matching the vector's subscription.
    peer.send(CultNetMessage::DatabaseChangeRaw {
        message_id: "chg-1".into(),
        subscription_id: "sub-1".into(),
        change_kind: DatabaseChangeKind::Removed,
        document: None,
        record_key: Some("k-removed".into()),
        schema_id: Some(schema_id.clone()),
        commit_id: None,
        commit_count: None,
    });
    let commit = gate.wait_until(|| client.try_drain().into_iter().next());
    match commit {
        CultMeshSubscriptionEvent::Commit {
            subscription_id,
            changes,
        } => {
            assert_eq!(subscription_id, "sub-1");
            assert_eq!(changes.len(), 1);
            assert_eq!(changes[0].kind, DatabaseChangeKind::Removed);
            assert_eq!(changes[0].record_key, "k-removed");
            assert_eq!(changes[0].record, None);
        }
        other => panic!("expected Commit, got {other:?}"),
    }

    // Disconnect from peer -> Disconnected event, then resubscribe_all reconnects.
    peer.disconnect();
    let disc = gate.wait_until(|| client.try_drain().into_iter().next());
    assert!(matches!(disc, CultMeshSubscriptionEvent::Disconnected { .. }));

    client.resubscribe_all().unwrap();
    let resub_id = match peer.next() {
        CultNetMessage::DatabaseSubscribeV1 { message_id, .. } => message_id,
        other => panic!("expected resubscribe DatabaseSubscribeV1, got {other:?}"),
    };
    let mut resub_msg = vectors[1].clone();
    if let CultNetMessage::SnapshotResponseRawV1 {
        message_id,
        documents,
        ..
    } = &mut resub_msg
    {
        *message_id = resub_id;
        let first = documents.as_mut().unwrap()[0].clone();
        *documents = Some(vec![cultnet_rs::SelectionDocumentRecord {
            schema_content_hash: None,
            ..first
        }]);
    }
    peer.send(resub_msg);
    let resub_snap = gate.wait_until(|| client.try_drain().into_iter().next());
    match resub_snap {
        CultMeshSubscriptionEvent::Snapshot { documents, .. } => {
            assert_eq!(documents.len(), 1);
            assert_eq!(
                documents[0].members,
                MemberRows::NoMembers(NoMembersReason::RecordNamesNoHash)
            );
        }
        other => panic!("expected resubscribe Snapshot, got {other:?}"),
    }

    let acked = client.close();
    assert!(acked);
    assert!(matches!(
        peer.next(),
        CultNetMessage::DatabaseUnsubscribe { subscription_id, .. } if subscription_id == "sub-1"
    ));
    assert!(liveness.upgrade().is_none(), "pump thread must exit on close");
    assert!(gate.count.load(Ordering::SeqCst) >= 4);
}
