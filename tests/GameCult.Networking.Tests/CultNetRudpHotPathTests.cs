#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NUnit.Framework;

namespace GameCult.Networking.Tests
{
    public sealed class CultNetRudpHotPathTests
    {
        private const uint ConnectionId = 0x36D0_0001;

        private static Socket BindUdp()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socket.ReceiveTimeout = 200;
            return socket;
        }

        private static CultNetRudpPacket ReceiveRawPacket(Socket socket, out EndPoint remote)
        {
            var buf = new byte[65535];
            remote = new IPEndPoint(IPAddress.Any, 0);
            var n = socket.ReceiveFrom(buf, ref remote);
            return CultNetRudpPacketCodec.Decode(buf.AsSpan(0, n));
        }

        private static void SendRawPacket(Socket socket, EndPoint remote, CultNetRudpPacket packet)
        {
            var wire = CultNetRudpPacketCodec.Encode(packet);
            socket.SendTo(wire, remote);
        }

        private static string[] DeliveredTexts(CultNetRudpReceiveResult result)
            => result.Delivered.Select(f => Encoding.UTF8.GetString(f.Payload)).ToArray();

        [Test]
        public void PollResends_RetransmitsDueReliableFrames_AndUnblocksOrderedHeld_WhileSelectReadHasUnreliableTraffic()
        {
            // --- 1) Client transport (CultNetRudpSocketTransportConnection) ---
            using (var rawServer = BindUdp())
            using (var clientSocket = BindUdp())
            using (var client = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "cut36d-client",
                Socket = clientSocket,
                Mode = CultNetRudpSocketMode.Client,
                RemoteEndPoint = rawServer.LocalEndPoint!,
                ConnectionId = ConnectionId,
                InitialSequence = 1,
                ResendDelayMs = 20
            }))
            {
                var serverSession = new CultNetRudpSession(new CultNetRudpSessionOptions
                {
                    ConnectionId = ConnectionId,
                    InitialSequence = 500,
                    ResendDelayMs = 20
                });

                client.Connect();
                var connectPkt = ReceiveRawPacket(rawServer, out var clientEp);
                var acceptPkt = serverSession.AcceptConnect(connectPkt, 0);
                SendRawPacket(rawServer, clientEp, acceptPkt);

                Assert.That(client.AwaitConnected(TimeSpan.FromSeconds(1)), Is.True);
                // Drain the client's Ack for Accept on rawServer if present.
                while (rawServer.Poll(10_000, SelectMode.SelectRead))
                    _ = ReceiveRawPacket(rawServer, out _);

                client.SendSchema("frame-1");
                client.SendSchema("frame-2");

                var pkt1 = ReceiveRawPacket(rawServer, out _);
                var pkt2 = ReceiveRawPacket(rawServer, out _);
                Assert.That(pkt1.Reliable && pkt2.Reliable, Is.True);

                // Drop pkt1; deliver pkt2 to serverSession so pkt2 sits in _orderedHeld.
                var heldRes = serverSession.Receive(pkt2, 10);
                Assert.That(heldRes.Delivered, Is.Empty, "frame-2 must wait in _orderedHeld while frame-1 is missing");

                // Flood unread unreliable 'latest' datagrams into client's socket so SelectRead stays true.
                for (var i = 0; i < 6; i++)
                {
                    var latestPkt = serverSession.Send(
                        "latest",
                        Encoding.UTF8.GetBytes($"flood-{i}"),
                        new CultNetRudpSendOptions { Reliable = false, Ordered = false, Sequenced = true });
                    SendRawPacket(rawServer, clientEp, latestPkt);
                }

                Assert.That(clientSocket.Poll(50_000, SelectMode.SelectRead), Is.True, "client socket must have unread datagrams");

                // Wait past ResendDelayMs and call PollResends WITHOUT draining clientSocket.
                Thread.Sleep(35);
                client.PollResends();

                Assert.That(rawServer.Poll(100_000, SelectMode.SelectRead), Is.True,
                    "client PollResends must retransmit due reliable frames even while SelectRead is hot");

                var delivered = new List<string>();
                while (rawServer.Poll(20_000, SelectMode.SelectRead))
                {
                    var resent = ReceiveRawPacket(rawServer, out _);
                    delivered.AddRange(DeliveredTexts(serverSession.Receive(resent, 50)));
                }

                Assert.That(delivered, Is.EqualTo(new[] { "frame-1", "frame-2" }));
            }

            // --- 2) Server transport (CultNetRudpSocketTransportServer) ---
            using (var serverSocket = BindUdp())
            using (var rawClient = BindUdp())
            using (var server = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "cut36d-server",
                Socket = serverSocket,
                ConnectionId = ConnectionId,
                InitialSequence = 500,
                ResendDelayMs = 20
            }))
            {
                var clientSession = new CultNetRudpSession(new CultNetRudpSessionOptions
                {
                    ConnectionId = ConnectionId,
                    InitialSequence = 1,
                    ResendDelayMs = 20
                });

                SendRawPacket(rawClient, serverSocket.LocalEndPoint!, clientSession.CreateConnect(0));
                Assert.That(server.TryReceiveOnce(out _), Is.True);
                var acceptPkt = ReceiveRawPacket(rawClient, out var serverEp);
                clientSession.Receive(acceptPkt, 1);

                var peer = server.Peers.Single();
                server.SendSchema(peer, "srv-1");
                server.SendSchema(peer, "srv-2");

                var pkt1 = ReceiveRawPacket(rawClient, out _);
                var pkt2 = ReceiveRawPacket(rawClient, out _);
                Assert.That(pkt1.Reliable && pkt2.Reliable, Is.True);

                // Drop pkt1; feed pkt2 so it waits in _orderedHeld.
                var heldRes = clientSession.Receive(pkt2, 10);
                Assert.That(heldRes.Delivered, Is.Empty, "srv-2 must wait in _orderedHeld while srv-1 is missing");

                // Flood unread unreliable 'latest' datagrams into serverSocket so SelectRead stays true.
                for (var i = 0; i < 6; i++)
                {
                    var latestPkt = clientSession.Send(
                        "latest",
                        Encoding.UTF8.GetBytes($"cflood-{i}"),
                        new CultNetRudpSendOptions { Reliable = false, Ordered = false, Sequenced = true });
                    SendRawPacket(rawClient, serverEp, latestPkt);
                }

                Assert.That(serverSocket.Poll(50_000, SelectMode.SelectRead), Is.True, "server socket must have unread datagrams");

                Thread.Sleep(35);
                server.PollResends();

                Assert.That(rawClient.Poll(100_000, SelectMode.SelectRead), Is.True,
                    "server PollResends must retransmit due reliable frames even while SelectRead is hot");

                var delivered = new List<string>();
                while (rawClient.Poll(20_000, SelectMode.SelectRead))
                {
                    var resent = ReceiveRawPacket(rawClient, out _);
                    delivered.AddRange(DeliveredTexts(clientSession.Receive(resent, 50)));
                }

                Assert.That(delivered, Is.EqualTo(new[] { "srv-1", "srv-2" }));
            }
        }

        [Test]
        public void TryReceiveOnce_EmitsZeroAcksForUnreliableLatestAndRealtime_WhileSchemaStillAcks()
        {
            // --- 1) Client transport ---
            using (var rawServer = BindUdp())
            using (var clientSocket = BindUdp())
            using (var client = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "cut36d-client-ack",
                Socket = clientSocket,
                Mode = CultNetRudpSocketMode.Client,
                RemoteEndPoint = rawServer.LocalEndPoint!,
                ConnectionId = ConnectionId,
                InitialSequence = 1
            }))
            {
                var serverSession = new CultNetRudpSession(new CultNetRudpSessionOptions
                {
                    ConnectionId = ConnectionId,
                    InitialSequence = 500
                });

                client.Connect();
                var connectPkt = ReceiveRawPacket(rawServer, out var clientEp);
                SendRawPacket(rawServer, clientEp, serverSession.AcceptConnect(connectPkt, 0));
                Assert.That(client.AwaitConnected(TimeSpan.FromSeconds(1)), Is.True);
                while (rawServer.Poll(10_000, SelectMode.SelectRead))
                    _ = ReceiveRawPacket(rawServer, out _);

                var bytesSentBefore = client.Stats.BytesSent;

                for (var i = 0; i < 10; i++)
                {
                    var latest = serverSession.Send("latest", Encoding.UTF8.GetBytes($"l-{i}"),
                        new CultNetRudpSendOptions { Reliable = false, Ordered = false, Sequenced = true });
                    SendRawPacket(rawServer, clientEp, latest);

                    var realtime = serverSession.Send("realtime", Encoding.UTF8.GetBytes($"r-{i}"),
                        new CultNetRudpSendOptions { Reliable = false, Ordered = false, Sequenced = false });
                    SendRawPacket(rawServer, clientEp, realtime);
                }

                var receivedFrames = 0;
                var deadline = DateTime.UtcNow.AddSeconds(1);
                while (receivedFrames < 20 && DateTime.UtcNow < deadline)
                {
                    if (client.TryReceiveOnce(out var frame) && frame != null)
                        receivedFrames++;
                }

                Assert.That(receivedFrames, Is.EqualTo(20));
                Assert.That(client.Stats.BytesSent, Is.EqualTo(bytesSentBefore),
                    "client must emit 0 BytesSent / 0 Acks for unreliable latest/realtime packets");
                Assert.That(rawServer.Poll(20_000, SelectMode.SelectRead), Is.False,
                    "no standalone Ack datagram should be sent for unreliable packets");

                // Reliable schema packet must still emit a standalone Ack.
                var schema = serverSession.Send("schema", Encoding.UTF8.GetBytes("reliable-schema"),
                    new CultNetRudpSendOptions { Reliable = true, Ordered = true });
                SendRawPacket(rawServer, clientEp, schema);

                CultNetTransportFrame? schemaFrame = null;
                deadline = DateTime.UtcNow.AddSeconds(1);
                while (schemaFrame == null && DateTime.UtcNow < deadline)
                {
                    client.TryReceiveOnce(out schemaFrame);
                }

                Assert.That(schemaFrame, Is.Not.Null);
                Assert.That(client.Stats.BytesSent, Is.GreaterThan(bytesSentBefore));
                Assert.That(rawServer.Poll(100_000, SelectMode.SelectRead), Is.True);
                var ackPkt = ReceiveRawPacket(rawServer, out _);
                Assert.That(ackPkt.PacketType, Is.EqualTo(CultNetRudpPacketType.Ack));
            }

            // --- 2) Server transport ---
            using (var serverSocket = BindUdp())
            using (var rawClient = BindUdp())
            using (var server = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "cut36d-server-ack",
                Socket = serverSocket,
                ConnectionId = ConnectionId,
                InitialSequence = 500
            }))
            {
                var clientSession = new CultNetRudpSession(new CultNetRudpSessionOptions
                {
                    ConnectionId = ConnectionId,
                    InitialSequence = 1
                });

                SendRawPacket(rawClient, serverSocket.LocalEndPoint!, clientSession.CreateConnect(0));
                Assert.That(server.TryReceiveOnce(out _), Is.True);
                var acceptPkt = ReceiveRawPacket(rawClient, out var serverEp);
                clientSession.Receive(acceptPkt, 1);

                var bytesSentBefore = server.Stats.BytesSent;

                for (var i = 0; i < 10; i++)
                {
                    var latest = clientSession.Send("latest", Encoding.UTF8.GetBytes($"cl-{i}"),
                        new CultNetRudpSendOptions { Reliable = false, Ordered = false, Sequenced = true });
                    SendRawPacket(rawClient, serverEp, latest);

                    var realtime = clientSession.Send("realtime", Encoding.UTF8.GetBytes($"cr-{i}"),
                        new CultNetRudpSendOptions { Reliable = false, Ordered = false, Sequenced = false });
                    SendRawPacket(rawClient, serverEp, realtime);
                }

                var receivedFrames = 0;
                var deadline = DateTime.UtcNow.AddSeconds(1);
                while (receivedFrames < 20 && DateTime.UtcNow < deadline)
                {
                    if (server.TryReceiveOnce(out var frame) && frame != null)
                        receivedFrames++;
                }

                Assert.That(receivedFrames, Is.EqualTo(20));
                Assert.That(server.Stats.BytesSent, Is.EqualTo(bytesSentBefore),
                    "server must emit 0 BytesSent / 0 Acks for unreliable latest/realtime packets");
                Assert.That(rawClient.Poll(20_000, SelectMode.SelectRead), Is.False,
                    "server must send no standalone Ack datagram for unreliable packets");

                // Reliable schema packet must still emit a standalone Ack.
                var schema = clientSession.Send("schema", Encoding.UTF8.GetBytes("client-schema"),
                    new CultNetRudpSendOptions { Reliable = true, Ordered = true });
                SendRawPacket(rawClient, serverEp, schema);

                CultNetRudpSocketServerFrame? schemaFrame = null;
                deadline = DateTime.UtcNow.AddSeconds(1);
                while (schemaFrame == null && DateTime.UtcNow < deadline)
                {
                    server.TryReceiveOnce(out schemaFrame);
                }

                Assert.That(schemaFrame, Is.Not.Null);
                Assert.That(server.Stats.BytesSent, Is.GreaterThan(bytesSentBefore));
                Assert.That(rawClient.Poll(100_000, SelectMode.SelectRead), Is.True);
                var ackPkt = ReceiveRawPacket(rawClient, out _);
                Assert.That(ackPkt.PacketType, Is.EqualTo(CultNetRudpPacketType.Ack));
            }
        }

        [Test]
        public void TryReceiveOnce_DoesNotAllocate64KbBuffers_OnIdlePollsOrPacketReceives()
        {
            using var serverSocket = BindUdp();
            using var clientSocket = BindUdp();
            using var server = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "cut36d-alloc-server",
                Socket = serverSocket,
                ConnectionId = ConnectionId,
                InitialSequence = 500
            });
            using var client = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "cut36d-alloc-client",
                Socket = clientSocket,
                Mode = CultNetRudpSocketMode.Client,
                RemoteEndPoint = serverSocket.LocalEndPoint!,
                ConnectionId = ConnectionId,
                InitialSequence = 1
            });

            client.Connect();
            var deadline = DateTime.UtcNow.AddSeconds(1);
            while ((!client.Connected || server.Peers.Count == 0) && DateTime.UtcNow < deadline)
            {
                server.TryReceiveOnce(out _);
                client.TryReceiveOnce(out _);
                Thread.Sleep(1);
            }
            Assert.That(client.Connected, Is.True);
            var peer = server.Peers.Single();
            // Drain any handshake Ack on server.
            while (server.TryReceiveOnce(out _)) { }
            while (client.TryReceiveOnce(out _)) { }

            var payload = new byte[64];
            for (var i = 0; i < payload.Length; i++) payload[i] = (byte)i;

            // Warm up JIT and internal structures.
            for (var i = 0; i < 10; i++)
            {
                client.Send("latest", payload);
                while (!server.TryReceiveOnce(out _)) { }
                server.Send(peer, "latest", payload);
                while (!client.TryReceiveOnce(out _)) { }
            }
            for (var i = 0; i < 10; i++)
            {
                client.TryReceiveOnce(out _);
                server.TryReceiveOnce(out _);
            }

            // 1) Idle poll allocations: 500 idle polls <= 1024 B total.
            var clientIdleBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 500; i++)
                client.TryReceiveOnce(out _);
            var clientIdleAlloc = GC.GetAllocatedBytesForCurrentThread() - clientIdleBefore;
            Assert.That(clientIdleAlloc, Is.LessThanOrEqualTo(1024),
                $"client 500 idle polls allocated {clientIdleAlloc} B (expected <= 1024 B)");

            var serverIdleBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 500; i++)
                server.TryReceiveOnce(out _);
            var serverIdleAlloc = GC.GetAllocatedBytesForCurrentThread() - serverIdleBefore;
            Assert.That(serverIdleAlloc, Is.LessThanOrEqualTo(1024),
                $"server 500 idle polls allocated {serverIdleAlloc} B (expected <= 1024 B)");

            // 2) Packet receive allocations: 200 receives average < 4096 B/packet.
            long clientRxAlloc = 0;
            long serverRxAlloc = 0;
            const int totalPackets = 200;
            const int batchSize = 20;

            for (var batch = 0; batch < totalPackets / batchSize; batch++)
            {
                for (var i = 0; i < batchSize; i++)
                    server.Send(peer, "latest", payload);

                var rxCount = 0;
                var before = GC.GetAllocatedBytesForCurrentThread();
                while (rxCount < batchSize)
                {
                    if (client.TryReceiveOnce(out var f) && f != null)
                        rxCount++;
                }
                clientRxAlloc += GC.GetAllocatedBytesForCurrentThread() - before;

                for (var i = 0; i < batchSize; i++)
                    client.Send("latest", payload);

                rxCount = 0;
                before = GC.GetAllocatedBytesForCurrentThread();
                while (rxCount < batchSize)
                {
                    if (server.TryReceiveOnce(out var f) && f != null)
                        rxCount++;
                }
                serverRxAlloc += GC.GetAllocatedBytesForCurrentThread() - before;
            }

            var clientAvg = clientRxAlloc / (double)totalPackets;
            var serverAvg = serverRxAlloc / (double)totalPackets;
            Assert.That(clientAvg, Is.LessThan(4096.0),
                $"client receive averaged {clientAvg:F1} B/packet (expected < 4096 B)");
            Assert.That(serverAvg, Is.LessThan(4096.0),
                $"server receive averaged {serverAvg:F1} B/packet (expected < 4096 B)");
        }
    }
}
