using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Networking;
using R3;

// The real C# receipt server (CultNetDatabaseServer on RudpCultNetSchemaServer) and the RUDP byte relay for the
// cross-runtime write-receipt interop harness (packages/cultmesh-ts/test/interop/write-receipt-interop.test.ts).
// Each CultNet frame travels on the RUDP "schema" channel (reliable ordered), and on the stdio pipe it is a
// 4-byte big-endian length followed by the frame.
namespace GameCult.Networking.InteropPeer
{
    // CompatibleSchemaIds are the names the spec's blankFields vectors admit (U+200B, U+001C, and a name padded with NBSP and EM SPACE):
    // a name is any string that is not blank, so the store must hold a record put under one of them.
    [CultDocument("receipt.interop_note", ReceiptHarness.SchemaId, CompatibleSchemaIds = ["\u200b", "\u001c", "\u00a0a\u2003"])]
    [MessagePack.MessagePackObject]
    public sealed class ReceiptInteropNote
    {
        [MessagePack.Key(0)]
        public string Text { get; set; } = string.Empty;
    }

    internal static class ReceiptHarness
    {
        public const string SchemaId = "receipt.interop_note.v1";
        public const string ShardId = "receipt-interop-shard";
        public const uint ConnectionId = 0x43554c54;
        // A record key with this prefix is refused by the authority: how the harness asks for a refused write.
        public const string RefusedPrefix = "refuse:";

        private sealed class Authority : ICultNetRemoteWriteAuthority
        {
            public CultNetRemoteWriteDecision Decide(CultNetRemoteWriteRequest request) =>
                request.RecordKey.ToString().StartsWith(RefusedPrefix, StringComparison.Ordinal)
                    ? CultNetRemoteWriteDecision.Refuse("denied")
                    : CultNetRemoteWriteDecision.Grant();
        }

        private static void Emit(object fact)
        {
            lock (Console.Out) Console.Out.WriteLine(JsonSerializer.Serialize(fact));
        }

        // stdout: {"event":"listening","port":N} then {"event":"applied"|"removed","recordKey":"..."} per committed change; runs until stdin closes.
        public static async Task ServeAsync()
        {
            var cache = new CultCache();
            var database = new CultNetDatabase(cache, new CultNetDatabaseOptions
            {
                Shards = [new CultNetShardDescriptor(ShardId, "primary", epoch: 1, isPrimary: true, schemaIds: [SchemaId])]
            });
            using var server = new RudpCultNetSchemaServer(new RudpCultNetSchemaServerOptions
            {
                RuntimeId = "receipt-interop-csharp",
                ConnectionId = ConnectionId
            });
            using var databaseServer = new CultNetDatabaseServer(server, database, new CultNetDatabaseServerOptions
            {
                RemoteWriteAuthority = new Authority()
            });
            using var watch = cache.Watch<ReceiptInteropNote>().Subscribe(change =>
                Emit(new { @event = change.Kind == CultCacheDocumentChangeKind.Removed ? "removed" : "applied", recordKey = change.Key.ToString() }));

            using var cts = new CancellationTokenSource();
            var pumpTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var polled = await server.PollAvailableAsync(64).ConfigureAwait(false);
                    server.PollResends();
                    if (polled.TransportItemsConsumed == 0)
                    {
                        await Task.Delay(1, cts.Token).ConfigureAwait(false);
                    }
                }
            });

            Emit(new { @event = "listening", port = server.LocalEndPoint.Port, shardId = ShardId, schemaId = SchemaId });
            await Task.Run(() => Console.In.ReadToEnd());
            cts.Cancel();
            try
            {
                await pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Connects to the RUDP server on `port` and relays frames between stdin/stdout and the connection; exits when either ends.
        public static async Task RelayAsync(int port)
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            socket.ReceiveTimeout = 20;
            using var transport = new CultNetRudpSocketTransportConnection(new CultNetRudpSocketTransportOptions
            {
                RuntimeId = "receipt-relay",
                Mode = CultNetRudpSocketMode.Client,
                Socket = socket,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, port),
                ConnectionId = ConnectionId,
                TransportId = "schema-rudp",
                MaxFragmentBytes = 1024,
                ResendDelayMs = 25
            });
            if (!transport.ConnectAndWait("receipt-relay", TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException("the relay did not connect");
            }

            var output = Console.OpenStandardOutput();
            var input = Console.OpenStandardInput();
            using var cts = new CancellationTokenSource();

            var receiveTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var consumed = 0;
                    while (consumed < 64 && transport.TryReceiveOnce(out var frame))
                    {
                        consumed++;
                        if (frame != null && frame.Payload.Length > 0)
                        {
                            var header = new byte[]
                            {
                                (byte)(frame.Payload.Length >> 24),
                                (byte)(frame.Payload.Length >> 16),
                                (byte)(frame.Payload.Length >> 8),
                                (byte)frame.Payload.Length
                            };
                            output.Write(header);
                            output.Write(frame.Payload);
                            output.Flush();
                        }
                    }

                    transport.PollResends();
                    if (transport.DisconnectReason != null)
                    {
                        break;
                    }

                    if (consumed == 0)
                    {
                        Thread.Sleep(1);
                    }
                }
            });

            var sendTask = Task.Run(() =>
            {
                var header = new byte[4];
                while (!cts.IsCancellationRequested && ReadExactly(input, header))
                {
                    var frame = new byte[(header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3]];
                    if (!ReadExactly(input, frame)) break;
                    transport.SendSchema(frame);
                }
            });

            await Task.WhenAny(receiveTask, sendTask).ConfigureAwait(false);
            cts.Cancel();
            if (transport.Connected)
            {
                try
                {
                    transport.Disconnect();
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var count = stream.Read(buffer, read, buffer.Length - read);
                if (count <= 0) return false;
                read += count;
            }
            return true;
        }
    }
}
