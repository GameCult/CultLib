#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using GameCult.Caching;
using GameCult.Networking;
using MessagePack;
using NUnit.Framework;

namespace GameCult.Mesh.Tests;

public sealed class CultMeshGameSessionTests
{
    [CultDocument("tests.game_session_input", "tests.game_session_input.v1")]
    [MessagePackObject]
    public sealed class TestInputDocument
    {
        [Key(0)] public string Input { get; set; } = string.Empty;
    }

    [Test]
    public async Task DefaultDenyByDefaultResolver_DeniesPredictSubmitAndCommit()
    {
        var rootPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "game-session-deny", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        var cachePath = Path.Combine(rootPath, "world.ccmp");
        var registry = CultMesh.CreateCultCacheDocumentRegistry(typeof(TestInputDocument), typeof(CultMeshSimulationFact));
        var schemaFact = registry.GetRequired<CultMeshSimulationFact>().SchemaId;

        using var node = await CultMesh.CreateNodeAsync(cachePath, new CultMeshNodeOptions
        {
            StartServer = false,
            DatabaseOptions = new CultNetDatabaseOptions
            {
                RuntimeId = "runtime-a",
                DocumentRegistry = CultMesh.CreateCultNetDocumentRegistry(registry, typeof(TestInputDocument), typeof(CultMeshSimulationFact)),
                Shards = new[]
                {
                    new CultNetShardDescriptor("arena", "runtime-a", epoch: 4, isPrimary: true, schemaIds: new[] { schemaFact }, keyPrefix: "simulation:")
                },
                ClientAuthorityScopes = new[]
                {
                    new CultNetClientAuthorityScope("runtime-a", new[] { registry.GetRequired<TestInputDocument>().SchemaId }, "input:")
                }
            }
        });

        using var session = CultMesh.CreateGameSession(node, new CultMeshGameSessionOptions
        {
            ServeSimulationObservations = false,
            ServeVerseDiscovery = false,
            ServePeerExchange = false
        });

        var observation = new CultNetSimulationObservation
        {
            WitnessRuntimeId = "watcher-1",
            ShardId = "arena",
            ShardEpoch = 4,
            Frame = 1,
            SubjectId = "bob",
            ClaimKind = "hit",
            ClaimHash = CultNetSimulationObservation.ComputeClaimHash("hit", "1")
        };

        var candidate = new CultNetSimulationConsensusCandidate(
            "arena", 4, 1, "bob", "hit",
            CultNetSimulationObservation.ComputeClaimHash("hit", "1"),
            null, 1, 1d, 1d, hasQuorum: true);

        Func<Task> predict = () => session.PredictAsync(new CultRecordKey("input:1"), new TestInputDocument { Input = "jump" });
        Action submit = () => session.SubmitObservation(observation);
        Func<Task> submitAndCommit = () => session.SubmitAndCommitAsync(observation);
        Func<Task> commit = () => session.CommitQuorumCandidatesAsync(new[] { candidate });
        Func<Task> commitEmpty = () => session.CommitQuorumCandidatesAsync(Array.Empty<CultNetSimulationConsensusCandidate>());

        await predict.Should().ThrowAsync<UnauthorizedAccessException>();
        submit.Should().Throw<UnauthorizedAccessException>();
        await submitAndCommit.Should().ThrowAsync<UnauthorizedAccessException>();
        await commit.Should().ThrowAsync<UnauthorizedAccessException>();
        await commitEmpty.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Test]
    public async Task AuthorizedSession_GuardsConcurrentCommits_AndRejectsConflictingClaimOnSlot()
    {
        var rootPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "game-session-commit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        var cachePath = Path.Combine(rootPath, "world.ccmp");
        var factSchema = new CultCache().Registry.GetRequired<CultMeshSimulationFact>().SchemaId;

        using var node = await CultMesh.CreateNodeAsync(cachePath, new CultMeshNodeOptions
        {
            StartServer = false,
            DatabaseOptions = new CultNetDatabaseOptions
            {
                RuntimeId = "runtime-a",
                Shards = new[]
                {
                    new CultNetShardDescriptor("arena", "runtime-a", epoch: 4, isPrimary: true, schemaIds: new[] { factSchema }, keyPrefix: "simulation:")
                }
            }
        });

        var now = DateTimeOffset.UtcNow;
        var leases = new CultMeshAuthorityLeaseCatalog();
        leases.Upsert(new CultMeshAuthorityLease(
            "lease:runtime-a",
            "arena-verse",
            "runtime-a",
            new[] { CultMeshPeerRoles.ShardPrimary },
            new[] { "arena" },
            "odin",
            now.AddMinutes(-1),
            now.AddMinutes(10),
            signature: "valid-sig",
            authorityEpoch: 4));

        var peers = new CultMeshPeerCatalog();
        peers.Upsert(new CultMeshPeerCard(
            "runtime-a",
            "arena-verse",
            Array.Empty<string>(),
            new[] { CultMeshPeerRoles.ShardPrimary },
            new[] { "arena" },
            authorityLeaseId: "lease:runtime-a"));

        using var session = CultMesh.CreateGameSession(node, new CultMeshGameSessionOptions
        {
            VerseId = "arena-verse",
            AuthorityLeases = leases,
            PeerCatalog = peers,
            AuthorityResolver = new CultMeshAuthorityResolver(
                leases,
                new AllowValidSignatureVerifier(),
                new NoRevocations(),
                CultMeshSystemClock.Instance),
            ServeSimulationObservations = false,
            ServeVerseDiscovery = false,
            ServePeerExchange = false
        });

        var claimA = CultNetSimulationObservation.ComputeClaimHash("hit", "a");
        var claimB = CultNetSimulationObservation.ComputeClaimHash("hit", "b");

        var candidateA = new CultNetSimulationConsensusCandidate(
            "arena", 4, 100, "bob", "hit", claimA, "a", 2, 2d, 2d, hasQuorum: true);
        var conflictingB = new CultNetSimulationConsensusCandidate(
            "arena", 4, 100, "bob", "hit", claimB, "b", 2, 2d, 2d, hasQuorum: true);

        // Concurrent commits of the same quorum candidate must commit exactly once.
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => session.CommitQuorumCandidatesAsync(new[] { candidateA })));

        results.Sum(r => r.Count).Should().Be(1);
        node.Database.GetMutationLog("arena").Should().HaveCount(1);

        // Conflicting claim hash for the same subject-frame slot must be rejected by both session and committer.
        Func<Task> sessionConflict = () => session.CommitQuorumCandidatesAsync(new[] { conflictingB });
        await sessionConflict.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already committed with claim hash*");

        Func<Task> committerConflict = () => session.FactCommitter.CommitAsync(conflictingB);
        await committerConflict.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already committed with claim hash*");

        // Identical re-commit on committer is idempotent and does not append a duplicate log entry.
        var idempotentHandle = await session.FactCommitter.CommitAsync(candidateA);
        idempotentHandle.Key.Should().Be(CultMeshSimulationFact.CreateRecordKey(candidateA));
        node.Database.GetMutationLog("arena").Should().HaveCount(1);
    }

    private sealed class AllowValidSignatureVerifier : ICultMeshAuthoritySignatureVerifier
    {
        public bool Verify(CultMeshAuthorityLease lease) => !string.IsNullOrWhiteSpace(lease.Signature);
    }

    private sealed class NoRevocations : ICultMeshAuthorityRevocationSource
    {
        public bool IsRevoked(string leaseId, long authorityEpoch) => false;
    }
}
