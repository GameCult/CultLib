using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GameCult.Networking.Quic;

namespace GameCult.Mesh
{
    /// <summary>Configures identity-bound CultMesh QUIC client connections over <c>GameCult.Networking.Quic</c>.</summary>
    public sealed class CultMeshQuicRealtimeConnectorOptions
    {
        /// <summary>Application protocol negotiated during the TLS 1.3 handshake.</summary>
        public string ApplicationProtocol { get; set; } = CultMeshRealtimeWireProtocol.ApplicationProtocolName;

        /// <summary>Maximum time permitted for connection establishment.</summary>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Optional client RFC 7250 Ed25519 RPK identity. When omitted, an ephemeral identity is generated per connection.
        /// </summary>
        public QuicRpkIdentity? ClientIdentity { get; set; }

        /// <summary>
        /// Optional explicit RPK trust policy used when the endpoint URI omits <c>?peer-id=</c>.
        /// Absent both <c>?peer-id=</c>, <see cref="TrustPolicy"/>, and <see cref="ValidateRemotePeer"/>, connections fail closed.
        /// </summary>
        public QuicTrustPolicy? TrustPolicy { get; set; }

        /// <summary>
        /// Optional provider-aware RPK validator invoked after TLS 1.3 RPK verification.
        /// </summary>
        public Func<CultMeshRuntimeId, QuicPeerId, bool>? ValidateRemotePeer { get; set; }

        /// <summary>
        /// Maximum number of <c>(channelId, bodyId)</c> generations retained for LatestOnly deduplication per connection.
        /// </summary>
        public int MaxTrackedGenerations { get; set; } = 8192;
    }

    /// <summary>Creates quinn/RPK-backed realtime state connections for .NET and Unity runtimes.</summary>
    public sealed class CultMeshQuicRealtimeTransportConnector : ICultMeshRealtimeTransportConnector
    {
        /// <summary>Discovery scheme owned by this connector.</summary>
        public const string Scheme = "cultmesh-state+quic";

        private readonly CultMeshQuicRealtimeConnectorOptions _options;
        private readonly object _runtimeGate = new();
        private QuicRuntime? _sharedRuntime;
        private int _runtimeRefCount;

        /// <summary>Creates a QUIC connector.</summary>
        public CultMeshQuicRealtimeTransportConnector(CultMeshQuicRealtimeConnectorOptions? options = null)
        {
            _options = options ?? new CultMeshQuicRealtimeConnectorOptions();
            if (_options.HandshakeTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "QUIC handshake timeout must be positive.");
            if (string.IsNullOrWhiteSpace(_options.ApplicationProtocol))
                throw new ArgumentException("QUIC application protocol is required.", nameof(options));
            if (_options.MaxTrackedGenerations <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxTrackedGenerations must be positive.");
        }

        /// <inheritdoc />
        public string ConnectorId => "quinn-quic-realtime";

        /// <inheritdoc />
        public int Priority => 0;

        /// <inheritdoc />
        public bool CanConnect(CultMeshTransportCandidate candidate) =>
            candidate != null &&
            TryParseEndpoint(candidate.Endpoint, out _, out _, out _, out var hasLegacyCertPin, out var hasInvalidPeerId) &&
            !hasLegacyCertPin &&
            !hasInvalidPeerId;

        /// <inheritdoc />
        public async Task<ICultMeshRealtimeTransport> ConnectAsync(
            CultMeshTransportCandidate candidate,
            CultMeshSessionTarget target,
            CancellationToken cancellationToken = default)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            if (target == null) throw new ArgumentNullException(nameof(target));

            if (!TryParseEndpoint(
                candidate.Endpoint,
                out var host,
                out var port,
                out var advertisedPeerId,
                out var hasLegacyCertPin,
                out var hasInvalidPeerId))
            {
                throw new NotSupportedException($"QUIC realtime connector does not support '{candidate.Endpoint}'.");
            }

            if (hasLegacyCertPin)
            {
                throw new NotSupportedException(
                    $"Legacy '?cert-sha256=' certificate pinning is not supported in '{candidate.Endpoint}'; use '?peer-id=<64-hex>' with RFC 7250 RPK.");
            }
            if (hasInvalidPeerId)
            {
                throw new ArgumentException(
                    $"Invalid '?peer-id=' query parameter in '{candidate.Endpoint}'; expected 64 hexadecimal characters.",
                    nameof(candidate));
            }

            QuicTrustPolicy effectiveTrust;
            QuicPeerId? expectedPeerId;
            if (advertisedPeerId.HasValue)
            {
                if (_options.TrustPolicy != null &&
                    _options.TrustPolicy.Mode == QuicTrustMode.AllowList &&
                    !_options.TrustPolicy.AllowedPeers.Contains(advertisedPeerId.Value))
                {
                    throw new IOException(
                        $"Advertised QUIC peer-id '{advertisedPeerId.Value}' is not permitted by configured TrustPolicy.");
                }
                effectiveTrust = QuicTrustPolicy.Pinned(advertisedPeerId.Value);
                expectedPeerId = advertisedPeerId.Value;
            }
            else if (_options.TrustPolicy != null)
            {
                effectiveTrust = _options.TrustPolicy;
                expectedPeerId = null;
            }
            else if (_options.ValidateRemotePeer != null)
            {
                effectiveTrust = QuicTrustPolicy.AllowAnyRpkInsecureOptIn();
                expectedPeerId = null;
            }
            else
            {
                effectiveTrust = QuicTrustPolicy.Default;
                expectedPeerId = null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.HandshakeTimeout);

            IReadOnlyList<IPEndPoint> remoteEndPoints;
            try
            {
                remoteEndPoints = await ResolveRemoteEndPointsAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"CultMesh QUIC DNS resolution for '{candidate.Endpoint}' timed out after {_options.HandshakeTimeout}.");
            }

            var runtimeLease = AcquireRuntimeLease();
            QuicEndpoint? endpoint = null;
            QuicConnection? connection = null;
            try
            {
                try
                {
                    (endpoint, connection) = await ConnectAnyAddressAsync(
                        remoteEndPoints,
                        host,
                        expectedPeerId,
                        effectiveTrust,
                        runtimeLease.Runtime,
                        timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"CultMesh QUIC handshake with '{candidate.Endpoint}' timed out after {_options.HandshakeTimeout}.");
                }

                if (_options.ValidateRemotePeer != null)
                {
                    var runtimeId = CultMeshRuntimeId.Parse(target.AuthorityRuntimeId);
                    if (!_options.ValidateRemotePeer(runtimeId, connection.RemotePeerId))
                    {
                        throw new IOException(
                            $"Remote QUIC peer '{connection.RemotePeerId}' for '{runtimeId.Value}' was rejected by ValidateRemotePeer.");
                    }
                }

                var transport = new CultMeshQuicRealtimeTransport(
                    candidate.Endpoint,
                    connection,
                    endpoint,
                    runtimeLease,
                    observer: null,
                    target: target,
                    routeGeneration: candidate.Generation,
                    maxTrackedGenerations: _options.MaxTrackedGenerations);
                connection = null;
                endpoint = null;
                runtimeLease = null;
                transport.Start();
                return transport;
            }
            finally
            {
                connection?.Dispose();
                endpoint?.Dispose();
                runtimeLease?.Dispose();
            }
        }

        private RuntimeLease AcquireRuntimeLease()
        {
            lock (_runtimeGate)
            {
                if (_runtimeRefCount == 0 || _sharedRuntime == null)
                {
                    _sharedRuntime = new QuicRuntime();
                    _runtimeRefCount = 0;
                }
                _runtimeRefCount++;
                return new RuntimeLease(this, _sharedRuntime);
            }
        }

        private void ReleaseRuntimeLease(QuicRuntime runtime)
        {
            QuicRuntime? toDispose = null;
            lock (_runtimeGate)
            {
                if (_runtimeRefCount > 0)
                {
                    _runtimeRefCount--;
                }
                if (_runtimeRefCount == 0 && ReferenceEquals(_sharedRuntime, runtime))
                {
                    toDispose = _sharedRuntime;
                    _sharedRuntime = null;
                }
            }
            toDispose?.Dispose();
        }

        private async Task<(QuicEndpoint Endpoint, QuicConnection Connection)> ConnectAnyAddressAsync(
            IReadOnlyList<IPEndPoint> remoteEndPoints,
            string serverName,
            QuicPeerId? expectedPeerId,
            QuicTrustPolicy effectiveTrust,
            QuicRuntime runtime,
            CancellationToken cancellationToken)
        {
            if (remoteEndPoints.Count == 1)
            {
                return await ConnectSingleAsync(
                    remoteEndPoints[0],
                    serverName,
                    expectedPeerId,
                    effectiveTrust,
                    runtime,
                    cancellationToken).ConfigureAwait(false);
            }

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var inFlight = new List<Task<(QuicEndpoint Endpoint, QuicConnection Connection)>>(remoteEndPoints.Count);
            var nextIndex = 0;
            Exception? lastError = null;
            (QuicEndpoint Endpoint, QuicConnection Connection)? winner = null;

            inFlight.Add(ConnectSingleAsync(
                remoteEndPoints[nextIndex++],
                serverName,
                expectedPeerId,
                effectiveTrust,
                runtime,
                attemptCts.Token));

            try
            {
                while (inFlight.Count > 0)
                {
                    Task completed;
                    if (nextIndex < remoteEndPoints.Count && !attemptCts.IsCancellationRequested)
                    {
                        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCts.Token);
                        var delayTask = Task.Delay(TimeSpan.FromMilliseconds(200), delayCts.Token);
                        var waitList = new Task[inFlight.Count + 1];
                        for (var i = 0; i < inFlight.Count; i++) waitList[i] = inFlight[i];
                        waitList[inFlight.Count] = delayTask;
                        completed = await Task.WhenAny(waitList).ConfigureAwait(false);
                        if (completed == delayTask)
                        {
                            if (!attemptCts.IsCancellationRequested)
                            {
                                inFlight.Add(ConnectSingleAsync(
                                    remoteEndPoints[nextIndex++],
                                    serverName,
                                    expectedPeerId,
                                    effectiveTrust,
                                    runtime,
                                    attemptCts.Token));
                            }
                            continue;
                        }
                        delayCts.Cancel();
                        try { await delayTask.ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                    }
                    else
                    {
                        completed = await Task.WhenAny(inFlight).ConfigureAwait(false);
                    }

                    var attemptTask = (Task<(QuicEndpoint Endpoint, QuicConnection Connection)>)completed;
                    inFlight.Remove(attemptTask);

                    try
                    {
                        winner = await attemptTask.ConfigureAwait(false);
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        lastError ??= new OperationCanceledException(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        if (ex is IOException || lastError == null)
                        {
                            lastError = ex;
                        }
                        if (nextIndex < remoteEndPoints.Count && !attemptCts.IsCancellationRequested)
                        {
                            inFlight.Add(ConnectSingleAsync(
                                remoteEndPoints[nextIndex++],
                                serverName,
                                expectedPeerId,
                                effectiveTrust,
                                runtime,
                                attemptCts.Token));
                        }
                    }
                }
            }
            finally
            {
                attemptCts.Cancel();
                foreach (var remaining in inFlight)
                {
                    try
                    {
                        var (extraEndpoint, extraConnection) = await remaining.ConfigureAwait(false);
                        extraConnection.Dispose();
                        extraEndpoint.Dispose();
                    }
                    catch
                    {
                        // Losing attempt failures/cancellations are expected and observed here.
                    }
                }
            }

            if (winner.HasValue)
            {
                return winner.Value;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (lastError != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastError).Throw();
            }

            throw new SocketException((int)SocketError.HostNotFound);
        }

        private async Task<(QuicEndpoint Endpoint, QuicConnection Connection)> ConnectSingleAsync(
            IPEndPoint remoteEndPoint,
            string serverName,
            QuicPeerId? expectedPeerId,
            QuicTrustPolicy effectiveTrust,
            QuicRuntime runtime,
            CancellationToken cancellationToken)
        {
            QuicEndpoint? endpoint = null;
            QuicConnection? connection = null;
            try
            {
                var bindAddress = remoteEndPoint.AddressFamily == AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Any
                    : IPAddress.Any;
                var ephemeralIdentity = _options.ClientIdentity == null ? QuicRpkIdentity.Generate() : null;
                try
                {
                    endpoint = QuicEndpoint.BindClient(
                        runtime,
                        new IPEndPoint(bindAddress, 0),
                        _options.ClientIdentity ?? ephemeralIdentity!,
                        effectiveTrust,
                        _options.ApplicationProtocol);
                }
                finally
                {
                    ephemeralIdentity?.Dispose();
                }

                connection = await endpoint.ConnectAsync(
                    remoteEndPoint,
                    expectedPeerId,
                    serverName,
                    cancellationToken).ConfigureAwait(false);

                var result = (endpoint, connection);
                endpoint = null;
                connection = null;
                return result;
            }
            finally
            {
                connection?.Dispose();
                endpoint?.Dispose();
            }
        }

        private static async Task<IReadOnlyList<IPEndPoint>> ResolveRemoteEndPointsAsync(
            string host,
            int port,
            CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(host, out var parsed))
            {
                return new[] { new IPEndPoint(parsed, port) };
            }

            cancellationToken.ThrowIfCancellationRequested();
            var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (addresses == null || addresses.Length == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }

            var endpoints = new List<IPEndPoint>(addresses.Length);
            var seen = new HashSet<IPAddress>();
            foreach (var address in addresses)
            {
                if ((address.AddressFamily == AddressFamily.InterNetwork ||
                     address.AddressFamily == AddressFamily.InterNetworkV6) &&
                    seen.Add(address))
                {
                    endpoints.Add(new IPEndPoint(address, port));
                }
            }
            if (endpoints.Count == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }
            return endpoints;
        }

        private static bool TryParseEndpoint(
            string? endpoint,
            out string host,
            out int port,
            out QuicPeerId? advertisedPeerId,
            out bool hasLegacyCertPin,
            out bool hasInvalidPeerId)
        {
            host = string.Empty;
            port = 0;
            advertisedPeerId = null;
            hasLegacyCertPin = false;
            hasInvalidPeerId = false;

            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(uri.DnsSafeHost) ||
                uri.Port <= 0)
            {
                return false;
            }

            host = uri.DnsSafeHost;
            port = uri.Port;

            var certPin = ParseQueryValue(uri.Query, "cert-sha256");
            if (certPin != null)
            {
                hasLegacyCertPin = true;
            }

            var peerIdHex = ParseQueryValue(uri.Query, "peer-id");
            if (peerIdHex != null)
            {
                if (QuicPeerId.TryParse(peerIdHex, out var parsedPeerId))
                {
                    advertisedPeerId = parsedPeerId;
                }
                else
                {
                    hasInvalidPeerId = true;
                }
            }

            return true;
        }

        private static string? ParseQueryValue(string query, string key)
        {
            foreach (var component in query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = component.IndexOf('=');
                var candidateKey = separator < 0 ? component : component.Substring(0, separator);
                if (!string.Equals(Uri.UnescapeDataString(candidateKey), key, StringComparison.OrdinalIgnoreCase))
                    continue;
                return separator < 0 ? string.Empty : Uri.UnescapeDataString(component.Substring(separator + 1));
            }
            return null;
        }

        private sealed class RuntimeLease : IDisposable
        {
            private CultMeshQuicRealtimeTransportConnector? _owner;
            private readonly QuicRuntime _runtime;

            public RuntimeLease(CultMeshQuicRealtimeTransportConnector owner, QuicRuntime runtime)
            {
                _owner = owner;
                _runtime = runtime;
            }

            public QuicRuntime Runtime => _runtime;

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                owner?.ReleaseRuntimeLease(_runtime);
            }
        }
    }

    /// <summary>Configures an RFC 7250 RPK-authenticated CultMesh QUIC realtime listener.</summary>
    public sealed class CultMeshQuicRealtimeServerOptions
    {
        /// <summary>Local endpoint to bind.</summary>
        public IPEndPoint ListenEndPoint { get; set; } = new IPEndPoint(IPAddress.Loopback, 0);

        /// <summary>Server Ed25519 RPK identity used by QUIC TLS 1.3.</summary>
        public QuicRpkIdentity ServerIdentity { get; set; } = null!;

        /// <summary>
        /// Inbound client RPK trust policy. Defaults to fail-closed <see cref="QuicTrustPolicy.Default"/> (empty allowlist) when omitted.
        /// </summary>
        public QuicTrustPolicy? ClientTrust { get; set; }

        /// <summary>Application protocol negotiated during the TLS 1.3 handshake.</summary>
        public string ApplicationProtocol { get; set; } = CultMeshRealtimeWireProtocol.ApplicationProtocolName;

        /// <summary>Maximum time permitted for connection establishment.</summary>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>Maximum number of retained LatestOnly <c>(channelId, bodyId)</c> entries held for late joiners.</summary>
        public int MaxRetainedKeys { get; set; } = 4096;

        /// <summary>Maximum number of <c>(channelId, bodyId)</c> generations tracked per accepted connection.</summary>
        public int MaxTrackedGenerations { get; set; } = 8192;

        /// <summary>Bounded per-client reliable outbound queue capacity used by <see cref="CultMeshQuicRealtimeServer.BroadcastAsync"/>.</summary>
        public int OutboundReliableCapacity { get; set; } = 1024;
    }

    /// <summary>
    /// Accepts <c>GameCult.Networking.Quic</c> realtime sessions. It owns physical connections only;
    /// provider authorization and the meaning of frames remain outside this adapter.
    /// </summary>
    public sealed class CultMeshQuicRealtimeServer : IAsyncDisposable
    {
        private readonly QuicRuntime _runtime;
        private readonly QuicEndpoint _endpoint;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly ConcurrentDictionary<CultMeshQuicRealtimeTransport, byte> _clients = new();
        private readonly CultMeshRealtimeInbox _received = new();
        /// <summary>Guards <see cref="_retainedMap"/> and <see cref="_retainedOrder"/> together with client
        /// registration, so a newly accepted client's seed and a concurrent broadcast's retained update are
        /// totally ordered: a client only ever becomes visible to <see cref="BroadcastAsync"/> already carrying
        /// the newest retained generation, and can never be seeded with a frame older than one it already
        /// received via broadcast.</summary>
        private readonly object _retainedGate = new();
        /// <summary>The newest `latest-only` frame broadcast so far per `(channel, body)` key (bounded LRU),
        /// seeded into every client accepted after that broadcast. Reliable-ordered and unreliable frames are
        /// never retained.</summary>
        private readonly Dictionary<string, LinkedListNode<RetainedEntry>> _retainedMap = new(StringComparer.Ordinal);
        private readonly LinkedList<RetainedEntry> _retainedOrder = new();
        private readonly int _maxRetainedKeys;
        private readonly int _maxTrackedGenerations;
        private readonly int _outboundReliableCapacity;
        private readonly TaskCompletionSource<Exception> _backgroundFailure = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _acceptLoop;
        private int _disposed;

        private CultMeshQuicRealtimeServer(
            QuicRuntime runtime,
            QuicEndpoint endpoint,
            int maxRetainedKeys,
            int maxTrackedGenerations,
            int outboundReliableCapacity)
        {
            _runtime = runtime;
            _endpoint = endpoint;
            _maxRetainedKeys = maxRetainedKeys;
            _maxTrackedGenerations = maxTrackedGenerations;
            _outboundReliableCapacity = outboundReliableCapacity;
            _acceptLoop = AcceptLoopAsync(_shutdown.Token);
        }

        /// <summary>Bound listener endpoint.</summary>
        public IPEndPoint LocalEndPoint => _endpoint.LocalEndPoint;

        /// <summary>Server Ed25519 RPK <see cref="QuicPeerId"/> advertised in <c>?peer-id=</c>.</summary>
        public QuicPeerId LocalPeerId => _endpoint.LocalPeerId;

        /// <summary>Application protocol configured on this server.</summary>
        public string ApplicationProtocol => _endpoint.ApplicationProtocol;

        /// <summary>Number of active physical client connections.</summary>
        public int ConnectionCount => _clients.Count;

        /// <summary>Number of retained LatestOnly entries currently cached for late joiners.</summary>
        internal int RetainedCount
        {
            get
            {
                lock (_retainedGate)
                {
                    return _retainedMap.Count;
                }
            }
        }

        /// <summary>Number of inbound ReliableOrdered frames rejected due to server inbox capacity.</summary>
        public long DroppedReliableCount => _received.DroppedReliableCount;

        /// <summary>Number of inbound Unreliable frames dropped due to server inbox capacity.</summary>
        public long DroppedUnreliableCount => _received.DroppedUnreliableCount;

        internal int TotalBufferedClientInboxItems => _clients.Keys.Sum(client => client.ReceivedInbox.BufferedCount);

        /// <summary>Completes if the listener's background accept loop fails.</summary>
        public Task<Exception> BackgroundFailure => _backgroundFailure.Task;

        /// <summary>Creates and starts an RFC 7250 RPK QUIC listener.</summary>
        public static Task<CultMeshQuicRealtimeServer> ListenAsync(
            CultMeshQuicRealtimeServerOptions options,
            CancellationToken cancellationToken = default)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.ListenEndPoint == null)
                throw new ArgumentException("A QUIC listen endpoint is required.", nameof(options));
            if (options.ServerIdentity == null)
                throw new ArgumentException("A QUIC server RPK identity is required.", nameof(options));
            if (options.HandshakeTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "QUIC handshake timeout must be positive.");
            if (string.IsNullOrWhiteSpace(options.ApplicationProtocol))
                throw new ArgumentException("QUIC application protocol is required.", nameof(options));
            if (options.MaxRetainedKeys <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxRetainedKeys must be positive.");
            if (options.MaxTrackedGenerations <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "MaxTrackedGenerations must be positive.");
            if (options.OutboundReliableCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "OutboundReliableCapacity must be positive.");

            cancellationToken.ThrowIfCancellationRequested();

            var runtime = new QuicRuntime();
            try
            {
                var trust = options.ClientTrust ?? QuicTrustPolicy.Default;
                var endpoint = QuicEndpoint.BindServer(
                    runtime,
                    options.ListenEndPoint,
                    options.ServerIdentity,
                    trust,
                    options.ApplicationProtocol);
                return Task.FromResult(new CultMeshQuicRealtimeServer(
                    runtime,
                    endpoint,
                    options.MaxRetainedKeys,
                    options.MaxTrackedGenerations,
                    options.OutboundReliableCapacity));
            }
            catch
            {
                runtime.Dispose();
                throw;
            }
        }

        /// <summary>Removes any retained LatestOnly frame for the specified channel and body.</summary>
        public bool RemoveRetained(string channelId, string bodyId)
        {
            if (string.IsNullOrWhiteSpace(channelId))
                throw new ArgumentException("Realtime channel identity is required.", nameof(channelId));
            if (string.IsNullOrWhiteSpace(bodyId))
                throw new ArgumentException("Realtime body identity is required.", nameof(bodyId));

            var key = BuildChannelBodyKey(channelId, bodyId);
            lock (_retainedGate)
            {
                if (!_retainedMap.TryGetValue(key, out var node))
                    return false;
                _retainedOrder.Remove(node);
                _retainedMap.Remove(key);
                return true;
            }
        }

        /// <summary>
        /// Clears retained LatestOnly frames and resets generation tracking across active connections so
        /// a restarted producer starting at epoch 0 is not suppressed by stale high-watermark generations.
        /// </summary>
        public void ResetGenerations()
        {
            lock (_retainedGate)
            {
                _retainedMap.Clear();
                _retainedOrder.Clear();
                _received.ResetGenerations();
                foreach (var client in _clients.Keys)
                {
                    client.ResetGenerations();
                }
            }
        }

        /// <summary>Broadcasts one state frame to the currently connected clients.</summary>
        public Task BroadcastAsync(
            CultMeshRealtimeFrame frame,
            CancellationToken cancellationToken = default)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            frame.Validate();
            cancellationToken.ThrowIfCancellationRequested();

            var encoded = CultMeshRealtimeWireProtocol.EncodeFrame(frame);

            if (frame.Delivery == CultMeshRealtimeDelivery.LatestOnly)
            {
                var key = BuildChannelBodyKey(frame.ChannelId, frame.BodyId);
                var candidate = new CultMeshQuicRealtimeTransport.CultMeshGeneration(frame.ProducerEpoch, frame.Sequence);
                List<CultMeshQuicRealtimeTransport>? deadClients = null;
                lock (_retainedGate)
                {
                    if (_retainedMap.TryGetValue(key, out var node))
                    {
                        var current = node.Value.Frame;
                        if (candidate.CompareTo(new CultMeshQuicRealtimeTransport.CultMeshGeneration(
                                current.ProducerEpoch, current.Sequence)) > 0)
                        {
                            node.Value = new RetainedEntry(key, frame, encoded);
                            _retainedOrder.Remove(node);
                            _retainedOrder.AddLast(node);
                        }
                    }
                    else
                    {
                        while (_retainedMap.Count >= _maxRetainedKeys && _retainedOrder.First != null)
                        {
                            var oldest = _retainedOrder.First;
                            _retainedOrder.RemoveFirst();
                            _retainedMap.Remove(oldest.Value.Key);
                        }

                        var inserted = new LinkedListNode<RetainedEntry>(new RetainedEntry(key, frame, encoded));
                        _retainedOrder.AddLast(inserted);
                        _retainedMap[key] = inserted;
                    }

                    foreach (var client in _clients.Keys)
                    {
                        if (client.TryPublishLatest(frame, encoded)) continue;
                        if (_clients.TryRemove(client, out _))
                        {
                            (deadClients ??= new List<CultMeshQuicRealtimeTransport>()).Add(client);
                        }
                    }
                }

                if (deadClients != null)
                {
                    DisposeDeadClientsAsync(deadClients);
                }

                return Task.CompletedTask;
            }

            if (frame.Delivery == CultMeshRealtimeDelivery.Unreliable)
            {
                ArgumentOutOfRangeException? sizeError = null;
                List<CultMeshQuicRealtimeTransport>? deadClients = null;
                foreach (var client in _clients.Keys)
                {
                    try
                    {
                        client.SendEncodedUnreliable(encoded);
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        sizeError ??= ex;
                    }
                    catch
                    {
                        if (_clients.TryRemove(client, out _))
                        {
                            (deadClients ??= new List<CultMeshQuicRealtimeTransport>()).Add(client);
                        }
                    }
                }

                if (deadClients != null)
                {
                    DisposeDeadClientsAsync(deadClients);
                }

                if (sizeError != null)
                {
                    throw sizeError;
                }

                return Task.CompletedTask;
            }

            List<CultMeshQuicRealtimeTransport>? deadReliableClients = null;
            foreach (var client in _clients.Keys)
            {
                if (client.TryPublishReliable(encoded)) continue;
                if (_clients.TryRemove(client, out _))
                {
                    (deadReliableClients ??= new List<CultMeshQuicRealtimeTransport>()).Add(client);
                }
            }

            if (deadReliableClients != null)
            {
                DisposeDeadClientsAsync(deadReliableClients);
            }

            return Task.CompletedTask;
        }

        private static void DisposeDeadClientsAsync(List<CultMeshQuicRealtimeTransport> deadClients)
        {
            _ = Task.Run(() =>
            {
                foreach (var dead in deadClients)
                {
                    try
                    {
                        dead.Dispose();
                    }
                    catch
                    {
                    }
                }
            });
        }

        internal static string BuildChannelBodyKey(string channelId, string bodyId) =>
            channelId.Length.ToString(CultureInfo.InvariantCulture) + ":" + channelId + "\u001f" + bodyId;

        private readonly struct RetainedEntry
        {
            public readonly string Key;
            public readonly CultMeshRealtimeFrame Frame;
            public readonly byte[] Encoded;

            public RetainedEntry(string key, CultMeshRealtimeFrame frame, byte[] encoded)
            {
                Key = key;
                Frame = frame;
                Encoded = encoded;
            }
        }

        /// <summary>Receives the next client-originated state frame.</summary>
        public Task<CultMeshRealtimeFrame> ReceiveAsync(CancellationToken cancellationToken = default) =>
            _received.ReceiveAsync(cancellationToken);

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _shutdown.Cancel();
            _endpoint.Dispose();
            _received.Complete();
            try { await _acceptLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            var clients = _clients.Keys.ToArray();
            _clients.Clear();
            foreach (var client in clients) client.Dispose();
            if (clients.Length > 0)
            {
                try { await Task.WhenAll(clients.Select(static c => c.Completion)).ConfigureAwait(false); }
                catch { }
            }

            _runtime.Dispose();
            _shutdown.Dispose();
        }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var connection = await _endpoint.AcceptAsync(cancellationToken).ConfigureAwait(false);
                    if (connection == null) break;

                    CultMeshQuicRealtimeTransport? transport = null;
                    transport = new CultMeshQuicRealtimeTransport(
                        $"cultmesh-state+quic://{connection.RemotePeerId.ToHex()}",
                        connection,
                        ownedEndpoint: null,
                        runtimeLease: null,
                        observer: frame =>
                        {
                            var activeClients = Math.Max(2, _clients.Count);
                            var perPeerCap = Math.Min(256, Math.Max(16, _received.ReliableCapacity / activeClients));
                            return _received.Publish(frame, peerKey: transport, maxReliablePerPeer: perPeerCap);
                        },
                        maxTrackedGenerations: _maxTrackedGenerations,
                        outboundReliableCapacity: _outboundReliableCapacity);
                    var registered = false;
                    lock (_retainedGate)
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            _clients.TryAdd(transport, 0);
                            foreach (var retainedEntry in _retainedOrder)
                                transport.TryPublishLatest(retainedEntry.Frame, retainedEntry.Encoded);
                            registered = true;
                        }
                    }
                    if (!registered)
                    {
                        transport.Dispose();
                        break;
                    }
                    transport.Start();
                    _ = transport.Completion.ContinueWith(
                        completed =>
                        {
                            _ = completed.Exception;
                            _clients.TryRemove(transport, out _);
                            transport.Dispose();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
            catch (Exception error)
            {
                _backgroundFailure.TrySetResult(error);
            }
        }
    }

    internal sealed class CultMeshQuicRealtimeTransport : ICultMeshRealtimeTransport, ICultMeshVerifiedTransport
    {
        private const int DefaultMaxConcurrentStreamReaders = 64;
        private readonly QuicConnection _connection;
        private readonly QuicEndpoint? _ownedEndpoint;
        private readonly IDisposable? _runtimeLease;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly object _lifecycleGate = new();
        private readonly object _generationsGate = new();
        private readonly CultMeshRealtimeInbox _received;
        private readonly Dictionary<string, LinkedListNode<GenerationEntry>> _latestGenerations = new(StringComparer.Ordinal);
        private readonly LinkedList<GenerationEntry> _latestGenerationOrder = new();
        private readonly int _maxTrackedGenerations;
        private readonly int _maxConcurrentStreamReaders;
        private readonly ConcurrentDictionary<int, Task> _streamReaders = new();
        private readonly SemaphoreSlim _reliableSendGate = new(1, 1);
        private readonly CultMeshRealtimeInbox _outbound;
        private readonly Channel<byte[]> _reliableOutboundQueue;
        private readonly Func<CultMeshRealtimeFrame, bool>? _observer;
        private readonly CultMeshSessionTarget? _target;
        private readonly string _routeGeneration;
        private Task _completion = Task.CompletedTask;
        private QuicStream? _reliableOutbound;
        private int _nextReaderId;
        private int _disposed;
        private bool _started;
        private bool _shutdownDisposed;

        internal int ActiveStreamReaderCount => _streamReaders.Count;
        internal CultMeshRealtimeInbox ReceivedInbox => _received;
        internal long DroppedReliableCount => _received.DroppedReliableCount;
        internal long DroppedUnreliableCount => _received.DroppedUnreliableCount;

        public CultMeshQuicRealtimeTransport(
            string endpoint,
            QuicConnection connection,
            QuicEndpoint? ownedEndpoint = null,
            IDisposable? runtimeLease = null,
            Func<CultMeshRealtimeFrame, bool>? observer = null,
            CultMeshSessionTarget? target = null,
            string routeGeneration = "",
            int maxTrackedGenerations = 8192,
            int outboundReliableCapacity = 1024,
            int maxConcurrentStreamReaders = DefaultMaxConcurrentStreamReaders)
        {
            if (maxTrackedGenerations <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxTrackedGenerations));
            if (outboundReliableCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(outboundReliableCapacity));
            if (maxConcurrentStreamReaders <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxConcurrentStreamReaders));

            Endpoint = endpoint;
            _connection = connection;
            _ownedEndpoint = ownedEndpoint;
            _runtimeLease = runtimeLease;
            _observer = observer;
            _target = target;
            _routeGeneration = routeGeneration ?? string.Empty;
            _maxTrackedGenerations = maxTrackedGenerations;
            _maxConcurrentStreamReaders = maxConcurrentStreamReaders;
            _received = new CultMeshRealtimeInbox(latestCapacity: maxTrackedGenerations);
            _outbound = new CultMeshRealtimeInbox(latestCapacity: maxTrackedGenerations);
            _reliableOutboundQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(outboundReliableCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        internal void Start()
        {
            CancellationToken token;
            lock (_lifecycleGate)
            {
                if (_started || Volatile.Read(ref _disposed) != 0 || _shutdownDisposed)
                {
                    return;
                }
                _started = true;
                token = _shutdown.Token;
            }

            var acceptLoop = AcceptStreamsAsync(token);
            var datagramLoop = ReceiveDatagramsAsync(token);
            var outboundLoop = SendPublishedFramesAsync(token);
            var reliableOutboundLoop = SendReliableOutboundFramesAsync(token);
            var completion = Task.WhenAll(acceptLoop, datagramLoop, outboundLoop, reliableOutboundLoop);
            _completion = completion;
            _ = completion.ContinueWith(
                static (completed, state) =>
                {
                    _ = completed.Exception;
                    ((CultMeshQuicRealtimeTransport)state!).DisposeShutdownSource();
                },
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public string TransportId => "quinn-quic-realtime";
        public string Endpoint { get; }
        public QuicPeerId RemotePeerId => _connection.RemotePeerId;
        public Task Completion => _completion;

        public bool IsVerifiedFor(
            string verseId,
            string authorityRuntimeId,
            string protocolId,
            string routeGeneration) =>
            _target != null &&
            string.Equals(_target.VerseId, verseId, StringComparison.Ordinal) &&
            string.Equals(_target.AuthorityRuntimeId, authorityRuntimeId, StringComparison.Ordinal) &&
            string.Equals(CultMeshProtocols.RealtimeState.Value, protocolId, StringComparison.Ordinal) &&
            string.Equals(_routeGeneration, routeGeneration, StringComparison.Ordinal);

        internal void ResetGenerations()
        {
            lock (_generationsGate)
            {
                _latestGenerations.Clear();
                _latestGenerationOrder.Clear();
            }

            _received.ResetGenerations();
            _outbound.ResetGenerations();
        }

        internal bool TryPublishLatest(CultMeshRealtimeFrame frame, byte[]? preEncoded = null)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame.Delivery != CultMeshRealtimeDelivery.LatestOnly)
                return false;
            return _outbound.Publish(frame, preEncoded);
        }

        internal bool TryPublishReliable(byte[] encodedFrame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            return _reliableOutboundQueue.Writer.TryWrite(encodedFrame);
        }

        internal void SendEncodedUnreliable(byte[] encodedFrame)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CultMeshQuicRealtimeTransport));
            var maxDatagramSize = _connection.MaxDatagramSize;
            if (encodedFrame.Length > maxDatagramSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(encodedFrame),
                    $"Unreliable realtime frame ({encodedFrame.Length} bytes) exceeds QUIC MaxDatagramSize ({maxDatagramSize} bytes).");
            }
            _connection.SendDatagram(encodedFrame);
        }

        public Task SendAsync(CultMeshRealtimeFrame frame, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CultMeshQuicRealtimeTransport));
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            cancellationToken.ThrowIfCancellationRequested();

            var payload = CultMeshRealtimeWireProtocol.EncodeFrame(frame);
            if (frame.Delivery == CultMeshRealtimeDelivery.Unreliable)
            {
                var maxDatagramSize = _connection.MaxDatagramSize;
                if (payload.Length > maxDatagramSize)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(frame),
                        $"Unreliable realtime frame ({payload.Length} bytes) exceeds QUIC MaxDatagramSize ({maxDatagramSize} bytes).");
                }
                _connection.SendDatagram(payload);
                return Task.CompletedTask;
            }

            return SendEncodedStreamFrameAsync(frame.Delivery, payload, cancellationToken);
        }

        private async Task SendEncodedStreamFrameAsync(
            CultMeshRealtimeDelivery delivery,
            byte[] payload,
            CancellationToken cancellationToken)
        {
            if (delivery == CultMeshRealtimeDelivery.ReliableOrdered)
            {
                await _reliableSendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        throw new ObjectDisposedException(nameof(CultMeshQuicRealtimeTransport));

                    if (_reliableOutbound == null)
                    {
                        var stream = await _connection.OpenUnidirectionalStreamAsync(cancellationToken).ConfigureAwait(false);
                        var firstPacket = BuildStreamPacket(
                            includeKind: true,
                            CultMeshRealtimeWireProtocol.ReliableStream,
                            payload);
                        await stream.SendAsync(firstPacket, fin: false, cancellationToken).ConfigureAwait(false);
                        _reliableOutbound = stream;
                    }
                    else
                    {
                        var packet = BuildStreamPacket(includeKind: false, 0, payload);
                        await _reliableOutbound.SendAsync(packet, fin: false, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _reliableSendGate.Release();
                }
                return;
            }

            using var latestStream = await _connection.OpenUnidirectionalStreamAsync(cancellationToken).ConfigureAwait(false);
            var latestPacket = BuildStreamPacket(
                includeKind: true,
                CultMeshRealtimeWireProtocol.LatestOnlyStream,
                payload);
            await latestStream.SendAsync(latestPacket, fin: true, cancellationToken).ConfigureAwait(false);
        }

        public Task<CultMeshRealtimeFrame> ReceiveAsync(CancellationToken cancellationToken = default) =>
            _received.ReceiveAsync(cancellationToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _outbound.Complete();
            _reliableOutboundQueue.Writer.TryComplete();
            CancelShutdown();
            _connection.Dispose();
            _reliableSendGate.Wait();
            try
            {
                _reliableOutbound?.Dispose();
                _reliableOutbound = null;
            }
            finally
            {
                _reliableSendGate.Release();
            }
            _ownedEndpoint?.Dispose();
            _received.Complete();
            _runtimeLease?.Dispose();

            bool started;
            lock (_lifecycleGate)
            {
                started = _started;
            }
            if (!started)
            {
                DisposeShutdownSource();
            }
        }

        private void CancelShutdown()
        {
            lock (_lifecycleGate)
            {
                if (_shutdownDisposed || _shutdown.IsCancellationRequested)
                {
                    return;
                }
                _shutdown.Cancel();
            }
        }

        private void DisposeShutdownSource()
        {
            lock (_lifecycleGate)
            {
                if (_shutdownDisposed)
                {
                    return;
                }
                _shutdownDisposed = true;
                _shutdown.Dispose();
            }
        }

        private static byte[] BuildStreamPacket(bool includeKind, byte kind, byte[] payload)
        {
            var prefixBytes = includeKind ? 5 : 4;
            var packet = new byte[checked(prefixBytes + payload.Length)];
            var offset = 0;
            if (includeKind)
            {
                packet[0] = kind;
                offset = 1;
            }
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(offset, 4), payload.Length);
            Buffer.BlockCopy(payload, 0, packet, offset + 4, payload.Length);
            return packet;
        }

        private async Task SendPublishedFramesAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var (frame, preEncoded) = await _outbound.ReceiveOutboundAsync(cancellationToken).ConfigureAwait(false);
                    var payload = preEncoded ?? CultMeshRealtimeWireProtocol.EncodeFrame(frame);
                    await SendEncodedStreamFrameAsync(CultMeshRealtimeDelivery.LatestOnly, payload, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (ChannelClosedException)
            {
            }
            catch (Exception error)
            {
                FaultTransport(error);
            }
        }

        private void FaultTransport(Exception error)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _received.Complete(error);
            }

            try
            {
                _connection.Close(1, "transport faulted");
            }
            catch
            {
            }

            CancelShutdown();
        }

        private async Task SendReliableOutboundFramesAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var payload = await _reliableOutboundQueue.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    await SendEncodedStreamFrameAsync(CultMeshRealtimeDelivery.ReliableOrdered, payload, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (ChannelClosedException)
            {
            }
            catch (Exception error)
            {
                FaultTransport(error);
            }
        }

        private IOException CreateConnectionClosedException() =>
            new IOException($"QUIC connection closed ({_connection.CloseCode ?? 0}): {_connection.CloseReason ?? "closed"}.");

        private async Task AcceptStreamsAsync(CancellationToken cancellationToken)
        {
            Exception? acceptError = null;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var stream = await _connection.AcceptStreamAsync(cancellationToken).ConfigureAwait(false);
                    if (stream == null) break;
                    if (_streamReaders.Count >= _maxConcurrentStreamReaders)
                    {
                        stream.Dispose();
                        acceptError = new IOException(
                            $"QUIC peer exceeded maximum concurrent stream readers ({_maxConcurrentStreamReaders}).");
                        break;
                    }

                    var readerId = Interlocked.Increment(ref _nextReaderId);
                    _streamReaders[readerId] = Task.CompletedTask;
                    var reader = ReadStreamOwnedAsync(readerId, stream, cancellationToken);
                    _streamReaders.TryUpdate(readerId, reader, Task.CompletedTask);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
            catch (IOException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
            catch (Exception error)
            {
                acceptError = error;
            }
            finally
            {
                CancelShutdown();
                try
                {
                    await Task.WhenAll(_streamReaders.Values).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    acceptError ??= error;
                }

                if (acceptError != null)
                {
                    try
                    {
                        _connection.Close(1, "transport faulted");
                    }
                    catch
                    {
                    }
                }

                if (acceptError == null && Volatile.Read(ref _disposed) == 0 && _connection.IsClosed)
                {
                    acceptError = CreateConnectionClosedException();
                }

                _received.Complete(acceptError);
                _outbound.Complete();
                _reliableOutboundQueue.Writer.TryComplete();
            }
        }

        private async Task ReceiveDatagramsAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var payload = await _connection.ReceiveDatagramAsync(cancellationToken).ConfigureAwait(false);
                    var frame = CultMeshRealtimeWireProtocol.DecodeFrame(payload);
                    if (frame.Delivery != CultMeshRealtimeDelivery.Unreliable)
                        throw new InvalidDataException("QUIC datagram carried incompatible delivery semantics.");
                    PublishReceived(frame);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
            catch (IOException) when (Volatile.Read(ref _disposed) != 0)
            {
            }
            catch (Exception error)
            {
                FaultTransport(error);
            }
        }

        private async Task ReadStreamOwnedAsync(
            int readerId,
            QuicStream stream,
            CancellationToken cancellationToken)
        {
            try
            {
                await ReadStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException || Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                FaultTransport(error);
            }
            finally
            {
                _streamReaders.TryRemove(readerId, out _);
            }
        }

        private async Task ReadStreamAsync(QuicStream stream, CancellationToken cancellationToken)
        {
            using (stream)
            {
                try
                {
                    var reader = new QuicByteStreamReader(stream);
                    var kind = await reader.ReadByteAsync(cancellationToken).ConfigureAwait(false);
                    if (kind != CultMeshRealtimeWireProtocol.ReliableStream &&
                        kind != CultMeshRealtimeWireProtocol.LatestOnlyStream)
                        throw new InvalidDataException($"Unknown CultMesh QUIC stream kind {kind}.");

                    do
                    {
                        var payload = await reader.ReadFramedAsync(cancellationToken).ConfigureAwait(false);
                        if (payload == null) break;
                        var frame = CultMeshRealtimeWireProtocol.DecodeFrame(payload);
                        if (kind == CultMeshRealtimeWireProtocol.ReliableStream &&
                            frame.Delivery != CultMeshRealtimeDelivery.ReliableOrdered)
                            throw new InvalidDataException("Reliable QUIC stream carried incompatible delivery semantics.");
                        if (kind == CultMeshRealtimeWireProtocol.LatestOnlyStream &&
                            frame.Delivery != CultMeshRealtimeDelivery.LatestOnly)
                            throw new InvalidDataException("Latest-only QUIC stream carried incompatible delivery semantics.");
                        PublishReceived(frame);
                    }
                    while (kind == CultMeshRealtimeWireProtocol.ReliableStream);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                {
                }
                catch (IOException) when (Volatile.Read(ref _disposed) != 0)
                {
                }
            }
        }

        private void PublishReceived(CultMeshRealtimeFrame frame)
        {
            if (frame.Delivery == CultMeshRealtimeDelivery.LatestOnly)
            {
                var key = CultMeshQuicRealtimeServer.BuildChannelBodyKey(frame.ChannelId, frame.BodyId);
                var generation = new CultMeshGeneration(frame.ProducerEpoch, frame.Sequence);
                lock (_generationsGate)
                {
                    if (_latestGenerations.TryGetValue(key, out var node))
                    {
                        if (generation.CompareTo(node.Value.Generation) <= 0) return;
                        node.Value = new GenerationEntry(key, generation);
                        _latestGenerationOrder.Remove(node);
                        _latestGenerationOrder.AddLast(node);
                    }
                    else
                    {
                        while (_latestGenerations.Count >= _maxTrackedGenerations && _latestGenerationOrder.First != null)
                        {
                            var oldest = _latestGenerationOrder.First;
                            _latestGenerationOrder.RemoveFirst();
                            _latestGenerations.Remove(oldest.Value.Key);
                        }

                        var inserted = new LinkedListNode<GenerationEntry>(new GenerationEntry(key, generation));
                        _latestGenerationOrder.AddLast(inserted);
                        _latestGenerations[key] = inserted;
                    }
                }
            }

            var accepted = _observer != null
                ? _observer(frame)
                : _received.Publish(frame);
            if (!accepted && frame.Delivery == CultMeshRealtimeDelivery.ReliableOrdered)
            {
                throw new IOException("Realtime receive inbox reliable capacity exceeded.");
            }
        }

        private readonly struct GenerationEntry
        {
            public readonly string Key;
            public readonly CultMeshGeneration Generation;

            public GenerationEntry(string key, CultMeshGeneration generation)
            {
                Key = key;
                Generation = generation;
            }
        }

        internal readonly struct CultMeshGeneration : IComparable<CultMeshGeneration>
        {
            public readonly long ProducerEpoch;
            public readonly long Sequence;

            public CultMeshGeneration(long producerEpoch, long sequence)
            {
                ProducerEpoch = producerEpoch;
                Sequence = sequence;
            }

            public int CompareTo(CultMeshGeneration other)
            {
                var epochOrder = ProducerEpoch.CompareTo(other.ProducerEpoch);
                return epochOrder != 0 ? epochOrder : Sequence.CompareTo(other.Sequence);
            }
        }

        private sealed class QuicByteStreamReader
        {
            private readonly QuicStream _stream;
            private byte[]? _current;
            private int _offset;

            public QuicByteStreamReader(QuicStream stream)
            {
                _stream = stream;
            }

            public async Task<byte> ReadByteAsync(CancellationToken cancellationToken)
            {
                var next = await ReadFirstByteOrEofAsync(cancellationToken).ConfigureAwait(false);
                if (next < 0)
                    throw new EndOfStreamException("QUIC stream ended before its stream kind byte arrived.");
                return (byte)next;
            }

            public async Task<byte[]?> ReadFramedAsync(CancellationToken cancellationToken)
            {
                var first = await ReadFirstByteOrEofAsync(cancellationToken).ConfigureAwait(false);
                if (first < 0) return null;

                var header = new byte[4];
                header[0] = (byte)first;
                await ReadExactlyAsync(header, 1, 3, cancellationToken).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > CultMeshRealtimeWireProtocol.MaximumEncodedFrameBytes)
                    throw new InvalidDataException("Realtime QUIC frame length is invalid.");
                var payload = new byte[length];
                await ReadExactlyAsync(payload, 0, length, cancellationToken).ConfigureAwait(false);
                return payload;
            }

            private async Task<int> ReadFirstByteOrEofAsync(CancellationToken cancellationToken)
            {
                if (_current == null || _offset >= _current.Length)
                {
                    _current = await _stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                    _offset = 0;
                    if (_current == null) return -1;
                }
                return _current[_offset++];
            }

            private async Task ReadExactlyAsync(byte[] destination, int offset, int count, CancellationToken cancellationToken)
            {
                var filled = 0;
                while (filled < count)
                {
                    if (_current == null || _offset >= _current.Length)
                    {
                        _current = await _stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                        _offset = 0;
                        if (_current == null)
                            throw new EndOfStreamException("QUIC stream ended before its frame was complete.");
                    }
                    var available = _current.Length - _offset;
                    var toCopy = Math.Min(available, count - filled);
                    Buffer.BlockCopy(_current, _offset, destination, offset + filled, toCopy);
                    _offset += toCopy;
                    filled += toCopy;
                }
            }
        }
    }

    internal sealed class CultMeshRealtimeInbox
    {
        private readonly object _gate = new();
        private readonly Channel<byte> _wakeup = Channel.CreateBounded<byte>(
            new BoundedChannelOptions(1)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
        private readonly Queue<(CultMeshRealtimeFrame Frame, object? PeerKey)> _reliable = new();
        private readonly Dictionary<object, int> _reliableByPeer = new();
        private readonly Queue<CultMeshRealtimeFrame> _unreliable = new();
        private readonly Dictionary<string, LinkedListNode<LatestEntry>> _latestMap = new(StringComparer.Ordinal);
        private readonly LinkedList<LatestEntry> _latestOrder = new();
        private readonly int _reliableCapacity;
        private readonly int _unreliableCapacity;
        private readonly int _latestCapacity;
        private long _droppedReliableCount;
        private long _droppedUnreliableCount;
        private Exception? _completionError;
        private bool _completed;

        public CultMeshRealtimeInbox(
            int reliableCapacity = 1024,
            int unreliableCapacity = 1024,
            int latestCapacity = 4096)
        {
            _reliableCapacity = reliableCapacity > 0 ? reliableCapacity : throw new ArgumentOutOfRangeException(nameof(reliableCapacity));
            _unreliableCapacity = unreliableCapacity > 0 ? unreliableCapacity : throw new ArgumentOutOfRangeException(nameof(unreliableCapacity));
            _latestCapacity = latestCapacity > 0 ? latestCapacity : throw new ArgumentOutOfRangeException(nameof(latestCapacity));
        }

        public int ReliableCapacity => _reliableCapacity;
        public long DroppedReliableCount => Interlocked.Read(ref _droppedReliableCount);
        public long DroppedUnreliableCount => Interlocked.Read(ref _droppedUnreliableCount);
        public int BufferedCount { get { lock (_gate) return _reliable.Count + _unreliable.Count + _latestMap.Count; } }

        public void ResetGenerations()
        {
            lock (_gate)
            {
                _latestMap.Clear();
                _latestOrder.Clear();
            }
        }

        public bool Publish(
            CultMeshRealtimeFrame frame,
            byte[]? preEncoded = null,
            object? peerKey = null,
            int maxReliablePerPeer = 0)
        {
            if (frame.Delivery == CultMeshRealtimeDelivery.ReliableOrdered)
            {
                lock (_gate)
                {
                    if (_completed) return false;
                    if (_reliable.Count >= _reliableCapacity)
                    {
                        Interlocked.Increment(ref _droppedReliableCount);
                        return false;
                    }

                    if (peerKey != null && maxReliablePerPeer > 0)
                    {
                        _reliableByPeer.TryGetValue(peerKey, out var peerCount);
                        if (peerCount >= maxReliablePerPeer)
                        {
                            Interlocked.Increment(ref _droppedReliableCount);
                            return false;
                        }

                        _reliableByPeer[peerKey] = peerCount + 1;
                    }

                    _reliable.Enqueue((frame, peerKey));
                }

                _wakeup.Writer.TryWrite(1);
                return true;
            }

            if (frame.Delivery == CultMeshRealtimeDelivery.Unreliable)
            {
                lock (_gate)
                {
                    if (_completed) return false;
                    while (_unreliable.Count >= _unreliableCapacity)
                    {
                        _unreliable.Dequeue();
                        Interlocked.Increment(ref _droppedUnreliableCount);
                    }

                    _unreliable.Enqueue(frame);
                }

                _wakeup.Writer.TryWrite(1);
                return true;
            }

            var key = CultMeshQuicRealtimeServer.BuildChannelBodyKey(frame.ChannelId, frame.BodyId);
            var candidate = new CultMeshQuicRealtimeTransport.CultMeshGeneration(frame.ProducerEpoch, frame.Sequence);
            var signal = false;
            lock (_gate)
            {
                if (_completed) return false;
                if (_latestMap.TryGetValue(key, out var node))
                {
                    var existing = node.Value.Frame;
                    var existingGen = new CultMeshQuicRealtimeTransport.CultMeshGeneration(
                        existing.ProducerEpoch, existing.Sequence);
                    if (candidate.CompareTo(existingGen) <= 0)
                    {
                        return true;
                    }

                    node.Value = new LatestEntry(key, frame, preEncoded);
                    _latestOrder.Remove(node);
                    _latestOrder.AddLast(node);
                    return true;
                }

                while (_latestMap.Count >= _latestCapacity && _latestOrder.First != null)
                {
                    var oldest = _latestOrder.First;
                    _latestOrder.RemoveFirst();
                    _latestMap.Remove(oldest.Value.Key);
                }

                var inserted = new LinkedListNode<LatestEntry>(new LatestEntry(key, frame, preEncoded));
                _latestOrder.AddLast(inserted);
                _latestMap[key] = inserted;
                signal = true;
            }

            if (signal)
            {
                _wakeup.Writer.TryWrite(1);
            }

            return true;
        }

        public async Task<CultMeshRealtimeFrame> ReceiveAsync(CancellationToken cancellationToken)
        {
            var (frame, _) = await ReceiveOutboundAsync(cancellationToken).ConfigureAwait(false);
            return frame;
        }

        public async Task<(CultMeshRealtimeFrame Frame, byte[]? PreEncoded)> ReceiveOutboundAsync(
            CancellationToken cancellationToken)
        {
            while (true)
            {
                bool hasMore = false;
                lock (_gate)
                {
                    if (TryDequeueLocked(out var item))
                    {
                        hasMore = HasItemsLocked();
                        if (hasMore)
                        {
                            _wakeup.Writer.TryWrite(1);
                        }

                        return item;
                    }

                    if (_completed)
                    {
                        if (_completionError != null)
                        {
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_completionError).Throw();
                        }

                        throw new ChannelClosedException();
                    }
                }

                try
                {
                    await _wakeup.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException ex) when (ex.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
            }
        }

        public void Complete(Exception? error = null)
        {
            lock (_gate)
            {
                if (_completed) return;
                _completed = true;
                _completionError = error;
            }

            _wakeup.Writer.TryComplete(error);
        }

        private bool TryDequeueLocked(out (CultMeshRealtimeFrame Frame, byte[]? PreEncoded) item)
        {
            if (_reliable.Count > 0)
            {
                var (frame, peerKey) = _reliable.Dequeue();
                if (peerKey != null && _reliableByPeer.TryGetValue(peerKey, out var peerCount))
                {
                    if (peerCount <= 1)
                    {
                        _reliableByPeer.Remove(peerKey);
                    }
                    else
                    {
                        _reliableByPeer[peerKey] = peerCount - 1;
                    }
                }

                item = (frame, null);
                return true;
            }

            if (_latestOrder.First != null)
            {
                var node = _latestOrder.First;
                _latestOrder.RemoveFirst();
                _latestMap.Remove(node.Value.Key);
                item = (node.Value.Frame, node.Value.PreEncoded);
                return true;
            }

            if (_unreliable.Count > 0)
            {
                item = (_unreliable.Dequeue(), null);
                return true;
            }

            item = default;
            return false;
        }

        private bool HasItemsLocked() =>
            _reliable.Count > 0 || _latestOrder.Count > 0 || _unreliable.Count > 0;

        private readonly struct LatestEntry
        {
            public readonly string Key;
            public readonly CultMeshRealtimeFrame Frame;
            public readonly byte[]? PreEncoded;

            public LatestEntry(string key, CultMeshRealtimeFrame frame, byte[]? preEncoded)
            {
                Key = key;
                Frame = frame;
                PreEncoded = preEncoded;
            }
        }
    }
}
