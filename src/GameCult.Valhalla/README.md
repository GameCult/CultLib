# GameCult.Valhalla

`GameCult.Valhalla` is an **offline deterministic AI benchmark and promotion-gating core** (`netstandard2.1`).

It is **not** an online matchmaking service, live multiplayer session coordinator, or real-time game server. Its sole responsibility is reproducible headless evaluation of competing bot submissions against deterministic game hosts and fail-closed promotion gating for champion lineages.

## Scope & Core Pipeline

- **Deterministic Match Execution (`ValhallaMatchRunner`, `IVerseHost<TBrain>`)**: Runs fixed-tick simulations (`VerseConfig.MaxTicks`) with per-side CPU metering (`SlotDecisionMeter`), stall detection, per-fixture fault isolation, and `CancellationToken` support.
- **Balanced Scheduling (`TournamentScheduler`)**: Generates `botIds`-order-invariant, graph-connected match fixtures across symmetric and asymmetric multi-side rosters (`VerseRosterSpec`) for a given ordered `seeds` sequence.
- **Skill Rating (`ValhallaTournamentRunner`, `OpenSkillEngine`)**: Executes scheduled fixtures and applies Weng & Lin (2011) Algorithm 4 updates in canonical `FixtureIndex` order. Faulted and CPU-forfeited fixtures are excluded from OpenSkill updates so budget disqualifications never masquerade as skill wins or losses.
- **Fail-Closed Promotion (`PromotionGate`)**: Enforces track (`Eval`), CPU enforcement policy (including `CpuWarmupCalls` / `CpuConsecutiveViolationsToForfeit` bounds and post-warmup decision/budget compliance), OpenSkill configuration parity (defaulting `null` to `OpenSkillConfig.Default`), finite positive `Sigma` and `ConservativeScore == Mu - 3 * Sigma`, OpenSkill/Elo/W-L-D/CPU telemetry replay against fixtures (excluding side-faulted, CPU-forfeited, and zero-tick fixtures from ratings), participant-scoped scenario completion rates, connected rated fixture graphs, non-empty run-level and per-bot `OntologyDigest` matching for `PolicyDsl` submissions, and lineage/revision/digest provenance before replacing an incumbent `ChampionSlot`.
- **Replay Verification & Reporting (`ValhallaReplayEnvelope`, `ValhallaReplayVerifier`, `BenchmarkReportWriter`)**: Versioned binary VHLR v3 (v2 read-compatible) bounded replay serialization/verification (`MaxEnvelopeBytes` across seekable and non-seekable streams, non-empty `SubmissionHashes` required for verification) and deterministic JSON/NDJSON/Markdown reporting.
- **Persistence Contract (`IValhallaStore`)**: Scoped by `(VerseId, LeagueId)` with CAS promotion and explicit `Refresh()` support (implemented by `GameCult.Valhalla.Caching`).
