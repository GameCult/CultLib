using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Networking;
using R3;

namespace GameCult.Mesh
{
    /// <summary>
    /// Options for creating a gameplay-facing CultMesh session facade.
    /// </summary>
    public sealed class CultMeshGameSessionOptions
    {
        /// <summary>
        /// Gets or sets the Verse catalog used by the session.
        /// </summary>
        public CultMeshVerseCatalog? VerseCatalog { get; set; }

        /// <summary>
        /// Gets or sets the peer catalog used by the session.
        /// </summary>
        public CultMeshPeerCatalog? PeerCatalog { get; set; }

        /// <summary>
        /// Gets or sets the authority lease catalog used by the session.
        /// </summary>
        public CultMeshAuthorityLeaseCatalog? AuthorityLeases { get; set; }

        /// <summary>
        /// Gets or sets the sole authority resolver used by the session. When omitted, the
        /// session installs a deny-by-default resolver over <see cref="AuthorityLeases"/>.
        /// </summary>
        public CultMeshAuthorityResolver? AuthorityResolver { get; set; }

        /// <summary>
        /// Gets or sets simulation consensus options.
        /// </summary>
        public CultNetSimulationConsensusOptions? ConsensusOptions { get; set; }

        /// <summary>
        /// Gets or sets whether incoming observation messages should update the session hub.
        /// </summary>
        public bool ServeSimulationObservations { get; set; } = true;

        /// <summary>
        /// Gets or sets whether the node should answer Verse catalog requests from the session catalog.
        /// </summary>
        public bool ServeVerseDiscovery { get; set; } = true;

        /// <summary>
        /// Gets or sets whether the node should answer peer exchange requests from the session peer catalog.
        /// </summary>
        public bool ServePeerExchange { get; set; } = true;

        /// <summary>
        /// Gets or sets the Verse identity used when constructing local authority requests.
        /// </summary>
        public string VerseId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the local peer card used for prediction and commit authority checks.
        /// </summary>
        public CultMeshPeerCard? LocalPeer { get; set; }

        /// <summary>
        /// Gets or sets an explicit authority epoch override for local session operations.
        /// </summary>
        public long? AuthorityEpoch { get; set; }

        /// <summary>
        /// Gets or sets an optional server-side observation weight resolver for incoming network observations.
        /// When omitted, network observations are capped at unit weight (<c>1.0</c>).
        /// </summary>
        public Func<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?, double>? ResolveObservationWeight { get; set; }
    }

    /// <summary>
    /// Gameplay-facing facade over common CultMesh runtime pieces.
    /// </summary>
    public sealed class CultMeshGameSession : IDisposable
    {
        private const int MaxCommittedFactIds = 65_536;
        private readonly List<IDisposable> _owned = new();
        private readonly HashSet<string> _committedFactIds = new(StringComparer.Ordinal);
        private readonly Queue<string> _committedFactOrder = new();
        private readonly SemaphoreSlim _commitGate = new(1, 1);
        private readonly string _verseId;
        private readonly CultMeshPeerCard? _localPeer;
        private readonly long? _authorityEpoch;
        private readonly Func<CultNetSimulationObservationMessage, ICultNetSchemaServerPeer?, double>? _resolveObservationWeight;
        private volatile bool _disposed;

        /// <summary>
        /// Creates a game session facade.
        /// </summary>
        public CultMeshGameSession(CultMeshNode node, CultMeshGameSessionOptions? options = null)
        {
            Node = node ?? throw new ArgumentNullException(nameof(node));
            options ??= new CultMeshGameSessionOptions();
            if (options.AuthorityEpoch < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "Authority epoch must be non-negative.");
            }

            VerseCatalog = options.VerseCatalog ?? new CultMeshVerseCatalog();
            PeerCatalog = options.PeerCatalog ?? new CultMeshPeerCatalog();
            AuthorityLeases = options.AuthorityLeases ?? new CultMeshAuthorityLeaseCatalog();
            AuthorityResolver = options.AuthorityResolver ?? CultMeshAuthorityResolver.CreateDenyByDefault(AuthorityLeases);
            ObservationHub = new CultNetSimulationObservationHub(options.ConsensusOptions);
            FactCommitter = new CultMeshSimulationFactCommitter(Node.Database);
            _localPeer = options.LocalPeer;
            _authorityEpoch = options.AuthorityEpoch;
            _resolveObservationWeight = options.ResolveObservationWeight;
            _verseId = !string.IsNullOrWhiteSpace(options.VerseId)
                ? options.VerseId.Trim()
                : _localPeer?.VerseId ?? "default";

            if (options.VerseCatalog == null)
            {
                _owned.Add(VerseCatalog);
            }

            if (options.PeerCatalog == null)
            {
                _owned.Add(PeerCatalog);
            }

            if (options.ServeSimulationObservations)
            {
                _owned.Add(new CultNetSimulationObservationServer(
                    Node.Server,
                    ObservationHub,
                    AuthorizeNetworkObservation,
                    peerAware: true,
                    resolveObservationWeight: options.ResolveObservationWeight));
            }

            if (options.ServeVerseDiscovery)
            {
                _owned.Add(new CultMeshVerseDiscoveryServer(Node.Server, VerseCatalog));
            }

            if (options.ServePeerExchange)
            {
                _owned.Add(new CultMeshPeerExchangeServer(Node.Server, PeerCatalog));
            }
        }

        /// <summary>
        /// Gets the underlying node.
        /// </summary>
        public CultMeshNode Node { get; }

        /// <summary>
        /// Gets the session Verse catalog.
        /// </summary>
        public CultMeshVerseCatalog VerseCatalog { get; }

        /// <summary>
        /// Gets the session peer catalog.
        /// </summary>
        public CultMeshPeerCatalog PeerCatalog { get; }

        /// <summary>
        /// Gets the session authority lease catalog.
        /// </summary>
        public CultMeshAuthorityLeaseCatalog AuthorityLeases { get; }

        /// <summary>Gets the session authority decision owner.</summary>
        public CultMeshAuthorityResolver AuthorityResolver { get; }

        /// <summary>
        /// Gets the session simulation observation hub.
        /// </summary>
        public CultNetSimulationObservationHub ObservationHub { get; }

        /// <summary>
        /// Gets the session simulation fact committer.
        /// </summary>
        public CultMeshSimulationFactCommitter FactCommitter { get; }

        /// <summary>
        /// Watches consensus candidate updates.
        /// </summary>
        public Observable<CultNetSimulationConsensusCandidate> WatchCandidates()
        {
            ThrowIfDisposed();
            return ObservationHub.WatchCandidates();
        }

        /// <summary>
        /// Watches committed simulation facts.
        /// </summary>
        public Observable<CultNetDatabaseChange<CultMeshSimulationFact>> WatchSimulationFacts()
        {
            ThrowIfDisposed();
            return Node.Database.Watch<CultMeshSimulationFact>();
        }

        /// <summary>
        /// Applies a local client prediction through the underlying database.
        /// </summary>
        public Task<CultRecordHandle<T>> PredictAsync<T>(CultRecordKey key, T document) where T : class
        {
            ThrowIfDisposed();
            var localPeer = ResolveLocalPeer();
            var shard = ResolveShardForKey(key);
            var epoch = _authorityEpoch ?? shard?.Epoch ?? 0;
            Authorize(localPeer, CultMeshPeerRoles.ClientPredictor, shard?.ShardId, epoch, nameof(PredictAsync));
            return Node.Database.PutPredictedAsync(key, document);
        }

        /// <summary>
        /// Submits one witness observation and returns the current candidates for that subject.
        /// </summary>
        public IReadOnlyList<CultNetSimulationConsensusCandidate> SubmitObservation(
            CultNetSimulationObservation observation)
        {
            ThrowIfDisposed();
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            if (observation.ShardEpoch < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(observation), "Shard epoch must be non-negative.");
            }

            var fieldError = CultNetSimulationConsensus.ValidateObservationFields(observation);
            if (fieldError != null)
            {
                throw new ArgumentException(fieldError, nameof(observation));
            }

            var weightError = CultNetSimulationConsensus.ValidateWeight(
                observation.Weight,
                ObservationHub.MaxObservationWeight);
            if (weightError != null)
            {
                throw new ArgumentOutOfRangeException("weight", weightError);
            }

            var witnessPeer = ResolveWitnessPeer(observation.WitnessRuntimeId);
            Authorize(
                witnessPeer,
                CultMeshPeerRoles.SimulationObserver,
                observation.ShardId,
                observation.ShardEpoch,
                nameof(SubmitObservation));

            var resolvedWeight = _resolveObservationWeight?.Invoke(
                new CultNetSimulationObservationMessage { Observation = observation },
                null) ?? 1d;
            var resolvedWeightError = CultNetSimulationConsensus.ValidateWeight(
                resolvedWeight,
                ObservationHub.MaxObservationWeight);
            if (resolvedWeightError != null)
            {
                throw new ArgumentOutOfRangeException(
                    "weight",
                    "Observation weight is rejected by server policy.");
            }

            if (observation.Weight > resolvedWeight)
            {
                throw new ArgumentOutOfRangeException(
                    "weight",
                    $"Observation weight {observation.Weight} exceeds server-resolved weight {resolvedWeight} for witness '{observation.WitnessRuntimeId}'.");
            }

            return ObservationHub.Submit(observation);
        }

        /// <summary>
        /// Submits one witness observation and commits any new quorum facts it creates.
        /// </summary>
        public async Task<IReadOnlyList<CultRecordHandle<CultMeshSimulationFact>>> SubmitAndCommitAsync(
            CultNetSimulationObservation observation)
        {
            ThrowIfDisposed();
            var candidates = SubmitObservation(observation);
            return await CommitQuorumCandidatesAsync(candidates).ConfigureAwait(false);
        }

        /// <summary>
        /// Commits quorum candidates that have not already been committed by this session.
        /// </summary>
        public async Task<IReadOnlyList<CultRecordHandle<CultMeshSimulationFact>>> CommitQuorumCandidatesAsync(
            IEnumerable<CultNetSimulationConsensusCandidate> candidates)
        {
            ThrowIfDisposed();
            if (candidates == null) throw new ArgumentNullException(nameof(candidates));

            var candidateList = candidates.ToArray();
            var quorumCandidates = candidateList.Where(candidate => candidate != null && candidate.HasQuorum).ToArray();
            var localPeer = ResolveLocalPeer();
            if (quorumCandidates.Length == 0)
            {
                var defaultShard = Node.Database.Shards.FirstOrDefault(shard => shard.IsPrimary)
                    ?? Node.Database.Shards.FirstOrDefault();
                Authorize(
                    localPeer,
                    CultMeshPeerRoles.ShardPrimary,
                    defaultShard?.ShardId,
                    _authorityEpoch ?? defaultShard?.Epoch ?? 0,
                    nameof(CommitQuorumCandidatesAsync));
                return Array.Empty<CultRecordHandle<CultMeshSimulationFact>>();
            }

            foreach (var scope in quorumCandidates
                         .Select(candidate => (candidate.ShardId, candidate.ShardEpoch))
                         .Distinct())
            {
                if (scope.ShardEpoch < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(candidates), "Candidate shard epoch must be non-negative.");
                }

                Authorize(
                    localPeer,
                    CultMeshPeerRoles.ShardPrimary,
                    scope.ShardId,
                    scope.ShardEpoch,
                    nameof(CommitQuorumCandidatesAsync));
            }

            var handles = new List<CultRecordHandle<CultMeshSimulationFact>>();
            await _commitGate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                foreach (var candidate in quorumCandidates)
                {
                    var factId = CultMeshSimulationFact.ComputeFactId(candidate);
                    var key = CultMeshSimulationFact.CreateRecordKey(candidate);
                    var existing = await Node.Database.GetAsync<CultMeshSimulationFact>(key).ConfigureAwait(false);
                    if (existing != null)
                    {
                        if (!string.Equals(existing.ClaimHash, candidate.ClaimHash, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Simulation fact slot '{key.Value}' is already committed with claim hash '{existing.ClaimHash}' (cannot overwrite with '{candidate.ClaimHash}').");
                        }

                        TrackCommittedFactId(factId);
                        continue;
                    }

                    if (_committedFactIds.Contains(factId))
                    {
                        continue;
                    }

                    var handle = await FactCommitter.CommitAsync(candidate).ConfigureAwait(false);
                    TrackCommittedFactId(factId);
                    handles.Add(handle);
                }
            }
            finally
            {
                try
                {
                    _commitGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return handles;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var owned in _owned)
            {
                owned.Dispose();
            }

            ObservationHub.Dispose();
            _owned.Clear();
            _commitGate.Dispose();
        }

        private void AuthorizeNetworkObservation(CultNetSimulationObservationMessage message, ICultNetSchemaServerPeer? peer)
        {
            ThrowIfDisposed();
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (message.Observation == null)
            {
                throw new ArgumentException("Observation payload is required.", nameof(message));
            }

            if (message.Observation.ShardEpoch < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(message), "Shard epoch must be non-negative.");
            }

            if (peer != null)
            {
                if (peer is not ICultNetAuthenticatedSchemaPeer authPeer
                    || !authPeer.IsAuthenticated
                    || string.IsNullOrWhiteSpace(authPeer.AuthenticatedUsername))
                {
                    var endpoint = peer is ICultNetSchemaServerPeerLocation location
                        ? location.RemoteEndPoint?.ToString() ?? "unknown"
                        : "unknown";
                    throw new UnauthorizedAccessException(
                        $"CultMesh game session denied '{nameof(CultNetSimulationObservationServer)}' because transport peer '{endpoint}' is not authenticated.");
                }

                if (!string.Equals(authPeer.AuthenticatedUsername, message.Observation.WitnessRuntimeId, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException(
                        $"CultMesh game session denied '{nameof(CultNetSimulationObservationServer)}' because authenticated peer '{authPeer.AuthenticatedUsername}' cannot impersonate witness '{message.Observation.WitnessRuntimeId}'.");
                }
            }

            var witnessPeer = ResolveWitnessPeer(message.Observation.WitnessRuntimeId);
            Authorize(
                witnessPeer,
                CultMeshPeerRoles.SimulationObserver,
                message.Observation.ShardId,
                message.Observation.ShardEpoch,
                nameof(CultNetSimulationObservationServer));
        }

        private CultMeshPeerCard ResolveLocalPeer()
        {
            if (_localPeer != null)
            {
                return _localPeer;
            }

            var runtimeId = Node.Database.Shards.FirstOrDefault()?.OwnerRuntimeId ?? "local";
            return PeerCatalog.Get(runtimeId)
                ?? new CultMeshPeerCard(runtimeId, _verseId, Array.Empty<string>(), authorityLeaseId: null);
        }

        private CultMeshPeerCard ResolveWitnessPeer(string witnessRuntimeId)
        {
            if (string.IsNullOrWhiteSpace(witnessRuntimeId))
            {
                throw new ArgumentException("Witness runtime id must be non-empty.", nameof(witnessRuntimeId));
            }

            var existing = PeerCatalog.Get(witnessRuntimeId);
            if (existing != null)
            {
                return existing;
            }

            if (_localPeer != null && string.Equals(_localPeer.PeerId, witnessRuntimeId, StringComparison.Ordinal))
            {
                return _localPeer;
            }

            return new CultMeshPeerCard(witnessRuntimeId, _verseId, Array.Empty<string>(), authorityLeaseId: null);
        }

        private CultNetShardDescriptor? ResolveShardForKey(CultRecordKey key)
        {
            return Node.Database.Shards.FirstOrDefault(shard =>
                       !string.IsNullOrEmpty(shard.KeyPrefix) &&
                       key.Value.StartsWith(shard.KeyPrefix!, StringComparison.Ordinal))
                ?? Node.Database.Shards.FirstOrDefault(shard => shard.IsPrimary)
                ?? Node.Database.Shards.FirstOrDefault();
        }

        private void Authorize(
            CultMeshPeerCard peer,
            string role,
            string? shardId,
            long authorityEpoch,
            string operation)
        {
            var decision = AuthorityResolver.Resolve(
                new CultMeshAuthorityRequest(peer, role, shardId, authorityEpoch));
            if (!decision.IsAuthorized)
            {
                throw new UnauthorizedAccessException(
                    $"CultMesh game session denied '{operation}' for peer '{peer.PeerId}' (role '{role}', reason '{decision.DenialReason}').");
            }
        }

        private void TrackCommittedFactId(string factId)
        {
            if (_committedFactIds.Contains(factId))
            {
                return;
            }

            while (_committedFactOrder.Count >= MaxCommittedFactIds)
            {
                var oldest = _committedFactOrder.Dequeue();
                _committedFactIds.Remove(oldest);
            }

            _committedFactOrder.Enqueue(factId);
            _committedFactIds.Add(factId);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CultMeshGameSession));
            }
        }
    }
}
