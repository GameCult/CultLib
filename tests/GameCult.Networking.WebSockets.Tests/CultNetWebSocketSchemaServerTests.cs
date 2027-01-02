using System.Net;
using System.Net.WebSockets;
using GameCult.Networking.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace GameCult.Networking.Tests;

[TestFixture]
public sealed class CultNetWebSocketSchemaServerTests
{
    [Test]
    public async Task BinarySchemaMessage_RoundTrips_ThroughAuthenticatedHostAdapter()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = new CultNetWebSocketSchemaServer();
        var secondHandlerCalled = false;
        server.OnCultNet<CultNetHelloMessage>((message, peer) =>
        {
            peer.SendCultNet(new CultNetHelloMessage
            {
                RuntimeId = "csharp-websocket-provider",
                RuntimeKind = "provider",
                DisplayName = message.RuntimeId
            });
            return Task.CompletedTask;
        });
        server.OnCultNet<CultNetHelloMessage>((_, _) =>
        {
            secondHandlerCalled = true;
            return Task.CompletedTask;
        });
        var app = builder.Build();
        app.UseWebSockets();
        app.MapCultNetWebSocket("/cultmesh", server, new CultNetWebSocketEndpointOptions
        {
            AuthorizeAsync = context => ValueTask.FromResult(
                string.Equals(context.Request.Headers.Authorization, "Bearer test-session", StringComparison.Ordinal))
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/cultmesh");
            using var client = new CultNetWebSocketSchemaClient(options =>
                options.SetRequestHeader("Authorization", "Bearer test-session"));
            var received = new TaskCompletionSource<CultNetHelloMessage>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnCultNet<CultNetHelloMessage>(message => received.TrySetResult(message));
            await client.ConnectAsync(endpoint);
            client.SendCultNet(new CultNetHelloMessage
            {
                RuntimeId = "browser-consumer",
                RuntimeKind = "browser"
            });
            var response = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Multiple(() =>
            {
                Assert.That(response.RuntimeId, Is.EqualTo("csharp-websocket-provider"));
                Assert.That(response.DisplayName, Is.EqualTo("browser-consumer"));
                Assert.That(secondHandlerCalled, Is.True);
                Assert.That(server.PeerCount, Is.EqualTo(1));
            });
            client.Dispose();
            await WaitUntilAsync(() => server.PeerCount == 0);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Test]
    public void Endpoint_Requires_Explicit_Authentication_Or_Development_OptIn()
    {
        var builder = WebApplication.CreateSlimBuilder();
        var app = builder.Build();
        using var server = new AsyncDisposableScope(new CultNetWebSocketSchemaServer());
        Assert.That(
            () => app.MapCultNetWebSocket("/cultmesh", server.Value, new CultNetWebSocketEndpointOptions()),
            Throws.InvalidOperationException.With.Message.Contains("AuthorizeAsync"));
    }

    [Test]
    public async Task Endpoint_EnforcesOriginAllowlist_And_FailsClosedByDefault()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = new CultNetWebSocketSchemaServer();
        var app = builder.Build();
        app.UseWebSockets();
        app.MapCultNetWebSocket("/strict", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true,
            AllowedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "https://app.gamecult.org"
            }
        });
        app.MapCultNetWebSocket("/failclosed", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var wsBase = address.Replace("http://", "ws://", StringComparison.Ordinal);

            // Disallowed Origin fails with 403 -> WebSocketException on upgrade.
            using (var evilClient = new CultNetWebSocketSchemaClient(opts =>
                opts.SetRequestHeader("Origin", "https://evil.example")))
            {
                Assert.ThrowsAsync<WebSocketException>(async () =>
                    await evilClient.ConnectAsync(new Uri(wsBase + "/strict")));
            }

            // Null/empty AllowedOrigins fails closed whenever Origin header is sent.
            using (var originWhenEmpty = new CultNetWebSocketSchemaClient(opts =>
                opts.SetRequestHeader("Origin", "https://app.gamecult.org")))
            {
                Assert.ThrowsAsync<WebSocketException>(async () =>
                    await originWhenEmpty.ConnectAsync(new Uri(wsBase + "/failclosed")));
            }

            // Origin with trailing slash or path must be rejected even when authority is allowlisted.
            using (var pathClient = new CultNetWebSocketSchemaClient(opts =>
                opts.SetRequestHeader("Origin", "https://app.gamecult.org/evilpath")))
            {
                Assert.ThrowsAsync<WebSocketException>(async () =>
                    await pathClient.ConnectAsync(new Uri(wsBase + "/strict")));
            }
            using (var slashClient = new CultNetWebSocketSchemaClient(opts =>
                opts.SetRequestHeader("Origin", "https://app.gamecult.org/")))
            {
                Assert.ThrowsAsync<WebSocketException>(async () =>
                    await slashClient.ConnectAsync(new Uri(wsBase + "/strict")));
            }

            // Allowed Origin succeeds.
            using var allowedClient = new CultNetWebSocketSchemaClient(opts =>
                opts.SetRequestHeader("Origin", "https://app.gamecult.org"));
            await allowedClient.ConnectAsync(new Uri(wsBase + "/strict"));
            Assert.That(allowedClient.Connected, Is.True);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task Endpoint_EnforcesMaxConnections_And_RejectsOversizeFrames()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = new CultNetWebSocketSchemaServer(maxConnections: 1);
        var app = builder.Build();
        app.UseWebSockets();
        app.MapCultNetWebSocket("/bounded", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true,
            MaxMessageBytes = 128,
            MaxConnections = 1
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/bounded");

            using var first = new CultNetWebSocketSchemaClient(maxMessageBytes: 1024);
            await first.ConnectAsync(endpoint);
            await WaitUntilAsync(() => server.PeerCount == 1);

            // Second concurrent connection is rejected cleanly (503 -> WebSocketException).
            using (var second = new CultNetWebSocketSchemaClient())
            {
                Assert.ThrowsAsync<WebSocketException>(async () => await second.ConnectAsync(endpoint));
            }

            // Oversize frame (> 128 bytes) closes the connection with MessageTooBig.
            first.SendCultNet(new CultNetHelloMessage
            {
                RuntimeId = new string('A', 256),
                RuntimeKind = "browser"
            });
            await WaitUntilAsync(() => server.PeerCount == 0);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task ConcurrentSendsAndDispose_DoNotDeadlockOrThrowSemaphoreErrors()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = new CultNetWebSocketSchemaServer();
        var serverPeerTcs = new TaskCompletionSource<ICultNetSchemaServerPeer>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnCultNet<CultNetHelloMessage>((_, peer) =>
        {
            serverPeerTcs.TrySetResult(peer);
            return Task.CompletedTask;
        });
        var app = builder.Build();
        app.UseWebSockets();
        app.MapCultNetWebSocket("/race", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/race");

            using var client = new CultNetWebSocketSchemaClient();
            await client.ConnectAsync(endpoint);
            client.SendCultNet(new CultNetHelloMessage { RuntimeId = "c", RuntimeKind = "test" });
            var serverPeer = await serverPeerTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Blast concurrent sends while disposing both client and server peer.
            var sendTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 40; i++)
                {
                    try
                    {
                        client.SendCultNet(new CultNetHelloMessage { RuntimeId = "burst", RuntimeKind = "test" });
                        serverPeer.SendCultNet(new CultNetHelloMessage { RuntimeId = "reply", RuntimeKind = "test" });
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            })).ToArray();

            await Task.Delay(5);
            client.Dispose();
            await Task.WhenAll(sendTasks).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task ThrowingPeerDisconnected_DoesNotLeakConnectionSlot_AndMalformedFrameClosesCleanly()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = new CultNetWebSocketSchemaServer(maxConnections: 1);
        server.PeerDisconnected += _ => throw new InvalidOperationException("listener boom");
        var app = builder.Build();
        app.UseWebSockets();
        app.MapCultNetWebSocket("/hardened", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true,
            MaxConnections = 1
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var endpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/hardened");

            // Send invalid MessagePack payload over raw ClientWebSocket -> server closes cleanly with InvalidPayloadData.
            using (var rawSocket = new ClientWebSocket())
            {
                await rawSocket.ConnectAsync(endpoint, CancellationToken.None);
                await WaitUntilAsync(() => server.PeerCount == 1);
                await rawSocket.SendAsync(new ArraySegment<byte>(new byte[] { 0xc1 }), WebSocketMessageType.Binary, true, CancellationToken.None);
                var buffer = new byte[64];
                var closed = await rawSocket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(2));
                Assert.That(closed.MessageType, Is.EqualTo(WebSocketMessageType.Close));
                Assert.That(closed.CloseStatus, Is.EqualTo(WebSocketCloseStatus.InvalidPayloadData));
            }

            await WaitUntilAsync(() => server.PeerCount == 0);

            // Even though PeerDisconnected threw, slot 1 was released (not double-released to -1),
            // so connecting 1 client succeeds AND a 2nd concurrent client fails (503 -> WebSocketException).
            using var nextClient = new CultNetWebSocketSchemaClient();
            await nextClient.ConnectAsync(endpoint);
            Assert.That(nextClient.Connected, Is.True);
            await WaitUntilAsync(() => server.PeerCount == 1);

            using var concurrentClient = new CultNetWebSocketSchemaClient();
            Assert.ThrowsAsync<WebSocketException>(async () => await concurrentClient.ConnectAsync(endpoint));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_IsolatesPeerDisconnectedExceptions_And_ReceiveIdleTimeoutClosesIdlePeer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = new CultNetWebSocketSchemaServer(maxConnections: 4);
        var disconnectCallbacks = 0;
        server.PeerDisconnected += _ =>
        {
            Interlocked.Increment(ref disconnectCallbacks);
            throw new InvalidOperationException("disconnect subscriber failed");
        };
        var app = builder.Build();
        app.UseWebSockets();
        app.MapCultNetWebSocket("/idle", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true,
            MaxConnections = 4,
            ReceiveIdleTimeout = TimeSpan.FromMilliseconds(120)
        });
        app.MapCultNetWebSocket("/ws", server, new CultNetWebSocketEndpointOptions
        {
            AllowAnonymousDevelopment = true,
            MaxConnections = 4
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var idleEndpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/idle");
            var activeEndpoint = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal) + "/ws");

            using var idleSocket = new ClientWebSocket();
            await idleSocket.ConnectAsync(idleEndpoint, CancellationToken.None);
            var buf = new byte[64];
            var closeFrame = await idleSocket.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That(closeFrame.MessageType, Is.EqualTo(WebSocketMessageType.Close));

            // Connect two active peers and dispose server while PeerDisconnected throws.
            using var c1 = new CultNetWebSocketSchemaClient();
            using var c2 = new CultNetWebSocketSchemaClient();
            await c1.ConnectAsync(activeEndpoint);
            await c2.ConnectAsync(activeEndpoint);
            await WaitUntilAsync(() => server.PeerCount == 2);

            await server.DisposeAsync();
            Assert.That(server.PeerCount, Is.EqualTo(0));
            Assert.That(disconnectCallbacks, Is.GreaterThanOrEqualTo(3));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class AsyncDisposableScope : IDisposable
    {
        public AsyncDisposableScope(CultNetWebSocketSchemaServer value) => Value = value;
        public CultNetWebSocketSchemaServer Value { get; }
        public void Dispose() => Value.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
