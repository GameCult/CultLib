//! `tests/vectors/database-change-commit/two-change-commit.msgpack` is written only by the C# reference: two
//! `cultnet.database_change_raw.v0` messages of one commit, every key present, nil where unset. This decodes each into
//! the typed message and re-encodes it to the same bytes, so a rename of `commitId` or `commitCount` in the C# writer, or
//! a drift in the Rust writer's key order, fails here.

use cultnet_rs::*;
use serde::Deserialize;
use std::io::Cursor;

/// The stream's messages as byte slices, split by skipping one value at a time.
fn messages() -> Vec<Vec<u8>> {
    let path = concat!(env!("CARGO_MANIFEST_DIR"), "/../../tests/vectors/database-change-commit/two-change-commit.msgpack");
    let bytes = std::fs::read(path).expect("the vector is committed");
    let mut cursor = Cursor::new(bytes.as_slice());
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
fn a_two_change_commit_written_by_csharp_decodes_typed_and_re_encodes_byte_for_byte() {
    let messages = messages();
    assert_eq!(messages.len(), 2);
    let mut keys = Vec::new();
    for bytes in &messages {
        let message = decode_cultnet_message_from_slice(bytes, CultNetWireContract::CultNetSchemaV0).unwrap();
        let CultNetMessage::DatabaseChangeRaw {
            subscription_id,
            change_kind,
            document,
            record_key,
            schema_id,
            commit_id,
            commit_count,
            ..
        } = &message
        else {
            panic!("expected database_change_raw, got {message:?}");
        };
        assert_eq!(subscription_id, "sub-1");
        assert_eq!(*change_kind, DatabaseChangeKind::Removed);
        assert_eq!(schema_id.as_deref(), Some("schema-note"));
        assert_eq!(commit_id.as_deref(), Some("9f1c0f0e4b7a4c1f9d2e"));
        assert_eq!(*commit_count, Some(2));
        assert!(document.is_none(), "a removed change's document is nil");
        keys.push(record_key.clone().unwrap());
        assert_eq!(&encode_cultnet_message_to_vec(&message, CultNetWireContract::CultNetSchemaV0).unwrap(), bytes);
    }
    assert_eq!(keys, ["note:a", "note:b"]);
}
