//! A consumer of a single-file store reads the schema version a record was published under from the store's catalog, through the
//! public surface only: `pull_all`, `pull_schema_catalog` and `resolve_schema_entry`
//! (`cultlib-gaps:follow_up:rs-snapshot-schema-version`).

use std::path::PathBuf;

use cultcache_rs::{
    CacheBackingStore, CultCache, CultCacheEnvelope, DatabaseEntry, SchemaCatalogEntry,
    SingleFileMessagePackBackingStore, resolve_schema_entry,
};

#[derive(Clone, Debug, PartialEq, Eq, DatabaseEntry)]
#[cultcache(type = "tests.sc_one", schema = "tests.sc_one")]
struct One {
    #[cultcache(key = 0)]
    text: String,
}

#[derive(Clone, Debug, PartialEq, Eq, DatabaseEntry)]
#[cultcache(type = "tests.sc_two", schema = "tests.sc_two")]
struct Two {
    #[cultcache(key = 0)]
    text: String,
}

fn vectors(folder: &str) -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../tests/vectors").join(folder)
}

/// The version a store publishes for each record, in key order: `(key, schema name, schema version)`.
fn versions(store: &SingleFileMessagePackBackingStore) -> Vec<(String, String, String)> {
    let catalog = store.pull_schema_catalog().unwrap();
    let mut rows: Vec<_> = store
        .pull_all()
        .unwrap()
        .iter()
        .map(|envelope| {
            let id = envelope.schema_id.as_deref().unwrap();
            let entry = resolve_schema_entry(&catalog, id).unwrap_or_else(|| panic!("no entry for {id}"));
            (envelope.key.clone(), entry.schema_name.clone(), entry.schema_version.clone())
        })
        .collect();
    rows.sort();
    rows
}

fn copy(from: PathBuf) -> (tempfile::TempDir, SingleFileMessagePackBackingStore) {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("store.cc");
    std::fs::copy(from, &path).unwrap();
    (dir, SingleFileMessagePackBackingStore::new(&path))
}

#[test]
fn a_consumer_reads_the_version_of_each_type_a_rust_store_holds() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("store.cc");
    let mut cache = CultCache::new();
    cache.register_entry_type::<One>().unwrap();
    cache.register_entry_type::<Two>().unwrap();
    cache.add_backing_store(SingleFileMessagePackBackingStore::new(&path), ["tests.sc_one", "tests.sc_two"]).unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache.put("a", &One { text: "1".into() }).unwrap();
    cache.put("b", &Two { text: "2".into() }).unwrap();
    drop(cache);

    let consumer = SingleFileMessagePackBackingStore::new(&path);
    assert_eq!(
        versions(&consumer),
        vec![
            ("a".to_string(), "tests.sc_one".to_string(), "tests.sc_one.v1".to_string()),
            ("b".to_string(), "tests.sc_two".to_string(), "tests.sc_two.v1".to_string()),
        ]
    );
}

#[test]
fn an_id_only_an_entry_lists_as_compatible_resolves_to_that_entry() {
    let (_dir, store) = copy(vectors("document-variants-c2a/readability/compatible-id-only-v3.bin"));
    let catalog = store.pull_schema_catalog().unwrap();
    assert_eq!(catalog.len(), 1);
    assert_eq!(catalog[0].schema_id, "vectors.item.next");
    assert_eq!(catalog[0].compatible_schema_ids, vec!["vectors.item".to_string()]);
    let entry = resolve_schema_entry(&catalog, "vectors.item").unwrap();
    assert_eq!(entry.schema_id, "vectors.item.next");
    assert_eq!(entry.schema_version, "vectors.item.v1");
    assert_eq!(resolve_schema_entry(&catalog, "vectors.nowhere"), None);
}

#[test]
fn an_id_an_entry_owns_resolves_to_its_owner_not_to_an_entry_listing_it() {
    for vector in ["own-id-over-compatible-v3.bin", "compatible-before-owner-v3.bin"] {
        let (_dir, store) = copy(vectors("document-variants-c2a/readability").join(vector));
        let catalog = store.pull_schema_catalog().unwrap();
        assert_eq!(catalog.len(), 2, "{vector}");
        let entry = resolve_schema_entry(&catalog, "vectors.item").unwrap();
        assert_eq!((entry.schema_id.as_str(), entry.schema_version.as_str()), ("vectors.item", "vectors.item.v1"), "{vector}");
    }
}

#[test]
fn a_legacy_array_and_an_absent_file_publish_no_catalog() {
    let (_dir, store) = copy(vectors("document-variants-c2a/readability/legacy-envelopes.bin"));
    assert!(!store.pull_all().unwrap().is_empty());
    assert_eq!(store.pull_schema_catalog().unwrap(), Vec::<SchemaCatalogEntry>::new());

    let dir = tempfile::tempdir().unwrap();
    let absent = SingleFileMessagePackBackingStore::new(dir.path().join("none.cc"));
    assert_eq!(absent.pull_schema_catalog().unwrap(), Vec::<SchemaCatalogEntry>::new());
    assert!(!dir.path().join("none.cc").exists() && !dir.path().join("none.cc.lock").exists(), "reading an absent store creates nothing");
}

// `tests/vectors/key-identity/foreign-store.cc` is written by the C# reference: two types, each published with its version.
#[test]
fn a_store_the_csharp_reference_wrote_gives_its_versions() {
    let (_dir, store) = copy(vectors("key-identity/foreign-store.cc"));
    assert_eq!(
        versions(&store),
        vec![
            ("j".to_string(), "tests.ki_alpha".to_string(), "tests.ki_alpha.v1".to_string()),
            ("k".to_string(), "tests.ki_gamma".to_string(), "tests.ki_gamma.v1".to_string()),
        ]
    );
    let catalog = store.pull_schema_catalog().unwrap();
    assert_eq!(catalog[0].content_hash, "sha256:02f0c8b7ea07c11705c1365fc29136ada08c8076209cacfb8d5526229461ce7a");
}

type Entry = (&'static str, &'static str, &'static str, &'static str, &'static str, Vec<&'static str>, Vec<()>);

// A hand-built v3 store whose versions are not the `<name>.v1` the writers above publish, so a version read from anywhere but the
// version slot cannot pass. `shared` is listed by two entries (the first lister wins); `id.c` is owned by one entry and listed by
// an earlier one (the owner wins).
#[test]
fn distinct_versions_come_through_with_the_decoders_resolution() {
    let catalog: Vec<Entry> = vec![
        ("id.a", "N.a", "9.9.9", "hash-a", "{}", vec!["id.a", "shared"], vec![]),
        ("id.b", "N.b", "7.0", "hash-b", "{}", vec!["id.b", "shared", "id.c"], vec![]),
        ("id.c", "N.c", "3", "hash-c", "{}", vec!["id.c"], vec![]),
    ];
    let record = |key: &str, id: &str| (key.to_string(), id.to_string(), "2026-11-13T00:00:00Z".to_string(), b"x".to_vec());
    let records = vec![record("r1", "shared"), record("r2", "id.c"), record("r3", "id.b"), record("r4", "id.a")];
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("store.cc");
    std::fs::write(&path, rmp_serde::to_vec(&("cultcache.store.v3", catalog, records)).unwrap()).unwrap();

    let store = SingleFileMessagePackBackingStore::new(&path);
    let listed = store.pull_schema_catalog().unwrap();
    assert_eq!(listed.iter().map(|e| e.schema_version.as_str()).collect::<Vec<_>>(), vec!["9.9.9", "7.0", "3"]);
    assert_eq!(listed[1].content_hash, "hash-b");
    assert_eq!(listed[1].compatible_schema_ids, vec!["id.b", "shared", "id.c"]);
    let got: Vec<(String, String, String)> = {
        let mut rows: Vec<_> = store
            .pull_all()
            .unwrap()
            .iter()
            .map(|e| {
                let entry = resolve_schema_entry(&listed, e.schema_id.as_deref().unwrap()).unwrap();
                (e.key.clone(), entry.schema_name.clone(), entry.schema_version.clone())
            })
            .collect();
        rows.sort();
        rows
    };
    let row = |k: &str, n: &str, v: &str| (k.to_string(), n.to_string(), v.to_string());
    assert_eq!(got, vec![row("r1", "N.a", "9.9.9"), row("r2", "N.c", "3"), row("r3", "N.b", "7.0"), row("r4", "N.a", "9.9.9")]);
}

type RawCatalogRow = (i64, String, String, bool, bool, Option<String>, bool, Option<String>);
type RawCatalogEntry = (String, String, String, String, String, Vec<String>, Vec<RawCatalogRow>);

fn raw_catalog(path: &std::path::Path) -> Vec<RawCatalogEntry> {
    let bytes = std::fs::read(path).unwrap();
    let (_header, catalog, _records): (String, Vec<RawCatalogEntry>, serde::de::IgnoredAny) =
        rmp_serde::from_slice(&bytes).unwrap();
    catalog
}

#[derive(Clone, Debug, PartialEq, Eq, DatabaseEntry)]
#[cultcache(type = "tests.sc_ver", schema = "tests.sc_ver", version = "tests.sc_ver.v2")]
struct ExplicitVersioned {
    #[cultcache(key = 0)]
    text: String,
}

#[test]
fn explicit_version_stamps_catalog_slot_and_canonical_json_in_both_orders() {
    assert_eq!(ExplicitVersioned::SCHEMA_VERSION, Some("tests.sc_ver.v2"));
    assert_eq!(ExplicitVersioned::schema_version(), "tests.sc_ver.v2");

    for type_first in [true, false] {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("store.cc");
        let mut cache = CultCache::new();
        if type_first {
            cache.register_entry_type::<ExplicitVersioned>().unwrap();
        }
        cache
            .add_generic_backing_store(SingleFileMessagePackBackingStore::new(&path))
            .unwrap();
        if !type_first {
            cache.register_entry_type::<ExplicitVersioned>().unwrap();
        }
        cache.pull_all_backing_stores().unwrap();
        cache.put("k1", &ExplicitVersioned { text: "hello".into() }).unwrap();
        drop(cache);

        let raw = raw_catalog(&path);
        assert_eq!(raw.len(), 1, "type_first={type_first}");
        assert_eq!(raw[0].0, "tests.sc_ver");
        assert_eq!(raw[0].1, "tests.sc_ver");
        assert_eq!(raw[0].2, "tests.sc_ver.v2");
        let canonical: serde_json::Value = serde_json::from_str(&raw[0].4).unwrap();
        assert_eq!(canonical["schemaName"], "tests.sc_ver");
        assert_eq!(canonical["schemaVersion"], "tests.sc_ver.v2");

        let consumer = SingleFileMessagePackBackingStore::new(&path);
        assert_eq!(
            versions(&consumer),
            vec![("k1".to_string(), "tests.sc_ver".to_string(), "tests.sc_ver.v2".to_string())]
        );
    }
}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct HandVersioned {
    text: String,
}

impl DatabaseEntry for HandVersioned {
    const TYPE: &'static str = "tests.hand";
    const SCHEMA_NAME: &'static str = "tests.hand";
    const SCHEMA_VERSION: Option<&'static str> = Some("tests.hand.v2");
}

#[test]
fn unversioned_and_hand_impl_version_defaults() {
    assert_eq!(One::SCHEMA_VERSION, None);
    assert_eq!(One::schema_version(), "tests.sc_one.v1");
    assert_eq!(HandVersioned::SCHEMA_VERSION, Some("tests.hand.v2"));
    assert_eq!(HandVersioned::schema_version(), "tests.hand.v2");

    // Fresh store: unversioned falls back to "{TYPE}.v1", hand impl stamps explicit SCHEMA_VERSION.
    let dir = tempfile::tempdir().unwrap();
    let fresh_path = dir.path().join("fresh.cc");
    let mut cache = CultCache::new();
    cache.register_entry_type::<One>().unwrap();
    cache.register_entry_type::<HandVersioned>().unwrap();
    cache
        .add_generic_backing_store(SingleFileMessagePackBackingStore::new(&fresh_path))
        .unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache.put("o1", &One { text: "one".into() }).unwrap();
    cache.put("h1", &HandVersioned { text: "hand".into() }).unwrap();
    drop(cache);

    let raw = raw_catalog(&fresh_path);
    assert_eq!(raw.len(), 2);
    let hand_entry = raw.iter().find(|e| e.0 == "tests.hand").unwrap();
    assert_eq!(hand_entry.2, "tests.hand.v2");
    let hand_json: serde_json::Value = serde_json::from_str(&hand_entry.4).unwrap();
    assert_eq!(hand_json["schemaVersion"], "tests.hand.v2");
    let one_entry = raw.iter().find(|e| e.0 == "tests.sc_one").unwrap();
    assert_eq!(one_entry.2, "tests.sc_one.v1");

    // Pre-existing .v1 store with held member rows: hand impl restamps slot 2 + slot 4 while preserving held.6.
    let held_row: RawCatalogRow = (
        0,
        "Text".into(),
        "System.String".into(),
        false,
        false,
        None,
        false,
        None,
    );
    let pre_existing_path = dir.path().join("pre.cc");
    let held_catalog: Vec<RawCatalogEntry> = vec![(
        "tests.hand".into(),
        "tests.hand".into(),
        "tests.hand.v1".into(),
        "tests.hand".into(),
        r#"{"schemaName":"tests.hand","schemaVersion":"tests.hand.v1","members":[]}"#.into(),
        vec!["tests.hand".into()],
        vec![held_row.clone()],
    )];
    let existing_record = (
        "h0".to_string(),
        "tests.hand".to_string(),
        "2026-11-13T00:00:00Z".to_string(),
        rmp_serde::to_vec(&HandVersioned { text: "prior".into() }).unwrap(),
    );
    std::fs::write(
        &pre_existing_path,
        rmp_serde::to_vec(&("cultcache.store.v1", held_catalog, vec![existing_record])).unwrap(),
    )
    .unwrap();

    let mut cache = CultCache::new();
    cache.register_entry_type::<HandVersioned>().unwrap();
    cache
        .add_generic_backing_store(SingleFileMessagePackBackingStore::new(&pre_existing_path))
        .unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache.put("h2", &HandVersioned { text: "next".into() }).unwrap();
    drop(cache);

    let updated = raw_catalog(&pre_existing_path);
    assert_eq!(updated.len(), 1);
    assert_eq!(updated[0].2, "tests.hand.v2");
    let updated_json: serde_json::Value = serde_json::from_str(&updated[0].4).unwrap();
    assert_eq!(updated_json["schemaVersion"], "tests.hand.v2");
    assert_eq!(updated[0].6, vec![held_row]);
}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct BlankVersionHand {
    text: String,
}

impl DatabaseEntry for BlankVersionHand {
    const TYPE: &'static str = "tests.blank_hand";
    const SCHEMA_NAME: &'static str = "tests.blank_hand";
    const SCHEMA_VERSION: Option<&'static str> = Some("   ");
}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct OneExplicitV1 {
    text: String,
}

impl DatabaseEntry for OneExplicitV1 {
    const TYPE: &'static str = "tests.sc_one";
    const SCHEMA_NAME: &'static str = "tests.sc_one";
    const SCHEMA_VERSION: Option<&'static str> = Some("tests.sc_one.v1");
}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
struct OneV2 {
    text: String,
}

impl DatabaseEntry for OneV2 {
    const TYPE: &'static str = "tests.sc_one";
    const SCHEMA_NAME: &'static str = "tests.sc_one";
    const SCHEMA_VERSION: Option<&'static str> = Some("tests.sc_one.v2");
}

#[test]
fn rejects_blank_duplicate_and_conflicting_schema_version() {
    let mut cache = CultCache::new();
    assert!(cache.register_entry_type::<BlankVersionHand>().is_err());

    cache.register_entry_type::<One>().unwrap();
    // Strict equality: None != Some("{TYPE}.v1") and None != Some("v2").
    assert!(cache.register_entry_type::<OneExplicitV1>().is_err());
    assert!(cache.register_entry_type::<OneV2>().is_err());
    assert!(cache.get::<OneExplicitV1>("missing").is_err());
    assert!(cache.get_required::<OneExplicitV1>("missing").is_err());
    assert!(cache.get_envelope::<OneExplicitV1>("missing").is_err());
    assert!(cache.get_required_envelope::<OneExplicitV1>("missing").is_err());
    assert!(cache.get_all::<OneV2>().is_err());
    assert!(cache.get_all_with_keys::<OneV2>().is_err());
    assert!(cache.get_global::<OneV2>().is_err());
    assert!(cache.get_by_name::<OneV2>("n").is_err());
    assert!(cache.get_by_index::<OneV2>("idx", "v").is_err());
    assert!(cache.put("k", &OneV2 { text: "x".into() }).is_err());
    assert!(cache.prepare_entry("k", &OneV2 { text: "x".into() }).is_err());
    assert!(cache.delete::<OneV2>("missing").is_err());

    // Same version re-registration succeeds; differing explicit version fails.
    cache.register_entry_type::<ExplicitVersioned>().unwrap();
    cache.register_entry_type::<ExplicitVersioned>().unwrap();
    let mut cache2 = CultCache::new();
    cache2.register_entry_type::<OneV2>().unwrap();
    assert!(cache2.register_entry_type::<OneExplicitV1>().is_err());
    assert!(cache2.register_entry_type::<One>().is_err());

    // describe_schema_version ignores/clamps blank strings and does not clobber described members.
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("clamp.cc");
    let mut store = SingleFileMessagePackBackingStore::new(&path);
    store.describe("tests.blank_clamp", &ExplicitVersioned::schema_members());
    store.describe_schema_version("tests.blank_clamp", Some("   "));
    store
        .push(&CultCacheEnvelope {
            key: "k".into(),
            r#type: "tests.blank_clamp".into(),
            payload: b"x".to_vec(),
            stored_at: "2026-11-13T00:00:00Z".into(),
            schema_id: Some("tests.blank_clamp".into()),
        })
        .unwrap();
    let raw = raw_catalog(&path);
    assert_eq!(raw.len(), 1);
    assert_eq!(raw[0].2, "tests.blank_clamp.v1");
    assert_eq!(raw[0].6.len(), 1, "describe_schema_version must not clobber members");
}

#[derive(Clone, Debug, PartialEq, Eq, DatabaseEntry)]
#[cultcache(type = "tests.sc_esc", schema = "tests.sc_esc", version = "v\n\t\r\0\"\\")]
struct EscapedVersion {
    #[cultcache(key = 0)]
    text: String,
}

#[test]
fn escapes_schema_version_in_canonical_json() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("esc.cc");
    let mut cache = CultCache::new();
    cache.register_entry_type::<EscapedVersion>().unwrap();
    cache
        .add_generic_backing_store(SingleFileMessagePackBackingStore::new(&path))
        .unwrap();
    cache.pull_all_backing_stores().unwrap();
    cache.put("k", &EscapedVersion { text: "ok".into() }).unwrap();
    drop(cache);

    let raw = raw_catalog(&path);
    assert_eq!(raw.len(), 1);
    assert_eq!(raw[0].2, "v\n\t\r\0\"\\");
    let parsed: serde_json::Value = serde_json::from_str(&raw[0].4).unwrap();
    assert_eq!(parsed["schemaVersion"].as_str(), Some(raw[0].2.as_str()));
}
