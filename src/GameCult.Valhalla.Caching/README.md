# GameCult.Valhalla.Caching

`GameCult.Valhalla.Caching` implements `IValhallaStore` (`CultCacheValhallaStore`) on top of `GameCult.Caching` and `GameCult.Caching.MessagePack` (`DirectoryMessagePackBackingStore`, `netstandard2.1`).

## Store Layout (`valhalla.cc`)

`CultCacheValhallaStore` opens or initializes an isolated CultCache v4 directory store rooted at `DirectoryPath`:

- **`valhalla.cc`**: Manifest file tracking the store metadata and record index.
- **`valhalla.cc.records/`**: Directory containing content-addressed (SHA-256 hex filename) raw MessagePack record pages (`*.msgpack`), keyed via `ValhallaKeyEncoding` (`champion`, `candidate`, `hypothesis`, `run_summary`, `run_telemetry`, `replay`, `submission`) scoped by `(VerseId, LeagueId)`.

## Forbidden Store Markers

To prevent accidentally mixing Valhalla benchmark persistence with game save or foreign CultCache stores, `CultCacheValhallaStore` refuses to open any directory containing:

- Default forbidden markers: `run.cc`, `player.cc`, `run.cc.records`, `player.cc.records`
- Any caller-supplied `forbiddenStoreMarkers`
- Any foreign `*.cc` file or `*.cc.records` directory other than `valhalla.cc` and `valhalla.cc.records`

## `Refresh()` & Multi-Instance Consistency

- Each `CultCacheValhallaStore` instance keeps an in-memory `CultCache` snapshot populated when opened and updated on its own writes.
- Long-lived read-only or secondary instances do **not** automatically observe external writes on reads; call `Refresh()` (which pulls from the backing store under `_commitLock`) to synchronize with durable state on disk.
- `TryPromoteChampion` always pulls durable backing-store state under `_commitLock` before Attempt 1 and includes the `evalRun` summary record key (whether present or `null`) in the CAS `Expect` batch so stale caches never skip `OntologyDigest` validation or reject valid incumbents.

## Read-Only Store Mode

- Opening `CultCacheValhallaStore(directoryPath, readOnly: true)` passes `readOnly: true` to `DirectoryMessagePackBackingStore`, does not create missing directories, and rejects all mutating `IValhallaStore` operations with `InvalidOperationException` before touching the cache or disk.

## 30-Second Lock Timeout

- `DirectoryMessagePackBackingStore` coordinates concurrent writers using an exclusive `.lock` file open (`FileShare.None`) with a 10 ms retry poll and a **30-second** wait timeout.
- Contended writes that exceed 30 seconds fail with `IOException` (rather than hanging indefinitely).
