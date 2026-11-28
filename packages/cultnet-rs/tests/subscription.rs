//! The two subscription messages and the transport-free assembler. The bounds and faults mirror the C# client's
//! `HandleChange`; each has a test that fails without it.

use cultnet_rs::*;
use rmpv::Value;

fn s(text: &str) -> Value {
    Value::from(text)
}

fn decode(entries: Vec<(&str, Value)>) -> anyhow::Result<CultNetMessage> {
    let map = Value::Map(entries.into_iter().map(|(key, value)| (s(key), value)).collect());
    decode_cultnet_message_from_slice(&rmp_serde::to_vec(&map).unwrap(), CultNetWireContract::CultNetSchemaV0)
}

fn removed(extra: Vec<(&str, Value)>) -> anyhow::Result<CultNetMessage> {
    let mut entries = vec![
        ("schemaVersion", s("cultnet.database_change_raw.v0")),
        ("messageId", s("m1")),
        ("subscriptionId", s("sub")),
        ("changeKind", s("removed")),
        ("recordKey", s("k")),
        ("schemaId", s("note")),
    ];
    entries.extend(extra);
    decode(entries)
}

fn error_text(result: anyhow::Result<CultNetMessage>) -> String {
    format!("{:#}", result.expect_err("the decoder refuses this"))
}

fn record(key: &str) -> SelectionDocumentRecord {
    SelectionDocumentRecord {
        schema_id: "note".into(),
        schema_name: None,
        schema_version: None,
        schema_content_hash: None,
        record_key: key.into(),
        stored_at: "2026-11-28T00:00:00Z".into(),
        payload_encoding: "messagepack".into(),
        payload: vec![0x90],
        source_runtime_id: None,
        source_agent_id: None,
        source_role: None,
        tags: None,
    }
}

fn change(message_id: &str, subscription: &str, key: &str, commit: Option<(&str, u32)>) -> CultNetMessage {
    CultNetMessage::DatabaseChangeRaw {
        message_id: message_id.into(),
        subscription_id: subscription.into(),
        change_kind: DatabaseChangeKind::Updated,
        document: Some(record(key)),
        record_key: None,
        schema_id: None,
        commit_id: commit.map(|(id, _)| id.into()),
        commit_count: commit.map(|(_, count)| count),
    }
}

fn snapshot(message_id: &str, keys: &[&str]) -> CultNetMessage {
    CultNetMessage::SnapshotResponseRawV1 {
        message_id: message_id.into(),
        matched: keys.len() as u32,
        as_of: 1,
        next: None,
        headers: None,
        documents: Some(keys.iter().map(|key| record(key)).collect()),
        edges: None,
        shard_id: None,
        shard_epoch: None,
        shard_log_sequence: None,
    }
}

fn live(subscription: &str) -> SubscriptionAssembler {
    let mut assembler = SubscriptionAssembler::new();
    assembler.begin(subscription, &format!("begin-{subscription}")).unwrap();
    assert_eq!(assembler.accept(snapshot(&format!("begin-{subscription}"), &[])).len(), 1);
    assembler
}

fn keys(event: &SubscriptionEvent) -> Vec<String> {
    match event {
        SubscriptionEvent::Commit { changes, .. } => changes.iter().map(|change| change.record_key.clone()).collect(),
        other => panic!("expected a commit, got {other:?}"),
    }
}

fn faulted(events: &[SubscriptionEvent]) -> &str {
    match events {
        [SubscriptionEvent::Faulted { reason }] => reason,
        other => panic!("expected one fault, got {other:?}"),
    }
}

#[test]
fn a_removal_unsubscribe_and_a_change_round_trip_in_the_writers_key_order() {
    for message in [
        change("m", "sub", "k", Some(("c", 2))),
        change("m", "sub", "k", None),
        CultNetMessage::DatabaseUnsubscribe { message_id: "m".into(), subscription_id: "sub".into() },
    ] {
        let bytes = encode_cultnet_message_to_vec(&message, CultNetWireContract::CultNetSchemaV0).unwrap();
        assert_eq!(decode_cultnet_message_from_slice(&bytes, CultNetWireContract::CultNetSchemaV0).unwrap(), message);
    }
}

#[test]
fn a_change_encodes_every_key_with_nil_where_unset() {
    let value = encode_cultnet_message_for_wire(&change("m", "sub", "k", None), CultNetWireContract::CultNetSchemaV0).unwrap();
    let keys: Vec<_> = value.as_map().unwrap().iter().map(|(key, _)| key.as_str().unwrap().to_string()).collect();
    assert_eq!(
        keys,
        ["schemaVersion", "messageId", "subscriptionId", "changeKind", "document", "recordKey", "schemaId", "commitId", "commitCount"]
    );
    let nil: Vec<_> = value.as_map().unwrap().iter().filter(|(_, v)| v.is_nil()).map(|(k, _)| k.as_str().unwrap()).collect();
    assert_eq!(nil, ["recordKey", "schemaId", "commitId", "commitCount"]);
}

#[test]
fn decode_refuses_an_added_or_updated_change_without_a_document() {
    for kind in ["added", "updated"] {
        let result = decode(vec![
            ("schemaVersion", s("cultnet.database_change_raw.v0")),
            ("messageId", s("m")),
            ("subscriptionId", s("sub")),
            ("changeKind", s(kind)),
            ("document", Value::Nil),
        ]);
        assert!(error_text(result).contains("must carry a document"));
    }
}

#[test]
fn decode_refuses_a_removal_without_record_key_or_schema_id() {
    for dropped in ["recordKey", "schemaId"] {
        let mut entries = vec![
            ("schemaVersion", s("cultnet.database_change_raw.v0")),
            ("messageId", s("m")),
            ("subscriptionId", s("sub")),
            ("changeKind", s("removed")),
            ("recordKey", s("k")),
            ("schemaId", s("note")),
        ];
        entries.retain(|(key, _)| *key != dropped);
        assert!(error_text(decode(entries)).contains("recordKey and schemaId"));
    }
}

#[test]
fn decode_refuses_a_commit_count_below_two_an_empty_commit_id_and_a_half_set_pair() {
    assert!(error_text(removed(vec![("commitId", s("c")), ("commitCount", Value::from(1))])).contains("commitCount"));
    assert!(error_text(removed(vec![("commitId", s("")), ("commitCount", Value::from(2))])).contains("commitId"));
    assert!(error_text(removed(vec![("commitCount", Value::from(2))])).contains("together"));
    assert!(error_text(removed(vec![("commitId", s("c"))])).contains("together"));
    removed(vec![("commitId", s("c")), ("commitCount", Value::from(2))]).expect("a well-formed commit part decodes");
}

#[test]
fn decode_refuses_a_duplicate_key_and_an_unknown_change_kind() {
    let text = error_text(removed(vec![("recordKey", s("other"))])); assert!(text.contains("duplicate field"), "{text}");
    let result = decode(vec![
        ("schemaVersion", s("cultnet.database_change_raw.v0")),
        ("messageId", s("m")),
        ("subscriptionId", s("sub")),
        ("changeKind", s("renamed")),
    ]);
    assert!(result.is_err());
}

#[test]
fn a_two_part_commit_is_one_commit_in_arrival_order_and_never_partial() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "sub", "k1", Some(("c", 2)))).is_empty(), "the first part is held");
    let events = assembler.accept(change("b", "sub", "k2", Some(("c", 2))));
    assert_eq!(events.len(), 1);
    assert_eq!(keys(&events[0]), ["k1", "k2"]);
}

#[test]
fn a_single_change_is_a_one_change_commit() {
    let mut assembler = live("sub");
    let events = assembler.accept(change("a", "sub", "k1", None));
    assert_eq!(keys(&events[0]), ["k1"]);
}

#[test]
fn a_removal_reports_the_messages_key_and_schema() {
    let mut assembler = live("sub");
    let events = assembler.accept(removed(vec![]).unwrap());
    let SubscriptionEvent::Commit { changes, .. } = &events[0] else { panic!("{events:?}") };
    assert_eq!((changes[0].kind, changes[0].record_key.as_str(), changes[0].schema_id.as_str()), (DatabaseChangeKind::Removed, "k", "note"));
    assert!(changes[0].document.is_none());
}

#[test]
fn the_sixty_fifth_incomplete_commit_faults_and_the_sixty_fourth_does_not() {
    let mut assembler = live("sub");
    for index in 0..MAX_PENDING_COMMITS {
        let id = format!("c{index}");
        assert!(assembler.accept(change(&format!("m{index}"), "sub", "k", Some((&id, 2)))).is_empty());
    }
    let events = assembler.accept(change("overflow", "sub", "k", Some(("c-over", 2))));
    assert_eq!(
        faulted(&events),
        "CultNet subscription 'sub': more than 64 commits are incomplete at once."
    );
    assert!(assembler.fault().is_some());
}

#[test]
fn announced_totals_up_to_the_bound_are_held_and_one_change_past_it_faults() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "sub", "k", Some(("one", 999_998)))).is_empty());
    assert!(assembler.accept(change("b", "sub", "k", Some(("two", 2)))).is_empty(), "exactly 1_000_000 is within the bound");
    assert!(assembler.fault().is_none());
    let events = assembler.accept(change("c", "sub", "k", Some(("three", 2))));
    assert_eq!(
        faulted(&events),
        "CultNet subscription 'sub': commit 'three' announces 2 changes; the incomplete commits may announce 1000000 between them."
    );
}

#[test]
fn a_completed_commit_stops_counting_against_the_bound() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "sub", "k", Some(("one", 2)))).is_empty());
    assert_eq!(assembler.accept(change("b", "sub", "k", Some(("one", 2)))).len(), 1);
    assert!(assembler.accept(change("c", "sub", "k", Some(("big", 1_000_000)))).is_empty());
    assert!(assembler.fault().is_none());
}

#[test]
fn a_commit_that_announces_two_different_counts_faults() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "sub", "k", Some(("c", 3)))).is_empty());
    let events = assembler.accept(change("b", "sub", "k", Some(("c", 2))));
    assert_eq!(faulted(&events), "CultNet subscription 'sub': commit 'c' announces 3 and 2 changes.");
}

#[test]
fn a_message_id_delivered_twice_in_one_commit_faults() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "sub", "k", Some(("c", 3)))).is_empty());
    let events = assembler.accept(change("a", "sub", "k2", Some(("c", 3))));
    assert_eq!(faulted(&events), "CultNet subscription 'sub': commit 'c' delivered message 'a' twice.");
}

#[test]
fn after_a_fault_accept_returns_nothing_until_reset_and_the_buffers_are_gone() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "sub", "k", Some(("c", 3)))).is_empty());
    assembler.accept(change("b", "sub", "k", Some(("c", 2))));
    assert!(assembler.accept(change("x", "sub", "k", None)).is_empty());
    assert!(assembler.begin("other", "m").is_err());
    assembler.reset();
    assert!(assembler.fault().is_none());
    // The old commit was dropped by the fault and the subscription by the reset.
    assert!(assembler.accept(change("c3", "sub", "k", Some(("c", 3)))).is_empty());
    assembler.begin("sub", "again").unwrap();
    assert_eq!(assembler.accept(snapshot("again", &["r"])).len(), 1);
    assert_eq!(keys(&assembler.accept(change("y", "sub", "k", None))[0]), ["k"]);
}

#[test]
fn a_change_for_an_ended_or_never_begun_subscription_yields_nothing_and_is_not_buffered() {
    let mut assembler = live("sub");
    assert!(assembler.accept(change("a", "ghost", "k", None)).is_empty());
    assert!(assembler.accept(change("b", "ghost", "k", Some(("c", 2)))).is_empty());
    assembler.end("sub");
    assert!(assembler.accept(change("c", "sub", "k", None)).is_empty());
    // Not buffered: 64 stragglers of distinct commits would fault if they were.
    for index in 0..=MAX_PENDING_COMMITS {
        let id = format!("s{index}");
        assert!(assembler.accept(change(&format!("m{index}"), "sub", "k", Some((&id, 2)))).is_empty());
    }
    assert!(assembler.fault().is_none());
}

#[test]
fn ending_a_subscription_evicts_its_incomplete_commits() {
    let mut assembler = live("sub");
    for index in 0..MAX_PENDING_COMMITS {
        let id = format!("c{index}");
        assert!(assembler.accept(change(&format!("m{index}"), "sub", "k", Some((&id, 2)))).is_empty());
    }
    assembler.end("sub");
    let mut other = assembler;
    other.begin("sub", "b2").unwrap();
    other.accept(snapshot("b2", &[]));
    assert!(other.accept(change("z", "sub", "k", Some(("fresh", 2)))).is_empty());
    assert!(other.fault().is_none(), "the evicted commits no longer count against the bound");
}

#[test]
fn a_snapshot_whose_message_id_was_never_begun_yields_nothing() {
    let mut assembler = SubscriptionAssembler::new();
    assert!(assembler.accept(snapshot("nobody", &["r"])).is_empty());
    assembler.begin("sub", "m").unwrap();
    let events = assembler.accept(snapshot("m", &["r"]));
    assert!(matches!(&events[0], SubscriptionEvent::Snapshot { subscription_id, documents } if subscription_id == "sub" && documents.len() == 1));
    assert!(assembler.accept(snapshot("m", &["r"])).is_empty(), "a snapshot answers its begin once");
}

#[test]
fn changes_that_arrive_before_the_snapshot_follow_it_in_order() {
    let mut assembler = SubscriptionAssembler::new();
    assembler.begin("sub", "m").unwrap();
    assert!(assembler.accept(change("a", "sub", "first", None)).is_empty());
    assert!(assembler.accept(change("b", "sub", "second-a", Some(("c", 2)))).is_empty());
    assert!(assembler.accept(change("c", "sub", "second-b", Some(("c", 2)))).is_empty());
    assert!(assembler.accept(change("d", "sub", "third", None)).is_empty());
    let events = assembler.accept(snapshot("m", &["r"]));
    assert!(matches!(events[0], SubscriptionEvent::Snapshot { .. }));
    let order: Vec<_> = events[1..].iter().map(keys).collect();
    assert_eq!(order, [vec!["first"], vec!["second-a", "second-b"], vec!["third"]]);
}

/// The C#-written session: subscribe, snapshot, a single change, a two-change commit, a removal.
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

#[test]
fn the_csharp_session_decodes_typed_and_its_server_messages_re_encode_byte_for_byte() {
    let messages = session();
    assert_eq!(messages.len(), 6);
    let decoded: Vec<_> = messages
        .iter()
        .map(|bytes| decode_cultnet_message_from_slice(bytes, CultNetWireContract::CultNetSchemaV0).unwrap())
        .collect();
    assert!(matches!(&decoded[0], CultNetMessage::DatabaseSubscribeV1 { subscription_id, .. } if subscription_id == "sub-1"));
    for (message, bytes) in decoded.iter().zip(&messages).skip(1) {
        assert_eq!(&encode_cultnet_message_to_vec(message, CultNetWireContract::CultNetSchemaV0).unwrap(), bytes);
    }
    let CultNetMessage::SnapshotResponseRawV1 { documents: Some(documents), .. } = &decoded[1] else { panic!("{:?}", decoded[1]) };
    assert!(documents.iter().all(|document| document.schema_content_hash.is_some() && document.schema_name.is_some()));
}

#[test]
fn the_csharp_session_drives_the_assembler_to_a_snapshot_and_three_commits() {
    let messages = session();
    let decoded: Vec<_> = messages
        .iter()
        .map(|bytes| decode_cultnet_message_from_slice(bytes, CultNetWireContract::CultNetSchemaV0).unwrap())
        .collect();
    let mut assembler = SubscriptionAssembler::new();
    assembler.begin("sub-1", "subscribe-1").unwrap();
    let events: Vec<_> = decoded.into_iter().skip(1).flat_map(|message| assembler.accept(message)).collect();
    assert_eq!(events.len(), 4, "{events:?}");
    let SubscriptionEvent::Snapshot { documents, .. } = &events[0] else { panic!("{events:?}") };
    assert_eq!(documents.iter().map(|d| d.record_key.as_str()).collect::<Vec<_>>(), ["a", "b"]);
    assert_eq!(keys(&events[1]), ["c"]);
    assert_eq!(keys(&events[2]), ["a", "b"]);
    assert_eq!(keys(&events[3]), ["c"]);
    let SubscriptionEvent::Commit { changes, .. } = &events[3] else { unreachable!() };
    assert_eq!(changes[0].kind, DatabaseChangeKind::Removed);
}

#[test]
fn a_commit_that_announces_one_change_is_a_single_change_not_a_buffered_commit() {
    let mut assembler = live("sub");
    let events = assembler.accept(change("a", "sub", "k1", Some(("c", 1))));
    assert_eq!(keys(&events[0]), ["k1"], "C# treats commitCount <= 1 as no commit");
}

#[test]
fn decode_refuses_an_unsubscribe_or_change_without_its_ids() {
    for (field, other) in [("messageId", "subscriptionId"), ("subscriptionId", "messageId")] {
        let result = decode(vec![
            ("schemaVersion", s("cultnet.database_unsubscribe.v0")),
            (field, s("")),
            (other, s("x")),
        ]);
        assert!(error_text(result).contains(field));
    }
    assert!(error_text(removed(vec![]).and_then(|_| decode(vec![
        ("schemaVersion", s("cultnet.database_change_raw.v0")),
        ("messageId", s("m")),
        ("subscriptionId", s(" ")),
        ("changeKind", s("removed")),
        ("recordKey", s("k")),
        ("schemaId", s("n")),
    ])))
    .contains("subscriptionId"));
}

#[test]
fn a_one_change_announcement_never_counts_against_a_full_buffer() {
    let mut assembler = live("sub");
    for index in 0..MAX_PENDING_COMMITS {
        let id = format!("c{index}");
        assert!(assembler.accept(change(&format!("m{index}"), "sub", "k", Some((&id, 2)))).is_empty());
    }
    let events = assembler.accept(change("single", "sub", "k1", Some(("one", 1))));
    assert_eq!(keys(&events[0]), ["k1"], "a single change is not a buffered commit, so the full cap does not refuse it");
    assert!(assembler.fault().is_none());
}

#[test]
fn an_error_answering_a_subscribe_faults_it_and_the_subscribe_is_no_longer_outstanding() {
    let mut assembler = SubscriptionAssembler::new();
    assembler.begin("sub", "m1").unwrap();
    assembler.begin("other", "m2").unwrap();
    assert!(assembler.refused(Some("unrelated"), ": nope").is_empty(), "an id that is no subscribe's is not ours");
    assert!(assembler.fault().is_none());
    let events = assembler.refused(Some("m1"), ": denied");
    assert_eq!(faulted(&events), "CultNet subscription 'sub' was refused by the peer: denied.");
    assert!(assembler.refused(Some("m2"), "").is_empty(), "one fault, said once");
    assembler.reset();
    assembler.begin("sub", "m1").unwrap();
    assert!(
        assembler.accept(snapshot("m1", &["r"])).iter().any(|e| matches!(e, SubscriptionEvent::Snapshot { .. })),
        "a reset starts clean, so the refused id can be asked again"
    );
}

#[test]
fn an_error_without_a_request_id_faults_only_while_a_subscribe_is_outstanding() {
    let mut assembler = SubscriptionAssembler::new();
    assert!(assembler.refused(None, "").is_empty());
    assembler.begin("sub", "m").unwrap();
    assert_eq!(faulted(&assembler.refused(None, "")), "CultNet subscription was refused by the peer.");
}

#[test]
fn an_answered_subscribe_is_not_refused_afterwards() {
    let mut assembler = live("sub");
    assert!(assembler.refused(Some("begin-sub"), "").is_empty(), "the snapshot already answered it");
    assert!(assembler.fault().is_none());
}
