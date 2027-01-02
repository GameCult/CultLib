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
            chainFingerprint.Should().HaveLength(64);
            chainFingerprint.Should().MatchRegex("^[0-9a-f]{64}$");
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
        public void TriangleMesh_StableFingerprint_MatchesBinaryReferenceEncodingAcrossChunkBoundaries()
        {
            static void WriteU32Be(Stream s, uint value)
            {
                Span<byte> b = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, value);
                s.Write(b);
            }

            static void WriteFloatList(Stream s, float[] values)
            {
                WriteU32Be(s, (uint)values.Length);
                foreach (var v in values)
                {
                    var bits = float.IsNaN(v)
                        ? 0x7fc00000u
                        : unchecked((uint)BitConverter.SingleToInt32Bits(v == 0f ? 0f : v));
                    s.Write(System.Text.Encoding.ASCII.GetBytes(bits.ToString("x8", System.Globalization.CultureInfo.InvariantCulture)));
                }
            }

            static void WriteU32List(Stream s, uint[] values)
            {
                WriteU32Be(s, (uint)values.Length);
                foreach (var u in values)
                {
                    WriteU32Be(s, u);
                }
            }

            static string ReferenceMeshFingerprint(CultGeometryTriangleMesh m)
            {
                using var ms = new MemoryStream();
                var tag = System.Text.Encoding.UTF8.GetBytes("gamecult.geometry.triangle_mesh.v2");
                WriteU32Be(ms, (uint)tag.Length);
                ms.Write(tag);
                WriteFloatList(ms, m.Positions);
                WriteFloatList(ms, m.Normals);
                WriteFloatList(ms, m.Uvs);
                WriteU32List(ms, m.Indices);
                WriteU32List(ms, m.TriangleMaterials);
                var digest = System.Security.Cryptography.SHA256.HashData(ms.ToArray());
                return Convert.ToHexString(digest).ToLowerInvariant();
            }

            var empty = new CultGeometryTriangleMesh();
            empty.StableFingerprint().Should().Be(ReferenceMeshFingerprint(empty));

            var single = new CultGeometryTriangleMesh
            {
                Positions = [-0.0f],
                Normals = [float.NaN],
                Uvs = [float.PositiveInfinity],
                Indices = [0u],
                TriangleMaterials = [uint.MaxValue],
            };
            single.StableFingerprint().Should().Be(ReferenceMeshFingerprint(single));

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
            multi.StableFingerprint().Should().Be(ReferenceMeshFingerprint(multi));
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

            CultGeometrySchemaVersions.Domain.Should().Be("gamecult.geometry.domain.v2");
            CultGeometrySchemaVersions.BuildRequest.Should().Be("gamecult.geometry.build_request.v2");
            CultGeometrySchemaVersions.SelectedCut.Should().Be("gamecult.geometry.selected_cut.v2");
            CultGeometrySchemaVersions.ChunkArtifact.Should().Be("gamecult.geometry.chunk_artifact.v2");

            var domainDescriptor = cache.Registry.GetRequired<CultGeometryDomainDocument>();
            var requestDescriptor = cache.Registry.GetRequired<CultGeometryBuildRequest>();
            var cutDescriptor = cache.Registry.GetRequired<CultGeometrySelectedCutManifest>();
            var chunkDescriptor = cache.Registry.GetRequired<CultGeometryChunkArtifact>();

            domainDescriptor.SchemaVersion.Should().Be(CultGeometrySchemaVersions.Domain);
            requestDescriptor.SchemaVersion.Should().Be(CultGeometrySchemaVersions.BuildRequest);
            cutDescriptor.SchemaVersion.Should().Be(CultGeometrySchemaVersions.SelectedCut);
            chunkDescriptor.SchemaVersion.Should().Be(CultGeometrySchemaVersions.ChunkArtifact);

            domainDescriptor.CompatibleSchemaIds.Should().BeEmpty();
            requestDescriptor.CompatibleSchemaIds.Should().BeEmpty();
            cutDescriptor.CompatibleSchemaIds.Should().BeEmpty();
            chunkDescriptor.CompatibleSchemaIds.Should().BeEmpty();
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

            claim.StableFingerprint().Should().Be("eb8ba8e0b2fe981bcb2eaaa4c56236dd27153a58712350379ce07ad21420a596");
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
                .Should().Be("geometry:domain:1520f1f9e55295bcebfc579399075decba3ca94f77bc4ac835bc9952e2a9634d");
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
                .Should().Be("geometry:chunk:c50d5f07240600daedbd342cb4b34c11be5e238545e0799805f53294ef423116");
        }

        [Test]
        public void GoldenVectors_V1ThroughV6_MatchCrossLanguageSpec()
        {
            var options = CultDocumentMessagePackSerialization.Options;

            // V1: CultGeometryFeatureClaim
            var v2Domain = SampleDomain();
            var v1Claim = v2Domain.Root.Children[0].Claims[0];
            v1Claim.StableFingerprint().Should().Be("eb8ba8e0b2fe981bcb2eaaa4c56236dd27153a58712350379ce07ad21420a596");
            Convert.ToHexString(MessagePackSerializer.Serialize(v1Claim, options)).ToLowerInvariant()
                .Should().Be("99b4636f6c756d6e2d737570706f72742d7368656c6c93ca00000000ca00000000ca0000000094ca00000000ca00000000ca00000000ca3f80000093ca00000000ca00000000ca4234000093ca41900000ca41900000ca42c00000ac537570706f72745368656c6c0ab152656e646572416e64436f6c6c69646572a0");

            // V2: CultGeometryDomainDocument + V2a Root node fingerprint
            v2Domain.Root.StableFingerprint().Should().Be("4361cdd3600daa49a81752c542a6086397736cd135cc865a9b7e9955230969cd");
            var v2Key = CultGeometryDomainDocument.CreateRecordKey(v2Domain);
            v2Key.Value.Should().Be("geometry:domain:e9c68fe346fedc4a561ab4bb2a893adb2e9311ba09ddec9c2c427a9fc034dd71");
            Convert.ToHexString(CultDocumentMessagePackSerialization.SerializeUntyped(v2Domain, typeof(CultGeometryDomainDocument))).ToLowerInvariant()
                .Should().Be("95af7261676e61726f6b2d636f6c756d6eaf7261676e61726f6b2d636f6c756d6eb567616d6563756c742e67656f6d657472792e63736798af7261676e61726f6b2d636f6c756d6ea4526f6f7493ca00000000ca00000000ca0000000094ca00000000ca00000000ca00000000ca3f800000cd5eed909198b57374656c6c617261746f722d636f6c756d6e2d3030a6436f6c756d6e93ca00000000ca00000000ca0000000094ca00000000ca00000000ca00000000ca3f800000cec01100009199b4636f6c756d6e2d737570706f72742d7368656c6c93ca00000000ca00000000ca0000000094ca00000000ca00000000ca00000000ca3f80000093ca00000000ca00000000ca4234000093ca41900000ca41900000ca42c00000ac537570706f72745368656c6c0ab152656e646572416e64436f6c6c69646572a090a0a0bc323032362d30352d32395430303a30303a30302e303030303030305a");

            // V3: CultGeometryBuildRequest
            var v3Req = new CultGeometryBuildRequest
            {
                RequestId = "req-golden-0",
                DomainKey = new CultRecordRef<CultGeometryDomainDocument>(v2Key),
                WorkerGroup = "ragnarok-column-workers",
                CameraPosition = [36f, -42f, 30f],
                FrustumMin = [-75f, -75f, -30f],
                FrustumMax = [75f, 75f, 120f],
                ViewportHeightPixels = 1080f,
                VerticalFovRadians = 1.0471976f,
                TargetError = 0.01f,
                TriangleBudget = 10_000,
                ColliderBudget = 10_000,
                SemanticFilter = ["Column", "RoadSpine"],
                RequestedChunkKeys = ["chunk/a"],
                DirtyDomainKeys = ["ragnarok-column/stellarator-column-00"],
                CreatedAt = "2026-05-29T00:00:01.0000000Z"
            };
            var v3Key = CultGeometryBuildRequest.CreateRecordKey(v3Req);
            v3Key.Value.Should().Be("geometry:request:92a9101b5cd1ea28821323418daf2eef5e25eb0c199bcb75957053e88279f72d");
            Convert.ToHexString(CultDocumentMessagePackSerialization.SerializeUntyped(v3Req, typeof(CultGeometryBuildRequest))).ToLowerInvariant()
                .Should().Be("9fac7265712d676f6c64656e2d30d95067656f6d657472793a646f6d61696e3a65396336386665333436666564633461353631616234626232613839336164623265393331316261303964646563396332633432376139666330333464643731b77261676e61726f6b2d636f6c756d6e2d776f726b65727393ca42100000cac2280000ca41f0000093cac2960000cac2960000cac1f0000093ca42960000ca42960000ca42f00000ca44870000ca3f860a92ca3c23d70acd2710cd271092a6436f6c756d6ea9526f61645370696e6591a76368756e6b2f6191d9257261676e61726f6b2d636f6c756d6e2f7374656c6c617261746f722d636f6c756d6e2d3030bc323032362d30352d32395430303a30303a30312e303030303030305a");

            // V4: CultGeometrySelectedCutManifest
            var v4Cut = new CultGeometrySelectedCutManifest
            {
                CutId = "cut-golden-0",
                RequestKey = new CultRecordRef<CultGeometryBuildRequest>(v3Key),
                SelectedNodes = ["ragnarok-column/stellarator-column-00"],
                DeferredChildRequests = ["ragnarok-column/stellarator-column-00/child-0"],
                ParentFallbackNodes = [],
                Diagnostics =
                [
                    new CultGeometryContributionRow
                    {
                        DomainKey = "ragnarok-column/stellarator-column-00",
                        Kind = "Column",
                        Contribution = 1.5f,
                        ProjectedScreenError = 2.25f,
                        SemanticPriority = 0.5f,
                        EstimatedTriangleCost = 100,
                        ChildCost = 50,
                        RemainingTriangleBudget = 900,
                        Requested = true,
                        Dirty = false,
                        Selected = true,
                        UsedFallback = false,
                        DeferredByBudget = false,
                        Id = string.Empty
                    }
                ]
            };
            CultGeometrySelectedCutManifest.CreateRecordKey(v4Cut).Value
                .Should().Be("geometry:cut:3e52a374f9310ffbec62149d564e2700a68c14a006cda7a70659b79594d42d17");
            Convert.ToHexString(CultDocumentMessagePackSerialization.SerializeUntyped(v4Cut, typeof(CultGeometrySelectedCutManifest))).ToLowerInvariant()
                .Should().Be("96ac6375742d676f6c64656e2d30d95167656f6d657472793a726571756573743a3932613931303162356364316561323838323133323334313864616632656566356532356562306331393962636237353935373035336538383237396637326491d9257261676e61726f6b2d636f6c756d6e2f7374656c6c617261746f722d636f6c756d6e2d303091d92d7261676e61726f6b2d636f6c756d6e2f7374656c6c617261746f722d636f6c756d6e2d30302f6368696c642d3090919ed9257261676e61726f6b2d636f6c756d6e2f7374656c6c617261746f722d636f6c756d6e2d3030a6436f6c756d6eca3fc00000ca40100000ca3f0000006432cd0384c3c2c3c2c2a0");

            // V5a: empty mesh
            var v5aEmpty = new CultGeometryTriangleMesh();
            v5aEmpty.StableFingerprint().Should().Be("5c2e9c85563f182c0c532da29cf9d0372093b9ea1149a078609e2dccc9b11402");
            Convert.ToHexString(MessagePackSerializer.Serialize(v5aEmpty, options)).ToLowerInvariant()
                .Should().Be("959090909090");

            // V5b & V5c: sample mesh + chunk (ColliderMesh = null)
            var v5cChunk = SampleChunk();
            v5cChunk.RenderMesh.StableFingerprint().Should().Be("3a7781bc21d1a2e133b628ef9d2f9bde65366716b2bfb3af73be62e5e5b46538");
            Convert.ToHexString(MessagePackSerializer.Serialize(v5cChunk.RenderMesh, options)).ToLowerInvariant()
                .Should().Be("9599ca00000000ca00000000ca00000000ca3f800000ca00000000ca00000000ca00000000ca3f800000ca0000000099ca00000000ca00000000ca3f800000ca00000000ca00000000ca3f800000ca00000000ca00000000ca3f80000096ca00000000ca00000000ca3f800000ca00000000ca00000000ca3f800000930001029114");
            CultGeometryChunkArtifact.CreateRecordKey(v5cChunk).Value
                .Should().Be("geometry:chunk:06d4339ec3d806c8c6f67c916f7fe1b25b02c51a730b4cb56f8955193247e709");
            Convert.ToHexString(CultDocumentMessagePackSerialization.SerializeUntyped(v5cChunk, typeof(CultGeometryChunkArtifact))).ToLowerInvariant()
                .Should().Be("9ebf6368756e6b2f7261676e61726f6b2d636f6c756d6e2f636f6c756d6e2d3030b167656f6d657472793a6375743a74657374a86375742d7465737493cabf800000cabf800000ca0000000093ca3f800000ca3f800000ca3f80000091d9257261676e61726f6b2d636f6c756d6e2f7374656c6c617261746f722d636f6c756d6e2d303091d9337261676e61726f6b2d636f6c756d6e2f7374656c6c617261746f722d636f6c756d6e2d30302f636c61696d2f737570706f72749599ca00000000ca00000000ca00000000ca3f800000ca00000000ca00000000ca00000000ca3f800000ca0000000099ca00000000ca00000000ca3f800000ca00000000ca00000000ca3f800000ca00000000ca00000000ca3f80000096ca00000000ca00000000ca3f800000ca00000000ca00000000ca3f800000930001029114c0010000cd04d2c3");

            // V5d: ChunkArtifact (ColliderMesh = empty mesh)
            var v5dChunk = SampleChunk();
            v5dChunk.ColliderMesh = v5aEmpty;
            CultGeometryChunkArtifact.CreateRecordKey(v5dChunk).Value
                .Should().Be("geometry:chunk:2d038ff67bd22645cc05aa4e931cd204aafcfed9512845a180c6af5db5a89e55");

            // V6a/b/c: Domain key ambiguity & UTF-8 byte length
            var v6a = CultGeometryDomainDocument.CreateRecordKey(new CultGeometryDomainDocument
            {
                RootKey = "a\u001fb",
                SourceRuntime = "c",
                Root = null!
            });
            var v6b = CultGeometryDomainDocument.CreateRecordKey(new CultGeometryDomainDocument
            {
                RootKey = "a",
                SourceRuntime = "b\u001fc",
                Root = null!
            });
            v6a.Value.Should().Be("geometry:domain:1067ed570f6aaa51affaa255367c3ad4997983b84b2a9aaf6891a00db4292566");
            v6b.Value.Should().Be("geometry:domain:7952c24b2227d58f1e38428c987ca54c74e1652e8dd307058f19145c7d46fa21");
            v6b.Should().NotBe(v6a);

            var v6c = CultGeometryDomainDocument.CreateRecordKey(new CultGeometryDomainDocument
            {
                RootKey = "café",
                SourceRuntime = "rt",
                Root = null!
            });
            v6c.Value.Should().Be("geometry:domain:66c0eacbacdab52f5f9f2fcf5089c65588e89c235af9fc811e5953161e4fce62");

            // V6d/e/f/g: SelectedCut list & delimiter separation
            static CultRecordKey MakeCutKey(string[] selected) => CultGeometrySelectedCutManifest.CreateRecordKey(new CultGeometrySelectedCutManifest
            {
                RequestKey = new CultRecordRef<CultGeometryBuildRequest>(new CultRecordKey("r")),
                CutId = "c",
                SelectedNodes = selected,
                DeferredChildRequests = [],
                ParentFallbackNodes = []
            });
            var v6d = MakeCutKey([]);
            var v6e = MakeCutKey([string.Empty]);
            var v6f = MakeCutKey(["a\u001eb"]);
            var v6g = MakeCutKey(["a", "b"]);
            v6d.Value.Should().Be("geometry:cut:c06014c1966284bd031126feb9e60eace13a6aa0e93845b5fe1d863d3d56848e");
            v6e.Value.Should().Be("geometry:cut:2a8b2a2fb5c8d0173ed73f7ed32511afff20129d9cbf1b823c4acd5eb30e0b4f");
            v6e.Should().NotBe(v6d);
            v6f.Value.Should().Be("geometry:cut:9df5fdf683359e1f5550348756cca30d4d61e0f5fc821d21de908def1dfe14bc");
            v6g.Value.Should().Be("geometry:cut:0d4bc025744028b27631432d91e6578c610169c9bee2cf8fe26d0c2bd21c12ff");
            v6g.Should().NotBe(v6f);

            // V6h: Float canonicalization (-0.0 -> +0.0, all NaNs -> 7fc00000, +/-Inf preserved)
            var v6hA = new CultGeometryTriangleMesh
            {
                Positions = [0.0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity]
            };
            var v6hB = new CultGeometryTriangleMesh
            {
                Positions = [-0.0f, BitConverter.Int32BitsToSingle(unchecked((int)0xffc01234)), float.PositiveInfinity, float.NegativeInfinity]
            };
            v6hA.StableFingerprint().Should().Be("0c67255ecd52352e8a358a0bf58036d9201990b5ad8060f2db581eabf7a56d22");
            v6hB.StableFingerprint().Should().Be(v6hA.StableFingerprint());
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
                // .v2 interoperability fixtures emitted by ragnarok_cultcache_export.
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
