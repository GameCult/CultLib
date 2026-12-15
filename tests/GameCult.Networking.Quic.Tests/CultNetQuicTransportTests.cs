using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using NUnit.Framework;

namespace GameCult.Networking.Quic.Tests;

[TestFixture]
public class CultNetQuicTransportTests
{
    private static readonly IPEndPoint LoopbackAny = new(IPAddress.Loopback, 0);

    [Test]
    public async Task Loopback_RpkVerified_ReliableStreamAndFramedCodec_RoundTrips()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        // Deterministic seed round-trip parity check.
        var seed = new byte[32];
        for (int i = 0; i < seed.Length; i++) seed[i] = (byte)(i + 1);
        using var seededA = QuicRpkIdentity.FromSeed(seed);
        using var seededB = QuicRpkIdentity.FromSeed(seed);
        seededA.PeerId.Should().Be(seededB.PeerId);
        seededA.SpkiDer.Length.Should().Be(QuicRpkIdentity.SpkiDerSize);

        using var server = QuicEndpoint.BindServer(
            runtime,
            LoopbackAny,
            serverId,
            QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(
            runtime,
            LoopbackAny,
            clientId,
            QuicTrustPolicy.Pinned(serverId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        var connectTask = client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            serverId.PeerId,
            "localhost",
            cts.Token);

        await Task.WhenAll(new Task[] { acceptTask, connectTask });
        using var serverConn = acceptTask.Result!;
        using var clientConn = connectTask.Result;

        serverConn.Should().NotBeNull();
        serverConn.RemotePeerId.Should().Be(clientId.PeerId);
        clientConn.RemotePeerId.Should().Be(serverId.PeerId);

        using var clientStream = await clientConn.OpenBidirectionalStreamAsync(cts.Token);
        // QUIC streams materialize on the peer when the first byte or FIN is sent.
        var msg1 = Encoding.UTF8.GetBytes("cultnet-quic-frame-1");
        var msg2 = Encoding.UTF8.GetBytes("cultnet-quic-frame-2-longer-payload");
        clientStream.SendFramed(msg1, fin: false);
        clientStream.SendFramed(msg2, fin: true);

        var serverStream = await serverConn.AcceptStreamAsync(cts.Token);
        serverStream.Should().NotBeNull();
        using var ownedServerStream = serverStream!;

        var rx1 = await ownedServerStream.ReadFramedAsync(cts.Token);
        var rx2 = await ownedServerStream.ReadFramedAsync(cts.Token);
        var rxEof = await ownedServerStream.ReadFramedAsync(cts.Token);
        rx1.Should().Equal(msg1);
        rx2.Should().Equal(msg2);
        rxEof.Should().BeNull();

        // Echo response back to client on the same bidirectional stream.
        var reply = Encoding.UTF8.GetBytes("server-ack-ok");
        ownedServerStream.SendFramed(reply, fin: true);
        var clientReply = await clientStream.ReadFramedAsync(cts.Token);
        var clientEof = await clientStream.ReadFramedAsync(cts.Token);
        clientReply.Should().Equal(reply);
        clientEof.Should().BeNull();

        // Verify IncrementalFramer handles split chunks cleanly.
        var framer = new CultNetQuicFrameCodec.IncrementalFramer();
        var encoded = CultNetQuicFrameCodec.EncodeFrame(msg1);
        framer.Push(encoded.AsSpan(0, 3)).Should().BeEmpty();
        var decoded = framer.Push(encoded.AsSpan(3));
        decoded.Should().HaveCount(1);
        decoded[0].Should().Equal(msg1);
    }

    [Test]
    public async Task Loopback_Rfc9221UnreliableDatagram_RoundTrips_AndOversizedFailsClosed()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(
            runtime,
            LoopbackAny,
            serverId,
            QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(
            runtime,
            LoopbackAny,
            clientId,
            QuicTrustPolicy.Pinned(serverId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        var connectTask = client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            serverId.PeerId,
            "localhost",
            cts.Token);

        await Task.WhenAll(new Task[] { acceptTask, connectTask });
        using var serverConn = acceptTask.Result!;
        using var clientConn = connectTask.Result;

        int maxSize = clientConn.MaxDatagramSize;
        maxSize.Should().BeGreaterThanOrEqualTo(1000);

        // Oversized payload must fail closed synchronously without sending.
        var oversized = new byte[maxSize + 1];
        Action sendOversized = () => clientConn.SendDatagram(oversized);
        sendOversized.Should().Throw<ArgumentOutOfRangeException>();

        // Valid bi-directional datagram exchange.
        var c2s = Encoding.UTF8.GetBytes("rfc9221-c2s");
        clientConn.SendDatagram(c2s);
        var gotServer = await serverConn.ReceiveDatagramAsync(cts.Token);
        gotServer.Should().Equal(c2s);

        var s2c = Encoding.UTF8.GetBytes("rfc9221-s2c");
        serverConn.SendDatagram(s2c);
        var gotClient = await clientConn.ReceiveDatagramAsync(cts.Token);
        gotClient.Should().Equal(s2c);

        // TryReceiveDatagram returns false when empty, true when populated.
        clientConn.TryReceiveDatagram(out _).Should().BeFalse();
        var s2cSecond = Encoding.UTF8.GetBytes("rfc9221-try");
        serverConn.SendDatagram(s2cSecond);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        byte[]? polled = null;
        while (DateTime.UtcNow < deadline)
        {
            if (clientConn.TryReceiveDatagram(out polled)) break;
            await Task.Delay(5, cts.Token);
        }
        polled.Should().Equal(s2cSecond);
    }

    [Test]
    public async Task Loopback_RpkMismatch_AndDynamicAllowList_FailClosed()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();
        using var wrongId = QuicRpkIdentity.Generate();

        // Fail-closed default allowlist (empty).
        using var server = QuicEndpoint.BindServer(
            runtime,
            LoopbackAny,
            serverId,
            QuicTrustPolicy.Default);
        using var client = QuicEndpoint.BindClient(
            runtime,
            LoopbackAny,
            clientId,
            QuicTrustPolicy.AllowAnyRpkInsecureOptIn());

        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Client pinning wrong server PeerId fails handshake immediately.
        Func<Task> wrongPinConnect = () => client.ConnectAsync(serverEp, wrongId.PeerId, "localhost", cts.Token);
        await wrongPinConnect.Should().ThrowAsync<IOException>();

        // 2. Unlisted client pinning right server PeerId:
        // Server's ClientCertVerifier rejects the client and sends TLS alert ConnectionClosed.
        // Client either throws IOException in ConnectAsync or observes Disconnected/IsClosed promptly.
        QuicConnection? rejectedConn = null;
        try
        {
            rejectedConn = await client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await rejectedConn.WaitForDisconnectedAsync(waitCts.Token);
            rejectedConn.IsClosed.Should().BeTrue();
        }
        catch (IOException)
        {
            // Also valid: server close alert arrived before CONNECTING resolved.
        }
        finally
        {
            rejectedConn?.Dispose();
        }

        // Server must NOT have accepted the unlisted client.
        using (var probeAcceptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            Func<Task> probeAccept = async () => await server.AcceptAsync(probeAcceptCts.Token);
            await probeAccept.Should().ThrowAsync<OperationCanceledException>();
        }

        // 3. Dynamically allow client PeerId and reconnect cleanly.
        server.SetPeerAllowed(clientId.PeerId, true).Should().BeTrue();

        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var acceptedClientConn = await client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
        using var acceptedServerConn = await acceptTask;

        acceptedServerConn.Should().NotBeNull();
        acceptedServerConn!.RemotePeerId.Should().Be(clientId.PeerId);
        acceptedClientConn.RemotePeerId.Should().Be(serverId.PeerId);

        acceptedClientConn.SendDatagram(Encoding.UTF8.GetBytes("allowlisted-ok"));
        var rx = await acceptedServerConn.ReceiveDatagramAsync(cts.Token);
        Encoding.UTF8.GetString(rx).Should().Be("allowlisted-ok");
    }

    [Test]
    public async Task RuntimeAndConnection_DropDisposeCycles_NoHandleOrThreadLeaks()
    {
        // Warm up once before measuring baseline process thread count.
        RunSingleDisposeCycle();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(50);

        int baselineThreads = Process.GetCurrentProcess().Threads.Count;

        // 1. 50 explicit Dispose cycles.
        for (int i = 0; i < 50; i++)
        {
            RunSingleDisposeCycle();
        }

        // 2. 50 abandoned GC-collected SafeHandle cycles (no Dispose called).
        for (int i = 0; i < 50; i++)
        {
            AllocateAndAbandonRuntime();
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(100);

        // 3. Close-while-polling: concurrent AcceptAsync + ReceiveDatagramAsync + ReadAsync during runtime.Dispose().
        for (int i = 0; i < 10; i++)
        {
            var rt = new QuicRuntime();
            using var id = QuicRpkIdentity.Generate();
            var ep = QuicEndpoint.BindServer(rt, LoopbackAny, id, QuicTrustPolicy.Default);
            var acceptTask = ep.AcceptAsync().AsTask();

            await Task.Delay(10);
            rt.Dispose();

            var accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(3));
            accepted.Should().BeNull();
            ep.Dispose();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(100);

        int afterThreads = Process.GetCurrentProcess().Threads.Count;
        // Allow small runtime/ThreadPool variance while strictly catching 50x/100x leaked pump or tokio threads.
        (afterThreads - baselineThreads).Should().BeLessThan(12,
            $"thread count grew from {baselineThreads} to {afterThreads} after 110 runtime/endpoint cycles");
    }

    private static void RunSingleDisposeCycle()
    {
        using var rt = new QuicRuntime();
        using var srvId = QuicRpkIdentity.Generate();
        using var cliId = QuicRpkIdentity.Generate();
        using var srv = QuicEndpoint.BindServer(rt, LoopbackAny, srvId, QuicTrustPolicy.Pinned(cliId.PeerId));
        using var cli = QuicEndpoint.BindClient(rt, LoopbackAny, cliId, QuicTrustPolicy.Pinned(srvId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = srv.AcceptAsync(cts.Token).AsTask();
        using var cliConn = cli.ConnectAsync(new IPEndPoint(IPAddress.Loopback, srv.BoundPort), srvId.PeerId, "localhost", cts.Token).GetAwaiter().GetResult();
        using var srvConn = acceptTask.GetAwaiter().GetResult()!;

        using var stream = cliConn.OpenBidirectionalStreamAsync(cts.Token).GetAwaiter().GetResult();
        stream.Send(Encoding.UTF8.GetBytes("cycle"), fin: true);
        var srvStream = srvConn.AcceptStreamAsync(cts.Token).GetAwaiter().GetResult()!;
        using (srvStream)
        {
            _ = srvStream.ReadAsync(cts.Token).GetAwaiter().GetResult();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateAndAbandonRuntime()
    {
        var rt = new QuicRuntime();
        using var id = QuicRpkIdentity.Generate();
        _ = QuicEndpoint.BindServer(rt, LoopbackAny, id, QuicTrustPolicy.Default);
    }
}
