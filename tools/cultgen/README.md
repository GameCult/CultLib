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
- `lock`: Validates the schema against an existing lockfile (or creates a new lockfile if absent); `--update` writes the updated lockfile when evolution rules pass.
- `emit`: Verifies lockfile compatibility and writes generated code into each requested target directory. Output directories are owned by `cultgen` — stale `cultgen`-generated files are pruned, while handwritten files without a `cultgen` generated header are never deleted (the command refuses instead).
- `check`: Verifies the lockfile and checks that every target directory matches the exact byte-for-byte output of `emit` (detecting drift, missing files, and unexpected extra files).

## Schema Syntax (`.ron`)

Schemas are RON files describing:

- **Metadata**: `package`, `cs_namespace`, `domain_exception`, `rust_error_type`, `union_tag`, optional `cs_keys_class`, optional `doc`.
- **Domains**: Named value constraints over `String`, `CharScalar`, `I32`, `I64`, `F64`, `U8`, or `Channel`, with rules such as `Present`, `NonEmpty`, `SingleScalar`, `AsciiLen { min, max }`, `PrintableAsciiLen { min, max }`, `NoControl`, `Forbid(...)`, `Finite`, `NonNegative`, `Min(...)`, `Max(...)`, `Range { min, max }`.
- **Templates**: Parameterized record/union templates monomorphized into concrete types.
- **Records**: Slot-indexed structs/classes (`#[cultcache(key = N)]` / `[Key(N)]`) with optional `validate: true`, `validate_fn`, `cs_type_name`, and slot `default` / `convenience_default`.
- **Unions**: Tagged unions (`[armKey, [armSlots...]]`) with unit arms (`payload: None`) or record payload arms (`payload: Some(...)`).
- **Documents**: Top-level `CultDocument` / `DatabaseEntry` contracts with `type_id`, `schema`, `version`, `global`, optional `validate`, and constructor mode (`Public` or `FactoryOnly` with named factory methods and optional `key_helper`).

## Lockfile Evolution

Lockfiles (`schema.lock.json`) track published document schemas, slot types/keys, domain constraints, and union arms across revisions:

- **Allowed without `breaking_version: true`**: Adding new documents, records, or union arms; adding trailing optional/defaulted slots; widening domain constraints (e.g., lowering `Min`, raising `Max`, removing `NoControl`).
- **Refused unless `breaking_version: true` (with a version bump)**: Removing or retyping slots, changing slot keys, removing union arms, tightening domain constraints (e.g., raising `Min`, lowering `Max`, adding `NoControl`, narrowing `AsciiLen` / `PrintableAsciiLen`).

## Generated Targets

- **Rust (`--rs`)**: `mod.rs`, `domain.rs`, `types.rs`, `documents.rs` using `cultcache_rs` derive macros (`DatabaseEntry`, `CultSlots`, `CultUnion`) and domain newtypes with `try_new`.
- **C# (`--cs`)**: `Domain.g.cs`, `Types.g.cs`, `Documents.g.cs` with MessagePack `[MessagePackObject]` / `[Key]` / `[Union]` partial classes, `[CultDocument]` / `[CultGlobal]`, and `partial void Validate()` hooks.
- **TypeScript (`--ts`)**: `domain.ts`, `types.ts`, `codecs.ts`, `documents.ts`, `index.ts`, plus per-document modules for `FactoryOnly` documents, targeting `@gamecult/cultcache-ts` (override import path via `--ts-cultcache-import`).
- **Parity (`--parity`)**: `type-names.txt` (sorted C# exported type names) and `catalog-members.tsv` (sorted schema catalog member table).
