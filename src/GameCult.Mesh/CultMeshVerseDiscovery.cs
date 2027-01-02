using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Networking;

namespace GameCult.Mesh
{
    /// <summary>
    /// Conversion helpers for CultMesh Verse wire messages.
    /// </summary>
    public static class CultMeshVerseMessages
    {
        /// <summary>
        /// Converts a local Verse descriptor to its schema-v0 wire shape.
        /// </summary>
        public static CultMeshVerseDescriptorMessage ToMessage(this CultMeshVerseDescriptor verse)
        {
            if (verse == null) throw new ArgumentNullException(nameof(verse));
            return new CultMeshVerseDescriptorMessage
            {
                VerseId = verse.VerseId,
                DisplayName = verse.DisplayName,
                AuthorityModel = verse.AuthorityModel.ToString(),
                Compatibility = new CultMeshVerseCompatibilityMessage
                {
                    TransportVersion = verse.Compatibility.TransportVersion,
                    RulesHash = verse.Compatibility.RulesHash,
                    CompatibleVerseIds = verse.Compatibility.CompatibleVerseIds.ToArray(),
                    RequiredPluginIds = verse.Compatibility.RequiredPluginIds.ToArray(),
                    OptionalPluginIds = verse.Compatibility.OptionalPluginIds.ToArray()
                },
                DiscoveryEndpoints = verse.DiscoveryEndpoints.ToArray(),
                AuthorityRuntimeIds = verse.AuthorityRuntimeIds.ToArray(),
                AuthorityRoutes = verse.AuthorityRoutes.Select(route => new CultMeshAuthorityRouteMessage
                {
                    AuthorityRuntimeId = route.AuthorityRuntimeId,
                    Endpoint = route.Endpoint,
                    ProtocolIds = route.ProtocolIds.ToArray(),
                    Priority = route.Priority,
                    Generation = route.Generation,
                    Certificate = route.Certificate == null ? null : new CultMeshRouteCertificateMessage
                    {
                        ProviderKeyId = route.Certificate.ProviderKey.KeyId,
                        ProviderPublicKeyX = route.Certificate.ProviderKey.X,
                        ProviderPublicKeyY = route.Certificate.ProviderKey.Y,
                        OdinKeyId = route.Certificate.OdinKeyId,
                        IssuedAtUnixMilliseconds = route.Certificate.IssuedAtUnixMilliseconds,
                        ExpiresAtUnixMilliseconds = route.Certificate.ExpiresAtUnixMilliseconds,
                        Signature = route.Certificate.Signature
                    }
                }).ToArray(),
                ParentVerseId = verse.ParentVerseId,
                Description = verse.Description
            };
        }

        /// <summary>
        /// Converts a schema-v0 Verse descriptor to the local public API shape.
        /// </summary>
        public static CultMeshVerseDescriptor ToVerseDescriptor(this CultMeshVerseDescriptorMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            var authorityModel = Enum.TryParse<CultMeshVerseAuthorityModel>(
                message.AuthorityModel,
                ignoreCase: true,
                out var parsed)
                ? parsed
                : CultMeshVerseAuthorityModel.SubscribedOverlay;
            var routes = message.AuthorityRoutes?.Select(route => new CultMeshAuthorityRoute(
                route.AuthorityRuntimeId,
                route.Endpoint,
                route.ProtocolIds,
                route.Priority,
                route.Generation,
                route.Certificate == null ? null : new CultMeshRouteCertificate(
                    new CultMeshEcdsaP256PublicKey(
                        route.Certificate.ProviderKeyId,
                        route.Certificate.ProviderPublicKeyX,
                        route.Certificate.ProviderPublicKeyY),
                    route.Certificate.OdinKeyId,
                    route.Certificate.IssuedAtUnixMilliseconds,
                    route.Certificate.ExpiresAtUnixMilliseconds,
                    route.Certificate.Signature))).ToArray();
            return new CultMeshVerseDescriptor(
                message.VerseId,
                message.DisplayName,
                authorityModel,
                new CultMeshVerseCompatibility(
                    message.Compatibility.TransportVersion,
                    message.Compatibility.RulesHash,
                    message.Compatibility.CompatibleVerseIds,
                    message.Compatibility.RequiredPluginIds,
                    message.Compatibility.OptionalPluginIds),
                routes is { Length: > 0 } ? null : message.DiscoveryEndpoints,
                routes is { Length: > 0 } ? null : message.AuthorityRuntimeIds,
                message.ParentVerseId,
                message.Description,
                routes is { Length: > 0 } ? routes : null);
        }

        /// <summary>Creates the canonical filtered Verse catalog response for any CultNet transport adapter.</summary>
        public static CultMeshVerseCatalogResponseMessage CreateCatalogResponse(
            CultMeshVerseCatalog catalog,
            CultMeshVerseCatalogRequestMessage request)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (request == null) throw new ArgumentNullException(nameof(request));
            var verseIds = request.VerseIds == null || request.VerseIds.Length == 0
                ? null
                : new HashSet<string>(request.VerseIds, StringComparer.Ordinal);
            return new CultMeshVerseCatalogResponseMessage
            {
                MessageId = string.IsNullOrWhiteSpace(request.MessageId)
                    ? Guid.NewGuid().ToString("N")
                    : request.MessageId,
                Verses = catalog.Verses
                    .Where(verse => verseIds == null || verseIds.Contains(verse.VerseId))
                    .Where(verse => string.IsNullOrWhiteSpace(request.TransportVersion) ||
                                    string.Equals(
                                        verse.Compatibility.TransportVersion,
                                        request.TransportVersion,
                                        StringComparison.Ordinal))
                    .Select(verse => verse.ToMessage())
                    .ToArray()
            };
        }
    }

    /// <summary>
    /// Answers CultMesh Verse discovery requests from a local Verse catalog.
    /// </summary>
    public sealed class CultMeshVerseDiscoveryServer : IDisposable
    {
        private readonly ICultNetSchemaServer _server;
        private readonly CultMeshVerseCatalog _catalog;
        private readonly Func<CultMeshVerseCatalogRequestMessage, ICultNetSchemaServerPeer, Task> _requestHandler;
        private bool _disposed;

        /// <summary>
        /// Creates and attaches a Verse discovery bridge.
        /// </summary>
        public CultMeshVerseDiscoveryServer(ICultNetSchemaServer server, CultMeshVerseCatalog catalog)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _requestHandler = HandleRequestAsync;
            _server.OnCultNet(_requestHandler);
        }

        /// <summary>
        /// Creates a Verse catalog response for a request.
        /// </summary>
        public CultMeshVerseCatalogResponseMessage CreateResponse(CultMeshVerseCatalogRequestMessage request)
        {
            return CultMeshVerseMessages.CreateCatalogResponse(_catalog, request);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _server.RemoveCultNetMessageListener<CultMeshVerseCatalogRequestMessage>(_requestHandler);
        }

        private Task HandleRequestAsync(CultMeshVerseCatalogRequestMessage request, ICultNetSchemaServerPeer peer)
        {
            peer.SendCultNet(CreateResponse(request));
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Options for schema-v0 CultMesh Verse discovery clients.
    /// </summary>
    public sealed class CultMeshVerseDiscoveryClientOptions
    {
        /// <summary>
        /// Gets or sets client security options used to connect to discovery endpoints.
        /// </summary>
        public ClientSecurityOptions? Security { get; set; }

        /// <summary>
        /// Gets or sets how long to wait for a connection before failing.
        /// </summary>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Gets or sets how long to wait for a discovery response before failing.
        /// </summary>
        public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Gets or sets a callback used to customize each ephemeral discovery client.
        /// </summary>
        public Action<Client>? ConfigureClient { get; set; }

        /// <summary>
        /// Gets or sets the schema-v0 client factory.
        /// Defaults to endpoint selection: rudp:// uses RUDP and cultnet:// uses LiteNetLib.
        /// </summary>
        public Func<ICultNetSchemaClient>? CreateClient { get; set; }

        /// <summary>
        /// Gets or sets an endpoint-aware client factory for external transport packages.
        /// When present, this owns discovery transport selection for each exact Odin route.
        /// </summary>
        public Func<string, ICultNetSchemaClient>? CreateClientForEndpoint { get; set; }

        /// <summary>Gets or sets the clock that owns discovery deadlines.</summary>
        public ICultMeshClock Clock { get; set; } = CultMeshSystemClock.Instance;

        /// <summary>Gets or sets the bounded operational diagnostic sink.</summary>
        public ICultMeshDiagnosticSink Diagnostics { get; set; } = CultMeshNullDiagnosticSink.Instance;

        /// <summary>Gets or sets the identity of this bootstrap lookup source.</summary>
        public string SourceId { get; set; } = "configured-bootstrap";

        /// <summary>Gets or sets the CultMesh transport contract requested from rendezvous.</summary>
        public string TransportVersion { get; set; } = "cultmesh.v0";

        /// <summary>Gets or sets how long a successful compatibility observation remains fresh.</summary>
        public TimeSpan ObservationTtl { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>Gets or sets the persistent last-known-good discovery store.</summary>
        public ICultMeshDiscoveryStore? DiscoveryStore { get; set; }
    }

    /// <summary>
    /// Fetches CultMesh Verse catalogs from discovery endpoints.
    /// </summary>
    public sealed class CultMeshVerseDiscoveryClient
    {
        private readonly CultMeshVerseDiscoveryClientOptions _options;
        private long _diagnosticSequence;

        /// <summary>
        /// Creates a Verse discovery client.
        /// </summary>
        public CultMeshVerseDiscoveryClient(CultMeshVerseDiscoveryClientOptions? options = null)
        {
            _options = options ?? new CultMeshVerseDiscoveryClientOptions();
            if (_options.ObservationTtl <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "Discovery observation TTL must be greater than zero.");
        }

        /// <summary>
        /// Fetches a Verse catalog response from one discovery endpoint.
        /// </summary>
        public async Task<CultMeshVerseCatalogResponseMessage> FetchAsync(
            string endpoint,
            CultMeshVerseCatalogRequestMessage? request = null)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) throw new ArgumentException("Value must be non-empty.", nameof(endpoint));
            var messageId = Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<CultMeshVerseCatalogResponseMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using var client = CreateClient(endpoint);
            client.OnCultNet<CultMeshVerseCatalogResponseMessage>(response =>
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

            Emit(CultMeshDiagnosticKind.ConnectionAttempt, messageId, endpoint, "connecting");
            try
            {
                if (client is ICultNetUriSchemaClient uriClient)
                    await uriClient.ConnectAsync(new Uri(endpoint)).ConfigureAwait(false);
                else
                {
                    var (host, port) = CultNetSchemaWriteForwarder.ParseEndpoint(endpoint);
                    client.Connect(host, port);
                }
                var backgroundFailure = (client as ICultNetSchemaClientHealth)?.BackgroundFailure;
                await WaitForConnectionAsync(client, endpoint, backgroundFailure).ConfigureAwait(false);
                client.SendCultNet(new CultMeshVerseCatalogRequestMessage
                {
                    MessageId = messageId,
                    TransportVersion = request?.TransportVersion,
                    VerseIds = request?.VerseIds
                });

                var response = await WaitForResponseAsync(completion.Task, endpoint, backgroundFailure).ConfigureAwait(false);
                Emit(
                    CultMeshDiagnosticKind.DiscoveryObservation,
                    messageId,
                    endpoint,
                    "fresh",
                    schemaVersion: response.SchemaVersion);
                return response;
            }
            catch (Exception error) when (!(error is OperationCanceledException))
            {
                Emit(
                    CultMeshDiagnosticKind.CandidateRejected,
                    messageId,
                    endpoint,
                    "unavailable",
                    ReasonCode(error));
                throw;
            }
        }

        /// <summary>
        /// Fetches Verse catalogs from endpoints and upserts every response into a local catalog.
        /// </summary>
        public async Task<int> DiscoverAsync(
            CultMeshVerseCatalog catalog,
            IEnumerable<string> endpoints,
            string? transportVersion = null)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (endpoints == null) throw new ArgumentNullException(nameof(endpoints));

            var eligible = endpoints.Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            if (eligible.Length == 0) return 0;
            var identity = "compatibility:" + (transportVersion ?? "any") + ":" + string.Join("|", eligible);
            using var service = new CultMeshDiscoveryService(
                eligible.Select(endpoint => new CompatibilityLookupSource(this, endpoint, transportVersion)),
                new CultMeshDiscoveryServiceOptions
                {
                    Clock = _options.Clock,
                    Diagnostics = _options.Diagnostics,
                    Store = _options.DiscoveryStore
                });
            var state = await service.ResolveAsync(new CultMeshDiscoveryQuery(identity)).ConfigureAwait(false);
            foreach (var candidate in state.Candidates)
            {
                catalog.Upsert(candidate.Descriptor);
            }

            return state.Candidates.Count;
        }

        private ICultNetSchemaClient CreateClient(string endpoint)
        {
            return _options.CreateClientForEndpoint?.Invoke(endpoint)
                   ?? _options.CreateClient?.Invoke()
                   ?? CultNetSchemaClients.CreateForEndpoint(endpoint, _options.Security, _options.ConfigureClient);
        }

        private async Task WaitForConnectionAsync(
            ICultNetSchemaClient client,
            string endpoint,
            Task<Exception>? backgroundFailure)
        {
            var deadline = _options.Clock.UtcNow + _options.ConnectTimeout;
            while (!client.Connected)
            {
                if (backgroundFailure?.IsCompleted == true)
                {
                    var error = await backgroundFailure.ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"Verse discovery client failed while connecting to {endpoint}.",
                        error);
                }
                if (_options.Clock.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out connecting to Verse discovery endpoint {endpoint}.");
                }

                await _options.Clock.DelayAsync(TimeSpan.FromMilliseconds(25)).ConfigureAwait(false);
            }
        }

        private async Task<CultMeshVerseCatalogResponseMessage> WaitForResponseAsync(
            Task<CultMeshVerseCatalogResponseMessage> responseTask,
            string endpoint,
            Task<Exception>? backgroundFailure)
        {
            var timeoutTask = _options.Clock.DelayAsync(_options.ResponseTimeout);
            var completed = backgroundFailure == null
                ? await Task.WhenAny(responseTask, timeoutTask).ConfigureAwait(false)
                : await Task.WhenAny(responseTask, timeoutTask, backgroundFailure).ConfigureAwait(false);
            if (completed == backgroundFailure)
            {
                var error = await backgroundFailure.ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Verse discovery client failed while waiting for a response from {endpoint}.",
                    error);
            }
            if (completed != responseTask)
            {
                throw new TimeoutException($"Timed out waiting for Verse discovery response from {endpoint}.");
            }

            return await responseTask.ConfigureAwait(false);
        }

        private void Emit(
            CultMeshDiagnosticKind kind,
            string operationId,
            string endpoint,
            string state,
            string reasonCode = "",
            string schemaVersion = "")
        {
            _options.Diagnostics.Emit(new CultMeshDiagnosticEvent(
                Interlocked.Increment(ref _diagnosticSequence),
                _options.Clock.UtcNow,
                CultMeshReliabilityOrgan.Discovery,
                kind,
                operationId,
                endpoint,
                state,
                reasonCode,
                _options.SourceId,
                endpoint,
                schemaVersion));
        }

        private static string ReasonCode(Exception error)
        {
            if (error is TimeoutException) return "timeout";
            if (error is InvalidOperationException) return "transport_failure";
            return "lookup_failure";
        }

        private sealed class CompatibilityLookupSource : ICultMeshLookupSource
        {
            private readonly CultMeshVerseDiscoveryClient _owner;
            private readonly string _endpoint;
            private readonly string? _transportVersion;

            public CompatibilityLookupSource(CultMeshVerseDiscoveryClient owner, string endpoint, string? transportVersion)
            {
                _owner = owner;
                _endpoint = endpoint;
                _transportVersion = transportVersion;
            }

            public string SourceId => _endpoint;

            public async Task<IReadOnlyList<CultMeshDiscoveryObservation>> LookupAsync(
                CultMeshDiscoveryQuery query,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = await _owner.FetchAsync(
                    _endpoint,
                    new CultMeshVerseCatalogRequestMessage { TransportVersion = _transportVersion }).ConfigureAwait(false);
                var observedAt = _owner._options.Clock.UtcNow;
                return response.Verses.Select(message => new CultMeshDiscoveryObservation(
                    message.ToVerseDescriptor(),
                    SourceId,
                    observedAt,
                    observedAt + _owner._options.ObservationTtl,
                    CultMeshDiscoveryTrust.Unsigned,
                    response.SchemaVersion)).ToArray();
            }
        }
    }
}
