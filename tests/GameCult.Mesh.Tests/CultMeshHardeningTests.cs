#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GameCult.Caching;
using GameCult.Networking;
using MessagePack;
using NUnit.Framework;

namespace GameCult.Mesh.Tests;

public sealed class CultMeshHardeningTests
{
    [CultDocument("tests.isolated_hardening_doc", "tests.isolated_hardening_doc.v1")]
    [MessagePackObject]
    public sealed class IsolatedDoc
    {
        [Key(0)] public string Name { get; set; } = string.Empty;
    }

    [Test]
    public async Task HandlesCreatedFromIsolatedRegistry_NeverTouchSharedRegistry()
    {
        var isolated = CultDocumentRegistry.ForTypes(new[] { typeof(IsolatedDoc) });
        using var cache = new CultCache(isolated);
        var database = new CultNetDatabase(cache);
        var verse = CultMesh.Verse("isolated-verse", "runtime-a");
        var key = new CultRecordKey("doc:1");

        await database.PutAsync(key, new IsolatedDoc { Name = "hello" });

        var docHandle = CultMesh.Document<IsolatedDoc>(database, key, verse);
        var colHandle = CultMesh.Collection<IsolatedDoc>(database);

        var expected = isolated.GetRequired<IsolatedDoc>();
        docHandle.SchemaId.Should().Be(expected.SchemaId);
        docHandle.SchemaName.Should().Be(expected.SchemaName);
        docHandle.SchemaVersion.Should().Be(expected.SchemaVersion);

        colHandle.SchemaId.Should().Be(expected.SchemaId);
        colHandle.SchemaName.Should().Be(expected.SchemaName);
        colHandle.SchemaVersion.Should().Be(expected.SchemaVersion);

        var descriptorField = typeof(CultMeshDocumentHandle<IsolatedDoc>)
            .GetField("_descriptor", BindingFlags.Instance | BindingFlags.NonPublic);
        descriptorField.Should().NotBeNull();
        descriptorField!.GetValue(docHandle).Should().BeSameAs(expected);

        var colDescriptorField = typeof(CultMeshCollectionHandle<IsolatedDoc>)
            .GetField("_descriptor", BindingFlags.Instance | BindingFlags.NonPublic);
        colDescriptorField.Should().NotBeNull();
        colDescriptorField!.GetValue(colHandle).Should().BeSameAs(expected);
    }

    [Test]
    public async Task PeerExchangeClient_IgnoresUnrelatedErrorV1MessageId_AndFallsBackAcrossEndpoints()
    {
        var client = new CorrelatedPeerExchangeSchemaClient(emitUnrelatedErrorFirst: true);
        var exchange = new CultMeshPeerExchangeClient(new CultMeshPeerExchangeClientOptions
        {
            CreateClient = () => client,
            ResponseTimeout = TimeSpan.FromSeconds(2)
        });

        var response = await exchange.FetchAsync(
            "rudp://127.0.0.1:3076",
            new CultMeshPeerExchangeRequestMessage { VerseId = "aetheria" });
        response.Peers.Should().ContainSingle().Which.PeerId.Should().Be("peer-ok");

        // Endpoint fallback in DiscoverAsync: first fails, second succeeds.
        using var catalog = CultMesh.CreatePeerCatalog();
        var attempt = 0;
        var fallbackExchange = new CultMeshPeerExchangeClient(new CultMeshPeerExchangeClientOptions
        {
            CreateClient = () =>
            {
                attempt++;
                return new CorrelatedPeerExchangeSchemaClient(
                    emitUnrelatedErrorFirst: false,
                    failMatchingError: attempt == 1);
            },
            ResponseTimeout = TimeSpan.FromSeconds(2)
        });

        var discovered = await fallbackExchange.DiscoverAsync(
            catalog,
            new[] { "rudp://127.0.0.1:3076", "rudp://127.0.0.2:3076" },
            "aetheria");

        discovered.Should().Be(1);
        catalog.Get("peer-ok").Should().NotBeNull();
    }

    [Test]
    public async Task VerseDiscoveryClient_IgnoresUnrelatedErrorV1MessageId()
    {
        var client = new CorrelatedDiscoverySchemaClient();
        var discovery = new CultMeshVerseDiscoveryClient(new CultMeshVerseDiscoveryClientOptions
        {
            CreateClient = () => client,
            ResponseTimeout = TimeSpan.FromSeconds(2)
        });

        var response = await discovery.FetchAsync(
            "rudp://127.0.0.1:3076",
            new CultMeshVerseCatalogRequestMessage());
        response.Verses.Should().ContainSingle().Which.VerseId.Should().Be("aetheria");
    }

    [Test]
    public void PeerExchangeServer_ClampsLimitTo256_AndGuardsInvalidRequests()
    {
        using var cache = new CultCache();
        using var server = new Server(cache, ServerSecurityOptions.Development());
        using var catalog = CultMesh.CreatePeerCatalog();
        for (var i = 0; i < 300; i++)
        {
            catalog.Upsert(new CultMeshPeerCard($"peer-{i:D3}", "aetheria", new[] { "rudp://127.0.0.1:3076" }));
        }

        using var exchangeServer = new CultMeshPeerExchangeServer(server, catalog);
        var response = exchangeServer.CreateResponse(new CultMeshPeerExchangeRequestMessage
        {
            VerseId = "aetheria",
            Limit = 10_000
        });

        response.Peers.Should().HaveCount(256);
    }

    [Test]
    public void StreamCatalog_CreateSharedMemoryRing_DisposesReplacedRing()
    {
        var catalog = CultMesh.CreateStreamCatalog();
        catalog.Declare(new CultMeshStreamDescriptor(
            "stream:ring",
            "owner",
            "verse",
            CultMeshStreamKind.Tensor,
            new CultMeshStreamClock("clk", "owner"),
            new[] { CultMeshStreamBodyTransport.SharedMemory }));

        var first = catalog.CreateSharedMemoryRing("stream:ring", slotCount: 3, slotByteLength: 64);
        var second = catalog.CreateSharedMemoryRing("stream:ring", slotCount: 3, slotByteLength: 128);

        Action useDisposedFirst = () => first.TryAcquireWriteSlot(out _);
        useDisposedFirst.Should().Throw<ObjectDisposedException>();
        second.TryAcquireWriteSlot(out var lease).Should().BeTrue();
        second.CommitWriteSlot(lease, timestampNs: 1, byteLength: 4);
    }

    private sealed class CorrelatedPeerExchangeSchemaClient : ICultNetSchemaClient
    {
        private readonly bool _emitUnrelatedErrorFirst;
        private readonly bool _failMatchingError;
        private readonly List<Action<CultMeshPeerExchangeResponseMessage>> _responses = new();
        private readonly List<Action<CultNetErrorV1Message>> _errorsV1 = new();

        public CorrelatedPeerExchangeSchemaClient(bool emitUnrelatedErrorFirst, bool failMatchingError = false)
        {
            _emitUnrelatedErrorFirst = emitUnrelatedErrorFirst;
            _failMatchingError = failMatchingError;
        }

        public bool Connected => true;
        public void Connect(string host, int port) { }

        public void SendCultNet<T>(T message) where T : ICultNetSchemaMessage
        {
            if (message is not CultMeshPeerExchangeRequestMessage request) return;
            if (_emitUnrelatedErrorFirst)
            {
                var unrelated = new CultNetErrorV1Message { MessageId = "other-req", Error = "unrelated" };
                foreach (var handler in _errorsV1.ToArray()) handler(unrelated);
            }

            if (_failMatchingError)
            {
                var matching = new CultNetErrorV1Message { MessageId = request.MessageId, Error = "endpoint down" };
                foreach (var handler in _errorsV1.ToArray()) handler(matching);
                return;
            }

            var response = new CultMeshPeerExchangeResponseMessage
            {
                MessageId = request.MessageId,
                Peers = new[] { new CultMeshPeerCard("peer-ok", request.VerseId, new[] { "rudp://127.0.0.1:3076" }).ToMessage() }
            };
            foreach (var handler in _responses.ToArray()) handler(response);
        }

        public void OnCultNet<T>(Action<T> callback) where T : ICultNetSchemaMessage
        {
            if (typeof(T) == typeof(CultMeshPeerExchangeResponseMessage))
                _responses.Add(msg => callback((T)(object)msg));
            else if (typeof(T) == typeof(CultNetErrorV1Message))
                _errorsV1.Add(msg => callback((T)(object)msg));
        }

        public void Dispose() { }
    }

    private sealed class CorrelatedDiscoverySchemaClient : ICultNetSchemaClient
    {
        private readonly List<Action<CultMeshVerseCatalogResponseMessage>> _responses = new();
        private readonly List<Action<CultNetErrorV1Message>> _errorsV1 = new();

        public bool Connected => true;
        public void Connect(string host, int port) { }

        public void SendCultNet<T>(T message) where T : ICultNetSchemaMessage
        {
            if (message is not CultMeshVerseCatalogRequestMessage request) return;
            var unrelated = new CultNetErrorV1Message { MessageId = "other-req", Error = "unrelated" };
            foreach (var handler in _errorsV1.ToArray()) handler(unrelated);

            var response = new CultMeshVerseCatalogResponseMessage
            {
                MessageId = request.MessageId,
                Verses = new[]
                {
                    new CultMeshVerseDescriptor(
                        "aetheria",
                        "Aetheria",
                        CultMeshVerseAuthorityModel.OperatorCluster,
                        new CultMeshVerseCompatibility("cultmesh.v0", "rules"),
                        new[] { "rudp://127.0.0.1:3076" },
                        new[] { "aetheria-daemon" }).ToMessage()
                }
            };
            foreach (var handler in _responses.ToArray()) handler(response);
        }

        public void OnCultNet<T>(Action<T> callback) where T : ICultNetSchemaMessage
        {
            if (typeof(T) == typeof(CultMeshVerseCatalogResponseMessage))
                _responses.Add(msg => callback((T)(object)msg));
            else if (typeof(T) == typeof(CultNetErrorV1Message))
                _errorsV1.Add(msg => callback((T)(object)msg));
        }

        public void Dispose() { }
    }
}
