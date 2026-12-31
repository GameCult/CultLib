#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using CultgenParity.Contract;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using NUnit.Framework;

namespace CultgenParity.Tests
{
    public sealed class ParityTests
    {
        private static readonly CultDocumentRegistry Registry = CultDocumentRegistry.ForTypes(new[]
        {
            typeof(ParityDocument),
            typeof(CommandResult),
            typeof(ValidatedDoc),
        });

        private static readonly MessagePackSerializerOptions ContractOptions =
            CultDocumentMessagePackSerialization.OptionsFor(typeof(ParityDocument).Assembly);

        private static string ParityRoot()
        {
            for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "tools", "cultgen", "parity");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new DirectoryNotFoundException("tools/cultgen/parity not found above test directory.");
        }

        private static byte[] ReadVector(string name)
        {
            var path = Path.Combine(ParityRoot(), "vectors", name);
            Assert.That(File.Exists(path), Is.True, $"missing vector {path}");
            return File.ReadAllBytes(path);
        }

        private static ParityDocument CanonicalParityDoc() => new(
            id: "surface_main",
            seq: 7,
            pct: 85,
            cap: 1000,
            count: 42,
            weight: 1.5,
            font: "JetBrainsMono",
            keyChar: "\U0001D11E",
            channel: 200,
            raw: new byte[] { 0x01, 0x02, 0xfe, 0xff },
            optRaw: new byte[] { 0xaa, 0xbb },
            select: new SelectNode(new Bind("root.title")),
            arg: new ArgValueBind("arg.path"),
            floatVal: new FloatValConst(2.25),
            labelVal: new LabelValUnset(),
            root: new ParityNodeBranch(
                new ParityNodeLeaf("inner"),
                ImmutableArray.Create<ParityNode>(
                    new ParityNodeLeaf("c0"),
                    new ParityNodeBranch(null, ImmutableArray<ParityNode>.Empty))),
            tags: new List<string> { "alpha", "beta" },
            outcomes: ImmutableArray.Create<Outcome>(
                new PendingOutcome("wait"),
                new OutcomeCompleted(9, true),
                new OutcomeCancelled()),
            shortcuts: ImmutableArray.Create("ctrl+s"));

        private static CommandResult CanonicalResult() => CommandResult.Completed(
            new CommandInvocation("inv-42", 3),
            3,
            9_007_199_254_740_995L,
            true);

        private static ValidatedDoc CanonicalValidatedDoc() =>
            new("valid-doc", new byte[] { 0x10, 0x20, 0x30 }, null);

        private static OutcomeBatch CanonicalBatch() => new(new List<Outcome>
        {
            new PendingOutcome("p"),
            new OutcomeCancelled(),
        });

        private static ParityDomainException? UnwrapDomainException(Exception ex)
        {
            for (var cur = ex; cur != null; cur = cur.InnerException!)
            {
                if (cur is ParityDomainException domain)
                {
                    return domain;
                }

                if (cur.InnerException == null)
                {
                    break;
                }
            }

            return null;
        }

        [Test]
        public void CanonicalFixtures_AreByteIdenticalWithRustAndRoundtrip()
        {
            var doc = CanonicalParityDoc();
            var docBytes = CultDocumentMessagePackSerialization.SerializeUntyped(doc, typeof(ParityDocument), Registry);
            Assert.That(Convert.ToHexString(docBytes), Is.EqualTo(Convert.ToHexString(ReadVector("canonical-parity.msgpack"))));
            var decodedDoc = (ParityDocument)CultDocumentMessagePackSerialization.DeserializeUntyped(
                typeof(ParityDocument),
                ReadVector("canonical-parity.msgpack"),
                Registry);
            Assert.That(decodedDoc.Id, Is.EqualTo("surface_main"));
            Assert.That(decodedDoc.KeyChar, Is.EqualTo("\U0001D11E"));
            Assert.That(decodedDoc.Raw.ToArray(), Is.EqualTo(new byte[] { 0x01, 0x02, 0xfe, 0xff }));
            Assert.That(decodedDoc.OptRaw!.Value.ToArray(), Is.EqualTo(new byte[] { 0xaa, 0xbb }));
            Assert.That(decodedDoc.Shortcuts.ToArray(), Is.EqualTo(new[] { "ctrl+s" }));

            var res = CanonicalResult();
            Assert.That(res.RecordKey, Is.EqualTo("inv-42:3"));
            var resBytes = CultDocumentMessagePackSerialization.SerializeUntyped(res, typeof(CommandResult), Registry);
            Assert.That(Convert.ToHexString(resBytes), Is.EqualTo(Convert.ToHexString(ReadVector("canonical-result.msgpack"))));
            var decodedRes = (CommandResult)CultDocumentMessagePackSerialization.DeserializeUntyped(
                typeof(CommandResult),
                ReadVector("canonical-result.msgpack"),
                Registry);
            Assert.That(decodedRes.InvocationId, Is.EqualTo("inv-42"));
            Assert.That(decodedRes.Seq, Is.EqualTo(3));
            Assert.That(((OutcomeCompleted)decodedRes.Outcome).SourceVersion, Is.EqualTo(9_007_199_254_740_995L));

            ValidatedDoc.ValidateCallCount = 0;
            var vdoc = CanonicalValidatedDoc();
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(1));
            var vdocBytes = CultDocumentMessagePackSerialization.SerializeUntyped(vdoc, typeof(ValidatedDoc), Registry);
            Assert.That(Convert.ToHexString(vdocBytes), Is.EqualTo(Convert.ToHexString(ReadVector("canonical-validated.msgpack"))));

            ValidatedDoc.ValidateCallCount = 0;
            var decodedVdoc = (ValidatedDoc)CultDocumentMessagePackSerialization.DeserializeUntyped(
                typeof(ValidatedDoc),
                ReadVector("canonical-validated.msgpack"),
                Registry);
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(1), "Validate() must run exactly once on decode");
            Assert.That(decodedVdoc.Title, Is.EqualTo("valid-doc"));
            Assert.That(decodedVdoc.Payload.ToArray(), Is.EqualTo(new byte[] { 0x10, 0x20, 0x30 }));
            Assert.That(decodedVdoc.Extra, Is.Null);

            var batch = CanonicalBatch();
            var batchBytes = MessagePackSerializer.Serialize(batch, ContractOptions);
            Assert.That(Convert.ToHexString(batchBytes), Is.EqualTo(Convert.ToHexString(ReadVector("canonical-batch.msgpack"))));
            var decodedBatch = MessagePackSerializer.Deserialize<OutcomeBatch>(ReadVector("canonical-batch.msgpack"), ContractOptions);
            Assert.That(decodedBatch.Outcomes.Count, Is.EqualTo(2));
            Assert.That(decodedBatch.Outcomes[1], Is.InstanceOf<OutcomeCancelled>());
        }

        [Test]
        public void ExportedTypeNamesAndCatalogMembers_MatchGeneratedParityFiles()
        {
            var expectedTypes = File.ReadAllLines(Path.Combine(ParityRoot(), "parity", "type-names.txt"))
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToArray();
            var actualTypes = typeof(ParityDocument).Assembly
                .GetExportedTypes()
                .Where(t => t.Namespace == "CultgenParity.Contract")
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            Assert.That(actualTypes, Is.EqualTo(expectedTypes));

            var tsvLines = File.ReadAllLines(Path.Combine(ParityRoot(), "parity", "catalog-members.tsv"))
                .Skip(1)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.Split('\t'))
                .GroupBy(cols => cols[0])
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(c => (Slot: int.Parse(c[3]), MemberName: c[4], TypeName: c[5])).ToArray());

            foreach (var docType in new[] { typeof(ParityDocument), typeof(CommandResult), typeof(ValidatedDoc) })
            {
                var attr = docType.GetCustomAttribute<CultDocumentAttribute>()!;
                var typeId = attr.SchemaName.Replace(".v1", string.Empty);
                var descriptor = Registry.GetRequired(docType);
                var actual = descriptor.ToCatalogEntry().Members
                    .Select(m => (m.Slot, m.MemberName, m.TypeName))
                    .ToArray();
                Assert.That(actual, Is.EqualTo(tsvLines[typeId]), $"catalog mismatch for {docType.Name}");
            }
        }

        [Test]
        public void FactoryOnly_CommandResult_HasZeroPublicCtorsOnePrivateCtorAndNullGuard()
        {
            var t = typeof(CommandResult);
            Assert.That(t.GetConstructors(BindingFlags.Public | BindingFlags.Instance), Is.Empty);
            var privateCtors = t.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(privateCtors.Length, Is.EqualTo(1));
            Assert.That(privateCtors[0].IsPrivate, Is.True);
            Assert.That(privateCtors[0].IsDefined(typeof(SerializationConstructorAttribute)), Is.True);

            var recordKeyProp = t.GetProperty(nameof(CommandResult.RecordKey))!;
            Assert.That(recordKeyProp.IsDefined(typeof(IgnoreMemberAttribute)), Is.True);

            var ex = Assert.Throws<ParityDomainException>(() => CommandResult.Pending(null!, 1, "m"))!;
            Assert.That(ex.Domain, Is.EqualTo("Invocation"));
            Assert.That(ex.Message, Does.Contain("present"));
        }

        [Test]
        public void UnifiedCallbackReceiver_ChecksNilBytesBeforeValidate_AndNeverDoubleCalls()
        {
            // Case 1: nil non-optional bytes on ValidatedPayload (CultSlots)
            ValidatedPayload.ValidateCallCount = 0;
            var nilPayload = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc0, 0xc0 };
            var ex1 = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(nilPayload, ContractOptions))!;
            var dom1 = UnwrapDomainException(ex1);
            Assert.That(dom1, Is.Not.Null);
            Assert.That(dom1!.Domain, Is.EqualTo("Raw"));
            Assert.That(dom1.Message, Does.Contain("present"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(0), "Validate() must NOT run on nil bytes");

            // Case 2: valid decode calls Validate() exactly once
            ValidatedPayload.ValidateCallCount = 0;
            var validPayloadBytes = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x02, 0x01, 0x02, 0xc0 };
            var decodedVp = MessagePackSerializer.Deserialize<ValidatedPayload>(validPayloadBytes, ContractOptions);
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1));
            Assert.That(decodedVp.Label, Is.EqualTo("ok"));
            Assert.That(decodedVp.Raw.ToArray(), Is.EqualTo(new byte[] { 0x01, 0x02 }));

            // Case 3: nil non-optional bytes on ValidatedDoc (DatabaseEntry)
            ValidatedDoc.ValidateCallCount = 0;
            var ex2 = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ValidatedDoc), nilPayload, Registry))!;
            var dom2 = UnwrapDomainException(ex2);
            Assert.That(dom2, Is.Not.Null);
            Assert.That(dom2!.Domain, Is.EqualTo("Payload"));
            Assert.That(dom2.Message, Does.Contain("present"));
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(0));

            // Case 4: forbidden label runs Validate() once and throws ParityDomainException
            ValidatedPayload.ValidateCallCount = 0;
            var forbiddenBytes = new byte[] { 0x93, 0xa9, (byte)'f', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'d', (byte)'d', (byte)'e', (byte)'n', 0xc4, 0x01, 0x05, 0xc0 };
            var ex3 = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(forbiddenBytes, ContractOptions))!;
            Assert.That(UnwrapDomainException(ex3)!.Domain, Is.EqualTo("ValidatedPayload"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1));

            // Case 5: write-side validation
            Assert.Throws<ParityDomainException>(() => new ValidatedPayload("forbidden", new byte[] { 1 }, null));
            Assert.Throws<ParityDomainException>(() => new ValidatedDoc("ok", Array.Empty<byte>(), null));
        }

        [Test]
        public void AllDomainsTrailingDefaultsAndNegativeWireProbes_AreEnforced()
        {
            // Domain checks
            Assert.That(Assert.Throws<ParityDomainException>(() => new Bind(null!))!.Domain, Is.EqualTo("Path"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new CommandInvocation("i", 0))!.Domain, Is.EqualTo("Seq"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new OutcomeCompleted(-1, false))!.Domain, Is.EqualTo("NonNegCount"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new FloatValConst(double.NaN))!.Domain, Is.EqualTo("FiniteWeight"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new LabelValConst("a.b"))!.Domain, Is.EqualTo("Segment"));

            // CharKey manual UTF-16 surrogate checks on netstandard2.1
            var validDoc = CanonicalParityDoc();
            var shortDoc = new ParityDocument(
                validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                validDoc.Font, "\U0001D11E", validDoc.Channel, validDoc.Raw, validDoc.OptRaw, validDoc.Select,
                validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes);
            Assert.That(shortDoc.Shortcuts.IsEmpty, Is.True);

            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ParityDocument(
                    validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                    validDoc.Font, "\ud800", validDoc.Channel, validDoc.Raw, validDoc.OptRaw, validDoc.Select,
                    validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes))!.Domain,
                Is.EqualTo("CharKey"));
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ParityDocument(
                    validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                    validDoc.Font, "ab", validDoc.Channel, validDoc.Raw, validDoc.OptRaw, validDoc.Select,
                    validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes))!.Domain,
                Is.EqualTo("CharKey"));

            // Nullable trailing default (= null)
            var probe = new DefaultProbe("tag");
            Assert.That(probe.Hint, Is.Null);
            var truncatedProbe = MessagePackSerializer.Serialize(new object[] { "tag" }, ContractOptions);
            var decodedProbe = MessagePackSerializer.Deserialize<DefaultProbe>(truncatedProbe, ContractOptions);
            Assert.That(decodedProbe.Tag, Is.EqualTo("tag"));
            Assert.That(decodedProbe.Hint, Is.Null);

            // Reject [1, 2] array in bytes & bytes?
            var arrayInReq = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0x92, 0x01, 0x02, 0xc0 };
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(arrayInReq, ContractOptions));

            var arrayInOpt = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x01, 0x05, 0x92, 0x01, 0x02 };
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(arrayInOpt, ContractOptions));

            // Unknown arm key (99)
            var unknownArm = MessagePackSerializer.Serialize(new object[] { 99, new object[] { "x" } }, ContractOptions);
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<Outcome>(unknownArm, ContractOptions));

            // Null inside List<Outcome>
            var nullInBatch = new byte[] { 0x91, 0x91, 0xc0 };
            var batchEx = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<OutcomeBatch>(nullInBatch, ContractOptions))!;
            Assert.That(UnwrapDomainException(batchEx)!.Domain, Is.EqualTo("Outcomes"));

            // Depth 257 payload refused
            var depth257 = new List<byte>();
            for (var i = 0; i < 257; i++) depth257.Add(0x91);
            depth257.Add(0xc0);
            Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ParityDocument), depth257.ToArray(), Registry));
        }
    }
}
