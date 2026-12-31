use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use cultcache_rs::{BinBytes, CultCache, DatabaseEntry, MAX_PAYLOAD_DEPTH, decode_payload};
use cultgen_parity::generated::*;

fn parity_root() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .parent()
        .unwrap()
        .to_path_buf()
}

fn check_or_write_vector(name: &str, bytes: &[u8]) {
    let path = parity_root().join("vectors").join(name);
    if std::env::var("CULTGEN_WRITE_PARITY_VECTORS").as_deref() == Ok("1") {
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, bytes).unwrap();
        return;
    }
    let committed = std::fs::read(&path)
        .unwrap_or_else(|e| panic!("failed to read vector {}: {e}", path.display()));
    assert_eq!(bytes, committed.as_slice(), "byte-identity mismatch for {name}");
}

fn read_vector(name: &str) -> Vec<u8> {
    let path = parity_root().join("vectors").join(name);
    std::fs::read(&path)
        .unwrap_or_else(|e| panic!("failed to read vector {}: {e}", path.display()))
}

fn canonical_parity_doc() -> ParityDocument {
    ParityDocument {
        id: Segment::try_new("surface_main").unwrap(),
        seq: Seq::try_new(7).unwrap(),
        pct: BoundedPct::try_new(85).unwrap(),
        cap: CapMax::try_new(1000).unwrap(),
        count: NonNegCount::try_new(42).unwrap(),
        weight: FiniteWeight::try_new(1.5).unwrap(),
        font: FontTag::try_new("JetBrainsMono").unwrap(),
        key_char: CharKey::try_new("𝄞").unwrap(),
        channel: ChannelByte::try_new(200).unwrap(),
        raw: vec![0x01, 0x02, 0xfe, 0xff],
        opt_raw: Some(BinBytes::from(vec![0xaa, 0xbb])),
        select: SelectNode {
            bind: Bind {
                path: "root.title".to_string(),
            },
        },
        arg: ArgValue::Bind(Bind {
            path: "arg.path".to_string(),
        }),
        float_val: FloatVal::Const(FloatValConst {
            value: FiniteWeight::try_new(2.25).unwrap(),
        }),
        label_val: LabelVal::Unset,
        root: Some(ParityNode::Branch(ParityNodeBranch {
            child: Some(Box::new(ParityNode::Leaf(ParityNodeLeaf {
                text: "inner".to_string(),
            }))),
            children: vec![
                ParityNode::Leaf(ParityNodeLeaf {
                    text: "c0".to_string(),
                }),
                ParityNode::Branch(ParityNodeBranch {
                    child: None,
                    children: vec![],
                }),
            ],
        })),
        tags: vec!["alpha".to_string(), "beta".to_string()],
        outcomes: vec![
            Outcome::Pending(OutcomePending {
                message: "wait".to_string(),
            }),
            Outcome::Completed(OutcomeCompleted {
                source_version: Some(NonNegCount::try_new(9).unwrap()),
                clear_drafts: true,
            }),
            Outcome::Cancelled,
        ],
        opt_tags: Some(vec!["t0".to_string(), "t1".to_string()]),
        shortcuts: vec!["ctrl+s".to_string()],
        retries: 77,
        tag_label: "custom".to_string(),
        opt_note: Some("note".to_string()),
    }
}

fn canonical_result() -> CommandResult {
    let inv = CommandInvocation {
        invocation_id: "inv-42".to_string(),
        seq: Seq::try_new(3).unwrap(),
    };
    CommandResult::completed(
        &inv,
        Seq::try_new(3).unwrap(),
        Some(NonNegCount::try_new(9_007_199_254_740_995).unwrap()),
        true,
    )
}

fn canonical_validated_doc() -> ValidatedDoc {
    ValidatedDoc::new("valid-doc", vec![0x10, 0x20, 0x30], None).unwrap()
}

fn canonical_batch() -> OutcomeBatch {
    OutcomeBatch {
        outcomes: vec![
            Outcome::Pending(OutcomePending {
                message: "p".to_string(),
            }),
            Outcome::Cancelled,
        ],
    }
}

#[test]
fn canonical_fixtures_match_committed_vectors_and_roundtrip() {
    let doc = canonical_parity_doc();
    let doc_bytes = rmp_serde::to_vec(&doc).unwrap();
    check_or_write_vector("canonical-parity.msgpack", &doc_bytes);
    assert_eq!(decode_payload::<ParityDocument>(&read_vector("canonical-parity.msgpack")).unwrap(), doc);

    let res = canonical_result();
    assert_eq!(res.record_key(), "inv-42:3");
    assert_eq!(res.invocation_id(), "inv-42");
    assert_eq!(res.seq().get(), 3);
    let res_bytes = rmp_serde::to_vec(&res).unwrap();
    check_or_write_vector("canonical-result.msgpack", &res_bytes);
    assert_eq!(decode_payload::<CommandResult>(&read_vector("canonical-result.msgpack")).unwrap(), res);

    let vdoc = canonical_validated_doc();
    assert_eq!(vdoc.title(), "valid-doc");
    assert_eq!(vdoc.payload(), &[0x10, 0x20, 0x30]);
    assert_eq!(vdoc.extra(), None);
    let vdoc_bytes = rmp_serde::to_vec(&vdoc).unwrap();
    check_or_write_vector("canonical-validated.msgpack", &vdoc_bytes);
    assert_eq!(decode_payload::<ValidatedDoc>(&read_vector("canonical-validated.msgpack")).unwrap(), vdoc);

    let batch = canonical_batch();
    let batch_bytes = rmp_serde::to_vec(&batch).unwrap();
    check_or_write_vector("canonical-batch.msgpack", &batch_bytes);
    assert_eq!(decode_payload::<OutcomeBatch>(&read_vector("canonical-batch.msgpack")).unwrap(), batch);

    // CultCache store roundtrip for all 4 DatabaseEntry documents
    let vres = ValidatedResult::ok(
        &CommandInvocation {
            invocation_id: "vr-1".to_string(),
            seq: Seq::try_new(5).unwrap(),
        },
        Seq::try_new(5).unwrap(),
        "ready",
    )
    .unwrap();
    assert_eq!(vres.record_key(), "vr-1:5");
    let vres_bytes = rmp_serde::to_vec(&vres).unwrap();
    check_or_write_vector("canonical-validated-result.msgpack", &vres_bytes);
    assert_eq!(
        decode_payload::<ValidatedResult>(&read_vector("canonical-validated-result.msgpack")).unwrap(),
        vres
    );

    let mut cache = CultCache::new();
    cache.register_entry_type::<ParityDocument>().unwrap();
    cache.register_entry_type::<CommandResult>().unwrap();
    cache.register_entry_type::<ValidatedDoc>().unwrap();
    cache.register_entry_type::<ValidatedResult>().unwrap();
    cache.put("p1", &doc).unwrap();
    cache.put(&res.record_key(), &res).unwrap();
    cache.put("v1", &vdoc).unwrap();
    cache.put(&vres.record_key(), &vres).unwrap();
    assert_eq!(cache.get::<ParityDocument>("p1").unwrap(), Some(doc));
    assert_eq!(cache.get::<CommandResult>(&res.record_key()).unwrap(), Some(res));
    assert_eq!(cache.get::<ValidatedDoc>("v1").unwrap(), Some(vdoc));
    assert_eq!(cache.get::<ValidatedResult>(&vres.record_key()).unwrap(), Some(vres));
}

#[test]
fn all_domain_rules_enforce_bounds_on_new_and_decode() {
    assert!(Seq::try_new(0).is_err());
    assert!(Seq::try_new(1).is_ok());

    assert!(BoundedPct::try_new(-1).is_err());
    assert!(BoundedPct::try_new(101).is_err());
    assert!(BoundedPct::try_new(0).is_ok());
    assert!(BoundedPct::try_new(100).is_ok());

    assert!(CapMax::try_new(1001).is_err());
    assert!(CapMax::try_new(1000).is_ok());

    assert!(NonNegCount::try_new(-1).is_err());
    assert!(NonNegCount::try_new(0).is_ok());

    assert!(FiniteWeight::try_new(f64::NAN).is_err());
    assert!(FiniteWeight::try_new(f64::INFINITY).is_err());
    assert!(FiniteWeight::try_new(-3.25).is_ok());

    assert!(Segment::try_new("").is_err());
    assert!(Segment::try_new("a.b").is_err());
    assert!(Segment::try_new("ok").is_ok());

    assert!(FontTag::try_new("").is_err());
    assert!(FontTag::try_new("0123456789abcdefX").is_err());
    assert!(FontTag::try_new("é").is_err());
    assert!(FontTag::try_new("Mono16").is_ok());

    assert!(CharKey::try_new("").is_err());
    assert!(CharKey::try_new("ab").is_err());
    assert!(CharKey::try_new("𝄞").is_ok());

    let _ = ChannelByte::try_new(255).unwrap();
}

#[test]
fn validated_types_and_strict_bin_bytes_enforce_all_guards() {
    // Write-side validation
    assert!(ValidatedPayload::new("forbidden", vec![1], None).is_err());
    assert!(ValidatedPayload::new("ok", vec![], None).is_err());
    let vp = ValidatedPayload::new("ok", vec![1, 2], Some(vec![3])).unwrap();
    assert_eq!(vp.label(), "ok");
    assert_eq!(vp.raw(), &[1, 2]);
    assert_eq!(vp.note(), Some(&[3u8][..]));

    assert!(ValidatedDoc::new("forbidden", vec![1], None).is_err());
    assert!(ValidatedDoc::new("ok", vec![], None).is_err());

    // Decode-side validation failure
    let bad_label = rmp_serde::to_vec(&("forbidden", serde_bytes::Bytes::new(&[1]), Option::<Vec<u8>>::None)).unwrap();
    assert!(rmp_serde::from_slice::<ValidatedPayload>(&bad_label).is_err());
    assert!(decode_payload::<ValidatedDoc>(&bad_label).is_err());

    let empty_bytes = rmp_serde::to_vec(&("ok", serde_bytes::Bytes::new(&[]), Option::<Vec<u8>>::None)).unwrap();
    assert!(rmp_serde::from_slice::<ValidatedPayload>(&empty_bytes).is_err());
    assert!(decode_payload::<ValidatedDoc>(&empty_bytes).is_err());

    // Strict bin-only bytes: nil non-optional bytes rejected
    let nil_required = [0x93u8, 0xa2, b'o', b'k', 0xc0, 0xc0];
    assert!(rmp_serde::from_slice::<ValidatedPayload>(&nil_required).is_err());
    assert!(decode_payload::<ValidatedDoc>(&nil_required).is_err());

    // Strict bin-only bytes: MessagePack array [1, 2] MUST be rejected on BOTH bytes and bytes?
    let array_in_required = [0x93u8, 0xa2, b'o', b'k', 0x92, 0x01, 0x02, 0xc0];
    assert!(rmp_serde::from_slice::<ValidatedPayload>(&array_in_required).is_err());
    assert!(decode_payload::<ValidatedDoc>(&array_in_required).is_err());

    let array_in_optional = [0x93u8, 0xa2, b'o', b'k', 0xc4, 0x01, 0x09, 0x92, 0x01, 0x02];
    assert!(rmp_serde::from_slice::<ValidatedPayload>(&array_in_optional).is_err());
    assert!(decode_payload::<ValidatedDoc>(&array_in_optional).is_err());

    // M1: List<Bytes> roundtrips bin elements and rejects [1, 2] arrays and nil elements
    let bbatch = BytesBatch {
        chunks: vec![BinBytes::from(vec![0x01, 0x02]), BinBytes::from(vec![])],
    };
    let bbatch_bytes = rmp_serde::to_vec(&bbatch).unwrap();
    assert_eq!(rmp_serde::from_slice::<BytesBatch>(&bbatch_bytes).unwrap(), bbatch);
    let array_in_list_bytes = [0x91u8, 0x91, 0x92, 0x01, 0x02];
    assert!(rmp_serde::from_slice::<BytesBatch>(&array_in_list_bytes).is_err());
    let nil_in_list_bytes = [0x91u8, 0x91, 0xc0];
    assert!(rmp_serde::from_slice::<BytesBatch>(&nil_in_list_bytes).is_err());

    // H2: ValidatedResult (FactoryOnly + validate = true) rejects invalid writes AND invalid decode
    let bad_inv = CommandInvocation {
        invocation_id: "forbidden".to_string(),
        seq: Seq::try_new(1).unwrap(),
    };
    assert!(ValidatedResult::ok(&bad_inv, Seq::try_new(1).unwrap(), "m").is_err());
    let bad_wire = rmp_serde::to_vec(&(
        "forbidden",
        Seq::try_new(1).unwrap(),
        Outcome::Cancelled,
    ))
    .unwrap();
    assert!(decode_payload::<ValidatedResult>(&bad_wire).is_err());
}

#[test]
fn truncated_trailing_defaults_and_opt_list_roundtrip() {
    #[derive(cultcache_rs::CultSlots)]
    struct ParityTruncated {
        #[cultcache(key = 0)] id: Segment,
        #[cultcache(key = 1)] seq: Seq,
        #[cultcache(key = 2)] pct: BoundedPct,
        #[cultcache(key = 3)] cap: CapMax,
        #[cultcache(key = 4)] count: NonNegCount,
        #[cultcache(key = 5)] weight: FiniteWeight,
        #[cultcache(key = 6)] font: FontTag,
        #[cultcache(key = 7)] key_char: CharKey,
        #[cultcache(key = 8)] channel: ChannelByte,
        #[cultcache(key = 9, bytes)] raw: Vec<u8>,
        #[cultcache(key = 10)] opt_raw: Option<BinBytes>,
        #[cultcache(key = 11)] select: SelectNode,
        #[cultcache(key = 12)] arg: ArgValue,
        #[cultcache(key = 13)] float_val: FloatVal,
        #[cultcache(key = 14)] label_val: LabelVal,
        #[cultcache(key = 15)] root: Option<ParityNode>,
        #[cultcache(key = 16)] tags: Vec<String>,
        #[cultcache(key = 17)] outcomes: Vec<Outcome>,
        #[cultcache(key = 18)] opt_tags: Option<Vec<String>>,
        #[cultcache(key = 19)] shortcuts: Vec<String>,
    }

    let doc = canonical_parity_doc();
    let truncated = ParityTruncated {
        id: doc.id.clone(),
        seq: doc.seq,
        pct: doc.pct,
        cap: doc.cap,
        count: doc.count,
        weight: doc.weight,
        font: doc.font.clone(),
        key_char: doc.key_char.clone(),
        channel: doc.channel,
        raw: doc.raw.clone(),
        opt_raw: doc.opt_raw.clone(),
        select: doc.select.clone(),
        arg: doc.arg.clone(),
        float_val: doc.float_val.clone(),
        label_val: doc.label_val.clone(),
        root: doc.root.clone(),
        tags: doc.tags.clone(),
        outcomes: doc.outcomes.clone(),
        opt_tags: None,
        shortcuts: doc.shortcuts.clone(),
    };
    let truncated_bytes = rmp_serde::to_vec(&truncated).unwrap();
    let decoded = decode_payload::<ParityDocument>(&truncated_bytes).unwrap();
    assert_eq!(decoded.opt_tags, None);
    assert_eq!(decoded.retries, 42);
    assert_eq!(decoded.tag_label, "anon");
    assert_eq!(decoded.opt_note, None);

    // Explicit nil (0xc0) for defaulted non-optional `tag_label` (slot 21) MUST still be refused!
    #[derive(cultcache_rs::CultSlots)]
    struct ParityNilTagLabel {
        #[cultcache(key = 0)] id: Segment,
        #[cultcache(key = 1)] seq: Seq,
        #[cultcache(key = 2)] pct: BoundedPct,
        #[cultcache(key = 3)] cap: CapMax,
        #[cultcache(key = 4)] count: NonNegCount,
        #[cultcache(key = 5)] weight: FiniteWeight,
        #[cultcache(key = 6)] font: FontTag,
        #[cultcache(key = 7)] key_char: CharKey,
        #[cultcache(key = 8)] channel: ChannelByte,
        #[cultcache(key = 9, bytes)] raw: Vec<u8>,
        #[cultcache(key = 10)] opt_raw: Option<BinBytes>,
        #[cultcache(key = 11)] select: SelectNode,
        #[cultcache(key = 12)] arg: ArgValue,
        #[cultcache(key = 13)] float_val: FloatVal,
        #[cultcache(key = 14)] label_val: LabelVal,
        #[cultcache(key = 15)] root: Option<ParityNode>,
        #[cultcache(key = 16)] tags: Vec<String>,
        #[cultcache(key = 17)] outcomes: Vec<Outcome>,
        #[cultcache(key = 18)] opt_tags: Option<Vec<String>>,
        #[cultcache(key = 19)] shortcuts: Vec<String>,
        #[cultcache(key = 20)] retries: i32,
        #[cultcache(key = 21)] tag_label: Option<String>,
        #[cultcache(key = 22)] opt_note: Option<String>,
    }
    let nil_tag = ParityNilTagLabel {
        id: doc.id,
        seq: doc.seq,
        pct: doc.pct,
        cap: doc.cap,
        count: doc.count,
        weight: doc.weight,
        font: doc.font,
        key_char: doc.key_char,
        channel: doc.channel,
        raw: doc.raw,
        opt_raw: doc.opt_raw,
        select: doc.select,
        arg: doc.arg,
        float_val: doc.float_val,
        label_val: doc.label_val,
        root: doc.root,
        tags: doc.tags,
        outcomes: doc.outcomes,
        opt_tags: doc.opt_tags,
        shortcuts: doc.shortcuts,
        retries: 42,
        tag_label: None,
        opt_note: None,
    };
    let nil_tag_bytes = rmp_serde::to_vec(&nil_tag).unwrap();
    assert!(decode_payload::<ParityDocument>(&nil_tag_bytes).is_err());
}

#[test]
fn negative_wire_probes_and_catalog_parity() {
    // Unknown union arm key (99)
    let unknown_arm = rmp_serde::to_vec(&(99i32, ("x",))).unwrap();
    assert!(rmp_serde::from_slice::<Outcome>(&unknown_arm).is_err());
    assert!(rmp_serde::from_slice::<ArgValue>(&unknown_arm).is_err());
    assert!(rmp_serde::from_slice::<FloatVal>(&unknown_arm).is_err());
    assert!(rmp_serde::from_slice::<ParityNode>(&unknown_arm).is_err());

    // Trailing nullable default probe
    let truncated_probe = rmp_serde::to_vec(&("hello",)).unwrap();
    let probe: DefaultProbe = rmp_serde::from_slice(&truncated_probe).unwrap();
    assert_eq!(probe, DefaultProbe { tag: "hello".into(), hint: None });

    // Depth 256 accepted, Depth 257 refused by decode_payload
    let mut node_256 = vec![0x92u8, 0x00, 0x91, 0xa1, b'x']; // depth 2: [0, ["x"]]
    // Wrap in 127 nested Branch([1, [child, []]]): each Branch adds 2 containers (union pair + branch slots) -> 2 + 127*2 = 256
    for _ in 0..127 {
        let mut wrapped = vec![0x92u8, 0x01, 0x92];
        wrapped.extend_from_slice(&node_256);
        wrapped.push(0x90); // empty children []
        node_256 = wrapped;
    }
    assert!(decode_payload::<ParityNode>(&node_256).is_ok(), "depth 256 must decode");

    // Wrap one more container deep -> 258 (> MAX_PAYLOAD_DEPTH 256) and 257 via raw array
    let mut depth_257 = vec![0xc0u8];
    for _ in 0..=MAX_PAYLOAD_DEPTH {
        depth_257 = vec![0x91u8].into_iter().chain(depth_257).collect();
    }
    assert!(decode_payload::<ParityNode>(&depth_257).is_err(), "depth 257 must be refused");

    // Verify DatabaseEntry::schema_members() matches parity/catalog-members.tsv 1:1
    let tsv = std::fs::read_to_string(parity_root().join("parity").join("catalog-members.tsv")).unwrap();
    let mut expected_by_type: BTreeMap<String, Vec<(u32, String, String)>> = BTreeMap::new();
    for line in tsv.lines().skip(1) {
        if line.trim().is_empty() {
            continue;
        }
        let cols: Vec<&str> = line.split('\t').collect();
        expected_by_type
            .entry(cols[0].to_string())
            .or_default()
            .push((
                cols[3].parse().unwrap(),
                cols[4].to_string(),
                cols[5].to_string(),
            ));
    }

    for (type_id, members) in [
        (ParityDocument::TYPE, ParityDocument::schema_members()),
        (CommandResult::TYPE, CommandResult::schema_members()),
        (ValidatedDoc::TYPE, ValidatedDoc::schema_members()),
        (ValidatedResult::TYPE, ValidatedResult::schema_members()),
    ] {
        let actual: Vec<(u32, String, String)> = members
            .into_iter()
            .map(|m| (m.slot, m.member_name, m.type_name))
            .collect();
        assert_eq!(actual, expected_by_type[type_id], "catalog mismatch for {type_id}");
    }
}

#[test]
fn g4_copy_eq_hash_and_g9_printable_ascii_and_g1_tdz_types() {
    fn assert_copy_eq_hash<T: Copy + Eq + std::hash::Hash + std::fmt::Debug>(v: T) -> T {
        let copy1 = v;
        let copy2 = v;
        assert_eq!(copy1, copy2);
        let mut set = std::collections::HashSet::new();
        set.insert(copy1);
        assert!(set.contains(&copy2));
        copy1
    }
    fn assert_eq_hash<T: Eq + std::hash::Hash>(v: &T) {
        let mut map = std::collections::HashMap::new();
        map.insert(v, 1u8);
        assert_eq!(map.get(v), Some(&1u8));
    }

    // G4: unit-only union and small value structs derive Copy + Eq + Hash
    let icon = assert_copy_eq_hash(CursorIcon::Pointer);
    assert_eq!(icon, CursorIcon::Pointer);
    assert_ne!(icon, CursorIcon::Default);

    let rgba = assert_copy_eq_hash(Rgba {
        r: ChannelByte::try_new(10).unwrap(),
        g: ChannelByte::try_new(20).unwrap(),
        b: ChannelByte::try_new(30).unwrap(),
        a: ChannelByte::try_new(255).unwrap(),
    });
    let _ = assert_copy_eq_hash(RgbaValConst { value: rgba });
    let _ = assert_copy_eq_hash(OutcomeCompleted {
        source_version: Some(NonNegCount::try_new(7).unwrap()),
        clear_drafts: true,
    });

    // Non-Copy Eq+Hash types (including cyclic ParityNode)
    assert_eq_hash(&Outcome::Cancelled);
    assert_eq_hash(&ParityNode::Leaf(ParityNodeLeaf { text: "leaf".into() }));
    assert_eq_hash(&canonical_validated_doc());
    assert_eq_hash(&canonical_result());

    // G9: PrintableAsciiLen enforces 0x20..=0x7e and length bounds
    assert_eq!(PrintableTag::try_new("wght").unwrap().as_str(), "wght");
    assert_eq!(PrintableTag::try_new(" ~").unwrap().as_str(), " ~");
    assert!(PrintableTag::try_new("").is_err());
    assert!(PrintableTag::try_new("0123456789abcdefX").is_err());
    assert!(PrintableTag::try_new("\x1fbad").is_err());
    assert!(PrintableTag::try_new("\x7fbad").is_err());
    assert!(PrintableTag::try_new("é").is_err());

    let axis = AxisTag {
        tag: PrintableTag::try_new("wght").unwrap(),
    };
    let axis_bytes = rmp_serde::to_vec(&axis).unwrap();
    assert_eq!(rmp_serde::from_slice::<AxisTag>(&axis_bytes).unwrap(), axis);
    let bad_axis_bytes = rmp_serde::to_vec(&("\x1fbad",)).unwrap();
    assert!(rmp_serde::from_slice::<AxisTag>(&bad_axis_bytes).is_err());
    let del_axis_bytes = rmp_serde::to_vec(&("\x7fbad",)).unwrap();
    assert!(rmp_serde::from_slice::<AxisTag>(&del_axis_bytes).is_err());

    // G1 types roundtrip in Rust
    let stop = PaintStop::Color(PaintStopColor {
        rgba,
        axis,
        weight: FloatVal::Const(FloatValConst {
            value: FiniteWeight::try_new(400.0).unwrap(),
        }),
    });
    let stop_bytes = rmp_serde::to_vec(&stop).unwrap();
    assert_eq!(rmp_serde::from_slice::<PaintStop>(&stop_bytes).unwrap(), stop);

    let rval = RgbaVal::Const(RgbaValConst { value: rgba });
    let rval_bytes = rmp_serde::to_vec(&rval).unwrap();
    assert_eq!(rmp_serde::from_slice::<RgbaVal>(&rval_bytes).unwrap(), rval);
}
