//! Focused tests proving strict bin-only bytes decoding for both non-optional `bytes`
//! (`#[cultcache(bytes)] Vec<u8>`) and nullable `bytes?` (`Option<BinBytes>`).

use cultcache_rs::{BinBytes, CultSlots, CultTypeName, DatabaseEntry, decode_payload};

#[derive(Clone, Debug, PartialEq, DatabaseEntry)]
#[cultcache(type = "tests.bin_bytes", schema = "tests.bin_bytes.v1")]
struct BinBytesDoc {
    #[cultcache(key = 0, bytes)]
    required: Vec<u8>,
    #[cultcache(key = 1)]
    optional: Option<BinBytes>,
}

#[derive(Clone, Debug, PartialEq, CultSlots)]
struct BinBytesSlot {
    #[cultcache(key = 0, bytes)]
    required: Vec<u8>,
    #[cultcache(key = 1)]
    optional: Option<BinBytes>,
}

#[test]
fn bin_bytes_type_names_preserve_csharp_byte_array() {
    assert_eq!(BinBytes::cult_type_name(), "System.Byte[]");
    assert_eq!(Option::<BinBytes>::cult_type_name(), "System.Byte[]");
    let members = BinBytesDoc::schema_members();
    assert_eq!(members[0].type_name, "System.Byte[]");
    assert_eq!(members[1].type_name, "System.Byte[]");
}

#[test]
fn bin_bytes_accepts_bin_and_optional_nil_and_rejects_arrays_and_required_nil() {
    // [ [bin(0x01, 0x02)], [bin(0x03, 0x04)] ]
    let both_bin = [0x92u8, 0xc4, 0x02, 0x01, 0x02, 0xc4, 0x02, 0x03, 0x04];
    let doc: BinBytesDoc = decode_payload(&both_bin).unwrap();
    assert_eq!(doc.required, vec![1, 2]);
    assert_eq!(doc.optional.as_deref(), Some(&[3u8, 4u8][..]));
    assert_eq!(rmp_serde::to_vec(&doc).unwrap(), both_bin);

    let slot: BinBytesSlot = decode_payload(&both_bin).unwrap();
    assert_eq!(slot.required, vec![1, 2]);
    assert_eq!(slot.optional.as_deref(), Some(&[3u8, 4u8][..]));

    // [ [bin(0x01, 0x02)], nil ]
    let opt_nil = [0x92u8, 0xc4, 0x02, 0x01, 0x02, 0xc0];
    let doc_nil: BinBytesDoc = decode_payload(&opt_nil).unwrap();
    assert_eq!(doc_nil.required, vec![1, 2]);
    assert_eq!(doc_nil.optional, None);
    assert_eq!(rmp_serde::to_vec(&doc_nil).unwrap(), opt_nil);

    // [ nil, nil ] -> required must fail!
    let req_nil = [0x92u8, 0xc0, 0xc0];
    assert!(rmp_serde::from_slice::<BinBytesDoc>(&req_nil).is_err());
    assert!(decode_payload::<BinBytesDoc>(&req_nil).is_err());
    assert!(rmp_serde::from_slice::<BinBytesSlot>(&req_nil).is_err());

    // [ [1, 2], nil ] -> MessagePack array in required `bytes` MUST fail!
    let req_array = [0x92u8, 0x92, 0x01, 0x02, 0xc0];
    assert!(rmp_serde::from_slice::<BinBytesDoc>(&req_array).is_err());
    assert!(decode_payload::<BinBytesDoc>(&req_array).is_err());
    assert!(rmp_serde::from_slice::<BinBytesSlot>(&req_array).is_err());

    // [ [bin(0x01, 0x02)], [1, 2] ] -> MessagePack array in nullable `bytes?` MUST fail!
    let opt_array = [0x92u8, 0xc4, 0x02, 0x01, 0x02, 0x92, 0x01, 0x02];
    assert!(rmp_serde::from_slice::<BinBytesDoc>(&opt_array).is_err());
    assert!(decode_payload::<BinBytesDoc>(&opt_array).is_err());
    assert!(rmp_serde::from_slice::<BinBytesSlot>(&opt_array).is_err());

    // Direct BinBytes / bin_bytes::deserialize_opt also rejects MessagePack arrays [0x92, 0x01, 0x02]
    let direct_array = [0x92u8, 0x01, 0x02];
    assert!(rmp_serde::from_slice::<BinBytes>(&direct_array).is_err());
    assert!(rmp_serde::from_slice::<Option<BinBytes>>(&direct_array).is_err());
    assert_eq!(
        rmp_serde::from_slice::<BinBytes>(&[0xc4, 0x02, 0x01, 0x02]).unwrap(),
        BinBytes(vec![1, 2])
    );
    assert_eq!(rmp_serde::from_slice::<Option<BinBytes>>(&[0xc0]).unwrap(), None);
}
