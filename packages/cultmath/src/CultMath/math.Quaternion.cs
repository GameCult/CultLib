namespace CultMath;

public static partial class math
{
    // Rotation algebra on quaternion (design.md, "Where HLSL is silent"). Conventions: Hamilton product,
    // components stored xyzw, angles in radians, rotations right-handed about their axis, and
    // mul(a, b) applies b first. Rotation functions assume unit quaternions and unit axes; like the
    // rest of math these preconditions are documented, not checked.

    private static float3 vec(quaternion q) => new(q.x, q.y, q.z);

    /// <summary>
    /// The Hamilton product. <c>rotate(mul(a, b), v) == rotate(a, rotate(b, v))</c>: b is applied first.
    /// </summary>
    public static quaternion mul(quaternion a, quaternion b)
    {
        var va = vec(a);
        var vb = vec(b);
        var v = a.w * vb + b.w * va + cross(va, vb);
        return new quaternion(v.x, v.y, v.z, a.w * b.w - dot(va, vb));
    }

    /// <summary>Rotates <paramref name="v"/> by the unit quaternion <paramref name="q"/>.</summary>
    public static float3 rotate(quaternion q, float3 v)
    {
        var u = vec(q);
        var t = 2.0f * cross(u, v);
        return v + q.w * t + cross(u, t);
    }

    /// <summary>(-x, -y, -z, w). For a unit quaternion this is its inverse.</summary>
    public static quaternion conjugate(quaternion q) => new(-q.x, -q.y, -q.z, q.w);

    /// <summary>
    /// <c>conjugate(q) / dot(q, q)</c>, computed on q divided by its largest component so that
    /// dot(q, q) cannot underflow or overflow: every nonzero finite q gives its true inverse, except
    /// where the result itself exceeds the float range. A zero quaternion yields non-finite
    /// components, as HLSL division does.
    /// </summary>
    public static quaternion inverse(quaternion q)
    {
        var m = max(max(abs(q.x), abs(q.y)), max(abs(q.z), abs(q.w)));
        var s = new float4(q.x, q.y, q.z, q.w) / m;
        var n = 1.0f / dot(s, s);
        return new quaternion(-s.x * n / m, -s.y * n / m, -s.z * n / m, s.w * n / m);
    }

    /// <summary>
    /// Spherical interpolation along the shortest arc (b is negated when <c>dot(a, b) &lt; 0</c>).
    /// Nearly parallel inputs (|dot| above 0.9995) use a normalised lerp, which is stable where
    /// sin(theta) vanishes. t is not clamped. a and b must be unit.
    /// </summary>
    public static quaternion slerp(quaternion a, quaternion b, float t)
    {
        float4 fa = a;
        float4 fb = b;
        var d = dot(fa, fb);
        if (d < 0.0f)
        {
            fb = -fb;
            d = -d;
        }

        if (d > 0.9995f)
        {
            return normalize(new quaternion(
                lerp(fa.x, fb.x, t), lerp(fa.y, fb.y, t), lerp(fa.z, fb.z, t), lerp(fa.w, fb.w, t)));
        }

        var theta = acos(d);
        var s = sin(theta);
        var r = fa * (sin((1.0f - t) * theta) / s) + fb * (sin(t * theta) / s);
        return new quaternion(r.x, r.y, r.z, r.w);
    }

    /// <summary>
    /// Splits unit <paramref name="q"/> into a twist about <paramref name="unitTwistAxis"/> (q's projection
    /// onto the axis, normalised) and the remaining swing, so that <c>q == mul(swing, twist)</c>: the twist
    /// is applied first and the swing's axis is perpendicular to the twist axis. When the projection
    /// vanishes (length below 1e-6: a half-turn swing) the twist is identity and swing is q.
    /// </summary>
    public static void swing_twist(quaternion q, float3 unitTwistAxis, out quaternion swing, out quaternion twist)
    {
        var p = unitTwistAxis * dot(vec(q), unitTwistAxis);
        var len = sqrt(dot(p, p) + q.w * q.w);
        if (len < 1e-6f)
        {
            twist = quaternion.identity;
        }
        else
        {
            var inv = 1.0f / len;
            twist = new quaternion(p.x * inv, p.y * inv, p.z * inv, q.w * inv);
        }

        swing = mul(q, conjugate(twist));
    }

    /// <summary>
    /// Limits a twist (a rotation about <paramref name="unitAxis"/>, as from swing_twist) to
    /// [<paramref name="min"/>, <paramref name="max"/>] radians, min &lt;= max. Angles are taken modulo a
    /// turn: the twist's angle <c>2 atan2(dot(twist.xyz, axis), twist.w)</c> is wrapped into the turn
    /// centred on the window, (centre - pi, centre + pi], so limits may lie anywhere (beyond pi, or
    /// spanning more than half a turn) and a window of a full turn or more admits every twist. Inside the
    /// window the input is returned unchanged; outside, <c>AxisAngle(axis, clamp(angle, min, max))</c>,
    /// whose boundary is the one nearer by arc. A window of a full turn or more, including infinite
    /// limits, admits every twist and returns it unchanged. A NaN twist or limit gives a NaN quaternion,
    /// as clamp_cone does.
    /// </summary>
    public static quaternion clamp_twist(quaternion twist, float3 unitAxis, float min, float max)
    {
        var angle = 2.0f * atan2(dot(vec(twist), unitAxis), twist.w);
        const float pi = MathF.PI;
        if (max - min >= 2.0f * pi) return twist;
        var centre = 0.5f * (min + max);
        var a = angle - centre;
        angle = a - 2.0f * pi * ceil((a - pi) / (2.0f * pi)) + centre;
        if (float.IsNaN(angle)) return new quaternion(float.NaN, float.NaN, float.NaN, float.NaN);

        if (angle >= min && angle <= max) return twist;
        return quaternion.AxisAngle(unitAxis, clamp(angle, min, max));
    }

    /// <summary>
    /// A hinge about <paramref name="unitAxis"/>: <c>clamp_twist</c> of q's twist about the axis, with
    /// the swing discarded. min &lt;= max.
    /// </summary>
    public static quaternion clamp_hinge(quaternion q, float3 unitAxis, float min, float max)
    {
        swing_twist(q, unitAxis, out _, out var twist);
        return clamp_twist(twist, unitAxis, min, max);
    }

    /// <summary>
    /// Limits a swing to a cone of half-angle <paramref name="maxAngle"/> (at least 0) about
    /// <paramref name="unitAxis"/>. The angle is that between <c>rotate(swing, axis)</c> and the axis,
    /// <c>atan2(|cross|, dot)</c>, accurate at every size including tiny limits. Inside the cone the input
    /// is returned unchanged; outside, the rotation by maxAngle about <c>normalize(cross(axis,
    /// rotate(swing, axis)))</c>, or about the swing's own axis at a half turn, where that cross product
    /// vanishes (length below 1e-6 with the rotated axis pointing away).
    /// </summary>
    public static quaternion clamp_cone(quaternion swing, float3 unitAxis, float maxAngle)
    {
        if (float.IsNaN(maxAngle))
        {
            return new quaternion(float.NaN, float.NaN, float.NaN, float.NaN);
        }

        if (maxAngle < 0.0f)
        {
            maxAngle = 0.0f;
        }

        var d = rotate(swing, unitAxis);
        var c = cross(unitAxis, d);
        var cosine = dot(unitAxis, d);
        var cLen = length(c);
        var angle = atan2(cLen, cosine);
        if (float.IsNaN(angle))
        {
            return new quaternion(float.NaN, float.NaN, float.NaN, float.NaN);
        }

        if (angle <= maxAngle) return swing;

        if (maxAngle == 0.0f)
        {
            return quaternion.identity;
        }

        if (cosine < 0.0f && cLen < 1e-6f)
        {
            return quaternion.AxisAngle(normalize(vec(swing)), maxAngle);
        }

        var m = max(abs(c.x), max(abs(c.y), abs(c.z)));
        if (m <= 0.0f)
        {
            return quaternion.identity;
        }

        var scaled = c / m;
        var axis = scaled / sqrt(dot(scaled, scaled));
        return quaternion.AxisAngle(axis, maxAngle);
    }
}
