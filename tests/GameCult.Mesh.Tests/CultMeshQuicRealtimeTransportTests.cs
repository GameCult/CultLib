using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GameCult.Networking.Quic;
using NUnit.Framework;

namespace GameCult.Mesh.Tests;

[TestFixture]
public sealed class CultMeshQuicRealtimeTransportTests
{
    [Test]
    public async Task AdvertisedPeerIdPinAuthenticatesServer_AndWrongOrLegacyCertShaPinFailsClosed()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var wrongIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var validEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        // 1. Valid ?peer-id=<64-hex> connects over loopback with ALPN cultmesh-state-v1.
        using (var client = await connector.ConnectAsync(new CultMeshTransportCandidate(validEndpoint), target))
        {
            client.TransportId.Should().Be("quinn-quic-realtime");
            await WaitUntilAsync(() => server.ConnectionCount == 1);
        }

        // 2. Mismatched ?peer-id= fails closed.
        var wrongEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={wrongIdentity.PeerId.ToHex()}";
        Func<Task> wrongPinConnect = () => connector.ConnectAsync(new CultMeshTransportCandidate(wrongEndpoint), target);
        await wrongPinConnect.Should().ThrowAsync<IOException>();

        // 3. Missing ?peer-id= without TrustPolicy or ValidateRemotePeer fails closed.
        var unpinnedEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}";
        Func<Task> unpinnedConnect = () => connector.ConnectAsync(new CultMeshTransportCandidate(unpinnedEndpoint), target);
        await unpinnedConnect.Should().ThrowAsync<IOException>();

        // 4. Legacy ?cert-sha256= fails closed both in CanConnect and ConnectAsync.
        var legacyCertCandidate = new CultMeshTransportCandidate(
            $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?cert-sha256={new string('a', 64)}");
        connector.CanConnect(legacyCertCandidate).Should().BeFalse();
        Func<Task> legacyConnect = () => connector.ConnectAsync(legacyCertCandidate, target);
        await legacyConnect.Should().ThrowAsync<NotSupportedException>().WithMessage("*cert-sha256*");

        // 5. Raw cultnet-quic-v1 server (ALPN mismatch against cultmesh-state-v1) fails closed.
        using var rawRuntime = new QuicRuntime();
        using var rawServer = QuicEndpoint.BindServer(
            rawRuntime,
            new IPEndPoint(IPAddress.Loopback, 0),
            serverIdentity,
            QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId }));
        var rawMismatchEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{rawServer.BoundPort}?peer-id={serverIdentity.PeerId.ToHex()}";
        Func<Task> alpnMismatchConnect = () => connector.ConnectAsync(new CultMeshTransportCandidate(rawMismatchEndpoint), target);
        await alpnMismatchConnect.Should().ThrowAsync<IOException>();

        // 6. Explicit TrustPolicy and ValidateRemotePeer opt-ins authenticate unpinned URI and can reject peers.
        var trustConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity,
            TrustPolicy = QuicTrustPolicy.Pinned(serverIdentity.PeerId)
        });
        using (var trustedClient = await trustConnector.ConnectAsync(new CultMeshTransportCandidate(unpinnedEndpoint), target))
        {
            trustedClient.TransportId.Should().Be("quinn-quic-realtime");
        }

        QuicPeerId? observedPeer = null;
        var validatorConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity,
            ValidateRemotePeer = (_, peerId) =>
            {
                observedPeer = peerId;
                return peerId == serverIdentity.PeerId;
            }
        });
        using (var validatedClient = await validatorConnector.ConnectAsync(new CultMeshTransportCandidate(unpinnedEndpoint), target))
        {
            validatedClient.TransportId.Should().Be("quinn-quic-realtime");
            observedPeer.Should().Be(serverIdentity.PeerId);
        }

        var rejectingConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity,
            ValidateRemotePeer = (_, _) => false
        });
        Func<Task> rejectedConnect = () => rejectingConnector.ConnectAsync(new CultMeshTransportCandidate(unpinnedEndpoint), target);
        await rejectedConnect.Should().ThrowAsync<IOException>();
    }

    [Test]
    public async Task UnreliableFramesRideRfc9221Datagrams_OversizedFailsClosed_AndNotRetained()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        var runtimeId = CultMeshRuntimeId.Parse("service:aetheria.daemon");
        var target = new CultMeshSessionTarget("aetheria", runtimeId.Value);
        using var sessions = CreateSessions(server, serverIdentity.PeerId, clientIdentity);
        var session = await sessions.ConnectRealtimeAsync(target);
        await WaitUntilAsync(() => server.ConnectionCount == 1);

        // 1. Bidirectional RFC 9221 unreliable datagram round-trip.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await session.SendAsync(Frame(11, CultMeshRealtimeDelivery.Unreliable), timeout.Token);
        var serverReceived = await server.ReceiveAsync(timeout.Token);
        serverReceived.Delivery.Should().Be(CultMeshRealtimeDelivery.Unreliable);
        serverReceived.Sequence.Should().Be(11);

        await server.BroadcastAsync(Frame(22, CultMeshRealtimeDelivery.Unreliable), timeout.Token);
        var clientReceived = await session.ReceiveAsync(timeout.Token);
        clientReceived.Delivery.Should().Be(CultMeshRealtimeDelivery.Unreliable);
        clientReceived.Sequence.Should().Be(22);

        // 2. Oversized Unreliable frame throws synchronously/fails closed above MaxDatagramSize,
        //    and session.SendAsync validation errors do NOT tear down the healthy QUIC session.
        var oversizedFrame = new CultMeshRealtimeFrame
        {
            ChannelId = "aetheria.entities",
            SchemaId = "eve.entity_soa.v1",
            BodyId = "body:aetheria:entities",
            ProducerEpoch = 7,
            Sequence = 23,
            Delivery = CultMeshRealtimeDelivery.Unreliable,
            Payload = new byte[64 * 1024]
        };
        var directConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });
        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        using var directTransport = await directConnector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);
        Action syncSendOversized = () => directTransport.SendAsync(oversizedFrame);
        syncSendOversized.Should().Throw<ArgumentOutOfRangeException>();

        Func<Task> serverBroadcastOversized = () => server.BroadcastAsync(oversizedFrame, timeout.Token);
        await serverBroadcastOversized.Should().ThrowAsync<ArgumentOutOfRangeException>();

        Func<Task> sessionSendOversized = () => session.SendAsync(oversizedFrame, timeout.Token);
        await sessionSendOversized.Should().ThrowAsync<ArgumentOutOfRangeException>();
        session.State.Status.Should().Be(CultMeshSessionStatus.Online);
        await session.SendAsync(Frame(24, CultMeshRealtimeDelivery.Unreliable), timeout.Token);
        (await server.ReceiveAsync(timeout.Token)).Sequence.Should().Be(24);

        // 3. Unreliable frames are never retained for late joiners; subsequent LatestOnly is seeded.
        await server.BroadcastAsync(Frame(99, CultMeshRealtimeDelivery.Unreliable), timeout.Token);
        await server.BroadcastAsync(Frame(100, CultMeshRealtimeDelivery.LatestOnly), timeout.Token);

        using var lateSessions = CreateSessions(server, serverIdentity.PeerId, clientIdentity);
        var lateSession = await lateSessions.ConnectRealtimeAsync(target);
        var seeded = await lateSession.ReceiveAsync(timeout.Token);
        seeded.Delivery.Should().Be(CultMeshRealtimeDelivery.LatestOnly);
        seeded.Sequence.Should().Be(100);

        using var noExtraCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Func<Task> receiveExtra = () => lateSession.ReceiveAsync(noExtraCts.Token);
        await receiveExtra.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task LatestOnlyCoalescingStalledConsumerAndRetainedSeed()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        // 1. Out-of-order stale generation drops on consumer and coalesces per (channelId, bodyId).
        using var sessions = CreateSessions(server, serverIdentity.PeerId, clientIdentity);
        var session = await sessions.ConnectRealtimeAsync(target);
        await WaitUntilAsync(() => server.ConnectionCount == 1);

        await server.BroadcastAsync(Frame(100, CultMeshRealtimeDelivery.LatestOnly, producerEpoch: 7));
        await server.BroadcastAsync(Frame(0, CultMeshRealtimeDelivery.LatestOnly, producerEpoch: 8));
        await Task.Delay(100);
        using var rxTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var latest = await session.ReceiveAsync(rxTimeout.Token);
        latest.ProducerEpoch.Should().Be(8);
        latest.Sequence.Should().Be(0);

        await server.BroadcastAsync(Frame(999, CultMeshRealtimeDelivery.LatestOnly, producerEpoch: 7));
        using (var staleDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250)))
        {
            Func<Task> receiveStale = () => session.ReceiveAsync(staleDeadline.Token);
            await receiveStale.Should().ThrowAsync<OperationCanceledException>(
                "a late older generation must not twitch the consumer backwards");
        }

        // 2. Stalled/departed consumer never backpressures publisher; healthy consumer receives newest generation.
        var stalledOrDeparted = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target);
        using var healthyClient = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target);
        await WaitUntilAsync(() => server.ConnectionCount == 3);
        stalledOrDeparted.Dispose();

        var publishSw = Stopwatch.StartNew();
        for (var sequence = 1; sequence <= 200; sequence++)
        {
            await server.BroadcastAsync(Frame(sequence, CultMeshRealtimeDelivery.LatestOnly, producerEpoch: 9))
                .WaitAsync(TimeSpan.FromSeconds(1));
        }
        publishSw.Stop();
        publishSw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        CultMeshRealtimeFrame received;
        do
        {
            received = await healthyClient.ReceiveAsync(rxTimeout.Token);
        }
        while (received.ProducerEpoch < 9 || received.Sequence < 200);
        received.Sequence.Should().Be(200);

        // 3. Older generation broadcast afterward must not overwrite retained newer generation;
        //    ReliableOrdered is never retained; late joiner receives newest retained LatestOnly.
        await server.BroadcastAsync(Frame(3, CultMeshRealtimeDelivery.LatestOnly, producerEpoch: 7));
        await server.BroadcastAsync(Frame(777, CultMeshRealtimeDelivery.ReliableOrdered, producerEpoch: 99));

        using var lateSessions = CreateSessions(server, serverIdentity.PeerId, clientIdentity);
        var lateSession = await lateSessions.ConnectRealtimeAsync(target);
        var seeded = await lateSession.ReceiveAsync(rxTimeout.Token);
        seeded.Delivery.Should().Be(CultMeshRealtimeDelivery.LatestOnly);
        seeded.ProducerEpoch.Should().Be(9);
        seeded.Sequence.Should().Be(200);
    }

    [Test]
    public async Task ReliableOrderedStreams_DnsLocalhost_AndDisposeLifecycleNoLeaks()
    {
        // Warm up once before measuring baseline process thread count.
        await RunReliableDnsCycleAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(50);

        var baselineThreads = Process.GetCurrentProcess().Threads.Count;

        for (var i = 0; i < 8; i++)
        {
            await RunReliableDnsCycleAsync();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(100);

        var finalThreads = Process.GetCurrentProcess().Threads.Count;
        finalThreads.Should().BeLessThanOrEqualTo(
            baselineThreads + 4,
            "repeated server and connector cycles must dispose QuicRuntime cleanly without leaking GameCult.Quic.Pump threads");
    }

    [Test]
    public async Task Ipv6LiteralUriAndDualStackDnsLocalhostConnectCleanly()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.IPv6Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity,
            HandshakeTimeout = TimeSpan.FromSeconds(4)
        });

        // 1. Bracketed IPv6 literal URI ([::1]) strips brackets for TLS SNI (::1) and connects cleanly.
        var ipv6LiteralEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://[::1]:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var ipv6Candidate = new CultMeshTransportCandidate(ipv6LiteralEndpoint);
        connector.CanConnect(ipv6Candidate).Should().BeTrue();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var ipv6Client = await connector.ConnectAsync(ipv6Candidate, target, timeout.Token))
        {
            ipv6Client.TransportId.Should().Be("quinn-quic-realtime");
            await WaitUntilAsync(() => server.ConnectionCount == 1);

            await ipv6Client.SendAsync(Frame(41, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
            (await server.ReceiveAsync(timeout.Token)).Sequence.Should().Be(41);

            await server.BroadcastAsync(Frame(42, CultMeshRealtimeDelivery.Unreliable), timeout.Token);
            (await ipv6Client.ReceiveAsync(timeout.Token)).Sequence.Should().Be(42);
        }

        // 2. Dual-stack DNS ('localhost') resolves both IPv4 and IPv6 and connects to an IPv6-only listener.
        var localhostAddresses = await Dns.GetHostAddressesAsync("localhost");
        if (Array.Exists(localhostAddresses, static a => a.Equals(IPAddress.IPv6Loopback)))
        {
            var dnsEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://localhost:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
            using var dnsClient = await connector.ConnectAsync(new CultMeshTransportCandidate(dnsEndpoint), target, timeout.Token);
            dnsClient.TransportId.Should().Be("quinn-quic-realtime");
            await dnsClient.SendAsync(Frame(43, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
            (await server.ReceiveAsync(timeout.Token)).Sequence.Should().Be(43);
        }
    }

    [Test]
    public async Task ServerClientTrustAllowListRejection_SurfacesIOExceptionOnClientReceiveAsync()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var allowedIdentity = QuicRpkIdentity.Generate();
        using var rogueIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { allowedIdentity.PeerId })
        });

        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var rogueConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = rogueIdentity,
            HandshakeTimeout = TimeSpan.FromSeconds(4)
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = await rogueConnector.ConnectAsync(
            new CultMeshTransportCandidate(endpoint),
            target,
            timeout.Token);

        Func<Task> receive = () => client.ReceiveAsync(timeout.Token);
        var ex = await receive.Should().ThrowAsync<IOException>(
            "peer certificate rejection must surface IOException diagnostics rather than ChannelClosedException");
        ex.Which.Message.Should().Contain("ApplicationVerificationFailure");
        server.ConnectionCount.Should().Be(0);
    }

    [Test]
    public async Task Dispose_WithActiveServerClientsAndSharedConnector_DoesNotRaiseUnobservedTaskException()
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
            await RunServerDisposeWithActiveClientsCyclesAsync();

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
                    "disposing server with active clients must never dispose _shutdown before transport loops complete");
            }

            await RunSharedConnectorDisposeCyclesAsync();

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
                    "disposing a shared-connector client while another remains open must never dispose _shutdown before loops complete");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunServerDisposeWithActiveClientsCyclesAsync()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        for (var i = 0; i < 5; i++)
        {
            var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ServerIdentity = serverIdentity,
                ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
            });
            var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
            using var client = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target);
            await WaitUntilAsync(() => server.ConnectionCount == 1);

            await server.DisposeAsync();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunSharedConnectorDisposeCyclesAsync()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        for (var i = 0; i < 5; i++)
        {
            await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ServerIdentity = serverIdentity,
                ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
            });
            var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
            using var client1 = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target);
            var client2 = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target);
            await WaitUntilAsync(() => server.ConnectionCount == 2);

            // Disposing client2 while client1 keeps _runtimeRefCount > 0 returns synchronously from _runtimeLease.Dispose().
            client2.Dispose();
        }
    }

    [Test]
    public async Task Dispose_WithActiveReliableOrderedStreams_DoesNotRaiseUnobservedTaskException()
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
            await RunActiveReliableStreamDisposeCyclesAsync(iterations: 60);

            for (var i = 0; i < 4; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(25);
            }

            lock (unobserved)
            {
                unobserved.Should().BeEmpty(
                    "tearing down active persistent ReliableOrdered streams concurrently with Dispose/DisposeAsync must never leak an unobserved task exception");
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunActiveReliableStreamDisposeCyclesAsync(int iterations)
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ServerIdentity = serverIdentity,
                ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
            });
            var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var client = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);

            // Establish persistent ReliableOrdered streams in both directions so ReadStreamAsync is awaiting ReadFramedAsync.
            await client.SendAsync(Frame(3000 + iteration, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
            var serverFrame = await server.ReceiveAsync(timeout.Token);
            serverFrame.Sequence.Should().Be(3000 + iteration);

            await server.BroadcastAsync(Frame(4000 + iteration, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
            var clientFrame = await client.ReceiveAsync(timeout.Token);
            clientFrame.Sequence.Should().Be(4000 + iteration);

            if ((iteration & 1) == 0)
            {
                // Race client.Dispose() against server.DisposeAsync() while persistent streams are open.
                var clientDisposeTask = Task.Run(() => client.Dispose());
                await server.DisposeAsync();
                await clientDisposeTask;
            }
            else
            {
                // Close client immediately before server teardown so peer stream close races local _disposed.
                client.Dispose();
                await server.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task ServerAcceptsClient_ImmediateSendReceiveBroadcastReply_Succeeds30Of30()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        for (var iteration = 0; iteration < 30; iteration++)
        {
            await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ServerIdentity = serverIdentity,
                ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
            });
            var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var client = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);

            await client.SendAsync(Frame(1000 + iteration, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);

            var serverReceived = await server.ReceiveAsync(timeout.Token);
            serverReceived.Sequence.Should().Be(1000 + iteration);
            server.ConnectionCount.Should().BeGreaterThanOrEqualTo(
                1,
                $"accepted client must be registered in _clients before its inbound frames reach ReceiveAsync (iteration {iteration})");

            await server.BroadcastAsync(Frame(2000 + iteration, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);

            var clientReply = await client.ReceiveAsync(timeout.Token);
            clientReply.Sequence.Should().Be(2000 + iteration);
        }
    }

    [Test]
    public async Task ManagedConnectorReceivesFromExternalProvider()
    {
        var endpoint = Environment.GetEnvironmentVariable("CULTMESH_NATIVE_EXTERNAL_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
            Assert.Ignore("Set CULTMESH_NATIVE_EXTERNAL_ENDPOINT to exercise cross-process managed/external-provider parity.");

        var connector = new CultMeshQuicRealtimeTransportConnector();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var transport = await connector.ConnectAsync(
            new CultMeshTransportCandidate(endpoint!),
            new CultMeshSessionTarget("interop", "interop.ts-provider"),
            timeout.Token);

        var frame = await transport.ReceiveAsync(timeout.Token);
        transport.TransportId.Should().Be("quinn-quic-realtime");
        frame.SchemaId.Should().NotBeNullOrWhiteSpace();
        frame.BodyId.Should().NotBeNullOrWhiteSpace();
        frame.Payload.Should().NotBeEmpty();

        var hex = Convert.ToHexString(CultMeshRealtimeWireProtocol.EncodeFrame(frame));
        TestContext.Out.WriteLine($"CULTMESH_GOLDEN_SEQUENCE={frame.Sequence}");
        TestContext.Out.WriteLine($"CULTMESH_GOLDEN_HEX={hex}");
    }

    [Test]
    public async Task ManagedConnectorReceivesRetainedFrameFromExternalProvider()
    {
        var endpoint = Environment.GetEnvironmentVariable("CULTMESH_NATIVE_EXTERNAL_ENDPOINT");
        if (string.IsNullOrWhiteSpace(endpoint))
            Assert.Ignore("Set CULTMESH_NATIVE_EXTERNAL_ENDPOINT to exercise cross-process retained-frame parity.");

        var expectedPayload = Environment.GetEnvironmentVariable("CULTMESH_NATIVE_EXTERNAL_EXPECTED_PAYLOAD") ?? "frame-3";
        var connector = new CultMeshQuicRealtimeTransportConnector();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var transport = await connector.ConnectAsync(
            new CultMeshTransportCandidate(endpoint!),
            new CultMeshSessionTarget("interop", "interop.ts-provider"),
            timeout.Token);

        var frame = await transport.ReceiveAsync(timeout.Token);
        transport.TransportId.Should().Be("quinn-quic-realtime");
        frame.Delivery.Should().Be(CultMeshRealtimeDelivery.LatestOnly);
        System.Text.Encoding.UTF8.GetString(frame.Payload.Span).Should().Be(expectedPayload);
    }

    [Test]
    public async Task AcceptStreamsAsync_LatestOnlyBurst_DoesNotLeakCompletedReaders()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = (CultMeshQuicRealtimeTransport)await connector.ConnectAsync(
            new CultMeshTransportCandidate(endpoint),
            new CultMeshSessionTarget("aetheria", "service:aetheria.daemon"),
            timeout.Token);

        const int burstCount = 150;
        for (long seq = 1; seq <= burstCount; seq++)
        {
            await server.BroadcastAsync(Frame(seq, CultMeshRealtimeDelivery.LatestOnly), timeout.Token);
        }

        long lastSeen = 0;
        while (lastSeen < burstCount)
        {
            var received = await client.ReceiveAsync(timeout.Token);
            lastSeen = received.Sequence;
        }

        await WaitUntilAsync(() => client.ActiveStreamReaderCount == 0);
        client.ActiveStreamReaderCount.Should().Be(
            0,
            "completed fast LatestOnly stream readers must be pruned from _streamReaders without leaking");
    }

    [Test]
    public async Task NonDisposedReadStreamOwnedAsync_MalformedStream_PropagatesErrorAndDrainsReaders()
    {
        using var runtime = new QuicRuntime();
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        using var serverEndpoint = QuicEndpoint.BindServer(
            runtime,
            new IPEndPoint(IPAddress.Loopback, 0),
            serverIdentity,
            QuicTrustPolicy.AllowAnyRpkInsecureOptIn(),
            CultMeshRealtimeWireProtocol.ApplicationProtocolName);
        using var clientEndpoint = QuicEndpoint.BindClient(
            runtime,
            new IPEndPoint(IPAddress.Loopback, 0),
            clientIdentity,
            QuicTrustPolicy.Pinned(serverIdentity.PeerId),
            CultMeshRealtimeWireProtocol.ApplicationProtocolName);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var acceptTask = serverEndpoint.AcceptAsync(timeout.Token);
        var clientConn = await clientEndpoint.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, serverEndpoint.LocalEndPoint.Port),
            serverIdentity.PeerId,
            "127.0.0.1",
            timeout.Token);
        using var serverConn = (await acceptTask)!;

        using var transport = new CultMeshQuicRealtimeTransport(
            $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{serverEndpoint.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}",
            clientConn);
        transport.Start();

        using (var badStream = await serverConn.OpenUnidirectionalStreamAsync(timeout.Token))
        {
            await badStream.SendAsync(new byte[] { 99, 1, 2, 3 }, fin: true, timeout.Token);
        }

        Func<Task> receive = () => transport.ReceiveAsync(timeout.Token);
        await receive.Should().ThrowAsync<InvalidDataException>(
            "non-disposed ReadStreamOwnedAsync must surface stream framing faults to ReceiveAsync");
        await WaitUntilAsync(() => transport.ActiveStreamReaderCount == 0);
        transport.ActiveStreamReaderCount.Should().Be(0);
    }

    [Test]
    public async Task DefaultServerOptions_RejectsUnknownPeer_AndExplicitAllowAnyRpkOptInAllowsEphemeralClient()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        await using var failClosedServer = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity
        });

        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var closedEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{failClosedServer.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var ephemeralConnector = new CultMeshQuicRealtimeTransportConnector();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var rejectedClient = await ephemeralConnector.ConnectAsync(new CultMeshTransportCandidate(closedEndpoint), target, timeout.Token))
        {
            Func<Task> receive = () => rejectedClient.ReceiveAsync(timeout.Token);
            (await receive.Should().ThrowAsync<IOException>()).Which.Message.Should().Contain("ApplicationVerificationFailure");
            failClosedServer.ConnectionCount.Should().Be(0);
        }

        await using var optInServer = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowAnyRpkInsecureOptIn()
        });
        var optInEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{optInServer.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        using var acceptedClient = await ephemeralConnector.ConnectAsync(new CultMeshTransportCandidate(optInEndpoint), target, timeout.Token);
        await WaitUntilAsync(() => optInServer.ConnectionCount == 1);
    }

    [Test]
    public async Task BroadcastAsync_BoundsRetainedLru_SupportsRemoveAndResetGenerations_AndIsolatesStalledPeer()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId }),
            MaxRetainedKeys = 2
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var i = 1; i <= 3; i++)
        {
            await server.BroadcastAsync(new CultMeshRealtimeFrame
            {
                ChannelId = "ch",
                SchemaId = "s",
                BodyId = "body-" + i,
                ProducerEpoch = 5,
                Sequence = i,
                Delivery = CultMeshRealtimeDelivery.LatestOnly,
                Payload = new byte[] { (byte)i }
            }, timeout.Token);
        }

        server.RetainedCount.Should().Be(2);
        server.RemoveRetained("ch", "body-1").Should().BeFalse("body-1 should have been evicted by LRU");
        server.RemoveRetained("ch", "body-2").Should().BeTrue();
        server.RetainedCount.Should().Be(1);

        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });

        using var healthyClient = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);
        await WaitUntilAsync(() => server.ConnectionCount == 1);

        var seeded = await healthyClient.ReceiveAsync(timeout.Token);
        seeded.BodyId.Should().Be("body-3");

        // ResetGenerations allows restarted producer starting back at epoch 0 without suppression
        // on both server retained state and reconnected/reset clients.
        server.ResetGenerations();
        server.RetainedCount.Should().Be(0);

        await server.BroadcastAsync(new CultMeshRealtimeFrame
        {
            ChannelId = "ch",
            SchemaId = "s",
            BodyId = "body-3",
            ProducerEpoch = 0,
            Sequence = 1,
            Delivery = CultMeshRealtimeDelivery.LatestOnly,
            Payload = new byte[] { 42 }
        }, timeout.Token);

        // Fresh/reconnected client receives the epoch-0 retained frame; reset existing client also accepts epoch 0.
        using (var reconnectedClient = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token))
        {
            var postResetReconnected = await reconnectedClient.ReceiveAsync(timeout.Token);
            postResetReconnected.ProducerEpoch.Should().Be(0);
            postResetReconnected.Sequence.Should().Be(1);
        }

        ((CultMeshQuicRealtimeTransport)healthyClient).ResetGenerations();
        await server.BroadcastAsync(new CultMeshRealtimeFrame
        {
            ChannelId = "ch",
            SchemaId = "s",
            BodyId = "body-3",
            ProducerEpoch = 0,
            Sequence = 2,
            Delivery = CultMeshRealtimeDelivery.LatestOnly,
            Payload = new byte[] { 43 }
        }, timeout.Token);
        var postResetExisting = await healthyClient.ReceiveAsync(timeout.Token);
        postResetExisting.ProducerEpoch.Should().Be(0);
        postResetExisting.Sequence.Should().Be(2);

        // Server double-buffering fix: inbound client frames must not accumulate in per-client _received when _observer is set.
        await healthyClient.SendAsync(Frame(99, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
        (await server.ReceiveAsync(timeout.Token)).Sequence.Should().Be(99);
        server.TotalBufferedClientInboxItems.Should().Be(0, "inbound frames must not double-buffer inside per-client _received when _observer is set");

        // Stalled/non-draining client must never HoL-block BroadcastAsync for healthy clients, and once its queue/inbox overflows it is evicted.
        using var stalledClient = await connector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);
        await WaitUntilAsync(() => server.ConnectionCount == 2);

        const int burstCount = 1100;
        var healthyDrain = Task.Run(async () =>
        {
            for (long seq = 1; seq <= burstCount; seq++)
            {
                var ok = await healthyClient.ReceiveAsync(timeout.Token);
                ok.Sequence.Should().Be(seq);
            }
        });

        for (long seq = 1; seq <= burstCount; seq++)
        {
            await server.BroadcastAsync(Frame(seq, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
            if (seq % 64 == 0)
            {
                await Task.Delay(1, timeout.Token);
            }
        }

        await healthyDrain;
        await WaitUntilAsync(() => server.ConnectionCount == 1);
        server.ConnectionCount.Should().Be(1, "overflowed/stalled peer must be evicted while healthy peer stays online");
    }

    [Test]
    public async Task ReliableOutboundOverflow_FailsClosedWithWaitSemantics_InsteadOfDropWrite()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        using var runtime = new QuicRuntime();
        var endpoint = QuicEndpoint.BindClient(
            runtime,
            new IPEndPoint(IPAddress.Loopback, 0),
            clientIdentity,
            QuicTrustPolicy.AllowList(new[] { serverIdentity.PeerId }),
            CultMeshRealtimeWireProtocol.ApplicationProtocolName);
        var connection = await endpoint.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint.Port),
            serverIdentity.PeerId,
            "localhost");

        // Construct an unstarted transport (so no reader drains _reliableOutboundQueue) with capacity 2.
        using var transport = new CultMeshQuicRealtimeTransport(
            "cultmesh-state+quic://test",
            connection,
            outboundReliableCapacity: 2);
        var encoded = CultMeshRealtimeWireProtocol.EncodeFrame(Frame(1, CultMeshRealtimeDelivery.ReliableOrdered));

        transport.TryPublishReliable(encoded).Should().BeTrue();
        transport.TryPublishReliable(encoded).Should().BeTrue();
        transport.TryPublishReliable(encoded).Should().BeFalse("Wait mode must report false on overflow instead of DropWrite silently dropping frames");
    }

    [Test]
    public void RealtimeInbox_BoundsUnreliableAndReliableAndTracksDrops()
    {
        var inbox = new CultMeshRealtimeInbox(
            reliableCapacity: 2,
            unreliableCapacity: 2,
            latestCapacity: 2);
        // Wait: CultMeshRealtimeInbox is internal in GameCult.Mesh and visible via InternalsVisibleTo!
        for (var i = 1; i <= 4; i++)
        {
            inbox.Publish(Frame(i, CultMeshRealtimeDelivery.Unreliable)).Should().BeTrue();
        }
        inbox.DroppedUnreliableCount.Should().Be(2);

        inbox.Publish(Frame(1, CultMeshRealtimeDelivery.ReliableOrdered)).Should().BeTrue();
        inbox.Publish(Frame(2, CultMeshRealtimeDelivery.ReliableOrdered)).Should().BeTrue();
        inbox.Publish(Frame(3, CultMeshRealtimeDelivery.ReliableOrdered)).Should().BeFalse();
        inbox.DroppedReliableCount.Should().Be(1);
    }

    [Test]
    public void RealtimeInbox_EnforcesPerPeerReliableCapWithoutBlockingInnocentPeers()
    {
        var inbox = new CultMeshRealtimeInbox(
            reliableCapacity: 10,
            unreliableCapacity: 10,
            latestCapacity: 10);
        var floodingPeer = new object();
        var honestPeer = new object();

        for (var i = 1; i <= 4; i++)
        {
            inbox.Publish(Frame(i, CultMeshRealtimeDelivery.ReliableOrdered), peerKey: floodingPeer, maxReliablePerPeer: 4)
                .Should().BeTrue();
        }
        inbox.Publish(Frame(5, CultMeshRealtimeDelivery.ReliableOrdered), peerKey: floodingPeer, maxReliablePerPeer: 4)
            .Should().BeFalse("flooding peer should be rejected once it reaches its per-peer cap");

        inbox.Publish(Frame(100, CultMeshRealtimeDelivery.ReliableOrdered), peerKey: honestPeer, maxReliablePerPeer: 4)
            .Should().BeTrue("innocent peer must still be able to publish into remaining inbox capacity");
    }

    [Test]
    public async Task Server_PerPeerFlood_FaultsFloodingPeerWithoutBlockingInnocentPeer()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var floodIdentity = QuicRpkIdentity.Generate();
        using var honestIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { floodIdentity.PeerId, honestIdentity.PeerId })
        });

        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        var target = new CultMeshSessionTarget("aetheria", "service:aetheria.daemon");
        var floodConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = floodIdentity
        });
        var honestConnector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = honestIdentity
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var floodClient = await floodConnector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);
        using var honestClient = await honestConnector.ConnectAsync(new CultMeshTransportCandidate(endpoint), target, timeout.Token);
        await WaitUntilAsync(() => server.ConnectionCount == 2);

        // Flood reliable frames without draining server.ReceiveAsync: flooding peer exceeds per-peer cap (256) and faults itself.
        for (long seq = 1; seq <= 320; seq++)
        {
            try
            {
                await floodClient.SendAsync(Frame(seq, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
            }
            catch
            {
                break;
            }
        }

        // Wait for flooding peer to be evicted/faulted while honest client remains connected and able to deliver frames.
        await WaitUntilAsync(() => server.ConnectionCount == 1);
        server.ConnectionCount.Should().Be(1);

        var honestFrame = new CultMeshRealtimeFrame
        {
            ChannelId = "honest.channel",
            SchemaId = "eve.entity_soa.v1",
            BodyId = "body:honest",
            ProducerEpoch = 1,
            Sequence = 777,
            Delivery = CultMeshRealtimeDelivery.ReliableOrdered,
            Payload = new byte[] { 9, 8, 7 }
        };
        await honestClient.SendAsync(honestFrame, timeout.Token);

        CultMeshRealtimeFrame? observedHonest = null;
        while (observedHonest == null)
        {
            var next = await server.ReceiveAsync(timeout.Token);
            if (next.ChannelId == "honest.channel")
            {
                observedHonest = next;
            }
        }
        observedHonest.Sequence.Should().Be(777);
    }

    private static async Task RunReliableDnsCycleAsync()
    {
        using var serverIdentity = QuicRpkIdentity.Generate();
        using var clientIdentity = QuicRpkIdentity.Generate();
        await using var server = await CultMeshQuicRealtimeServer.ListenAsync(new CultMeshQuicRealtimeServerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerIdentity = serverIdentity,
            ClientTrust = QuicTrustPolicy.AllowList(new[] { clientIdentity.PeerId })
        });

        var runtimeId = CultMeshRuntimeId.Parse("service:aetheria.daemon");
        var target = new CultMeshSessionTarget("aetheria", runtimeId.Value);
        var dnsEndpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://localhost:{server.LocalEndPoint.Port}?peer-id={serverIdentity.PeerId.ToHex()}";
        using var discovery = new CultMeshDiscoveryService(new[] { new RouteSource(dnsEndpoint) });
        using var sessions = new CultMeshSessionManager(
            discovery,
            Array.Empty<ICultMeshTransportConnector>(),
            Array.Empty<ICultMeshContentTransportConnector>(),
            new ICultMeshRealtimeTransportConnector[]
            {
                new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
                {
                    ClientIdentity = clientIdentity
                })
            },
            new CultMeshSessionManagerOptions
            {
                Trust = new CultMeshAuthorityTrustPolicy(CultMeshAuthorityTrustMode.LocalDevelopment)
            });

        using var session = await sessions.ConnectRealtimeAsync(target);
        await WaitUntilAsync(() => server.ConnectionCount == 1);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (long seq = 1; seq <= 4; seq++)
        {
            await session.SendAsync(Frame(seq, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
        }
        var serverSeqs = new List<long>(4);
        for (var i = 0; i < 4; i++)
        {
            serverSeqs.Add((await server.ReceiveAsync(timeout.Token)).Sequence);
        }
        serverSeqs.Should().Equal(1, 2, 3, 4);

        for (long seq = 10; seq <= 13; seq++)
        {
            await server.BroadcastAsync(Frame(seq, CultMeshRealtimeDelivery.ReliableOrdered), timeout.Token);
        }
        var clientSeqs = new List<long>(4);
        for (var i = 0; i < 4; i++)
        {
            clientSeqs.Add((await session.ReceiveAsync(timeout.Token)).Sequence);
        }
        clientSeqs.Should().Equal(10, 11, 12, 13);
    }

    private static CultMeshSessionManager CreateSessions(
        CultMeshQuicRealtimeServer server,
        QuicPeerId serverPeerId,
        QuicRpkIdentity clientIdentity)
    {
        var endpoint = $"{CultMeshQuicRealtimeTransportConnector.Scheme}://127.0.0.1:{server.LocalEndPoint.Port}?peer-id={serverPeerId.ToHex()}";
        var discovery = new CultMeshDiscoveryService(new[] { new RouteSource(endpoint) });
        var connector = new CultMeshQuicRealtimeTransportConnector(new CultMeshQuicRealtimeConnectorOptions
        {
            ClientIdentity = clientIdentity
        });
        return new CultMeshSessionManager(
            discovery,
            Array.Empty<ICultMeshTransportConnector>(),
            Array.Empty<ICultMeshContentTransportConnector>(),
            new ICultMeshRealtimeTransportConnector[] { connector },
            new CultMeshSessionManagerOptions
            {
                Trust = new CultMeshAuthorityTrustPolicy(CultMeshAuthorityTrustMode.LocalDevelopment)
            });
    }

    private static CultMeshRealtimeFrame Frame(
        long sequence,
        CultMeshRealtimeDelivery delivery,
        long producerEpoch = 7) => new()
    {
        ChannelId = "aetheria.entities",
        SchemaId = "eve.entity_soa.v1",
        BodyId = "body:aetheria:entities",
        ProducerEpoch = producerEpoch,
        Sequence = sequence,
        Delivery = delivery,
        Payload = new byte[] { 3, 4, 5 }
    };

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Timed out waiting for QUIC connection state.");
            await Task.Delay(10);
        }
    }

    private sealed class RouteSource(string endpoint) : ICultMeshLookupSource
    {
        public string SourceId => "quic-test";

        public Task<IReadOnlyList<CultMeshDiscoveryObservation>> LookupAsync(
            CultMeshDiscoveryQuery query,
            CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            IReadOnlyList<CultMeshDiscoveryObservation> result = new[]
            {
                new CultMeshDiscoveryObservation(
                    new CultMeshVerseDescriptor(
                        "aetheria",
                        "Aetheria",
                        CultMeshVerseAuthorityModel.OperatorCluster,
                        new CultMeshVerseCompatibility("cultmesh.v1", "test"),
                        new[] { endpoint },
                        new[] { "service:aetheria.daemon" }),
                    SourceId,
                    now,
                    now.AddMinutes(1),
                    CultMeshDiscoveryTrust.Signed)
            };
            return Task.FromResult(result);
        }
    }
}
