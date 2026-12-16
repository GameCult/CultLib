using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace GameCult.Networking.Quic;

internal sealed class CultNetQuicRuntimeHandle : SafeHandle
{
    private volatile PumpSharedState? _pumpState;

    public CultNetQuicRuntimeHandle()
        : base(IntPtr.Zero, ownsHandle: true)
    {
    }

    internal void AttachPumpState(PumpSharedState state)
    {
        _pumpState = state;
    }

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        if (handle == IntPtr.Zero)
        {
            return true;
        }

        var pumpState = _pumpState;
        if (pumpState != null)
        {
            pumpState.Stop = true;
            // Never wait for Exited from the pump thread itself (deadlock), and never call
            // RuntimeClose before PumpEntry exits (use-after-free).
            if (Thread.CurrentThread == pumpState.PumpThread || !pumpState.Exited.Wait(5000))
            {
                IntPtr deferredHandle = handle;
                SetHandle(IntPtr.Zero);
                ThreadPool.QueueUserWorkItem(static state =>
                {
                    var (ps, h) = ((PumpSharedState, IntPtr))state!;
                    ps.Exited.Wait();
                    NativeMethods.RuntimeClose(h);
                }, (pumpState, deferredHandle));
                return true;
            }
        }

        NativeMethods.RuntimeClose(handle);
        SetHandle(IntPtr.Zero);
        return true;
    }
}

internal sealed class PumpSharedState
{
    public readonly IntPtr NativePtr;
    public volatile bool Stop;
    public volatile Thread? PumpThread;
    public readonly ManualResetEventSlim Exited = new ManualResetEventSlim(false);

    public PumpSharedState(IntPtr nativePtr)
    {
        NativePtr = nativePtr;
    }
}

[StructLayout(LayoutKind.Explicit, Size = 80)]
internal unsafe struct CultNetQuicEvent
{
    [FieldOffset(0)] public uint EventType;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public ulong EndpointId;
    [FieldOffset(16)] public ulong ConnectionId;
    [FieldOffset(24)] public ulong StreamId;
    [FieldOffset(32)] public ulong Code;
    [FieldOffset(40)] public int PayloadLength;
    [FieldOffset(44)] public int Reserved;
    [FieldOffset(48)] public fixed byte PeerId[32];
}

internal static class NativeMethods
{
    private const string Library = "cultnet_quic";

    internal const int Ok = 0;
    internal const int EventDelivered = 1;
    internal const int BufferTooSmall = 2;
    internal const int ErrBadCall = -1;
    internal const int ErrBadArgument = -2;
    internal const int ErrBackpressure = -3;

    internal const uint EventConnectionAccepted = 1;
    internal const uint EventConnectionConnected = 2;
    internal const uint EventConnectionShutdown = 3;
    internal const uint EventDatagramReceived = 4;
    internal const uint EventStreamOpened = 5;
    internal const uint EventStreamData = 6;
    internal const uint EventStreamClosed = 7;
    internal const uint EventEndpointClosed = 8;

    internal const uint FlagNone = 0;
    internal const uint FlagFin = 1;
    internal const uint FlagUnidirectional = 2;

    internal const uint EndpointClientOnly = 0;
    internal const uint EndpointEnableServer = 1;

    internal const uint TrustAllowList = 0;
    internal const uint TrustAllowAnyRpk = 1;

    [DllImport(Library, EntryPoint = "cultnet_quic_runtime_open", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int RuntimeOpen(out CultNetQuicRuntimeHandle runtime);

    [DllImport(Library, EntryPoint = "cultnet_quic_runtime_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void RuntimeClose(IntPtr runtime);

    [DllImport(Library, EntryPoint = "cultnet_quic_generate_seed", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int GenerateSeed(byte* outSeed32);

    [DllImport(Library, EntryPoint = "cultnet_quic_peer_id_from_seed", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int PeerIdFromSeed(byte* seed32, byte* outPeerId32, byte* outSpkiDer44);

    [DllImport(Library, EntryPoint = "cultnet_quic_endpoint_open", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int EndpointOpen(
        CultNetQuicRuntimeHandle runtime,
        byte* bindAddrUtf8,
        byte* seed32,
        uint flags,
        uint trustMode,
        byte* allowListPeerIds,
        int allowListCount,
        out ulong outEndpointId,
        out ushort outBoundPort,
        byte* alpnUtf8);

    [DllImport(Library, EntryPoint = "cultnet_quic_endpoint_set_peer_allowed", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int EndpointSetPeerAllowed(
        CultNetQuicRuntimeHandle runtime,
        ulong endpointId,
        byte* peerId32,
        int allowed);

    [DllImport(Library, EntryPoint = "cultnet_quic_endpoint_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void EndpointClose(
        CultNetQuicRuntimeHandle runtime,
        ulong endpointId);

    [DllImport(Library, EntryPoint = "cultnet_quic_connection_open", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int ConnectionOpen(
        CultNetQuicRuntimeHandle runtime,
        ulong endpointId,
        byte* remoteAddrUtf8,
        byte* serverNameUtf8,
        byte* expectedPeerId32,
        out ulong outConnectionId);

    [DllImport(Library, EntryPoint = "cultnet_quic_connection_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe void ConnectionClose(
        CultNetQuicRuntimeHandle runtime,
        ulong connectionId,
        ulong errorCode,
        byte* reasonUtf8);

    [DllImport(Library, EntryPoint = "cultnet_quic_connection_max_datagram_size", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int ConnectionMaxDatagramSize(
        CultNetQuicRuntimeHandle runtime,
        ulong connectionId,
        out int outMaxSize);

    [DllImport(Library, EntryPoint = "cultnet_quic_connection_send_datagram", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int ConnectionSendDatagram(
        CultNetQuicRuntimeHandle runtime,
        ulong connectionId,
        byte* payload,
        int length);

    [DllImport(Library, EntryPoint = "cultnet_quic_stream_open", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int StreamOpen(
        CultNetQuicRuntimeHandle runtime,
        ulong connectionId,
        int bidirectional,
        out ulong outStreamId);

    [DllImport(Library, EntryPoint = "cultnet_quic_stream_send", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int StreamSend(
        CultNetQuicRuntimeHandle runtime,
        ulong streamId,
        byte* payload,
        int length,
        int fin);

    [DllImport(Library, EntryPoint = "cultnet_quic_stream_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void StreamClose(
        CultNetQuicRuntimeHandle runtime,
        ulong streamId,
        ulong errorCode);

    [DllImport(Library, EntryPoint = "cultnet_quic_next_event", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int NextEventRaw(
        IntPtr runtime,
        int timeoutMs,
        out CultNetQuicEvent outEvent,
        byte* payload,
        int payloadCapacity,
        out int outRequired);

    [DllImport(Library, EntryPoint = "cultnet_quic_last_error", CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int LastError(
        CultNetQuicRuntimeHandle runtime,
        byte* destination,
        int capacity);
}
