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
            typeof(ValidatedResult),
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
            optTags: new List<string> { "t0", "t1" },
            shortcuts: ImmutableArray.Create("ctrl+s"),
            retries: 77,
            tagLabel: "custom",
            optNote: "note");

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
            Assert.That(decodedDoc.OptTags, Is.EqualTo(new[] { "t0", "t1" }));
            Assert.That(decodedDoc.Shortcuts.ToArray(), Is.EqualTo(new[] { "ctrl+s" }));
            Assert.That(decodedDoc.Retries, Is.EqualTo(77));
            Assert.That(decodedDoc.TagLabel, Is.EqualTo("custom"));
            Assert.That(decodedDoc.OptNote, Is.EqualTo("note"));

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

            ValidatedResult.ValidateCallCount = 0;
            var vres = ValidatedResult.Ok(new CommandInvocation("vr-1", 5), 5, "ready");
            Assert.That(ValidatedResult.ValidateCallCount, Is.EqualTo(1));
            Assert.That(vres.RecordKey, Is.EqualTo("vr-1:5"));
            var vresBytes = CultDocumentMessagePackSerialization.SerializeUntyped(vres, typeof(ValidatedResult), Registry);
            Assert.That(Convert.ToHexString(vresBytes), Is.EqualTo(Convert.ToHexString(ReadVector("canonical-validated-result.msgpack"))));
            ValidatedResult.ValidateCallCount = 0;
            var decodedVres = (ValidatedResult)CultDocumentMessagePackSerialization.DeserializeUntyped(
                typeof(ValidatedResult),
                ReadVector("canonical-validated-result.msgpack"),
                Registry);
            Assert.That(ValidatedResult.ValidateCallCount, Is.EqualTo(1), "FactoryOnly Validate() must run once on deserialize");
            Assert.That(decodedVres.InvocationId, Is.EqualTo("vr-1"));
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

            foreach (var docType in new[] { typeof(ParityDocument), typeof(CommandResult), typeof(ValidatedDoc), typeof(ValidatedResult) })
            {
                var attr = docType.GetCustomAttribute<CultDocumentAttribute>()!;
                var typeId = attr.SchemaName;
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
            // Case 1: wire 0xc0 (nil) on non-optional Bytes is rejected by __CultgenStrictBytesFormatter BEFORE Validate() runs;
            // wire 0xc4 0x00 (empty bin) decodes to ReadOnlyMemory<byte>.Empty and reaches Validate().
            ValidatedPayload.ValidateCallCount = 0;
            var nilPayload = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc0, 0xc0 };
            var nilEx1 = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(nilPayload, ContractOptions))!;
            Assert.That(nilEx1.ToString(), Does.Contain("Unexpected nil"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(0), "Validate() must NOT run on wire nil bytes");

            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ValidatedPayload("ok", (byte[])null!, null))!.Domain,
                Is.EqualTo("Raw"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(0), "Validate() must NOT run on null byte[]");
            var emptyWirePayload = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x00, 0xc0 };
            var ex1 = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(emptyWirePayload, ContractOptions))!;
            var dom1 = UnwrapDomainException(ex1);
            Assert.That(dom1, Is.Not.Null);
            Assert.That(dom1!.Domain, Is.EqualTo("ValidatedPayload"));
            Assert.That(dom1.Message, Does.Contain("not be empty"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1), "Validate() runs on empty ReadOnlyMemory<byte>");

            // Case 2: valid decode calls Validate() exactly once
            ValidatedPayload.ValidateCallCount = 0;
            var validPayloadBytes = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x02, 0x01, 0x02, 0xc0 };
            var decodedVp = MessagePackSerializer.Deserialize<ValidatedPayload>(validPayloadBytes, ContractOptions);
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1));
            Assert.That(decodedVp.Label, Is.EqualTo("ok"));
            Assert.That(decodedVp.Raw.ToArray(), Is.EqualTo(new byte[] { 0x01, 0x02 }));

            // Case 3: wire 0xc0 (nil) on ValidatedDoc (DatabaseEntry) is rejected before Validate(); null byte[] throws "Payload";
            // empty wire bin (0xc4 0x00) reaches Validate().
            ValidatedDoc.ValidateCallCount = 0;
            var nilEx2 = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ValidatedDoc), nilPayload, Registry))!;
            Assert.That(nilEx2.ToString(), Does.Contain("Unexpected nil"));
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(0), "Validate() must NOT run on wire nil bytes");

            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ValidatedDoc("ok", (byte[])null!, null))!.Domain,
                Is.EqualTo("Payload"));
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(0));
            var ex2 = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ValidatedDoc), emptyWirePayload, Registry))!;
            var dom2 = UnwrapDomainException(ex2);
            Assert.That(dom2, Is.Not.Null);
            Assert.That(dom2!.Domain, Is.EqualTo("ValidatedDoc"));
            Assert.That(dom2.Message, Does.Contain("not be empty"));
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(1));

            // Case 4: forbidden label runs Validate() once and throws ParityDomainException
            ValidatedPayload.ValidateCallCount = 0;
            var forbiddenBytes = new byte[] { 0x93, 0xa9, (byte)'f', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'d', (byte)'d', (byte)'e', (byte)'n', 0xc4, 0x01, 0x05, 0xc0 };
            var ex3 = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(forbiddenBytes, ContractOptions))!;
            Assert.That(UnwrapDomainException(ex3)!.Domain, Is.EqualTo("ValidatedPayload"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1));

            // Case 5: write-side validation (ctor, Create, ValidatedResult FactoryOnly + validate)
            Assert.Throws<ParityDomainException>(() => new ValidatedPayload("forbidden", new byte[] { 1 }, null));
            Assert.Throws<ParityDomainException>(() => new ValidatedDoc("ok", Array.Empty<byte>(), null));
            ValidatedPayload.ValidateCallCount = 0;
            var vpCreated = ValidatedPayload.Create("created", new byte[] { 7, 8 }, null);
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1));
            Assert.That(vpCreated.Raw.ToArray(), Is.EqualTo(new byte[] { 7, 8 }));
            ValidatedPayload.ValidateCallCount = 0;
            Assert.That(
                Assert.Throws<ParityDomainException>(() => ValidatedPayload.Create("ok", ReadOnlyMemory<byte>.Empty, null))!.Domain,
                Is.EqualTo("ValidatedPayload"));
            Assert.That(ValidatedPayload.ValidateCallCount, Is.EqualTo(1));

            ValidatedDoc.ValidateCallCount = 0;
            var vdCreated = ValidatedDoc.Create("created-doc", new byte[] { 9 }, null);
            Assert.That(ValidatedDoc.ValidateCallCount, Is.EqualTo(1));
            Assert.That(vdCreated.Payload.ToArray(), Is.EqualTo(new byte[] { 9 }));
            // Ascending slot order: slot 0 ("Title") must throw before slot 1 ("Payload")
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ValidatedDoc(null!, (byte[])null!, null))!.Domain,
                Is.EqualTo("Title"));
            Assert.That(
                Assert.Throws<ParityDomainException>(() => ValidatedDoc.Create(null!, default(ReadOnlyMemory<byte>), null))!.Domain,
                Is.EqualTo("Title"));

            ValidatedResult.ValidateCallCount = 0;
            Assert.That(
                Assert.Throws<ParityDomainException>(() => ValidatedResult.Ok(new CommandInvocation("forbidden", 1), 1, "m"))!.Domain,
                Is.EqualTo("ValidatedResult"));
            Assert.That(ValidatedResult.ValidateCallCount, Is.EqualTo(1));
            var badWireVres = new byte[] { 0x93, 0xa9, (byte)'f', (byte)'o', (byte)'r', (byte)'b', (byte)'i', (byte)'d', (byte)'d', (byte)'e', (byte)'n', 0x01, 0x92, 0xff, 0x90 };
            ValidatedResult.ValidateCallCount = 0;
            var vresWireEx = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ValidatedResult), badWireVres, Registry))!;
            Assert.That(UnwrapDomainException(vresWireEx)!.Domain, Is.EqualTo("ValidatedResult"));
            Assert.That(ValidatedResult.ValidateCallCount, Is.EqualTo(1));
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

            // CharKey manual UTF-16 surrogate checks + convenience overload omitting shortcuts + wire defaults
            var validDoc = CanonicalParityDoc();
            var shortDoc = new ParityDocument(
                validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                validDoc.Font, "\U0001D11E", validDoc.Channel, validDoc.Raw, validDoc.OptRaw, validDoc.Select,
                validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes,
                validDoc.OptTags);
            Assert.That(shortDoc.Shortcuts.IsEmpty, Is.True);
            Assert.That(shortDoc.Retries, Is.EqualTo(42));
            Assert.That(shortDoc.TagLabel, Is.EqualTo("anon"));
            Assert.That(shortDoc.OptNote, Is.Null);

            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ParityDocument(
                    validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                    validDoc.Font, "\ud800", validDoc.Channel, validDoc.Raw, validDoc.OptRaw, validDoc.Select,
                    validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes,
                    validDoc.OptTags))!.Domain,
                Is.EqualTo("CharKey"));
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new ParityDocument(
                    validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                    validDoc.Font, "ab", validDoc.Channel, validDoc.Raw, validDoc.OptRaw, validDoc.Select,
                    validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes,
                    validDoc.OptTags))!.Domain,
                Is.EqualTo("CharKey"));

            // M2: ParityDocument accepts ReadOnlyMemory<byte>.Empty / 0xc4 0x00 and rejects wire 0xc0 (nil)
            var emptyBinDoc = new ParityDocument(
                validDoc.Id, validDoc.Seq, validDoc.Pct, validDoc.Cap, validDoc.Count, validDoc.Weight,
                validDoc.Font, "\U0001D11E", validDoc.Channel, ReadOnlyMemory<byte>.Empty, null, validDoc.Select,
                validDoc.Arg, validDoc.FloatVal, validDoc.LabelVal, validDoc.Root, validDoc.Tags, validDoc.Outcomes,
                null);
            Assert.That(emptyBinDoc.Raw.ToArray(), Is.Empty);
            var emptyBinBytes = CultDocumentMessagePackSerialization.SerializeUntyped(emptyBinDoc, typeof(ParityDocument), Registry);
            var decodedEmptyBin = (ParityDocument)CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ParityDocument), emptyBinBytes, Registry);
            Assert.That(decodedEmptyBin.Raw.ToArray(), Is.Empty);
            Assert.That(decodedEmptyBin.OptTags, Is.Null);

            var fullArr = MessagePackSerializer.Deserialize<object?[]>(ReadVector("canonical-parity.msgpack"), MessagePack.Resolvers.ContractlessStandardResolver.Options);
            var nilRawArr = fullArr.ToArray();
            nilRawArr[9] = null;
            var nilRawBytes = MessagePackSerializer.Serialize(nilRawArr, MessagePack.Resolvers.ContractlessStandardResolver.Options);
            Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ParityDocument), nilRawBytes, Registry));

            // H1: Truncated ParityDocument array (20 elements = slots 0..19) fills wire defaults (retries=42, tag_label="anon", opt_note=null)
            var truncatedBytes = MessagePackSerializer.Serialize(fullArr.Take(20).ToArray(), MessagePack.Resolvers.ContractlessStandardResolver.Options);
            var decodedTrunc = (ParityDocument)CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ParityDocument), truncatedBytes, Registry);
            Assert.That(decodedTrunc.Retries, Is.EqualTo(42));
            Assert.That(decodedTrunc.TagLabel, Is.EqualTo("anon"));
            Assert.That(decodedTrunc.OptNote, Is.Null);

            // H1: Explicit nil (0xc0) in defaulted non-optional `tag_label` (slot 21) is STILL refused
            var nilTagArr = fullArr.ToArray();
            nilTagArr[21] = null;
            var nilTagBytes = MessagePackSerializer.Serialize(nilTagArr, MessagePack.Resolvers.ContractlessStandardResolver.Options);
            var nilTagEx = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ParityDocument), nilTagBytes, Registry))!;
            Assert.That(UnwrapDomainException(nilTagEx)!.Domain, Is.EqualTo("TagLabel"));

            // Nullable trailing default (= null)
            var probe = new DefaultProbe("tag");
            Assert.That(probe.Hint, Is.Null);
            var truncatedProbe = MessagePackSerializer.Serialize(new object[] { "tag" }, ContractOptions);
            var decodedProbe = MessagePackSerializer.Deserialize<DefaultProbe>(truncatedProbe, ContractOptions);
            Assert.That(decodedProbe.Tag, Is.EqualTo("tag"));
            Assert.That(decodedProbe.Hint, Is.Null);

            // M1: List<Bytes> and Option<ImmutableArray<Bytes>> roundtrip bin (including 0xc4 0x00 Empty) and reject [1, 2] array, nil list, & nil 0xc0 items
            var bbatch = new BytesBatch(new List<ReadOnlyMemory<byte>> { new byte[] { 1, 2 }, ReadOnlyMemory<byte>.Empty });
            var bbatchBytes = MessagePackSerializer.Serialize(bbatch, ContractOptions);
            var decodedBbatch = MessagePackSerializer.Deserialize<BytesBatch>(bbatchBytes, ContractOptions);
            Assert.That(decodedBbatch.Chunks.Count, Is.EqualTo(2));
            Assert.That(decodedBbatch.Chunks[0].ToArray(), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(decodedBbatch.Chunks[1].ToArray(), Is.Empty);
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<BytesBatch>(new byte[] { 0x91, 0x91, 0x92, 0x01, 0x02 }, ContractOptions));
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<BytesBatch>(new byte[] { 0x91, 0xc0 }, ContractOptions));
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<BytesBatch>(new byte[] { 0x91, 0x91, 0xc0 }, ContractOptions));
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new BytesBatch((List<ReadOnlyMemory<byte>>)null!))!.Domain,
                Is.EqualTo("Chunks"));

            // Option<ImmutableArray<Bytes>>: outer 0xc0 -> null, inner [0xc4 0x00] -> [Empty], inner [0xc0] -> throws
            var immNull = MessagePackSerializer.Deserialize<OptImmBatch>(new byte[] { 0x93, 0xc0, 0xc0, 0xc0 }, ContractOptions);
            Assert.That(immNull.OptChunks, Is.Null);
            var immEmptyElem = MessagePackSerializer.Deserialize<OptImmBatch>(new byte[] { 0x93, 0xc0, 0x91, 0xc4, 0x00, 0xc0 }, ContractOptions);
            Assert.That(immEmptyElem.OptChunks, Is.Not.Null);
            Assert.That(immEmptyElem.OptChunks!.Value.Length, Is.EqualTo(1));
            Assert.That(immEmptyElem.OptChunks!.Value[0].ToArray(), Is.Empty);
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<OptImmBatch>(new byte[] { 0x93, 0xc0, 0x91, 0xc0, 0xc0 }, ContractOptions));

            // Reject [1, 2] array in bytes & bytes?
            var arrayInReq = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0x92, 0x01, 0x02, 0xc0 };
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(arrayInReq, ContractOptions));

            var arrayInOpt = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x01, 0x05, 0x92, 0x01, 0x02 };
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<ValidatedPayload>(arrayInOpt, ContractOptions));

            // Option<Bytes> 0xc0 (nil) vs 0xc4 0x00 (empty bin): distinct on both decode and encode
            var optNilPayload = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x01, 0x05, 0xc0 };
            var decodedOptNil = MessagePackSerializer.Deserialize<ValidatedPayload>(optNilPayload, ContractOptions);
            Assert.That(decodedOptNil.Note, Is.Null);
            Assert.That(MessagePackSerializer.Serialize(decodedOptNil, ContractOptions), Is.EqualTo(optNilPayload));

            var optEmptyBinPayload = new byte[] { 0x93, 0xa2, (byte)'o', (byte)'k', 0xc4, 0x01, 0x05, 0xc4, 0x00 };
            var decodedOptEmpty = MessagePackSerializer.Deserialize<ValidatedPayload>(optEmptyBinPayload, ContractOptions);
            Assert.That(decodedOptEmpty.Note, Is.Not.Null);
            Assert.That(decodedOptEmpty.Note!.Value.Length, Is.EqualTo(0));
            Assert.That(MessagePackSerializer.Serialize(decodedOptEmpty, ContractOptions), Is.EqualTo(optEmptyBinPayload));

            // Unknown arm key (99)
            var unknownArm = MessagePackSerializer.Serialize(new object[] { 99, new object[] { "x" } }, ContractOptions);
            Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<Outcome>(unknownArm, ContractOptions));

            // Null inside List<Outcome>, List<string> (Tags), and ImmutableArray<Outcome> (Outcomes)
            var nullInBatch = new byte[] { 0x91, 0x91, 0xc0 };
            var batchEx = Assert.Throws<MessagePackSerializationException>(() =>
                MessagePackSerializer.Deserialize<OutcomeBatch>(nullInBatch, ContractOptions))!;
            Assert.That(UnwrapDomainException(batchEx)!.Domain, Is.EqualTo("Outcomes"));

            var nullTagDocArr = fullArr.ToArray();
            nullTagDocArr[16] = new object?[] { "ok", null };
            var nullTagDocEx = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(
                    typeof(ParityDocument),
                    MessagePackSerializer.Serialize(nullTagDocArr, MessagePack.Resolvers.ContractlessStandardResolver.Options),
                    Registry))!;
            Assert.That(UnwrapDomainException(nullTagDocEx)!.Domain, Is.EqualTo("Tags"));

            var nullOutcomeDocArr = fullArr.ToArray();
            nullOutcomeDocArr[17] = new object?[] { null };
            var nullOutcomeDocEx = Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(
                    typeof(ParityDocument),
                    MessagePackSerializer.Serialize(nullOutcomeDocArr, MessagePack.Resolvers.ContractlessStandardResolver.Options),
                    Registry))!;
            Assert.That(UnwrapDomainException(nullOutcomeDocEx)!.Domain, Is.EqualTo("Outcomes"));

            // Depth 257 payload refused
            var depth257 = new List<byte>();
            for (var i = 0; i < 257; i++) depth257.Add(0x91);
            depth257.Add(0xc0);
            Assert.Throws<MessagePackSerializationException>(() =>
                CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(ParityDocument), depth257.ToArray(), Registry));
        }

        [Test]
        public void G3_DocumentConsts_G5_SingletonsAndStructuralEquality_G9_PrintableAscii()
        {
            // G3: DocumentType / SchemaName / SchemaVersion consts match [CultDocument(DocumentType, SchemaVersion)]
            Assert.That(ParityDocument.DocumentType, Is.EqualTo("parity.document"));
            Assert.That(ParityDocument.SchemaName, Is.EqualTo("parity.document"));
            Assert.That(ParityDocument.SchemaVersion, Is.EqualTo("parity.document.v1"));
            Assert.That(CommandResult.DocumentType, Is.EqualTo("parity.command_result"));
            Assert.That(CommandResult.SchemaName, Is.EqualTo("parity.command_result"));
            Assert.That(CommandResult.SchemaVersion, Is.EqualTo("parity.command_result.v1"));
            Assert.That(ValidatedDoc.DocumentType, Is.EqualTo("parity.validated_doc"));
            Assert.That(ValidatedDoc.SchemaName, Is.EqualTo("parity.validated_doc"));
            Assert.That(ValidatedDoc.SchemaVersion, Is.EqualTo("parity.validated_doc.v1"));
            Assert.That(ValidatedResult.DocumentType, Is.EqualTo("parity.validated_result"));
            Assert.That(ValidatedResult.SchemaName, Is.EqualTo("parity.validated_result"));
            Assert.That(ValidatedResult.SchemaVersion, Is.EqualTo("parity.validated_result.v1"));
            var parityAttr = typeof(ParityDocument).GetCustomAttribute<CultDocumentAttribute>()!;
            Assert.That(parityAttr.SchemaName, Is.EqualTo(ParityDocument.DocumentType));
            Assert.That(parityAttr.SchemaVersion, Is.EqualTo(ParityDocument.SchemaVersion));

            // G5: Unit-arm static singletons on union base classes and == with fresh arm instances
            Assert.That(CursorIcon.Default == new CursorIconDefault(), Is.True);
            Assert.That(CursorIcon.Pointer == new CursorIconPointer(), Is.True);
            Assert.That(CursorIcon.Default != CursorIcon.Pointer, Is.True);
            Assert.That(CursorIcon.Pointer.GetHashCode(), Is.EqualTo(new CursorIconPointer().GetHashCode()));
            Assert.That(Outcome.Cancelled == new OutcomeCancelled(), Is.True);
            Assert.That(LabelVal.Unset == new LabelValUnset(), Is.True);
            Assert.That(PaintStop.None == new PaintStopNone(), Is.True);
            Assert.That(RgbaVal.Unset == new RgbaValUnset(), Is.True);

            // G5: Structural equality on records, collections, ReadOnlyMemory<byte>, and documents
            var c1 = new Rgba(10, 20, 30, 255);
            var c2 = new Rgba(10, 20, 30, 255);
            var c3 = new Rgba(10, 20, 31, 255);
            Assert.That(c1 == c2, Is.True);
            Assert.That(c1 != c3, Is.True);
            Assert.That(c1.Equals(c2), Is.True);
            Assert.That(c1.GetHashCode(), Is.EqualTo(c2.GetHashCode()));

            var vp1 = new ValidatedPayload("ok", new byte[] { 1, 2, 3 }, new byte[] { 9 });
            var vp2 = new ValidatedPayload("ok", new byte[] { 1, 2, 3 }, new byte[] { 9 });
            var vp3 = new ValidatedPayload("ok", new byte[] { 1, 2, 4 }, new byte[] { 9 });
            Assert.That(vp1 == vp2, Is.True);
            Assert.That(vp1 != vp3, Is.True);
            Assert.That(vp1.GetHashCode(), Is.EqualTo(vp2.GetHashCode()));

            var bb1 = new BytesBatch(new List<ReadOnlyMemory<byte>> { new byte[] { 1, 2 }, Array.Empty<byte>() });
            var bb2 = new BytesBatch(new List<ReadOnlyMemory<byte>> { new byte[] { 1, 2 }, Array.Empty<byte>() });
            var bb3 = new BytesBatch(new List<ReadOnlyMemory<byte>> { new byte[] { 1, 3 }, Array.Empty<byte>() });
            Assert.That(bb1 == bb2, Is.True);
            Assert.That(bb1 != bb3, Is.True);
            Assert.That(bb1.GetHashCode(), Is.EqualTo(bb2.GetHashCode()));

            var doc1 = CanonicalParityDoc();
            var doc2 = CanonicalParityDoc();
            Assert.That(doc1 == doc2, Is.True);
            Assert.That(doc1.Equals((object)doc2), Is.True);
            Assert.That(doc1.GetHashCode(), Is.EqualTo(doc2.GetHashCode()));

            var res1 = CanonicalResult();
            var res2 = CanonicalResult();
            Assert.That(res1 == res2, Is.True);
            Assert.That(res1.GetHashCode(), Is.EqualTo(res2.GetHashCode()));

            // G9: PrintableAsciiLen enforces 0x20..=0x7e and length bounds
            Assert.That(new AxisTag("wght").Tag, Is.EqualTo("wght"));
            Assert.That(new AxisTag(" ~").Tag, Is.EqualTo(" ~"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new AxisTag(""))!.Domain, Is.EqualTo("PrintableTag"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new AxisTag("0123456789abcdefX"))!.Domain, Is.EqualTo("PrintableTag"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new AxisTag("\x1fbad"))!.Domain, Is.EqualTo("PrintableTag"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new AxisTag("\x7fbad"))!.Domain, Is.EqualTo("PrintableTag"));
            Assert.That(Assert.Throws<ParityDomainException>(() => new AxisTag("é"))!.Domain, Is.EqualTo("PrintableTag"));

            // G5 regression: default(ImmutableArray<T>) inside Option<ImmutableArray<T>> throws ParityDomainException("present"), never NullReferenceException
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new OptImmBatch(default(ImmutableArray<string>), null, null))!.Domain,
                Is.EqualTo("OptTags"));
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new OptImmBatch(null, default(ImmutableArray<ReadOnlyMemory<byte>>), null))!.Domain,
                Is.EqualTo("OptChunks"));
            Assert.That(
                Assert.Throws<ParityDomainException>(() => new OptImmBatch(null, null, default(ImmutableArray<int>)))!.Domain,
                Is.EqualTo("OptSeqs"));
            var validBatch = new OptImmBatch(
                ImmutableArray.Create("ok"),
                ImmutableArray.Create<ReadOnlyMemory<byte>>(new byte[] { 1 }),
                ImmutableArray.Create(1));
            var validBatch2 = new OptImmBatch(
                ImmutableArray.Create("ok"),
                ImmutableArray.Create<ReadOnlyMemory<byte>>(new byte[] { 1 }),
                ImmutableArray.Create(1));
            Assert.That(validBatch == validBatch2, Is.True);
            Assert.That(validBatch.GetHashCode(), Is.EqualTo(validBatch2.GetHashCode()));
        }

        [Test]
        public async System.Threading.Tasks.Task G3_LiveRustAndCSharpSingleFileStoreInterop_ZeroForeignRecords()
        {
            var rsDir = Path.Combine(ParityRoot(), "rs");
            var tempDir = Path.Combine(Path.GetTempPath(), "cultgen-store-interop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                static void RunCargo(string rsDir, string args)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("cargo", args)
                    {
                        WorkingDirectory = rsDir,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                    };
                    using var proc = System.Diagnostics.Process.Start(psi)!;
                    var stdout = proc.StandardOutput.ReadToEnd();
                    var stderr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    Assert.That(proc.ExitCode, Is.EqualTo(0), $"cargo {args} failed:\n{stdout}\n{stderr}");
                }

                // Direction 1: Rust writes single-file .cultcache store -> C# opens and reads with 0 ForeignRecords
                var rsToCsPath = Path.Combine(tempDir, "rs-to-cs.cultcache");
                RunCargo(rsDir, $"run --quiet --example store_interop -- write \"{rsToCsPath}\"");

                var readerStore = new SingleFileMessagePackBackingStore(rsToCsPath);
                var csReader = new CultCache(Registry, CultCacheMessagePack.CreateCodec(Registry));
                csReader.AddBackingStore(readerStore);
                await csReader.PullAllBackingStoresAsync();
                Assert.That(readerStore.ForeignRecords, Is.Empty, "Rust-written store must produce 0 ForeignRecords in C#");
                var readDoc = csReader.Get<ParityDocument>(new CultRecordKey("p1"));
                Assert.That(readDoc, Is.Not.Null);
                Assert.That(readDoc == CanonicalParityDoc(), Is.True);
                var res = CanonicalResult();
                var readRes = csReader.Get<CommandResult>(new CultRecordKey(res.RecordKey));
                Assert.That(readRes, Is.Not.Null);
                Assert.That(readRes == res, Is.True);

                // Direction 2: C# writes single-file .cultcache store -> Rust opens and reads with 0 foreign_records
                var csToRsPath = Path.Combine(tempDir, "cs-to-rs.cultcache");
                var writerStore = new SingleFileMessagePackBackingStore(csToRsPath);
                var csWriter = new CultCache(Registry, CultCacheMessagePack.CreateCodec(Registry));
                csWriter.AddBackingStore(writerStore);
                await csWriter.PullAllBackingStoresAsync();
                await csWriter.UpsertAsync(typeof(ParityDocument), CanonicalParityDoc(), new CultRecordKey("p1"));
                await csWriter.UpsertAsync(typeof(CommandResult), res, new CultRecordKey(res.RecordKey));
                await csWriter.FlushAsync();

                RunCargo(rsDir, $"run --quiet --example store_interop -- read \"{csToRsPath}\"");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
