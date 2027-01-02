use anyhow::Result;
use cultmesh_rs::{
    CultMesh, CultMeshNodeOptions, CultMeshQuicApplicationOperation,
    CultMeshQuicDocumentPublishOptions, CultMeshQuicDocumentServer,
    CultMeshQuicDocumentServerOptions, CultMeshQuicPollOutcome, CultMeshQuicRawDocumentReceipt,
    CultMeshQuicRejectionReason, CultMeshQuicSnapshotOptions, CultMeshQuicSnapshotQuery,
    CultMeshQuicSubscriptionClient, CultMeshQuicSubscriptionOptions, CultMeshRawDocumentSink,
    CultMeshSnapshotSource, CultMeshSystemClock, cultmesh_documents,
    publish_cultnet_message_to_quic_catalog, request_raw_snapshot_from_quic_catalog,
};
use cultnet_quic::{RpkIdentity, TrustPolicy};
use cultnet_rs::{
    CultNetErrorCode, CultNetMessage, CultNetQuicClientOptions, CultNetQuicSocketOptions,
    CultNetQuicTransportConnection, CultNetRawDocumentRecord, CultNetRawPayloadEncoding,
    CultNetTransportDelivery, CultNetWireContract, GameCultProviderHealthIdentity,
    IdunnServiceIdentity, decode_cultnet_message_from_slice, enroll_service_identity_at,
};
use pretty_assertions::assert_eq;
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

#[derive(Clone, Debug, PartialEq, Eq, cultcache_rs::DatabaseEntry)]
#[cultcache(type = "cultmesh.quic.note", schema = "CultMeshQuicNote")]
struct QuicNote {
    #[cultcache(key = 0)]
    title: String,
    #[cultcache(key = 1)]
    body: String,
}

cultmesh_documents!(QuicTestDocs {
    QuicNote => "cultmesh.quic.note.v0",
});

#[derive(Default)]
struct SinkState {
    receipts: Vec<CultMeshQuicRawDocumentReceipt>,
    authorized: Vec<String>,
    denied_keys: Vec<String>,
}

#[derive(Clone, Default)]
struct TestSink(Arc<Mutex<SinkState>>);

impl TestSink {
    fn denying(keys: &[&str]) -> Self {
        Self(Arc::new(Mutex::new(SinkState {
            denied_keys: keys.iter().map(|s| s.to_string()).collect(),
            ..Default::default()
        })))
    }
}

impl CultMeshRawDocumentSink<cultmesh_rs::CultMeshQuicSessionKey> for TestSink {
    fn authorize_raw_document(&mut self, receipt: &CultMeshQuicRawDocumentReceipt) -> Result<()> {
        let mut state = self.0.lock().unwrap();
        state.authorized.push(receipt.message_id.clone());
        if state.denied_keys.contains(&receipt.document.record_key) {
            anyhow::bail!("not authorized");
        }
        Ok(())
    }

    fn accept_raw_document(&mut self, receipt: CultMeshQuicRawDocumentReceipt) -> Result<()> {
        let mut state = self.0.lock().unwrap();
        if state.denied_keys.contains(&receipt.document.record_key) {
            anyhow::bail!("not authorized");
        }
        state.receipts.push(receipt);
        Ok(())
    }
}

#[derive(Clone, Default)]
struct TestSource(Arc<Mutex<Vec<CultNetRawDocumentRecord>>>);

impl CultMeshSnapshotSource<cultmesh_rs::CultMeshQuicSessionKey> for TestSource {
    fn raw_snapshot(
        &mut self,
        query: &CultMeshQuicSnapshotQuery,
    ) -> Result<Vec<CultNetRawDocumentRecord>> {
        let docs = self.0.lock().unwrap();
        Ok(docs
            .iter()
            .filter(|doc| {
                query
                    .schema_ids
                    .as_ref()
                    .is_none_or(|ids| ids.contains(&doc.schema_id))
                    && query
                        .record_keys
                        .as_ref()
                        .is_none_or(|keys| keys.contains(&doc.record_key))
            })
            .cloned()
            .collect())
    }
}

fn raw_doc(key: &str, stored_at: &str, payload: Vec<u8>) -> CultNetRawDocumentRecord {
    CultNetRawDocumentRecord {
        schema_id: "cultmesh.quic.note.v0".into(),
        record_key: key.into(),
        stored_at: stored_at.into(),
        payload_encoding: CultNetRawPayloadEncoding::Messagepack,
        payload,
        source_runtime_id: None,
        source_agent_id: None,
        source_role: None,
        tags: None,
    }
}

fn poll_until_handled<S, Q, C>(
    server: &mut CultMeshQuicDocumentServer<S, Q, C>,
) -> Result<CultMeshQuicPollOutcome>
where
    S: CultMeshRawDocumentSink<cultmesh_rs::CultMeshQuicSessionKey>,
    Q: CultMeshSnapshotSource<cultmesh_rs::CultMeshQuicSessionKey>,
    C: cultmesh_rs::CultMeshServerClock,
{
    let deadline = Instant::now() + Duration::from_secs(3);
    while Instant::now() < deadline {
        match server.poll_once()? {
            CultMeshQuicPollOutcome::Idle => thread::sleep(Duration::from_millis(5)),
            other => return Ok(other),
        }
    }
    anyhow::bail!("timed out waiting for QUIC document server poll")
}

fn recv_message(client: &mut CultNetQuicTransportConnection) -> Result<CultNetMessage> {
    let deadline = Instant::now() + Duration::from_secs(3);
    while Instant::now() < deadline {
        if let Some(frame) = client.receive_once_timeout(Duration::from_millis(25))? {
            if frame.channel_id == "schema" {
                return decode_cultnet_message_from_slice(
                    &frame.payload,
                    CultNetWireContract::CultNetSchemaV0,
                );
            }
        }
    }
    anyhow::bail!("timed out waiting for QUIC client schema message")
}

#[test]
fn quic_document_server_enforces_write_receipts_idempotency_stored_at_and_unreliable_channel()
-> Result<()> {
    let client_identity = Arc::new(RpkIdentity::generate()?);
    let sink = TestSink::denying(&["denied-key"]);
    let source = TestSource::default();
    let mut server_opts = CultMeshQuicDocumentServerOptions::default();
    server_opts.client_trust = Some(TrustPolicy::allow_list([client_identity.peer_id()]));
    let mut server = CultMeshQuicDocumentServer::new(
        sink.clone(),
        source,
        CultMeshSystemClock::default(),
        server_opts,
    )?;
    let endpoint = server.endpoint_uri().to_string();

    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "receipt-client",
        &endpoint,
        CultNetQuicClientOptions {
            socket_options: CultNetQuicSocketOptions {
                identity: Some(client_identity),
                ..Default::default()
            },
            ..Default::default()
        },
    )?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));

    // Negotiate write receipts via Hello.
    client.send_schema_message(&CultNetMessage::Hello {
        runtime_id: "receipt-client".into(),
        runtime_kind: "rust".into(),
        agent_id: None,
        role: None,
        display_name: None,
        supported_document_types: None,
        supported_mutation_contracts: None,
        supported_message_versions: Some(vec![
            "cultnet.write_admitted.v0".into(),
            "cultnet.error.v1".into(),
        ]),
        transport_profiles: None,
        supports_schema_catalog: None,
    })?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
    let server_hello = recv_message(&mut client)?;
    assert!(matches!(server_hello, CultNetMessage::Hello { .. }));

    // 1. Valid put -> WriteAdmitted + committed once.
    let doc1 = raw_doc("note-1", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x01]);
    let put1 = CultNetMessage::DocumentPutRaw {
        message_id: "msg-1".into(),
        document: doc1.clone(),
    };
    client.send_schema_message(&put1)?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
    assert_eq!(
        recv_message(&mut client)?,
        CultNetMessage::WriteAdmitted {
            message_id: "msg-1".into(),
            operation: "put".into(),
            schema_id: "cultmesh.quic.note.v0".into(),
            record_key: "note-1".into(),
        }
    );
    assert_eq!(sink.0.lock().unwrap().receipts.len(), 1);
    assert_eq!(sink.0.lock().unwrap().authorized, vec!["msg-1"]);

    // 2. Idempotent resend (same messageId, same content) -> WriteAdmitted replayed, sink NOT called again.
    client.send_schema_message(&put1)?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
    assert!(matches!(
        recv_message(&mut client)?,
        CultNetMessage::WriteAdmitted { message_id, .. } if message_id == "msg-1"
    ));
    assert_eq!(sink.0.lock().unwrap().receipts.len(), 1);
    assert_eq!(sink.0.lock().unwrap().authorized, vec!["msg-1"]);

    // 3. Reusing messageId with different content -> ErrorV1(message_invalid, field=messageId).
    let put1_diff = CultNetMessage::DocumentPutRaw {
        message_id: "msg-1".into(),
        document: raw_doc("note-1", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x02]),
    };
    client.send_schema_message(&put1_diff)?;
    match poll_until_handled(&mut server)? {
        CultMeshQuicPollOutcome::ApplicationRejected(rej) => {
            assert_eq!(rej.reason, CultMeshQuicRejectionReason::MessageIdReused);
        }
        other => panic!("expected ApplicationRejected, got {other:?}"),
    }
    match recv_message(&mut client)? {
        CultNetMessage::ErrorV1 {
            code: Some(CultNetErrorCode::MessageInvalid),
            message_id: Some(id),
            details,
            ..
        } => {
            assert_eq!(id, "msg-1");
            assert_eq!(details.and_then(|d| d.field), Some("messageId".into()));
        }
        other => panic!("expected ErrorV1, got {other:?}"),
    }

    // 4. Bad storedAt on denied key -> WriteNotAuthorized comes before StoredAtNotStamp.
    let bad_denied = CultNetMessage::DocumentPutRaw {
        message_id: "msg-denied-bad-stamp".into(),
        document: raw_doc("denied-key", "not-a-stamp", vec![0x81, 0xa1, 0x61, 0x01]),
    };
    client.send_schema_message(&bad_denied)?;
    match poll_until_handled(&mut server)? {
        CultMeshQuicPollOutcome::ApplicationRejected(rej) => {
            assert!(matches!(rej.reason, CultMeshQuicRejectionReason::SinkRefused(_)));
        }
        other => panic!("expected SinkRefused, got {other:?}"),
    }
    assert!(matches!(
        recv_message(&mut client)?,
        CultNetMessage::ErrorV1 {
            code: Some(CultNetErrorCode::WriteNotAuthorized),
            message_id: Some(id),
            ..
        } if id == "msg-denied-bad-stamp"
    ));

    // 5. Bad storedAt on authorized key -> StoredAtNotStamp (field=document).
    let bad_stamp = CultNetMessage::DocumentPutRaw {
        message_id: "msg-bad-stamp".into(),
        document: raw_doc("note-2", "not-a-stamp", vec![0x81, 0xa1, 0x61, 0x01]),
    };
    client.send_schema_message(&bad_stamp)?;
    match poll_until_handled(&mut server)? {
        CultMeshQuicPollOutcome::ApplicationRejected(rej) => {
            assert_eq!(rej.reason, CultMeshQuicRejectionReason::StoredAtNotStamp);
        }
        other => panic!("expected StoredAtNotStamp, got {other:?}"),
    }
    match recv_message(&mut client)? {
        CultNetMessage::ErrorV1 {
            code: Some(CultNetErrorCode::MessageInvalid),
            message_id: Some(id),
            details,
            ..
        } => {
            assert_eq!(id, "msg-bad-stamp");
            assert_eq!(details.and_then(|d| d.field), Some("document".into()));
        }
        other => panic!("expected ErrorV1, got {other:?}"),
    }

    // 6. Write sent over unreliable RFC 9221 datagram -> ChannelNotReliable refusal, id stays free.
    let unreliable_put = CultNetMessage::DocumentPutRaw {
        message_id: "msg-dgram".into(),
        document: raw_doc("note-dgram", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x03]),
    };
    let wire = cultnet_rs::encode_cultnet_message_to_vec(
        &unreliable_put,
        CultNetWireContract::CultNetSchemaV0,
    )?;
    client.send("media", wire)?;
    match poll_until_handled(&mut server)? {
        CultMeshQuicPollOutcome::ApplicationRejected(rej) => {
            assert_eq!(rej.reason, CultMeshQuicRejectionReason::ChannelNotReliable);
        }
        other => panic!("expected ChannelNotReliable, got {other:?}"),
    }
    match recv_message(&mut client)? {
        CultNetMessage::ErrorV1 {
            code: Some(CultNetErrorCode::MessageInvalid),
            message_id: Some(id),
            details,
            ..
        } => {
            assert_eq!(id, "msg-dgram");
            assert_eq!(details.and_then(|d| d.field), Some("channel".into()));
        }
        other => panic!("expected ErrorV1, got {other:?}"),
    }
    // Same messageId sent reliably on 'schema' now succeeds.
    client.send_schema_message(&unreliable_put)?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
    assert!(matches!(
        recv_message(&mut client)?,
        CultNetMessage::WriteAdmitted { message_id, .. } if message_id == "msg-dgram"
    ));

    // 7. Delete on receipt session -> DeleteNotSupported ErrorV1, session stays alive.
    client.send_schema_message(&CultNetMessage::DocumentDelete {
        message_id: "msg-del".into(),
        schema_id: "cultmesh.quic.note.v0".into(),
        record_key: "note-1".into(),
    })?;
    match poll_until_handled(&mut server)? {
        CultMeshQuicPollOutcome::ApplicationRejected(rej) => {
            assert_eq!(rej.operation, CultMeshQuicApplicationOperation::DocumentDelete);
            assert_eq!(rej.reason, CultMeshQuicRejectionReason::DeleteNotSupported);
        }
        other => panic!("expected DeleteNotSupported, got {other:?}"),
    }
    assert!(matches!(
        recv_message(&mut client)?,
        CultNetMessage::ErrorV1 {
            code: Some(CultNetErrorCode::WriteNotAuthorized),
            message_id: Some(id),
            ..
        } if id == "msg-del"
    ));

    Ok(())
}

#[test]
fn quic_document_server_service_identity_rpk_snapshot_budget_and_catalog_helpers() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let server_signer =
        enroll_service_identity_at::<IdunnServiceIdentity>(&dir.path().join("srv.cc"))?;
    let client_signer =
        enroll_service_identity_at::<GameCultProviderHealthIdentity>(&dir.path().join("cli.cc"))?;
    let rogue_signer =
        enroll_service_identity_at::<GameCultProviderHealthIdentity>(&dir.path().join("rogue.cc"))?;

    let server_rpk = Arc::new(server_signer.to_quic_rpk_identity()?);
    let client_rpk = Arc::new(client_signer.to_quic_rpk_identity()?);
    let rogue_rpk = Arc::new(rogue_signer.to_quic_rpk_identity()?);
    let client_peer_id = client_signer.trust_anchor()?.quic_peer_id()?;

    let store: Arc<Mutex<Vec<CultNetRawDocumentRecord>>> = Arc::default();
    let sink_store = Arc::clone(&store);
    let source_store = Arc::clone(&store);

    let mut server_opts = CultMeshQuicDocumentServerOptions::default();
    server_opts.identity = Some(server_rpk);
    server_opts.client_trust = Some(TrustPolicy::allow_list([client_peer_id]));
    server_opts.max_snapshot_response_bytes = 8 * 1024;

    let server = Arc::new(Mutex::new(CultMeshQuicDocumentServer::new(
        move |receipt: CultMeshQuicRawDocumentReceipt| {
            assert_eq!(receipt.session.remote_peer_id, client_peer_id);
            sink_store.lock().unwrap().push(receipt.document);
            Ok(())
        },
        move |query: &CultMeshQuicSnapshotQuery| {
            let docs = source_store.lock().unwrap();
            Ok(docs
                .iter()
                .filter(|d| {
                    query
                        .record_keys
                        .as_ref()
                        .is_none_or(|keys| keys.contains(&d.record_key))
                })
                .cloned()
                .collect())
        },
        CultMeshSystemClock::default(),
        server_opts,
    )?));
    let endpoint = server.lock().unwrap().endpoint_uri().to_string();

    let running = Arc::new(std::sync::atomic::AtomicBool::new(true));
    let bg_running = Arc::clone(&running);
    let bg_server = Arc::clone(&server);
    let bg = thread::spawn(move || {
        while bg_running.load(std::sync::atomic::Ordering::SeqCst) {
            let _ = bg_server.lock().unwrap().poll_once();
            thread::sleep(Duration::from_millis(5));
        }
    });

    // Rogue client is rejected by server TrustPolicy.
    let mut rogue_pub = CultMeshQuicDocumentPublishOptions::odin(&endpoint, "rogue-pub");
    rogue_pub.identity = Some(rogue_rpk);
    rogue_pub.connect_timeout = Duration::from_millis(600);
    rogue_pub.result_window = Duration::from_millis(200);
    let rogue_msg = CultNetMessage::DocumentPutRaw {
        message_id: "rogue-1".into(),
        document: raw_doc("k-rogue", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x01]),
    };
    assert!(publish_cultnet_message_to_quic_catalog(&rogue_msg, rogue_pub).is_err());

    // Authorized node publishes a document > 1200B (exceeds RUDP single fragment, fits QUIC 8 KiB budget).
    let mut node_dir = dir.path().join("node.cc");
    let mut pub_node = CultMesh::create_node(&node_dir, QuicTestDocs, CultMeshNodeOptions::default())?;
    let big_body = "q".repeat(3_000);
    let note = QuicNote {
        title: "large-quic".into(),
        body: big_body.clone(),
    };
    pub_node.put("large-quic", &note)?;

    let mut pub_opts = CultMeshQuicDocumentPublishOptions::odin(&endpoint, "good-pub");
    pub_opts.identity = Some(Arc::clone(&client_rpk));
    pub_node.publish_document_to_quic_catalog("large-quic", &note, pub_opts)?;

    // Unservable document exceeding max_snapshot_response_bytes (8 KiB) is refused with DocumentUnservable.
    let huge_msg = CultNetMessage::DocumentPutRaw {
        message_id: "huge-1".into(),
        document: raw_doc("k-huge", "2026-12-16T00:00:00Z", vec![0xaa; 10_000]),
    };
    let mut huge_opts = CultMeshQuicDocumentPublishOptions::odin(&endpoint, "good-pub");
    huge_opts.identity = Some(Arc::clone(&client_rpk));
    let err = publish_cultnet_message_to_quic_catalog(&huge_msg, huge_opts).unwrap_err();
    assert!(err.to_string().contains("can never be served"), "unexpected error: {err}");

    // Pull snapshot into a second node via request_raw_snapshot_from_quic_catalog & pull_quic_catalog_snapshot.
    let mut snap_opts = CultMeshQuicSnapshotOptions::odin(&endpoint, "good-snap");
    snap_opts.identity = Some(Arc::clone(&client_rpk));
    snap_opts.message_id = "snap-1".into();
    let raw_snap = request_raw_snapshot_from_quic_catalog(snap_opts)?;
    let CultNetMessage::SnapshotResponseRaw { message_id, documents } = raw_snap else {
        panic!("expected SnapshotResponseRaw");
    };
    assert_eq!(message_id, "snap-1");
    assert_eq!(documents.len(), 1);
    assert_eq!(documents[0].record_key, "large-quic");

    node_dir = dir.path().join("puller.cc");
    let mut puller = CultMesh::create_node(&node_dir, QuicTestDocs, CultMeshNodeOptions::default())?;
    let mut pull_opts = CultMeshQuicSnapshotOptions::odin(&endpoint, "good-puller");
    pull_opts.identity = Some(client_rpk);
    let pulled = puller.pull_quic_catalog_snapshot(pull_opts)?;
    assert_eq!(pulled, 1);
    let loaded: QuicNote = puller.get_required("large-quic")?;
    assert_eq!(loaded.body, big_body);

    // Ensure resolve_quic_endpoint handles direct cultnet+quic:// and rejects raw socket/unpinned.
    assert!(CultMesh::resolve_quic_endpoint(&endpoint).is_ok());
    assert!(CultMesh::resolve_quic_endpoint("127.0.0.1:17878").is_err());
    assert!(CultMesh::resolve_quic_endpoint("cultnet+quic://127.0.0.1:17878").is_err());

    running.store(false, std::sync::atomic::Ordering::SeqCst);
    let _ = bg.join();
    Ok(())
}

struct EnvGuard {
    key: &'static str,
    previous: Option<String>,
}

impl EnvGuard {
    fn set(key: &'static str, value: &str) -> Self {
        let previous = std::env::var(key).ok();
        unsafe {
            std::env::set_var(key, value);
        }
        Self { key, previous }
    }
}

impl Drop for EnvGuard {
    fn drop(&mut self) {
        unsafe {
            if let Some(prev) = &self.previous {
                std::env::set_var(self.key, prev);
            } else {
                std::env::remove_var(self.key);
            }
        }
    }
}

#[test]
fn quic_catalog_and_subscription_resolve_cultmesh_uri_with_explicit_trust_policy() -> Result<()> {
    const ENV_KEY: &str = "CULTMESH_URI_QUIC_TRUST_POLICY_PROBE_4A_QUIC";
    const CULTMESH_URI: &str = "cultmesh://quic-trust-policy-probe-4a";

    let client_identity = Arc::new(RpkIdentity::generate()?);
    let store: Arc<Mutex<Vec<CultNetRawDocumentRecord>>> = Arc::default();
    let sink_store = Arc::clone(&store);
    let source_store = Arc::clone(&store);

    let mut server_opts = CultMeshQuicDocumentServerOptions::default();
    server_opts.client_trust = Some(TrustPolicy::allow_list([client_identity.peer_id()]));
    let server = Arc::new(Mutex::new(CultMeshQuicDocumentServer::new(
        move |receipt: CultMeshQuicRawDocumentReceipt| {
            sink_store.lock().unwrap().push(receipt.document);
            Ok(())
        },
        move |query: &CultMeshQuicSnapshotQuery| {
            let docs = source_store.lock().unwrap();
            Ok(docs
                .iter()
                .filter(|d| {
                    query
                        .record_keys
                        .as_ref()
                        .is_none_or(|keys| keys.contains(&d.record_key))
                })
                .cloned()
                .collect())
        },
        CultMeshSystemClock::default(),
        server_opts,
    )?));
    let pinned_endpoint = server.lock().unwrap().endpoint_uri().to_string();
    let unpinned_endpoint = pinned_endpoint
        .split_once('?')
        .map(|(base, _)| base.to_string())
        .expect("pinned endpoint has query");

    let running = Arc::new(std::sync::atomic::AtomicBool::new(true));
    let bg_running = Arc::clone(&running);
    let bg_server = Arc::clone(&server);
    let bg = thread::spawn(move || {
        while bg_running.load(std::sync::atomic::Ordering::SeqCst) {
            let _ = bg_server.lock().unwrap().poll_once();
            thread::sleep(Duration::from_millis(5));
        }
    });

    // 1. Pinned cultmesh:// target with explicit TrustPolicy::AllowAnyRpk succeeds for publish, snapshot, and subscription.
    {
        let _guard = EnvGuard::set(ENV_KEY, &pinned_endpoint);
        let msg = CultNetMessage::DocumentPutRaw {
            message_id: "alias-pinned-1".into(),
            document: raw_doc("k-alias-1", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x01]),
        };
        let mut pub_opts = CultMeshQuicDocumentPublishOptions::odin(CULTMESH_URI, "alias-pub");
        pub_opts.identity = Some(Arc::clone(&client_identity));
        pub_opts.trust_policy = Some(TrustPolicy::AllowAnyRpk);
        publish_cultnet_message_to_quic_catalog(&msg, pub_opts)?;

        let mut snap_opts = CultMeshQuicSnapshotOptions::odin(CULTMESH_URI, "alias-snap");
        snap_opts.message_id = "alias-snap-1".into();
        snap_opts.identity = Some(Arc::clone(&client_identity));
        snap_opts.trust_policy = Some(TrustPolicy::AllowAnyRpk);
        let snap = request_raw_snapshot_from_quic_catalog(snap_opts)?;
        let CultNetMessage::SnapshotResponseRaw { documents, .. } = snap else {
            panic!("expected SnapshotResponseRaw");
        };
        assert_eq!(documents.len(), 1);
        assert_eq!(documents[0].record_key, "k-alias-1");

        let mut sub_opts = CultMeshQuicSubscriptionOptions::new(CULTMESH_URI, "alias-sub");
        sub_opts.identity = Some(Arc::clone(&client_identity));
        sub_opts.trust_policy = Some(TrustPolicy::AllowAnyRpk);
        let sub = CultMeshQuicSubscriptionClient::connect(sub_opts)?;
        assert!(sub.close());
    }

    // 2. Unpinned cultmesh:// target fails closed when trust_policy=None, and succeeds with TrustPolicy::AllowAnyRpk.
    {
        let _guard = EnvGuard::set(ENV_KEY, &unpinned_endpoint);
        let msg = CultNetMessage::DocumentPutRaw {
            message_id: "alias-unpinned-1".into(),
            document: raw_doc("k-alias-2", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x02]),
        };
        let mut fail_opts =
            CultMeshQuicDocumentPublishOptions::odin(CULTMESH_URI, "alias-pub-fail");
        fail_opts.identity = Some(Arc::clone(&client_identity));
        assert!(publish_cultnet_message_to_quic_catalog(&msg, fail_opts).is_err());

        let mut pub_opts = CultMeshQuicDocumentPublishOptions::odin(CULTMESH_URI, "alias-pub-allow");
        pub_opts.identity = Some(Arc::clone(&client_identity));
        pub_opts.trust_policy = Some(TrustPolicy::AllowAnyRpk);
        publish_cultnet_message_to_quic_catalog(&msg, pub_opts)?;
    }

    running.store(false, std::sync::atomic::Ordering::SeqCst);
    let _ = bg.join();
    Ok(())
}

#[test]
fn quic_document_server_fails_closed_by_default_and_transfers_over_5_mib_sequentially() -> Result<()> {
    // 1. Default options (`client_trust: None`) must fail closed and reject unknown client PeerIds.
    let default_server = Arc::new(Mutex::new(CultMeshQuicDocumentServer::new(
        TestSink::default(),
        TestSource::default(),
        CultMeshSystemClock::default(),
        CultMeshQuicDocumentServerOptions::default(),
    )?));
    let default_endpoint = default_server.lock().unwrap().endpoint_uri().to_string();
    let default_running = Arc::new(std::sync::atomic::AtomicBool::new(true));
    let bg_default_running = Arc::clone(&default_running);
    let bg_default_server = Arc::clone(&default_server);
    let bg_default = thread::spawn(move || {
        while bg_default_running.load(std::sync::atomic::Ordering::SeqCst) {
            let _ = bg_default_server.lock().unwrap().poll_once();
            thread::sleep(Duration::from_millis(5));
        }
    });

    let unknown_client_rpk = Arc::new(RpkIdentity::generate()?);
    let mut unauth_pub = CultMeshQuicDocumentPublishOptions::odin(&default_endpoint, "unknown-pub");
    unauth_pub.identity = Some(unknown_client_rpk);
    unauth_pub.connect_timeout = Duration::from_millis(600);
    unauth_pub.result_window = Duration::from_millis(200);
    let probe_msg = CultNetMessage::DocumentPutRaw {
        message_id: "unauth-1".into(),
        document: raw_doc("k-unauth", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x01]),
    };
    assert!(publish_cultnet_message_to_quic_catalog(&probe_msg, unauth_pub).is_err());
    assert_eq!(default_server.lock().unwrap().session_count(), 0);
    default_running.store(false, std::sync::atomic::Ordering::SeqCst);
    let _ = bg_default.join();

    // 2. A healthy session transferring > 5 MiB across sequential writes & snapshot reads stays alive
    //    even with the default 4 MiB per-session in-flight cap (B5 regression).
    let client_rpk = Arc::new(RpkIdentity::generate()?);
    let client_peer_id = client_rpk.peer_id();
    let latest_doc: Arc<Mutex<Option<CultNetRawDocumentRecord>>> = Arc::new(Mutex::new(None));
    let sink_doc = Arc::clone(&latest_doc);
    let source_doc = Arc::clone(&latest_doc);

    let mut server_opts = CultMeshQuicDocumentServerOptions::default();
    server_opts.client_trust = Some(TrustPolicy::allow_list([client_peer_id]));
    assert_eq!(server_opts.max_admitted_payload_bytes_per_session, 4 * 1024 * 1024);

    let mut server = CultMeshQuicDocumentServer::new(
        move |receipt: CultMeshQuicRawDocumentReceipt| {
            *sink_doc.lock().unwrap() = Some(receipt.document);
            Ok(())
        },
        move |_query: &CultMeshQuicSnapshotQuery| {
            Ok(source_doc.lock().unwrap().iter().cloned().collect())
        },
        CultMeshSystemClock::default(),
        server_opts,
    )?;
    let endpoint = server.endpoint_uri().to_string();

    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "stream-5mib-client",
        &endpoint,
        CultNetQuicClientOptions {
            socket_options: CultNetQuicSocketOptions {
                identity: Some(client_rpk),
                ..Default::default()
            },
            ..Default::default()
        },
    )?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));

    client.send_schema_message(&CultNetMessage::Hello {
        runtime_id: "stream-5mib-client".into(),
        runtime_kind: "rust".into(),
        agent_id: None,
        role: None,
        display_name: None,
        supported_document_types: None,
        supported_mutation_contracts: None,
        supported_message_versions: Some(vec![
            "cultnet.write_admitted.v0".into(),
            "cultnet.error.v1".into(),
        ]),
        transport_profiles: None,
        supports_schema_catalog: None,
    })?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
    assert!(matches!(recv_message(&mut client)?, CultNetMessage::Hello { .. }));

    let chunk_payload = vec![0xab_u8; 256 * 1024];
    let iterations = 24usize; // 24 * 256 KiB write + 24 * 256 KiB snapshot read = > 12 MiB total
    for idx in 0..iterations {
        let msg_id = format!("stream-put-{idx}");
        let snap_id = format!("stream-snap-{idx}");
        client.send_schema_message(&CultNetMessage::DocumentPutRaw {
            message_id: msg_id.clone(),
            document: raw_doc("stream-key", "2026-12-16T00:00:00Z", chunk_payload.clone()),
        })?;
        assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
        assert!(matches!(
            recv_message(&mut client)?,
            CultNetMessage::WriteAdmitted { message_id, .. } if message_id == msg_id
        ));

        client.send_schema_message(&CultNetMessage::SnapshotRequest {
            message_id: snap_id.clone(),
            schema_ids: None,
            record_keys: Some(vec!["stream-key".into()]),
        })?;
        assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
        match recv_message(&mut client)? {
            CultNetMessage::SnapshotResponseRaw { message_id, documents } => {
                assert_eq!(message_id, snap_id);
                assert_eq!(documents.len(), 1);
                assert_eq!(documents[0].payload.len(), chunk_payload.len());
            }
            other => panic!("expected SnapshotResponseRaw, got {other:?}"),
        }
    }
    assert_eq!(server.session_count(), 1);
    Ok(())
}

#[test]
fn quic_document_server_rejects_unreliable_datagram_spoofing_schema_channel() -> Result<()> {
    let client_identity = Arc::new(RpkIdentity::generate()?);
    let sink = TestSink::default();
    let source = TestSource::default();
    let mut server_opts = CultMeshQuicDocumentServerOptions::default();
    server_opts.client_trust = Some(TrustPolicy::allow_list([client_identity.peer_id()]));
    let mut server = CultMeshQuicDocumentServer::new(
        sink.clone(),
        source,
        CultMeshSystemClock::default(),
        server_opts,
    )?;
    let endpoint = server.endpoint_uri().to_string();

    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "dgram-spoof-client",
        &endpoint,
        CultNetQuicClientOptions {
            socket_options: CultNetQuicSocketOptions {
                identity: Some(client_identity),
                ..Default::default()
            },
            ..Default::default()
        },
    )?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));

    client.send_schema_message(&CultNetMessage::Hello {
        runtime_id: "dgram-spoof-client".into(),
        runtime_kind: "rust".into(),
        agent_id: None,
        role: None,
        display_name: None,
        supported_document_types: None,
        supported_mutation_contracts: None,
        supported_message_versions: Some(vec![
            "cultnet.write_admitted.v0".into(),
            "cultnet.error.v1".into(),
        ]),
        transport_profiles: None,
        supports_schema_catalog: None,
    })?;
    assert!(matches!(poll_until_handled(&mut server)?, CultMeshQuicPollOutcome::Handled));
    assert!(matches!(recv_message(&mut client)?, CultNetMessage::Hello { .. }));

    // Force client to send a "schema"-labelled RFC 9221 datagram carrying a raw write.
    for ch in &mut client.profile.transports[0].channels {
        if ch.channel_id == "schema" {
            ch.delivery = CultNetTransportDelivery::Unreliable;
        }
    }
    let spoofed_put = CultNetMessage::DocumentPutRaw {
        message_id: "msg-spoofed-schema-dgram".into(),
        document: raw_doc("spoof-key", "2026-12-16T00:00:00Z", vec![0x81, 0xa1, 0x61, 0x09]),
    };
    let wire = cultnet_rs::encode_cultnet_message_to_vec(
        &spoofed_put,
        CultNetWireContract::CultNetSchemaV0,
    )?;
    client.send("schema", wire)?;

    match poll_until_handled(&mut server)? {
        CultMeshQuicPollOutcome::ApplicationRejected(rej) => {
            assert_eq!(rej.reason, CultMeshQuicRejectionReason::ChannelNotReliable);
        }
        other => panic!("expected ChannelNotReliable rejection, got {other:?}"),
    }
    assert!(sink.0.lock().unwrap().receipts.is_empty());
    match recv_message(&mut client)? {
        CultNetMessage::ErrorV1 {
            code: Some(CultNetErrorCode::MessageInvalid),
            message_id: Some(id),
            details,
            ..
        } => {
            assert_eq!(id, "msg-spoofed-schema-dgram");
            assert_eq!(details.and_then(|d| d.field), Some("channel".into()));
        }
        other => panic!("expected ErrorV1 for unreliable schema spoof, got {other:?}"),
    }
    Ok(())
}
