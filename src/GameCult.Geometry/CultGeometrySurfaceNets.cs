using System;
using System.Collections.Generic;
using CultMath;

namespace GameCult.Geometry
{
    /// <summary>
    /// Extracts engine-neutral welded quad meshes from sampled scalar fields with surface nets.
    /// </summary>
    public static class CultGeometrySurfaceNets
    {
        // +1 when (PerpAxes[axis].U, .V) is right-handed, -1 when it is mirrored (axis 1 only).
        private static readonly int[] OrientationSign = { 1, -1, 1 };

        // The perimeter loop around a crossing edge, in perpendicular (u, v) space: a proper square
        // loop (0,0) -> (1,0) -> (1,1) -> (0,1), not a diagonal cross.
        private static readonly (int U, int V)[] PerimeterLoop = { (0, 0), (1, 0), (1, 1), (0, 1) };

        /// <summary>
        /// Extracts the <paramref name="isoValue"/> surface with surface nets.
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
        public static CultGeometryQuadMesh Extract(
            float[,,] samples,
            float isoValue = 0f,
            float3 origin = default,
            float cellSize = 1f)
        {
            if (samples == null) throw new ArgumentNullException(nameof(samples));
            if (samples.GetLength(0) < 2 || samples.GetLength(1) < 2 || samples.GetLength(2) < 2)
            {
                throw new ArgumentException("A surface nets field requires at least two samples on every axis.", nameof(samples));
            }

            foreach (var sample in samples)
            {
                if (!float.IsFinite(sample))
                {
                    throw new ArgumentException("A surface nets field requires every sample to be finite.", nameof(samples));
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

            var sizeX = samples.GetLength(0);
            var sizeY = samples.GetLength(1);
            var sizeZ = samples.GetLength(2);
            var cellCountX = sizeX - 1;
            var cellCountY = sizeY - 1;
            var cellCountZ = sizeZ - 1;

            var vertexIndices = new int[checked(cellCountX * cellCountY * cellCountZ)];
            Array.Fill(vertexIndices, -1);
            var positions = new List<float>();

            for (var cx = 0; cx < cellCountX; cx++)
            for (var cy = 0; cy < cellCountY; cy++)
            for (var cz = 0; cz < cellCountZ; cz++)
            {
                if (!TryComputeCellVertex(samples, cx, cy, cz, isoValue, origin, cellSize, out var vertex))
                {
                    continue;
                }

                vertexIndices[CellFlatIndex(cx, cy, cz, cellCountY, cellCountZ)] = positions.Count / 3;
                Append(vertex, positions);
            }

            var quads = new List<uint>();
            var quadEdges = new List<CultGeometryGridEdge>();

            for (var x = 0; x < sizeX; x++)
            for (var y = 0; y < sizeY; y++)
            for (var z = 0; z < sizeZ; z++)
            {
                var sample = samples[x, y, z];

                if (x < cellCountX && y >= 1 && y < cellCountY && z >= 1 && z < cellCountZ)
                {
                    TryEmitQuad(
                        x, y, z, 0,
                        sample, samples[x + 1, y, z], isoValue,
                        vertexIndices,
                        CellFlatIndex(x, y - 1, z - 1, cellCountY, cellCountZ),
                        CellFlatIndex(x, y, z - 1, cellCountY, cellCountZ),
                        CellFlatIndex(x, y, z, cellCountY, cellCountZ),
                        CellFlatIndex(x, y - 1, z, cellCountY, cellCountZ),
                        quads, quadEdges);
                }

                if (y < cellCountY && x >= 1 && x < cellCountX && z >= 1 && z < cellCountZ)
                {
                    TryEmitQuad(
                        x, y, z, 1,
                        sample, samples[x, y + 1, z], isoValue,
                        vertexIndices,
                        CellFlatIndex(x - 1, y, z - 1, cellCountY, cellCountZ),
                        CellFlatIndex(x, y, z - 1, cellCountY, cellCountZ),
                        CellFlatIndex(x, y, z, cellCountY, cellCountZ),
                        CellFlatIndex(x - 1, y, z, cellCountY, cellCountZ),
                        quads, quadEdges);
                }

                if (z < cellCountZ && x >= 1 && x < cellCountX && y >= 1 && y < cellCountY)
                {
                    TryEmitQuad(
                        x, y, z, 2,
                        sample, samples[x, y, z + 1], isoValue,
                        vertexIndices,
                        CellFlatIndex(x - 1, y - 1, z, cellCountY, cellCountZ),
                        CellFlatIndex(x, y - 1, z, cellCountY, cellCountZ),
                        CellFlatIndex(x, y, z, cellCountY, cellCountZ),
                        CellFlatIndex(x - 1, y, z, cellCountY, cellCountZ),
                        quads, quadEdges);
                }
            }

            return new CultGeometryQuadMesh
            {
                Positions = positions.ToArray(),
                Quads = quads.ToArray(),
                QuadEdges = quadEdges.ToArray(),
            };
        }

        private static bool IsInside(float sample, float isoValue) => sample <= isoValue;

        private static int CellFlatIndex(int cx, int cy, int cz, int cellCountY, int cellCountZ) =>
            ((cx * cellCountY) + cy) * cellCountZ + cz;

        private static void TryEmitQuad(
            int x,
            int y,
            int z,
            byte axis,
            float startSample,
            float endSample,
            float isoValue,
            int[] vertexIndices,
            int c0,
            int c1,
            int c2,
            int c3,
            List<uint> quads,
            List<CultGeometryGridEdge> quadEdges)
        {
            var inside = IsInside(startSample, isoValue);
            var otherInside = IsInside(endSample, isoValue);
            if (inside == otherInside)
            {
                return;
            }

            var v0 = (uint)vertexIndices[c0];
            var v1 = (uint)vertexIndices[c1];
            var v2 = (uint)vertexIndices[c2];
            var v3 = (uint)vertexIndices[c3];

            // Orientation comes only from which endpoint is inside and the axis's fixed handedness
            // (OrientationSign) - never from the quad's own geometry, so degenerate (zero-area)
            // quads still orient consistently with their neighbours.
            if (inside == (OrientationSign[axis] < 0))
            {
                (v1, v3) = (v3, v1);
            }

            quads.Add(v0);
            quads.Add(v1);
            quads.Add(v2);
            quads.Add(v3);
            quadEdges.Add(new CultGeometryGridEdge(x, y, z, axis));
        }

        private static bool TryComputeCellVertex(
            float[,,] samples,
            int cx,
            int cy,
            int cz,
            float isoValue,
            float3 origin,
            float cellSize,
            out float3 vertex)
        {
            var localSum = double3.zero;
            var count = 0;

            AccumulateAxisEdgesX(samples, cx, cy, cz, isoValue, ref localSum, ref count);
            AccumulateAxisEdgesY(samples, cx, cy, cz, isoValue, ref localSum, ref count);
            AccumulateAxisEdgesZ(samples, cx, cy, cz, isoValue, ref localSum, ref count);

            if (count == 0)
            {
                vertex = float3.zero;
                return false;
            }

            var localAverage = localSum / count;
            vertex = origin + new float3(
                (float)(cx + localAverage.x),
                (float)(cy + localAverage.y),
                (float)(cz + localAverage.z)) * cellSize;
            return true;
        }

        private static void AccumulateAxisEdgesX(
            float[,,] samples,
            int cx,
            int cy,
            int cz,
            float isoValue,
            ref double3 localSum,
            ref int count)
        {
            for (var i = 0; i < 4; i++)
            {
                var u = PerimeterLoop[i].U;
                var v = PerimeterLoop[i].V;
                var sy = cy + u;
                var sz = cz + v;
                var startValue = samples[cx, sy, sz];
                var endValue = samples[cx + 1, sy, sz];
                if (IsInside(startValue, isoValue) == IsInside(endValue, isoValue)) continue;

                var t = InterpolateFactor(startValue, endValue, isoValue);
                localSum += new double3(t, u, v);
                count++;
            }
        }

        private static void AccumulateAxisEdgesY(
            float[,,] samples,
            int cx,
            int cy,
            int cz,
            float isoValue,
            ref double3 localSum,
            ref int count)
        {
            for (var i = 0; i < 4; i++)
            {
                var u = PerimeterLoop[i].U;
                var v = PerimeterLoop[i].V;
                var sx = cx + u;
                var sz = cz + v;
                var startValue = samples[sx, cy, sz];
                var endValue = samples[sx, cy + 1, sz];
                if (IsInside(startValue, isoValue) == IsInside(endValue, isoValue)) continue;

                var t = InterpolateFactor(startValue, endValue, isoValue);
                localSum += new double3(u, t, v);
                count++;
            }
        }

        private static void AccumulateAxisEdgesZ(
            float[,,] samples,
            int cx,
            int cy,
            int cz,
            float isoValue,
            ref double3 localSum,
            ref int count)
        {
            for (var i = 0; i < 4; i++)
            {
                var u = PerimeterLoop[i].U;
                var v = PerimeterLoop[i].V;
                var sx = cx + u;
                var sy = cy + v;
                var startValue = samples[sx, sy, cz];
                var endValue = samples[sx, sy, cz + 1];
                if (IsInside(startValue, isoValue) == IsInside(endValue, isoValue)) continue;

                var t = InterpolateFactor(startValue, endValue, isoValue);
                localSum += new double3(u, v, t);
                count++;
            }
        }

        private static double InterpolateFactor(float firstValue, float secondValue, float isoValue)
        {
            // A straddling edge has exactly one endpoint <= isoValue and the other > isoValue, so
            // delta is always non-zero. Compute in double so secondValue - firstValue cannot overflow.
            return ((double)isoValue - firstValue) / ((double)secondValue - firstValue);
        }

        private static void Append(float3 value, List<float> destination)
        {
            destination.Add(value.x);
            destination.Add(value.y);
            destination.Add(value.z);
        }
    }
}
