using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace GameCult.Networking.Quic;

internal enum DispatchOutcome
{
    Delivered,
    StopPump,
    Backpressure,
}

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

    internal void RegisterEndpoint(ulong endpointId, QuicEndpoint endpoint) => _endpoints[endpointId] = endpoint;
    internal void UnregisterEndpoint(ulong endpointId) => _endpoints.TryRemove(endpointId, out _);
    internal void RegisterConnection(ulong connectionId, QuicConnection connection) => _connections[connectionId] = connection;
    internal void UnregisterConnection(ulong connectionId) => _connections.TryRemove(connectionId, out _);
    internal void RegisterStream(ulong streamId, QuicStream stream) => _streams[streamId] = stream;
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
                    ReportPumpError(
                        weakRuntime,
                        new InvalidOperationException($"cultnet_quic_next_event failed with code {rc}."));
                    break;
                }

                byte[] payload = evt.PayloadLength > 0
                    ? buffer.AsSpan(0, evt.PayloadLength).ToArray()
                    : Array.Empty<byte>();
                while (!state.Stop)
                {
                    try
                    {
                        var outcome = DispatchToWeakRuntime(weakRuntime, state, in evt, payload, out var spaceWaitHandle);
                        if (outcome == DispatchOutcome.StopPump)
                        {
                            return;
                        }
                        if (outcome == DispatchOutcome.Delivered)
                        {
                            break;
                        }
                        spaceWaitHandle?.Wait(PumpPollTimeoutMs);
                    }
                    catch (Exception ex)
                    {
                        ReportPumpError(weakRuntime, ex);
                        break;
                    }
                }
            }
        }
        finally
        {
            state.Exited.Set();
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
        var handler = runtime.PumpError;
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
    private static DispatchOutcome DispatchToWeakRuntime(
        WeakReference<QuicRuntime> weakRuntime,
        PumpSharedState state,
        in CultNetQuicEvent evt,
        byte[] payload,
        out ManualResetEventSlim? spaceWaitHandle)
    {
        spaceWaitHandle = null;
        if (state.Stop || !weakRuntime.TryGetTarget(out var runtime) || runtime._disposed)
        {
            return DispatchOutcome.StopPump;
        }
        return runtime.DispatchEvent(in evt, payload, out spaceWaitHandle);
    }

    private unsafe DispatchOutcome DispatchEvent(
        in CultNetQuicEvent evt,
        byte[] payload,
        out ManualResetEventSlim? spaceWaitHandle)
    {
        spaceWaitHandle = null;
        lock (RegistrationGate)
        {
            switch (evt.EventType)
            {
                case NativeMethods.EventConnectionAccepted:
                {
                    if (_endpoints.TryGetValue(evt.EndpointId, out var ep))
                    {
                        var peerBytes = new byte[QuicPeerId.Size];
                        fixed (byte* pSrc = evt.PeerId)
                        {
                            new ReadOnlySpan<byte>(pSrc, QuicPeerId.Size).CopyTo(peerBytes);
                        }
                        var remotePeer = QuicPeerId.FromBytes(peerBytes);
                        var conn = new QuicConnection(this, evt.ConnectionId, remotePeer, isConnected: true);
                        if (!ep.TryOnConnectionAccepted(conn, out spaceWaitHandle))
                        {
                            return DispatchOutcome.Backpressure;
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
                        var isUni = (evt.Flags & NativeMethods.FlagUnidirectional) != 0;
                        var stream = new QuicStream(this, evt.StreamId, isUni, isInbound: true);
                        if (!conn.TryOnStreamOpened(stream, out spaceWaitHandle))
                        {
                            return DispatchOutcome.Backpressure;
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
                        if (!stream.TryOnData(payload, fin, out spaceWaitHandle))
                        {
                            return DispatchOutcome.Backpressure;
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
        return DispatchOutcome.Delivered;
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
