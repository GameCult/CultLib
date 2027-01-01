using System;
using CultMath;

namespace GameCult.Geometry
{
    /// <summary>
    /// Derives per-vertex normals for a welded quad mesh by face-weighted averaging.
    /// </summary>
    public static class CultGeometryQuadNormals
    {
        /// <summary>
        /// Computes a per-vertex normal for <paramref name="mesh"/> as the sum, over every quad
        /// touching that vertex, of the quad's diagonal cross product (which points along the
        /// quad's normal and whose length is twice a non-planar quad's area), then normalized.
        /// A vertex touched only by zero-area quads gets a zero normal.
        /// </summary>
        public static float[] FaceWeighted(CultGeometryQuadMesh mesh)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            if (mesh.Positions == null) throw new ArgumentException("Mesh positions cannot be null.", nameof(mesh));
            if (mesh.Quads == null) throw new ArgumentException("Mesh quads cannot be null.", nameof(mesh));
            if (mesh.Positions.Length % 3 != 0)
            {
                throw new ArgumentException("Positions length must be a multiple of 3.", nameof(mesh));
            }

            if (mesh.Quads.Length % 4 != 0)
            {
                throw new ArgumentException("Quads length must be a multiple of 4.", nameof(mesh));
            }

            for (var i = 0; i < mesh.Positions.Length; i++)
            {
                if (!float.IsFinite(mesh.Positions[i]))
                {
                    throw new ArgumentException("Mesh positions must all be finite.", nameof(mesh));
                }
            }

            var vertexCount = mesh.VertexCount;
            var sums = new double3[vertexCount];
            for (var quad = 0; quad < mesh.QuadCount; quad++)
            {
                var baseIndex = checked(quad * 4);
                var i0 = mesh.Quads[baseIndex];
                var i1 = mesh.Quads[baseIndex + 1];
                var i2 = mesh.Quads[baseIndex + 2];
                var i3 = mesh.Quads[baseIndex + 3];

                if (i0 >= (uint)vertexCount || i1 >= (uint)vertexCount || i2 >= (uint)vertexCount || i3 >= (uint)vertexCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(mesh), "Quad vertex index exceeds vertex count.");
                }

                var p0 = Position(mesh.Positions, i0);
                var p1 = Position(mesh.Positions, i1);
                var p2 = Position(mesh.Positions, i2);
                var p3 = Position(mesh.Positions, i3);

                var d1 = p2 - p0;
                var d2 = p3 - p1;
                var faceVector = new double3(
                    d1.y * d2.z - d1.z * d2.y,
                    d1.z * d2.x - d1.x * d2.z,
                    d1.x * d2.y - d1.y * d2.x);

                sums[i0] += faceVector;
                sums[i1] += faceVector;
                sums[i2] += faceVector;
                sums[i3] += faceVector;
            }

            var normals = new float[checked(vertexCount * 3)];
            for (var vertex = 0; vertex < sums.Length; vertex++)
            {
                var sum = sums[vertex];
                var maxAbs = Math.Max(Math.Abs(sum.x), Math.Max(Math.Abs(sum.y), Math.Abs(sum.z)));
                var normal = float3.zero;
                if (maxAbs > 0.0 && double.IsFinite(maxAbs))
                {
                    var scaled = sum / maxAbs;
                    var length = Math.Sqrt(scaled.x * scaled.x + scaled.y * scaled.y + scaled.z * scaled.z);
                    if (length > 0.0 && double.IsFinite(length))
                    {
                        normal = new float3(
                            (float)(scaled.x / length),
                            (float)(scaled.y / length),
                            (float)(scaled.z / length));
                    }
                }

                normals[vertex * 3] = normal.x;
                normals[vertex * 3 + 1] = normal.y;
                normals[vertex * 3 + 2] = normal.z;
            }

            return normals;
        }

        private static double3 Position(float[] positions, uint index)
        {
            var offset = checked((int)((ulong)index * 3UL));
            return new double3(positions[offset], positions[offset + 1], positions[offset + 2]);
        }
    }
}
