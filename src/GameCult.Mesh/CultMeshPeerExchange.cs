using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking;
using R3;

namespace GameCult.Mesh
{
    /// <summary>
    /// Well-known CultMesh peer roles.
    /// </summary>
    public static class CultMeshPeerRoles
    {
        /// <summary>Peer can answer discovery requests.</summary>
        public const string Discovery = "discovery";
        /// <summary>Peer can serve authoritative shard logs.</summary>
        public const string ShardPrimary = "shard-primary";
        /// <summary>Peer can serve replicated shard logs.</summary>
        public const string ShardReplica = "shard-replica";
        /// <summary>Peer can serve read traffic.</summary>
        public const string ReadReplica = "read-replica";
        /// <summary>Peer can observe simulation facts.</summary>
        public const string SimulationObserver = "simulation-observer";
        /// <summary>Peer can submit client-predicted input documents.</summary>
        public const string ClientPredictor = "client-predictor";
    }

    /// <summary>
    /// Candidate peer contact information for a Verse.
    /// </summary>
    public sealed class CultMeshPeerCard
    {
        /// <summary>
        /// Creates a peer card.
        /// </summary>
        public CultMeshPeerCard(
            string peerId,
            string verseId,
            IEnumerable<string> endpoints,
            IEnumerable<string>? roles = null,
            IEnumerable<string>? shardIds = null,
            string? region = null,
            string? authorityLeaseId = null,
            string? expiresAt = null,
            string? signature = null)
        {
            PeerId = RequireNonEmpty(peerId, nameof(peerId));
            VerseId = RequireNonEmpty(verseId, nameof(verseId));
            Endpoints = Clean(endpoints);
            Roles = Clean(roles);
            ShardIds = Clean(shardIds);
            Region = region;
            AuthorityLeaseId = authorityLeaseId;
            ExpiresAt = expiresAt;
            Signature = signature;
        }

        /// <summary>Gets the stable peer id.</summary>
        public string PeerId { get; }
        /// <summary>Gets the Verse id this peer participates in.</summary>
        public string VerseId { get; }
        /// <summary>Gets reachable endpoints.</summary>
        public IReadOnlyList<string> Endpoints { get; }
        /// <summary>Gets advertised roles.</summary>
        public IReadOnlyList<string> Roles { get; }
        /// <summary>Gets shard ids this peer can serve or observe.</summary>
        public IReadOnlyList<string> ShardIds { get; }
        /// <summary>Gets an optional region/locality label.</summary>
        public string? Region { get; }
        /// <summary>Gets the authority lease id, when present.</summary>
        public string? AuthorityLeaseId { get; }
        /// <summary>Gets the expiry timestamp for this card.</summary>
        public string? ExpiresAt { get; }
        /// <summary>Gets an optional signature over the card.</summary>
        public string? Signature { get; }

        /// <summary>
        /// Returns whether the card advertises a role.
        /// </summary>
        public bool HasRole(string role)
        {
            return Roles.Contains(role, StringComparer.Ordinal);
        }

        private static string[] Clean(IEnumerable<string>? values)
        {
            return values?.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray()
                ?? Array.Empty<string>();
        }

        private static string RequireNonEmpty(string value, string paramName)
        {
            return string.IsNullOrWhiteSpace(value)
                ? throw new ArgumentException("Value must be non-empty.", paramName)
                : value;
        }
    }

    /// <summary>
    /// Conversion helpers for CultMesh peer exchange messages.
    /// </summary>
    public static class CultMeshPeerMessages
    {
        /// <summary>
        /// Converts a peer card to its schema-v0 wire shape.
        /// </summary>
        public static CultMeshPeerCardMessage ToMessage(this CultMeshPeerCard card)
        {
            if (card == null) throw new ArgumentNullException(nameof(card));
            return new CultMeshPeerCardMessage
            {
                PeerId = card.PeerId,
                VerseId = card.VerseId,
                Endpoints = card.Endpoints.ToArray(),
                Roles = card.Roles.ToArray(),
                ShardIds = card.ShardIds.ToArray(),
                Region = card.Region,
                AuthorityLeaseId = card.AuthorityLeaseId,
                ExpiresAt = card.ExpiresAt,
                Signature = card.Signature
            };
        }

        /// <summary>
        /// Converts a wire peer card to the local public API shape.
        /// </summary>
        public static CultMeshPeerCard ToPeerCard(this CultMeshPeerCardMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            return new CultMeshPeerCard(
                message.PeerId,
                message.VerseId,
                message.Endpoints,
                message.Roles,
                message.ShardIds,
                message.Region,
                message.AuthorityLeaseId,
                message.ExpiresAt,
                message.Signature);
        }
    }

    /// <summary>
    /// Reactive local catalog for discovered CultMesh peers.
    /// </summary>
    public sealed class CultMeshPeerCatalog : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, CultMeshPeerCard> _peers = new(StringComparer.Ordinal);
        private readonly Subject<CultMeshPeerCard> _updates = new();
        private bool _disposed;

        /// <summary>Gets all known peers.</summary>
        public IReadOnlyList<CultMeshPeerCard> Peers
        {
            get
            {
                lock (_gate)
                {
                    return _peers.Values.OrderBy(peer => peer.PeerId, StringComparer.Ordinal).ToArray();
                }
            }
        }

        /// <summary>Gets a peer card by peer id, if present.</summary>
        public CultMeshPeerCard? Get(string peerId)
        {
            if (string.IsNullOrWhiteSpace(peerId)) throw new ArgumentException("Value must be non-empty.", nameof(peerId));
            lock (_gate)
            {
                ThrowIfDisposed();
                return _peers.TryGetValue(peerId, out var card) ? card : null;
            }
        }

        /// <summary>Watches peer card updates.</summary>
        public Observable<CultMeshPeerCard> Watch()
        {
            ThrowIfDisposed();
            return _updates;
        }

        /// <summary>Adds or replaces a peer card.</summary>
        public void Upsert(CultMeshPeerCard card)
        {
            if (card == null) throw new ArgumentNullException(nameof(card));
            lock (_gate)
            {
                ThrowIfDisposed();
                _peers[card.PeerId] = card;
            }
            try
            {
                _updates.OnNext(card);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>Adds or replaces peer cards from a wire response.</summary>
        public void Upsert(CultMeshPeerExchangeResponseMessage response)
        {
            ThrowIfDisposed();
            if (response == null) throw new ArgumentNullException(nameof(response));
            foreach (var peer in response.Peers)
            {
                Upsert(peer.ToPeerCard());
            }
        }

        /// <summary>Finds peers by Verse and optional role.</summary>
        public IReadOnlyList<CultMeshPeerCard> Find(string verseId, string? role = null)
        {
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("Value must be non-empty.", nameof(verseId));
            lock (_gate)
            {
                ThrowIfDisposed();
                return _peers.Values
                    .Where(peer => string.Equals(peer.VerseId, verseId, StringComparison.Ordinal))
                    .Where(peer => string.IsNullOrWhiteSpace(role) || peer.HasRole(role!))
                    .OrderBy(peer => peer.PeerId, StringComparer.Ordinal)
                    .ToArray();
            }
        }

        /// <summary>Finds peers that advertise a Verse role and are authorized by the supplied lease catalog.</summary>
        [Obsolete("Supply CultMeshAuthorityResolver and an explicit authority epoch. This compatibility path denies unverifiable leases.")]
        public IReadOnlyList<CultMeshPeerCard> FindAuthorized(
            string verseId,
            string role,
            CultMeshAuthorityLeaseCatalog leases,
            string? shardId = null,
            DateTimeOffset? at = null)
        {
            if (leases == null) throw new ArgumentNullException(nameof(leases));
            var resolver = CultMeshAuthorityResolver.CreateDenyByDefault(leases,
                at.HasValue ? new PeerCatalogFixedClock(at.Value) : null);
            return FindAuthorized(verseId, role, resolver, 0, shardId);
        }

        /// <summary>Finds contact candidates accepted by the authority resolver.</summary>
        public IReadOnlyList<CultMeshPeerCard> FindAuthorized(
            string verseId,
            string role,
            CultMeshAuthorityResolver resolver,
            long authorityEpoch,
            string? shardId = null,
            string? resourceScope = null)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("Value must be non-empty.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(role)) throw new ArgumentException("Value must be non-empty.", nameof(role));
            if (resolver == null) throw new ArgumentNullException(nameof(resolver));
            return Find(verseId, role)
                .Where(peer => resolver.Resolve(new CultMeshAuthorityRequest(peer, role, shardId, authorityEpoch, resourceScope)).IsAuthorized)
                .ToArray();
        }

        /// <summary>Returns the first peer that advertises a Verse role and is authorized by the supplied lease catalog.</summary>
        [Obsolete("Supply CultMeshAuthorityResolver and an explicit authority epoch. This compatibility path denies unverifiable leases.")]
        public CultMeshPeerCard? FirstAuthorized(
            string verseId,
            string role,
            CultMeshAuthorityLeaseCatalog leases,
            string? shardId = null,
            DateTimeOffset? at = null)
        {
            return FindAuthorized(verseId, role, leases, shardId, at).FirstOrDefault();
        }

        /// <summary>Returns the first contact candidate accepted by the authority resolver.</summary>
        public CultMeshPeerCard? FirstAuthorized(
            string verseId,
            string role,
            CultMeshAuthorityResolver resolver,
            long authorityEpoch,
            string? shardId = null,
            string? resourceScope = null)
        {
            return FindAuthorized(verseId, role, resolver, authorityEpoch, shardId, resourceScope).FirstOrDefault();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _peers.Clear();
            }

            _updates.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed))
            {
                throw new ObjectDisposedException(nameof(CultMeshPeerCatalog));
            }
        }

        private sealed class PeerCatalogFixedClock : ICultMeshClock
        {
            public PeerCatalogFixedClock(DateTimeOffset utcNow) => UtcNow = utcNow;
            public DateTimeOffset UtcNow { get; }
            public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    /// <summary>
    /// Answers CultMesh peer exchange requests from a local peer catalog.
    /// </summary>
    public sealed class CultMeshPeerExchangeServer : IDisposable
    {
        private const int MaxPeerExchangeLimit = 256;
        private readonly ICultNetSchemaServer _server;
        private readonly CultMeshPeerCatalog _catalog;
        private readonly Func<CultMeshPeerExchangeRequestMessage, ICultNetSchemaServerPeer, Task> _requestHandler;
        private bool _disposed;

        /// <summary>
        /// Creates and attaches a peer exchange bridge.
        /// </summary>
        public CultMeshPeerExchangeServer(ICultNetSchemaServer server, CultMeshPeerCatalog catalog)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _requestHandler = HandleRequestAsync;
            _server.OnCultNet(_requestHandler);
        }

        /// <summary>
        /// Creates a peer exchange response for a request.
        /// </summary>
        public CultMeshPeerExchangeResponseMessage CreateResponse(CultMeshPeerExchangeRequestMessage request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.VerseId))
            {
                throw new ArgumentException("Peer exchange requires a verseId.", nameof(request));
            }

            var known = request.KnownPeerIds == null || request.KnownPeerIds.Length == 0
                ? null
                : new HashSet<string>(request.KnownPeerIds, StringComparer.Ordinal);
            var roles = request.Roles == null || request.Roles.Length == 0
                ? null
                : new HashSet<string>(request.Roles, StringComparer.Ordinal);
            var limit = Math.Max(0, Math.Min(MaxPeerExchangeLimit, request.Limit ?? MaxPeerExchangeLimit));
            var peers = _catalog.Find(request.VerseId)
                .Where(peer => known == null || !known.Contains(peer.PeerId))
                .Where(peer => roles == null || peer.Roles.Any(role => roles.Contains(role)))
                .Take(limit)
                .Select(peer => peer.ToMessage())
                .ToArray();

            return new CultMeshPeerExchangeResponseMessage
            {
                MessageId = string.IsNullOrWhiteSpace(request.MessageId)
                    ? Guid.NewGuid().ToString("N")
                    : request.MessageId,
                Peers = peers
            };
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _server.RemoveCultNetMessageListener<CultMeshPeerExchangeRequestMessage>(_requestHandler);
        }

        private Task HandleRequestAsync(CultMeshPeerExchangeRequestMessage request, ICultNetSchemaServerPeer peer)
        {
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.VerseId))
                {
                    SendError(peer, CultNetErrorMessage.ForMessageInvalid("verseId", "Peer exchange requires a verseId."), request?.MessageId);
                    return Task.CompletedTask;
                }

                peer.SendCultNet(CreateResponse(request));
            }
            catch (Exception error)
            {
                SendError(peer, CultNetErrorMessage.ForMessageInvalid("request", error.Message), request?.MessageId);
            }

            return Task.CompletedTask;
        }

        private static void SendError(ICultNetSchemaServerPeer peer, CultNetErrorMessage error, string? messageId)
        {
            if (!string.IsNullOrWhiteSpace(messageId))
            {
                peer.SendCultNet(CultNetErrorV1Message.From(error, messageId));
            }
            else
            {
                peer.SendCultNet(error);
            }
        }
    }

    /// <summary>
    /// Options for schema-v0 CultMesh peer exchange clients.
    /// </summary>
    public sealed class CultMeshPeerExchangeClientOptions
    {
        /// <summary>
        /// Gets or sets client security options used to connect to peer exchange endpoints.
        /// </summary>
        public ClientSecurityOptions? Security { get; set; }

        /// <summary>
        /// Gets or sets how long to wait for a connection before failing.
        /// </summary>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Gets or sets how long to wait for a peer exchange response before failing.
        /// </summary>
        public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Gets or sets a callback used to customize each ephemeral exchange client.
        /// </summary>
        public Action<Client>? ConfigureClient { get; set; }

        /// <summary>
        /// Gets or sets the schema-v0 client factory.
        /// Defaults to endpoint selection: rudp:// uses RUDP and cultnet:// uses LiteNetLib.
        /// </summary>
        public Func<ICultNetSchemaClient>? CreateClient { get; set; }

        /// <summary>Gets or sets the shared CultMesh session owner.</summary>
        public CultMeshSessionManager? Sessions { get; set; }

        /// <summary>Gets or sets the clock used by managed response deadlines.</summary>
        public ICultMeshClock Clock { get; set; } = CultMeshSystemClock.Instance;
    }

    /// <summary>
    /// Fetches peer cards from CultMesh peers.
    /// </summary>
    public sealed class CultMeshPeerExchangeClient
    {
        private readonly CultMeshPeerExchangeClientOptions _options;

        /// <summary>
        /// Creates a peer exchange client.
        /// </summary>
        public CultMeshPeerExchangeClient(CultMeshPeerExchangeClientOptions? options = null)
        {
            _options = options ?? new CultMeshPeerExchangeClientOptions();
        }

        /// <summary>
        /// Fetches peer cards from one endpoint.
        /// </summary>
        public async Task<CultMeshPeerExchangeResponseMessage> FetchAsync(
            string endpoint,
            CultMeshPeerExchangeRequestMessage request)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) throw new ArgumentException("Value must be non-empty.", nameof(endpoint));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.VerseId)) throw new ArgumentException("Peer exchange requires a verseId.", nameof(request));

            var (host, port) = CultNetSchemaWriteForwarder.ParseEndpoint(endpoint);
            var messageId = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<CultMeshPeerExchangeResponseMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var client = CreateClient(endpoint);
            client.OnCultNet<CultMeshPeerExchangeResponseMessage>(response =>
            {
                if (string.Equals(response.MessageId, messageId, StringComparison.Ordinal))
                {
                    completion.TrySetResult(response);
                }
            });
            client.OnCultNet<CultNetErrorV1Message>(error =>
            {
                if (string.IsNullOrWhiteSpace(error.MessageId) ||
                    string.Equals(error.MessageId, messageId, StringComparison.Ordinal))
                {
                    completion.TrySetException(new InvalidOperationException(error.Error));
                }
            });
            client.OnCultNet<CultNetErrorMessage>(error =>
                completion.TrySetException(new InvalidOperationException(error.Error)));

            client.Connect(host, port);
            await WaitForConnectionAsync(client, endpoint).ConfigureAwait(false);
            client.SendCultNet(new CultMeshPeerExchangeRequestMessage
            {
                MessageId = messageId,
                VerseId = request.VerseId,
                Roles = request.Roles,
                KnownPeerIds = request.KnownPeerIds,
                Limit = request.Limit
            });

            return await WaitForResponseAsync(completion.Task, endpoint).ConfigureAwait(false);
        }

        /// <summary>Fetches peer cards through the shared session owner.</summary>
        public async Task<CultMeshPeerExchangeResponseMessage> FetchAsync(
            CultMeshSessionTarget target,
            CultMeshPeerExchangeRequestMessage request,
            CancellationToken cancellationToken = default)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.VerseId)) throw new ArgumentException("Peer exchange requires a verseId.", nameof(request));
            if (!string.Equals(request.VerseId, target.VerseId, StringComparison.Ordinal))
                throw new ArgumentException("Peer exchange request Verse must match its session target.", nameof(request));
            var sessions = _options.Sessions ?? throw new InvalidOperationException("Managed peer exchange requires a CultMeshSessionManager.");
            var session = await sessions.ConnectAsync(target, CultMeshProtocols.PeerExchange, cancellationToken).ConfigureAwait(false);
            var messageId = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<CultMeshPeerExchangeResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var responseSubscription = session.OnCultNet<CultMeshPeerExchangeResponseMessage>(response =>
            {
                if (string.Equals(response.MessageId, messageId, StringComparison.Ordinal)) completion.TrySetResult(response);
            });
            using var errorV1Subscription = session.OnCultNet<CultNetErrorV1Message>(error =>
            {
                if (string.IsNullOrWhiteSpace(error.MessageId) ||
                    string.Equals(error.MessageId, messageId, StringComparison.Ordinal))
                {
                    completion.TrySetException(new InvalidOperationException(error.Error));
                }
            });
            using var errorSubscription = session.OnCultNet<CultNetErrorMessage>(error =>
                completion.TrySetException(new InvalidOperationException(error.Error)));
            session.SendCultNet(new CultMeshPeerExchangeRequestMessage
            {
                MessageId = messageId,
                VerseId = request.VerseId,
                Roles = request.Roles,
                KnownPeerIds = request.KnownPeerIds,
                Limit = request.Limit
            });
            return await WaitForManagedResponseAsync(completion.Task, target, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Fetches peer cards from endpoints and upserts every response into a local peer catalog.
        /// </summary>
        public async Task<int> DiscoverAsync(
            CultMeshPeerCatalog catalog,
            IEnumerable<string> endpoints,
            string verseId,
            IEnumerable<string>? roles = null,
            int? limit = null)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (endpoints == null) throw new ArgumentNullException(nameof(endpoints));
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("Value must be non-empty.", nameof(verseId));

            var count = 0;
            var succeeded = false;
            var errors = new List<Exception>();
            foreach (var endpoint in endpoints.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal))
            {
                try
                {
                    var response = await FetchAsync(endpoint, new CultMeshPeerExchangeRequestMessage
                    {
                        VerseId = verseId,
                        Roles = roles?.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray(),
                        KnownPeerIds = catalog.Find(verseId).Select(peer => peer.PeerId).ToArray(),
                        Limit = limit
                    }).ConfigureAwait(false);
                    catalog.Upsert(response);
                    count += response.Peers.Length;
                    succeeded = true;
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }
            }

            if (!succeeded && errors.Count > 0)
            {
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                throw new AggregateException("All peer exchange discovery endpoints failed.", errors);
            }

            return count;
        }

        private ICultNetSchemaClient CreateClient(string endpoint)
        {
            return _options.CreateClient?.Invoke()
                   ?? CultNetSchemaClients.CreateForEndpoint(endpoint, _options.Security, _options.ConfigureClient);
        }

        private async Task WaitForConnectionAsync(ICultNetSchemaClient client, string endpoint)
        {
            var deadline = DateTimeOffset.UtcNow + _options.ConnectTimeout;
            while (!client.Connected)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out connecting to peer exchange endpoint {endpoint}.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25)).ConfigureAwait(false);
            }
        }

        private async Task<CultMeshPeerExchangeResponseMessage> WaitForResponseAsync(
            Task<CultMeshPeerExchangeResponseMessage> responseTask,
            string endpoint)
        {
            var timeoutTask = Task.Delay(_options.ResponseTimeout);
            var completed = await Task.WhenAny(responseTask, timeoutTask).ConfigureAwait(false);
            if (completed != responseTask)
            {
                throw new TimeoutException($"Timed out waiting for peer exchange response from {endpoint}.");
            }

            return await responseTask.ConfigureAwait(false);
        }

        private async Task<CultMeshPeerExchangeResponseMessage> WaitForManagedResponseAsync(
            Task<CultMeshPeerExchangeResponseMessage> responseTask,
            CultMeshSessionTarget target,
            CancellationToken cancellationToken)
        {
            var timeout = _options.Clock.DelayAsync(_options.ResponseTimeout, cancellationToken);
            var completed = await Task.WhenAny(responseTask, timeout).ConfigureAwait(false);
            if (completed != responseTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Timed out waiting for peer exchange response from {target}.");
            }
            return await responseTask.ConfigureAwait(false);
        }
    }
}
