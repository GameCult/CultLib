using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace GameCult.Networking.Quic;

/// <summary>
/// Owns the native `cultnet_quic` runtime handle and the single background poll-queue pump thread.
/// Disposing stops the pump thread cleanly and quiesces the native runtime before releasing handles.
/// </summary>
public sealed class QuicRuntime : IDisposable
{
    private const int PumpPollTimeoutMs = 25;

    private readonly CultNetQuicRuntimeHandle _handle;
    private readonly PumpSharedState _pumpState;
    private readonly Thread _pumpThread;
    private readonly ConcurrentDictionary<ulong, QuicEndpoint> _endpoints = new ConcurrentDictionary<ulong, QuicEndpoint>();
    private readonly ConcurrentDictionary<ulong, QuicConnection> _connections = new ConcurrentDictionary<ulong, QuicConnection>();
    private readonly ConcurrentDictionary<ulong, QuicStream> _streams = new ConcurrentDictionary<ulong, QuicStream>();
    internal readonly object RegistrationGate = new object();
    private bool _pumpFailed;
    private Exception? _pumpFailure;
    private volatile bool _disposed;

    /// <summary>Raised when the background event pump encounters an unexpected native or dispatch error.</summary>
    public event Action<Exception>? PumpError;

    /// <summary>Opens a new native QUIC runtime and starts its single event pump thread.</summary>
    public QuicRuntime()
    {
        var rc = NativeMethods.RuntimeOpen(out _handle);
        if (rc != NativeMethods.Ok || _handle.IsInvalid)
        {
            throw new InvalidOperationException($"cultnet_quic_runtime_open failed with code {rc}.");
        }

        _pumpState = new PumpSharedState(_handle.DangerousGetHandle());
        _handle.AttachPumpState(_pumpState);

        var weakSelf = new WeakReference<QuicRuntime>(this);
        var state = _pumpState;
        _pumpThread = new Thread(() => PumpEntry(weakSelf, state))
        {
            IsBackground = true,
            Name = "GameCult.Quic.Pump",
        };
        _pumpThread.Start();
    }

    /// <summary>Finalizer ensuring the pump thread stops if <see cref="Dispose"/> was not called.</summary>
    ~QuicRuntime()
    {
        _pumpState.Stop = true;
    }

    internal CultNetQuicRuntimeHandle Handle
    {
        get
        {
            if (_disposed || _handle.IsInvalid)
            {
                throw new ObjectDisposedException(nameof(QuicRuntime));
            }
            return _handle;
        }
    }

    internal void ThrowIfPumpFailed()
    {
        if (_pumpFailed)
        {
            throw new IOException("QUIC runtime pump has failed.", _pumpFailure);
        }
    }

    internal void RegisterEndpoint(ulong endpointId, QuicEndpoint endpoint)
    {
        lock (RegistrationGate)
        {
            ThrowIfPumpFailed();
            _endpoints[endpointId] = endpoint;
        }
    }

    internal void UnregisterEndpoint(ulong endpointId) => _endpoints.TryRemove(endpointId, out _);

    internal void RegisterConnection(ulong connectionId, QuicConnection connection)
    {
        lock (RegistrationGate)
        {
            ThrowIfPumpFailed();
            _connections[connectionId] = connection;
        }
    }

    internal void UnregisterConnection(ulong connectionId) => _connections.TryRemove(connectionId, out _);

    internal void RegisterStream(ulong streamId, QuicStream stream)
    {
        lock (RegistrationGate)
        {
            ThrowIfPumpFailed();
            _streams[streamId] = stream;
        }
    }

    internal void UnregisterStream(ulong streamId) => _streams.TryRemove(streamId, out _);

    internal unsafe string ReadLastError()
    {
        if (_disposed || _handle.IsInvalid) return "QuicRuntime disposed.";
        var buf = stackalloc byte[512];
        var len = NativeMethods.LastError(_handle, buf, 512);
        return len > 0 ? Encoding.UTF8.GetString(buf, len) : "Unknown native QUIC error.";
    }

    private static unsafe void PumpEntry(WeakReference<QuicRuntime> weakRuntime, PumpSharedState state)
    {
        state.PumpThread = Thread.CurrentThread;
        var buffer = new byte[4096];
        Exception? fatalError = null;
        try
        {
            while (!state.Stop)
            {
                CultNetQuicEvent evt;
                int required;
                int rc;
                fixed (byte* pBuf = buffer)
                {
                    rc = NativeMethods.NextEventRaw(state.NativePtr, PumpPollTimeoutMs, out evt, pBuf, buffer.Length, out required);
                }

                if (rc == NativeMethods.BufferTooSmall)
                {
                    var nextSize = Math.Max(required, buffer.Length * 2);
                    buffer = new byte[nextSize];
                    continue;
                }
                if (rc == NativeMethods.Ok)
                {
                    continue;
                }
                if (rc != NativeMethods.EventDelivered)
                {
                    fatalError = new InvalidOperationException($"cultnet_quic_next_event failed with code {rc}.");
                    ReportPumpError(weakRuntime, fatalError);
                    break;
                }

                byte[] payload = evt.PayloadLength > 0
                    ? buffer.AsSpan(0, evt.PayloadLength).ToArray()
                    : Array.Empty<byte>();
                try
                {
                    if (!DispatchToWeakRuntime(weakRuntime, state, in evt, payload))
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    ReportPumpError(weakRuntime, ex);
                }
            }
        }
        catch (Exception ex)
        {
            fatalError = ex;
            ReportPumpError(weakRuntime, ex);
        }
        finally
        {
            if (!state.Stop)
            {
                CompleteActiveOnPumpExit(weakRuntime, fatalError);
            }
            state.Exited.Set();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CompleteActiveOnPumpExit(WeakReference<QuicRuntime> weakRuntime, Exception? fatalError)
    {
        if (!weakRuntime.TryGetTarget(out var runtime) || runtime._disposed)
        {
            return;
        }
        var reason = fatalError != null
            ? $"QUIC runtime pump exited with error: {fatalError.Message}"
            : "QUIC runtime pump exited";
        runtime.FailAllActive(reason, fatalError);
    }

    internal void FailAllActive(string reason, Exception? ex = null)
    {
        lock (RegistrationGate)
        {
            _pumpFailed = true;
            _pumpFailure = ex;

            foreach (var kv in _endpoints)
            {
                kv.Value.OnClosed();
            }
            _endpoints.Clear();

            foreach (var kv in _connections)
            {
                kv.Value.OnShutdown(1, reason);
            }
            _connections.Clear();

            foreach (var kv in _streams)
            {
                kv.Value.OnClosed(1);
            }
            _streams.Clear();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReportPumpError(WeakReference<QuicRuntime> weakRuntime, Exception ex)
    {
        Trace.TraceError($"GameCult.Quic.Pump error: {ex}");
        if (!weakRuntime.TryGetTarget(out var runtime) || runtime._disposed)
        {
            return;
        }
        runtime.RaisePumpError(ex);
    }

    internal void RaisePumpError(Exception ex)
    {
        var handler = PumpError;
        if (handler == null)
        {
            return;
        }
        foreach (var d in handler.GetInvocationList())
        {
            try
            {
                ((Action<Exception>)d)(ex);
            }
            catch (Exception subscriberEx)
            {
                Trace.TraceError($"GameCult.Quic.PumpError subscriber threw: {subscriberEx}");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DispatchToWeakRuntime(
        WeakReference<QuicRuntime> weakRuntime,
        PumpSharedState state,
        in CultNetQuicEvent evt,
        byte[] payload)
    {
        if (state.Stop || !weakRuntime.TryGetTarget(out var runtime) || runtime._disposed)
        {
            return false;
        }
        runtime.DispatchEvent(in evt, payload);
        return true;
    }

    private unsafe void DispatchEvent(in CultNetQuicEvent evt, byte[] payload)
    {
        ulong closeConnId = 0;
        ulong closeStreamId = 0;
        QuicConnection? disposeAcceptedConn = null;
        Exception? pumpError = null;

        lock (RegistrationGate)
        {
            switch (evt.EventType)
            {
                case NativeMethods.EventConnectionAccepted:
                {
                    if (_endpoints.TryGetValue(evt.EndpointId, out var ep))
                    {
                        if (ep.IsAcceptQueueFull)
                        {
                            closeConnId = evt.ConnectionId;
                            pumpError = new InvalidOperationException(
                                $"Endpoint {evt.EndpointId} accept queue saturated; rejecting connection {evt.ConnectionId}.");
                            break;
                        }
                        var peerBytes = new byte[QuicPeerId.Size];
                        fixed (byte* pSrc = evt.PeerId)
                        {
                            new ReadOnlySpan<byte>(pSrc, QuicPeerId.Size).CopyTo(peerBytes);
                        }
                        var remotePeer = QuicPeerId.FromBytes(peerBytes);
                        var conn = new QuicConnection(this, evt.ConnectionId, remotePeer, isConnected: true);
                        var acceptStatus = ep.TryOnConnectionAccepted(conn);
                        if (acceptStatus != AsyncQueue<QuicConnection>.EnqueueStatus.Enqueued)
                        {
                            disposeAcceptedConn = conn;
                            if (acceptStatus == AsyncQueue<QuicConnection>.EnqueueStatus.Full)
                            {
                                pumpError = new InvalidOperationException(
                                    $"Endpoint {evt.EndpointId} accept queue saturated; rejecting connection {evt.ConnectionId}.");
                            }
                            break;
                        }
                        _connections[evt.ConnectionId] = conn;
                    }
                    break;
                }
                case NativeMethods.EventConnectionConnected:
                {
                    if (_connections.TryGetValue(evt.ConnectionId, out var conn))
                    {
                        var peerBytes = new byte[QuicPeerId.Size];
                        fixed (byte* pSrc = evt.PeerId)
                        {
                            new ReadOnlySpan<byte>(pSrc, QuicPeerId.Size).CopyTo(peerBytes);
                        }
                        conn.OnConnected(QuicPeerId.FromBytes(peerBytes));
                    }
                    break;
                }
                case NativeMethods.EventConnectionShutdown:
                {
                    if (_connections.TryRemove(evt.ConnectionId, out var conn))
                    {
                        var reason = payload.Length > 0 ? Encoding.UTF8.GetString(payload) : "connection closed";
                        conn.OnShutdown(evt.Code, reason);
                    }
                    break;
                }
                case NativeMethods.EventDatagramReceived:
                {
                    if (_connections.TryGetValue(evt.ConnectionId, out var conn))
                    {
                        conn.OnDatagramReceived(payload);
                    }
                    break;
                }
                case NativeMethods.EventStreamOpened:
                {
                    if (_connections.TryGetValue(evt.ConnectionId, out var conn))
                    {
                        if (conn.IsInboundStreamQueueFull)
                        {
                            closeStreamId = evt.StreamId;
                            pumpError = new IOException(
                                $"Connection {evt.ConnectionId} inbound stream queue saturated; rejecting stream {evt.StreamId}.");
                            break;
                        }
                        var isUni = (evt.Flags & NativeMethods.FlagUnidirectional) != 0;
                        var stream = new QuicStream(this, conn, evt.StreamId, isUni, isInbound: true);
                        var streamStatus = conn.TryOnStreamOpened(stream);
                        if (streamStatus != AsyncQueue<QuicStream>.EnqueueStatus.Enqueued)
                        {
                            closeStreamId = evt.StreamId;
                            if (streamStatus == AsyncQueue<QuicStream>.EnqueueStatus.Full)
                            {
                                pumpError = new IOException(
                                    $"Connection {evt.ConnectionId} inbound stream queue saturated; rejecting stream {evt.StreamId}.");
                            }
                            break;
                        }
                        _streams[evt.StreamId] = stream;
                    }
                    break;
                }
                case NativeMethods.EventStreamData:
                {
                    if (_streams.TryGetValue(evt.StreamId, out var stream))
                    {
                        var fin = (evt.Flags & NativeMethods.FlagFin) != 0;
                        if (!stream.TryOnData(payload, fin))
                        {
                            _streams.TryRemove(evt.StreamId, out _);
                            var overflow = new IOException(
                                $"Stream {evt.StreamId} receive queue overflow; resetting stalled stream.");
                            stream.FailOverflow(overflow);
                            closeStreamId = evt.StreamId;
                            pumpError = overflow;
                        }
                    }
                    break;
                }
                case NativeMethods.EventStreamClosed:
                {
                    if (_streams.TryRemove(evt.StreamId, out var stream))
                    {
                        stream.OnClosed(evt.Code);
                    }
                    break;
                }
                case NativeMethods.EventEndpointClosed:
                {
                    if (_endpoints.TryRemove(evt.EndpointId, out var ep))
                    {
                        ep.OnClosed();
                    }
                    break;
                }
            }
        }

        if (disposeAcceptedConn != null)
        {
            disposeAcceptedConn.Dispose();
        }
        if (closeConnId != 0 && !_disposed && !_handle.IsInvalid)
        {
            try
            {
                NativeMethods.ConnectionClose(_handle, closeConnId, 1, null);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (closeStreamId != 0 && !_disposed && !_handle.IsInvalid)
        {
            try
            {
                NativeMethods.StreamClose(_handle, closeStreamId, 1);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        if (pumpError != null)
        {
            Trace.TraceError($"GameCult.Quic.Pump error: {pumpError}");
            RaisePumpError(pumpError);
        }
    }

    /// <summary>Stops the pump thread, cancels pending operations, and closes the native runtime.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pumpState.Stop = true;
        GC.SuppressFinalize(this);

        if (_pumpThread.IsAlive && Thread.CurrentThread != _pumpThread)
        {
            _pumpThread.Join(TimeSpan.FromSeconds(5));
        }

        foreach (var kv in _endpoints)
        {
            kv.Value.OnClosed();
        }
        _endpoints.Clear();

        foreach (var kv in _connections)
        {
            kv.Value.OnShutdown(0, "runtime disposed");
        }
        _connections.Clear();

        foreach (var kv in _streams)
        {
            kv.Value.OnClosed(0);
        }
        _streams.Clear();

        _handle.Dispose();
    }
}
