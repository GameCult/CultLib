using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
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
        public const string Domain = "gamecult.geometry.domain.v1";
        public const string BuildRequest = "gamecult.geometry.build_request.v1";
        public const string SelectedCut = "gamecult.geometry.selected_cut.v1";
        public const string ChunkArtifact = "gamecult.geometry.chunk_artifact.v1";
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
            return new CultRecordKey("geometry:domain:" + StableHash(
                domain.RootKey ?? string.Empty,
                domain.SourceRuntime ?? string.Empty,
                domain.Root?.StableFingerprint() ?? string.Empty));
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

        public string StableFingerprint()
        {
            return StableFingerprint(new HashSet<CultGeometryDomainNode>(ReferenceComparer.Instance));
        }

        private string StableFingerprint(HashSet<CultGeometryDomainNode> ancestors)
        {
            if (!ancestors.Add(this))
            {
                throw new InvalidOperationException("Cycle detected in CultGeometryDomainNode graph.");
            }

            try
            {
                var claims = Claims ?? Array.Empty<CultGeometryFeatureClaim>();
                var children = Children ?? Array.Empty<CultGeometryDomainNode>();
                var parts = new string[5 + claims.Length + children.Length];
                parts[0] = Name ?? string.Empty;
                parts[1] = Kind ?? string.Empty;
                parts[2] = StableVector(Translation);
                parts[3] = StableVector(RotationXyzw);
                parts[4] = Seed.ToString(CultureInfo.InvariantCulture);

                var offset = 5;
                for (var i = 0; i < claims.Length; i++)
                {
                    parts[offset + i] = claims[i]?.StableFingerprint() ?? string.Empty;
                }

                offset += claims.Length;
                for (var i = 0; i < children.Length; i++)
                {
                    parts[offset + i] = children[i]?.StableFingerprint(ancestors) ?? string.Empty;
                }

                return StableArray(parts);
            }
            finally
            {
                ancestors.Remove(this);
            }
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

        public string StableFingerprint() => StableArray([
            Name ?? string.Empty,
            StableVector(Translation),
            StableVector(RotationXyzw),
            StableVector(SupportCenter),
            StableVector(SupportSize),
            Kind ?? string.Empty,
            Material.ToString(CultureInfo.InvariantCulture),
            LoweringPolicy ?? string.Empty
        ]);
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
            return new CultRecordKey("geometry:request:" + StableHash(
                request.DomainKey.Key.Value ?? string.Empty,
                request.WorkerGroup ?? string.Empty,
                StableVector(request.CameraPosition),
                StableVector(request.FrustumMin),
                StableVector(request.FrustumMax),
                request.ViewportHeightPixels.ToString("R", CultureInfo.InvariantCulture),
                request.VerticalFovRadians.ToString("R", CultureInfo.InvariantCulture),
                request.TargetError.ToString("R", CultureInfo.InvariantCulture),
                request.TriangleBudget.ToString(CultureInfo.InvariantCulture),
                request.ColliderBudget.ToString(CultureInfo.InvariantCulture),
                StableArray(request.SemanticFilter),
                StableArray(request.RequestedChunkKeys),
                StableArray(request.DirtyDomainKeys)));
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
            return new CultRecordKey("geometry:cut:" + StableHash(
                cut.RequestKey.Key.Value ?? string.Empty,
                cut.CutId ?? string.Empty,
                StableArray(cut.SelectedNodes),
                StableArray(cut.DeferredChildRequests),
                StableArray(cut.ParentFallbackNodes)));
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
            return new CultRecordKey("geometry:chunk:" + StableHash(
                chunk.CutKey.Key.Value ?? string.Empty,
                chunk.ChunkId ?? string.Empty,
                chunk.SelectedCutId ?? string.Empty,
                StableArray(chunk.SourceDomainKeys),
                StableArray(chunk.SourceClaimKeys),
                chunk.RenderMesh?.StableFingerprint() ?? string.Empty,
                chunk.ColliderMesh?.StableFingerprint() ?? string.Empty));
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

        public string StableFingerprint() => StableHash(
            StableVector(Positions),
            StableVector(Normals),
            StableVector(Uvs),
            StableUIntVector(Indices),
            StableUIntVector(TriangleMaterials));
    }

    internal static class CultGeometryDocuments
    {
        private const string HexDigits = "0123456789abcdef";

        public static string StableHash(params string?[] parts)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            ReadOnlySpan<byte> separator = stackalloc byte[] { 0x1f };
            for (var i = 0; i < parts.Length; i++)
            {
                if (i > 0)
                {
                    hash.AppendData(separator);
                }

                AppendUtf8(hash, parts[i] ?? string.Empty);
            }

            Span<byte> digest = stackalloc byte[32];
            hash.TryGetHashAndReset(digest, out _);
            Span<char> hex = stackalloc char[64];
            for (var i = 0; i < digest.Length; i++)
            {
                var b = digest[i];
                hex[i * 2] = HexDigits[b >> 4];
                hex[i * 2 + 1] = HexDigits[b & 0x0f];
            }

            return new string(hex);
        }

        public static string StableVector(float[]? values)
        {
            if (values == null || values.Length == 0)
            {
                return string.Empty;
            }

            var length = checked(values.Length * 9 - 1);
            return string.Create(length, values, static (chars, items) =>
            {
                var pos = 0;
                for (var i = 0; i < items.Length; i++)
                {
                    if (i > 0)
                    {
                        chars[pos++] = ',';
                    }

                    WriteStableFloat(chars.Slice(pos, 8), items[i]);
                    pos += 8;
                }
            });
        }

        public static string StableFloat(float value)
        {
            Span<char> chars = stackalloc char[8];
            WriteStableFloat(chars, value);
            return new string(chars);
        }

        public static string StableArray(string?[]? values)
        {
            if (values == null || values.Length == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            for (var i = 0; i < values.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append('\u001e');
                }

                builder.Append(values[i] ?? string.Empty);
            }

            return builder.ToString();
        }

        public static string StableUIntVector(uint[]? values)
        {
            if (values == null || values.Length == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            for (var i = 0; i < values.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                builder.Append(values[i].ToString(CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }

        private static void WriteStableFloat(Span<char> destination, float value)
        {
            var bits = float.IsNaN(value)
                ? 0x7fc00000u
                : unchecked((uint)BitConverter.SingleToInt32Bits(value == 0f ? 0f : value));
            for (var i = 7; i >= 0; i--)
            {
                destination[i] = HexDigits[(int)(bits & 0xfu)];
                bits >>= 4;
            }
        }

        private static void AppendUtf8(IncrementalHash hash, string value)
        {
            if (value.Length == 0)
            {
                return;
            }

            var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            if (maxBytes <= 512)
            {
                Span<byte> stackBuffer = stackalloc byte[512];
                var written = Encoding.UTF8.GetBytes(value.AsSpan(), stackBuffer);
                hash.AppendData(stackBuffer.Slice(0, written));
                return;
            }

            var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                var written = Encoding.UTF8.GetBytes(value.AsSpan(), rented);
                hash.AppendData(rented.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
