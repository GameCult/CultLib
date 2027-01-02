using System;
using System.Buffers.Text;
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

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            var encoder = Encoding.UTF8.GetEncoder();
            ReadOnlySpan<byte> separator = stackalloc byte[] { 0x1f };

            AppendUtf8(hash, domain.RootKey ?? string.Empty, buffer, encoder);
            hash.AppendData(separator);
            AppendUtf8(hash, domain.SourceRuntime ?? string.Empty, buffer, encoder);
            hash.AppendData(separator);
            domain.Root?.AppendStableFingerprint(hash, buffer, encoder);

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

        private const int MaxUnfoldedFingerprintChars = 16 * 1024 * 1024;
        private const int MaxUnfoldedNodeVisits = 250_000;

        public string StableFingerprint()
        {
            var (rootLength, memo) = MeasureAndValidateGraph();
            var builder = new StringBuilder((int)rootLength);
            var stack = new Stack<EmitFrame>();
            stack.Push(EmitFrame.ForNode(this));

            while (stack.Count > 0)
            {
                var frame = stack.Pop();
                if (frame.IsSeparator)
                {
                    builder.Append('\u001e');
                    continue;
                }

                var node = frame.Node!;
                builder.Append(memo[node].Prefix);
                var children = node.Children ?? Array.Empty<CultGeometryDomainNode>();
                for (var i = children.Length - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (child != null)
                    {
                        stack.Push(EmitFrame.ForNode(child));
                    }

                    stack.Push(EmitFrame.Separator);
                }
            }

            return builder.ToString();
        }

        internal void AppendStableFingerprint(IncrementalHash hash, Span<byte> utf8Buffer, Encoder encoder)
        {
            var (_, memo) = MeasureAndValidateGraph();
            ReadOnlySpan<byte> fieldSeparator = stackalloc byte[] { 0x1e };
            var stack = new Stack<EmitFrame>();
            stack.Push(EmitFrame.ForNode(this));

            while (stack.Count > 0)
            {
                var frame = stack.Pop();
                if (frame.IsSeparator)
                {
                    hash.AppendData(fieldSeparator);
                    continue;
                }

                var node = frame.Node!;
                AppendUtf8(hash, memo[node].Prefix, utf8Buffer, encoder);
                var children = node.Children ?? Array.Empty<CultGeometryDomainNode>();
                for (var i = children.Length - 1; i >= 0; i--)
                {
                    var child = children[i];
                    if (child != null)
                    {
                        stack.Push(EmitFrame.ForNode(child));
                    }

                    stack.Push(EmitFrame.Separator);
                }
            }
        }

        private (long RootLength, Dictionary<CultGeometryDomainNode, NodeFingerprintData> Memo) MeasureAndValidateGraph()
        {
            var memo = new Dictionary<CultGeometryDomainNode, NodeFingerprintData>(ReferenceComparer.Instance);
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
                    if (children.Length > MaxUnfoldedFingerprintChars)
                    {
                        throw new InvalidOperationException(
                            $"CultGeometryDomainNode unfolded fingerprint exceeds maximum length of {MaxUnfoldedFingerprintChars} characters.");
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
                    var children = node.Children ?? Array.Empty<CultGeometryDomainNode>();
                    long prefixLength = 4L + claims.Length;
                    ThrowIfFingerprintExceedsLimit(prefixLength);

                    prefixLength += node.Name?.Length ?? 0;
                    ThrowIfFingerprintExceedsLimit(prefixLength);

                    prefixLength += node.Kind?.Length ?? 0;
                    ThrowIfFingerprintExceedsLimit(prefixLength);

                    prefixLength += StableVectorLength(node.Translation);
                    ThrowIfFingerprintExceedsLimit(prefixLength);

                    prefixLength += StableVectorLength(node.RotationXyzw);
                    ThrowIfFingerprintExceedsLimit(prefixLength);

                    prefixLength += DecimalDigits(node.Seed);
                    ThrowIfFingerprintExceedsLimit(prefixLength);

                    for (var i = 0; i < claims.Length; i++)
                    {
                        var claim = claims[i];
                        if (claim != null)
                        {
                            prefixLength += claim.MeasureStableFingerprintLength();
                            ThrowIfFingerprintExceedsLimit(prefixLength);
                        }
                    }

                    long totalLength = prefixLength;
                    long unfoldedVisits = 1L;
                    for (var i = 0; i < children.Length; i++)
                    {
                        var child = children[i];
                        if (child != null)
                        {
                            var childData = memo[child];
                            totalLength += 1L + childData.UnfoldedLength;
                            unfoldedVisits += childData.UnfoldedVisits;
                        }
                        else
                        {
                            totalLength += 1L;
                        }

                        ThrowIfFingerprintExceedsLimit(totalLength);
                        if (unfoldedVisits > MaxUnfoldedNodeVisits)
                        {
                            throw new InvalidOperationException(
                                $"CultGeometryDomainNode unfolded node visits exceed maximum of {MaxUnfoldedNodeVisits}.");
                        }
                    }

                    var prefixParts = new string[5 + claims.Length];
                    prefixParts[0] = node.Name ?? string.Empty;
                    prefixParts[1] = node.Kind ?? string.Empty;
                    prefixParts[2] = StableVector(node.Translation);
                    prefixParts[3] = StableVector(node.RotationXyzw);
                    prefixParts[4] = node.Seed.ToString(CultureInfo.InvariantCulture);

                    for (var i = 0; i < claims.Length; i++)
                    {
                        prefixParts[5 + i] = claims[i]?.StableFingerprint() ?? string.Empty;
                    }

                    var prefix = StableArray(prefixParts);
                    memo[node] = new NodeFingerprintData(totalLength, unfoldedVisits, prefix);
                }
            }

            return (memo[this].UnfoldedLength, memo);
        }

        private static void ThrowIfFingerprintExceedsLimit(long length)
        {
            if (length > MaxUnfoldedFingerprintChars)
            {
                throw new InvalidOperationException(
                    $"CultGeometryDomainNode unfolded fingerprint exceeds maximum length of {MaxUnfoldedFingerprintChars} characters.");
            }
        }

        private readonly struct NodeFingerprintData
        {
            public NodeFingerprintData(long unfoldedLength, long unfoldedVisits, string prefix)
            {
                UnfoldedLength = unfoldedLength;
                UnfoldedVisits = unfoldedVisits;
                Prefix = prefix;
            }

            public long UnfoldedLength { get; }

            public long UnfoldedVisits { get; }

            public string Prefix { get; }
        }

        private readonly struct EmitFrame
        {
            public static readonly EmitFrame Separator = new(null, true);

            private EmitFrame(CultGeometryDomainNode? node, bool isSeparator)
            {
                Node = node;
                IsSeparator = isSeparator;
            }

            public CultGeometryDomainNode? Node { get; }

            public bool IsSeparator { get; }

            public static EmitFrame ForNode(CultGeometryDomainNode node) => new(node, false);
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

        internal long MeasureStableFingerprintLength() =>
            7L
            + (Name?.Length ?? 0)
            + StableVectorLength(Translation)
            + StableVectorLength(RotationXyzw)
            + StableVectorLength(SupportCenter)
            + StableVectorLength(SupportSize)
            + (Kind?.Length ?? 0)
            + DecimalDigits(Material)
            + (LoweringPolicy?.Length ?? 0);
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

        public string StableFingerprint()
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> buffer = stackalloc byte[4096];
            ReadOnlySpan<byte> separator = stackalloc byte[] { 0x1f };

            AppendStableVector(hash, Positions, buffer);
            hash.AppendData(separator);
            AppendStableVector(hash, Normals, buffer);
            hash.AppendData(separator);
            AppendStableVector(hash, Uvs, buffer);
            hash.AppendData(separator);
            AppendStableUIntVector(hash, Indices, buffer);
            hash.AppendData(separator);
            AppendStableUIntVector(hash, TriangleMaterials, buffer);

            return FormatSha256Hex(hash);
        }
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

            return FormatSha256Hex(hash);
        }

        public static string FormatSha256Hex(IncrementalHash hash)
        {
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

        internal static long StableVectorLength(float[]? values) =>
            values == null || values.Length == 0 ? 0L : values.Length * 9L - 1L;

        internal static int DecimalDigits(ulong value)
        {
            var digits = 1;
            while (value >= 10UL)
            {
                value /= 10UL;
                digits++;
            }

            return digits;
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

        public static void AppendStableVector(IncrementalHash hash, float[]? values, Span<byte> buffer)
        {
            if (values == null || values.Length == 0)
            {
                return;
            }

            var pos = 0;
            for (var i = 0; i < values.Length; i++)
            {
                if (pos + 9 > buffer.Length)
                {
                    hash.AppendData(buffer.Slice(0, pos));
                    pos = 0;
                }

                if (i > 0)
                {
                    buffer[pos++] = (byte)',';
                }

                WriteStableFloatBytes(buffer.Slice(pos, 8), values[i]);
                pos += 8;
            }

            if (pos > 0)
            {
                hash.AppendData(buffer.Slice(0, pos));
            }
        }

        public static void AppendStableUIntVector(IncrementalHash hash, uint[]? values, Span<byte> buffer)
        {
            if (values == null || values.Length == 0)
            {
                return;
            }

            var pos = 0;
            for (var i = 0; i < values.Length; i++)
            {
                if (pos + 11 > buffer.Length)
                {
                    hash.AppendData(buffer.Slice(0, pos));
                    pos = 0;
                }

                if (i > 0)
                {
                    buffer[pos++] = (byte)',';
                }

                if (!Utf8Formatter.TryFormat(values[i], buffer.Slice(pos), out var written))
                {
                    throw new InvalidOperationException("Failed to format uint into UTF-8 buffer.");
                }

                pos += written;
            }

            if (pos > 0)
            {
                hash.AppendData(buffer.Slice(0, pos));
            }
        }

        private static uint StableFloatBits(float value) =>
            float.IsNaN(value)
                ? 0x7fc00000u
                : unchecked((uint)BitConverter.SingleToInt32Bits(value == 0f ? 0f : value));

        private static void WriteStableFloat(Span<char> destination, float value)
        {
            var bits = StableFloatBits(value);
            for (var i = 7; i >= 0; i--)
            {
                destination[i] = HexDigits[(int)(bits & 0xfu)];
                bits >>= 4;
            }
        }

        private static void WriteStableFloatBytes(Span<byte> destination, float value)
        {
            var bits = StableFloatBits(value);
            for (var i = 7; i >= 0; i--)
            {
                destination[i] = (byte)HexDigits[(int)(bits & 0xfu)];
                bits >>= 4;
            }
        }

        public static void AppendUtf8(IncrementalHash hash, string value)
        {
            if (value.Length == 0)
            {
                return;
            }

            Span<byte> buffer = stackalloc byte[4096];
            AppendUtf8(hash, value, buffer, Encoding.UTF8.GetEncoder());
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
