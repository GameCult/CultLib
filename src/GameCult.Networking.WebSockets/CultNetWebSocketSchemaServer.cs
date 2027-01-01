using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using GameCult.Networking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace GameCult.Networking.WebSockets;

/// <summary>Controls the bounded CultNet schema-v0 WebSocket endpoint.</summary>
public sealed class CultNetWebSocketEndpointOptions
{
    /// <summary>Maximum accepted binary CultNet message size.</summary>
    public int MaxMessageBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>
    /// Authorizes the HTTP upgrade before it can become a CultNet peer. Production hosts
    /// should bind this to their authenticated session middleware.
    /// </summary>
    public Func<HttpContext, ValueTask<bool>>? AuthorizeAsync { get; init; }

    /// <summary>Allows an unauthenticated endpoint for explicit local development only.</summary>
    public bool AllowAnonymousDevelopment { get; init; }

    /// <summary>
    /// Explicit set of allowed browser <c>Origin</c> header values (CSWSH protection).
    /// When a request supplies an <c>Origin</c> header and <see cref="AllowAnyOrigin"/> is <c>false</c>,
    /// the request is rejected with <c>403 Forbidden</c> unless its origin is in this set.
    /// Non-browser clients that omit <c>Origin</c> are unaffected.
    /// </summary>
    public IReadOnlySet<string>? AllowedOrigins { get; init; }

    /// <summary>
    /// Disables browser <c>Origin</c> allowlist enforcement. Defaults to <c>false</c> (fail closed
    /// when <c>Origin</c> is present and <see cref="AllowedOrigins"/> is empty or null). Enable only
    /// when an upstream proxy or custom authorizer enforces CSWSH protection.
    /// </summary>
    public bool AllowAnyOrigin { get; init; }

    /// <summary>Maximum number of concurrent upgraded WebSocket peers permitted on this endpoint.</summary>
    public int MaxConnections { get; init; } = 1024;
}

/// <summary>
/// Adapts one binary WebSocket endpoint to the transport-neutral CultNet schema server port.
/// The host owns HTTP, TLS, and authentication; this adapter owns bounded binary message
/// assembly, schema validation, handler dispatch, peer lifetime, and bounded outbound sends.
/// </summary>
public sealed class CultNetWebSocketSchemaServer :
    ICultNetSchemaServer,
    ICultNetSchemaServerPeerLifecycle,
    IAsyncDisposable
{
    private const int DefaultMaxConnections = 1024;
    private const int DefaultOutboundQueueCapacity = 256;
    private static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<Type, Delegate> _handlers = new();
    private readonly ConcurrentDictionary<WebSocketPeer, byte> _peers = new();
    private readonly int _maxConnections;
    private int _activeConnections;
    private bool _disposed;

    /// <summary>Creates a binary WebSocket schema server with bounded connection capacity.</summary>
    public CultNetWebSocketSchemaServer(int maxConnections = DefaultMaxConnections)
    {
        if (maxConnections <= 0) throw new ArgumentOutOfRangeException(nameof(maxConnections));
        _maxConnections = maxConnections;
    }

    /// <inheritdoc />
    public event Action<ICultNetSchemaServerPeer>? PeerDisconnected;

    /// <summary>Gets the active upgraded peer count.</summary>
    public int PeerCount => _peers.Count;

    /// <summary>Gets the maximum concurrent upgraded peer count.</summary>
    public int MaxConnections => _maxConnections;

    /// <inheritdoc />
    public void OnCultNet<TMessage>(Func<TMessage, ICultNetSchemaServerPeer, Task> callback)
        where TMessage : ICultNetSchemaMessage
    {
        ArgumentNullException.ThrowIfNull(callback);
        ThrowIfDisposed();
        _handlers.AddOrUpdate(
            typeof(TMessage),
            _ => callback,
            (type, current) =>
            {
                var combined = Delegate.Combine(current, callback) as Func<TMessage, ICultNetSchemaServerPeer, Task>;
                return combined ?? throw new InvalidOperationException($"Failed to combine delegates for {type.Name}.");
            });
    }

    /// <inheritdoc />
    public void RemoveCultNetMessageListener<TMessage>(Delegate callback)
        where TMessage : ICultNetSchemaMessage
    {
        if (!_handlers.TryGetValue(typeof(TMessage), out var existing))
        {
            return;
        }

        var next = Delegate.Remove(existing, callback);
        if (next == null)
        {
            _handlers.TryRemove(typeof(TMessage), out _);
        }
        else
        {
            _handlers[typeof(TMessage)] = next;
        }
    }

    /// <summary>Serves one already-authorized WebSocket until it closes.</summary>
    public async Task AcceptAsync(
        WebSocket socket,
        EndPoint? remoteEndPoint = null,
        int maxMessageBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ThrowIfDisposed();
        if (maxMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));

        if (!TryReserveConnectionSlot())
        {
            await CloseRejectedSocketAsync(socket, WebSocketCloseStatus.PolicyViolation, "Maximum connections exceeded.")
                .ConfigureAwait(false);
            return;
        }

        var peer = new WebSocketPeer(socket, remoteEndPoint, maxMessageBytes, DefaultOutboundQueueCapacity, DefaultWriteTimeout);
        if (!_peers.TryAdd(peer, 0))
        {
            Interlocked.Decrement(ref _activeConnections);
            await peer.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("CultNet WebSocket peer already exists.");
        }

        try
        {
            while (!_disposed && socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var payload = await CultNetWebSocketMessageIO.ReceiveAsync(socket, maxMessageBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (payload == null) break;
                var message = CultNetSchemaMessageSerialization.Deserialize(payload);
                if (!_handlers.TryGetValue(message.GetType(), out var handler) || handler == null) continue;
                foreach (var listener in handler.GetInvocationList())
                {
                    if (listener.DynamicInvoke(message, peer) is Task task)
                    {
                        await task.ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            if (_peers.TryRemove(peer, out _)) PeerDisconnected?.Invoke(peer);
            Interlocked.Decrement(ref _activeConnections);
            await peer.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal bool TryReserveConnectionSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeConnections);
            if (current >= _maxConnections)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _activeConnections, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    internal bool HasAvailableSlot(int endpointMaxConnections) =>
        Volatile.Read(ref _activeConnections) < Math.Min(_maxConnections, endpointMaxConnections);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var peers = _peers.Keys.ToArray();
        _peers.Clear();
        foreach (var peer in peers)
        {
            PeerDisconnected?.Invoke(peer);
            await peer.DisposeAsync().ConfigureAwait(false);
        }
        _handlers.Clear();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static async Task CloseRejectedSocketAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseAsync(status, reason, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException)
        {
            socket.Abort();
        }
    }

    private sealed class WebSocketPeer :
        ICultNetSchemaServerPeer,
        ICultNetSchemaServerPeerLocation,
        IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly int _maxMessageBytes;
        private readonly TimeSpan _writeTimeout;
        private readonly Channel<byte[]> _outbound;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _sendLoop;
        private int _disposeState;

        public WebSocketPeer(
            WebSocket socket,
            EndPoint? remoteEndPoint,
            int maxMessageBytes,
            int outboundCapacity,
            TimeSpan writeTimeout)
        {
            _socket = socket;
            RemoteEndPoint = remoteEndPoint;
            _maxMessageBytes = maxMessageBytes;
            _writeTimeout = writeTimeout;
            _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(outboundCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            _sendLoop = SendLoopAsync();
        }

        public EndPoint? RemoteEndPoint { get; }

        public void SendCultNet<TMessage>(TMessage message) where TMessage : ICultNetSchemaMessage
        {
            ArgumentNullException.ThrowIfNull(message);
            if (Volatile.Read(ref _disposeState) != 0 || _socket.State != WebSocketState.Open)
                throw new InvalidOperationException("CultNet WebSocket peer is not open.");
            var payload = CultNetSchemaMessageSerialization.Serialize(message);
            if (payload.Length > _maxMessageBytes)
                throw new InvalidOperationException(
                    $"CultNet message exceeds the {_maxMessageBytes}-byte WebSocket limit.");
            if (!_outbound.Writer.TryWrite(payload))
                throw new InvalidOperationException("CultNet WebSocket peer outbound queue is full or closed.");
        }

        private async Task SendLoopAsync()
        {
            try
            {
                await foreach (var payload in _outbound.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
                {
                    if (_socket.State != WebSocketState.Open)
                    {
                        break;
                    }

                    using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    writeTimeout.CancelAfter(_writeTimeout);
                    await CultNetWebSocketMessageIO.SendAsync(_socket, payload, writeTimeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                if (Volatile.Read(ref _disposeState) == 0)
                {
                    _socket.Abort();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
            _outbound.Writer.TryComplete();
            _shutdown.Cancel();
            try
            {
                await _sendLoop.ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "CultNet peer closed", closeTimeout.Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException)
            {
                _socket.Abort();
            }
            _socket.Dispose();
            _shutdown.Dispose();
        }
    }
}

/// <summary>ASP.NET Core endpoint mapping for the CultNet WebSocket schema server.</summary>
public static class CultNetWebSocketEndpointRouteBuilderExtensions
{
    /// <summary>Maps one authenticated binary CultNet WebSocket endpoint.</summary>
    public static IEndpointConventionBuilder MapCultNetWebSocket(
        this IEndpointRouteBuilder endpoints,
        string pattern,
        CultNetWebSocketSchemaServer server,
        CultNetWebSocketEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaxMessageBytes));
        if (options.MaxConnections <= 0) throw new ArgumentOutOfRangeException(nameof(options.MaxConnections));
        if (options.AuthorizeAsync == null && !options.AllowAnonymousDevelopment)
            throw new InvalidOperationException(
                "CultNet WebSocket endpoints require AuthorizeAsync unless AllowAnonymousDevelopment is explicitly enabled.");

        return endpoints.Map(pattern, async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                return;
            }
            if (!options.AllowAnyOrigin && context.Request.Headers.TryGetValue("Origin", out var originValues))
            {
                var origin = originValues.ToString().Trim();
                if (!IsOriginAllowed(origin, options.AllowedOrigins))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            if (options.AuthorizeAsync != null && !await options.AuthorizeAsync(context).ConfigureAwait(false))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (!server.HasAvailableSlot(options.MaxConnections))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await server.AcceptAsync(
                socket,
                context.Connection.RemoteIpAddress == null
                    ? null
                    : new IPEndPoint(context.Connection.RemoteIpAddress, context.Connection.RemotePort),
                options.MaxMessageBytes,
                context.RequestAborted).ConfigureAwait(false);
        });
    }

    private static bool IsOriginAllowed(string origin, IReadOnlySet<string>? allowedOrigins)
    {
        if (string.IsNullOrEmpty(origin) || allowedOrigins == null || allowedOrigins.Count == 0)
        {
            return false;
        }

        if (allowedOrigins.Contains(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin))
        {
            return false;
        }

        var normalized = parsedOrigin.GetLeftPart(UriPartial.Authority);
        foreach (var candidate in allowedOrigins)
        {
            if (string.Equals(candidate, origin, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
