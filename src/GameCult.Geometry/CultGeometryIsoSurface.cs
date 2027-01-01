using System;
using System.Collections.Generic;
using CultMath;

namespace GameCult.Geometry
{
    /// <summary>
    /// Extracts engine-neutral triangle meshes from sampled scalar fields.
    /// </summary>
    public static class CultGeometryIsoSurface
    {
        private static readonly float3[] CubeCorners =
        {
            new(0f, 0f, 0f),
            new(1f, 0f, 0f),
            new(1f, 1f, 0f),
            new(0f, 1f, 0f),
            new(0f, 0f, 1f),
            new(1f, 0f, 1f),
            new(1f, 1f, 1f),
            new(0f, 1f, 1f),
        };

        // A fixed six-tetrahedra decomposition keeps neighboring cube faces consistent.
        private static readonly int[,] CubeTetrahedra =
        {
            { 0, 5, 1, 6 },
            { 0, 1, 2, 6 },
            { 0, 2, 3, 6 },
            { 0, 3, 7, 6 },
            { 0, 7, 4, 6 },
            { 0, 4, 5, 6 },
        };

        /// <summary>
        /// Extracts the <paramref name="isoValue"/> surface with marching tetrahedra.
        /// Values less than or equal to the isovalue are treated as inside.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="samples"/> is null.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="samples"/> is too small or has a non-finite sample, or
        /// <paramref name="isoValue"/> or a component of <paramref name="origin"/> is non-finite.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="cellSize"/> is non-positive or infinite.</exception>
        /// <remarks>
        /// Non-finite results from otherwise-finite inputs (for example an extreme
        /// <paramref name="cellSize"/> or samples near float's magnitude limit producing an
        /// infinite vertex position) are a float-domain overflow, not a validated input error;
        /// this method does not range-check magnitudes for that case.
        /// </remarks>
        public static CultGeometryTriangleMesh Extract(
            float[,,] samples,
            float isoValue = 0f,
            float3 origin = default,
            float cellSize = 1f)
        {
            if (samples == null) throw new ArgumentNullException(nameof(samples));
            if (samples.GetLength(0) < 2 || samples.GetLength(1) < 2 || samples.GetLength(2) < 2)
            {
                throw new ArgumentException("An isosurface field requires at least two samples on every axis.", nameof(samples));
            }

            foreach (var sample in samples)
            {
                if (!float.IsFinite(sample))
                {
                    throw new ArgumentException("An isosurface field requires every sample to be finite.", nameof(samples));
                }
            }

            if (!float.IsFinite(isoValue))
            {
                throw new ArgumentException("The isovalue must be finite.", nameof(isoValue));
            }

            if (!float.IsFinite(origin.x) || !float.IsFinite(origin.y) || !float.IsFinite(origin.z))
            {
                throw new ArgumentException("The origin must be finite.", nameof(origin));
            }

            if (!(cellSize > 0f) || float.IsInfinity(cellSize))
            {
                throw new ArgumentOutOfRangeException(nameof(cellSize), "Cell size must be finite and positive.");
            }

            var positions = new List<float>();
            var normals = new List<float>();
            var indices = new List<uint>();
            var cornerPositions = new float3[8];
            var cornerValues = new float[8];
            var tetraPositions = new float3[4];
            var tetraValues = new float[4];

            for (var x = 0; x < samples.GetLength(0) - 1; x++)
            for (var y = 0; y < samples.GetLength(1) - 1; y++)
            for (var z = 0; z < samples.GetLength(2) - 1; z++)
            {
                var cubeOrigin = origin + new float3(x, y, z) * cellSize;
                for (var corner = 0; corner < CubeCorners.Length; corner++)
                {
                    var offset = CubeCorners[corner];
                    cornerPositions[corner] = cubeOrigin + offset * cellSize;
                    cornerValues[corner] = samples[
                        x + (int)offset.x,
                        y + (int)offset.y,
                        z + (int)offset.z];
                }

                for (var tetrahedron = 0; tetrahedron < CubeTetrahedra.GetLength(0); tetrahedron++)
                {
                    for (var vertex = 0; vertex < 4; vertex++)
                    {
                        var corner = CubeTetrahedra[tetrahedron, vertex];
                        tetraPositions[vertex] = cornerPositions[corner];
                        tetraValues[vertex] = cornerValues[corner];
                    }

                    PolygonizeTetrahedron(tetraPositions, tetraValues, isoValue, positions, normals, indices);
                }
            }

            return new CultGeometryTriangleMesh
            {
                Positions = positions.ToArray(),
                Normals = normals.ToArray(),
                Indices = indices.ToArray(),
                Uvs = Array.Empty<float>(),
                TriangleMaterials = new uint[indices.Count / 3],
            };
        }

        private static void PolygonizeTetrahedron(
            float3[] positions,
            float[] values,
            float isoValue,
            List<float> outputPositions,
            List<float> outputNormals,
            List<uint> outputIndices)
        {
            Span<int> inside = stackalloc int[4];
            Span<int> outside = stackalloc int[4];
            var insideCount = 0;
            var outsideCount = 0;

            for (var vertex = 0; vertex < 4; vertex++)
            {
                if (values[vertex] <= isoValue) inside[insideCount++] = vertex;
                else outside[outsideCount++] = vertex;
            }

            if (insideCount == 0 || insideCount == 4) return;

            var outward = Centroid(positions, outside, outsideCount) - Centroid(positions, inside, insideCount);
            if (insideCount == 1 || outsideCount == 1)
            {
                var loneIsInside = insideCount == 1;
                var lone = loneIsInside ? inside[0] : outside[0];
                var others = loneIsInside ? outside : inside;
                var a = Interpolate(positions[lone], values[lone], positions[others[0]], values[others[0]], isoValue);
                var b = Interpolate(positions[lone], values[lone], positions[others[1]], values[others[1]], isoValue);
                var c = Interpolate(positions[lone], values[lone], positions[others[2]], values[others[2]], isoValue);
                EmitOrientedTriangle(a, b, c, outward, outputPositions, outputNormals, outputIndices);
                return;
            }

            var p00 = Interpolate(positions[inside[0]], values[inside[0]], positions[outside[0]], values[outside[0]], isoValue);
            var p01 = Interpolate(positions[inside[0]], values[inside[0]], positions[outside[1]], values[outside[1]], isoValue);
            var p10 = Interpolate(positions[inside[1]], values[inside[1]], positions[outside[0]], values[outside[0]], isoValue);
            var p11 = Interpolate(positions[inside[1]], values[inside[1]], positions[outside[1]], values[outside[1]], isoValue);
            EmitOrientedTriangle(p00, p01, p11, outward, outputPositions, outputNormals, outputIndices);
            EmitOrientedTriangle(p00, p11, p10, outward, outputPositions, outputNormals, outputIndices);
        }

        private static float3 Interpolate(float3 first, float firstValue, float3 second, float secondValue, float isoValue)
        {
            var amount = ((double)isoValue - firstValue) / ((double)secondValue - firstValue);
            return new float3(
                (float)(first.x + ((double)second.x - first.x) * amount),
                (float)(first.y + ((double)second.y - first.y) * amount),
                (float)(first.z + ((double)second.z - first.z) * amount));
        }

        private static double3 Centroid(float3[] positions, Span<int> vertices, int count)
        {
            var sum = double3.zero;
            for (var index = 0; index < count; index++)
            {
                var p = positions[vertices[index]];
                sum += new double3(p.x, p.y, p.z);
            }

            return sum / count;
        }

        private static void EmitOrientedTriangle(
            float3 a,
            float3 b,
            float3 c,
            double3 outward,
            List<float> positions,
            List<float> normals,
            List<uint> indices)
        {
            var ab = new double3((double)b.x - a.x, (double)b.y - a.y, (double)b.z - a.z);
            var ac = new double3((double)c.x - a.x, (double)c.y - a.y, (double)c.z - a.z);
            var rawNormal = new double3(
                ab.y * ac.z - ab.z * ac.y,
                ab.z * ac.x - ab.x * ac.z,
                ab.x * ac.y - ab.y * ac.x);
            var dot = rawNormal.x * outward.x + rawNormal.y * outward.y + rawNormal.z * outward.z;
            if (dot < 0.0)
            {
                (b, c) = (c, b);
                rawNormal = -rawNormal;
            }

            // A degenerate triangle (an inside vertex exactly on the isovalue) has no area and gets a zero
            // normal; scale by maxAbs in double before normalizing so extreme cell sizes do not underflow or overflow.
            var maxAbs = Math.Max(Math.Abs(rawNormal.x), Math.Max(Math.Abs(rawNormal.y), Math.Abs(rawNormal.z)));
            var normal = float3.zero;
            if (maxAbs > 0.0 && double.IsFinite(maxAbs))
            {
                var scaled = rawNormal / maxAbs;
                var length = Math.Sqrt(scaled.x * scaled.x + scaled.y * scaled.y + scaled.z * scaled.z);
                if (length > 0.0 && double.IsFinite(length))
                {
                    normal = new float3(
                        (float)(scaled.x / length),
                        (float)(scaled.y / length),
                        (float)(scaled.z / length));
                }
            }
            var firstIndex = (uint)(positions.Count / 3);
            Append(a, positions);
            Append(b, positions);
            Append(c, positions);
            for (var vertex = 0; vertex < 3; vertex++) Append(normal, normals);
            indices.Add(firstIndex);
            indices.Add(firstIndex + 1);
            indices.Add(firstIndex + 2);
        }

        private static void Append(float3 value, List<float> destination)
        {
            destination.Add(value.x);
            destination.Add(value.y);
            destination.Add(value.z);
        }
    }
}
