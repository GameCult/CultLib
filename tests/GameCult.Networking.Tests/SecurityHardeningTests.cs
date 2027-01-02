#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using NUnit.Framework;

namespace GameCult.Networking.Tests
{
    [TestFixture]
    public sealed class SecurityHardeningTests
    {
        private static readonly TimeSpan WaitCap = TimeSpan.FromSeconds(10);

        [Test]
        public void DeriveFieldNonce_ProducesDistinctNoncesPerDomain()
        {
            var master = Secret.NewNonce;
            var auth = Secret.DeriveFieldNonce(master, "login.auth");
            var password = Secret.DeriveFieldNonce(master, "login.password");
            var email = Secret.DeriveFieldNonce(master, "register.email");

            Assert.That(auth, Has.Length.EqualTo(12));
            Assert.That(password, Has.Length.EqualTo(12));
            Assert.That(auth, Is.Not.EqualTo(master));
            Assert.That(password, Is.Not.EqualTo(auth));
            Assert.That(email, Is.Not.EqualTo(auth));
            Assert.That(email, Is.Not.EqualTo(password));

            // Cross-runtime golden vectors matching Rust/TypeScript/Python.
            var goldenMaster = Convert.FromHexString("000102030405060708090a0b");
            Assert.That(Convert.ToHexString(Secret.DeriveFieldNonce(goldenMaster, "login.auth")).ToLowerInvariant(), Is.EqualTo("0d086261903400f4af7b0cb7"));
            Assert.That(Convert.ToHexString(Secret.DeriveFieldNonce(goldenMaster, "login.password")).ToLowerInvariant(), Is.EqualTo("a2a0fd5967143c308988dc07"));
            Assert.That(Convert.ToHexString(Secret.DeriveFieldNonce(goldenMaster, "register.email")).ToLowerInvariant(), Is.EqualTo("8c103e760e077ae818ad1120"));
        }

        [Test]
        public async Task Server_ValidatesPasswordBounds_8To1024()
        {
            var cache = new CultCache();
            var security = ServerSecurityOptions.Development();
            using var server = new Server(cache, security) { Port = 0 };
            server.Start();

            using var client = new RudpAuthClient(server.Port, security, server.ConnectionId);

            client.Register("alice@example.test", "alice1", "short");
            Assert.That(await client.NextErrorAsync(), Is.EqualTo("Password Invalid"));

            client.Register("alice@example.test", "alice2", new string('a', 1025));
            Assert.That(await client.NextErrorAsync(), Is.EqualTo("Password Invalid"));

            client.Login("alice@example.test", new string('a', 1025));
            Assert.That(await client.NextErrorAsync(), Is.EqualTo("Invalid credentials"));
        }

        [Test]
        public void Server_IsValidEmail_IsLinearTimeOnBacktrackingInput()
        {
            using var server = new Server(new CultCache(), ServerSecurityOptions.Development());
            var evil = new string('a', 100_000) + "!";
            var sw = Stopwatch.StartNew();
            var result = server.IsValidEmail(evil);
            sw.Stop();

            Assert.That(result, Is.False);
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(200));
            Assert.That(server.IsValidEmail("alice.smith+tag@sub.example.com"), Is.True);
            Assert.That(server.IsValidEmail("bad..dot@example.com"), Is.False);
            Assert.That(server.IsValidEmail("bad@example"), Is.False);
        }

        [Test]
        public async Task Server_RegisterLoginDisconnect_SupportsLongPasswords_And_GenericLoginError()
        {
            var cache = new CultCache();
            var security = new ServerSecurityOptions("test-conn-key-1", "test-sign-secret-1");
            var serverLogger = new TestLogger();
            using var server = new Server(cache, security) { Port = 0, Logger = serverLogger };
            server.Start();

            using var client1 = new RudpAuthClient(server.Port, security, server.ConnectionId);
            using var client2 = new RudpAuthClient(server.Port, security, server.ConnectionId);
            var login1 = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var login2 = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            client1.On<LoginSuccessMessage>(msg => login1.TrySetResult(msg));
            client2.On<LoginSuccessMessage>(msg => login2.TrySetResult(msg));

            var longPassword = new string('P', 48); // > 32 chars (previously rejected) and <= 1024.
            client1.Register("alice@example.test", "alice_one", longPassword);
            var completed = await Task.WhenAny(login1.Task, Task.Delay(WaitCap));
            if (completed != login1.Task)
            {
                Assert.Fail($"Register timed out. client1Errors=[{string.Join("; ", client1.Errors)}], serverLogs=[{string.Join("; ", serverLogger.Messages)}]");
            }
            Assert.That(client1.Verified, Is.True);

            client1.Disconnect();
            Assert.That(client1.Verified, Is.False);

            // Wrong username and wrong password must both return generic "Invalid credentials".
            client2.Login("nobody@example.test", longPassword);
            Assert.That(await client2.NextErrorAsync(), Is.EqualTo("Invalid credentials"));

            client2.Login("alice@example.test", new string('X', 48));
            Assert.That(await client2.NextErrorAsync(), Is.EqualTo("Invalid credentials"));

            client2.Login("alice@example.test", longPassword);
            await login2.Task.WaitAsync(WaitCap);
            Assert.That(client2.Verified, Is.True);
        }

        [Test]
        public async Task Server_FailsClosed_ForUnauthenticatedDatabaseMessages_ByDefault()
        {
            var cache = new CultCache();
            var database = new CultNetDatabase(cache);
            await database.PutAsync(new CultRecordKey("secret:1"), new NetworkingTests.NetworkSchemaNote
            {
                Schema = "tests.networking_note.v1",
                Text = "classified"
            });

            var security = ServerSecurityOptions.Development();
            using var server = new Server(cache, security) { Port = 0 };
            using var databaseServer = new CultNetDatabaseServer(server, database);
            server.Start();

            using var raw = StartRawClient(server.Port, server.ConnectionId, out var received);
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetSnapshotRequestMessage
            {
                MessageId = "unauth-snap"
            }));
            var err1 = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(err1.Error, Is.EqualTo("User Not Verified"));

            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetSnapshotRequestV1Message
            {
                MessageId = "unauth-snap-v1",
                Selection = new CultNetSelection()
            }));
            var err2 = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(err2.Error, Is.EqualTo("User Not Verified"));

            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
            {
                MessageId = "unauth-sub",
                SubscriptionId = "s1",
                IncludeSnapshot = true
            }));
            var err3 = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(err3.Error, Is.EqualTo("User Not Verified"));

            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeV1Message
            {
                MessageId = "unauth-sub-v1",
                SubscriptionId = "s2",
                Selection = new CultNetSelection()
            }));
            var err4 = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(err4.Error, Is.EqualTo("User Not Verified"));
        }

        [Test]
        public async Task CultNetDatabaseServer_CleansUpSubscriptionsOnDisconnect_AndEnforcesMaxPerPeer()
        {
            var cache = new CultCache();
            var database = new CultNetDatabase(cache);
            var security = ServerSecurityOptions.Development();
            using var server = new Server(cache, security)
            {
                Port = 0,
                AllowUnauthenticatedDatabaseMessages = true
            };
            using var databaseServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
            {
                MaxSubscriptionsPerPeer = 2
            });
            server.Start();

            var subscriptionsField = typeof(CultNetDatabaseServer).GetField(
                "_subscriptions",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var subscriptions = (ConcurrentDictionary<string, IDisposable>)subscriptionsField.GetValue(databaseServer)!;
            using (var raw = StartRawClient(server.Port, server.ConnectionId, out var received))
            {
                for (var i = 0; i < 2; i++)
                {
                    raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
                    {
                        MessageId = $"m-{i}",
                        SubscriptionId = $"sub-{i}",
                        IncludeSnapshot = false
                    }));
                    _ = await NextSchemaMessageAsync<CultNetSnapshotResponseRawMessage>(received);
                }

                // 3rd distinct subscription exceeds MaxSubscriptionsPerPeer=2.
                raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
                {
                    MessageId = "m-2",
                    SubscriptionId = "sub-2",
                    IncludeSnapshot = false
                }));
                var limitError = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
                Assert.That(limitError.Error, Does.Contain("subscription limit"));

                Assert.That(subscriptions.Count, Is.EqualTo(2));
            }

            await WaitUntilAsync(() => subscriptions.IsEmpty);
        }

        [Test]
        public void Server_VerifyMessage_IsRateLimited_And_StartDoesNotDuplicateChangeName()
        {
            using var server = new Server(new CultCache(), ServerSecurityOptions.Development());
            for (var i = 0; i < 5; i++)
            {
                Assert.That(server.CheckAuthRateLimit("10.0.0.99"), Is.True);
            }
            Assert.That(server.CheckAuthRateLimit("10.0.0.99"), Is.False);

            // Repeated Start() calls must not multiply ChangeNameMessage delegates.
            server.Port = 0;
            server.Start();
            server.Start();
            var delegatesField = typeof(Server).GetField("_legacyServerPeerMessageDelegates", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var delegates = (ConcurrentDictionary<Type, Delegate>)delegatesField.GetValue(server)!;
            Assert.That(delegates[typeof(ChangeNameMessage)].GetInvocationList(), Has.Length.EqualTo(1));
        }

        [Test]
        public void RudpCultNetSchemaClient_RejectsUnresolvableHost_WithSocketException()
        {
            using var client = new RudpCultNetSchemaClient();
            Assert.Throws<SocketException>(() => client.Connect("nonexistent.invalid.gamecult.example", 9999));
        }

        [Test]
        public void RudpSession_EnforcesBounds_EvictsStaleFragments_CapsAcceptResends_AndWraps32BitSequences()
        {
            Assert.That(new CultNetRudpSessionOptions().MaxPendingReliablePackets, Is.EqualTo(256));

            var client = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 42,
                InitialSequence = uint.MaxValue - 1
            });
            var server = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 42,
                InitialSequence = 10,
                ResendDelayMs = 10,
                MaxOrderedBufferedFrames = 4,
                MaxOrderedBufferedBytes = 64
            });

            var connect = client.CreateConnect(0);
            var accept = server.AcceptConnect(connect, 0);
            client.Receive(accept, 0);

            // Accept resends are capped at 8 retries.
            var acceptResends = 0;
            for (var t = 10; t <= 200; t += 10)
            {
                acceptResends += server.DueResends(t).Count;
            }
            Assert.That(acceptResends, Is.EqualTo(8));

            // Far-ahead reliable packet (> 1024 ahead) is refused without advancing highest sequence.
            var farRes = server.Receive(new CultNetRudpPacket
            {
                PacketType = CultNetRudpPacketType.Data,
                ConnectionId = 42,
                Sequence = unchecked(accept.Sequence + 5000),
                ChannelId = "schema",
                Reliable = true,
                Ordered = true,
                Payload = new byte[] { 9 }
            }, 1);
            Assert.That(farRes.Delivered, Is.Empty);

            // 32-bit wraparound across uint.MaxValue -> 0 -> 1 -> 2.
            var p1 = client.Send("schema", new byte[] { 1 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 2 });
            var p2 = client.Send("schema", new byte[] { 2 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 2 });
            var p3 = client.Send("schema", new byte[] { 3 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 2 });
            var p4 = client.Send("schema", new byte[] { 4 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 2 });
            Assert.That(p1.Sequence, Is.EqualTo(uint.MaxValue));
            Assert.That(p2.Sequence, Is.EqualTo(0u));
            Assert.That(p3.Sequence, Is.EqualTo(1u));
            Assert.That(p4.Sequence, Is.EqualTo(2u));

            Assert.That(server.Receive(p2, 3).Delivered, Is.Empty);
            Assert.That(server.Receive(p3, 3).Delivered, Is.Empty);
            Assert.That(server.Receive(p4, 3).Delivered, Is.Empty);
            var delivered = server.Receive(p1, 4).Delivered;
            Assert.That(delivered.Select(f => f.Payload[0]).ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));

            // Stranded fragment sets are capped at 64 and evict oldest.
            for (ushort fragId = 1; fragId <= 70; fragId++)
            {
                var fragSeq = client.Send("realtime", new byte[] { 1 }, new CultNetRudpSendOptions { Reliable = false, NowMs = 5 }).Sequence;
                server.Receive(new CultNetRudpPacket
                {
                    PacketType = CultNetRudpPacketType.Data,
                    ConnectionId = 42,
                    Sequence = fragSeq,
                    ChannelId = "realtime",
                    Reliable = false,
                    FragmentId = fragId,
                    FragmentIndex = 0,
                    FragmentCount = 2,
                    Payload = new byte[] { 0xAA }
                }, 5);
            }
            Assert.That(server.PendingFragmentSetCount, Is.EqualTo(64));
            Assert.That(server.FragmentSetsEvicted, Is.EqualTo(6));

            // Ordered hold buffer cap is enforced.
            _ = client.Send("schema", new byte[] { 5 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 6 }); // gap (3)
            for (var i = 0; i < 4; i++)
            {
                var held = client.Send("schema", new byte[] { (byte)(10 + i) }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 6 });
                server.Receive(held, 7);
            }
            var overflow = client.Send("schema", new byte[] { 99 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 6 });
            Assert.Throws<InvalidOperationException>(() => server.Receive(overflow, 7));
        }

        [Test]
        public async Task RudpServer_EnforcesMaxPeersAndTimeout_And_TcpFramedRejectsOversizeBeforeAllocation()
        {
            using var srvSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            srvSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            srvSock.ReceiveTimeout = 20;
            var srvPort = ((IPEndPoint)srvSock.LocalEndPoint!).Port;

            using var rudpServer = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "cs-hardening-rudp",
                Socket = srvSock,
                ConnectionId = 777,
                MaxPeers = 1,
                PeerTimeoutMs = 50
            });
            using var c1 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            using var c2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            c1.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            c2.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            var s1 = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 777, InitialSequence = 1 });
            var s2 = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 777, InitialSequence = 2 });
            c1.SendTo(CultNetRudpPacketCodec.Encode(s1.CreateConnect(0)), new IPEndPoint(IPAddress.Loopback, srvPort));
            rudpServer.TryReceiveOnce(out _);
            Assert.That(rudpServer.Peers, Has.Count.EqualTo(1));

            c2.SendTo(CultNetRudpPacketCodec.Encode(s2.CreateConnect(0)), new IPEndPoint(IPAddress.Loopback, srvPort));
            rudpServer.TryReceiveOnce(out _);
            Assert.That(rudpServer.Peers, Has.Count.EqualTo(1));

            await Task.Delay(80);
            rudpServer.PollResends();
            Assert.That(rudpServer.Peers, Is.Empty);

            // TCP framed rejects > maxPayloadBytes header cleanly before allocating.
            using var ms = new System.IO.MemoryStream();
            var header = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, 0x7FFF_FFFFu);
            ms.Write(header, 0, 4);
            ms.Position = 0;
            var tcp = new TcpFramedTransportConnection(
                ms,
                CultNetTransportProfiles.CreateTcpFramed("test", new TcpFramedTransportProfileOptions { MaxPayloadBytes = 1024 }));
            Assert.ThrowsAsync<InvalidOperationException>(async () => await tcp.ReceiveAsync());
        }

        [Test]
        public void Server_RateLimiter_CapsBannedQueueAndProtectsActiveBansUnderIpFlood()
        {
            using var server = new Server(new CultCache(), ServerSecurityOptions.Development());
            const string bannedIp = "198.51.100.77";
            for (var i = 0; i < 5; i++)
            {
                Assert.That(server.CheckAuthRateLimit(bannedIp), Is.True);
            }
            Assert.That(server.CheckAuthRateLimit(bannedIp), Is.False);

            // Flooding 10,000 more calls must not grow the banned IP's sample queue past 5.
            for (var i = 0; i < 10_000; i++)
            {
                Assert.That(server.CheckAuthRateLimit(bannedIp), Is.False);
            }
            Assert.That(server.GetAuthRateLimitSampleCount(bannedIp), Is.EqualTo(5));

            // 20,000 distinct spoofed IPs must not flush the active ban or exceed 16,384 tracked IPs.
            for (var i = 0; i < 20_000; i++)
            {
                _ = server.CheckAuthRateLimit($"10.{(i >> 16) & 0xFF}.{(i >> 8) & 0xFF}.{i & 0xFF}");
            }
            Assert.That(server.AuthRateLimitBucketCount, Is.LessThanOrEqualTo(16_384));
            Assert.That(server.CheckAuthRateLimit(bannedIp), Is.False);
        }

        [Test]
        public void Server_RateLimiter_AllBannedTable_EvictsOldestEntryAndPrunesByMonotonicClock()
        {
            using var server = new Server(new CultCache(), ServerSecurityOptions.Development());
            for (var i = 0; i < 16_384; i++)
            {
                var ip = $"172.16.{(i >> 8) & 0xFF}.{i & 0xFF}";
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    Assert.That(server.CheckAuthRateLimitAt(ip, 1_000), Is.True);
                }
            }

            Assert.That(server.AuthRateLimitBucketCount, Is.EqualTo(16_384));
            // Saturated table evicts the oldest entry (172.16.0.0) so legitimate new IPs are not globally locked out,
            // while remaining active bans (e.g. 172.16.0.1) remain enforced.
            Assert.That(server.CheckAuthRateLimitAt("203.0.113.99", 1_000), Is.True);
            Assert.That(server.CheckAuthRateLimitAt("172.16.0.1", 1_000), Is.False);
            Assert.That(server.AuthRateLimitBucketCount, Is.EqualTo(16_384));

            // Even if wall clock appears rolled back, advancing monotonic clock beyond 60s prunes expired buckets.
            server.CleanupExpiredSessionsAt(DateTimeOffset.UtcNow.AddDays(-7), 61_001);
            Assert.That(server.AuthRateLimitBucketCount, Is.EqualTo(0));
            Assert.That(server.CheckAuthRateLimitAt("203.0.113.99", 61_001), Is.True);
        }

        [Test]
        public void Server_RateLimiter_RejectedHitsOnBannedIps_DoNotDelayWindowExpiry()
        {
            using var server = new Server(new CultCache(), ServerSecurityOptions.Development());
            for (var i = 0; i < 16_384; i++)
            {
                var ip = $"172.17.{(i >> 8) & 0xFF}.{i & 0xFF}";
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    Assert.That(server.CheckAuthRateLimitAt(ip, 1_000), Is.True);
                }
            }

            // Rejected hits at t=59_000 must not extend LastSeenMs / _lruOrder for already-banned buckets.
            for (var i = 0; i < 16_384; i++)
            {
                var ip = $"172.17.{(i >> 8) & 0xFF}.{i & 0xFF}";
                Assert.That(server.CheckAuthRateLimitAt(ip, 59_000), Is.False);
            }

            // At t=61_001 (past 1_000 + 60_000), a fresh legitimate IP must succeed immediately.
            Assert.That(server.CheckAuthRateLimitAt("203.0.113.99", 61_001), Is.True);
            Assert.That(server.AuthRateLimitBucketCount, Is.EqualTo(1));
        }

        [Test]
        public void Server_DummyArgon2Hash_MatchesRegisterMemoryCost()
        {
            var dummyField = typeof(Server).GetField("DummyArgon2Hash", BindingFlags.Static | BindingFlags.NonPublic)!;
            var dummyHash = (string)dummyField.GetValue(null)!;
            Assert.That(dummyHash, Does.Contain("m=16384,"));
        }

        [Test]
        public async Task CultNetDatabaseServer_SubscribeV0_SnapshotFailure_DoesNotLeakSubscriptionSlot()
        {
            var registry = CultDocumentRegistry.Shared;
            var cache = new CultCache(registry, GameCult.Caching.MessagePack.CultCacheMessagePack.CreateCodec(registry));
            var baseKey = new CultRecordKey("v0-sub-rollback-base");
            var variantKey = new CultRecordKey("v0-sub-rollback-variant");
            await cache.UpsertAsync(
                new CultNetDocumentRegistryVariantTests.VariantWireFixture { Name = "base", Power = 1 },
                new CultRecordHandle<CultNetDocumentRegistryVariantTests.VariantWireFixture>(baseKey));
            await cache.UpsertVariantAsync(variantKey, baseKey, new[]
            {
                cache.Override<CultNetDocumentRegistryVariantTests.VariantWireFixture>(
                    nameof(CultNetDocumentRegistryVariantTests.VariantWireFixture.Name),
                    "variant")
            });

            var database = new CultNetDatabase(cache);
            database.Documents.Register(CultNetDocumentBinding.ForDocument<CultNetDocumentRegistryVariantTests.VariantWireFixture>(registry));
            var security = ServerSecurityOptions.Development();
            var serverLogger = new TestLogger();
            using var server = new Server(cache, security)
            {
                Port = 0,
                AllowUnauthenticatedDatabaseMessages = true,
                Logger = serverLogger
            };
            using var databaseServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
            {
                MaxSubscriptionsPerPeer = 1
            });
            server.Start();

            var subscriptionsField = typeof(CultNetDatabaseServer).GetField("_subscriptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var subscriptions = (ConcurrentDictionary<string, IDisposable>)subscriptionsField.GetValue(databaseServer)!;

            using var raw = StartRawClient(server.Port, server.ConnectionId, out var received);
            // Failing v0 snapshot (variant record throws NotSupportedException in CreateSnapshotResponse) must roll back the subscription slot.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
            {
                MessageId = "bad-v0-sub",
                SubscriptionId = "sub-1",
                IncludeSnapshot = true,
                RecordKeys = new[] { variantKey.Value }
            }));

            await WaitUntilAsync(() => serverLogger.Messages.Any(m => m.Contains("Message processing failed:", StringComparison.Ordinal)));
            Assert.That(subscriptions, Is.Empty);

            // Subsequent valid subscription still fits in MaxSubscriptionsPerPeer=1.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
            {
                MessageId = "good-v0-sub",
                SubscriptionId = "sub-1",
                IncludeSnapshot = false
            }));
            var ok = await NextSchemaMessageAsync<CultNetSnapshotResponseRawMessage>(received);
            Assert.That(ok.MessageId, Is.EqualTo("good-v0-sub"));
            Assert.That(subscriptions.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task CultNetDatabaseServer_SubscribeV1_SnapshotFailure_DoesNotLeakSubscriptionSlot()
        {
            var cache = new CultCache();
            var database = new CultNetDatabase(cache);
            var security = ServerSecurityOptions.Development();
            using var server = new Server(cache, security)
            {
                Port = 0,
                AllowUnauthenticatedDatabaseMessages = true
            };
            using var databaseServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
            {
                MaxSubscriptionsPerPeer = 1
            });
            server.Start();

            using var raw = StartRawClient(server.Port, server.ConnectionId, out var received);
            // Failing selection snapshot (bad cursor) must roll back the subscription slot.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeV1Message
            {
                MessageId = "bad-sub",
                SubscriptionId = "sub-1",
                IncludeSnapshot = true,
                Selection = new CultNetSelection { Cursor = "not-a-valid-cursor" }
            }));
            var cursorErr = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(cursorErr.Error, Is.Not.Empty);

            // Subsequent valid subscription still fits in MaxSubscriptionsPerPeer=1.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeV1Message
            {
                MessageId = "good-sub",
                SubscriptionId = "sub-1",
                IncludeSnapshot = false,
                Selection = new CultNetSelection()
            }));
            var ok = await NextSchemaMessageAsync<CultNetSnapshotResponseRawV1Message>(received);
            Assert.That(ok.MessageId, Is.EqualTo("good-sub"));
        }

        [Test]
        public void RudpSession_RejectsAntipode_CapsDuplicateConnectAccepts_BoundsFragments_AndWrapsWithdrawSend()
        {
            // 1. RFC 1982 antipode rejection (highest = 1, incoming = 0x8000_0001).
            var antiClient = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 501, InitialSequence = 1 });
            var antiServer = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 501, InitialSequence = 10 });
            var antiAccept = antiServer.AcceptConnect(antiClient.CreateConnect(0), 0);
            antiClient.Receive(antiAccept, 0);

            foreach (var ordered in new[] { false, true })
            {
                var res = antiServer.Receive(new CultNetRudpPacket
                {
                    PacketType = CultNetRudpPacketType.Data,
                    ConnectionId = 501,
                    Sequence = 0x8000_0001u,
                    ChannelId = "schema",
                    Reliable = true,
                    Ordered = ordered,
                    Payload = new byte[] { 0x42 }
                }, 1);
                Assert.That(res.Delivered, Is.Empty);
            }
            Assert.That(antiServer.CreateAck().Ack, Is.Not.EqualTo(0x8000_0001u));

            // 2. Duplicate Connect -> Accept capped at MaxAcceptResends (8 resends, 9th returns Ack).
            var dupClient = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 502, InitialSequence = 10 });
            var dupServer = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 502, InitialSequence = 20 });
            var dupConnect = dupClient.CreateConnect(0);
            Assert.That(dupServer.AcceptConnect(dupConnect, 0).PacketType, Is.EqualTo(CultNetRudpPacketType.Accept));
            for (var i = 0; i < 8; i++)
            {
                Assert.That(dupServer.AcceptConnect(dupConnect, i + 1).PacketType, Is.EqualTo(CultNetRudpPacketType.Accept));
            }
            Assert.That(dupServer.AcceptConnect(dupConnect, 10).PacketType, Is.EqualTo(CultNetRudpPacketType.Ack));

            // 3. Fragment count and pending byte bounds (default 4096, plus caller-tightened cap).
            Assert.Throws<InvalidOperationException>(() => antiServer.Receive(new CultNetRudpPacket
            {
                PacketType = CultNetRudpPacketType.Data,
                ConnectionId = 501,
                Sequence = 2,
                ChannelId = "realtime",
                Reliable = false,
                FragmentId = 1,
                FragmentIndex = 0,
                FragmentCount = 4097,
                Payload = new byte[] { 1 }
            }, 2));

            var tightFragBounded = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 504,
                InitialSequence = 1,
                MaxFragmentsPerSet = 256
            });
            tightFragBounded.AcceptConnect(new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 504, InitialSequence = 1 }).CreateConnect(0), 0);
            Assert.Throws<InvalidOperationException>(() => tightFragBounded.Receive(new CultNetRudpPacket
            {
                PacketType = CultNetRudpPacketType.Data,
                ConnectionId = 504,
                Sequence = 2,
                ChannelId = "realtime",
                Reliable = false,
                FragmentId = 1,
                FragmentIndex = 0,
                FragmentCount = 257,
                Payload = new byte[] { 1 }
            }, 1));

            var byteBounded = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 503,
                InitialSequence = 1,
                MaxPendingFragmentBytes = 10
            });
            byteBounded.AcceptConnect(new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 503, InitialSequence = 1 }).CreateConnect(0), 0);
            Assert.Throws<InvalidOperationException>(() => byteBounded.Receive(new CultNetRudpPacket
            {
                PacketType = CultNetRudpPacketType.Data,
                ConnectionId = 503,
                Sequence = 2,
                ChannelId = "realtime",
                FragmentId = 1,
                FragmentIndex = 0,
                FragmentCount = 2,
                Payload = new byte[11]
            }, 1));

            // 4. WithdrawSend wraparound across 0xFFFF_FFFF -> 0 -> 1.
            var wrapSender = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 504,
                InitialSequence = 0xFFFF_FFFEu
            });
            var wrapReceiver = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 504,
                InitialSequence = 1
            });
            var wrapConnect = wrapSender.CreateConnect(0);
            var wrapAccept = wrapReceiver.AcceptConnect(wrapConnect, 0);
            wrapSender.Receive(wrapAccept, 0); // Ack Connect (0xFFFF_FFFE)
            Assert.That(wrapSender.OutstandingReliablePacketCount, Is.EqualTo(0));
            var sent = wrapSender.SendMany("schema", new byte[3], new CultNetRudpSendOptions { Reliable = true, Ordered = true }, maxFragmentBytes: 1);
            Assert.That(sent.Select(p => p.Sequence).ToArray(), Is.EqualTo(new uint[] { 0xFFFF_FFFFu, 0u, 1u }));
            wrapSender.WithdrawSend(0xFFFF_FFFFu);
            Assert.That(wrapSender.OutstandingReliablePacketCount, Is.EqualTo(0));
            Assert.That(wrapSender.NextSequence, Is.EqualTo(0xFFFF_FFFFu));
            var reissued = wrapSender.Send("schema", new byte[] { 7 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true });
            Assert.That(reissued.Sequence, Is.EqualTo(0xFFFF_FFFFu));
        }

        [Test]
        public async Task CultNetLocal_DeniesRemotePlayerDataReads_ByDefault_AcrossSnapshotSelectionSubscribeAndShardLog()
        {
            var cachePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cultnet-playerdata-deny-{Guid.NewGuid():N}.msgpack");
            CultNetHost? host = null;
            try
            {
                host = await CultNetLocal.CreateHostAsync(cachePath, new CultNetHostOptions
                {
                    StartServer = false,
                    ConfigureServer = s => s.Port = 0
                });
                host.Database.Documents
                    .Register(CultNetDocumentBinding.ForDocument<NetworkingTests.NetworkSchemaNote>(host.Cache.Registry));
                await host.Cache.UpsertAsync(new PlayerData
                {
                    PlayerId = Guid.NewGuid(),
                    Email = "secret@example.test",
                    PasswordHash = "argon2-secret-hash",
                    Username = "AliceSecret",
                    SessionVersion = 9
                }, new CultRecordHandle<PlayerData>(new CultRecordKey("player:secret")));
                await host.Database.PutAsync(new CultRecordKey("note:public"), new NetworkingTests.NetworkSchemaNote
                {
                    Schema = "tests.networking_note.v1",
                    Text = "public-note",
                    Revision = 1
                });
                host.Start();

                using var client = new RudpAuthClient(host.Server.Port, ServerSecurityOptions.Development(), host.Server.ConnectionId);
                var loginTcs = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.On<LoginSuccessMessage>(m => loginTcs.TrySetResult(m));
                client.Register("bob@example.test", "bob_peer", "StrongPass123!");
                await loginTcs.Task.WaitAsync(WaitCap);

                var received = new BlockingCollection<ICultNetSchemaMessage>();
                client.OnCultNet<CultNetSnapshotResponseRawMessage>(received.Add);
                client.OnCultNet<CultNetSnapshotResponseRawV1Message>(received.Add);
                client.OnCultNet<CultNetShardCatalogResponseMessage>(received.Add);
                client.OnCultNet<CultNetShardLogResponseMessage>(received.Add);
                client.OnCultNet<CultNetDatabaseChangeRawMessage>(received.Add);

                var playerSchemaId = host.Cache.Registry.GetRequired<PlayerData>().SchemaId;

                // 1. v0 snapshot must not return PlayerData (including Bob's own registered PlayerData or Alice's).
                client.SendCultNet(new CultNetSnapshotRequestMessage { MessageId = "snap-v0" });
                var snapV0 = await NextSchemaMessageAsync<CultNetSnapshotResponseRawMessage>(received);
                Assert.That(snapV0.Documents.All(d => !d.SchemaId.Contains("player_data", StringComparison.Ordinal)), Is.True);
                Assert.That(snapV0.Documents.Any(d => d.RecordKey == "note:public"), Is.True);

                // 2. v1 selection snapshot must filter out PlayerData.
                client.SendCultNet(new CultNetSnapshotRequestV1Message
                {
                    MessageId = "snap-v1",
                    Selection = new CultNetSelection { Schemas = new[] { playerSchemaId } }
                });
                var snapV1 = await NextSchemaMessageAsync<CultNetSnapshotResponseRawV1Message>(received);
                Assert.That(snapV1.Documents ?? Array.Empty<CultNetRawDocumentRecord>(), Is.Empty);

                // 3. Shard log must filter out PlayerData entries.
                client.SendCultNet(new CultNetShardLogRequestMessage
                {
                    MessageId = "log-req",
                    ShardId = host.Database.Shards[0].ShardId
                });
                var logResp = await NextSchemaMessageAsync<CultNetShardLogResponseMessage>(received);
                Assert.That(logResp.Entries.All(e =>
                    e.Put?.Document?.SchemaId != playerSchemaId &&
                    e.Delete?.SchemaId != playerSchemaId), Is.True);

                // 4. Subscribe v0 & v1 must not deliver PlayerData snapshots or live updates.
                client.SendCultNet(new CultNetDatabaseSubscribeMessage
                {
                    MessageId = "sub-v0",
                    SubscriptionId = "sub-v0",
                    SchemaIds = new[] { playerSchemaId },
                    IncludeSnapshot = true
                });
                var subV0Snap = await NextSchemaMessageAsync<CultNetSnapshotResponseRawMessage>(received);
                Assert.That(subV0Snap.Documents, Is.Empty);

                await host.Cache.UpsertAsync(new PlayerData
                {
                    PlayerId = Guid.NewGuid(),
                    Email = "live@example.test",
                    PasswordHash = "live-hash",
                    Username = "LiveUser"
                }, new CultRecordHandle<PlayerData>(new CultRecordKey("player:live")));

                // Trigger a non-PlayerData message to confirm the channel is alive without PlayerData change.
                client.SendCultNet(new CultNetSnapshotRequestMessage
                {
                    MessageId = "probe-after-write",
                    RecordKeys = new[] { "note:public" }
                });
                var probe = await NextSchemaMessageAsync<CultNetSnapshotResponseRawMessage>(received);
                Assert.That(probe.MessageId, Is.EqualTo("probe-after-write"));
                Assert.That(received.ToArray().OfType<CultNetDatabaseChangeRawMessage>(), Is.Empty);
            }
            finally
            {
                host?.Dispose();
                if (System.IO.File.Exists(cachePath)) System.IO.File.Delete(cachePath);
            }
        }

        [Test]
        public async Task CultNetDatabaseServer_CapsUnboundedShardLog_AndSupportsReadAuthority()
        {
            var cache = new CultCache();
            var database = new CultNetDatabase(cache);
            database.Documents.Register(CultNetDocumentBinding.ForDocument<NetworkingTests.NetworkSchemaNote>(cache.Registry));
            for (var i = 0; i < 5; i++)
            {
                await database.PutAsync(new CultRecordKey($"note:{i}"), new NetworkingTests.NetworkSchemaNote
                {
                    Schema = "tests.networking_note.v1",
                    Text = $"n{i}",
                    Revision = i
                });
            }

            using var server = new Server(cache, ServerSecurityOptions.Development());
            using var dbServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
            {
                MaxShardLogEntriesPerResponse = 3,
                RemoteReadAuthority = new DenyNote2ReadAuthority()
            });

            var log = dbServer.CreateShardLogResponse(new CultNetShardLogRequestMessage
            {
                MessageId = "bounded-log",
                ShardId = database.Shards[0].ShardId,
                Limit = null
            });
            Assert.That(log.Entries, Has.Length.EqualTo(3));
            Assert.That(log.Entries.Select(e => e.Put!.Document.RecordKey), Is.EqualTo(new[] { "note:0", "note:1", "note:3" }));
        }

        [Test]
        public async Task CultNetDatabaseSubscriptionServer_AuthorizesBeforeValidation_EnforcesMaxSubscriptions_AndDeniesPlayerData()
        {
            var cache = new CultCache();
            var database = new CultNetDatabase(cache);
            await database.PutAsync(new CultRecordKey("player:sub-secret"), new PlayerData
            {
                PlayerId = Guid.NewGuid(),
                Email = "sub@example.test",
                PasswordHash = "hash",
                Username = "SubSecret"
            });

            var security = ServerSecurityOptions.Development();
            using var wire = new Server(cache, security) { Port = 0, AllowUnauthenticatedDatabaseMessages = true };
            using var subServer = new CultNetDatabaseSubscriptionServer(
                wire,
                database,
                authorizeRequest: (req, _) => req.ConsumerRuntimeId != "blocked-peer",
                maxSubscriptionsPerPeer: 1);
            wire.Start();

            using var raw = StartRawClient(wire.Port, wire.ConnectionId, out var received);
            // Unauthorized peer sending an invalid selection must receive unauthorized error, NOT selection_invalid schema probe details.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeV1Message
            {
                MessageId = "probe-unauth",
                SubscriptionId = "s-unauth",
                ConsumerRuntimeId = "blocked-peer",
                Selection = new CultNetSelection { Schemas = new[] { "nonexistent.schema.v99" } }
            }));
            var unauthErr = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(unauthErr.Error, Does.Contain("not authorized"));
            Assert.That(unauthErr.Code, Is.Not.EqualTo("selection_invalid"));

            // Authorized peer receives empty PlayerData snapshot by default.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeV1Message
            {
                MessageId = "ok-sub-1",
                SubscriptionId = "s-1",
                ConsumerRuntimeId = "allowed-peer",
                IncludeSnapshot = true,
                Selection = new CultNetSelection()
            }));
            var snap = await NextSchemaMessageAsync<CultNetSnapshotResponseRawV1Message>(received);
            Assert.That(snap.Matched, Is.EqualTo(0u));

            // Second distinct subscription exceeds maxSubscriptionsPerPeer=1.
            raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeV1Message
            {
                MessageId = "over-cap",
                SubscriptionId = "s-2",
                ConsumerRuntimeId = "allowed-peer",
                IncludeSnapshot = false,
                Selection = new CultNetSelection()
            }));
            var capErr = await NextSchemaMessageAsync<CultNetErrorMessage>(received);
            Assert.That(capErr.Error, Does.Contain("subscription limit"));
        }

        [Test]
        public async Task Server_SessionVersionSupersession_RevokesConnectedPeerImmediately_AndPreventsStaleRefresh()
        {
            var cache = new CultCache();
            var security = new ServerSecurityOptions("supersede-conn", "supersede-sign");
            using var server = new Server(cache, security) { Port = 0 };
            server.Start();

            using var client1 = new RudpAuthClient(server.Port, security, server.ConnectionId);
            using var client2 = new RudpAuthClient(server.Port, security, server.ConnectionId);
            var c1Login = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var c2Login = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            client1.On<LoginSuccessMessage>(m => c1Login.TrySetResult(m));
            client2.On<LoginSuccessMessage>(m => c2Login.TrySetResult(m));

            client1.Register("alice@example.test", "alice_sup", "StrongPass123!");
            await c1Login.Task.WaitAsync(WaitCap);

            // Second login supersedes session version from 1 -> 2.
            client2.Login("alice@example.test", "StrongPass123!");
            await c2Login.Task.WaitAsync(WaitCap);

            // Already-connected client1 is now unverified when sending authenticated messages.
            client1.SendLegacy(new ChangeNameMessage { Name = "alice_hijack" });
            Assert.That(await client1.NextErrorAsync(), Is.EqualTo("User Not Verified"));
            Assert.That(cache.GetByIndex<PlayerData>("Email", "alice@example.test")!.SessionVersion, Is.EqualTo(2));
        }

        [Test]
        public void Server_RateLimiter_AggregatesIpv6ToSlash64_AndUnwrapsIpv4MappedIpv6()
        {
            using var server = new Server(new CultCache(), ServerSecurityOptions.Development());
            for (var i = 0; i < 5; i++)
            {
                Assert.That(server.CheckAuthRateLimitAt($"2001:db8:1234:5678::{i + 1:x}", 1_000), Is.True);
            }

            // 6th distinct host in the same /64 shares the bucket and is throttled.
            Assert.That(server.CheckAuthRateLimitAt("2001:db8:1234:5678:ffff::9999", 1_000), Is.False);
            Assert.That(server.AuthRateLimitBucketCount, Is.EqualTo(1));

            // IPv4-mapped IPv6 shares the IPv4 bucket.
            for (var i = 0; i < 5; i++)
            {
                Assert.That(server.CheckAuthRateLimitAt("198.51.100.10", 1_000), Is.True);
            }
            Assert.That(server.CheckAuthRateLimitAt("::ffff:198.51.100.10", 1_000), Is.False);
            Assert.That(server.AuthRateLimitBucketCount, Is.EqualTo(2));
        }

        [Test]
        public async Task Server_TryAdmitReceiveUser_MismatchedPeerDoesNotEvictLiveUser()
        {
            var sec = ServerSecurityOptions.Development();
            using var serverA = new Server(new CultCache(), sec) { Port = 0 };
            using var serverB = new Server(new CultCache(), sec) { Port = 0 };
            serverA.Start();
            serverB.Start();

            var usersField = typeof(Server).GetField("_users", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var usersA = (ConcurrentDictionary<long, User>)usersField.GetValue(serverA)!;
            var usersB = (ConcurrentDictionary<long, User>)usersField.GetValue(serverB)!;

            using var clientA = StartRawClient(serverA.Port, serverA.ConnectionId, out _);
            using var clientB = StartRawClient(serverB.Port, serverB.ConnectionId, out _);
            clientA.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetHelloMessage { RuntimeId = "a" }));
            clientB.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetHelloMessage { RuntimeId = "b" }));
            await WaitUntilAsync(() => usersA.Count == 1 && usersB.Count == 1);
            var peerA = usersA.Values.Single().Peer;
            var userB = usersB.Values.Single();
            var peerIdField = typeof(CultNetRudpSocketServerPeer).GetField("<PeerId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
            peerIdField.SetValue(peerA, userB.Peer.PeerId);
            Assert.That(peerA.PeerId, Is.EqualTo(userB.Peer.PeerId));

            // Delayed receive for a mismatched peer instance with the same PeerId must fail without evicting userB.
            Assert.That(serverB.TryAdmitReceiveUser(peerA), Is.Null);
            Assert.That(usersB.TryGetValue(userB.Peer.PeerId, out var stillLive), Is.True);
            Assert.That(stillLive, Is.SameAs(userB));
            Assert.That(serverB.TryAdmitReceiveUser(userB.Peer), Is.SameAs(userB));

            // Same peer once marked disconnected IS evicted atomically.
            userB.Disconnected = true;
            Assert.That(serverB.TryAdmitReceiveUser(userB.Peer), Is.Null);
            Assert.That(usersB.ContainsKey(userB.Peer.PeerId), Is.False);
        }

        [Test]
        public void Secret_TryValidateSessionToken_RejectsNonBase64Url_NonAsciiDigits_AndOverflowExpiry()
        {
            var sec = ServerSecurityOptions.Development();
            var userId = Guid.NewGuid();
            var validExpiry = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();

            // Overflowing Unix seconds (beyond DateTimeOffset.MaxValue) signed with valid key must return false, not throw.
            static string SignRaw(string payload, ServerSecurityOptions options)
            {
                using var hmac = new System.Security.Cryptography.HMACSHA256(options.GetSessionSigningKey());
                var payloadBytes = System.Text.Encoding.UTF8.GetBytes(payload);
                var sig = hmac.ComputeHash(payloadBytes);
                static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return $"{B64Url(payloadBytes)}.{B64Url(sig)}";
            }

            var overflowToken = SignRaw($"{userId:N}|999999999999999999|1", sec);
            Assert.That(Secret.TryValidateSessionToken(overflowToken, sec, out _, out _, out _), Is.False);

            var signedPlusVersion = SignRaw($"{userId:N}|{validExpiry}|+1", sec);
            Assert.That(Secret.TryValidateSessionToken(signedPlusVersion, sec, out _, out _, out _), Is.False);

            var whitespaceVersion = SignRaw($"{userId:N}|{validExpiry}| 1 ", sec);
            Assert.That(Secret.TryValidateSessionToken(whitespaceVersion, sec, out _, out _, out _), Is.False);

            // Standard base64 characters (+ / =) must be rejected in token segments.
            var valid = Secret.CreateSessionToken(userId, DateTimeOffset.UtcNow.AddMinutes(10), 1, sec);
            var parts = valid.Split('.');
            Assert.That(Secret.TryValidateSessionToken(parts[0] + "==." + parts[1], sec, out _, out _, out _), Is.False);
            Assert.That(Secret.TryValidateSessionToken(valid, sec, out var parsedId, out _, out var parsedVersion), Is.True);
            Assert.That(parsedId, Is.EqualTo(userId));
            Assert.That(parsedVersion, Is.EqualTo(1));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                Secret.CreateSessionToken(userId, DateTimeOffset.UtcNow.AddMinutes(10), -1, sec));
        }

        [Test]
        public async Task CultNetDatabaseSubscriptionServer_HopSnapshot_FiltersUnauthorizedEdges()
        {
            var cache = new CultCache();
            var registry = new CultNetDocumentRegistry(cache.Registry)
                .Register(CultNetDocumentBinding.ForDocument<CultNetSelectionPageTests.PageFixtureLeaf>(cache.Registry))
                .Register(CultNetDocumentBinding.ForDocument<CultNetSelectionPageTests.PageFixtureCiter>(cache.Registry));
            var database = new CultNetDatabase(cache, new CultNetDatabaseOptions { DocumentRegistry = registry });

            await database.PutAsync(new CultRecordKey("leaf:public"), new CultNetSelectionPageTests.PageFixtureLeaf
            {
                Name = "public",
                Kind = "weapon"
            });
            await database.PutAsync(new CultRecordKey("citer:public"), new CultNetSelectionPageTests.PageFixtureCiter
            {
                Name = "citer-public",
                Components = new System.Collections.Generic.Dictionary<CultRecordRef<CultNetSelectionPageTests.PageFixtureLeaf>, float>
                {
                    [new CultRecordRef<CultNetSelectionPageTests.PageFixtureLeaf>(new CultRecordKey("leaf:public"))] = 1.0f
                }
            });
            await database.PutAsync(new CultRecordKey("citer:secret"), new CultNetSelectionPageTests.PageFixtureCiter
            {
                Name = "citer-secret",
                Components = new System.Collections.Generic.Dictionary<CultRecordRef<CultNetSelectionPageTests.PageFixtureLeaf>, float>
                {
                    [new CultRecordRef<CultNetSelectionPageTests.PageFixtureLeaf>(new CultRecordKey("leaf:public"))] = 2.0f
                }
            });

            using var server = new RudpCultNetSchemaServer(new RudpCultNetSchemaServerOptions
            {
                RuntimeId = "hop-auth-server",
                Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            });
            ((Socket)typeof(RudpCultNetSchemaServer).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server)!)
                .Bind(new IPEndPoint(IPAddress.Loopback, 0));

            using var subServer = new CultNetDatabaseSubscriptionServer(
                server,
                database,
                authorizeRequest: (_, _) => true,
                authorizeRecord: (_, _, recordKey, _) => !string.Equals(recordKey, "citer:secret", StringComparison.Ordinal));

            using var cts = new CancellationTokenSource();
            var serverThread = new Thread(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    _ = server.PollOnceAsync().GetAwaiter().GetResult();
                    Thread.Sleep(1);
                }
            }) { IsBackground = true };
            serverThread.Start();
            try
            {
                using var client = CultNetSchemaClients.CreateRudp("hop-auth-client");
                var tcs = new TaskCompletionSource<CultNetSnapshotResponseRawV1Message>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnCultNet<CultNetSnapshotResponseRawV1Message>(m => tcs.TrySetResult(m));
                client.Connect("127.0.0.1", server.LocalEndPoint.Port);
                await WaitUntilAsync(() => client.Connected);

                client.SendCultNet(new CultNetDatabaseSubscribeV1Message
                {
                    MessageId = "sub-hop",
                    SubscriptionId = "sub-hop",
                    IncludeSnapshot = true,
                    Selection = new CultNetSelection
                    {
                        Schemas = new[] { "selection.page-fixture.leaf" },
                        Cited = new CultNetIncoming { Role = "Components", Exists = true },
                        Projection = CultNetSelectionProjections.Document
                    }
                });

                var snap = await tcs.Task.WaitAsync(WaitCap);
                Assert.That(snap.Documents, Is.Not.Null.And.Length.EqualTo(1));
                Assert.That(snap.Edges, Is.Not.Null.And.Length.EqualTo(1));
                Assert.That(snap.Edges![0].From.RecordKey, Is.EqualTo("citer:public"));
            }
            finally
            {
                cts.Cancel();
                serverThread.Join();
            }
        }

        [Test]
        public async Task CultNetDatabaseServer_ShardLog_AuthorizesBeforeRevealingShardMetadata_AndIsolatesThrowingSubscriber()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cultnet-log-atomic-{Guid.NewGuid():N}");
            try
            {
                var store = new CultNetFileShardMutationLogStore(dir);
                var cache = new CultCache();
                var database = new CultNetDatabase(cache, new CultNetDatabaseOptions { MutationLogStore = store });
                database.Documents.Register(CultNetDocumentBinding.ForDocument<NetworkingTests.NetworkSchemaNote>(cache.Registry));
                await database.PutAsync(new CultRecordKey("note:1"), new NetworkingTests.NetworkSchemaNote
                {
                    Schema = "tests.networking_note.v1",
                    Text = "one",
                    Revision = 1
                });
                await database.PutAsync(new CultRecordKey("note:2"), new NetworkingTests.NetworkSchemaNote
                {
                    Schema = "tests.networking_note.v1",
                    Text = "two",
                    Revision = 2
                });
                store.CompactThrough(database.Shards[0].ShardId, 1);

                using var server = new Server(cache, ServerSecurityOptions.Development()) { Port = 0 };
                using var dbServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
                {
                    RemoteReadAuthority = new DenyAllReadAuthority()
                });

                var method = typeof(CultNetDatabaseServer).GetMethod(
                    "CreateShardLogResponse",
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(CultNetShardLogRequestMessage), typeof(ICultNetSchemaServerPeer) },
                    null)!;

                var shardId = database.Shards[0].ShardId;
                var unknownResp = (CultNetShardLogResponseMessage)method.Invoke(dbServer, new object?[]
                {
                    new CultNetShardLogRequestMessage { MessageId = "u", ShardId = "no-such-shard" },
                    null
                })!;
                var staleResp = (CultNetShardLogResponseMessage)method.Invoke(dbServer, new object?[]
                {
                    new CultNetShardLogRequestMessage { MessageId = "s", ShardId = shardId, ShardEpoch = database.Shards[0].Epoch + 99 },
                    null
                })!;
                var compactedResp = (CultNetShardLogResponseMessage)method.Invoke(dbServer, new object?[]
                {
                    new CultNetShardLogRequestMessage { MessageId = "c", ShardId = shardId, AfterSequence = 0 },
                    null
                })!;

                foreach (var resp in new[] { unknownResp, staleResp, compactedResp })
                {
                    Assert.That(resp.ResyncRequired, Is.False);
                    Assert.That(resp.Reason, Is.Null);
                    Assert.That(resp.CompactedThrough, Is.Null);
                    Assert.That(resp.ShardEpoch, Is.EqualTo(0));
                    Assert.That(resp.Entries, Is.Empty);
                }

                // Atomic shard mutation log store round-trips without leaving .tmp files.
                Assert.That(store.GetCompactedThrough(shardId), Is.EqualTo(1));
                Assert.That(store.Read(shardId), Has.Count.EqualTo(1));
                Assert.That(System.IO.Directory.GetFiles(dir, "*.tmp"), Is.Empty);

                // Throwing subscriber in WatchCommits must not abort commit delivery to remaining subscribers.
                using var broadcastServer = new Server(cache, ServerSecurityOptions.Development())
                {
                    Port = 0,
                    AllowUnauthenticatedDatabaseMessages = true
                };
                using var broadcastDbServer = new CultNetDatabaseServer(broadcastServer, database);
                broadcastServer.Start();
                using var rawA = StartRawClient(broadcastServer.Port, broadcastServer.ConnectionId, out _);
                using var rawB = StartRawClient(broadcastServer.Port, broadcastServer.ConnectionId, out var receivedB);
                var subscriptionsField = typeof(CultNetDatabaseServer).GetField("_subscriptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var subscriptions = (ConcurrentDictionary<string, IDisposable>)subscriptionsField.GetValue(broadcastDbServer)!;

                rawA.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
                {
                    MessageId = "sub-a",
                    SubscriptionId = "sub-a",
                    IncludeSnapshot = false
                }));
                rawB.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetDatabaseSubscribeMessage
                {
                    MessageId = "sub-b",
                    SubscriptionId = "sub-b",
                    IncludeSnapshot = false
                }));
                await WaitUntilAsync(() => subscriptions.Count == 2);

                var usersField = typeof(Server).GetField("_users", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var users = (ConcurrentDictionary<long, User>)usersField.GetValue(broadcastServer)!;
                var serverUserA = users.Values.Single(u => ((IPEndPoint)u.Peer.RemoteEndPoint).Port == rawA.LocalPort);
                var connectedField = typeof(CultNetRudpSession).GetField("_connected", BindingFlags.Instance | BindingFlags.NonPublic)!;
                connectedField.SetValue(serverUserA.Peer.Session, false);

                await database.PutAsync(new CultRecordKey("note:broadcast"), new NetworkingTests.NetworkSchemaNote
                {
                    Schema = "tests.networking_note.v1",
                    Text = "broadcast-ok",
                    Revision = 3
                });

                CultNetDatabaseChangeRawMessage? changeB = null;
                await WaitUntilAsync(() =>
                {
                    while (receivedB.TryTake(out var msg))
                    {
                        if (msg is CultNetDatabaseChangeRawMessage change && change.Document?.RecordKey == "note:broadcast")
                        {
                            changeB = change;
                            return true;
                        }
                    }
                    return false;
                });
                Assert.That(changeB, Is.Not.Null);
            }
            finally
            {
                if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true);
            }
        }

        [Test]
        public void RudpSession_Accepts4MiBOrderedHoldBehindDrop_AndRejectsFragmentFlagMismatch()
        {
            var sender = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 404, InitialSequence = 1 });
            var receiver = new CultNetRudpSession(new CultNetRudpSessionOptions { ConnectionId = 404, InitialSequence = 10 });
            var accept = receiver.AcceptConnect(sender.CreateConnect(0), 0);
            sender.Receive(accept, 0);

            // Drop sequence 2, then hold ~3.5 MiB ordered behind the gap (must succeed without EndRefused!).
            var gap = sender.Send("schema", new byte[] { 1 }, new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 1 });
            var chunk = new byte[512 * 1024];
            for (var i = 0; i < 7; i++)
            {
                var packets = sender.SendMany(
                    "schema",
                    chunk,
                    new CultNetRudpSendOptions { Reliable = true, Ordered = true, NowMs = 1 },
                    maxFragmentBytes: 256 * 1024);
                foreach (var pkt in packets)
                {
                    var res = receiver.Receive(pkt, 2);
                    Assert.That(res.Delivered, Is.Empty);
                }
            }
            var released = receiver.Receive(gap, 3);
            Assert.That(released.Delivered, Has.Count.EqualTo(8));

            // Fragment metadata mismatch on Reliable/Sequenced must throw.
            receiver.Receive(new CultNetRudpPacket
            {
                PacketType = CultNetRudpPacketType.Data,
                ConnectionId = 404,
                Sequence = 100,
                ChannelId = "schema",
                Reliable = true,
                Ordered = true,
                Sequenced = false,
                FragmentId = 99,
                FragmentIndex = 0,
                FragmentCount = 2,
                Payload = new byte[] { 1 }
            }, 4);
            Assert.Throws<InvalidOperationException>(() => receiver.Receive(new CultNetRudpPacket
            {
                PacketType = CultNetRudpPacketType.Data,
                ConnectionId = 404,
                Sequence = 0,
                ChannelId = "schema",
                Reliable = false,
                Ordered = true,
                Sequenced = false,
                FragmentId = 99,
                FragmentIndex = 1,
                FragmentCount = 2,
                Payload = new byte[] { 2 }
            }, 5));
        }

        [Test]
        public async Task Server_TokenRefreshTracksTokenExpiry_IssuesSingleRefreshWithoutSuperseding()
        {
            var sec = ServerSecurityOptions.Development();
            var cache = new CultCache();
            using var server = new Server(cache, sec) { Port = 0 };
            server.Start();

            using var client = new RudpAuthClient(server.Port, sec, server.ConnectionId);
            var loginTcs = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var refreshedTcs = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loginCount = 0;
            client.On<LoginSuccessMessage>(m =>
            {
                if (Interlocked.Increment(ref loginCount) == 1) loginTcs.TrySetResult(m);
                else refreshedTcs.TrySetResult(m);
            });

            client.Register("refresh@example.test", "refresh_user", "StrongPass123!");
            await loginTcs.Task.WaitAsync(WaitCap);
            Assert.That(client.Verified, Is.True);

            // Force TokenExpiresAt near expiry even while SessionExpiresAt is far in the future (sliding idle window).
            var usersField = typeof(Server).GetField("_users", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var users = (ConcurrentDictionary<long, User>)usersField.GetValue(server)!;
            var serverUser = users.Values.Single();
            var initialVersion = serverUser.SessionVersion;
            serverUser.SessionExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30);
            serverUser.TokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30);

            var refreshMethod = typeof(Server).GetMethod("RefreshSessionIfNeededAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
                (Task)refreshMethod.Invoke(server, new object[] { serverUser.Peer, serverUser })!));
            Assert.That(serverUser.SessionVersion, Is.EqualTo(initialVersion + 1));

            var refreshed = await refreshedTcs.Task.WaitAsync(WaitCap);
            var refreshedToken = Secret.DecryptString(refreshed.Session, refreshed.Nonce, sec);
            Assert.That(Secret.TryValidateSessionToken(refreshedToken, sec, out _, out _, out var refreshedVersion), Is.True);
            Assert.That(refreshedVersion, Is.EqualTo(initialVersion + 1));
            await Task.Delay(50);
            Assert.That(client.Errors.ToArray(), Does.Not.Contain("Session Superseded"));
            Assert.That(client.Verified, Is.True);
        }

        [Test]
        public async Task Server_OnCultNetServerPeerHandler_AndPeerDisconnected_PreserveAuthenticatedIdentity()
        {
            var cache = new CultCache();
            var security = new ServerSecurityOptions("test-conn-key-auth", "test-sign-secret-auth");
            using var server = new Server(cache, security) { Port = 0 };
            var observedAuth = new TaskCompletionSource<(bool IsAuth, Guid PlayerId, string? Username)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observedDisconnect = new TaskCompletionSource<(bool IsAuth, Guid PlayerId, string? Username)>(TaskCreationOptions.RunContinuationsAsynchronously);

            server.OnCultNet<CultNetHelloMessage>((hello, peer) =>
            {
                if (hello.RuntimeId == "auth-probe")
                {
                    observedAuth.TrySetResult((peer.IsAuthenticated, peer.AuthenticatedPlayerId, peer.AuthenticatedUsername));
                }
                return Task.CompletedTask;
            });
            server.PeerDisconnected += peer =>
            {
                if (peer is CultNetServerPeer serverPeer && serverPeer.IsAuthenticated)
                {
                    observedDisconnect.TrySetResult((serverPeer.IsAuthenticated, serverPeer.AuthenticatedPlayerId, serverPeer.AuthenticatedUsername));
                }
            };
            server.Start();

            using var client = new RudpAuthClient(server.Port, security, server.ConnectionId);
            var loggedIn = new TaskCompletionSource<LoginSuccessMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.On<LoginSuccessMessage>(msg => loggedIn.TrySetResult(msg));

            client.Register("auth-peer@example.test", "auth_peer", "StrongPassword123!");
            await loggedIn.Task.WaitAsync(WaitCap);
            var expectedPlayer = cache.GetByName<PlayerData>("auth_peer")!;

            client.SendCultNet(new CultNetHelloMessage
            {
                RuntimeId = "auth-probe",
                RuntimeKind = "csharp"
            });

            var auth = await observedAuth.Task.WaitAsync(WaitCap);
            Assert.That(auth.IsAuth, Is.True);
            Assert.That(auth.PlayerId, Is.EqualTo(expectedPlayer.PlayerId));
            Assert.That(auth.Username, Is.EqualTo("auth_peer"));

            client.Disconnect();
            var disc = await observedDisconnect.Task.WaitAsync(WaitCap);
            Assert.That(disc.IsAuth, Is.True);
            Assert.That(disc.PlayerId, Is.EqualTo(expectedPlayer.PlayerId));
            Assert.That(disc.Username, Is.EqualTo("auth_peer"));
        }

        [Test]
        public async Task CultNetDatabase_CanonicalizesPutSchemaIdInMutationLog_AndRejectsMismatchedShardId()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cultnet-acl-log-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cache = new CultCache();
                var playerSchemaId = cache.Registry.GetRequired<PlayerData>().SchemaId;
                var noteSchemaId = cache.Registry.GetRequired<NetworkingTests.NetworkSchemaNote>().SchemaId;
                var logStore = new CultNetFileShardMutationLogStore(dir);
                var database = new CultNetDatabase(cache, new CultNetDatabaseOptions
                {
                    MutationLogStore = logStore,
                    Shards =
                    [
                        new CultNetShardDescriptor("shard-players", "primary", epoch: 1, isPrimary: true, schemaIds: [playerSchemaId]),
                        new CultNetShardDescriptor("shard-notes", "primary", epoch: 1, isPrimary: true, schemaIds: [noteSchemaId])
                    ]
                });
                using var server = new Server(cache, ServerSecurityOptions.Development());
                using var dbServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
                {
                    AllowRemotePlayerDataReads = false,
                    RemoteReadAuthority = new DenyNoteSchemaReadAuthority(noteSchemaId),
                    RemoteWriteAuthority = new ShardNotesOnlyWriteAuthority()
                });

                var player = new PlayerData
                {
                    PlayerId = Guid.NewGuid(),
                    Email = "secret@example.test",
                    PasswordHash = "argon2-secret-hash",
                    Username = "secret_player"
                };
                var spoofedPlayerPut = database.Documents.CreateRawDocumentPutMessage(
                    "spoof-player-put",
                    new CultRecordHandle<PlayerData>(new CultRecordKey("player:secret")),
                    player);
                spoofedPlayerPut.ShardId = "shard-players";
                spoofedPlayerPut.ShardEpoch = 1;
                spoofedPlayerPut.Document.SchemaId = "gamecult.player_data.v999";

                await database.ApplyPutAsync(spoofedPlayerPut);

                var note = new NetworkingTests.NetworkSchemaNote
                {
                    Schema = "tests.networking_note.v1",
                    Text = "classified-note"
                };
                var spoofedNotePut = database.Documents.CreateRawDocumentPutMessage(
                    "spoof-note-put",
                    new CultRecordHandle<NetworkingTests.NetworkSchemaNote>(new CultRecordKey("note:secret")),
                    note);
                spoofedNotePut.ShardId = "shard-notes";
                spoofedNotePut.ShardEpoch = 1;
                spoofedNotePut.Document.SchemaId = "public.innocent.alias.v1";

                await database.ApplyPutAsync(spoofedNotePut);

                // Mutation logs must store canonical resolved schemaIds, never the spoofed wire SchemaId.
                var playerLogs = database.GetMutationLogMessages("shard-players");
                Assert.That(playerLogs, Has.Count.EqualTo(1));
                Assert.That(playerLogs[0].Put!.Document.SchemaId, Is.EqualTo(playerSchemaId));

                var noteLogs = database.GetMutationLogMessages("shard-notes");
                Assert.That(noteLogs, Has.Count.EqualTo(1));
                Assert.That(noteLogs[0].Put!.Document.SchemaId, Is.EqualTo(noteSchemaId));

                // Consequently RemoteReadAuthority denying noteSchemaId (while permitting the spoofed alias)
                // still blocks shard-log reads of the entry.
                var noteLogResponse = dbServer.CreateShardLogResponse(new CultNetShardLogRequestMessage
                {
                    MessageId = "read-note-log",
                    ShardId = "shard-notes",
                    AfterSequence = 0
                });
                Assert.That(noteLogResponse.Entries, Is.Empty);

                // Mismatched message.ShardId ("shard-notes" for a PlayerData record owned by "shard-players") must be rejected!
                var crossShardPut = database.Documents.CreateRawDocumentPutMessage(
                    "cross-shard-put",
                    new CultRecordHandle<PlayerData>(new CultRecordKey("player:cross")),
                    player);
                crossShardPut.ShardId = "shard-notes";
                crossShardPut.ShardEpoch = 1;

                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var putHandler = (Func<CultNetDocumentPutRawMessage, ICultNetSchemaServerPeer, Task>)typeof(CultNetDatabaseServer).GetField("_putHandler", flags)!.GetValue(dbServer)!;
                var fakePeer = (CultNetServerPeer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CultNetServerPeer));
                var failure = Assert.CatchAsync(async () => await putHandler(crossShardPut, fakePeer))!;
                Assert.That(failure.ToString(), Does.Contain("CultNetServerPeer.SendCultNet"));
                Assert.That(cache.Get<PlayerData>(new CultRecordKey("player:cross")), Is.Null);
            }
            finally
            {
                if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true);
            }
        }

        private sealed class DenyNoteSchemaReadAuthority : ICultNetDatabaseReadAuthority
        {
            private readonly string _deniedSchemaId;
            public DenyNoteSchemaReadAuthority(string deniedSchemaId) => _deniedSchemaId = deniedSchemaId;
            public bool CanRead(CultNetDatabaseReadRequest request) =>
                !string.Equals(request.SchemaId, _deniedSchemaId, StringComparison.Ordinal);
        }

        private sealed class ShardNotesOnlyWriteAuthority : ICultNetRemoteWriteAuthority
        {
            public CultNetRemoteWriteDecision Decide(CultNetRemoteWriteRequest request) =>
                string.Equals(request.ShardId, "shard-notes", StringComparison.Ordinal)
                    ? CultNetRemoteWriteDecision.Grant()
                    : CultNetRemoteWriteDecision.Refuse("wrong shard");
        }

        private sealed class DenyAllReadAuthority : ICultNetDatabaseReadAuthority
        {
            public bool CanRead(CultNetDatabaseReadRequest request) => false;
        }

        private sealed class DenyNote2ReadAuthority : ICultNetDatabaseReadAuthority
        {
            public bool CanRead(CultNetDatabaseReadRequest request) =>
                !string.Equals(request.RecordKey.Value, "note:2", StringComparison.Ordinal);
        }

        private sealed class RawRudpClient : IDisposable
        {
            private readonly Socket _socket;
            private readonly CultNetRudpSocketTransportConnection _transport;
            private readonly CancellationTokenSource _cts = new();
            private readonly Thread _pumpThread;

            public int LocalPort => ((IPEndPoint)_socket.LocalEndPoint!).Port;

            public RawRudpClient(
                int port,
                uint connectionId,
                Action<CultNetTransportFrame> onFrame)
            {
                _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _socket.ReceiveTimeout = 20;
                _transport = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
                {
                    RuntimeId = "security-raw-rudp",
                    Mode = CultNetRudpSocketMode.Client,
                    Socket = _socket,
                    RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                    ConnectionId = connectionId,
                    TransportId = "schema-rudp",
                    MaxFragmentBytes = 1024,
                    ResendDelayMs = 25
                });
                if (!_transport.ConnectAndWait("security-raw-rudp", WaitCap))
                    Assert.Fail("raw client did not connect");

                _pumpThread = new Thread(() =>
                {
                    try
                    {
                        while (!_cts.IsCancellationRequested)
                        {
                            var consumed = 0;
                            while (consumed < 64 && _transport.TryReceiveOnce(out var frame))
                            {
                                consumed++;
                                if (frame != null && string.Equals(frame.ChannelId, "schema", StringComparison.Ordinal))
                                    onFrame(frame);
                            }
                            _transport.PollResends();
                            if (_transport.DisconnectReason != null) break;
                            if (consumed == 0) Thread.Sleep(1);
                        }
                    }
                    catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { }
                    catch (SocketException) when (_cts.IsCancellationRequested) { }
                }) { IsBackground = true };
                _pumpThread.Start();
            }

            public void SendSchema(byte[] payload) => _transport.SendSchema(payload);

            public void Disconnect()
            {
                if (_transport.Connected)
                {
                    try { _transport.Disconnect(); }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                Disconnect();
                _transport.Dispose();
                if (_pumpThread != Thread.CurrentThread) _pumpThread.Join(TimeSpan.FromMilliseconds(250));
                _cts.Dispose();
            }
        }

        private sealed class RudpAuthClient : IDisposable
        {
            private readonly ServerSecurityOptions _security;
            private readonly RawRudpClient _raw;
            private readonly ConcurrentDictionary<Type, Delegate> _legacyHandlers = new();
            private readonly ConcurrentDictionary<Type, Delegate> _schemaHandlers = new();
            public readonly ConcurrentQueue<string> Errors = new();
            public string? SessionToken { get; private set; }
            public bool Verified => !string.IsNullOrEmpty(SessionToken);

            public RudpAuthClient(int port, ServerSecurityOptions security, uint connectionId)
            {
                _security = security;
                _raw = new RawRudpClient(port, connectionId, frame =>
                {
                    var classified = CultNetFrameClassifier.Decode(frame.Payload);
                    if (string.Equals(classified.ChannelId, "schema", StringComparison.Ordinal))
                    {
                        var schema = CultNetFrameClassifier.DecodeSchema(classified);
                        if (_schemaHandlers.TryGetValue(schema.GetType(), out var del))
                            del.DynamicInvoke(schema);
                    }
                    else if (string.Equals(classified.ChannelId, "legacy", StringComparison.Ordinal))
                    {
                        var legacy = CultNetFrameClassifier.DecodeLegacy(classified);
                        if (legacy is LoginSuccessMessage login)
                        {
                            var token = Secret.DecryptString(login.Session, login.Nonce, _security);
                            SessionToken = string.IsNullOrEmpty(token) ? null : token;
                        }
                        else if (legacy is ErrorMessage err)
                        {
                            if (err.Error is "Session Invalid" or "Session Expired" or "Session Superseded" or "Session Not Found" or "User Not Verified")
                                SessionToken = null;
                            Errors.Enqueue(err.Error);
                        }
                        if (_legacyHandlers.TryGetValue(legacy.GetType(), out var del))
                            del.DynamicInvoke(legacy);
                    }
                });
            }

            public void On<T>(Action<T> handler) where T : Message
            {
                _legacyHandlers.AddOrUpdate(typeof(T), handler, (_, cur) => Delegate.Combine(cur, handler)!);
            }

            public void OnCultNet<T>(Action<T> handler) where T : ICultNetSchemaMessage
            {
                _schemaHandlers.AddOrUpdate(typeof(T), handler, (_, cur) => Delegate.Combine(cur, handler)!);
            }

            public void Register(string email, string username, string password)
            {
                var nonce = Secret.NewNonce;
                SendLegacy(new RegisterMessage
                {
                    Nonce = nonce,
                    Name = Secret.EncryptString(username, Secret.DeriveFieldNonce(nonce, "register.name"), _security) ?? Array.Empty<byte>(),
                    Email = Secret.EncryptString(email, Secret.DeriveFieldNonce(nonce, "register.email"), _security) ?? Array.Empty<byte>(),
                    Password = Secret.EncryptString(password, Secret.DeriveFieldNonce(nonce, "register.password"), _security) ?? Array.Empty<byte>()
                });
            }

            public void Login(string auth, string password)
            {
                var nonce = Secret.NewNonce;
                SendLegacy(new LoginMessage
                {
                    Nonce = nonce,
                    Auth = Secret.EncryptString(auth, Secret.DeriveFieldNonce(nonce, "login.auth"), _security) ?? Array.Empty<byte>(),
                    Password = Secret.EncryptString(password, Secret.DeriveFieldNonce(nonce, "login.password"), _security) ?? Array.Empty<byte>()
                });
            }

            public void SendLegacy(Message message) =>
                _raw.SendSchema(MessageSerialization.Serialize(message));

            public void SendCultNet<T>(T message) where T : ICultNetSchemaMessage =>
                _raw.SendSchema(CultNetSchemaMessageSerialization.Serialize(message));

            public async Task<string> NextErrorAsync()
            {
                await WaitUntilAsync(() => Errors.TryPeek(out _));
                Assert.That(Errors.TryDequeue(out var err), Is.True);
                return err!;
            }

            public void Disconnect()
            {
                SessionToken = null;
                _raw.Disconnect();
            }

            public void Dispose() => _raw.Dispose();
        }

        [Test]
        public void RudpTransportServer_RateLimitedConnectFromAdmittedPeer_DoesNotResetLiveSession_AndRequestEndRetiresEndedPeer()
        {
            using var serverSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            serverSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var serverEndPoint = (IPEndPoint)serverSocket.LocalEndPoint!;

            var acceptGate = true;
            using var transportServer = new CultNetRudpSocketTransportServer(new CultNetRudpSocketTransportServerOptions
            {
                RuntimeId = "rate-limit-regression-server",
                Socket = serverSocket,
                ConnectionId = 0x43554c54,
                ResendDelayMs = 25,
                ShouldAcceptPeer = _ => acceptGate
            });
            var disconnectedPeers = new ConcurrentQueue<CultNetRudpSocketServerPeer>();
            transportServer.PeerDisconnected += disconnectedPeers.Enqueue;

            using var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            clientSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            clientSocket.ReceiveTimeout = 20;
            using var client = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "rate-limit-regression-client",
                Mode = CultNetRudpSocketMode.Client,
                Socket = clientSocket,
                RemoteEndPoint = serverEndPoint,
                ConnectionId = 0x43554c54,
                ResendDelayMs = 25
            });

            client.Connect();
            var deadline = DateTime.UtcNow + WaitCap;
            while (!client.Connected && DateTime.UtcNow < deadline)
            {
                while (transportServer.TryReceiveOnce(out _)) { }
                _ = client.TryReceiveOnce(out _);
                Thread.Sleep(2);
            }
            Assert.That(client.Connected, Is.True);
            Assert.That(transportServer.Peers, Has.Count.EqualTo(1));
            var livePeer = transportServer.Peers.Single();

            // Rate-limit subsequent new Connects, then send a fresh-generation Connect from the SAME client endpoint.
            acceptGate = false;
            var spoofSession = new CultNetRudpSession(new CultNetRudpSessionOptions
            {
                ConnectionId = 0x43554c54,
                InitialSequence = 99_999
            });
            var spoofConnectBytes = CultNetRudpPacketCodec.Encode(spoofSession.CreateConnect(0));
            clientSocket.SendTo(spoofConnectBytes, serverEndPoint);

            deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(250);
            while (transportServer.Stats.PacketsDropped == 0 && DateTime.UtcNow < deadline)
            {
                while (transportServer.TryReceiveOnce(out _)) { }
                Thread.Sleep(2);
            }
            Assert.That(transportServer.Stats.PacketsDropped, Is.GreaterThanOrEqualTo(1));
            Assert.That(livePeer.Connected, Is.True, "rate-limited Connect must not reset an admitted live peer");
            Assert.That(transportServer.Peers, Has.Count.EqualTo(1));

            // Original client must still deliver schema frames cleanly over the untouched session.
            client.SendSchemaMessage(new CultNetHelloMessage { RuntimeId = "still-alive", RuntimeKind = "test" });
            CultNetRudpSocketServerFrame? delivered = null;
            deadline = DateTime.UtcNow + WaitCap;
            while (delivered == null && DateTime.UtcNow < deadline)
            {
                while (transportServer.TryReceiveOnce(out var frame))
                {
                    if (frame != null) { delivered = frame; break; }
                }
                Thread.Sleep(2);
            }
            Assert.That(delivered, Is.Not.Null);
            Assert.That(
                ((CultNetHelloMessage)CultNetFrameClassifier.DecodeSchema(CultNetFrameClassifier.Decode(delivered!.Frame.Payload))).RuntimeId,
                Is.EqualTo("still-alive"));

            // RequestEndPeerSession must retire even an already-Ended peer without leaking _peers.
            lock (livePeer.SessionGate)
            {
                livePeer.Session.ResetPeerState();
                Assert.That(livePeer.Session.Ended, Is.True);
            }
            var reason = System.Text.Encoding.UTF8.GetBytes("ended-before-request");
            transportServer.RequestEndPeerSession(livePeer, reason);
            while (transportServer.TryReceiveOnce(out _)) { }
            Assert.That(transportServer.Peers, Is.Empty);
            Assert.That(disconnectedPeers.TryDequeue(out var retired), Is.True);
            Assert.That(retired, Is.SameAs(livePeer));
        }

        [Test]
        public async Task Server_StopRestart_DisconnectsLivePeerWithReason_AndPreventsStaleServerPeerSend()
        {
            var cache = new CultCache();
            var security = ServerSecurityOptions.Development();
            using var server = new Server(cache, security)
            {
                Port = 0,
                AllowUnauthenticatedDatabaseMessages = true
            };
            var capturedTcs = new TaskCompletionSource<CultNetServerPeer>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.OnCultNet<CultNetHelloMessage>((hello, peer) =>
            {
                if (hello.RuntimeId == "capture-me")
                {
                    capturedTcs.TrySetResult(peer);
                }
                return Task.CompletedTask;
            });
            server.Start();

            using var client1Socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            client1Socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            client1Socket.ReceiveTimeout = 20;
            using var client1 = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "stop-test-client-1",
                Mode = CultNetRudpSocketMode.Client,
                Socket = client1Socket,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, server.Port),
                ConnectionId = server.ConnectionId,
                ResendDelayMs = 25
            });
            Assert.That(client1.ConnectAndWait("stop-test-client-1", WaitCap), Is.True);
            client1.SendSchemaMessage(new CultNetHelloMessage { RuntimeId = "capture-me", RuntimeKind = "test" });

            var capturedPeer = await capturedTcs.Task.WaitAsync(WaitCap);
            Assert.That(capturedPeer.IsConnected, Is.True);

            server.Stop();
            Assert.That(capturedPeer.IsConnected, Is.False);

            await WaitUntilAsync(() =>
            {
                while (client1.TryReceiveOnce(out _)) { }
                return client1.DisconnectReason != null;
            });
            Assert.That(System.Text.Encoding.UTF8.GetString(client1.DisconnectReason!), Is.EqualTo("server stopped"));

            // Restart server and attach a new client; stale peer from prior instance must not transmit on the new socket.
            server.Port = 0;
            server.Start();
            using var client2 = StartRawClient(server.Port, server.ConnectionId, out var received2);
            client2.SendSchema(CultNetSchemaMessageSerialization.Serialize(new CultNetHelloMessage { RuntimeId = "new-session" }));
            await WaitUntilAsync(() => server.Transport!.Peers.Count == 1);

            capturedPeer.SendCultNet(new CultNetErrorMessage { Error = "stale-schema-send" });
            capturedPeer.Send(new ErrorMessage { Error = "stale-legacy-send" });
            await Task.Delay(50);

            Assert.That(received2, Is.Empty);
            Assert.That(server.Transport!.Stats.FramesSent, Is.EqualTo(0));
        }

        [Test]
        public async Task Server_DispatchFrameAsync_IgnoresNonSchemaChannelFrames()
        {
            var cache = new CultCache();
            var security = ServerSecurityOptions.Development();
            using var server = new Server(cache, security)
            {
                Port = 0,
                AllowUnauthenticatedDatabaseMessages = true
            };
            var observedIds = new ConcurrentQueue<string>();
            server.OnCultNet<CultNetHelloMessage>((hello, _) =>
            {
                observedIds.Enqueue(hello.RuntimeId);
                return Task.CompletedTask;
            });
            server.Start();

            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socket.ReceiveTimeout = 20;
            using var client = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "channel-filter-client",
                Mode = CultNetRudpSocketMode.Client,
                Socket = socket,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, server.Port),
                ConnectionId = server.ConnectionId,
                ResendDelayMs = 25
            });
            Assert.That(client.ConnectAndWait("channel-filter-client", WaitCap), Is.True);

            client.Send(
                "realtime",
                CultNetSchemaMessageSerialization.Serialize(new CultNetHelloMessage { RuntimeId = "drop-realtime", RuntimeKind = "test" }),
                new CultNetRudpSendOptions { Reliable = false, Ordered = false, NowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            client.SendSchemaMessage(new CultNetHelloMessage { RuntimeId = "keep-schema", RuntimeKind = "test" });

            await WaitUntilAsync(() => observedIds.Contains("keep-schema"));
            Assert.That(observedIds.ToArray(), Is.EqualTo(new[] { "keep-schema" }));
        }

        private static RawRudpClient StartRawClient(
            int port,
            uint connectionId,
            out BlockingCollection<ICultNetSchemaMessage> received)
        {
            var queue = new BlockingCollection<ICultNetSchemaMessage>();
            var client = new RawRudpClient(
                port,
                connectionId,
                frame => queue.Add(CultNetFrameClassifier.DecodeSchema(CultNetFrameClassifier.Decode(frame.Payload))));
            received = queue;
            return client;
        }

        private static async Task<T> NextSchemaMessageAsync<T>(BlockingCollection<ICultNetSchemaMessage> received)
            where T : ICultNetSchemaMessage
        {
            var deadline = DateTime.UtcNow + WaitCap;
            while (DateTime.UtcNow < deadline)
            {
                if (received.TryTake(out var msg, 25))
                {
                    Assert.That(msg, Is.InstanceOf<T>());
                    return (T)msg;
                }
                await Task.Delay(5);
            }
            Assert.Fail($"No {typeof(T).Name} arrived within {WaitCap}");
            throw new InvalidOperationException();
        }

        private static async Task WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow + WaitCap;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate()) return;
                await Task.Delay(10);
            }
            Assert.Fail("Condition was not satisfied before timeout.");
        }

        private sealed class TestLogger : GameCult.Logging.ILogger
        {
            public readonly ConcurrentQueue<string> Messages = new();
            public void LogDebug(string message) => Messages.Enqueue("DEBUG: " + message);
            public void LogInfo(string message) => Messages.Enqueue("INFO: " + message);
            public void LogWarning(string message) => Messages.Enqueue("WARN: " + message);
            public void LogError(string message) => Messages.Enqueue("ERROR: " + message);
        }
    }
}
