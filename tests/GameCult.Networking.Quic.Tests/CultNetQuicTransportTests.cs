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

    [Test]
    public async Task Loopback_RevokedPeer_CannotReconnectOrDeliverDatagram_ViaTlsResumption()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(
            runtime,
            LoopbackAny,
            serverId,
            QuicTrustPolicy.AllowList(new[] { clientId.PeerId }));
        using var client = QuicEndpoint.BindClient(
            runtime,
            LoopbackAny,
            clientId,
            QuicTrustPolicy.Pinned(serverId.PeerId));

        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Initial connection succeeds and delivers datagram.
        var accept1 = server.AcceptAsync(cts.Token).AsTask();
        using (var conn1 = await client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token))
        using (var srvConn1 = await accept1)
        {
            srvConn1.Should().NotBeNull();
            conn1.SendDatagram(Encoding.UTF8.GetBytes("before-revoke"));
            var rx1 = await srvConn1!.ReceiveDatagramAsync(cts.Token);
            Encoding.UTF8.GetString(rx1).Should().Be("before-revoke");
        }

        // 2. Revoke client and reconnect from the SAME client endpoint (resumption would skip RpkVerifier).
        server.SetPeerAllowed(clientId.PeerId, false).Should().BeTrue();

        QuicConnection? conn2 = null;
        try
        {
            conn2 = await client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
            try { conn2.SendDatagram(Encoding.UTF8.GetBytes("bypass-after-revoke")); } catch { }
            using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await conn2.WaitForDisconnectedAsync(waitCts.Token);
            conn2.IsClosed.Should().BeTrue();
        }
        catch (IOException)
        {
            // Prompt handshake/TLS alert failure is expected.
        }
        finally
        {
            conn2?.Dispose();
        }

        // Server must NOT accept the revoked client again.
        using var probeAcceptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Func<Task> probeAccept = async () => await server.AcceptAsync(probeAcceptCts.Token);
        await probeAccept.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task Stream_ImmediateDisposeAfterSendFin_DeliversAll20Payloads()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var clientConn = await client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            serverId.PeerId,
            "localhost",
            cts.Token);
        using var serverConn = (await acceptTask)!;

        const int trials = 20;
        for (int i = 0; i < trials; i++)
        {
            using var st = await clientConn.OpenUnidirectionalStreamAsync(cts.Token);
            st.Send(Encoding.UTF8.GetBytes($"msg-{i:D2}"), fin: true);
        }

        var received = new List<string>(trials);
        for (int i = 0; i < trials; i++)
        {
            var srvStream = await serverConn.AcceptStreamAsync(cts.Token);
            srvStream.Should().NotBeNull();
            using (srvStream!)
            {
                using var ms = new MemoryStream();
                while (true)
                {
                    var chunk = await srvStream.ReadAsync(cts.Token);
                    if (chunk == null) break;
                    ms.Write(chunk, 0, chunk.Length);
                }
                received.Add(Encoding.UTF8.GetString(ms.ToArray()));
            }
        }

        received.Sort();
        var expected = Enumerable.Range(0, trials).Select(i => $"msg-{i:D2}").ToList();
        received.Should().Equal(expected);
    }

    [Test]
    public async Task BidiStream_PeerReset_WakesIdleRead_AndTruncatedFrameThrowsOnEof()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var clientConn = await client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            serverId.PeerId,
            "localhost",
            cts.Token);
        using var serverConn = (await acceptTask)!;

        // 1. Bidi stream: 14-byte truncated 500-byte frame + abortive Close(77) while server sender is idle.
        using (var cliBidi = await clientConn.OpenBidirectionalStreamAsync(cts.Token))
        {
            var encoded = CultNetQuicFrameCodec.EncodeFrame(new byte[500]);
            cliBidi.Send(encoded.AsSpan(0, 14), fin: false);
            await Task.Delay(30, cts.Token);
            cliBidi.Close(77);
        }

        using (var srvBidi = (await serverConn.AcceptStreamAsync(cts.Token))!)
        {
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Func<Task> readTruncatedReset = async () => await srvBidi.ReadFramedAsync(readCts.Token);
            await readTruncatedReset.Should().ThrowAsync<IOException>();
        }

        // 2. Uni stream: 14-byte truncated frame + abortive Close(88) must throw IOException (never null).
        using (var cliUniReset = await clientConn.OpenUnidirectionalStreamAsync(cts.Token))
        {
            var encoded = CultNetQuicFrameCodec.EncodeFrame(new byte[500]);
            cliUniReset.Send(encoded.AsSpan(0, 14), fin: false);
            await Task.Delay(30, cts.Token);
            cliUniReset.Close(88);
        }

        using (var srvUniReset = (await serverConn.AcceptStreamAsync(cts.Token))!)
        {
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Func<Task> readUniReset = async () => await srvUniReset.ReadFramedAsync(readCts.Token);
            await readUniReset.Should().ThrowAsync<IOException>();
        }

        // 3. Uni stream: 14-byte truncated frame + clean FIN must throw EndOfStreamException (never null).
        using (var cliUniFinTrunc = await clientConn.OpenUnidirectionalStreamAsync(cts.Token))
        {
            var encoded = CultNetQuicFrameCodec.EncodeFrame(new byte[500]);
            cliUniFinTrunc.Send(encoded.AsSpan(0, 14), fin: true);
        }

        using (var srvUniFinTrunc = (await serverConn.AcceptStreamAsync(cts.Token))!)
        {
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Func<Task> readUniFinTrunc = async () => await srvUniFinTrunc.ReadFramedAsync(readCts.Token);
            await readUniFinTrunc.Should().ThrowAsync<EndOfStreamException>();
        }

        // 4. Uni stream: clean 0-byte boundary EOF with FIN must return null.
        using (var cliUniEmpty = await clientConn.OpenUnidirectionalStreamAsync(cts.Token))
        {
            cliUniEmpty.Send(ReadOnlySpan<byte>.Empty, fin: true);
        }

        using (var srvUniEmpty = (await serverConn.AcceptStreamAsync(cts.Token))!)
        {
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var eof = await srvUniEmpty.ReadFramedAsync(readCts.Token);
            eof.Should().BeNull();
        }
    }

    [Test]
    public async Task DisconnectedCallback_ExceptionIsolated_AndDisposeInsideDisconnected_DoesNotDeadlock()
    {
        // Part A: throwing Disconnected subscriber does not crash pump/process and does not block other subscribers.
        using (var runtime = new QuicRuntime())
        using (var serverId = QuicRpkIdentity.Generate())
        using (var clientId = QuicRpkIdentity.Generate())
        using (var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId)))
        using (var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId)))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var acceptTask = server.AcceptAsync(cts.Token).AsTask();
            using var clientConn = await client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, server.BoundPort),
                serverId.PeerId,
                "localhost",
                cts.Token);
            using var serverConn = (await acceptTask)!;

            var secondSubscriberFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            clientConn.Disconnected += _ => throw new InvalidOperationException("user callback boom");
            clientConn.Disconnected += _ => secondSubscriberFired.TrySetResult(true);

            serverConn.Close(7, "boom-test");
            (await secondSubscriberFired.Task.WaitAsync(TimeSpan.FromSeconds(3))).Should().BeTrue();

            // Verify pump thread is still healthy by performing another connection on the same runtime.
            var accept2 = server.AcceptAsync(cts.Token).AsTask();
            using var clientConn2 = await client.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, server.BoundPort),
                serverId.PeerId,
                "localhost",
                cts.Token);
            using var serverConn2 = (await accept2)!;
            clientConn2.IsConnected.Should().BeTrue();
        }

        // Part B: calling runtime.Dispose() inside Disconnected completes quickly (<< 500ms, never 5s deadlock).
        var runtimeToDispose = new QuicRuntime();
        using var sId = QuicRpkIdentity.Generate();
        using var cId = QuicRpkIdentity.Generate();
        var srv = QuicEndpoint.BindServer(runtimeToDispose, LoopbackAny, sId, QuicTrustPolicy.Pinned(cId.PeerId));
        var cli = QuicEndpoint.BindClient(runtimeToDispose, LoopbackAny, cId, QuicTrustPolicy.Pinned(sId.PeerId));

        using var ctsB = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accTask = srv.AcceptAsync(ctsB.Token).AsTask();
        var cConn = await cli.ConnectAsync(new IPEndPoint(IPAddress.Loopback, srv.BoundPort), sId.PeerId, "localhost", ctsB.Token);
        var sConn = (await accTask)!;

        var disposeElapsedTcs = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        cConn.Disconnected += _ =>
        {
            var sw = Stopwatch.StartNew();
            runtimeToDispose.Dispose();
            sw.Stop();
            disposeElapsedTcs.TrySetResult(sw.Elapsed);
        };

        sConn.Close(9, "dispose-in-callback");
        var elapsed = await disposeElapsedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500),
            "QuicRuntime.Dispose() inside Disconnected must never deadlock on ReleaseHandle");
    }

    [Test]
    public async Task WaitForDisconnectedAsync_CancelledWaiter_DoesNotPoisonSubsequentWait()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var clientConn = await client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            serverId.PeerId,
            "localhost",
            cts.Token);
        using var serverConn = (await acceptTask)!;

        using (var cts1 = new CancellationTokenSource(TimeSpan.FromMilliseconds(30)))
        {
            Func<Task> wait1 = () => clientConn.WaitForDisconnectedAsync(cts1.Token);
            await wait1.Should().ThrowAsync<OperationCanceledException>();
        }

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var wait2 = clientConn.WaitForDisconnectedAsync(cts2.Token);
        await Task.Delay(30, cts.Token);
        wait2.IsCompleted.Should().BeFalse("cancelled first waiter must not poison shared _disconnectedTcs");

        serverConn.Close(12, "clean-disconnect");
        await wait2;
        clientConn.IsClosed.Should().BeTrue();
    }

    [Test]
    public async Task CustomApplicationProtocolNegotiatesMatchAndRejectsMismatch()
    {
        using var rt = new QuicRuntime();
        using var srvId = QuicRpkIdentity.Generate();
        using var cliId = QuicRpkIdentity.Generate();

        Action oversized = () => QuicEndpoint.BindServer(rt, LoopbackAny, srvId, QuicTrustPolicy.Default, new string('a', 256));
        oversized.Should().Throw<ArgumentOutOfRangeException>();

        using var server = QuicEndpoint.BindServer(rt, LoopbackAny, srvId, QuicTrustPolicy.Pinned(cliId.PeerId), "cultmesh-state-v1");
        server.ApplicationProtocol.Should().Be("cultmesh-state-v1");

        using var matchingClient = QuicEndpoint.BindClient(rt, LoopbackAny, cliId, QuicTrustPolicy.Pinned(srvId.PeerId), "cultmesh-state-v1");
        matchingClient.ApplicationProtocol.Should().Be("cultmesh-state-v1");

        using var defaultClient = QuicEndpoint.BindClient(rt, LoopbackAny, cliId, QuicTrustPolicy.Pinned(srvId.PeerId));
        defaultClient.ApplicationProtocol.Should().Be(QuicEndpoint.DefaultApplicationProtocol);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var okConn = await matchingClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            srvId.PeerId,
            "localhost",
            cts.Token);
        using var srvConn = (await acceptTask)!;
        okConn.IsConnected.Should().BeTrue();
        srvConn.RemotePeerId.Should().Be(cliId.PeerId);

        Func<Task> mismatchConnect = () => defaultClient.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            srvId.PeerId,
            "localhost",
            cts.Token);
        await mismatchConnect.Should().ThrowAsync<IOException>();
    }

    [Test]
    public async Task CancelledConnect_DoesNotRaiseUnobservedTaskException()
    {
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            lock (unobserved)
            {
                unobserved.Add(e.Exception);
            }
            e.SetObserved();
        };

        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            await RunCancelledConnectAttemptsAsync();

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(20);
            }

            lock (unobserved)
            {
                unobserved.Should().BeEmpty(
                    "cancelling or timing out ConnectAsync must observe _connectedTcs.Task before Dispose()");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunCancelledConnectAttemptsAsync()
    {
        using var runtime = new QuicRuntime();
        using var clientId = QuicRpkIdentity.Generate();
        using var serverId = QuicRpkIdentity.Generate();
        using var client = QuicEndpoint.BindClient(
            runtime,
            LoopbackAny,
            clientId,
            QuicTrustPolicy.Pinned(serverId.PeerId));

        // Silent UDP socket drops QUIC Initial packets without replying so handshake stalls until timeout.
        using var silentUdp = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var deadPort = ((IPEndPoint)silentUdp.Client.LocalEndPoint!).Port;
        var deadTarget = new IPEndPoint(IPAddress.Loopback, deadPort);

        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            Func<Task> cancelledConnect = () => client.ConnectAsync(deadTarget, serverId.PeerId, "localhost", preCancelled.Token);
            await cancelledConnect.Should().ThrowAsync<OperationCanceledException>();
        }

        using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            Func<Task> timedOutConnect = () => client.ConnectAsync(deadTarget, serverId.PeerId, "localhost", timeoutCts.Token);
            await timedOutConnect.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Test]
    public async Task Framer_EnforcesMaxFrameBytes_And_SendAsync_Streams_Over4MiB_And_RejectsPostFin()
    {
        // 1. IncrementalFramer enforces maxFrameBytes before buffering trailing bytes.
        var boundedFramer = new CultNetQuicFrameCodec.IncrementalFramer(maxFrameBytes: 1024);
        var oversizedHeader = new byte[128];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(oversizedHeader, 2048);
        Action pushOversized = () => boundedFramer.Push(oversizedHeader);
        pushOversized.Should().Throw<InvalidDataException>();
        boundedFramer.BufferedBytes.Should().Be(0);

        // Multi-frame batch round-trip through O(n) IncrementalFramer.
        var batchFramer = new CultNetQuicFrameCodec.IncrementalFramer();
        var batch = new List<byte>();
        for (int i = 0; i < 200; i++)
        {
            batch.AddRange(CultNetQuicFrameCodec.EncodeFrame(Encoding.UTF8.GetBytes($"item-{i}")));
        }
        var decodedBatch = batchFramer.Push(batch.ToArray());
        decodedBatch.Should().HaveCount(200);
        Encoding.UTF8.GetString(decodedBatch[199]).Should().Be("item-199");
        batchFramer.BufferedBytes.Should().Be(0);

        // 2. SendAsync streams > 4 MiB (5 MiB) cleanly across native MAX_STREAM_OUTBOUND_BYTES,
        //    and post-FIN Send fails closed instead of silently dropping bytes.
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var clientConn = await client.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.BoundPort),
            serverId.PeerId,
            "localhost",
            cts.Token);
        using var serverConn = (await acceptTask)!;

        const int fiveMiB = 5 * 1024 * 1024;
        var bigPayload = new byte[fiveMiB];
        for (int i = 0; i < bigPayload.Length; i++) bigPayload[i] = (byte)(i * 131);

        using var cliStream = await clientConn.OpenUnidirectionalStreamAsync(cts.Token);
        await cliStream.SendAsync(bigPayload, fin: true, cts.Token);

        // Post-FIN send must fail closed (IOException), never return success.
        Action sendAfterFin = () => cliStream.Send(new byte[] { 1, 2, 3 }, fin: false);
        sendAfterFin.Should().Throw<IOException>();

        using var srvStream = (await serverConn.AcceptStreamAsync(cts.Token))!;
        using var ms = new MemoryStream(fiveMiB);
        while (true)
        {
            var chunk = await srvStream.ReadAsync(cts.Token);
            if (chunk == null) break;
            ms.Write(chunk, 0, chunk.Length);
        }
        ms.ToArray().Should().Equal(bigPayload);
    }

    [Test]
    public async Task StalledStreamOverflow_IsolatesFaultyStream_AndNeverStallsHealthyPeersOrPump()
    {
        using var runtime = new QuicRuntime();
        var pumpErrors = new List<Exception>();
        runtime.PumpError += ex =>
        {
            lock (pumpErrors) pumpErrors.Add(ex);
        };

        using var serverId = QuicRpkIdentity.Generate();
        using var clientAId = QuicRpkIdentity.Generate();
        using var clientBId = QuicRpkIdentity.Generate();
        using var clientCId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(
            runtime,
            LoopbackAny,
            serverId,
            QuicTrustPolicy.AllowList(new[] { clientAId.PeerId, clientBId.PeerId, clientCId.PeerId }));
        using var clientA = QuicEndpoint.BindClient(runtime, LoopbackAny, clientAId, QuicTrustPolicy.Pinned(serverId.PeerId));
        using var clientB = QuicEndpoint.BindClient(runtime, LoopbackAny, clientBId, QuicTrustPolicy.Pinned(serverId.PeerId));
        using var clientC = QuicEndpoint.BindClient(runtime, LoopbackAny, clientCId, QuicTrustPolicy.Pinned(serverId.PeerId));

        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var accATask = server.AcceptAsync(cts.Token).AsTask();
        using var connA = await clientA.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
        using var srvConnA = (await accATask)!;

        var accBTask = server.AcceptAsync(cts.Token).AsTask();
        using var connB = await clientB.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
        using var srvConnB = (await accBTask)!;

        // 1. Connection A opens a stream and sends 9 MiB (exceeding 8 MiB MaxStreamRecvBytes) WITHOUT server reading it.
        using var stalledCliStream = await connA.OpenUnidirectionalStreamAsync(cts.Token);
        var nineMiB = new byte[9 * 1024 * 1024];
        await stalledCliStream.SendAsync(nineMiB, fin: false, cts.Token);

        var srvStalledStream = (await srvConnA.AcceptStreamAsync(cts.Token))!;
        using (srvStalledStream)
        {
            // Wait until PumpError records the overflow reset for the stalled stream.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                lock (pumpErrors)
                {
                    if (pumpErrors.Any(e => e.Message.Contains("receive queue overflow", StringComparison.OrdinalIgnoreCase)))
                        break;
                }
                await Task.Delay(10, cts.Token);
            }
            lock (pumpErrors)
            {
                pumpErrors.Should().Contain(e => e.Message.Contains("receive queue overflow", StringComparison.OrdinalIgnoreCase));
            }

            // 2. Healthy Connection B datagrams and new Connection C ConnectAsync MUST succeed immediately with zero pump stall!
            connB.SendDatagram(Encoding.UTF8.GetBytes("healthy-b"));
            var rxB = await srvConnB.ReceiveDatagramAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            Encoding.UTF8.GetString(rxB).Should().Be("healthy-b");

            var accCTask = server.AcceptAsync(cts.Token).AsTask();
            using var connC = await clientC.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(2));
            using var srvConnC = (await accCTask.WaitAsync(TimeSpan.FromSeconds(2)))!;
            srvConnC.RemotePeerId.Should().Be(clientCId.PeerId);

            // Reading the overflowed stream returns IOException cleanly instead of hanging.
            Func<Task> readOverflow = async () => await srvStalledStream.ReadAsync(cts.Token);
            await readOverflow.Should().ThrowAsync<IOException>();
        }

        // 3. Verify QuicConnection.Close() immediately completes blocked child stream reads.
        using var idleCliStream = await connB.OpenBidirectionalStreamAsync(cts.Token);
        idleCliStream.Send(new byte[] { 1 }, fin: false);
        using var idleSrvStream = (await srvConnB.AcceptStreamAsync(cts.Token))!;
        _ = await idleSrvStream.ReadAsync(cts.Token);
        var blockedRead = idleSrvStream.ReadAsync(cts.Token).AsTask();
        srvConnB.Close(0, "parent-close-test");
        Func<Task> waitBlocked = () => blockedRead.WaitAsync(TimeSpan.FromSeconds(2));
        await waitBlocked.Should().ThrowAsync<IOException>();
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

    [Test]
    public async Task FatalPumpExit_RejectsSubsequentRegistrationsAndConnects_InsteadOfHanging()
    {
        using var runtime = new QuicRuntime();
        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();

        using var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId));

        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var clientConn = await client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
        using var serverConn = (await acceptTask)!;
        using var clientStream = await clientConn.OpenBidirectionalStreamAsync(cts.Token);

        var pumpFailure = new InvalidOperationException("simulated native pump failure");
        runtime.FailAllActive("QUIC runtime pump exited with error: simulated native pump failure", pumpFailure);

        // Active operations fail/complete cleanly.
        (await server.AcceptAsync(cts.Token)).Should().BeNull();
        await clientConn.WaitForDisconnectedAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(1));
        Func<Task> readClosed = async () => await clientStream.ReadAsync(cts.Token);
        await readClosed.Should().ThrowAsync<IOException>();

        // Subsequent BindServer / BindClient / BindDual fail immediately instead of hanging.
        Action bindServer = () => QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Default);
        bindServer.Should().Throw<IOException>()
            .WithMessage("*QUIC runtime pump has failed*")
            .WithInnerException<InvalidOperationException>();

        Action bindClient = () => QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Default);
        bindClient.Should().Throw<IOException>()
            .WithMessage("*QUIC runtime pump has failed*");

        Action bindDual = () => QuicEndpoint.BindDual(runtime, LoopbackAny, clientId, QuicTrustPolicy.Default);
        bindDual.Should().Throw<IOException>()
            .WithMessage("*QUIC runtime pump has failed*");

        // Direct Register* calls also reject immediately under RegistrationGate.
        Action registerEp = () => runtime.RegisterEndpoint(999991, server);
        registerEp.Should().Throw<IOException>().WithMessage("*QUIC runtime pump has failed*");
        Action registerConn = () => runtime.RegisterConnection(999992, clientConn);
        registerConn.Should().Throw<IOException>().WithMessage("*QUIC runtime pump has failed*");
        Action registerStream = () => runtime.RegisterStream(999993, clientStream);
        registerStream.Should().Throw<IOException>().WithMessage("*QUIC runtime pump has failed*");

        // Even a pre-existing endpoint or connection cannot slip a ConnectAsync / OpenStream past RegistrationGate.
        Func<Task> connectAfterFail = () => client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
        await connectAfterFail.Should().ThrowAsync<Exception>();
        Func<Task> openStreamAfterFail = () => clientConn.OpenBidirectionalStreamAsync(cts.Token);
        await openStreamAfterFail.Should().ThrowAsync<IOException>();
    }

    [Test]
    public async Task ClosedResourcesAndChunkCountOverflow_DoNotMisreportSaturationOrLeakStreams()
    {
        using var runtime = new QuicRuntime();
        var pumpErrors = new List<Exception>();
        runtime.PumpError += ex =>
        {
            lock (pumpErrors) pumpErrors.Add(ex);
        };

        using var serverId = QuicRpkIdentity.Generate();
        using var clientId = QuicRpkIdentity.Generate();
        using var server = QuicEndpoint.BindServer(runtime, LoopbackAny, serverId, QuicTrustPolicy.Pinned(clientId.PeerId));
        using var client = QuicEndpoint.BindClient(runtime, LoopbackAny, clientId, QuicTrustPolicy.Pinned(serverId.PeerId));

        var serverEp = new IPEndPoint(IPAddress.Loopback, server.BoundPort);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = server.AcceptAsync(cts.Token).AsTask();
        using var clientConn = await client.ConnectAsync(serverEp, serverId.PeerId, "localhost", cts.Token);
        using var serverConn = (await acceptTask)!;

        // 1. Chunk-count overflow (4096 small chunks succeed, 4097th rejects and fails stream cleanly).
        using var stream = await clientConn.OpenBidirectionalStreamAsync(cts.Token);
        for (int i = 0; i < QuicStream.MaxStreamRecvChunks; i++)
        {
            stream.TryOnData(new byte[] { (byte)i }, fin: false).Should().BeTrue();
        }
        stream.TryOnData(new byte[] { 0xFF }, fin: false).Should().BeFalse();
        stream.FailOverflow(new IOException("chunk-count overflow"));
        Func<Task> readAfterChunkOverflow = async () => await stream.ReadAsync(cts.Token);
        await readAfterChunkOverflow.Should().ThrowAsync<IOException>().WithMessage("*chunk-count overflow*");

        // 2. Closed connection returns EnqueueStatus.Closed (not Full) and does not leak into _childStreams.
        serverConn.Close(0, "test-close");
        var lateStream = new QuicStream(runtime, serverConn, 888888, isUnidirectional: true, isInbound: true);
        serverConn.TryOnStreamOpened(lateStream).Should().Be(AsyncQueue<QuicStream>.EnqueueStatus.Closed);

        // 3. Closed endpoint returns EnqueueStatus.Closed (not Full) without disposing inside TryOnConnectionAccepted.
        server.Dispose();
        var lateConn = new QuicConnection(runtime, 777777, clientId.PeerId, isConnected: true);
        server.TryOnConnectionAccepted(lateConn).Should().Be(AsyncQueue<QuicConnection>.EnqueueStatus.Closed);
        lateConn.IsClosed.Should().BeFalse("TryOnConnectionAccepted must not dispose while caller holds RegistrationGate");
        lateConn.Dispose();

        lock (pumpErrors)
        {
            pumpErrors.Should().BeEmpty();
        }
    }

    [Test]
    public void BindClient_RejectsEmbeddedNullCharacterInApplicationProtocol()
    {
        using var runtime = new QuicRuntime();
        using var clientId = QuicRpkIdentity.Generate();
        Action act = () => QuicEndpoint.BindClient(
            runtime,
            LoopbackAny,
            clientId,
            QuicTrustPolicy.AllowAnyRpkInsecureOptIn(),
            applicationProtocol: "cultnet\0bad");
        act.Should().Throw<ArgumentException>();
    }
}
