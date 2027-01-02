using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GameCult.Networking.Quic;

/// <summary>
/// 4-byte big-endian length-prefixed framing helper matching `cultnet-rs/src/framing.rs`.
/// </summary>
public static class CultNetQuicFrameCodec
{
    /// <summary>Number of bytes in the big-endian length prefix.</summary>
    public const int FrameHeaderBytes = 4;

    /// <summary>Default maximum frame payload size (16 MiB).</summary>
    public const int DefaultMaxFrameBytes = 16 * 1024 * 1024;

    /// <summary>Encodes <paramref name="payload"/> with a 4-byte big-endian length prefix.</summary>
    public static byte[] EncodeFrame(ReadOnlySpan<byte> payload)
    {
        var frame = new byte[FrameHeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, FrameHeaderBytes), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(FrameHeaderBytes));
        return frame;
    }

    /// <summary>Incremental decoder for 4-byte big-endian length-prefixed frames.</summary>
    public sealed class IncrementalFramer
    {
        private readonly int _maxFrameBytes;
        private byte[] _buffer = Array.Empty<byte>();
        private int _readOffset;
        private int _writeOffset;

        /// <summary>Creates an incremental framer enforcing the default 16 MiB maximum frame size.</summary>
        public IncrementalFramer()
            : this(DefaultMaxFrameBytes)
        {
        }

        /// <summary>Creates an incremental framer enforcing <paramref name="maxFrameBytes"/>.</summary>
        public IncrementalFramer(int maxFrameBytes)
        {
            if (maxFrameBytes <= 0 || maxFrameBytes > int.MaxValue - FrameHeaderBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxFrameBytes),
                    $"maxFrameBytes must be between 1 and {int.MaxValue - FrameHeaderBytes}.");
            }
            _maxFrameBytes = maxFrameBytes;
        }

        /// <summary>Maximum permitted frame payload length in bytes.</summary>
        public int MaxFrameBytes => _maxFrameBytes;

        /// <summary>Number of currently buffered incomplete bytes.</summary>
        public int BufferedBytes => _writeOffset - _readOffset;

        private void Append(ReadOnlySpan<byte> slice)
        {
            if (slice.IsEmpty) return;
            EnsureWriteCapacity(slice.Length);
            slice.CopyTo(_buffer.AsSpan(_writeOffset));
            _writeOffset += slice.Length;
        }

        private void EnsureWriteCapacity(int additionalBytes)
        {
            if (_buffer.Length - _writeOffset >= additionalBytes)
            {
                return;
            }
            int buffered = BufferedBytes;
            if (_readOffset > 0 && _buffer.Length - buffered >= additionalBytes)
            {
                Buffer.BlockCopy(_buffer, _readOffset, _buffer, 0, buffered);
                _readOffset = 0;
                _writeOffset = buffered;
                return;
            }
            const int MaxByteBufferLength = 0x7FFFFFC7;
            long needed = (long)buffered + additionalBytes;
            if (needed > MaxByteBufferLength)
            {
                throw new InvalidOperationException("Frame accumulator buffer capacity exceeded.");
            }
            long doubled = (long)_buffer.Length * 2L;
            int nextSize = _buffer.Length == 0
                ? (int)Math.Max(4096L, needed)
                : (int)Math.Min((long)MaxByteBufferLength, Math.Max(doubled, needed));
            var next = new byte[nextSize];
            if (buffered > 0)
            {
                Buffer.BlockCopy(_buffer, _readOffset, next, 0, buffered);
            }
            _buffer = next;
            _readOffset = 0;
            _writeOffset = buffered;
        }

        private void CompactIfNeeded()
        {
            int buffered = BufferedBytes;
            if (buffered == 0)
            {
                _readOffset = 0;
                _writeOffset = 0;
                return;
            }
            if (_readOffset >= 64 * 1024 && (long)_readOffset * 2L >= _writeOffset)
            {
                Buffer.BlockCopy(_buffer, _readOffset, _buffer, 0, buffered);
                _readOffset = 0;
                _writeOffset = buffered;
            }
        }

        private void Reset()
        {
            _readOffset = 0;
            _writeOffset = 0;
        }

        /// <summary>Appends a stream chunk and returns all complete decoded payloads.</summary>
        public List<byte[]> Push(ReadOnlySpan<byte> chunk)
        {
            var frames = new List<byte[]>();
            var remaining = chunk;

            while (!remaining.IsEmpty || BufferedBytes >= FrameHeaderBytes)
            {
                int buffered = BufferedBytes;
                if (buffered < FrameHeaderBytes)
                {
                    int take = Math.Min(remaining.Length, FrameHeaderBytes - buffered);
                    Append(remaining.Slice(0, take));
                    remaining = remaining.Slice(take);
                    if (BufferedBytes < FrameHeaderBytes)
                    {
                        break;
                    }
                }

                uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(
                    _buffer.AsSpan(_readOffset, FrameHeaderBytes));
                if (payloadLen > (uint)_maxFrameBytes)
                {
                    Reset();
                    throw new InvalidDataException(
                        $"Frame length {payloadLen} exceeds maximum supported size {_maxFrameBytes}.");
                }
                int totalLen = FrameHeaderBytes + (int)payloadLen;

                int currentBuffered = BufferedBytes;
                if (currentBuffered < totalLen)
                {
                    int needed = totalLen - currentBuffered;
                    if (remaining.Length < needed)
                    {
                        Append(remaining);
                        break;
                    }
                    Append(remaining.Slice(0, needed));
                    remaining = remaining.Slice(needed);
                }

                var payload = new byte[(int)payloadLen];
                if (payloadLen > 0)
                {
                    Buffer.BlockCopy(_buffer, _readOffset + FrameHeaderBytes, payload, 0, (int)payloadLen);
                }
                frames.Add(payload);
                _readOffset += totalLen;
                CompactIfNeeded();
            }

            CompactIfNeeded();
            return frames;
        }
    }
}

internal sealed class AsyncQueue<T>
{
    private readonly object _gate = new object();
    private readonly Queue<T> _items = new Queue<T>();
    private readonly Queue<TaskCompletionSource<bool>> _waiters = new Queue<TaskCompletionSource<bool>>();
    private readonly int _capacity;
    private readonly long _maxBytes;
    private readonly Func<T, int>? _byteSizer;
    private readonly bool _dropOldest;
    private long _totalBytes;
    private bool _closed;
    private Exception? _error;

    public AsyncQueue(int capacity, bool dropOldest = false, long maxBytes = 0, Func<T, int>? byteSizer = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _capacity = capacity;
        _dropOldest = dropOldest;
        _maxBytes = maxBytes;
        _byteSizer = byteSizer;
    }

    public bool IsFull
    {
        get
        {
            lock (_gate)
            {
                return !_closed && !_dropOldest && _items.Count >= _capacity;
            }
        }
    }

    internal enum EnqueueStatus
    {
        Enqueued,
        Closed,
        Full,
    }

    public bool TryEnqueue(T item) => TryEnqueueDetailed(item) != EnqueueStatus.Full;

    public EnqueueStatus TryEnqueueDetailed(T item)
    {
        lock (_gate)
        {
            if (_closed) return EnqueueStatus.Closed;
            int itemBytes = _byteSizer != null ? Math.Max(0, _byteSizer(item)) : 0;
            if (_dropOldest)
            {
                while (_items.Count >= _capacity || (_maxBytes > 0 && itemBytes > 0 && _items.Count > 0 && _totalBytes + itemBytes > _maxBytes))
                {
                    var dropped = _items.Dequeue();
                    if (_byteSizer != null)
                    {
                        _totalBytes = Math.Max(0, _totalBytes - Math.Max(0, _byteSizer(dropped)));
                    }
                }
            }
            else if (_items.Count >= _capacity || (_maxBytes > 0 && itemBytes > 0 && _totalBytes + itemBytes > _maxBytes))
            {
                return EnqueueStatus.Full;
            }

            _items.Enqueue(item);
            _totalBytes += itemBytes;
            while (_waiters.Count > 0)
            {
                var waiter = _waiters.Dequeue();
                if (waiter.TrySetResult(true))
                {
                    break;
                }
            }
            return EnqueueStatus.Enqueued;
        }
    }

    public void EnqueueDropOldest(T item) => TryEnqueue(item);

    public bool TryDequeue(out T item)
    {
        lock (_gate)
        {
            if (_items.Count > 0)
            {
                item = _items.Dequeue();
                if (_byteSizer != null)
                {
                    _totalBytes = Math.Max(0, _totalBytes - Math.Max(0, _byteSizer(item)));
                }
                return true;
            }
            item = default!;
            return false;
        }
    }

    public void Complete(Exception? error = null)
    {
        List<TaskCompletionSource<bool>>? toWake = null;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _error = error;
            if (_waiters.Count > 0)
            {
                toWake = new List<TaskCompletionSource<bool>>(_waiters);
                _waiters.Clear();
            }
        }
        if (toWake != null)
        {
            foreach (var w in toWake) w.TrySetResult(false);
        }
    }

    public void FailAndClear(Exception error)
    {
        List<TaskCompletionSource<bool>>? toWake = null;
        lock (_gate)
        {
            _items.Clear();
            _totalBytes = 0;
            if (!_closed)
            {
                _closed = true;
                _error = error;
            }
            else if (_error == null)
            {
                _error = error;
            }
            if (_waiters.Count > 0)
            {
                toWake = new List<TaskCompletionSource<bool>>(_waiters);
                _waiters.Clear();
            }
        }
        if (toWake != null)
        {
            foreach (var w in toWake) w.TrySetResult(false);
        }
    }

    public async ValueTask<(bool HasItem, T Item)> DequeueAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<bool> waiter;
            lock (_gate)
            {
                if (_items.Count > 0)
                {
                    var item = _items.Dequeue();
                    if (_byteSizer != null)
                    {
                        _totalBytes = Math.Max(0, _totalBytes - Math.Max(0, _byteSizer(item)));
                    }
                    return (true, item);
                }
                if (_closed)
                {
                    if (_error != null)
                    {
                        throw _error;
                    }
                    return (false, default!);
                }
                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(waiter);
            }

            using var reg = cancellationToken.Register(
                () => waiter.TrySetCanceled(cancellationToken));
            await waiter.Task.ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Local QUIC endpoint bound to a UDP socket with RFC 7250 Ed25519 RPK identity.
/// </summary>
public sealed class QuicEndpoint : IDisposable
{
    /// <summary>Default ALPN identifier negotiated by CultNet QUIC endpoints.</summary>
    public const string DefaultApplicationProtocol = "cultnet-quic-v1";

    private readonly QuicRuntime _runtime;
    private readonly ulong _endpointId;
    private readonly AsyncQueue<QuicConnection> _acceptQueue = new AsyncQueue<QuicConnection>(capacity: 512);
    private int _closed;

    private QuicEndpoint(
        QuicRuntime runtime,
        ulong endpointId,
        IPEndPoint localEndPoint,
        QuicPeerId localPeerId,
        string applicationProtocol)
    {
        _runtime = runtime;
        _endpointId = endpointId;
        LocalEndPoint = localEndPoint;
        LocalPeerId = localPeerId;
        ApplicationProtocol = applicationProtocol;
    }

    /// <summary>Binds a server-capable QUIC endpoint.</summary>
    public static QuicEndpoint BindServer(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        QuicTrustPolicy? clientTrust = null)
        => BindInternal(runtime, bindEndPoint, identity, enableServer: true, clientTrust ?? QuicTrustPolicy.Default, applicationProtocol: null);

    /// <summary>Binds a server-capable QUIC endpoint negotiating <paramref name="applicationProtocol"/>.</summary>
    public static QuicEndpoint BindServer(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        QuicTrustPolicy? clientTrust,
        string? applicationProtocol)
        => BindInternal(runtime, bindEndPoint, identity, enableServer: true, clientTrust ?? QuicTrustPolicy.Default, applicationProtocol);

    /// <summary>Binds a client-only QUIC endpoint.</summary>
    public static QuicEndpoint BindClient(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        QuicTrustPolicy? serverTrust = null)
        => BindInternal(runtime, bindEndPoint, identity, enableServer: false, serverTrust ?? QuicTrustPolicy.Default, applicationProtocol: null);

    /// <summary>Binds a client-only QUIC endpoint negotiating <paramref name="applicationProtocol"/>.</summary>
    public static QuicEndpoint BindClient(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        QuicTrustPolicy? serverTrust,
        string? applicationProtocol)
        => BindInternal(runtime, bindEndPoint, identity, enableServer: false, serverTrust ?? QuicTrustPolicy.Default, applicationProtocol);

    /// <summary>Binds a dual-peer QUIC endpoint capable of both accepting and initiating connections.</summary>
    public static QuicEndpoint BindDual(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        QuicTrustPolicy? trust = null)
        => BindInternal(runtime, bindEndPoint, identity, enableServer: true, trust ?? QuicTrustPolicy.Default, applicationProtocol: null);

    /// <summary>Binds a dual-peer QUIC endpoint negotiating <paramref name="applicationProtocol"/>.</summary>
    public static QuicEndpoint BindDual(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        QuicTrustPolicy? trust,
        string? applicationProtocol)
        => BindInternal(runtime, bindEndPoint, identity, enableServer: true, trust ?? QuicTrustPolicy.Default, applicationProtocol);

    private static unsafe QuicEndpoint BindInternal(
        QuicRuntime runtime,
        IPEndPoint bindEndPoint,
        QuicRpkIdentity identity,
        bool enableServer,
        QuicTrustPolicy trust,
        string? applicationProtocol)
    {
        if (runtime == null) throw new ArgumentNullException(nameof(runtime));
        if (bindEndPoint == null) throw new ArgumentNullException(nameof(bindEndPoint));
        if (identity == null) throw new ArgumentNullException(nameof(identity));
        if (trust == null) throw new ArgumentNullException(nameof(trust));

        var trimmedAlpn = string.IsNullOrWhiteSpace(applicationProtocol)
            ? null
            : applicationProtocol!.Trim();
        byte[]? alpnUtf8 = null;
        if (trimmedAlpn != null)
        {
            if (trimmedAlpn.IndexOf('\0') >= 0)
            {
                throw new ArgumentException(
                    "ALPN identifier cannot contain null characters.",
                    nameof(applicationProtocol));
            }
            var alpnByteCount = Encoding.UTF8.GetByteCount(trimmedAlpn);
            if (alpnByteCount > 255)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(applicationProtocol),
                    $"ALPN identifier exceeds maximum length of 255 UTF-8 bytes ({alpnByteCount} bytes).");
            }
            alpnUtf8 = new byte[alpnByteCount + 1];
            Encoding.UTF8.GetBytes(trimmedAlpn, 0, trimmedAlpn.Length, alpnUtf8, 0);
        }
        var effectiveAlpn = trimmedAlpn ?? DefaultApplicationProtocol;

        var bindUtf8 = Encoding.UTF8.GetBytes(bindEndPoint.ToString() + "\0");
        var seed = identity.GetSeedUnsafe();
        var allowCount = trust.AllowedPeers.Count;
        var allowBytes = allowCount > 0 ? new byte[allowCount * QuicPeerId.Size] : Array.Empty<byte>();
        for (int i = 0; i < allowCount; i++)
        {
            trust.AllowedPeers[i].AsSpan().CopyTo(allowBytes.AsSpan(i * QuicPeerId.Size, QuicPeerId.Size));
        }

        ulong endpointId;
        ushort boundPort;
        QuicEndpoint endpoint;
        lock (runtime.RegistrationGate)
        {
            runtime.ThrowIfPumpFailed();
            fixed (byte* pBind = bindUtf8)
            fixed (byte* pSeed = seed)
            fixed (byte* pAllow = allowBytes)
            fixed (byte* pAlpn = alpnUtf8)
            {
                var rc = NativeMethods.EndpointOpen(
                    runtime.Handle,
                    pBind,
                    pSeed,
                    enableServer ? NativeMethods.EndpointEnableServer : NativeMethods.EndpointClientOnly,
                    (uint)trust.Mode,
                    allowCount > 0 ? pAllow : null,
                    allowCount,
                    out endpointId,
                    out boundPort,
                    alpnUtf8 != null ? pAlpn : null);
                if (rc != NativeMethods.Ok || endpointId == 0)
                {
                    throw new InvalidOperationException($"cultnet_quic_endpoint_open failed ({rc}): {runtime.ReadLastError()}");
                }
            }

            var localEp = new IPEndPoint(bindEndPoint.Address, boundPort);
            endpoint = new QuicEndpoint(runtime, endpointId, localEp, identity.PeerId, effectiveAlpn);
            runtime.RegisterEndpoint(endpointId, endpoint);
        }
        return endpoint;
    }

    /// <summary>Local bound UDP endpoint (including ephemeral port).</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Bound UDP port.</summary>
    public ushort BoundPort => (ushort)LocalEndPoint.Port;

    /// <summary>Local Ed25519 RPK <see cref="QuicPeerId"/>.</summary>
    public QuicPeerId LocalPeerId { get; }

    /// <summary>Application-Layer Protocol Negotiation identifier configured on this endpoint.</summary>
    public string ApplicationProtocol { get; }

    /// <summary>Dynamically allows or revokes <paramref name="peerId"/> on an AllowList endpoint.</summary>
    public unsafe bool SetPeerAllowed(QuicPeerId peerId, bool allowed)
    {
        if (!peerId.IsValid) throw new ArgumentException("PeerId must be valid.", nameof(peerId));
        if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(QuicEndpoint));

        var bytes = peerId.ToArray();
        fixed (byte* pPeer = bytes)
        {
            var rc = NativeMethods.EndpointSetPeerAllowed(_runtime.Handle, _endpointId, pPeer, allowed ? 1 : 0);
            return rc == NativeMethods.Ok;
        }
    }

    /// <summary>Accepts the next inbound RPK-authenticated connection, or `null` when the endpoint closes.</summary>
    public async ValueTask<QuicConnection?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        var (hasItem, conn) = await _acceptQueue.DequeueAsync(cancellationToken).ConfigureAwait(false);
        return hasItem ? conn : null;
    }

    /// <summary>Initiates an outbound QUIC connection, optionally pinning <paramref name="expectedPeerId"/>.</summary>
    public async Task<QuicConnection> ConnectAsync(
        IPEndPoint remoteEndPoint,
        QuicPeerId? expectedPeerId = null,
        string? serverName = null,
        CancellationToken cancellationToken = default)
    {
        if (remoteEndPoint == null) throw new ArgumentNullException(nameof(remoteEndPoint));
        if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(QuicEndpoint));
        if (expectedPeerId.HasValue && !expectedPeerId.Value.IsValid)
        {
            throw new ArgumentException("Expected PeerId must be valid.", nameof(expectedPeerId));
        }

        var remoteUtf8 = Encoding.UTF8.GetBytes(remoteEndPoint.ToString() + "\0");
        var sniUtf8 = string.IsNullOrWhiteSpace(serverName)
            ? null
            : Encoding.UTF8.GetBytes(serverName + "\0");
        var peerBytes = expectedPeerId.HasValue ? expectedPeerId.Value.ToArray() : null;

        QuicConnection conn;
        lock (_runtime.RegistrationGate)
        {
            _runtime.ThrowIfPumpFailed();
            ulong connId;
            unsafe
            {
                fixed (byte* pRemote = remoteUtf8)
                fixed (byte* pSni = sniUtf8)
                fixed (byte* pPeer = peerBytes)
                {
                    var rc = NativeMethods.ConnectionOpen(
                        _runtime.Handle,
                        _endpointId,
                        pRemote,
                        sniUtf8 != null ? pSni : null,
                        peerBytes != null ? pPeer : null,
                        out connId);
                    if (rc != NativeMethods.Ok || connId == 0)
                    {
                        throw new IOException($"cultnet_quic_connection_open failed ({rc}): {_runtime.ReadLastError()}");
                    }
                }
            }

            conn = new QuicConnection(_runtime, connId, expectedPeerId ?? default, isConnected: false);
            _runtime.RegisterConnection(connId, conn);
        }

        try
        {
            await conn.WaitUntilConnectedAsync(cancellationToken).ConfigureAwait(false);
            return conn;
        }
        catch
        {
            conn.Dispose();
            conn.ObserveConnectedFault();
            throw;
        }
    }

    internal bool IsAcceptQueueFull => _acceptQueue.IsFull;

    internal AsyncQueue<QuicConnection>.EnqueueStatus TryOnConnectionAccepted(QuicConnection connection)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return AsyncQueue<QuicConnection>.EnqueueStatus.Closed;
        }
        return _acceptQueue.TryEnqueueDetailed(connection);
    }

    internal void OnClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _acceptQueue.Complete();
        }
    }

    /// <summary>Closes the native endpoint and stops accepting new connections.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _acceptQueue.Complete();
        _runtime.UnregisterEndpoint(_endpointId);
        try
        {
            NativeMethods.EndpointClose(_runtime.Handle, _endpointId);
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// Active or closed QUIC connection carrying verified remote <see cref="RemotePeerId"/>,
/// RFC 9221 unreliable datagrams, and reliable streams.
/// </summary>
public sealed class QuicConnection : IDisposable
{
    private readonly QuicRuntime _runtime;
    private readonly ulong _connectionId;
    private readonly TaskCompletionSource<bool> _connectedTcs =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _disconnectedTcs =
        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AsyncQueue<byte[]> _datagramQueue = new AsyncQueue<byte[]>(capacity: 1024, dropOldest: true);
    private readonly AsyncQueue<QuicStream> _inboundStreamQueue = new AsyncQueue<QuicStream>(capacity: 512);
    private readonly ConcurrentDictionary<ulong, QuicStream> _childStreams = new ConcurrentDictionary<ulong, QuicStream>();
    private int _closed;
    private int _connected;

    internal QuicConnection(QuicRuntime runtime, ulong connectionId, QuicPeerId remotePeerId, bool isConnected)
    {
        _runtime = runtime;
        _connectionId = connectionId;
        RemotePeerId = remotePeerId;
        if (isConnected)
        {
            _connected = 1;
            _connectedTcs.TrySetResult(true);
        }
    }

    /// <summary>Native monotonic connection identifier.</summary>
    public ulong ConnectionId => _connectionId;

    /// <summary>Verified remote <see cref="QuicPeerId"/> from TLS 1.3 RFC 7250 RPK handshake.</summary>
    public QuicPeerId RemotePeerId { get; private set; }

    /// <summary>True once the handshake has succeeded and before shutdown.</summary>
    public bool IsConnected => Volatile.Read(ref _connected) != 0 && Volatile.Read(ref _closed) == 0;

    /// <summary>True once `CONNECTION_SHUTDOWN` has been observed or local close ran.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Application or transport shutdown code if closed.</summary>
    public ulong? CloseCode { get; private set; }

    /// <summary>UTF-8 shutdown reason if closed.</summary>
    public string? CloseReason { get; private set; }

    /// <summary>Raised when the connection shuts down.</summary>
    public event Action<QuicConnection>? Disconnected;

    /// <summary>Maximum RFC 9221 unreliable datagram payload size currently permitted.</summary>
    public int MaxDatagramSize
    {
        get
        {
            ThrowIfClosed();
            var rc = NativeMethods.ConnectionMaxDatagramSize(_runtime.Handle, _connectionId, out var max);
            if (rc != NativeMethods.Ok)
            {
                throw new IOException($"cultnet_quic_connection_max_datagram_size failed ({rc}): {_runtime.ReadLastError()}");
            }
            return max;
        }
    }

    /// <summary>Sends an unreliable RFC 9221 datagram, failing closed if payload exceeds <see cref="MaxDatagramSize"/>.</summary>
    public unsafe void SendDatagram(ReadOnlySpan<byte> payload)
    {
        ThrowIfClosed();
        fixed (byte* pPayload = payload)
        {
            var rc = NativeMethods.ConnectionSendDatagram(_runtime.Handle, _connectionId, pPayload, payload.Length);
            if (rc == NativeMethods.Ok) return;
            if (rc == NativeMethods.ErrBadArgument)
            {
                throw new ArgumentOutOfRangeException(nameof(payload), _runtime.ReadLastError());
            }
            throw new IOException($"cultnet_quic_connection_send_datagram failed ({rc}): {_runtime.ReadLastError()}");
        }
    }

    /// <summary>Non-blocking dequeue of an arrived RFC 9221 datagram.</summary>
    public bool TryReceiveDatagram(out byte[] payload) => _datagramQueue.TryDequeue(out payload);

    /// <summary>Asynchronously awaits the next RFC 9221 datagram.</summary>
    public async ValueTask<byte[]> ReceiveDatagramAsync(CancellationToken cancellationToken = default)
    {
        var (hasItem, data) = await _datagramQueue.DequeueAsync(cancellationToken).ConfigureAwait(false);
        if (!hasItem)
        {
            throw new IOException($"QUIC connection closed while awaiting datagram ({CloseReason ?? "closed"}).");
        }
        return data;
    }

    /// <summary>Opens an outbound reliable bidirectional stream.</summary>
    public Task<QuicStream> OpenBidirectionalStreamAsync(CancellationToken cancellationToken = default)
        => OpenStreamInternalAsync(bidirectional: true, cancellationToken);

    /// <summary>Opens an outbound reliable unidirectional stream.</summary>
    public Task<QuicStream> OpenUnidirectionalStreamAsync(CancellationToken cancellationToken = default)
        => OpenStreamInternalAsync(bidirectional: false, cancellationToken);

    private Task<QuicStream> OpenStreamInternalAsync(bool bidirectional, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfClosed();
        QuicStream stream;
        lock (_runtime.RegistrationGate)
        {
            _runtime.ThrowIfPumpFailed();
            var rc = NativeMethods.StreamOpen(_runtime.Handle, _connectionId, bidirectional ? 1 : 0, out var streamId);
            if (rc != NativeMethods.Ok || streamId == 0)
            {
                throw new IOException($"cultnet_quic_stream_open failed ({rc}): {_runtime.ReadLastError()}");
            }
            stream = new QuicStream(_runtime, this, streamId, isUnidirectional: !bidirectional, isInbound: false);
            _childStreams[streamId] = stream;
            _runtime.RegisterStream(streamId, stream);
        }
        return Task.FromResult(stream);
    }

    /// <summary>Accepts the next inbound stream opened by the peer, or `null` on connection shutdown.</summary>
    public async ValueTask<QuicStream?> AcceptStreamAsync(CancellationToken cancellationToken = default)
    {
        var (hasItem, stream) = await _inboundStreamQueue.DequeueAsync(cancellationToken).ConfigureAwait(false);
        return hasItem ? stream : null;
    }

    /// <summary>Awaits connection shutdown.</summary>
    public async Task WaitForDisconnectedAsync(CancellationToken cancellationToken = default)
    {
        if (IsClosed || _disconnectedTcs.Task.IsCompleted) return;
        await AwaitTaskWithCancellationAsync(_disconnectedTcs.Task, cancellationToken).ConfigureAwait(false);
    }

    internal async Task WaitUntilConnectedAsync(CancellationToken cancellationToken)
    {
        await AwaitTaskWithCancellationAsync(_connectedTcs.Task, cancellationToken).ConfigureAwait(false);
    }

    internal void ObserveConnectedFault()
    {
        var task = _connectedTcs.Task;
        if (task.IsFaulted)
        {
            _ = task.Exception;
        }
        else if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static async Task AwaitTaskWithCancellationAsync(Task targetTask, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            await targetTask.ConfigureAwait(false);
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancellationToken.Register(
            static s => ((TaskCompletionSource<bool>)s!).TrySetResult(true),
            cancelTcs);
        var completed = await Task.WhenAny(targetTask, cancelTcs.Task).ConfigureAwait(false);
        if (completed == cancelTcs.Task)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        await targetTask.ConfigureAwait(false);
    }

    internal void OnConnected(QuicPeerId verifiedPeerId)
    {
        RemotePeerId = verifiedPeerId;
        Interlocked.Exchange(ref _connected, 1);
        _connectedTcs.TrySetResult(true);
    }

    internal void OnShutdown(ulong code, string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        CloseCode = code;
        CloseReason = reason;
        _connectedTcs.TrySetException(new IOException($"QUIC connection shutdown ({code}): {reason}"));
        _datagramQueue.Complete();
        _inboundStreamQueue.Complete();
        CompleteChildStreams(code, reason);
        _disconnectedTcs.TrySetResult(true);
        var handler = Disconnected;
        if (handler != null)
        {
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (conn, h) = ((QuicConnection, Action<QuicConnection>))state!;
                foreach (var d in h.GetInvocationList())
                {
                    try
                    {
                        ((Action<QuicConnection>)d)(conn);
                    }
                    catch
                    {
                        // Isolate subscriber exceptions from ThreadPool and pump thread stability.
                    }
                }
            }, (this, handler));
        }
    }

    internal bool IsInboundStreamQueueFull => _inboundStreamQueue.IsFull;

    internal void OnDatagramReceived(byte[] payload) => _datagramQueue.EnqueueDropOldest(payload);

    internal AsyncQueue<QuicStream>.EnqueueStatus TryOnStreamOpened(QuicStream stream)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return AsyncQueue<QuicStream>.EnqueueStatus.Closed;
        }
        _childStreams[stream.StreamId] = stream;
        if (Volatile.Read(ref _closed) != 0)
        {
            _childStreams.TryRemove(stream.StreamId, out _);
            return AsyncQueue<QuicStream>.EnqueueStatus.Closed;
        }
        var status = _inboundStreamQueue.TryEnqueueDetailed(stream);
        if (status != AsyncQueue<QuicStream>.EnqueueStatus.Enqueued)
        {
            _childStreams.TryRemove(stream.StreamId, out _);
        }
        return status;
    }

    internal void UnregisterChildStream(ulong streamId) => _childStreams.TryRemove(streamId, out _);

    private void CompleteChildStreams(ulong code, string reason)
    {
        foreach (var kv in _childStreams)
        {
            if (_childStreams.TryRemove(kv.Key, out var stream))
            {
                _runtime.UnregisterStream(kv.Key);
                stream.OnParentConnectionClosed(code, reason);
            }
        }
    }

    /// <summary>Closes the QUIC connection with an optional application error code and reason.</summary>
    public unsafe void Close(ulong errorCode = 0, string? reason = null)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        CloseCode = errorCode;
        CloseReason = reason ?? "closed";
        _connectedTcs.TrySetException(new IOException($"QUIC connection closed locally ({errorCode}): {CloseReason}"));
        _datagramQueue.Complete();
        _inboundStreamQueue.Complete();
        CompleteChildStreams(errorCode, CloseReason);
        _disconnectedTcs.TrySetResult(true);

        _runtime.UnregisterConnection(_connectionId);
        try
        {
            var reasonUtf8 = string.IsNullOrEmpty(reason) ? null : Encoding.UTF8.GetBytes(reason + "\0");
            fixed (byte* pReason = reasonUtf8)
            {
                NativeMethods.ConnectionClose(_runtime.Handle, _connectionId, errorCode, reasonUtf8 != null ? pReason : null);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            throw new IOException($"QUIC connection {_connectionId} is closed ({CloseReason ?? "closed"}).");
        }
    }

    /// <summary>Disposes and closes the connection.</summary>
    public void Dispose() => Close(0, "disposed");
}

/// <summary>
/// Reliable bidirectional or unidirectional QUIC stream carrying raw bytes + FIN.
/// </summary>
public sealed class QuicStream : IDisposable
{
    internal readonly struct Chunk
    {
        public readonly byte[] Data;
        public readonly bool Fin;

        public Chunk(byte[] data, bool fin)
        {
            Data = data;
            Fin = fin;
        }
    }

    /// <summary>Maximum number of queued inbound chunks per stream before resetting the stalled stream.</summary>
    internal const int MaxStreamRecvChunks = 4096;

    /// <summary>Maximum total queued inbound bytes per stream (8 MiB) before resetting the stalled stream.</summary>
    internal const long MaxStreamRecvBytes = 8 * 1024 * 1024;

    private readonly QuicRuntime _runtime;
    private readonly QuicConnection _connection;
    private readonly ulong _streamId;
    private readonly bool _hasRecvHalf;
    private readonly AsyncQueue<Chunk> _recvQueue = new AsyncQueue<Chunk>(
        capacity: MaxStreamRecvChunks,
        dropOldest: false,
        maxBytes: MaxStreamRecvBytes,
        byteSizer: static chunk => chunk.Data.Length);
    private readonly CultNetQuicFrameCodec.IncrementalFramer _framer = new CultNetQuicFrameCodec.IncrementalFramer();
    private readonly Queue<byte[]> _decodedFrames = new Queue<byte[]>();
    private int _closed;
    private bool _recvEof;
    private volatile bool _sawFin;

    internal QuicStream(QuicRuntime runtime, QuicConnection connection, ulong streamId, bool isUnidirectional, bool isInbound)
    {
        _runtime = runtime;
        _connection = connection;
        _streamId = streamId;
        IsUnidirectional = isUnidirectional;
        _hasRecvHalf = !isUnidirectional || isInbound;
    }

    /// <summary>Native monotonic stream identifier.</summary>
    public ulong StreamId => _streamId;

    /// <summary>True for unidirectional streams.</summary>
    public bool IsUnidirectional { get; }

    /// <summary>True once the stream has closed.</summary>
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Queues raw bytes (and optional FIN) synchronously onto the stream.</summary>
    public unsafe void Send(ReadOnlySpan<byte> payload, bool fin = false)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            throw new IOException($"QUIC stream {_streamId} is closed.");
        }
        fixed (byte* pPayload = payload)
        {
            var rc = NativeMethods.StreamSend(_runtime.Handle, _streamId, pPayload, payload.Length, fin ? 1 : 0);
            if (rc == NativeMethods.Ok) return;
            if (rc == NativeMethods.ErrBackpressure)
            {
                throw new InvalidOperationException("QUIC stream outbound queue is full (backpressure).");
            }
            throw new IOException($"cultnet_quic_stream_send failed ({rc}): {_runtime.ReadLastError()}");
        }
    }

    /// <summary>Asynchronously queues raw bytes (and optional FIN), yielding with bounded backoff if outbound backpressure occurs.</summary>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, bool fin = false, CancellationToken cancellationToken = default)
    {
        const int maxChunkBytes = 1024 * 1024;
        int offset = 0;
        int backoffMs = 1;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _closed) != 0)
            {
                throw new IOException($"QUIC stream {_streamId} is closed.");
            }

            int remaining = payload.Length - offset;
            int chunkLen = Math.Min(remaining, maxChunkBytes);
            bool isFinalChunk = offset + chunkLen == payload.Length;
            bool sendFin = fin && isFinalChunk;

            int rc = TrySendRaw(payload.Span.Slice(offset, chunkLen), sendFin);
            if (rc == NativeMethods.Ok)
            {
                offset += chunkLen;
                if (offset == payload.Length)
                {
                    return;
                }
                backoffMs = 1;
                continue;
            }
            if (rc == NativeMethods.ErrBackpressure)
            {
                if (backoffMs <= 1)
                {
                    await Task.Yield();
                }
                else
                {
                    await Task.Delay(backoffMs, cancellationToken).ConfigureAwait(false);
                }
                backoffMs = Math.Min(backoffMs * 2, 25);
                continue;
            }
            throw new IOException($"cultnet_quic_stream_send failed ({rc}): {_runtime.ReadLastError()}");
        }
    }

    private unsafe int TrySendRaw(ReadOnlySpan<byte> payload, bool fin)
    {
        fixed (byte* pPayload = payload)
        {
            return NativeMethods.StreamSend(_runtime.Handle, _streamId, pPayload, payload.Length, fin ? 1 : 0);
        }
    }

    /// <summary>Encodes <paramref name="payload"/> with a 4-byte BE length prefix and sends it on the stream.</summary>
    public void SendFramed(ReadOnlySpan<byte> payload, bool fin = false)
    {
        var frame = CultNetQuicFrameCodec.EncodeFrame(payload);
        Send(frame, fin);
    }

    /// <summary>Reads the next raw stream chunk and FIN flag.</summary>
    public async ValueTask<(byte[] Data, bool Fin)> ReadChunkAsync(CancellationToken cancellationToken = default)
    {
        if (_recvEof) return (Array.Empty<byte>(), true);
        var (hasItem, chunk) = await _recvQueue.DequeueAsync(cancellationToken).ConfigureAwait(false);
        if (!hasItem)
        {
            _recvEof = true;
            return (Array.Empty<byte>(), true);
        }
        if (chunk.Fin)
        {
            _recvEof = true;
        }
        return (chunk.Data, chunk.Fin);
    }

    /// <summary>Reads the next non-empty byte chunk, or `null` on EOF/FIN.</summary>
    public async ValueTask<byte[]?> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var (data, fin) = await ReadChunkAsync(cancellationToken).ConfigureAwait(false);
            if (data.Length > 0) return data;
            if (fin) return null;
        }
    }

    /// <summary>Reads one complete 4-byte BE length-prefixed frame, or `null` on clean EOF.</summary>
    public async ValueTask<byte[]?> ReadFramedAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_decodedFrames.Count > 0)
            {
                return _decodedFrames.Dequeue();
            }
            var (data, fin) = await ReadChunkAsync(cancellationToken).ConfigureAwait(false);
            if (data.Length > 0)
            {
                var frames = _framer.Push(data);
                for (int i = 0; i < frames.Count; i++)
                {
                    _decodedFrames.Enqueue(frames[i]);
                }
                if (_decodedFrames.Count > 0)
                {
                    return _decodedFrames.Dequeue();
                }
            }
            if (fin)
            {
                if (_framer.BufferedBytes > 0)
                {
                    throw new EndOfStreamException(
                        $"QUIC stream {_streamId} ended mid-frame with {_framer.BufferedBytes} incomplete bytes.");
                }
                return null;
            }
        }
    }

    internal bool TryOnData(byte[] payload, bool fin)
    {
        if (!_recvQueue.TryEnqueue(new Chunk(payload, fin)))
        {
            return false;
        }
        if (fin)
        {
            _sawFin = true;
        }
        return true;
    }

    internal void FailOverflow(IOException overflowError)
    {
        Interlocked.Exchange(ref _closed, 1);
        _connection.UnregisterChildStream(_streamId);
        _recvQueue.FailAndClear(overflowError);
    }

    internal void OnParentConnectionClosed(ulong code, string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _recvQueue.Complete(new IOException($"Parent QUIC connection closed ({code}): {reason}"));
        }
    }

    internal void OnClosed(ulong code)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _connection.UnregisterChildStream(_streamId);
            if (code != 0)
            {
                _recvQueue.Complete(new IOException($"QUIC stream {_streamId} closed with error code {code}."));
            }
            else if (_hasRecvHalf && !_sawFin)
            {
                _recvQueue.Complete(new EndOfStreamException($"QUIC stream {_streamId} closed before FIN."));
            }
            else
            {
                _recvQueue.Complete();
            }
        }
    }

    /// <summary>Aborts/closes the stream.</summary>
    public void Close(ulong errorCode = 0)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _recvQueue.Complete();
        _connection.UnregisterChildStream(_streamId);
        _runtime.UnregisterStream(_streamId);
        try
        {
            NativeMethods.StreamClose(_runtime.Handle, _streamId, errorCode);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Disposes and closes the stream.</summary>
    public void Dispose() => Close(0);
}
