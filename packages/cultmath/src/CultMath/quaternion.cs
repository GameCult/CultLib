using System;

namespace CultMath;

/// <summary>
/// Not an HLSL type: shaders carry rotations as float4. Equality therefore stays
/// scalar (<c>==</c> returns bool) instead of following the component-wise vector rule.
/// </summary>
public struct quaternion : IEquatable<quaternion>
{
    public static readonly quaternion identity = new(0.0f, 0.0f, 0.0f, 1.0f);

    public float x;
    public float y;
    public float z;
    public float w;

    public quaternion(float x, float y, float z, float w)
    {
        this.x = x;
        this.y = y;
        this.z = z;
        this.w = w;
    }

    public static quaternion LookRotation(float3 forward, float3 up)
    {
        if (!TryNormalizeSafe(forward, out forward))
        {
            return identity;
        }

        if (!float.IsFinite(up.x) || !float.IsFinite(up.y) || !float.IsFinite(up.z))
        {
            return identity;
        }

        float3 right;
        if (!TryNormalizeSafe(up, out var upUnit) || !TryNormalizeSafe(math.cross(upUnit, forward), out right))
        {
            var fallback = math.abs(forward.y) < 0.99f
                ? new float3(0.0f, 1.0f, 0.0f)
                : new float3(1.0f, 0.0f, 0.0f);
            if (!TryNormalizeSafe(math.cross(fallback, forward), out right))
            {
                return identity;
            }
        }

        up = math.cross(forward, right);

        var m00 = right.x;
        var m01 = up.x;
        var m02 = forward.x;
        var m10 = right.y;
        var m11 = up.y;
        var m12 = forward.y;
        var m20 = right.z;
        var m21 = up.z;
        var m22 = forward.z;

        var trace = m00 + m11 + m22;
        if (trace > 0.0f)
        {
            var s = math.sqrt(trace + 1.0f) * 2.0f;
            return math.normalize(new quaternion(
                (m21 - m12) / s,
                (m02 - m20) / s,
                (m10 - m01) / s,
                0.25f * s));
        }

        if (m00 > m11 && m00 > m22)
        {
            var s = math.sqrt(math.max(0.0f, 1.0f + m00 - m11 - m22)) * 2.0f;
            if (s <= 0.0f) return identity;
            return math.normalize(new quaternion(
                0.25f * s,
                (m01 + m10) / s,
                (m02 + m20) / s,
                (m21 - m12) / s));
        }

        if (m11 > m22)
        {
            var s = math.sqrt(math.max(0.0f, 1.0f + m11 - m00 - m22)) * 2.0f;
            if (s <= 0.0f) return identity;
            return math.normalize(new quaternion(
                (m01 + m10) / s,
                0.25f * s,
                (m12 + m21) / s,
                (m02 - m20) / s));
        }

        {
            var s = math.sqrt(math.max(0.0f, 1.0f + m22 - m00 - m11)) * 2.0f;
            if (s <= 0.0f) return identity;
            return math.normalize(new quaternion(
                (m02 + m20) / s,
                (m12 + m21) / s,
                0.25f * s,
                (m10 - m01) / s));
        }
    }

    private static bool TryNormalizeSafe(float3 value, out float3 unit)
    {
        if (!float.IsFinite(value.x) || !float.IsFinite(value.y) || !float.IsFinite(value.z))
        {
            unit = float3.zero;
            return false;
        }

        var maxAbs = math.max(math.abs(value.x), math.max(math.abs(value.y), math.abs(value.z)));
        if (maxAbs <= 0.0f)
        {
            unit = float3.zero;
            return false;
        }

        var scaled = value / maxAbs;
        var len = math.sqrt(math.dot(scaled, scaled));
        if (!(len > 0.0f) || !float.IsFinite(len))
        {
            unit = float3.zero;
            return false;
        }

        unit = scaled / len;
        return true;
    }

    /// <summary>
    /// Rotation of <paramref name="radians"/> about <paramref name="unitAxis"/>, right-handed:
    /// (axis sin(r/2), cos(r/2)). The axis must be unit; it is not normalised here.
    /// </summary>
    public static quaternion AxisAngle(float3 unitAxis, float radians)
    {
        var half = 0.5f * radians;
        var s = math.sin(half);
        return new quaternion(unitAxis.x * s, unitAxis.y * s, unitAxis.z * s, math.cos(half));
    }

    public static implicit operator quaternion(float4 value) => new(value.x, value.y, value.z, value.w);
    public static implicit operator float4(quaternion value) => new(value.x, value.y, value.z, value.w);

    public static bool operator ==(quaternion left, quaternion right) => left.Equals(right);
    public static bool operator !=(quaternion left, quaternion right) => !left.Equals(right);

    public readonly bool Equals(quaternion other) => x.Equals(other.x) && y.Equals(other.y) && z.Equals(other.z) && w.Equals(other.w);
    public override readonly bool Equals(object? obj) => obj is quaternion other && Equals(other);
    public override readonly int GetHashCode() => HashCode.Combine(x, y, z, w);
    public override readonly string ToString() => FormattableString.Invariant($"quaternion({x:R}, {y:R}, {z:R}, {w:R})");
}
