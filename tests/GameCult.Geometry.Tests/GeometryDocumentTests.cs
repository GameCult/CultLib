using FluentAssertions;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using GameCult.Mesh;
using GameCult.Networking;
using MessagePack;
using MessagePack.Resolvers;
using NUnit.Framework;
using R3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace GameCult.Geometry.Tests
{
    public sealed class GeometryDocumentTests
    {
        [Test]
        public void GeometryPrimitives_CanonicalizeAndIntersect()
        {
            var viewport = new rect(8f, 4f, -8f, -4f);

            viewport.min.Should().Be(new float2(-8f, -4f));
            viewport.max.Should().Be(new float2(8f, 4f));
            viewport.center.Should().Be(float2.zero);
            viewport.Contains(new float2(2f, 3f)).Should().BeTrue();
            viewport.Intersects(new rect(7f, 3f, 10f, 5f)).Should().BeTrue();
            viewport.Intersects(new rect(9f, 5f, 10f, 6f)).Should().BeFalse();

            var gravityBrush = new CultCircle(new float2(10f, 0f), 3f);
            gravityBrush.Intersects(viewport).Should().BeTrue();
            gravityBrush.Contains(new float2(12f, 0f)).Should().BeTrue();
            gravityBrush.Contains(new float2(14f, 0f)).Should().BeFalse();
        }

        [Test]
        public void GeometryPrimitives_RejectInvalidCenterAndRadiusAndAvoidContainsOverflow()
        {
            Action badCircleRadius = () => _ = new CultCircle(float2.zero, float.NaN);
            badCircleRadius.Should().Throw<ArgumentOutOfRangeException>();
            Action infCircleRadius = () => _ = new CultCircle(float2.zero, float.PositiveInfinity);
            infCircleRadius.Should().Throw<ArgumentOutOfRangeException>();
            Action badCircleCenter = () => _ = new CultCircle(new float2(float.NaN, 0f), 1f);
            badCircleCenter.Should().Throw<ArgumentException>();

            Action badSphereRadius = () => _ = new CultSphere(float3.zero, float.NaN);
            badSphereRadius.Should().Throw<ArgumentOutOfRangeException>();
            Action infSphereRadius = () => _ = new CultSphere(float3.zero, float.PositiveInfinity);
            infSphereRadius.Should().Throw<ArgumentOutOfRangeException>();
            Action badSphereCenter = () => _ = new CultSphere(new float3(0f, float.PositiveInfinity, 0f), 1f);
            badSphereCenter.Should().Throw<ArgumentException>();

            // Radius * Radius overflows float.MaxValue at 1e20f; Contains must still evaluate accurately.
            var hugeCircle = new CultCircle(float2.zero, 1e20f);
            hugeCircle.Contains(new float2(1e30f, 0f)).Should().BeFalse();
            hugeCircle.Contains(new float2(0.5e20f, 0.5e20f)).Should().BeTrue();

            var hugeSphere = new CultSphere(float3.zero, 1e20f);
            hugeSphere.Contains(new float3(1e30f, 0f, 0f)).Should().BeFalse();
            hugeSphere.Contains(new float3(0.5e20f, 0.5e20f, 0.5e20f)).Should().BeTrue();
        }

        [Test]
        public void GeometryPrimitives_IntersectsRejectsNaNRectAndContainsPreservesDoublePrecision()
        {
            var circle = new CultCircle(new float2(5f, 5f), 1f);
            circle.Intersects(new rect(float.NaN, float.NaN, float.NaN, float.NaN)).Should().BeFalse();
            circle.Intersects(new rect(float.NaN, 4f, 6f, 6f)).Should().BeFalse();
            circle.Intersects(new rect(4f, float.NaN, 6f, 6f)).Should().BeFalse();
            circle.Intersects(new rect(4f, 4f, float.NaN, 6f)).Should().BeFalse();
            circle.Intersects(new rect(4f, 4f, 6f, float.NaN)).Should().BeFalse();

            // Unit radius boundary precision: 1 + 1e-8 under sqrt rounds to 1f in float32, must be false.
            var unitCircle = new CultCircle(float2.zero, 1f);
            unitCircle.Contains(new float2(1f, 0f)).Should().BeTrue();
            unitCircle.Contains(new float2(1f, 1e-4f)).Should().BeFalse();

            var unitSphere = new CultSphere(float3.zero, 1f);
            unitSphere.Contains(new float3(1f, 0f, 0f)).Should().BeTrue();
            unitSphere.Contains(new float3(1f, 1e-4f, 0f)).Should().BeFalse();
        }

        [Test]
        public void GeometryPrimitives_ContainsHandlesOppositeExtremeFiniteCoordinates()
        {
            var circle = new CultCircle(new float2(-1e38f, 0f), 1e37f);
            circle.Contains(new float2(1e38f, 0f)).Should().BeFalse();
            var hugeCircle = new CultCircle(new float2(-1e38f, 0f), float.MaxValue);
            hugeCircle.Contains(new float2(1e38f, 0f)).Should().BeTrue();

            var sphere = new CultSphere(new float3(-1e38f, 0f, 0f), 1e37f);
            sphere.Contains(new float3(1e38f, 0f, 0f)).Should().BeFalse();
            var hugeSphere = new CultSphere(new float3(-1e38f, 0f, 0f), float.MaxValue);
            hugeSphere.Contains(new float3(1e38f, 0f, 0f)).Should().BeTrue();
        }

        [Test]
        public void GeometryDomainNode_StableFingerprintDetectsCyclesAndAllowsSharedDagNodes()
        {
            var selfCyclic = new CultGeometryDomainNode { Name = "self" };
            selfCyclic.Children = [selfCyclic];
            Action selfCycle = () => _ = selfCyclic.StableFingerprint();
            selfCycle.Should().Throw<InvalidOperationException>();

            var a = new CultGeometryDomainNode { Name = "a" };
            var b = new CultGeometryDomainNode { Name = "b", Children = [a] };
            a.Children = [b];
            Action twoNodeCycle = () => _ = a.StableFingerprint();
            twoNodeCycle.Should().Throw<InvalidOperationException>();

            var sharedLeaf = new CultGeometryDomainNode { Name = "leaf", Kind = "Leaf" };
            var dagRoot = new CultGeometryDomainNode { Name = "root", Children = [sharedLeaf, null!, sharedLeaf] };
            var treeRoot = new CultGeometryDomainNode
            {
                Name = "root",
                Children =
                [
                    new CultGeometryDomainNode { Name = "leaf", Kind = "Leaf" },
                    null!,
                    new CultGeometryDomainNode { Name = "leaf", Kind = "Leaf" },
                ],
            };
            dagRoot.StableFingerprint().Should().Be(treeRoot.StableFingerprint());

            var dagDoc = new CultGeometryDomainDocument { RootKey = "k", SourceRuntime = "rt", Root = dagRoot };
            var treeDoc = new CultGeometryDomainDocument { RootKey = "k", SourceRuntime = "rt", Root = treeRoot };
            CultGeometryDomainDocument.CreateRecordKey(dagDoc).Should().Be(CultGeometryDomainDocument.CreateRecordKey(treeDoc));
        }

        [Test]
        public void GeometryDomainNode_StableFingerprintHandlesDeepLinearChainAndRejectsExponentialDiamondDag()
        {
            var chain = new CultGeometryDomainNode { Name = "leaf", Kind = "Leaf" };
            for (var i = 0; i < 5000; i++)
            {
                chain = new CultGeometryDomainNode
                {
                    Name = $"n{i}",
                    Kind = "Chain",
                    Seed = (ulong)i,
                    Children = [chain],
                };
            }

            var chainFingerprint = chain.StableFingerprint();
            chainFingerprint.Should().StartWith("n4999\u001eChain\u001e");
            chainFingerprint.Should().EndWith("\u001eleaf\u001eLeaf\u001e\u001e\u001e0");
            var chainDoc = new CultGeometryDomainDocument { RootKey = "deep", SourceRuntime = "test", Root = chain };
            CultGeometryDomainDocument.CreateRecordKey(chainDoc).Value.Should().StartWith("geometry:domain:");

            var diamond = new CultGeometryDomainNode { Name = "leaf", Kind = "Leaf" };
            for (var i = 0; i < 35; i++)
            {
                diamond = new CultGeometryDomainNode
                {
                    Name = $"d{i}",
                    Kind = "Diamond",
                    Children = [diamond, diamond],
                };
            }

            Action diamondFingerprint = () => _ = diamond.StableFingerprint();
            diamondFingerprint.Should().Throw<InvalidOperationException>();

            var diamondDoc = new CultGeometryDomainDocument { RootKey = "diamond", SourceRuntime = "test", Root = diamond };
            Action diamondKey = () => _ = CultGeometryDomainDocument.CreateRecordKey(diamondDoc);
            diamondKey.Should().Throw<InvalidOperationException>();
        }

        [Test]
        public void GeometryDomainNode_StableFingerprintRejectsSubCharLimitTwentyOneNodeDiamondDag()
        {
            // 21 nodes (1 leaf + 20 binary levels) => 2^21 - 1 = 2,097,151 unfolded visits,
            // while empty-field nodes stay around ~12.5M chars (< 16M char cap).
            var diamond = new CultGeometryDomainNode();
            for (var i = 0; i < 20; i++)
            {
                diamond = new CultGeometryDomainNode
                {
                    Children = [diamond, diamond],
                };
            }

            Action diamondFingerprint = () => _ = diamond.StableFingerprint();
            diamondFingerprint.Should().Throw<InvalidOperationException>();

            var doc = new CultGeometryDomainDocument { RootKey = "diamond21", SourceRuntime = "test", Root = diamond };
            Action diamondKey = () => _ = CultGeometryDomainDocument.CreateRecordKey(doc);
            diamondKey.Should().Throw<InvalidOperationException>();
        }

        [Test]
        public void GeometryDomainNode_StableFingerprintRejectsHugeNameAndHugeClaimsBeforeAllocating()
        {
            var hugeNameNode = new CultGeometryDomainNode
            {
                Name = new string('n', 17 * 1024 * 1024),
                Translation = new float[2_000_000],
            };

            var claimWithHugeName = new CultGeometryFeatureClaim
            {
                Name = new string('c', 17 * 1024 * 1024),
            };
            var hugeSingleClaimNode = new CultGeometryDomainNode
            {
                Claims = [claimWithHugeName],
            };

            var mediumClaim = new CultGeometryFeatureClaim { Name = new string('m', 1024) };
            var manyClaims = new CultGeometryFeatureClaim[20_000];
            Array.Fill(manyClaims, mediumClaim);
            var manyClaimsNode = new CultGeometryDomainNode
            {
                Claims = manyClaims,
            };

            foreach (var node in new[] { hugeNameNode, hugeSingleClaimNode, manyClaimsNode })
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Action act = () => _ = node.StableFingerprint();
                act.Should().Throw<InvalidOperationException>();
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                allocated.Should().BeLessThan(256 * 1024);

                var doc = new CultGeometryDomainDocument { RootKey = "huge", SourceRuntime = "test", Root = node };
                var beforeKey = GC.GetAllocatedBytesForCurrentThread();
                Action keyAct = () => _ = CultGeometryDomainDocument.CreateRecordKey(doc);
                keyAct.Should().Throw<InvalidOperationException>();
                var allocatedKey = GC.GetAllocatedBytesForCurrentThread() - beforeKey;
                allocatedKey.Should().BeLessThan(256 * 1024);
            }
        }

        [Test]
        public void GeometryDocuments_HandleNullArraysAndNormalizeNegativeZero()
        {
            var domain = new CultGeometryDomainDocument
            {
                RootKey = null!,
                SourceRuntime = null!,
                Root = new CultGeometryDomainNode
                {
                    Name = null!,
                    Kind = null!,
                    Translation = null!,
                    RotationXyzw = null!,
                    Claims = null!,
                    Children = null!,
                },
            };
            Action domainKey = () => _ = CultGeometryDomainDocument.CreateRecordKey(domain);
            domainKey.Should().NotThrow();

            var request = new CultGeometryBuildRequest
            {
                WorkerGroup = null!,
                CameraPosition = null!,
                FrustumMin = null!,
                FrustumMax = null!,
                SemanticFilter = null!,
                RequestedChunkKeys = null!,
                DirtyDomainKeys = null!,
            };
            Action requestKey = () => _ = CultGeometryBuildRequest.CreateRecordKey(request);
            requestKey.Should().NotThrow();

            var cut = new CultGeometrySelectedCutManifest
            {
                CutId = null!,
                SelectedNodes = null!,
                DeferredChildRequests = null!,
                ParentFallbackNodes = null!,
            };
            Action cutKey = () => _ = CultGeometrySelectedCutManifest.CreateRecordKey(cut);
            cutKey.Should().NotThrow();

            var chunkPos = SampleChunk();
            chunkPos.RenderMesh.Positions = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
            var chunkNeg = SampleChunk();
            chunkNeg.RenderMesh.Positions = [-0f, -0f, -0f, 1f, -0f, 0f, -0f, 1f, -0f];
            CultGeometryChunkArtifact.CreateRecordKey(chunkNeg)
                .Should().Be(CultGeometryChunkArtifact.CreateRecordKey(chunkPos));

            var nullChunk = new CultGeometryChunkArtifact
            {
                ChunkId = null!,
                SelectedCutId = null!,
                SourceDomainKeys = null!,
                SourceClaimKeys = null!,
                RenderMesh = null!,
            };
            Action chunkKey = () => _ = CultGeometryChunkArtifact.CreateRecordKey(nullChunk);
            chunkKey.Should().NotThrow();
        }

        [Test]
        public void GeometryDocuments_CanonicalizeAllNaNBitPatternsInStableFloatVectors()
        {
            var nanA = BitConverter.Int32BitsToSingle(0x7fc00001);
            var nanB = BitConverter.Int32BitsToSingle(unchecked((int)0xffc01234));

            var chunkQuiet = SampleChunk();
            chunkQuiet.RenderMesh.Positions = [float.NaN, 1f, 0f];

            var chunkPayload = SampleChunk();
            chunkPayload.RenderMesh.Positions = [nanA, 1f, 0f];

            var chunkNegSignaling = SampleChunk();
            chunkNegSignaling.RenderMesh.Positions = [nanB, 1f, 0f];

            var expectedKey = CultGeometryChunkArtifact.CreateRecordKey(chunkQuiet);
            CultGeometryChunkArtifact.CreateRecordKey(chunkPayload).Should().Be(expectedKey);
            CultGeometryChunkArtifact.CreateRecordKey(chunkNegSignaling).Should().Be(expectedKey);
        }

        [Test]
        public void TriangleMesh_StableFingerprint_MatchesLegacyStringEncodingAcrossChunkBoundaries()
        {
            static string LegacyFloatVector(float[] values) => string.Join(',', values.Select(v =>
            {
                var bits = float.IsNaN(v)
                    ? 0x7fc00000u
                    : unchecked((uint)BitConverter.SingleToInt32Bits(v == 0f ? 0f : v));
                return bits.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
            }));

            static string LegacyMeshFingerprint(CultGeometryTriangleMesh m)
            {
                var joined = string.Join('\u001f',
                    LegacyFloatVector(m.Positions),
                    LegacyFloatVector(m.Normals),
                    LegacyFloatVector(m.Uvs),
                    string.Join(',', m.Indices.Select(u => u.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    string.Join(',', m.TriangleMaterials.Select(u => u.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(joined));
                return Convert.ToHexString(digest).ToLowerInvariant();
            }

            var empty = new CultGeometryTriangleMesh();
            empty.StableFingerprint().Should().Be(LegacyMeshFingerprint(empty));

            var single = new CultGeometryTriangleMesh
            {
                Positions = [-0.0f],
                Normals = [float.NaN],
                Uvs = [float.PositiveInfinity],
                Indices = [0u],
                TriangleMaterials = [uint.MaxValue],
            };
            single.StableFingerprint().Should().Be(LegacyMeshFingerprint(single));

            var payloadNaN = BitConverter.Int32BitsToSingle(unchecked((int)0xffc01234));
            var positions = new float[1200];
            var normals = new float[1200];
            var uvs = new float[800];
            var indices = new uint[1200];
            var materials = new uint[400];
            for (var i = 0; i < positions.Length; i++)
            {
                positions[i] = i switch
                {
                    0 => -0.0f,
                    1 => 0.0f,
                    2 => float.NaN,
                    3 => payloadNaN,
                    4 => float.PositiveInfinity,
                    5 => float.NegativeInfinity,
                    _ => (i - 500) * 0.125f,
                };
                normals[i] = (i % 3 == 0) ? -0.0f : (i * 0.001f - 0.5f);
                indices[i] = i % 7 == 0 ? uint.MaxValue - (uint)i : (uint)(i * 17);
            }

            for (var i = 0; i < uvs.Length; i++)
            {
                uvs[i] = i * 0.0005f;
            }

            for (var i = 0; i < materials.Length; i++)
            {
                materials[i] = (uint)(i * 100_003);
            }

            var multi = new CultGeometryTriangleMesh
            {
                Positions = positions,
                Normals = normals,
                Uvs = uvs,
                Indices = indices,
                TriangleMaterials = materials,
            };
            multi.StableFingerprint().Should().Be(LegacyMeshFingerprint(multi));
        }

        [Test]
        public void GeometryPrimitives_PreserveWholeVectorsForSoaAndPhysicsQueries()
        {
            var sphere = new CultSphere(new float3(1f, 2f, 3f), 5f);

            sphere.Contains(new float3(1f, 6f, 3f)).Should().BeTrue();
            sphere.Contains(new float3(1f, 8f, 3f)).Should().BeFalse();
            sphere.Center.xy.Should().Be(new float2(1f, 2f));
            sphere.Center.xz.Should().Be(new float2(1f, 3f));
            sphere.XyCircle.Bounds.Should().Be(new rect(-4f, -3f, 6f, 7f));
        }

        [Test]
        public void GeometryPrimitives_JsonOmitsComputedConvenienceProperties()
        {
            var options = new JsonSerializerOptions().AddCultMathConverters();
            var sphere = new CultSphere(new float3(1f, 2f, 3f), 5f);
            var circle = new CultCircle(new float2(1f, 2f), 3f);

            var sphereJson = JsonSerializer.Serialize(sphere, options);
            var circleJson = JsonSerializer.Serialize(circle, options);

            sphereJson.Should().Be("""{"Center":{"x":1,"y":2,"z":3},"Radius":5}""");
            circleJson.Should().Be("""{"Center":{"x":1,"y":2},"Radius":3}""");
            JsonSerializer.Deserialize<CultSphere>(sphereJson, options).Should().Be(sphere);
            JsonSerializer.Deserialize<CultCircle>(circleJson, options).Should().Be(circle);
        }

        // The bytes CultCircle and CultSphere produced when they held CultVec2/CultVec3 (probed at 65311c9).
        [Test]
        public void GeometryPrimitives_KeepTheirPreCollapseBytes()
        {
            var options = CultDocumentMessagePackSerialization.Options;
            var circle = new CultCircle(new float2(1f, 2f), 3f);
            var sphere = new CultSphere(new float3(1f, 2f, 3f), 5f);

            Convert.ToHexString(MessagePackSerializer.Serialize(circle, options))
                .Should().Be("9292CA3F800000CA40000000CA40400000");
            Convert.ToHexString(MessagePackSerializer.Serialize(sphere, options))
                .Should().Be("9293CA3F800000CA40000000CA40400000CA40A00000");

            MessagePackSerializer.Deserialize<CultCircle>(MessagePackSerializer.Serialize(circle, options), options)
                .Should().Be(circle);
            MessagePackSerializer.Deserialize<CultSphere>(MessagePackSerializer.Serialize(sphere, options), options)
                .Should().Be(sphere);
        }

        [Test]
        public void GeometryDocuments_Register_AsCultCacheSchemas()
        {
            var cache = new CultCache();

            cache.Registry.GetRequired<CultGeometryDomainDocument>().SchemaVersion
                .Should().Be(CultGeometrySchemaVersions.Domain);
            cache.Registry.GetRequired<CultGeometryBuildRequest>().SchemaVersion
                .Should().Be(CultGeometrySchemaVersions.BuildRequest);
            cache.Registry.GetRequired<CultGeometrySelectedCutManifest>().SchemaVersion
                .Should().Be(CultGeometrySchemaVersions.SelectedCut);
            cache.Registry.GetRequired<CultGeometryChunkArtifact>().SchemaVersion
                .Should().Be(CultGeometrySchemaVersions.ChunkArtifact);
        }

        [Test]
        public void GeometryBuildRequest_UsesStableCultCacheKey()
        {
            var domain = SampleDomain();
            var domainKey = CultGeometryDomainDocument.CreateRecordKey(domain);
            var request = new CultGeometryBuildRequest
            {
                DomainKey = new CultRecordRef<CultGeometryDomainDocument>(domainKey),
                WorkerGroup = "ragnarok-column-workers",
                CameraPosition = [36f, -42f, 30f],
                FrustumMin = [-75f, -75f, -30f],
                FrustumMax = [75f, 75f, 120f],
                ViewportHeightPixels = 1080f,
                VerticalFovRadians = 1.0471976f,
                TargetError = 0.01f,
                TriangleBudget = 10_000,
                ColliderBudget = 10_000,
                SemanticFilter = [],
                RequestedChunkKeys = [],
                DirtyDomainKeys = []
            };

            var first = CultGeometryBuildRequest.CreateRecordKey(request);
            var second = CultGeometryBuildRequest.CreateRecordKey(request);
            request.TriangleBudget++;
            var changed = CultGeometryBuildRequest.CreateRecordKey(request);

            second.Should().Be(first);
            changed.Should().NotBe(first);
            first.Value.Should().StartWith("geometry:request:");
        }

        // The geometry documents reference each other by record key. The reference members are
        // CultRecordRef<T> so the cache can walk them, and they stay a bare msgpack string on the wire.
        [Test]
        public void GeometryReferences_AreWalkableByTheCache_AndStayStringsOnTheWire()
        {
            var cache = new CultCache();
            var descriptor = cache.Registry.GetRequired<CultGeometryBuildRequest>();
            descriptor.DeclaredMembers.Should().Contain(m => m.MemberName == "DomainKey" && m.IsReference && !m.IsMany);

            var chunk = SampleChunk();
            var references = cache.Registry.GetRequired<CultGeometryChunkArtifact>().ReferencesOf(chunk, "CutKey").ToArray();
            references.Should().ContainSingle().Which.Target.Value.Should().Be("geometry:cut:test");

            var payload = CultDocumentMessagePackSerialization.SerializeUntyped(chunk, typeof(CultGeometryChunkArtifact));
            var reader = new MessagePackReader(payload);
            reader.ReadArrayHeader();
            reader.ReadString().Should().Be(chunk.ChunkId);
            reader.ReadString().Should().Be("geometry:cut:test");
        }

        [Test]
        public void ChunkArtifact_RoundTrips_ThroughCultCacheMessagePack()
        {
            var chunk = SampleChunk();

            var payload = CultDocumentMessagePackSerialization.SerializeUntyped(chunk, typeof(CultGeometryChunkArtifact));
            var decoded = (CultGeometryChunkArtifact)CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(CultGeometryChunkArtifact), payload);

            decoded.ChunkId.Should().Be(chunk.ChunkId);
            decoded.RenderMesh.TriangleCount.Should().Be(1);
            CultGeometryChunkArtifact.CreateRecordKey(decoded)
                .Should().Be(CultGeometryChunkArtifact.CreateRecordKey(chunk));
        }

        [Test]
        public void FeatureClaim_StableFingerprint_UsesRustCanonicalOrder()
        {
            var claim = SampleDomain().Root.Children[0].Claims[0];

            claim.StableFingerprint().Should().Be(string.Join('\u001e',
                "column-support-shell",
                "00000000,00000000,00000000",
                "00000000,00000000,00000000,3f800000",
                "00000000,00000000,42340000",
                "41900000,41900000,42c00000",
                "SupportShell",
                "10",
                "RenderAndCollider"));
        }

        [Test]
        public void RustExportedDomainDocument_DecodesWithStableCultCacheKey()
        {
            var payload = File.ReadAllBytes(FixturePath("ragnarok-domain.msgpack"));
            var domain = (CultGeometryDomainDocument)CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(CultGeometryDomainDocument), payload);

            domain.DomainId.Should().Be("ragnarok-column");
            domain.Root.Children.Should().NotBeEmpty();
            domain.Root.Children[0].Name.Should().Be("stellarator-column-00");
            CultGeometryDomainDocument.CreateRecordKey(domain).Value
                .Should().Be("geometry:domain:02c9b5810977406b0c206f3a3494327a423abb9448192be1b9a1863cd0f2ed95");
        }

        // A source-generated formatter is of no known family and passes the element-id door (ruling c2a-source-generated-formatters-defaulted).
        [Test]
        public void AGeneratedFormatterPassesTheElementIdDoor()
        {
            StandardResolver.Instance.GetFormatter<CultGeometryDomainNode>().Should()
                .NotBeSameAs(DynamicObjectResolver.Instance.GetFormatter<CultGeometryDomainNode>(), "the fixture must stay source-generated");
            var payload = File.ReadAllBytes(FixturePath("ragnarok-domain.msgpack"));
            var domain = (CultGeometryDomainDocument)CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(CultGeometryDomainDocument), payload);
            var again = (CultGeometryDomainDocument)CultDocumentMessagePackSerialization.DeserializeUntyped(
                typeof(CultGeometryDomainDocument), CultDocumentMessagePackSerialization.SerializeUntyped(domain, typeof(CultGeometryDomainDocument)));
            CultGeometryDomainDocument.CreateRecordKey(again).Value.Should().Be(CultGeometryDomainDocument.CreateRecordKey(domain).Value);
        }

        [Test]
        public void RustExportedChunkArtifact_DecodesWithStableCultCacheKey()
        {
            var payload = File.ReadAllBytes(FixturePath("ragnarok-first-chunk.msgpack"));
            var chunk = (CultGeometryChunkArtifact)CultDocumentMessagePackSerialization.DeserializeUntyped(typeof(CultGeometryChunkArtifact), payload);

            chunk.ChunkId.Should().StartWith("chunk/");
            chunk.RenderMesh.TriangleCount.Should().BeGreaterThan(0);
            chunk.SourceDomainKeys.Should().NotBeEmpty();
            CultGeometryChunkArtifact.CreateRecordKey(chunk).Value
                .Should().Be("geometry:chunk:b94dcd7d6776df15d0fa5fcf7f4b24f1384876b13b2d38cc57c4468136521af5");
        }

        [Test]
        public async Task ChunkArtifact_Replicates_ThroughCultNetRawDocumentLane()
        {
            var sourceCache = new CultCache();
            var targetCache = new CultCache();
            var schemaId = sourceCache.Registry.GetRequired<CultGeometryChunkArtifact>().SchemaId;
            var registry = new CultNetDocumentRegistry(sourceCache.Registry)
                .Register(CultNetDocumentBinding.ForDocument<CultGeometryChunkArtifact>(sourceCache.Registry));
            var chunk = SampleChunk();
            var handle = new CultRecordHandle<CultGeometryChunkArtifact>(
                CultGeometryChunkArtifact.CreateRecordKey(chunk));

            await sourceCache.AddAsync(chunk, handle);

            var put = registry.CreateRawDocumentPutMessage(
                "geometry-chunk-put",
                handle,
                chunk,
                new CultNetDocumentMessageOptions
                {
                    SourceRuntimeId = "gamecult.geometry.csg",
                    SourceRole = "geometry-worker",
                    Tags = ["ragnarok", "chunk"]
                });

            put.Document.SchemaId.Should().Be(schemaId);
            put.Document.PayloadEncoding.Should().Be("messagepack");
            put.Document.Payload.Should().NotBeEmpty();
            put.Document.RecordKey.Should().Be(handle.Key.Value);

            var applied = await registry.ApplyRawDocumentPutMessageAsync<CultGeometryChunkArtifact>(targetCache, put);
            var replicated = targetCache.Get<CultGeometryChunkArtifact>(handle.Key);

            applied.ChunkId.Should().Be(chunk.ChunkId);
            replicated.Should().NotBeNull();
            replicated!.RenderMesh.TriangleCount.Should().Be(1);
            CultGeometryChunkArtifact.CreateRecordKey(replicated)
                .Should().Be(handle.Key);
        }

        [Test]
        public async Task ChunkArtifact_Replicates_ThroughCultNetRawSnapshot()
        {
            var sourceCache = new CultCache();
            var targetCache = new CultCache();
            var schemaId = sourceCache.Registry.GetRequired<CultGeometryChunkArtifact>().SchemaId;
            var registry = new CultNetDocumentRegistry(sourceCache.Registry)
                .Register(CultNetDocumentBinding.ForDocument<CultGeometryChunkArtifact>(sourceCache.Registry));
            var chunk = SampleChunk();
            var handle = new CultRecordHandle<CultGeometryChunkArtifact>(
                CultGeometryChunkArtifact.CreateRecordKey(chunk));

            await sourceCache.AddAsync(chunk, handle);

            var request = registry.CreateSnapshotRequest(
                "geometry-snapshot-request",
                schemaIds: [schemaId],
                recordKeys: [handle.Key.Value]);
            var response = registry.CreateRawSnapshotResponse(sourceCache, "geometry-snapshot", request);

            response.Documents.Should().ContainSingle();
            response.Documents[0].SchemaId.Should().Be(schemaId);
            response.Documents[0].RecordKey.Should().Be(handle.Key.Value);

            var applied = await registry.ApplyRawSnapshotResponseAsync<CultGeometryChunkArtifact>(targetCache, response);
            var replicated = targetCache.Get<CultGeometryChunkArtifact>(handle.Key);

            applied.Should().ContainSingle();
            replicated.Should().NotBeNull();
            replicated!.ChunkId.Should().Be(chunk.ChunkId);
            replicated.RenderMesh.Indices.Should().Equal(chunk.RenderMesh.Indices);
        }

        [Test]
        public async Task ChunkArtifact_IsTypedSharedState_InLocalCultMeshNode()
        {
            var cachePath = Path.Combine(
                TestContext.CurrentContext.WorkDirectory,
                "geometry-node-" + Guid.NewGuid().ToString("N") + ".ccmp");
            var registry = new CultNetDocumentRegistry(CultDocumentRegistry.Shared)
                .Register(CultNetDocumentBinding.ForDocument<CultGeometryChunkArtifact>(CultDocumentRegistry.Shared));
            var chunk = SampleChunk();
            var key = CultGeometryChunkArtifact.CreateRecordKey(chunk);
            var changes = new List<CultNetDatabaseChange<CultGeometryChunkArtifact>>();

            try
            {
                using (var node = await CultMesh.CreateNodeAsync(cachePath, new CultMeshNodeOptions
                {
                    StartServer = false,
                    DatabaseOptions = new CultNetDatabaseOptions
                    {
                        RuntimeId = "geometry-runtime",
                        DocumentRegistry = registry
                    }
                }))
                {
                    using var subscription = node.Database
                        .WatchRecord<CultGeometryChunkArtifact>(key)
                        .Subscribe(change => changes.Add(change));

                    await node.Database.PutAsync(key, chunk);
                    await node.FlushAsync();
                }

                using (var reopened = await CultMesh.CreateNodeAsync(cachePath, new CultMeshNodeOptions
                {
                    StartServer = false,
                    DatabaseOptions = new CultNetDatabaseOptions
                    {
                        RuntimeId = "godot-runtime",
                        DocumentRegistry = registry
                    }
                }))
                {
                    var persisted = await reopened.Database.GetAsync<CultGeometryChunkArtifact>(key);

                    persisted.Should().NotBeNull();
                    persisted!.ChunkId.Should().Be(chunk.ChunkId);
                    persisted.RenderMesh.Positions.Should().Equal(chunk.RenderMesh.Positions);
                }
            }
            finally
            {
                if (File.Exists(cachePath))
                {
                    File.Delete(cachePath);
                }
            }

            changes.Should().ContainSingle();
            changes[0].Kind.Should().Be(CultNetDatabaseChangeKind.Added);
            changes[0].Document.Should().NotBeNull();
            changes[0].Document!.ChunkId.Should().Be(chunk.ChunkId);
        }

        private static CultGeometryDomainDocument SampleDomain()
        {
            return new CultGeometryDomainDocument
            {
                DomainId = "ragnarok-column",
                RootKey = "ragnarok-column",
                SourceRuntime = "gamecult.geometry.csg",
                CreatedAt = "2026-05-29T00:00:00.0000000Z",
                Root = new CultGeometryDomainNode
                {
                    Name = "ragnarok-column",
                    Kind = "Root",
                    Translation = [0f, 0f, 0f],
                    RotationXyzw = [0f, 0f, 0f, 1f],
                    Seed = 0x5EED,
                    Claims = [],
                    Children =
                    [
                        new CultGeometryDomainNode
                        {
                            Name = "stellarator-column-00",
                            Kind = "Column",
                            Translation = [0f, 0f, 0f],
                            RotationXyzw = [0f, 0f, 0f, 1f],
                            Seed = 0xC0110000,
                            Claims =
                            [
                                new CultGeometryFeatureClaim
                                {
                                    Name = "column-support-shell",
                                    Translation = [0f, 0f, 0f],
                                    RotationXyzw = [0f, 0f, 0f, 1f],
                                    SupportCenter = [0f, 0f, 45f],
                                    SupportSize = [18f, 18f, 96f],
                                    Kind = "SupportShell",
                                    Material = 10,
                                    LoweringPolicy = "RenderAndCollider"
                                }
                            ],
                            Children = []
                        }
                    ]
                }
            };
        }

        private static string FixturePath(string fileName)
        {
            return Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "Fixtures",
                // Immutable interoperability fixtures emitted before the CSG package rename.
                "vg-csg-ragnarok",
                fileName);
        }

        private static CultGeometryChunkArtifact SampleChunk()
        {
            return new CultGeometryChunkArtifact
            {
                ChunkId = "chunk/ragnarok-column/column-00",
                CutKey = new CultRecordRef<CultGeometrySelectedCutManifest>(new CultRecordKey("geometry:cut:test")),
                SelectedCutId = "cut-test",
                BoundsMin = [-1f, -1f, 0f],
                BoundsMax = [1f, 1f, 1f],
                SourceDomainKeys = ["ragnarok-column/stellarator-column-00"],
                SourceClaimKeys = ["ragnarok-column/stellarator-column-00/claim/support"],
                RenderMesh = new CultGeometryTriangleMesh
                {
                    Positions = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f],
                    Normals = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f],
                    Uvs = [0f, 0f, 1f, 0f, 0f, 1f],
                    Indices = [0u, 1u, 2u],
                    TriangleMaterials = [20u]
                },
                ColliderMesh = null,
                InputBrushes = 1,
                StableClipSeed = 1234,
                SupportsParentChildCoexistence = true
            };
        }
    }
}
