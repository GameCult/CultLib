# catalog-members vector

Two stores holding the same record, `m:1` of type `tests.catalog_members` (version `tests.catalog_members.v1`), with a value in every slot.
`variants:ruling:rs-catalog-member-rows-every-member` is the ruling they serve: cultcache-rs writes a catalog row for every member, and
every runtime keeps reading a store whose Rust-written entry holds `members []`.

- `csharp-members-store.cc` is written by the C# reference (`CatalogMemberVectorTests`, under `CULTCACHE_WRITE_VECTORS=1`; every other run compares
  the bytes). Its catalog entry carries the 29 rows of `members.json`, in slot order, which is the order C# discovers members in.
- `members.json` is the one expected table: `[slot, member, typeName, isReference, isMany, targetSchemaName, isName, indexAlias]` per row. C#, Rust,
  TypeScript and Python each read the catalog rows of `csharp-members-store.cc` and compare every row to it; none picks rows by hand.
- `rust-members-empty-store.cc` is written by cultcache-rs at base e503edf2 (`packages/cultcache-rs/tests/catalog_members.rs`, `the_members_empty_store_vector`,
  under `CULTCACHE_WRITE_VECTORS=1`). It is the one store in this folder C# does not write, and it is regenerated only by a reviewed commit with the Rust
  source of e503edf2: it pins the bytes old Rust wrote, and a later Rust writes member rows. A Rust-written entry has id = schema name = `tests.catalog_members`,
  version `tests.catalog_members.v1`, and `members []`. Its payload spells the slots through the Rust mirror below.

The type holds: a name (Title), a unique index (Sku), the scalar leaves, a nullable struct, a nullable string, a list, an array, a byte array, a list of byte arrays,
a dictionary, a record (`Mark`: 0 Label, 1 Weight, 2 Id), a union (`Arm`: arm 0 `CatalogMemberTextArm {Text, Id}`, arm 1 `CatalogMemberCountArm {Count, Id}`), a gap at slot 16,
a slot above it (Late), and slots 18-29: list, array and map of records, a record, a list of unions, a nested list, a map keyed by int, an enum, a Guid, a DateTime,
a decimal, and an object. A record in a collection carries a `[CultElementId]` member, so the records and arms have an Id slot.

What C# cannot express: a nullable record is the record's own type name (`MaybeMark` has no row of its own shape; nullable annotations on reference types are not
in the typeName, and `MaybeCount` is the nullable struct row); a field type that names nothing in Rust is spelled in C# as `object` (`Opaque`, row `System.Object`),
the row the library cut writes for a Rust field with no `type_name` (`variants:ruling:rs-member-unnamed-object-fallback`).

The Rust mirror reads the C# bytes: Guid and decimal as their strings, the enum as its int, DateTime as the timestamp extension (kept as bytes), `Opaque` as a newtype of String.

Rows (slot, member, typeName):

| slot | member | typeName | role |
| --- | --- | --- | --- |
| 0 | Title | `System.String` | name |
| 1 | Sku | `System.String` | index `sku` |
| 2 | Count | `System.Int32` |  |
| 3 | Total | `System.UInt64` |  |
| 4 | Ratio | `System.Double` |  |
| 5 | Scale | `System.Single` |  |
| 6 | Flag | `System.Boolean` |  |
| 7 | MaybeCount | `System.Nullable<System.Int32>` |  |
| 8 | Note | `System.String` |  |
| 9 | Tags | `System.Collections.Generic.List<System.String>` |  |
| 10 | Labels | `System.String[]` |  |
| 11 | Raw | `System.Byte[]` |  |
| 12 | Chunks | `System.Collections.Generic.List<System.Byte[]>` |  |
| 13 | Weights | `System.Collections.Generic.Dictionary<System.String, System.Int32>` |  |
| 14 | Mark | `GameCult.Caching.Tests.CatalogMemberMark` |  |
| 15 | Arm | `GameCult.Caching.Tests.CatalogMemberArm` |  |
| 17 | Late | `System.Int64` |  |
| 18 | Items | `System.Collections.Generic.List<GameCult.Caching.Tests.CatalogMemberMark>` |  |
| 19 | Marks | `GameCult.Caching.Tests.CatalogMemberMark[]` |  |
| 20 | ByLabel | `System.Collections.Generic.Dictionary<System.String, GameCult.Caching.Tests.CatalogMemberMark>` |  |
| 21 | MaybeMark | `GameCult.Caching.Tests.CatalogMemberMark` |  |
| 22 | Arms | `System.Collections.Generic.List<GameCult.Caching.Tests.CatalogMemberArm>` |  |
| 23 | Grid | `System.Collections.Generic.List<System.Collections.Generic.List<System.Int32>>` |  |
| 24 | ByNumber | `System.Collections.Generic.Dictionary<System.Int32, System.String>` |  |
| 25 | Kind | `GameCult.Caching.Tests.CatalogMemberKind` |  |
| 26 | Ident | `System.Guid` |  |
| 27 | When | `System.DateTime` |  |
| 28 | Price | `System.Decimal` |  |
| 29 | Opaque | `System.Object` |  |

Readers: C# loads both stores typed (the Rust one with `compatible_schema_id_drift` x1, `content_hash_drift` x1 and `defaulted_missing_slot` x29, no refusal) and reads the catalog rows of both;
Rust reads both records and the rows of both (raw catalog); TypeScript and Python read both stores and compare all 29 rows and 0 rows.
