using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using GameCult.Networking;

namespace GameCult.Networking.WebSockets;

/// <summary>Schema-v0 client over a binary WebSocket route.</summary>
public sealed class CultNetWebSocketSchemaClient : ICultNetUriSchemaClient, ICultNetSchemaClientHealth
{
    private const int DefaultOutboundQueueCapacity = 256;
    private static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<Type, List<Delegate>> _handlers = new();
    private readonly object _handlerGate = new();
    private readonly Channel<byte[]> _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(DefaultOutboundQueueCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource<Exception> _backgroundFailure = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<ClientWebSocketOptions>? _configure;
    private readonly int _maxMessageBytes;
    private readonly TimeSpan _writeTimeout;
    private ClientWebSocket? _socket;
    private Task? _sendLoop;
    private Task? _receiveLoop;
    private int _disposeState;

    /// <summary>Creates a binary WebSocket schema client.</summary>
    public CultNetWebSocketSchemaClient(
        Action<ClientWebSocketOptions>? configure = null,
        int maxMessageBytes = 4 * 1024 * 1024,
        TimeSpan? writeTimeout = null)
    {
        if (maxMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxMessageBytes));
        _configure = configure;
        _maxMessageBytes = maxMessageBytes;
        _writeTimeout = writeTimeout ?? DefaultWriteTimeout;
    }

    /// <inheritdoc />
    public bool Connected => Volatile.Read(ref _disposeState) == 0 && _socket?.State == WebSocketState.Open;

    /// <inheritdoc />
    public Task<Exception> BackgroundFailure => _backgroundFailure.Task;

    /// <inheritdoc />
    public void Connect(string host, int port) => Connect(host, port, useTls: true);

    /// <summary>Connects to a WebSocket schema route, defaulting to <c>wss://</c> unless <paramref name="useTls"/> is <c>false</c>.</summary>
    public void Connect(string host, int port, bool useTls)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host is required.", nameof(host));
        if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var scheme = useTls ? "wss" : "ws";
        ConnectAsync(new Uri($"{scheme}://{host}:{port}/cultmesh"), CancellationToken.None)
            .GetAwaiter().GetResult();
    }

    /// <summary>Connects to an exact WebSocket route.</summary>
    public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
    {
        if (endpoint == null) throw new ArgumentNullException(nameof(endpoint));
        if (endpoint.Scheme is not ("ws" or "wss"))
            throw new ArgumentException("CultNet WebSocket endpoint must use ws:// or wss://.", nameof(endpoint));
        ThrowIfDisposed();
        if (_socket != null) throw new InvalidOperationException("CultNet WebSocket client is already connected.");
        var socket = new ClientWebSocket();
        _configure?.Invoke(socket.Options);
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            _socket = socket;
            _sendLoop = SendLoopAsync(socket, _shutdown.Token);
            _receiveLoop = ReceiveLoopAsync(socket, _shutdown.Token);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void SendCultNet<T>(T message) where T : ICultNetSchemaMessage
    {
        if (message == null) throw new ArgumentNullException(nameof(message));
        ThrowIfDisposed();
        var socket = _socket;
        if (socket?.State != WebSocketState.Open)
            throw new InvalidOperationException("CultNet WebSocket client is not connected.");
        var payload = CultNetSchemaMessageSerialization.Serialize(message);
        if (payload.Length > _maxMessageBytes)
            throw new InvalidOperationException(
                $"CultNet message exceeds the {_maxMessageBytes}-byte WebSocket limit.");
        if (!_outbound.Writer.TryWrite(payload))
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
                socket.Abort();
            }
            catch (ObjectDisposedException)
            {
            }
            throw new InvalidOperationException("CultNet WebSocket client outbound queue is full or closed.");
        }
    }

    /// <inheritdoc />
    public void OnCultNet<T>(Action<T> callback) where T : ICultNetSchemaMessage
    {
        if (callback == null) throw new ArgumentNullException(nameof(callback));
        ThrowIfDisposed();
        lock (_handlerGate)
        {
            if (!_handlers.TryGetValue(typeof(T), out var handlers))
                _handlers[typeof(T)] = handlers = new List<Delegate>();
            handlers.Add(callback);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        _outbound.Writer.TryComplete();
        _shutdown.Cancel();
        var socket = _socket;
        _socket = null;
        var sendLoop = _sendLoop;
        var receiveLoop = _receiveLoop;
        var loops = new[] { sendLoop, receiveLoop }.OfType<Task>().ToArray();
        if (loops.Length > 0)
        {
            try
            {
                Task.WhenAll(loops).Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
            }
        }
        try
        {
            if (socket?.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "CultNet client disposed", closeTimeout.Token)
                    .GetAwaiter().GetResult();
            }
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            socket?.Abort();
        }
        socket?.Dispose();
        _shutdown.Dispose();
    }

    private async Task SendLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in _outbound.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (socket.State != WebSocketState.Open)
                {
                    break;
                }

                using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                writeTimeout.CancelAfter(_writeTimeout);
                await CultNetWebSocketMessageIO.SendAsync(socket, payload, writeTimeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (Volatile.Read(ref _disposeState) == 0)
        {
            _backgroundFailure.TrySetResult(error);
            socket.Abort();
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            while (Volatile.Read(ref _disposeState) == 0 && socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var payload = await CultNetWebSocketMessageIO.ReceiveAsync(socket, _maxMessageBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (payload == null)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        closeTimeout.CancelAfter(TimeSpan.FromSeconds(1));
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeTimeout.Token)
                            .ConfigureAwait(false);
                    }
                    return;
                }
                Dispatch(CultNetSchemaMessageSerialization.Deserialize(payload));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (Volatile.Read(ref _disposeState) == 0)
        {
            _backgroundFailure.TrySetResult(error);
        }
    }

    private void Dispatch(ICultNetSchemaMessage message)
    {
        Delegate[] handlers;
        lock (_handlerGate)
            handlers = _handlers.TryGetValue(message.GetType(), out var registered)
                ? registered.ToArray()
                : Array.Empty<Delegate>();
        foreach (var handler in handlers) handler.DynamicInvoke(message);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposeState) != 0) throw new ObjectDisposedException(nameof(CultNetWebSocketSchemaClient));
    }
}
