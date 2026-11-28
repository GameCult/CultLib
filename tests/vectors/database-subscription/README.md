# database-subscription vectors

Written only by the C# reference, `ASubscriptionSessionIsWrittenAsTheSubscriptionVectorOtherRuntimesDecode` in
`tests/GameCult.Networking.Tests/CultNetReplicaCommitTests.cs`, with `CULTCACHE_WRITE_VECTORS=1`. Every other run compares the bytes.

- `session.msgpack`: concatenated MessagePack messages of one subscription, in order: `cultnet.database_subscribe.v1`
  (`sub-1`, schema selection, document projection); `cultnet.snapshot_response_raw.v1` answering it with two records
  (`a`, `b`); one single `cultnet.database_change_raw.v0` (`updated`, `c`, no commit fields); a two-change commit
  (`updated` `a` and `b`, `commitId` `9f1c0f0e4b7a4c1f9d2e`, `commitCount` 2); one `removed` change (`c`). Message ids,
  the commit id and `storedAt` are fixed after the server wrote them.
