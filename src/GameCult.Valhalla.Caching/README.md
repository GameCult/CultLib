# GameCult.Valhalla.Caching

`GameCult.Valhalla.Caching` implements `IValhallaStore` (`CultCacheValhallaStore`) on top of `GameCult.Caching` and `GameCult.Caching.MessagePack` (`DirectoryMessagePackBackingStore`, `netstandard2.1`).

## Store Layout (`valhalla.cc`)

`CultCacheValhallaStore` opens or initializes an isolated CultCache v5 directory store rooted at `DirectoryPath` (`cultcache.store.v5.directory`):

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
- Long-lived read-only or secondary instances do **not** automatically observe external writes on reads; call `Refresh()` (which pulls from the backing store under `_commitLock`) to synchronize with durable state on disk. Multi-record reads (`GetRoster`, `GetRun`, `List*`) hold `_commitLock` so concurrent `Refresh()`/commits cannot expose torn snapshots.
- `SaveCandidate`, `AppendHypothesis`, `SaveReplay`, and `SaveSubmission` are idempotent when re-saved with identical content and fail closed (`InvalidOperationException`) on conflicting overwrites under the same key.
- `SaveRun` validates run metadata, unique `Leaderboard` entries, fixture-to-leaderboard telemetry parity, `SubmissionHashesByBotId` parity, and inline `Replay` field parity before committing, and persists `SideBotIds`/`Sides` on `ValhallaFixtureDto` so `GetRun` verifies `SideBotIds` against stored `SideResults` order without silently healing tampered telemetry.
- `SeedChampion` and `RefreshIncumbentRating` enforce finite, consistent ratings (`ConservativeScore == Mu - 3 * Sigma`, positive `Sigma`); `SeedChampion` rejects non-empty `History` and verifies any referenced `EvalRunId` and registered candidate provenance.
- `TryPromoteChampion` delegates promotion evaluation directly to `PromotionGate.Evaluate` on the reconstructed persisted `BenchmarkRunResult` under `_commitLock`, enforces registered candidate and incumbent `BotCandidateSpec` provenance (`SourceKind`, `SourceSha256`, `OntologyDigest`), requires strict `ConservativeLift > 0` against an incumbent (rejecting equal-score ties), and includes candidate, incumbent, `evalRun`, and `evalTelemetry` keys in the CAS `Expect` batch.

## Read-Only Store Mode

- Opening `CultCacheValhallaStore(directoryPath, readOnly: true)` requires an existing directory (throwing `DirectoryNotFoundException` if missing), passes `readOnly: true` to `DirectoryMessagePackBackingStore`, does not create `valhalla.cc.records/.commit.lock` or missing directories, and rejects all mutating `IValhallaStore` operations with `InvalidOperationException` before touching the cache or disk.

## 30-Second Lock Timeout

- `DirectoryMessagePackBackingStore` coordinates writers using an exclusive open on `valhalla.cc.records/.commit.lock` (`FileShare.None`) with a 10 ms retry poll and a **30-second** wait timeout.
- Contended writes that exceed 30 seconds fail with `IOException` (rather than hanging indefinitely).
