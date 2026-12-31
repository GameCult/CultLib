use cultcache_rs::{BinBytes, CultCache, SingleFileMessagePackBackingStore};
use cultgen_parity::generated::*;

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

fn open_cache(path: &str) -> CultCache {
    let mut cache = CultCache::new();
    cache.register_entry_type::<ParityDocument>().unwrap();
    cache.register_entry_type::<CommandResult>().unwrap();
    cache.register_entry_type::<ValidatedDoc>().unwrap();
    cache.register_entry_type::<ValidatedResult>().unwrap();
    cache
        .add_generic_backing_store(SingleFileMessagePackBackingStore::new(path))
        .unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let mode = args.get(1).expect("usage: store_interop <write|read> <path>").as_str();
    let path = args.get(2).expect("missing store path");

    let doc = canonical_parity_doc();
    let res = CommandResult::completed(
        &CommandInvocation {
            invocation_id: "inv-42".to_string(),
            seq: Seq::try_new(3).unwrap(),
        },
        Seq::try_new(3).unwrap(),
        Some(NonNegCount::try_new(9_007_199_254_740_995).unwrap()),
        true,
    );

    match mode {
        "write" => {
            let mut cache = open_cache(path);
            cache.put("p1", &doc).unwrap();
            cache.put(&res.record_key(), &res).unwrap();
        }
        "read" => {
            let cache = open_cache(path);
            assert!(
                cache.foreign_records().is_empty(),
                "expected 0 foreign records, got: {:?}",
                cache.foreign_records()
            );
            let got_doc = cache.get::<ParityDocument>("p1").unwrap();
            assert_eq!(got_doc, Some(doc));
            let got_res = cache.get::<CommandResult>(&res.record_key()).unwrap();
            assert_eq!(got_res, Some(res));
        }
        other => panic!("unknown mode: {other}"),
    }
}
