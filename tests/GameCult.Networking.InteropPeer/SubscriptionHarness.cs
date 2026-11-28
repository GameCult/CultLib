using System;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Networking;

// A real C# subscription server on RUDP for the Rust subscription client (packages/cultmesh-rs/tests/rudp_subscription.rs,
// live_csharp_subscription). It serves a CultNetDatabase with one document type; once the first subscribe is active it
// commits one record, then two records in one commit, so the client sees a snapshot, a single change and a two-change commit.
namespace GameCult.Networking.InteropPeer
{
    [CultDocument("subscription.interop_note", SubscriptionHarness.SchemaId)]
    [MessagePack.MessagePackObject]
    public sealed class SubscriptionInteropNote
    {
        [MessagePack.Key(0)]
        public string Text { get; set; } = string.Empty;
    }

    internal static class SubscriptionHarness
    {
        public const string SchemaId = "subscription.interop_note.v1";

        // `--port N` binds that port (0 or absent: any). stdout: `listening <port>`; runs until stdin closes.
        public static async Task ServeAsync(uint connectionId, int port)
        {
            var cache = new CultCache();
            cache.Registry.GetRequired<SubscriptionInteropNote>();
            using var database = new CultNetDatabase(cache);
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            socket.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port));
            using var server = new RudpCultNetSchemaServer(new RudpCultNetSchemaServerOptions
            {
                Socket = socket,
                RuntimeId = "csharp-subscription-peer",
                ConnectionId = connectionId
            });
            using var subscriptions = new CultNetDatabaseSubscriptionServer(server, database);
            var committed = 0;
            subscriptions.DemandChanged += demand =>
            {
                if (!demand.Active || Interlocked.Exchange(ref committed, 1) == 1) return;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300).ConfigureAwait(false);
                    cache.Commit(batch => batch.Upsert(typeof(SubscriptionInteropNote), new SubscriptionInteropNote { Text = "one" }, new CultRecordKey("one")));
                    await Task.Delay(100).ConfigureAwait(false);
                    cache.Commit(batch =>
                    {
                        batch.Upsert(typeof(SubscriptionInteropNote), new SubscriptionInteropNote { Text = "two" }, new CultRecordKey("two"));
                        batch.Upsert(typeof(SubscriptionInteropNote), new SubscriptionInteropNote { Text = "three" }, new CultRecordKey("three"));
                    });
                });
            };
            using var stop = new CancellationTokenSource();
            var pump = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var worked = (await server.PollAvailableAsync(64).ConfigureAwait(false)).TransportItemsConsumed > 0;
                    server.PollResends();
                    if (!worked) await Task.Delay(1).ConfigureAwait(false);
                }
            });
            lock (Console.Out) Console.Out.WriteLine($"listening {server.LocalEndPoint.Port}");
            await Task.Run(() => Console.In.ReadToEnd());
            stop.Cancel();
            await pump.ConfigureAwait(false);
        }
    }
}
