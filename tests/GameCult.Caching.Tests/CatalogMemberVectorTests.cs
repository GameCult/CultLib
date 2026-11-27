#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using NUnit.Framework;

namespace GameCult.Caching.Tests
{
    [MessagePackObject]
    public sealed class CatalogMemberMark
    {
        [Key(0)] public string Label = string.Empty;
        [Key(1)] public int Weight;
        [Key(2)] [CultElementId] public string Id = string.Empty;
    }

    [Union(0, typeof(CatalogMemberTextArm))]
    [Union(1, typeof(CatalogMemberCountArm))]
    public abstract class CatalogMemberArm { }

    [MessagePackObject]
    public sealed class CatalogMemberTextArm : CatalogMemberArm
    {
        [Key(0)] public string Text = string.Empty;
        [Key(1)] [CultElementId] public string Id = string.Empty;
    }

    [MessagePackObject]
    public sealed class CatalogMemberCountArm : CatalogMemberArm
    {
        [Key(0)] public int Count;
        [Key(1)] [CultElementId] public string Id = string.Empty;
    }

    public enum CatalogMemberKind
    {
        Plain = 0,
        Fancy = 2,
    }

    [CultDocument("tests.catalog_members", "tests.catalog_members.v1")]
    [MessagePackObject]
    public sealed class CatalogMembersDocument
    {
        [Key(0)] [CultName] public string Title = string.Empty;
        [Key(1)] [CultIndex("sku")] public string Sku = string.Empty;
        [Key(2)] public int Count;
        [Key(3)] public ulong Total;
        [Key(4)] public double Ratio;
        [Key(5)] public float Scale;
        [Key(6)] public bool Flag;
        [Key(7)] public int? MaybeCount;
        [Key(8)] public string? Note;
        [Key(9)] public List<string> Tags = new();
        [Key(10)] public string[] Labels = Array.Empty<string>();
        [Key(11)] public byte[] Raw = Array.Empty<byte>();
        [Key(12)] public List<byte[]> Chunks = new();
        [Key(13)] public Dictionary<string, int> Weights = new();
        [Key(14)] public CatalogMemberMark Mark = new();
        [Key(15)] public CatalogMemberArm? Arm;
        // Slot 16 is a gap.
        [Key(17)] public long Late;
        [Key(18)] public List<CatalogMemberMark> Items = new();
        [Key(19)] public CatalogMemberMark[] Marks = Array.Empty<CatalogMemberMark>();
        [Key(20)] public Dictionary<string, CatalogMemberMark> ByLabel = new();
        [Key(21)] public CatalogMemberMark? MaybeMark;
        [Key(22)] public List<CatalogMemberArm> Arms = new();
        [Key(23)] public List<List<int>> Grid = new();
        [Key(24)] public Dictionary<int, string> ByNumber = new();
        [Key(25)] public CatalogMemberKind Kind;
        [Key(26)] public Guid Ident;
        [Key(27)] public DateTime When;
        [Key(28)] public decimal Price;
        // The Rust counterpart is a field type no C# name describes (variants:ruling:rs-member-unnamed-object-fallback): the row is System.Object.
        [Key(29)] public object? Opaque;
    }

    // tests/vectors/catalog-members (variants:ruling:rs-catalog-member-rows-every-member): a record holding a value in every
    // member shape, in two stores. csharp-members-store.cc is written by this reference, under CULTCACHE_WRITE_VECTORS=1, and
    // carries one catalog row per member; every other run compares its bytes. rust-members-empty-store.cc is written by
    // cultcache-rs as it stood at e503edf2, whose catalog entry holds members [], and is never regenerated; it is only read.
    public class CatalogMemberVectorTests
    {
        private const string Vector = "catalog-members";

        private static readonly CultDocumentRegistry Registry = CultDocumentRegistry.ForTypes(new[] { typeof(CatalogMembersDocument) });

        private static CatalogMembersDocument Expected() => new()
        {
            Title = "Brass lantern",
            Sku = "LAN-0042",
            Count = -7,
            Total = 10_000_000_000UL,
            Ratio = 0.25,
            Scale = 1.5f,
            Flag = true,
            MaybeCount = 3,
            Note = "handle with care",
            Tags = new List<string> { "fragile", "lit" },
            Labels = new[] { "a", "b", "c" },
            Raw = new byte[] { 0, 1, 2, 254, 255 },
            Chunks = new List<byte[]> { new byte[] { 9, 8 }, new byte[] { 7 } },
            Weights = new Dictionary<string, int> { ["brass"] = 12, ["glass"] = 3 },
            Mark = new CatalogMemberMark { Label = "stamp", Weight = 5, Id = "0000000000a0" },
            Arm = new CatalogMemberCountArm { Count = 21, Id = "0000000000a1" },
            Late = -9_000_000_000L,
            Items = new List<CatalogMemberMark> { new() { Label = "i0", Weight = 1, Id = "0000000000b0" }, new() { Label = "i1", Weight = 2, Id = "0000000000b1" } },
            Marks = new[] { new CatalogMemberMark { Label = "m0", Weight = 3, Id = "0000000000c0" } },
            ByLabel = new Dictionary<string, CatalogMemberMark> { ["x"] = new() { Label = "bx", Weight = 4, Id = "0000000000d0" }, ["y"] = new() { Label = "by", Weight = 5, Id = "0000000000d1" } },
            MaybeMark = new CatalogMemberMark { Label = "maybe", Weight = 6, Id = "0000000000e0" },
            Arms = new List<CatalogMemberArm> { new CatalogMemberTextArm { Text = "t", Id = "0000000000f0" }, new CatalogMemberCountArm { Count = 8, Id = "0000000000f1" } },
            Grid = new List<List<int>> { new() { 1, 2 }, new() { 3 } },
            ByNumber = new Dictionary<int, string> { [-1] = "neg", [7] = "seven" },
            Kind = CatalogMemberKind.Fancy,
            Ident = new Guid("00112233-4455-6677-8899-aabbccddeeff"),
            When = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
            Price = 12.50m,
            Opaque = "opaque",
        };

        private static void AssertEqualToExpected(CatalogMembersDocument? actual)
        {
            var expected = Expected();
            Assert.That(actual, Is.Not.Null);
            Assert.That(actual!.Title, Is.EqualTo(expected.Title));
            Assert.That(actual.Sku, Is.EqualTo(expected.Sku));
            Assert.That(actual.Count, Is.EqualTo(expected.Count));
            Assert.That(actual.Total, Is.EqualTo(expected.Total));
            Assert.That(actual.Ratio, Is.EqualTo(expected.Ratio));
            Assert.That(actual.Scale, Is.EqualTo(expected.Scale));
            Assert.That(actual.Flag, Is.EqualTo(expected.Flag));
            Assert.That(actual.MaybeCount, Is.EqualTo(expected.MaybeCount));
            Assert.That(actual.Note, Is.EqualTo(expected.Note));
            Assert.That(actual.Tags, Is.EqualTo(expected.Tags));
            Assert.That(actual.Labels, Is.EqualTo(expected.Labels));
            Assert.That(actual.Raw, Is.EqualTo(expected.Raw));
            Assert.That(actual.Chunks, Is.EqualTo(expected.Chunks));
            Assert.That(actual.Weights, Is.EquivalentTo(expected.Weights));
            Assert.That(actual.Mark.Label, Is.EqualTo(expected.Mark.Label));
            Assert.That(actual.Mark.Weight, Is.EqualTo(expected.Mark.Weight));
            Assert.That(actual.Arm, Is.TypeOf<CatalogMemberCountArm>());
            Assert.That(((CatalogMemberCountArm)actual.Arm!).Count, Is.EqualTo(21));
            Assert.That(actual.Late, Is.EqualTo(expected.Late));
            Assert.That(actual.Items.Select(m => (m.Label, m.Weight)), Is.EqualTo(expected.Items.Select(m => (m.Label, m.Weight))));
            Assert.That(actual.Marks.Select(m => (m.Label, m.Weight)), Is.EqualTo(expected.Marks.Select(m => (m.Label, m.Weight))));
            Assert.That(actual.ByLabel.Select(p => (p.Key, p.Value.Label, p.Value.Weight)), Is.EqualTo(expected.ByLabel.Select(p => (p.Key, p.Value.Label, p.Value.Weight))));
            Assert.That(actual.MaybeMark!.Label, Is.EqualTo("maybe"));
            Assert.That(actual.Arms.Select(a => a.GetType()), Is.EqualTo(new[] { typeof(CatalogMemberTextArm), typeof(CatalogMemberCountArm) }));
            Assert.That(((CatalogMemberTextArm)actual.Arms[0]).Text, Is.EqualTo("t"));
            Assert.That(((CatalogMemberCountArm)actual.Arms[1]).Count, Is.EqualTo(8));
            Assert.That(actual.Grid, Is.EqualTo(expected.Grid));
            Assert.That(actual.ByNumber, Is.EquivalentTo(expected.ByNumber));
            Assert.That(actual.Kind, Is.EqualTo(expected.Kind));
            Assert.That(actual.Ident, Is.EqualTo(expected.Ident));
            Assert.That(actual.When, Is.EqualTo(expected.When));
            Assert.That(actual.Price, Is.EqualTo(expected.Price));
            Assert.That(actual.Opaque, Is.EqualTo("opaque"));
        }

        private static byte[] StoreBytes()
        {
            var directory = Path.Combine(Path.GetTempPath(), $"cultlib-cmv-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "store.cc");
                using (var cache = CultCacheMessagePack.Create(path, new CultCacheOpenOptions { Registry = Registry, StoreFlushOnDispose = true }))
                {
                    cache.Clock = () => VectorFiles.StoredAt;
                    cache.UpsertAsync(typeof(CatalogMembersDocument), Expected(), new CultRecordKey("m:1")).GetAwaiter().GetResult();
                    cache.FlushAsync().GetAwaiter().GetResult();
                }

                return File.ReadAllBytes(path);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static CatalogMembersDocument? ReadM1(string name, out CultSchemaMigrationReport[] reports)
        {
            var directory = Path.Combine(Path.GetTempPath(), $"cultlib-cmr-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "store.cc");
                File.WriteAllBytes(path, VectorFiles.Committed(Vector, name));
                var store = new SingleFileMessagePackBackingStore(path);
                using var cache = new CultCache();
                cache.AddBackingStore(store);
                cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();
                reports = store.LastSchemaMigrationReports.ToArray();
                return cache.Get<CatalogMembersDocument>(new CultRecordKey("m:1"));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        // The expected catalog rows, one table every runtime reads (members.json): [slot, member, typeName, isReference, isMany, targetSchemaName, isName, indexAlias].
        private static List<object?[]> ExpectedRows()
        {
            using var document = System.Text.Json.JsonDocument.Parse(VectorFiles.Committed(Vector, "members.json"));
            return document.RootElement.EnumerateArray().Select(row => new object?[]
            {
                row[0].GetInt32(), row[1].GetString(), row[2].GetString(), row[3].GetBoolean(), row[4].GetBoolean(),
                row[5].ValueKind == System.Text.Json.JsonValueKind.Null ? null : row[5].GetString(), row[6].GetBoolean(),
                row[7].ValueKind == System.Text.Json.JsonValueKind.Null ? null : row[7].GetString(),
            }).ToList();
        }

        private static List<object?[]> CatalogRows(string name)
        {
            var snapshot = CultDocumentMessagePackSerialization.DeserializeSnapshot(VectorFiles.Committed(Vector, name));
            return snapshot.SchemaCatalog.Single().Members
                .Select(m => new object?[] { m.Slot, m.MemberName, m.TypeName, m.IsReference, m.IsMany, m.TargetSchemaName, m.IsName, m.IndexAlias })
                .ToList();
        }

        [Test]
        public void TheCSharpStoreIsTheReferencesBytesAndReadsBack()
        {
            VectorFiles.Check(Vector, "csharp-members-store.cc", StoreBytes());
            AssertEqualToExpected(ReadM1("csharp-members-store.cc", out var reports));
            Assert.That(reports.SelectMany(report => report.Warnings), Is.Empty);
        }

        [Test]
        public void TheCSharpStoreCatalogHoldsEveryRowOfTheSharedTable()
        {
            var expected = ExpectedRows();
            Assert.That(expected, Has.Count.EqualTo(29));
            var actual = CatalogRows("csharp-members-store.cc");
            Assert.That(actual, Has.Count.EqualTo(expected.Count));
            for (var i = 0; i < expected.Count; i++) Assert.That(actual[i], Is.EqualTo(expected[i]), "row " + i);
        }

        [Test]
        public void TheRustStoreCatalogHoldsNoRows()
        {
            Assert.That(CatalogRows("rust-members-empty-store.cc"), Is.Empty);
        }

        [Test]
        public void MembersEmptyRustStoreStillLoads()
        {
            AssertEqualToExpected(ReadM1("rust-members-empty-store.cc", out var reports));
            // The reader loads a members-[] entry with warnings and no refusal. Counts per code, with the reason for each:
            //  compatible_schema_id_drift (1): the Rust entry's id is its schema name, not the fingerprint this type derives.
            //  content_hash_drift (1): the Rust entry's content hash is the schema name too, not the hash of the local canonical schema.
            //  defaulted_missing_slot (29): the entry lists no members, so each of this type's 29 members is absent from the persisted schema.
            var warnings = reports.SelectMany(report => report.Warnings).GroupBy(warning => warning.Code).ToDictionary(group => group.Key, group => group.Count());
            Assert.That(warnings, Is.EquivalentTo(new Dictionary<string, int>
            {
                ["compatible_schema_id_drift"] = 1,
                ["content_hash_drift"] = 1,
                ["defaulted_missing_slot"] = 29,
            }));
        }

        [Test]
        public void RustWrittenStoreReadsWithItsRows()
        {
            // A Rust-written store with member rows loads typed with no refusal. Only the two id/hash drifts remain (the Rust entry's id and
            // content hash are the schema name); the members-[] store adds defaulted_missing_slot x29, which the rows remove.
            AssertEqualToExpected(ReadM1("rust-members-store.cc", out var reports));
            var warnings = reports.SelectMany(report => report.Warnings).GroupBy(warning => warning.Code).ToDictionary(group => group.Key, group => group.Count());
            Assert.That(warnings, Is.EquivalentTo(new Dictionary<string, int>
            {
                ["compatible_schema_id_drift"] = 1,
                ["content_hash_drift"] = 1,
            }));
            var expected = ExpectedRows();
            var actual = CatalogRows("rust-members-store.cc");
            Assert.That(actual, Has.Count.EqualTo(expected.Count));
            for (var i = 0; i < expected.Count; i++) Assert.That(actual[i], Is.EqualTo(expected[i]), "row " + i);
        }
    }
}
