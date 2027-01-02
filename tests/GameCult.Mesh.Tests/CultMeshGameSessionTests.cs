#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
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

    [Test]
    public async Task RemoteObservationServer_DeniesUnauthorizedNetworkObservation_AndAdmitsAuthorizedLease()
    {
        var rootPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "game-session-net-obs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        var cachePath = Path.Combine(rootPath, "world.ccmp");

        using var node = await CultMesh.CreateNodeAsync(cachePath, new CultMeshNodeOptions
        {
            StartServer = true,
            Security = ServerSecurityOptions.Development(),
            ConfigureServer = server =>
            {
                server.Port = 0;
                server.AllowUnauthenticatedDatabaseMessages = true;
            },
            DatabaseOptions = new CultNetDatabaseOptions
            {
                RuntimeId = "runtime-a",
                Shards = new[]
                {
                    new CultNetShardDescriptor("arena", "runtime-a", epoch: 4, isPrimary: true)
                }
            }
        });

        var now = DateTimeOffset.UtcNow;
        var leases = new CultMeshAuthorityLeaseCatalog();
        var lease = new CultMeshAuthorityLease(
            "lease-witness-1",
            "default",
            "authorized-witness",
            new[] { CultMeshPeerRoles.SimulationObserver },
            new[] { "arena" },
            "odin",
            now.AddMinutes(-1),
            now.AddMinutes(10),
            signature: "sig-witness",
            authorityEpoch: 4);
        leases.Upsert(lease);

        var peers = new CultMeshPeerCatalog();
        peers.Upsert(new CultMeshPeerCard(
            "authorized-witness",
            "default",
            Array.Empty<string>(),
            new[] { CultMeshPeerRoles.SimulationObserver },
            new[] { "arena" },
            authorityLeaseId: lease.LeaseId));

        using var defaultDenySession = CultMesh.CreateGameSession(node, new CultMeshGameSessionOptions
        {
            VerseId = "default",
            ServeSimulationObservations = true,
            ServeVerseDiscovery = false,
            ServePeerExchange = false,
            AuthorityLeases = leases,
            PeerCatalog = peers
        });

        using var defaultClient = new RudpSessionAuthClient(node.Server.Port, ServerSecurityOptions.Development(), node.Server.ConnectionId);
        var defaultErrorTcs = new TaskCompletionSource<CultNetErrorMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        defaultClient.OnCultNet<CultNetErrorMessage>(err => defaultErrorTcs.TrySetResult(err));
        await defaultClient.RegisterAndAwaitVerifiedAsync("w1@example.test", "witness1", "StrongPass!1");

        defaultClient.SendCultNet(new CultNetSimulationObservationMessage
        {
            MessageId = "obs-default-deny",
            Observation = new CultNetSimulationObservation
            {
                WitnessRuntimeId = "authorized-witness",
                ShardId = "arena",
                ShardEpoch = 4,
                Frame = 1,
                SubjectId = "bob",
                ClaimKind = "hit",
                ClaimHash = CultNetSimulationObservation.ComputeClaimHash("hit", "1")
            }
        });
        var defaultErr = await defaultErrorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        defaultErr.Error.Should().Contain("denied");
        defaultDenySession.ObservationHub.Observations.Should().BeEmpty();
        defaultClient.Disconnect();
        defaultDenySession.Dispose();

        using var session = CultMesh.CreateGameSession(node, new CultMeshGameSessionOptions
        {
            VerseId = "default",
            ServeSimulationObservations = true,
            ServeVerseDiscovery = false,
            ServePeerExchange = false,
            AuthorityLeases = leases,
            PeerCatalog = peers,
            AuthorityResolver = new CultMeshAuthorityResolver(
                leases,
                new AllowValidSignatureVerifier(),
                new NoRevocations(),
                CultMeshSystemClock.Instance)
        });

        using var client = new RudpSessionAuthClient(node.Server.Port, ServerSecurityOptions.Development(), node.Server.ConnectionId);
        var errorTcs = new TaskCompletionSource<CultNetErrorMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateTcs = new TaskCompletionSource<CultNetSimulationConsensusCandidateMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnCultNet<CultNetErrorMessage>(err => errorTcs.TrySetResult(err));
        client.OnCultNet<CultNetSimulationConsensusCandidateMessage>(cand => candidateTcs.TrySetResult(cand));
        await client.RegisterAndAwaitVerifiedAsync("w2@example.test", "authorized-witness", "StrongPass!2");

        // 1. Authenticated peer trying to impersonate another witness is rejected (witness spoofing blocked).
        using var spoofClient = new RudpSessionAuthClient(node.Server.Port, ServerSecurityOptions.Development(), node.Server.ConnectionId);
        var spoofErrorTcs = new TaskCompletionSource<CultNetErrorMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        spoofClient.OnCultNet<CultNetErrorMessage>(err => spoofErrorTcs.TrySetResult(err));
        await spoofClient.RegisterAndAwaitVerifiedAsync("spoof@example.test", "rogue-witness", "StrongPass!3");

        spoofClient.SendCultNet(new CultNetSimulationObservationMessage
        {
            MessageId = "obs-spoof-1",
            Observation = new CultNetSimulationObservation
            {
                WitnessRuntimeId = "authorized-witness",
                ShardId = "arena",
                ShardEpoch = 4,
                Frame = 1,
                SubjectId = "bob",
                ClaimKind = "hit",
                ClaimHash = CultNetSimulationObservation.ComputeClaimHash("hit", "1")
            }
        });
        var spoofErr = await spoofErrorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        spoofErr.Error.Should().Contain("impersonate");
        session.ObservationHub.Observations.Should().BeEmpty();
        spoofClient.Disconnect();

        // 2. Unauthorized witness over the wire must be rejected and NOT enter ObservationHub.
        client.SendCultNet(new CultNetSimulationObservationMessage
        {
            MessageId = "obs-denied-1",
            Observation = new CultNetSimulationObservation
            {
                WitnessRuntimeId = "rogue-witness",
                ShardId = "arena",
                ShardEpoch = 4,
                Frame = 1,
                SubjectId = "bob",
                ClaimKind = "hit",
                ClaimHash = CultNetSimulationObservation.ComputeClaimHash("hit", "1")
            }
        });

        var err = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        err.Error.Should().Contain("denied");
        session.ObservationHub.Observations.Should().BeEmpty();

        // 3. Authorized witness with valid lease and matching transport peer identity IS admitted into ObservationHub.
        client.SendCultNet(new CultNetSimulationObservationMessage
        {
            MessageId = "obs-ok-1",
            Observation = new CultNetSimulationObservation
            {
                WitnessRuntimeId = "authorized-witness",
                ShardId = "arena",
                ShardEpoch = 4,
                Frame = 2,
                SubjectId = "bob",
                ClaimKind = "hit",
                ClaimHash = CultNetSimulationObservation.ComputeClaimHash("hit", "2")
            }
        });

        var cand = await candidateTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cand.MessageId.Should().Be("obs-ok-1");
        cand.SubjectId.Should().Be("bob");
        session.ObservationHub.Observations.Should().HaveCount(1);
    }

    [Test]
    public void SimulationFact_ComputeFactId_RejectsDelimiterInjectionInSlotComponents()
    {
        var candidate = new CultNetSimulationConsensusCandidate(
            "arena\u001F1", 4, 1, "bob", "hit",
            CultNetSimulationObservation.ComputeClaimHash("hit", "1"),
            null, 1, 1d, 1d, hasQuorum: true);

        Action compute = () => CultMeshSimulationFact.ComputeFactId(candidate);
        compute.Should().Throw<ArgumentException>().WithMessage("*U+001F*");
    }

    [Test]
    public async Task AuthorizeNetworkObservation_FailsClosed_ForUnauthenticatedRudpPeer()
    {
        var rootPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "game-session-rudp-auth", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        var cachePath = Path.Combine(rootPath, "world.ccmp");

        using var node = await CultMesh.CreateNodeAsync(cachePath, new CultMeshNodeOptions
        {
            StartServer = true,
            Security = ServerSecurityOptions.Development(),
            ConfigureServer = server => server.Port = 0,
            DatabaseOptions = new CultNetDatabaseOptions
            {
                RuntimeId = "runtime-a",
                Shards = new[]
                {
                    new CultNetShardDescriptor("arena", "runtime-a", epoch: 4, isPrimary: true)
                }
            }
        });

        var now = DateTimeOffset.UtcNow;
        var leases = new CultMeshAuthorityLeaseCatalog();
        var lease = new CultMeshAuthorityLease(
            "lease-witness-1",
            "default",
            "authorized-witness",
            new[] { CultMeshPeerRoles.SimulationObserver },
            new[] { "arena" },
            "odin",
            now.AddMinutes(-1),
            now.AddMinutes(10),
            signature: "sig-witness",
            authorityEpoch: 4);
        leases.Upsert(lease);

        var peers = new CultMeshPeerCatalog();
        peers.Upsert(new CultMeshPeerCard(
            "authorized-witness",
            "default",
            Array.Empty<string>(),
            new[] { CultMeshPeerRoles.SimulationObserver },
            new[] { "arena" },
            authorityLeaseId: lease.LeaseId));

        using var session = CultMesh.CreateGameSession(node, new CultMeshGameSessionOptions
        {
            VerseId = "default",
            ServeSimulationObservations = true,
            ServeVerseDiscovery = false,
            ServePeerExchange = false,
            AuthorityLeases = leases,
            PeerCatalog = peers,
            AuthorityResolver = new CultMeshAuthorityResolver(
                leases,
                new AllowValidSignatureVerifier(),
                new NoRevocations(),
                CultMeshSystemClock.Instance)
        });

        var authMethod = typeof(CultMeshGameSession).GetMethod("AuthorizeNetworkObservation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var authDelegate = (Action<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?>)
            Delegate.CreateDelegate(typeof(Action<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?>), session, authMethod);

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var rudpServer = new RudpCultNetSchemaServer(new RudpCultNetSchemaServerOptions
        {
            RuntimeId = "rudp-obs-server",
            Socket = socket
        });
        using var obsServer = new CultNetSimulationObservationServer(rudpServer, session.ObservationHub, authDelegate, peerAware: true);

        using var cts = new CancellationTokenSource();
        var pollThread = new Thread(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = rudpServer.PollOnceAsync().GetAwaiter().GetResult();
                Thread.Sleep(1);
            }
        }) { IsBackground = true };
        pollThread.Start();
        try
        {
            using var rudpClient = CultNetSchemaClients.CreateRudp("rudp-obs-client");
            var errTcs = new TaskCompletionSource<CultNetErrorMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            rudpClient.OnCultNet<CultNetErrorMessage>(err => errTcs.TrySetResult(err));
            rudpClient.Connect("127.0.0.1", rudpServer.LocalEndPoint.Port);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!rudpClient.Connected && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }
            rudpClient.Connected.Should().BeTrue();

            rudpClient.SendCultNet(new CultNetSimulationObservationMessage
            {
                MessageId = "obs-rudp-unauth",
                Observation = new CultNetSimulationObservation
                {
                    WitnessRuntimeId = "authorized-witness",
                    ShardId = "arena",
                    ShardEpoch = 4,
                    Frame = 1,
                    SubjectId = "bob",
                    ClaimKind = "hit",
                    ClaimHash = CultNetSimulationObservation.ComputeClaimHash("hit", "1")
                }
            });

            var err = await errTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            err.Error.Should().Contain("denied").And.Contain("not authenticated");
            session.ObservationHub.Observations.Should().BeEmpty();
        }
        finally
        {
            cts.Cancel();
            pollThread.Join();
        }
    }

    private sealed class RudpSessionAuthClient : IDisposable
    {
        private static readonly MessagePackSerializerOptions LegacyOptions =
            MessagePackSerializer.DefaultOptions.WithSecurity(MessagePackSecurity.UntrustedData);
        private readonly ServerSecurityOptions _security;
        private readonly Socket _socket;
        private readonly CultNetRudpSocketTransportConnection _transport;
        private readonly CancellationTokenSource _cts = new();
        private readonly Thread _pumpThread;
        private readonly ConcurrentDictionary<Type, Delegate> _schemaHandlers = new();
        private readonly TaskCompletionSource<bool> _verifiedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RudpSessionAuthClient(int port, ServerSecurityOptions security, uint connectionId)
        {
            _security = security;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _socket.ReceiveTimeout = 20;
            _transport = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "game-session-test-client",
                Mode = CultNetRudpSocketMode.Client,
                Socket = _socket,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                ConnectionId = connectionId,
                TransportId = "schema-rudp",
                MaxFragmentBytes = 1024,
                ResendDelayMs = 25
            });
            _transport.ConnectAndWait("game-session-test-client", TimeSpan.FromSeconds(5)).Should().BeTrue();

            _pumpThread = new Thread(() =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        var consumed = 0;
                        while (consumed < 64 && _transport.TryReceiveOnce(out var frame))
                        {
                            consumed++;
                            if (frame == null || !string.Equals(frame.ChannelId, "schema", StringComparison.Ordinal))
                                continue;

                            var classified = CultNetFrameClassifier.Decode(frame.Payload);
                            if (string.Equals(classified.ChannelId, "schema", StringComparison.Ordinal))
                            {
                                var msg = CultNetFrameClassifier.DecodeSchema(classified);
                                if (_schemaHandlers.TryGetValue(msg.GetType(), out var del))
                                    del.DynamicInvoke(msg);
                            }
                            else if (string.Equals(classified.ChannelId, "legacy", StringComparison.Ordinal))
                            {
                                var legacy = CultNetFrameClassifier.DecodeLegacy(classified);
                                if (legacy is LoginSuccessMessage login)
                                {
                                    var token = Secret.DecryptString(login.Session, login.Nonce, _security);
                                    if (!string.IsNullOrEmpty(token)) _verifiedTcs.TrySetResult(true);
                                }
                            }
                        }
                        _transport.PollResends();
                        if (_transport.DisconnectReason != null) break;
                        if (consumed == 0) Thread.Sleep(1);
                    }
                }
                catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { }
                catch (SocketException) when (_cts.IsCancellationRequested) { }
            }) { IsBackground = true };
            _pumpThread.Start();
        }

        public void OnCultNet<T>(Action<T> handler) where T : ICultNetSchemaMessage =>
            _schemaHandlers.AddOrUpdate(typeof(T), handler, (_, cur) => Delegate.Combine(cur, handler)!);

        public async Task RegisterAndAwaitVerifiedAsync(string email, string username, string password)
        {
            var nonce = Secret.NewNonce;
            var msg = new RegisterMessage
            {
                Nonce = nonce,
                Name = Secret.EncryptString(username, Secret.DeriveFieldNonce(nonce, "register.name"), _security) ?? Array.Empty<byte>(),
                Email = Secret.EncryptString(email, Secret.DeriveFieldNonce(nonce, "register.email"), _security) ?? Array.Empty<byte>(),
                Password = Secret.EncryptString(password, Secret.DeriveFieldNonce(nonce, "register.password"), _security) ?? Array.Empty<byte>()
            };
            _transport.SendSchema(MessagePackSerializer.Serialize<Message>(msg, LegacyOptions));
            var ok = await _verifiedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ok.Should().BeTrue();
        }

        public void SendCultNet<T>(T message) where T : ICultNetSchemaMessage =>
            _transport.SendSchemaMessage(message);

        public void Disconnect()
        {
            if (_transport.Connected)
            {
                try { _transport.Disconnect(); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            Disconnect();
            _transport.Dispose();
            if (_pumpThread != Thread.CurrentThread) _pumpThread.Join(TimeSpan.FromMilliseconds(250));
            _cts.Dispose();
        }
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
