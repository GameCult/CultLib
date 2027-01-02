using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using GameCult.Caching;
using MessagePack;
using static GameCult.Geometry.CultGeometryDocuments;

namespace GameCult.Geometry
{
    /// <summary>
    /// Schema versions for CultCache-native geometry pipeline documents.
    /// </summary>
    public static class CultGeometrySchemaVersions
    {
        public const string Domain = "gamecult.geometry.domain.v2";
        public const string BuildRequest = "gamecult.geometry.build_request.v2";
        public const string SelectedCut = "gamecult.geometry.selected_cut.v2";
        public const string ChunkArtifact = "gamecult.geometry.chunk_artifact.v2";
    }

    /// <summary>
    /// CultCache document containing a hierarchical geometry domain tree.
    /// </summary>
    [MessagePackObject]
    [CultDocument("gamecult.geometry.domain", CultGeometrySchemaVersions.Domain)]
    public sealed class CultGeometryDomainDocument
    {
        [Key(0)]
        [CultName]
        public string DomainId { get; set; } = string.Empty;

        [Key(1)]
        [CultRole]
        public string RootKey { get; set; } = string.Empty;

        [Key(2)]
        public string SourceRuntime { get; set; } = string.Empty;

        [Key(3)]
        public CultGeometryDomainNode Root { get; set; } = new CultGeometryDomainNode();

        [Key(4)]
        public string CreatedAt { get; set; } = string.Empty;

        public static CultRecordKey CreateRecordKey(CultGeometryDomainDocument domain)
        {
            if (domain == null) throw new ArgumentNullException(nameof(domain));
            domain.Root?.ValidateGraph();

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();

            AppendString(hash, CultGeometrySchemaVersions.Domain, buffer, encoder);
            AppendString(hash, domain.RootKey, buffer, encoder);
            AppendString(hash, domain.SourceRuntime, buffer, encoder);
            if (domain.Root == null)
            {
                AppendU8(hash, 0);
            }
            else
            {
                AppendU8(hash, 1);
                domain.Root.AppendNodeBody(hash, buffer, encoder);
            }

            return new CultRecordKey("geometry:domain:" + FormatSha256Hex(hash));
        }
    }

    /// <summary>
    /// One node in a geometry domain tree.
    /// </summary>
    [MessagePackObject]
    public sealed class CultGeometryDomainNode
    {
        [Key(7)]
        [CultElementId]
        public string Id { get; set; } = string.Empty;

        [Key(0)]
        public string Name { get; set; } = string.Empty;

        [Key(1)]
        public string Kind { get; set; } = string.Empty;

        [Key(2)]
        public float[] Translation { get; set; } = Array.Empty<float>();

        [Key(3)]
        public float[] RotationXyzw { get; set; } = Array.Empty<float>();

        [Key(4)]
        public ulong Seed { get; set; }

        [Key(5)]
        public CultGeometryFeatureClaim[] Claims { get; set; } = Array.Empty<CultGeometryFeatureClaim>();

        [Key(6)]
        public CultGeometryDomainNode[] Children { get; set; } = Array.Empty<CultGeometryDomainNode>();

        private const int MaxUnfoldedFingerprintBytes = 16 * 1024 * 1024;
        private const int MaxUnfoldedNodeVisits = 250_000;

        public string StableFingerprint()
        {
            ValidateGraph();

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();

            AppendString(hash, "gamecult.geometry.domain_node.v2", buffer, encoder);
            AppendNodeBody(hash, buffer, encoder);
            return FormatSha256Hex(hash);
        }

        internal void AppendNodeBody(IncrementalHash hash, Span<byte> utf8Buffer, Encoder encoder)
        {
            var stack = new Stack<(CultGeometryDomainNode? Node, bool WritePresence)>();
            stack.Push((this, false));

            while (stack.Count > 0)
            {
                var (node, writePresence) = stack.Pop();
                if (writePresence)
                {
                    if (node == null)
                    {
                        AppendU8(hash, 0);
                        continue;
                    }

                    AppendU8(hash, 1);
                }

                AppendString(hash, node!.Name, utf8Buffer, encoder);
                AppendString(hash, node.Kind, utf8Buffer, encoder);
                AppendStableFloatList(hash, node.Translation, utf8Buffer);
                AppendStableFloatList(hash, node.RotationXyzw, utf8Buffer);
                AppendU64(hash, node.Seed);

                var claims = node.Claims ?? Array.Empty<CultGeometryFeatureClaim>();
                AppendU32(hash, checked((uint)claims.Length));
                for (var i = 0; i < claims.Length; i++)
                {
                    var claim = claims[i];
                    if (claim == null)
                    {
                        AppendU8(hash, 0);
                    }
                    else
                    {
                        AppendU8(hash, 1);
                        claim.AppendBody(hash, utf8Buffer, encoder);
                    }
                }

                var children = node.Children ?? Array.Empty<CultGeometryDomainNode>();
                AppendU32(hash, checked((uint)children.Length));
                for (var i = children.Length - 1; i >= 0; i--)
                {
                    stack.Push((children[i], true));
                }
            }
        }

        internal void ValidateGraph()
        {
            var memo = new Dictionary<CultGeometryDomainNode, NodeMeasureData>(ReferenceComparer.Instance);
            var ancestors = new HashSet<CultGeometryDomainNode>(ReferenceComparer.Instance);
            var stack = new Stack<(CultGeometryDomainNode Node, bool Expanded)>();
            stack.Push((this, false));

            while (stack.Count > 0)
            {
                var (node, expanded) = stack.Pop();
                if (!expanded)
                {
                    if (memo.ContainsKey(node))
                    {
                        continue;
                    }

                    if (!ancestors.Add(node))
                    {
                        throw new InvalidOperationException("Cycle detected in CultGeometryDomainNode graph.");
                    }

                    stack.Push((node, true));
                    var children = node.Children ?? Array.Empty<CultGeometryDomainNode>();
                    if (children.Length > MaxUnfoldedFingerprintBytes)
                    {
                        throw new InvalidOperationException(
                            $"CultGeometryDomainNode unfolded fingerprint exceeds maximum length of {MaxUnfoldedFingerprintBytes} bytes.");
                    }

                    for (var i = children.Length - 1; i >= 0; i--)
                    {
                        var child = children[i];
                        if (child != null && !memo.ContainsKey(child))
                        {
                            if (ancestors.Contains(child))
                            {
                                throw new InvalidOperationException("Cycle detected in CultGeometryDomainNode graph.");
                            }

                            stack.Push((child, false));
                        }
                    }
                }
                else
                {
                    ancestors.Remove(node);
                    if (memo.ContainsKey(node))
                    {
                        continue;
                    }

                    var claims = node.Claims ?? Array.Empty<CultGeometryFeatureClaim>();
                    if (claims.Length > MaxUnfoldedFingerprintBytes)
                    {
                        throw new InvalidOperationException(
                            $"CultGeometryDomainNode unfolded fingerprint exceeds maximum length of {MaxUnfoldedFingerprintBytes} bytes.");
                    }

                    var children = node.Children ?? Array.Empty<CultGeometryDomainNode>();
                    long totalBytes = 4L + Utf8ByteCount(node.Name);
                    ThrowIfFingerprintExceedsLimit(totalBytes);

                    totalBytes += 4L + Utf8ByteCount(node.Kind);
                    ThrowIfFingerprintExceedsLimit(totalBytes);

                    totalBytes += 4L + (node.Translation?.Length ?? 0) * 8L;
                    ThrowIfFingerprintExceedsLimit(totalBytes);

                    totalBytes += 4L + (node.RotationXyzw?.Length ?? 0) * 8L;
                    ThrowIfFingerprintExceedsLimit(totalBytes);

                    totalBytes += 8L; // Seed
                    totalBytes += 4L; // Claims list count
                    ThrowIfFingerprintExceedsLimit(totalBytes);

                    for (var i = 0; i < claims.Length; i++)
                    {
                        totalBytes += 1L; // opt presence
                        var claim = claims[i];
                        if (claim != null)
                        {
                            totalBytes += claim.MeasureEncodedByteLength();
                        }

                        ThrowIfFingerprintExceedsLimit(totalBytes);
                    }

                    totalBytes += 4L; // Children list count
                    ThrowIfFingerprintExceedsLimit(totalBytes);

                    long unfoldedVisits = 1L;
                    for (var i = 0; i < children.Length; i++)
                    {
                        totalBytes += 1L; // opt presence
                        var child = children[i];
                        if (child != null)
                        {
                            var childData = memo[child];
                            totalBytes += childData.UnfoldedBytes;
                            unfoldedVisits += childData.UnfoldedVisits;
                        }

                        ThrowIfFingerprintExceedsLimit(totalBytes);
                        if (unfoldedVisits > MaxUnfoldedNodeVisits)
                        {
                            throw new InvalidOperationException(
                                $"CultGeometryDomainNode unfolded node visits exceed maximum of {MaxUnfoldedNodeVisits}.");
                        }
                    }

                    memo[node] = new NodeMeasureData(totalBytes, unfoldedVisits);
                }
            }
        }

        private static void ThrowIfFingerprintExceedsLimit(long length)
        {
            if (length > MaxUnfoldedFingerprintBytes)
            {
                throw new InvalidOperationException(
                    $"CultGeometryDomainNode unfolded fingerprint exceeds maximum length of {MaxUnfoldedFingerprintBytes} bytes.");
            }
        }

        private readonly struct NodeMeasureData
        {
            public NodeMeasureData(long unfoldedBytes, long unfoldedVisits)
            {
                UnfoldedBytes = unfoldedBytes;
                UnfoldedVisits = unfoldedVisits;
            }

            public long UnfoldedBytes { get; }

            public long UnfoldedVisits { get; }
        }

        private sealed class ReferenceComparer : IEqualityComparer<CultGeometryDomainNode>
        {
            public static readonly ReferenceComparer Instance = new();

            public bool Equals(CultGeometryDomainNode? x, CultGeometryDomainNode? y) => ReferenceEquals(x, y);

            public int GetHashCode(CultGeometryDomainNode obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }

    /// <summary>
    /// A domain feature claim before CSG lowering.
    /// </summary>
    [MessagePackObject]
    public sealed class CultGeometryFeatureClaim
    {
        [Key(8)]
        [CultElementId]
        public string Id { get; set; } = string.Empty;

        [Key(0)]
        public string Name { get; set; } = string.Empty;

        [Key(1)]
        public float[] Translation { get; set; } = Array.Empty<float>();

        [Key(2)]
        public float[] RotationXyzw { get; set; } = Array.Empty<float>();

        [Key(3)]
        public float[] SupportCenter { get; set; } = Array.Empty<float>();

        [Key(4)]
        public float[] SupportSize { get; set; } = Array.Empty<float>();

        [Key(5)]
        public string Kind { get; set; } = string.Empty;

        [Key(6)]
        public uint Material { get; set; }

        [Key(7)]
        public string LoweringPolicy { get; set; } = string.Empty;

        public string StableFingerprint()
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();

            AppendString(hash, "gamecult.geometry.feature_claim.v2", buffer, encoder);
            AppendBody(hash, buffer, encoder);
            return FormatSha256Hex(hash);
        }

        internal void AppendBody(IncrementalHash hash, Span<byte> utf8Buffer, Encoder encoder)
        {
            AppendString(hash, Name, utf8Buffer, encoder);
            AppendStableFloatList(hash, Translation, utf8Buffer);
            AppendStableFloatList(hash, RotationXyzw, utf8Buffer);
            AppendStableFloatList(hash, SupportCenter, utf8Buffer);
            AppendStableFloatList(hash, SupportSize, utf8Buffer);
            AppendString(hash, Kind, utf8Buffer, encoder);
            AppendU32(hash, Material);
            AppendString(hash, LoweringPolicy, utf8Buffer, encoder);
        }

        internal long MeasureEncodedByteLength() =>
            32L
            + Utf8ByteCount(Name)
            + (Translation?.Length ?? 0) * 8L
            + (RotationXyzw?.Length ?? 0) * 8L
            + (SupportCenter?.Length ?? 0) * 8L
            + (SupportSize?.Length ?? 0) * 8L
            + Utf8ByteCount(Kind)
            + Utf8ByteCount(LoweringPolicy);
    }

    /// <summary>
    /// CultCache document requesting one geometry LOD build.
    /// </summary>
    [MessagePackObject]
    [CultDocument("gamecult.geometry.build_request", CultGeometrySchemaVersions.BuildRequest)]
    public sealed class CultGeometryBuildRequest
    {
        [Key(0)]
        [CultName]
        public string RequestId { get; set; } = string.Empty;

        [Key(1)]
        public CultRecordRef<CultGeometryDomainDocument> DomainKey { get; set; }

        [Key(2)]
        [CultRole]
        public string WorkerGroup { get; set; } = string.Empty;

        [Key(3)]
        public float[] CameraPosition { get; set; } = Array.Empty<float>();

        [Key(4)]
        public float[] FrustumMin { get; set; } = Array.Empty<float>();

        [Key(5)]
        public float[] FrustumMax { get; set; } = Array.Empty<float>();

        [Key(6)]
        public float ViewportHeightPixels { get; set; }

        [Key(7)]
        public float VerticalFovRadians { get; set; }

        [Key(8)]
        public float TargetError { get; set; }

        [Key(9)]
        public int TriangleBudget { get; set; }

        [Key(10)]
        public int ColliderBudget { get; set; }

        [Key(11)]
        public string[] SemanticFilter { get; set; } = Array.Empty<string>();

        [Key(12)]
        public string[] RequestedChunkKeys { get; set; } = Array.Empty<string>();

        [Key(13)]
        public string[] DirtyDomainKeys { get; set; } = Array.Empty<string>();

        [Key(14)]
        public string CreatedAt { get; set; } = string.Empty;

        public static CultRecordKey CreateRecordKey(CultGeometryBuildRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();

            AppendString(hash, CultGeometrySchemaVersions.BuildRequest, buffer, encoder);
            AppendString(hash, request.DomainKey.Key.Value, buffer, encoder);
            AppendString(hash, request.WorkerGroup, buffer, encoder);
            AppendStableFloatList(hash, request.CameraPosition, buffer);
            AppendStableFloatList(hash, request.FrustumMin, buffer);
            AppendStableFloatList(hash, request.FrustumMax, buffer);
            AppendStableFloat(hash, request.ViewportHeightPixels);
            AppendStableFloat(hash, request.VerticalFovRadians);
            AppendStableFloat(hash, request.TargetError);
            AppendI32(hash, request.TriangleBudget);
            AppendI32(hash, request.ColliderBudget);
            AppendStringList(hash, request.SemanticFilter, buffer, encoder);
            AppendStringList(hash, request.RequestedChunkKeys, buffer, encoder);
            AppendStringList(hash, request.DirtyDomainKeys, buffer, encoder);

            return new CultRecordKey("geometry:request:" + FormatSha256Hex(hash));
        }
    }

    /// <summary>
    /// CultCache document describing the selected domain cut produced for one build request.
    /// </summary>
    [MessagePackObject]
    [CultDocument("gamecult.geometry.selected_cut", CultGeometrySchemaVersions.SelectedCut)]
    public sealed class CultGeometrySelectedCutManifest
    {
        [Key(0)]
        [CultName]
        public string CutId { get; set; } = string.Empty;

        [Key(1)]
        public CultRecordRef<CultGeometryBuildRequest> RequestKey { get; set; }

        [Key(2)]
        public string[] SelectedNodes { get; set; } = Array.Empty<string>();

        [Key(3)]
        public string[] DeferredChildRequests { get; set; } = Array.Empty<string>();

        [Key(4)]
        public string[] ParentFallbackNodes { get; set; } = Array.Empty<string>();

        [Key(5)]
        public CultGeometryContributionRow[] Diagnostics { get; set; } = Array.Empty<CultGeometryContributionRow>();

        public static CultRecordKey CreateRecordKey(CultGeometrySelectedCutManifest cut)
        {
            if (cut == null) throw new ArgumentNullException(nameof(cut));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();

            AppendString(hash, CultGeometrySchemaVersions.SelectedCut, buffer, encoder);
            AppendString(hash, cut.RequestKey.Key.Value, buffer, encoder);
            AppendString(hash, cut.CutId, buffer, encoder);
            AppendStringList(hash, cut.SelectedNodes, buffer, encoder);
            AppendStringList(hash, cut.DeferredChildRequests, buffer, encoder);
            AppendStringList(hash, cut.ParentFallbackNodes, buffer, encoder);

            return new CultRecordKey("geometry:cut:" + FormatSha256Hex(hash));
        }
    }

    /// <summary>
    /// One diagnostic row explaining selected-cut pressure.
    /// </summary>
    [MessagePackObject]
    public sealed class CultGeometryContributionRow
    {
        [Key(13)]
        [CultElementId]
        public string Id { get; set; } = string.Empty;

        [Key(0)]
        public string DomainKey { get; set; } = string.Empty;

        [Key(1)]
        public string Kind { get; set; } = string.Empty;

        [Key(2)]
        public float Contribution { get; set; }

        [Key(3)]
        public float ProjectedScreenError { get; set; }

        [Key(4)]
        public float SemanticPriority { get; set; }

        [Key(5)]
        public int EstimatedTriangleCost { get; set; }

        [Key(6)]
        public int ChildCost { get; set; }

        [Key(7)]
        public int RemainingTriangleBudget { get; set; }

        [Key(8)]
        public bool Requested { get; set; }

        [Key(9)]
        public bool Dirty { get; set; }

        [Key(10)]
        public bool Selected { get; set; }

        [Key(11)]
        public bool UsedFallback { get; set; }

        [Key(12)]
        public bool DeferredByBudget { get; set; }
    }

    /// <summary>
    /// CultCache document carrying one emitted geometry chunk and its collider payload.
    /// </summary>
    [MessagePackObject]
    [CultDocument("gamecult.geometry.chunk_artifact", CultGeometrySchemaVersions.ChunkArtifact)]
    public sealed class CultGeometryChunkArtifact
    {
        [Key(0)]
        [CultName]
        public string ChunkId { get; set; } = string.Empty;

        [Key(1)]
        public CultRecordRef<CultGeometrySelectedCutManifest> CutKey { get; set; }

        [Key(2)]
        [CultRole]
        public string SelectedCutId { get; set; } = string.Empty;

        [Key(3)]
        public float[] BoundsMin { get; set; } = Array.Empty<float>();

        [Key(4)]
        public float[] BoundsMax { get; set; } = Array.Empty<float>();

        [Key(5)]
        public string[] SourceDomainKeys { get; set; } = Array.Empty<string>();

        [Key(6)]
        public string[] SourceClaimKeys { get; set; } = Array.Empty<string>();

        [Key(7)]
        public CultGeometryTriangleMesh RenderMesh { get; set; } = new CultGeometryTriangleMesh();

        [Key(8)]
        public CultGeometryTriangleMesh? ColliderMesh { get; set; }

        [Key(9)]
        public int InputBrushes { get; set; }

        [Key(10)]
        public int CandidatePairs { get; set; }

        [Key(11)]
        public int RejectedPairs { get; set; }

        [Key(12)]
        public ulong StableClipSeed { get; set; }

        [Key(13)]
        public bool SupportsParentChildCoexistence { get; set; }

        public static CultRecordKey CreateRecordKey(CultGeometryChunkArtifact chunk)
        {
            if (chunk == null) throw new ArgumentNullException(nameof(chunk));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();
            Span<byte> meshDigest = stackalloc byte[32];

            AppendString(hash, CultGeometrySchemaVersions.ChunkArtifact, buffer, encoder);
            AppendString(hash, chunk.CutKey.Key.Value, buffer, encoder);
            AppendString(hash, chunk.ChunkId, buffer, encoder);
            AppendString(hash, chunk.SelectedCutId, buffer, encoder);
            AppendStringList(hash, chunk.SourceDomainKeys, buffer, encoder);
            AppendStringList(hash, chunk.SourceClaimKeys, buffer, encoder);

            if (chunk.RenderMesh == null)
            {
                AppendU8(hash, 0);
            }
            else
            {
                chunk.RenderMesh.ComputeDigest(meshDigest);
                AppendU8(hash, 1);
                hash.AppendData(meshDigest);
            }

            if (chunk.ColliderMesh == null)
            {
                AppendU8(hash, 0);
            }
            else
            {
                chunk.ColliderMesh.ComputeDigest(meshDigest);
                AppendU8(hash, 1);
                hash.AppendData(meshDigest);
            }

            return new CultRecordKey("geometry:chunk:" + FormatSha256Hex(hash));
        }
    }

    /// <summary>
    /// Packed triangle mesh payload for CultCache persistence and CultNet replication.
    /// </summary>
    [MessagePackObject]
    public sealed class CultGeometryTriangleMesh
    {
        [Key(0)]
        public float[] Positions { get; set; } = Array.Empty<float>();

        [Key(1)]
        public float[] Normals { get; set; } = Array.Empty<float>();

        [Key(2)]
        public float[] Uvs { get; set; } = Array.Empty<float>();

        [Key(3)]
        public uint[] Indices { get; set; } = Array.Empty<uint>();

        [Key(4)]
        public uint[] TriangleMaterials { get; set; } = Array.Empty<uint>();

        [IgnoreMember]
        public int TriangleCount => (Indices?.Length ?? 0) / 3;

        public string StableFingerprint()
        {
            Span<byte> digest = stackalloc byte[32];
            ComputeDigest(digest);
            return FormatSha256Hex(digest);
        }

        internal void ComputeDigest(Span<byte> destination)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();

            AppendString(hash, "gamecult.geometry.triangle_mesh.v2", buffer, encoder);
            AppendStableFloatList(hash, Positions, buffer);
            AppendStableFloatList(hash, Normals, buffer);
            AppendStableFloatList(hash, Uvs, buffer);
            AppendU32List(hash, Indices, buffer);
            AppendU32List(hash, TriangleMaterials, buffer);

            hash.TryGetHashAndReset(destination, out _);
        }
    }

    internal static class CultGeometryDocuments
    {
        private const string HexDigits = "0123456789abcdef";

        public static string FormatSha256Hex(IncrementalHash hash)
        {
            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            return FormatSha256Hex(digest);
        }

        public static string FormatSha256Hex(ReadOnlySpan<byte> digest)
        {
            Span<char> hex = stackalloc char[digest.Length * 2];
            for (var i = 0; i < digest.Length; i++)
            {
                var b = digest[i];
                hex[i * 2] = HexDigits[b >> 4];
                hex[i * 2 + 1] = HexDigits[b & 0x0f];
            }

            return new string(hex);
        }

        internal static int Utf8ByteCount(string? value) =>
            string.IsNullOrEmpty(value) ? 0 : Encoding.UTF8.GetByteCount(value);

        public static void AppendU8(IncrementalHash hash, byte value)
        {
            Span<byte> buffer = stackalloc byte[1];
            buffer[0] = value;
            hash.AppendData(buffer);
        }

        public static void AppendU32(IncrementalHash hash, uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
            hash.AppendData(buffer);
        }

        public static void AppendI32(IncrementalHash hash, int value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buffer, value);
            hash.AppendData(buffer);
        }

        public static void AppendU64(IncrementalHash hash, ulong value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(buffer, value);
            hash.AppendData(buffer);
        }

        public static void AppendString(IncrementalHash hash, string? value, Span<byte> utf8Buffer, Encoder encoder)
        {
            var s = value ?? string.Empty;
            var byteCount = checked((uint)Encoding.UTF8.GetByteCount(s));
            AppendU32(hash, byteCount);
            AppendUtf8(hash, s, utf8Buffer, encoder);
        }

        public static void AppendStableFloat(IncrementalHash hash, float value)
        {
            Span<byte> hex = stackalloc byte[8];
            WriteStableFloatBytes(hex, value);
            hash.AppendData(hex);
        }

        public static void AppendStableFloatList(IncrementalHash hash, float[]? values, Span<byte> buffer)
        {
            if (values == null || values.Length == 0)
            {
                AppendU32(hash, 0u);
                return;
            }

            AppendU32(hash, checked((uint)values.Length));
            var pos = 0;
            for (var i = 0; i < values.Length; i++)
            {
                if (pos + 8 > buffer.Length)
                {
                    hash.AppendData(buffer.Slice(0, pos));
                    pos = 0;
                }

                WriteStableFloatBytes(buffer.Slice(pos, 8), values[i]);
                pos += 8;
            }

            if (pos > 0)
            {
                hash.AppendData(buffer.Slice(0, pos));
            }
        }

        public static void AppendU32List(IncrementalHash hash, uint[]? values, Span<byte> buffer)
        {
            if (values == null || values.Length == 0)
            {
                AppendU32(hash, 0u);
                return;
            }

            AppendU32(hash, checked((uint)values.Length));
            var pos = 0;
            for (var i = 0; i < values.Length; i++)
            {
                if (pos + 4 > buffer.Length)
                {
                    hash.AppendData(buffer.Slice(0, pos));
                    pos = 0;
                }

                BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(pos, 4), values[i]);
                pos += 4;
            }

            if (pos > 0)
            {
                hash.AppendData(buffer.Slice(0, pos));
            }
        }

        public static void AppendStringList(IncrementalHash hash, string?[]? values, Span<byte> buffer, Encoder encoder)
        {
            if (values == null || values.Length == 0)
            {
                AppendU32(hash, 0u);
                return;
            }

            AppendU32(hash, checked((uint)values.Length));
            for (var i = 0; i < values.Length; i++)
            {
                AppendString(hash, values[i], buffer, encoder);
            }
        }

        private static uint StableFloatBits(float value) =>
            float.IsNaN(value)
                ? 0x7fc00000u
                : unchecked((uint)BitConverter.SingleToInt32Bits(value == 0f ? 0f : value));

        private static void WriteStableFloatBytes(Span<byte> destination, float value)
        {
            var bits = StableFloatBits(value);
            for (var i = 7; i >= 0; i--)
            {
                destination[i] = (byte)HexDigits[(int)(bits & 0xfu)];
                bits >>= 4;
            }
        }

        public static void AppendUtf8(IncrementalHash hash, string value, Span<byte> buffer, Encoder encoder)
        {
            if (value.Length == 0)
            {
                return;
            }

            encoder.Reset();
            var chars = value.AsSpan();
            while (!chars.IsEmpty)
            {
                encoder.Convert(chars, buffer, flush: false, out var charsUsed, out var bytesUsed, out _);
                if (bytesUsed > 0)
                {
                    hash.AppendData(buffer.Slice(0, bytesUsed));
                }

                chars = chars.Slice(charsUsed);
            }

            encoder.Convert(ReadOnlySpan<char>.Empty, buffer, flush: true, out _, out var finalBytes, out _);
            if (finalBytes > 0)
            {
                hash.AppendData(buffer.Slice(0, finalBytes));
            }
        }
    }
}
