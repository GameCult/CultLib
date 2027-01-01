# GameCult.Valhalla.Caching

`GameCult.Valhalla.Caching` implements `IValhallaStore` (`CultCacheValhallaStore`) on top of `GameCult.Caching` and `GameCult.Caching.MessagePack` (`DirectoryMessagePackBackingStore`, `netstandard2.1`).

## Store Layout (`valhalla.cc`)

`CultCacheValhallaStore` opens or initializes an isolated CultCache v4/v5 directory store rooted at `DirectoryPath` (`cultcache.store.v4.directory` when no `[CultElementId]` element IDs are written, or `cultcache.store.v5.directory` when element IDs are present as in Valhalla DTOs):

- **`valhalla.cc`**: Manifest file tracking the store metadata and content-addressed record index.
- **`valhalla.cc.records/`**: Directory containing content-addressed (SHA-256 hex filename) raw MessagePack record pages (`*.msgpack`), keyed via `ValhallaKeyEncoding` (`champion`, `candidate`, `hypothesis`, `run_summary`, `run_telemetry`, `replay`, `submission`) scoped by `(VerseId, LeagueId)`.
- **`valhalla.cc.records/.commit.lock`**: Exclusive commit lease lock file managed by `DirectoryMessagePackBackingStore` (created by writers; opened read-only by readers when present).

## Scope & Memory Architecture Boundary

`CultCacheValhallaStore` hydrates its `CultCache` store into RAM when opened and on `Refresh()`. It is designed for league metadata, ratings, candidates, hypotheses, run summaries, and bounded-league telemetry/replays. Storing large `VHLR` replay archives at high volume is outside this in-memory store's product scope and belongs behind an external/streaming replay archive boundary.

## Forbidden Store Markers

To prevent accidentally mixing Valhalla benchmark persistence with game save or foreign CultCache stores, `CultCacheValhallaStore` refuses to open any directory containing:

- Default forbidden markers: `run.cc`, `player.cc`, `run.cc.records`, `player.cc.records`
- Any caller-supplied `forbiddenStoreMarkers`
- Any foreign `*.cc` file or `*.cc.records` directory other than `valhalla.cc` and `valhalla.cc.records`

## `Refresh()`, Idempotency & Promotion Provenance

- Each `CultCacheValhallaStore` instance keeps an in-memory `CultCache` snapshot populated when opened and updated on its own writes.
- Long-lived read-only or secondary instances do **not** automatically observe external writes on reads; call `Refresh()` (which pulls from the backing store under `_commitLock`) to synchronize with durable state on disk.
- `SaveCandidate`, `AppendHypothesis`, `SaveReplay`, and `SaveSubmission` are idempotent when re-saved with identical content and fail closed (`InvalidOperationException`) on conflicting overwrites under the same key.
- `TryPromoteChampion` always pulls durable backing-store state under `_commitLock` before Attempt 1, verifies any referenced `EvalRunId` exists in `(VerseId, LeagueId)` with `BenchmarkTrack.Eval`, confirms `nextChampion.BotId` is present in that run, enforces `OntologyDigest` consistency across candidate, eval run, and `ChampionSlot`, and includes the `evalRun` record key in the CAS `Expect` batch.

## Read-Only Store Mode

- Opening `CultCacheValhallaStore(directoryPath, readOnly: true)` requires an existing directory (throwing `DirectoryNotFoundException` if missing), passes `readOnly: true` to `DirectoryMessagePackBackingStore`, does not create `valhalla.cc.records/.commit.lock` or missing directories, and rejects all mutating `IValhallaStore` operations with `InvalidOperationException` before touching the cache or disk.

## 30-Second Lock Timeout

- `DirectoryMessagePackBackingStore` coordinates writers using an exclusive open on `valhalla.cc.records/.commit.lock` (`FileShare.None`) with a 10 ms retry poll and a **30-second** wait timeout.
- Contended writes that exceed 30 seconds fail with `IOException` (rather than hanging indefinitely).
