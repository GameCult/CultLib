//! `tests/vectors/catalog-members`: a record that holds a value in every member shape, in the three stores the vector folder
//! holds. `csharp-members-store.cc` is written by the C# reference and publishes one catalog row per member;
//! `rust-members-empty-store.cc` was written by this runtime as it stood at e503edf2, whose catalog entry holds `members []`: it
//! is never regenerated, so a runtime that reads a store with no member rows keeps reading one. `rust-members-store.cc` is
//! written by this runtime under `CULTCACHE_WRITE_VECTORS=1` and compared (catalog entry bytes, not record stamps) on every other
//! run. All three must read back the same record.

use std::path::PathBuf;

use cultcache_rs::{CultCache, CultSlots, CultUnion, DatabaseEntry, SingleFileMessagePackBackingStore};

#[derive(Clone, Debug, PartialEq, CultSlots)]
#[cultcache(type_name = "GameCult.Caching.Tests.CatalogMemberMark")]
struct CatalogMemberMark {
    #[cultcache(key = 0)]
    label: String,
    #[cultcache(key = 1)]
    weight: i32,
    #[cultcache(key = 2)]
    id: String,
}

#[derive(Clone, Debug, PartialEq, CultSlots)]
struct CatalogMemberTextArm {
    #[cultcache(key = 0)]
    text: String,
    #[cultcache(key = 1)]
    id: String,
}

#[derive(Clone, Debug, PartialEq, CultSlots)]
struct CatalogMemberCountArm {
    #[cultcache(key = 0)]
    count: i32,
    #[cultcache(key = 1)]
    id: String,
}

#[derive(Clone, Debug, PartialEq, CultUnion)]
#[cultcache(type_name = "GameCult.Caching.Tests.CatalogMemberArm")]
enum CatalogMemberArm {
    #[cultcache(key = 0)]
    Text(CatalogMemberTextArm),
    #[cultcache(key = 1)]
    Count(CatalogMemberCountArm),
}

/// The slot a C# `DateTime` is: a MessagePack timestamp extension (type -1), kept as the bytes C# wrote.
#[derive(Clone, Debug, PartialEq)]
struct Timestamp(Vec<u8>);

impl serde::Serialize for Timestamp {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_newtype_struct("_ExtStruct", &(-1i8, serde_bytes::Bytes::new(&self.0)))
    }
}

impl<'de> serde::Deserialize<'de> for Timestamp {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Visit;
        impl<'de> serde::de::Visitor<'de> for Visit {
            type Value = Timestamp;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a MessagePack extension")
            }
            fn visit_newtype_struct<D: serde::Deserializer<'de>>(self, deserializer: D) -> Result<Timestamp, D::Error> {
                let (tag, bytes): (i8, serde_bytes::ByteBuf) = serde::Deserialize::deserialize(deserializer)?;
                if tag != -1 {
                    return Err(serde::de::Error::custom("not a timestamp extension"));
                }
                Ok(Timestamp(bytes.into_vec()))
            }
        }
        deserializer.deserialize_newtype_struct("_ExtStruct", Visit)
    }
}

/// A field type that names no C# type: no `type_name` attribute, so its row is `System.Object`.
#[derive(Clone, Debug, PartialEq, serde::Serialize, serde::Deserialize)]
#[serde(transparent)]
struct Opaque(String);

#[derive(Clone, Debug, PartialEq, DatabaseEntry)]
#[cultcache(type = "tests.catalog_members", schema = "tests.catalog_members")]
struct CatalogMembers {
    #[cultcache(key = 0, name)]
    title: String,
    #[cultcache(key = 1, index = "sku")]
    sku: String,
    #[cultcache(key = 2)]
    count: i32,
    #[cultcache(key = 3)]
    total: u64,
    #[cultcache(key = 4)]
    ratio: f64,
    #[cultcache(key = 5)]
    scale: f32,
    #[cultcache(key = 6)]
    flag: bool,
    #[cultcache(key = 7)]
    maybe_count: Option<i32>,
    #[cultcache(key = 8)]
    note: Option<String>,
    #[cultcache(key = 9)]
    tags: Vec<String>,
    #[cultcache(key = 10, type_name = "System.String[]")]
    labels: Vec<String>,
    #[cultcache(key = 11, bytes)]
    raw: Vec<u8>,
    #[cultcache(key = 12)]
    chunks: Vec<serde_bytes::ByteBuf>,
    #[cultcache(key = 13)]
    weights: std::collections::BTreeMap<String, i32>,
    #[cultcache(key = 14)]
    mark: CatalogMemberMark,
    #[cultcache(key = 15)]
    arm: CatalogMemberArm,
    #[cultcache(key = 17)]
    late: i64,
    #[cultcache(key = 18)]
    items: Vec<CatalogMemberMark>,
    #[cultcache(key = 19, type_name = "GameCult.Caching.Tests.CatalogMemberMark[]")]
    marks: Vec<CatalogMemberMark>,
    #[cultcache(key = 20)]
    by_label: std::collections::BTreeMap<String, CatalogMemberMark>,
    #[cultcache(key = 21)]
    maybe_mark: Option<CatalogMemberMark>,
    #[cultcache(key = 22)]
    arms: Vec<CatalogMemberArm>,
    #[cultcache(key = 23)]
    grid: Vec<Vec<i32>>,
    #[cultcache(key = 24)]
    by_number: std::collections::BTreeMap<i32, String>,
    #[cultcache(key = 25, type_name = "GameCult.Caching.Tests.CatalogMemberKind")]
    kind: i32,
    #[cultcache(key = 26, type_name = "System.Guid")]
    ident: String,
    #[cultcache(key = 27, type_name = "System.DateTime")]
    when: Timestamp,
    #[cultcache(key = 28, type_name = "System.Decimal")]
    price: String,
    #[cultcache(key = 29)]
    opaque: Opaque,
}

fn expected() -> CatalogMembers {
    CatalogMembers {
        title: "Brass lantern".into(),
        sku: "LAN-0042".into(),
        count: -7,
        total: 10_000_000_000,
        ratio: 0.25,
        scale: 1.5,
        flag: true,
        maybe_count: Some(3),
        note: Some("handle with care".into()),
        tags: vec!["fragile".into(), "lit".into()],
        labels: vec!["a".into(), "b".into(), "c".into()],
        raw: vec![0, 1, 2, 254, 255],
        chunks: vec![serde_bytes::ByteBuf::from(vec![9, 8]), serde_bytes::ByteBuf::from(vec![7])],
        weights: [("brass".to_string(), 12), ("glass".to_string(), 3)].into_iter().collect(),
        mark: CatalogMemberMark { label: "stamp".into(), weight: 5, id: "0000000000a0".into() },
        arm: CatalogMemberArm::Count(CatalogMemberCountArm { count: 21, id: "0000000000a1".into() }),
        late: -9_000_000_000,
        items: vec![CatalogMemberMark { label: "i0".into(), weight: 1, id: "0000000000b0".into() }, CatalogMemberMark { label: "i1".into(), weight: 2, id: "0000000000b1".into() }],
        marks: vec![CatalogMemberMark { label: "m0".into(), weight: 3, id: "0000000000c0".into() }],
        by_label: [
            ("x".to_string(), CatalogMemberMark { label: "bx".into(), weight: 4, id: "0000000000d0".into() }),
            ("y".to_string(), CatalogMemberMark { label: "by".into(), weight: 5, id: "0000000000d1".into() }),
        ]
        .into_iter()
        .collect(),
        maybe_mark: Some(CatalogMemberMark { label: "maybe".into(), weight: 6, id: "0000000000e0".into() }),
        arms: vec![
            CatalogMemberArm::Text(CatalogMemberTextArm { text: "t".into(), id: "0000000000f0".into() }),
            CatalogMemberArm::Count(CatalogMemberCountArm { count: 8, id: "0000000000f1".into() }),
        ],
        grid: vec![vec![1, 2], vec![3]],
        by_number: [(-1, "neg".to_string()), (7, "seven".to_string())].into_iter().collect(),
        kind: 2,
        ident: "00112233-4455-6677-8899-aabbccddeeff".into(),
        when: Timestamp(vec![0x69, 0xa7, 0xbd, 0xbf]),
        price: "12.50".into(),
        opaque: Opaque("opaque".into()),
    }
}

fn vectors() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../tests/vectors/catalog-members")
}

fn read_from(path: &std::path::Path) -> CatalogMembers {
    let dir = tempfile::tempdir().unwrap();
    let copy = dir.path().join("store.cc");
    std::fs::copy(path, &copy).unwrap();
    let mut cache = CultCache::new();
    cache.register_entry_type::<CatalogMembers>().unwrap();
    cache.add_generic_backing_store(SingleFileMessagePackBackingStore::new(&copy)).unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache.get::<CatalogMembers>("m:1").unwrap().expect("m:1 is in the store")
}

#[test]
fn the_members_empty_store_vector() {
    let path = vectors().join("rust-members-empty-store.cc");
    assert_eq!(read_from(&path), expected());
}

#[test]
fn a_csharp_written_store_reads_in_rust() {
    assert_eq!(read_from(&vectors().join("csharp-members-store.cc")), expected());
}

/// The shared expected rows (members.json): [slot, member, typeName, isReference, isMany, targetSchemaName, isName, indexAlias].
type Row = (i64, String, String, bool, bool, Option<String>, bool, Option<String>);

/// The store's catalog entries as the file spells them (id, name, version, hash, canonical json, compatible ids, members).
type Entry = (String, String, String, String, String, Vec<String>, Vec<Row>);

fn catalog_rows(store: &str) -> Vec<Row> {
    let bytes = std::fs::read(vectors().join(store)).unwrap();
    let (_header, mut catalog, _records): (String, Vec<Entry>, serde::de::IgnoredAny) = rmp_serde::from_slice(&bytes).unwrap();
    assert_eq!(catalog.len(), 1, "one schema in {store}");
    catalog.remove(0).6
}

#[test]
fn the_csharp_catalog_holds_every_row_of_the_shared_table() {
    let table: Vec<Row> = serde_json::from_slice(&std::fs::read(vectors().join("members.json")).unwrap()).unwrap();
    assert_eq!(table.len(), 29);
    let rows = catalog_rows("csharp-members-store.cc");
    assert_eq!(rows.len(), table.len());
    for (index, (row, expected)) in rows.iter().zip(&table).enumerate() {
        assert_eq!(row, expected, "row {index}");
    }
}

#[test]
fn the_rust_written_catalog_holds_no_rows() {
    assert!(catalog_rows("rust-members-empty-store.cc").is_empty());
}

/// The store this runtime writes for `expected()`: under `CULTCACHE_WRITE_VECTORS=1` it is the vector; otherwise a copy in a
/// temporary folder, so the test compares what this runtime writes now.
fn write_rust_store(path: &std::path::Path) {
    let _ = std::fs::remove_file(path);
    let mut cache = CultCache::new();
    cache.register_entry_type::<CatalogMembers>().unwrap();
    cache.add_generic_backing_store(SingleFileMessagePackBackingStore::new(path)).unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache.put("m:1", &expected()).unwrap();
}

fn catalog_entries(path: &std::path::Path) -> Vec<Entry> {
    let bytes = std::fs::read(path).unwrap();
    let (_header, catalog, _records): (String, Vec<Entry>, serde::de::IgnoredAny) = rmp_serde::from_slice(&bytes).unwrap();
    catalog
}

#[test]
fn the_rust_written_store_vector() {
    let vector = vectors().join("rust-members-store.cc");
    if std::env::var("CULTCACHE_WRITE_VECTORS").as_deref() == Ok("1") {
        write_rust_store(&vector);
        return;
    }
    let dir = tempfile::tempdir().unwrap();
    let written = dir.path().join("store.cc");
    write_rust_store(&written);
    assert_eq!(catalog_entries(&written), catalog_entries(&vector), "the catalog entry this runtime writes is the vector's");
    assert_eq!(read_from(&vector), expected());
}

#[test]
fn rust_rows_equal_csharp_rows() {
    let csharp = catalog_rows("csharp-members-store.cc");
    let rust = catalog_rows("rust-members-store.cc");
    assert_eq!(rust.len(), 29);
    for (index, (row, expected)) in rust.iter().zip(&csharp).enumerate() {
        assert_eq!(row, expected, "row {index}");
    }
    assert_eq!(rust.len(), csharp.len());
}

#[test]
fn a_rust_cache_reports_the_rows_it_wrote() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("store.cc");
    write_rust_store(&path);
    let rows: Vec<cultcache_rs::SchemaCatalogMember> = SingleFileMessagePackBackingStore::new(&path)
        .pull_schema_catalog()
        .unwrap()
        .remove(0)
        .members;
    assert_eq!(rows.len(), 29);
    assert_eq!(rows[0].member_name, "Title");
    assert!(rows[0].is_name);
    assert_eq!(rows[1].index_alias.as_deref(), Some("sku"));
    assert_eq!(rows[28].type_name, "System.Object");
}
