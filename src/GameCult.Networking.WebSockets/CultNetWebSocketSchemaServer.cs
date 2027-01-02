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

    /// <summary>
    /// Optional per-message receive idle timeout. When set, connections that send no frames within this
    /// duration are closed cleanly. Defaults to <c>null</c> (no idle timeout).
    /// </summary>
    public TimeSpan? ReceiveIdleTimeout { get; init; }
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
        CancellationToken cancellationToken = default,
        TimeSpan? receiveIdleTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ThrowIfDisposed();
        if (maxMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        if (receiveIdleTimeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(receiveIdleTimeout));

        if (!TryReserveConnectionSlot())
        {
            await CloseRejectedSocketAsync(socket, WebSocketCloseStatus.PolicyViolation, "Maximum connections exceeded.")
                .ConfigureAwait(false);
            return;
        }

        await ServeReservedAsync(socket, remoteEndPoint, maxMessageBytes, routeLimiter: null, receiveIdleTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task ServeReservedAsync(
        WebSocket socket,
        EndPoint? remoteEndPoint,
        int maxMessageBytes,
        CultNetWebSocketConnectionLimiter? routeLimiter,
        TimeSpan? receiveIdleTimeout,
        CancellationToken cancellationToken)
    {
        var peer = new WebSocketPeer(socket, remoteEndPoint, maxMessageBytes, DefaultOutboundQueueCapacity, DefaultWriteTimeout);
        if (!_peers.TryAdd(peer, 0))
        {
            ReleaseConnectionSlot();
            routeLimiter?.Release();
            await peer.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("CultNet WebSocket peer already exists.");
        }

        try
        {
            while (!_disposed && socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                byte[]? payload;
                if (receiveIdleTimeout is { } timeout)
                {
                    var receiveTask = CultNetWebSocketMessageIO.ReceiveAsync(socket, maxMessageBytes, cancellationToken);
                    using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var timeoutTask = Task.Delay(timeout, timerCts.Token);
                    var completed = await Task.WhenAny(receiveTask, timeoutTask).ConfigureAwait(false);
                    if (completed == timeoutTask)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await CloseRejectedSocketAsync(socket, WebSocketCloseStatus.NormalClosure, "WebSocket idle timeout.")
                            .ConfigureAwait(false);
                        _ = await Task.WhenAny(receiveTask, Task.Delay(TimeSpan.FromMilliseconds(250), CancellationToken.None))
                            .ConfigureAwait(false);
                        _ = receiveTask.ContinueWith(
                            static t => _ = t.Exception,
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        break;
                    }
                    timerCts.Cancel();
                    payload = await receiveTask.ConfigureAwait(false);
                }
                else
                {
                    payload = await CultNetWebSocketMessageIO.ReceiveAsync(socket, maxMessageBytes, cancellationToken)
                        .ConfigureAwait(false);
                }
                if (payload == null) break;

                ICultNetSchemaMessage message;
                try
                {
                    message = CultNetSchemaMessageSerialization.Deserialize(payload);
                }
                catch
                {
                    await CloseRejectedSocketAsync(socket, WebSocketCloseStatus.InvalidPayloadData, "Invalid CultNet schema message.")
                        .ConfigureAwait(false);
                    break;
                }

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
            var removed = _peers.TryRemove(peer, out _);
            ReleaseConnectionSlot();
            routeLimiter?.Release();
            try
            {
                await peer.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (removed)
                {
                    try
                    {
                        PeerDisconnected?.Invoke(peer);
                    }
                    catch
                    {
                    }
                }
            }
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

    internal void ReleaseConnectionSlot()
    {
        Interlocked.Decrement(ref _activeConnections);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var peers = _peers.Keys.ToArray();
        _peers.Clear();
        foreach (var peer in peers)
        {
            try
            {
                PeerDisconnected?.Invoke(peer);
            }
            catch
            {
            }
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
                await socket.CloseOutputAsync(status, reason, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException)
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
            {
                AbortForBackpressure();
                throw new InvalidOperationException("CultNet WebSocket peer outbound queue is full or closed.");
            }
        }

        private void AbortForBackpressure()
        {
            _outbound.Writer.TryComplete();
            try
            {
                _shutdown.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            try
            {
                _socket.Abort();
            }
            catch (ObjectDisposedException)
            {
            }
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
        if (options.ReceiveIdleTimeout is { } idleTimeout && idleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.ReceiveIdleTimeout));
        if (options.AuthorizeAsync == null && !options.AllowAnonymousDevelopment)
            throw new InvalidOperationException(
                "CultNet WebSocket endpoints require AuthorizeAsync unless AllowAnonymousDevelopment is explicitly enabled.");

        var routeLimiter = new CultNetWebSocketConnectionLimiter(options.MaxConnections);
        return endpoints.Map(pattern, async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                return;
            }
            if (!options.AllowAnyOrigin && context.Request.Headers.TryGetValue("Origin", out var originValues))
            {
                if (originValues.Count != 1 || !IsOriginAllowed(originValues[0] ?? string.Empty, options.AllowedOrigins))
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
            if (!routeLimiter.TryReserve())
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (!server.TryReserveConnectionSlot())
            {
                routeLimiter.Release();
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            var handedOff = false;
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                var endPoint = context.Connection.RemoteIpAddress == null
                    ? null
                    : new IPEndPoint(context.Connection.RemoteIpAddress, context.Connection.RemotePort);
                handedOff = true;
                await server.ServeReservedAsync(
                        socket,
                        endPoint,
                        options.MaxMessageBytes,
                        routeLimiter,
                        options.ReceiveIdleTimeout,
                        context.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch when (!handedOff)
            {
                server.ReleaseConnectionSlot();
                routeLimiter.Release();
                throw;
            }
        });
    }

    private static bool IsOriginAllowed(string rawOrigin, IReadOnlySet<string>? allowedOrigins)
    {
        var origin = rawOrigin.Trim();
        if (string.IsNullOrEmpty(origin) || allowedOrigins == null || allowedOrigins.Count == 0)
        {
            return false;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin)
            || (parsedOrigin.Scheme != Uri.UriSchemeHttp && parsedOrigin.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(parsedOrigin.UserInfo)
            || !string.IsNullOrEmpty(parsedOrigin.Query)
            || !string.IsNullOrEmpty(parsedOrigin.Fragment)
            || !string.Equals(parsedOrigin.AbsolutePath, "/", StringComparison.Ordinal)
            || origin.EndsWith('/'))
        {
            return false;
        }

        var authority = parsedOrigin.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(origin, authority, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var candidate in allowedOrigins)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }
            var trimmed = candidate.Trim().TrimEnd('/');
            if (string.Equals(trimmed, authority, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed class CultNetWebSocketConnectionLimiter
{
    private readonly int _maxConnections;
    private int _active;

    public CultNetWebSocketConnectionLimiter(int maxConnections)
    {
        _maxConnections = maxConnections;
    }

    public bool TryReserve()
    {
        while (true)
        {
            var current = Volatile.Read(ref _active);
            if (current >= _maxConnections)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _active, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void Release()
    {
        Interlocked.Decrement(ref _active);
    }
}
