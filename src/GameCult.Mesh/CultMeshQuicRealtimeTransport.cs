using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
                    routeGeneration: candidate.Generation);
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
        /// Inbound client RPK trust policy. Defaults to <see cref="QuicTrustPolicy.AllowAnyRpkInsecureOptIn"/> when omitted.
        /// </summary>
        public QuicTrustPolicy? ClientTrust { get; set; }

        /// <summary>Application protocol negotiated during the TLS 1.3 handshake.</summary>
        public string ApplicationProtocol { get; set; } = CultMeshRealtimeWireProtocol.ApplicationProtocolName;

        /// <summary>Maximum time permitted for connection establishment.</summary>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);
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
        /// <summary>Guards <see cref="_retained"/> together with client registration, so a newly
        /// accepted client's seed and a concurrent broadcast's retained update are totally ordered:
        /// a client only ever becomes visible to <see cref="BroadcastAsync"/> already carrying the
        /// newest retained generation, and can never be seeded with a frame older than one it already
        /// received via broadcast.</summary>
        private readonly object _retainedGate = new();
        /// <summary>The newest `latest-only` frame broadcast so far per `(channel, body)` key, seeded
        /// into every client accepted after that broadcast. Reliable-ordered and unreliable frames are
        /// never retained.</summary>
        private readonly Dictionary<string, CultMeshRealtimeFrame> _retained = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<Exception> _backgroundFailure = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _acceptLoop;
        private int _disposed;

        private CultMeshQuicRealtimeServer(QuicRuntime runtime, QuicEndpoint endpoint)
        {
            _runtime = runtime;
            _endpoint = endpoint;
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

            cancellationToken.ThrowIfCancellationRequested();

            var runtime = new QuicRuntime();
            try
            {
                var trust = options.ClientTrust ?? QuicTrustPolicy.AllowAnyRpkInsecureOptIn();
                var endpoint = QuicEndpoint.BindServer(
                    runtime,
                    options.ListenEndPoint,
                    options.ServerIdentity,
                    trust,
                    options.ApplicationProtocol);
                return Task.FromResult(new CultMeshQuicRealtimeServer(runtime, endpoint));
            }
            catch
            {
                runtime.Dispose();
                throw;
            }
        }

        /// <summary>Broadcasts one state frame to the currently connected clients.</summary>
        public async Task BroadcastAsync(
            CultMeshRealtimeFrame frame,
            CancellationToken cancellationToken = default)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            frame.Validate();
            cancellationToken.ThrowIfCancellationRequested();

            if (frame.Delivery == CultMeshRealtimeDelivery.LatestOnly)
            {
                var key = frame.ChannelId + "\u001f" + frame.BodyId;
                var candidate = new CultMeshQuicRealtimeTransport.CultMeshGeneration(frame.ProducerEpoch, frame.Sequence);
                lock (_retainedGate)
                {
                    if (!_retained.TryGetValue(key, out var current) ||
                        candidate.CompareTo(new CultMeshQuicRealtimeTransport.CultMeshGeneration(
                            current.ProducerEpoch, current.Sequence)) > 0)
                    {
                        _retained[key] = frame;
                    }

                    foreach (var client in _clients.Keys)
                    {
                        if (client.TryPublishLatest(frame)) continue;
                        if (_clients.TryRemove(client, out _)) client.Dispose();
                    }
                }
                return;
            }

            var sends = _clients.Keys.Select(client => SendToConnectedClientAsync(client, frame, cancellationToken)).ToArray();
            if (sends.Length > 0) await Task.WhenAll(sends).ConfigureAwait(false);
        }

        private async Task SendToConnectedClientAsync(
            CultMeshQuicRealtimeTransport client,
            CultMeshRealtimeFrame frame,
            CancellationToken cancellationToken)
        {
            try
            {
                await client.SendAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ArgumentOutOfRangeException)
            {
                throw;
            }
            catch
            {
                if (_clients.TryRemove(client, out _))
                    client.Dispose();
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

                    var transport = new CultMeshQuicRealtimeTransport(
                        $"cultmesh-state+quic://{connection.RemotePeerId.ToHex()}",
                        connection,
                        ownedEndpoint: null,
                        runtimeLease: null,
                        observer: frame => _received.Publish(frame));
                    var registered = false;
                    lock (_retainedGate)
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            _clients.TryAdd(transport, 0);
                            foreach (var retainedFrame in _retained.Values) transport.TryPublishLatest(retainedFrame);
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
        private readonly QuicConnection _connection;
        private readonly QuicEndpoint? _ownedEndpoint;
        private readonly IDisposable? _runtimeLease;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly object _lifecycleGate = new();
        private readonly CultMeshRealtimeInbox _received = new();
        private readonly ConcurrentDictionary<string, CultMeshGeneration> _latestGenerations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, Task> _streamReaders = new();
        private readonly SemaphoreSlim _reliableSendGate = new(1, 1);
        private readonly CultMeshRealtimeInbox _outbound = new();
        private readonly Action<CultMeshRealtimeFrame>? _observer;
        private readonly CultMeshSessionTarget? _target;
        private readonly string _routeGeneration;
        private Task _completion = Task.CompletedTask;
        private QuicStream? _reliableOutbound;
        private int _nextReaderId;
        private int _disposed;
        private bool _started;
        private bool _shutdownDisposed;

        internal int ActiveStreamReaderCount => _streamReaders.Count;

        public CultMeshQuicRealtimeTransport(
            string endpoint,
            QuicConnection connection,
            QuicEndpoint? ownedEndpoint = null,
            IDisposable? runtimeLease = null,
            Action<CultMeshRealtimeFrame>? observer = null,
            CultMeshSessionTarget? target = null,
            string routeGeneration = "")
        {
            Endpoint = endpoint;
            _connection = connection;
            _ownedEndpoint = ownedEndpoint;
            _runtimeLease = runtimeLease;
            _observer = observer;
            _target = target;
            _routeGeneration = routeGeneration ?? string.Empty;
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
            var completion = Task.WhenAll(acceptLoop, datagramLoop, outboundLoop);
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

        internal bool TryPublishLatest(CultMeshRealtimeFrame frame)
        {
            if (Volatile.Read(ref _disposed) != 0 || frame.Delivery != CultMeshRealtimeDelivery.LatestOnly)
                return false;
            return _outbound.Publish(frame);
        }

        public Task SendAsync(CultMeshRealtimeFrame frame, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(CultMeshQuicRealtimeTransport));
            if (frame == null)
                throw new ArgumentNullException(nameof(frame));
            cancellationToken.ThrowIfCancellationRequested();

            if (frame.Delivery == CultMeshRealtimeDelivery.Unreliable)
            {
                var datagram = CultMeshRealtimeWireProtocol.EncodeFrame(frame);
                var maxDatagramSize = _connection.MaxDatagramSize;
                if (datagram.Length > maxDatagramSize)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(frame),
                        $"Unreliable realtime frame ({datagram.Length} bytes) exceeds QUIC MaxDatagramSize ({maxDatagramSize} bytes).");
                }
                _connection.SendDatagram(datagram);
                return Task.CompletedTask;
            }

            return SendStreamFrameAsync(frame, cancellationToken);
        }

        private async Task SendStreamFrameAsync(CultMeshRealtimeFrame frame, CancellationToken cancellationToken)
        {
            var payload = CultMeshRealtimeWireProtocol.EncodeFrame(frame);
            if (frame.Delivery == CultMeshRealtimeDelivery.ReliableOrdered)
            {
                await _reliableSendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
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
            CancelShutdown();
            _reliableOutbound?.Dispose();
            _connection.Dispose();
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
                    var frame = await _outbound.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                    await SendStreamFrameAsync(frame, cancellationToken).ConfigureAwait(false);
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
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _received.Complete(error);
                }
                CancelShutdown();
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

                if (acceptError == null && Volatile.Read(ref _disposed) == 0 && _connection.IsClosed)
                {
                    acceptError = CreateConnectionClosedException();
                }

                _received.Complete(acceptError);
                _outbound.Complete();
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
                _received.Complete(error);
                CancelShutdown();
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

                _received.Complete(error);
                CancelShutdown();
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
                var key = frame.ChannelId + "\u001f" + frame.BodyId;
                var generation = new CultMeshGeneration(frame.ProducerEpoch, frame.Sequence);
                while (true)
                {
                    if (_latestGenerations.TryGetValue(key, out var current))
                    {
                        if (generation.CompareTo(current) <= 0) return;
                        if (!_latestGenerations.TryUpdate(key, generation, current)) continue;
                    }
                    else if (!_latestGenerations.TryAdd(key, generation))
                    {
                        continue;
                    }
                    break;
                }
            }
            _observer?.Invoke(frame);
            _received.Publish(frame);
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
        private readonly Channel<InboxToken> _ready = Channel.CreateUnbounded<InboxToken>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        private readonly Dictionary<string, CultMeshRealtimeFrame> _latest = new(StringComparer.Ordinal);
        private bool _completed;

        public bool Publish(CultMeshRealtimeFrame frame)
        {
            if (frame.Delivery != CultMeshRealtimeDelivery.LatestOnly)
            {
                return _ready.Writer.TryWrite(new InboxToken(frame, null));
            }

            var key = frame.ChannelId + "\u001f" + frame.BodyId;
            var candidate = new CultMeshQuicRealtimeTransport.CultMeshGeneration(frame.ProducerEpoch, frame.Sequence);
            lock (_gate)
            {
                if (_completed) return false;
                if (_latest.TryGetValue(key, out var existing))
                {
                    var existingGen = new CultMeshQuicRealtimeTransport.CultMeshGeneration(
                        existing.ProducerEpoch, existing.Sequence);
                    if (candidate.CompareTo(existingGen) <= 0)
                    {
                        return true;
                    }
                    _latest[key] = frame;
                    return true;
                }

                _latest[key] = frame;
                return _ready.Writer.TryWrite(new InboxToken(null, key));
            }
        }

        public async Task<CultMeshRealtimeFrame> ReceiveAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                try
                {
                    var token = await _ready.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    if (token.Frame != null) return token.Frame;
                    lock (_gate)
                    {
                        if (token.LatestKey != null && _latest.Remove(token.LatestKey, out var latest))
                            return latest;
                    }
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
            lock (_gate) _completed = true;
            _ready.Writer.TryComplete(error);
        }

        private sealed class InboxToken
        {
            public readonly CultMeshRealtimeFrame? Frame;
            public readonly string? LatestKey;

            public InboxToken(CultMeshRealtimeFrame? frame, string? latestKey)
            {
                Frame = frame;
                LatestKey = latestKey;
            }
        }
    }
}
