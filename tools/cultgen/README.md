# cultgen

Schema compiler and parity generator for CultCache contracts across Rust (`cultcache-rs`), C# (`GameCult.Caching`), and TypeScript (`@gamecult/cultcache-ts`).

## CLI Usage

```text
cultgen ir <schema.ron>
cultgen lock <schema.ron> --lock <file.lock> [--update]
cultgen emit <schema.ron> --lock <file.lock> [--rs <dir>] [--cs <dir>] [--ts <dir>] [--parity <dir>] [--ts-cultcache-import <spec>]
cultgen check <schema.ron> --lock <file.lock> [--rs <dir>] [--cs <dir>] [--ts <dir>] [--parity <dir>] [--ts-cultcache-import <spec>]
```

- `ir`: Loads, validates, monomorphizes, and prints the normalized intermediate representation as JSON.
- `lock`: Validates the schema against an existing lockfile (or creates one when `--update` is passed). Without `--update`, fails if the schema has unrecorded drift (telling you to run `cultgen lock ... --update`); `--update` writes the updated lockfile when evolution rules pass.
- `emit`: Verifies lockfile compatibility (failing on unrecorded lockfile drift) and writes generated code into each requested target directory. Output directories are owned by `cultgen` — stale `cultgen`-generated files are pruned, while handwritten files without a `cultgen` generated header are never deleted (the command refuses instead).
- `check`: Verifies the lockfile (including failing on unrecorded lockfile drift) and checks that every target directory matches the exact byte-for-byte output of `emit` (detecting drift, missing files, and unexpected extra files).

## Schema Syntax (`.ron`)

Schemas are RON files describing:

- **Metadata**: `package`, `cs_namespace`, `domain_exception`, optional `rust_error_type` (default `"DomainError"`), optional `union_tag` (default `"kind"`), optional `cs_keys_class`, optional `doc`.
- **Domains**: Named value constraints over `String`, `CharScalar`, `I32`, `I64`, `F64`, `U8`, or `Channel`, with rules such as `Present`, `NonEmpty`, `SingleScalar`, `AsciiLen { min, max }`, `PrintableAsciiLen { min, max }`, `NoControl`, `Forbid(...)`, `Finite`, `NonNegative`, `Min(...)`, `Max(...)`, `Range { min, max }`.
- **Templates**: Parameterized union templates (`templates` + `instantiations`) monomorphized into concrete union types.
- **Records**: Slot-indexed structs/classes (`#[cultcache(key = N)]` / `[Key(N)]`) with optional `validate: true`, `validate_fn`, `cs_type_name`, and slot `default` / `convenience_default`.
- **Unions**: Tagged unions (`[armKey, [armSlots...]]`) with unit arms (`payload: None`) or record payload arms (`payload: Some(...)`).
- **Documents**: Top-level `CultDocument` / `DatabaseEntry` contracts with `type_id`, `schema`, `version`, `global`, optional `validate`, and constructor mode (`Standard` or `FactoryOnly` with named factory methods and optional `key_helper`).

## Lockfile Evolution

Lockfiles (`schema.lock`) track published document schemas, slot types/keys, domain constraints, and union arms across revisions:

- **Allowed without `breaking_version: true`**: Adding new documents, records, or union arms; adding trailing optional (`Option<...>`) or defaulted slots (`key > previous_max`); loosening domain constraints (lowering `Min`, raising `Max`, relaxing length bounds, removing `NonEmpty` / `Finite` / `SingleScalar` / `PrintableAsciiLen` / `NoControl` / `NonNegative` / `Forbid(...)`).
- **Refused unless `breaking_version: true` (on a document, also requires bumping both `schema` and `version`)**: Removing or renumbering slots (deleted slots become permanent `reserved_slots` tombstones); renaming slots or changing `cs_type_name`; enabling `validate: true` on an existing family; removing union arms (deleted arms become permanent `reserved_arms` tombstones) or changing arm `variant_name` / `cs_type_name` / payload shape; tightening domain constraints (adding rules other than `Present`, raising `Min`, lowering `Max`, narrowing `AsciiLen` / `PrintableAsciiLen`, adding `NonEmpty` / `Finite` / `SingleScalar` / `PrintableAsciiLen` / `NoControl` / `NonNegative` / `Forbid(...)`).
- **Always refused (even with `breaking_version: true`)**: Changing an existing slot's `wire_type`, `nullable`, `default`, or `catalog_type_name` in place (move the changed field to a new slot key); reusing any reserved slot or arm key; removing a committed family or changing its kind (`Document` / `Record` / `Union`).

## Companion Validator Hooks (`validate: true`)

Records and documents with `validate: true` invoke a user-supplied validator after built-in slot and domain checks:

- **Rust**: Implement `Self::validate` (or the path in `validate_fn`, e.g. `impl TypeName { fn validate(self) -> Result<Self, <rust_error_type>> { ... } }`), called via `#[cultcache(validate = "...")]` on decode and in generated `new(...)` / factory constructors.
- **C#**: Implement `partial void Validate();` in a companion partial class file, called in constructors, factory methods, and `OnAfterDeserialize()` (for `FactoryOnly` or wire-defaulted types).
- **TypeScript**: Export `validate<TypeName>(value: <TypeName>): void` from `../validators` (e.g. `src/validators.ts` beside `src/generated/`), called by generated codecs, `assert<Union>` (with the union `kind` tag stripped for arm payloads), `schema.parse`, and `FactoryOnly` minting/decoding.

## Generated Targets

- **Rust (`--rs`)**: `mod.rs`, `domain.rs`, `types.rs`, `documents.rs` using `cultcache_rs` derive macros (`DatabaseEntry`, `CultSlots`, `CultUnion`) and domain newtypes with `try_new`.
- **C# (`--cs`)**: `Domain.g.cs`, `Types.g.cs`, `Documents.g.cs` with MessagePack `[MessagePackObject]` / `[Key]` / `[Union]` partial classes, `[CultDocument]` / `[CultGlobal]`, and `partial void Validate()` hooks.
- **TypeScript (`--ts`)**: `domain.ts`, `types.ts`, `codecs.ts`, `documents.ts`, `index.ts`, plus per-document modules for `FactoryOnly` documents, targeting `@gamecult/cultcache-ts` (override import path via `--ts-cultcache-import`).
- **Parity (`--parity`)**: `type-names.txt` (sorted C# exported type names) and `catalog-members.tsv` (sorted schema catalog member table).
