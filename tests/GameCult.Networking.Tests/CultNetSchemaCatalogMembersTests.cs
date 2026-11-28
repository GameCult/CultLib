#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using NUnit.Framework;
using static GameCult.Networking.Tests.NetworkingTests;

namespace GameCult.Networking.Tests
{
    // schema_catalog_request answered by the subscription server from its cache's registry: the cache owns each type's member rows and
    // content hash, a request opts into the rows with includeMembers, and a peer that did not ask gets the bytes it always got.
    public sealed class CultNetSchemaCatalogMembersTests
    {
        // The descriptor and request as they were written before members: the bytes an older peer must still be sent.
        [MessagePackObject]
        public sealed class LegacyDescriptor
        {
            [Key("schemaId")] public string SchemaId { get; set; } = string.Empty;
            [Key("kind")] public string Kind { get; set; } = string.Empty;
            [Key("schemaVersion")] public string? SchemaVersion { get; set; }
            [Key("documentType")] public string? DocumentType { get; set; }
            [Key("title")] public string? Title { get; set; }
            [Key("wireContracts")] public string[] WireContracts { get; set; } = Array.Empty<string>();
            [Key("contentHash")] public string ContentHash { get; set; } = string.Empty;
            [Key("schemaJson")] public string? SchemaJson { get; set; }
        }

        [MessagePackObject]
        public sealed class LegacyCatalogRequest
        {
            [Key("schemaVersion")] public string SchemaVersion { get; set; } = CultNetSchemaVersions.SchemaCatalogRequest;
            [Key("messageId")] public string MessageId { get; set; } = string.Empty;
            [Key("includeSchemaJson")] public bool IncludeSchemaJson { get; set; }
            [Key("schemaIds")] public string[]? SchemaIds { get; set; }
            [Key("kinds")] public string[]? Kinds { get; set; }
        }

        [MessagePackObject]
        public sealed class LegacyCatalogResponse
        {
            [Key("schemaVersion")] public string SchemaVersion { get; set; } = CultNetSchemaVersions.SchemaCatalogResponse;
            [Key("messageId")] public string MessageId { get; set; } = string.Empty;
            [Key("schemas")] public LegacyDescriptor[] Schemas { get; set; } = Array.Empty<LegacyDescriptor>();
        }

        private sealed class Wire : IDisposable
        {
            private readonly CancellationTokenSource _cancellation = new();
            private readonly Thread _thread;
            private readonly RudpCultNetSchemaServer _server;
            private readonly CultNetDatabaseSubscriptionServer _subscriptions;
            private readonly ICultNetSchemaClient _client;
            public ConcurrentQueue<CultNetSchemaCatalogResponseMessage> Catalogs { get; } = new();
            public ConcurrentQueue<CultNetSnapshotResponseRawMessage> Snapshots { get; } = new();

            public Wire(CultNetDatabase database, Func<CultNetDatabaseSubscribeMessage, ICultNetSchemaServerPeer, bool>? authorizeRequest = null)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                socket.ReceiveTimeout = 20;
                _server = new RudpCultNetSchemaServer(new RudpCultNetSchemaServerOptions { RuntimeId = "catalog-server", Socket = socket });
                _subscriptions = new CultNetDatabaseSubscriptionServer(_server, database, authorizeRequest);
                _thread = new Thread(() =>
                {
                    while (!_cancellation.IsCancellationRequested)
                    {
                        _ = _server.PollOnceAsync().GetAwaiter().GetResult();
                        Thread.Sleep(1);
                    }
                }) { IsBackground = true };
                _thread.Start();
                _client = CultNetSchemaClients.CreateRudp("catalog-client");
                _client.OnCultNet<CultNetSchemaCatalogResponseMessage>(Catalogs.Enqueue);
                _client.OnCultNet<CultNetSnapshotResponseRawMessage>(Snapshots.Enqueue);
                _client.Connect("127.0.0.1", _server.LocalEndPoint.Port);
            }

            public async Task<CultNetSchemaCatalogResponseMessage> AskAsync(CultNetSchemaCatalogRequestMessage request)
            {
                await Until(() => _client.Connected);
                var before = Catalogs.Count;
                _client.SendCultNet(request);
                await Until(() => Catalogs.Count > before);
                return Catalogs.ToArray()[before];
            }

            public async Task<CultNetSnapshotResponseRawMessage> SnapshotAsync(string schemaId)
            {
                await Until(() => _client.Connected);
                _client.SendCultNet(new CultNetDatabaseSubscribeMessage
                {
                    MessageId = "subscribe",
                    SubscriptionId = "all",
                    SchemaIds = new[] { schemaId },
                    IncludeSnapshot = true
                });
                await Until(() => !Snapshots.IsEmpty);
                return Snapshots.First();
            }

            public void Dispose()
            {
                _cancellation.Cancel();
                _thread.Join();
                _client.Dispose();
                _subscriptions.Dispose();
                _server.Dispose();
            }
        }

        private static async Task Until(Func<bool> condition)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
            while (!condition())
            {
                if (DateTimeOffset.UtcNow > deadline)
                    Assert.Fail("Condition was not satisfied before timeout.");
                await Task.Delay(5);
            }
        }

        private static CultNetDatabase DatabaseWithANote(out CultDocumentDescriptor descriptor)
        {
            var cache = new CultCache();
            descriptor = cache.Registry.GetRequired<NetworkSchemaNote>();
            cache.Commit(batch => batch.Upsert(
                new NetworkSchemaNote { Schema = "tests.networking_note.v1", Text = "row" },
                new CultRecordHandle<NetworkSchemaNote>(new CultRecordKey("tests:catalog:row"))));
            return new CultNetDatabase(cache);
        }

        [Test]
        public async Task SchemaCatalogMembersAreTheCacheCatalogRowsUnderTheHashItsRecordsCarry()
        {
            var database = DatabaseWithANote(out var descriptor);
            using var wire = new Wire(database);

            var response = await wire.AskAsync(new CultNetSchemaCatalogRequestMessage
            {
                MessageId = "catalog-members",
                IncludeMembers = true,
                SchemaIds = new[] { descriptor.SchemaId }
            });

            var served = response.Schemas.Single();
            Assert.That(served.Kind, Is.EqualTo("document_payload"));
            Assert.That(served.SchemaJson, Is.Null, "schemaJson keeps its contract-schema meaning");
            var rows = descriptor.ToCatalogEntry().Members;
            Assert.That(rows, Is.Not.Empty);
            Assert.That(served.Members!.Select(m => (m.Slot, m.Name, m.Type, m.IsReference, m.IsMany, m.TargetSchemaName, m.IsName, m.IndexAlias)),
                Is.EqualTo(rows.Select(m => (m.Slot, m.MemberName, m.TypeName, m.IsReference, m.IsMany, m.TargetSchemaName, m.IsName, m.IndexAlias))));

            var snapshot = await wire.SnapshotAsync(descriptor.SchemaId);
            Assert.That(snapshot.Documents, Is.Not.Empty);
            Assert.That(snapshot.Documents.Select(d => d.SchemaContentHash).Distinct(), Is.EqualTo(new[] { served.ContentHash }));
        }

        [Test]
        public async Task SchemaCatalogWithoutIncludeMembersIsExactlyTheOldBytes()
        {
            var database = DatabaseWithANote(out var descriptor);
            using var wire = new Wire(database);

            var request = new CultNetSchemaCatalogRequestMessage { MessageId = "old-client", SchemaIds = new[] { descriptor.SchemaId } };
            var oldRequestBytes = MessagePackSerializer.Serialize(
                new LegacyCatalogRequest { MessageId = "old-client", SchemaIds = new[] { descriptor.SchemaId } }, CultNetSchemaMessageSerialization.Options);
            Assert.That(CultNetSchemaMessageSerialization.Serialize(request), Is.EqualTo(oldRequestBytes), "a request that does not ask keeps its older bytes");

            var response = await wire.AskAsync(request);
            var legacy = new LegacyCatalogResponse
            {
                MessageId = "old-client",
                Schemas = response.Schemas.Select(s => new LegacyDescriptor
                {
                    SchemaId = s.SchemaId, Kind = s.Kind, SchemaVersion = s.SchemaVersion, DocumentType = s.DocumentType, Title = s.Title,
                    WireContracts = s.WireContracts, ContentHash = s.ContentHash, SchemaJson = s.SchemaJson
                }).ToArray()
            };
            Assert.That(response.Schemas.Single().Members, Is.Null);
            Assert.That(CultNetSchemaMessageSerialization.Serialize(response),
                Is.EqualTo(MessagePackSerializer.Serialize(legacy, CultNetSchemaMessageSerialization.Options)));
        }

        [Test]
        public async Task SchemaCatalogListsOnlyTheTypesThePeerMaySubscribeTo()
        {
            var cache = new CultCache();
            var note = cache.Registry.GetRequired<NetworkSchemaNote>();
            var mesh = cache.Registry.GetRequired<MeshQuickstartNote>();
            var database = new CultNetDatabase(cache);
            using var wire = new Wire(database, (request, _) => request.SchemaIds!.All(id => id == note.SchemaId));

            var response = await wire.AskAsync(new CultNetSchemaCatalogRequestMessage { MessageId = "denied", IncludeMembers = true });

            var served = response.Schemas.Single();
            Assert.That(served.SchemaId, Is.EqualTo(note.SchemaId));
            Assert.That(served.Members, Is.Not.Empty);
            Assert.That(response.Schemas.Select(s => s.SchemaId), Does.Not.Contain(mesh.SchemaId));

            using var closed = new Wire(database, (_, _) => false);
            var none = await closed.AskAsync(new CultNetSchemaCatalogRequestMessage { MessageId = "closed", IncludeMembers = true });
            Assert.That(none.Schemas, Is.Empty, "a peer denied every subscription learns no member rows");
        }

        [Test]
        public async Task SchemaCatalogSchemaIdsMatchAsASubscriptionsSchemasDo()
        {
            var database = DatabaseWithANote(out var descriptor);
            using var wire = new Wire(database);

            var byName = await wire.AskAsync(new CultNetSchemaCatalogRequestMessage
            {
                MessageId = "by-name", SchemaIds = new[] { descriptor.SchemaName }
            });
            Assert.That(byName.Schemas.Single().SchemaId, Is.EqualTo(descriptor.SchemaId));

            var unknown = await wire.AskAsync(new CultNetSchemaCatalogRequestMessage { MessageId = "unknown", SchemaIds = new[] { "no.such.schema" } });
            Assert.That(unknown.Schemas, Is.Empty);
        }

        // The two types with a hand formatter: every [Key] member must be written by its formatter and read back, so a key added to
        // the contract type without the formatter fails here instead of vanishing from the wire.
        private static object Populated(Type type, string name)
        {
            if (type == typeof(string)) return "v-" + name;
            if (type == typeof(bool)) return true;
            if (type == typeof(int)) return 7;
            if (type == typeof(string[])) return new[] { "a-" + name, "b-" + name };
            if (type == typeof(CultNetSchemaMember[]))
                return new[] { (CultNetSchemaMember)PopulatedInstance(typeof(CultNetSchemaMember)) };
            Assert.Fail($"{name}: the test cannot populate {type}; teach Populated about it");
            return null!;
        }

        private static object PopulatedInstance(Type type)
        {
            var instance = Activator.CreateInstance(type)!;
            foreach (var property in KeyedProperties(type))
                property.SetValue(instance, Populated(property.PropertyType, property.Name));
            return instance;
        }

        private static PropertyInfo[] KeyedProperties(Type type) =>
            type.GetProperties().Where(p => p.GetCustomAttribute<KeyAttribute>() != null).ToArray();

        [TestCase(typeof(CultNetSchemaCatalogRequestMessage))]
        [TestCase(typeof(CultNetSchemaDescriptor))]
        public void EveryKeyOfAHandFormattedTypeIsWrittenAndReadBack(Type type)
        {
            var instance = PopulatedInstance(type);
            var bytes = MessagePackSerializer.Serialize(type, instance, CultNetSchemaMessageSerialization.Options);

            var reader = new MessagePackReader(bytes);
            var written = new System.Collections.Generic.List<string>();
            for (var entries = reader.ReadMapHeader(); entries > 0; entries--)
            {
                written.Add(reader.ReadString()!);
                reader.Skip();
            }
            var declared = KeyedProperties(type).Select(p => p.GetCustomAttribute<KeyAttribute>()!.StringKey!).ToArray();
            Assert.That(written, Is.EquivalentTo(declared), $"{type.Name}: its formatter must write exactly the [Key] members");

            var back = MessagePackSerializer.Deserialize(type, bytes, CultNetSchemaMessageSerialization.Options);
            foreach (var property in KeyedProperties(type))
                Assert.That(JsonSerializer.Serialize(property.GetValue(back)), Is.EqualTo(JsonSerializer.Serialize(property.GetValue(instance))),
                    $"{type.Name}.{property.Name} was not read back by its formatter");
        }

        private static CultNetSchemaCatalogResponseMessage VectorResponse() => new()
        {
            MessageId = "catalog-members-vector",
            Schemas = new[]
            {
                new CultNetSchemaDescriptor
                {
                    SchemaId = "sha256:9d0bc9aebc3619b07aabf564f98667afde41444c1b866661d777687d443608dc",
                    Kind = "document_payload",
                    SchemaVersion = "tests.citer.v1",
                    DocumentType = "tests.citer",
                    Title = "tests.citer",
                    WireContracts = new[] { CultNetWireContracts.SchemaV0 },
                    ContentHash = "sha256:ff35f3d9d6de3f1066b9369e73fe6c7648e88368d18efc2275c994730cd84cff",
                    Members = new[]
                    {
                        new CultNetSchemaMember { Slot = 0, Name = "Id", Type = "string", IsName = true, IndexAlias = "id" },
                        new CultNetSchemaMember { Slot = 1, Name = "Targets", Type = "ref[]", IsReference = true, IsMany = true, TargetSchemaName = "tests.leaf" },
                        new CultNetSchemaMember { Slot = 7, Name = "Mass", Type = "double" }
                    }
                },
                new CultNetSchemaDescriptor
                {
                    SchemaId = "sha256:ff35f3d9d6de3f1066b9369e73fe6c7648e88368d18efc2275c994730cd84cff",
                    Kind = "document_payload",
                    SchemaVersion = "tests.leaf.v1",
                    DocumentType = "tests.leaf",
                    Title = "tests.leaf",
                    WireContracts = new[] { CultNetWireContracts.SchemaV0 },
                    ContentHash = "sha256:abc",
                    Members = Array.Empty<CultNetSchemaMember>()
                }
            }
        };

        private static string VectorPath()
        {
            var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "CultLib.sln")))
                directory = directory.Parent;
            var root = directory?.FullName ?? throw new InvalidOperationException("CultLib.sln was not found above the test directory.");
            return Path.Combine(root, "contracts", "cultnet", "interop", "schema-catalog-members.cs-written.msgpack");
        }

        [Test]
        public void WriteSchemaCatalogMembersVector()
        {
            if (Environment.GetEnvironmentVariable("CULTNET_WRITE_VECTORS") != "1")
                Assert.Ignore("Set CULTNET_WRITE_VECTORS=1 to (re)write the committed vector file.");
            File.WriteAllBytes(VectorPath(), CultNetSchemaMessageSerialization.Serialize(VectorResponse()));
        }

        [Test]
        public void CommittedSchemaCatalogMembersVectorMatchesAFreshSerialization()
        {
            var committed = File.ReadAllBytes(VectorPath());
            Assert.That(committed, Is.EqualTo(CultNetSchemaMessageSerialization.Serialize(VectorResponse())),
                "the committed bytes drifted from the reference serializer");
            var decoded = CultNetSchemaMessageSerialization.Deserialize<CultNetSchemaCatalogResponseMessage>(committed);
            Assert.That(decoded.Schemas[0].Members!.Select(m => m.Name), Is.EqualTo(new[] { "Id", "Targets", "Mass" }));
        }
    }
}
