using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CultMath;

public static class BatchMath
{
    private const float MinimumDistanceSquared = 1.0e-8f;

    public static int LaneCount => Vector<float>.Count;

    public static bool IsHardwareAccelerated => Vector.IsHardwareAccelerated;

    public static void Clear(Span<float> values) => values.Clear();

    public static void AddRadialFalloffAcceleration2D(
        ReadOnlySpan<float> positionX,
        ReadOnlySpan<float> positionY,
        float centerX,
        float centerY,
        float strength,
        float radius,
        Span<float> accelerationX,
        Span<float> accelerationY)
    {
        ValidateEqualLengths(positionX.Length, positionY.Length, accelerationX.Length, accelerationY.Length);
        var accXBytes = MemoryMarshal.AsBytes(accelerationX);
        var accYBytes = MemoryMarshal.AsBytes(accelerationY);
        if (accXBytes.Overlaps(MemoryMarshal.AsBytes(positionX)) ||
            accXBytes.Overlaps(MemoryMarshal.AsBytes(positionY)) ||
            accYBytes.Overlaps(MemoryMarshal.AsBytes(positionX)) ||
            accYBytes.Overlaps(MemoryMarshal.AsBytes(positionY)) ||
            accXBytes.Overlaps(accYBytes))
        {
            throw new ArgumentException("CultMath batch acceleration spans must not overlap position spans or each other.");
        }

        if (!(radius > 0.0f) || !float.IsFinite(radius) || !float.IsFinite(strength) || strength == 0.0f || positionX.Length == 0)
        {
            return;
        }

        var radiusVector = new Vector<float>(radius);
        var centerXVector = new Vector<float>(centerX);
        var centerYVector = new Vector<float>(centerY);
        var strengthVector = new Vector<float>(strength);
        var one = Vector<float>.One;
        var zero = Vector<float>.Zero;
        var minimumDistanceSquared = new Vector<float>(MinimumDistanceSquared);

        var i = 0;
        var lanes = Vector<float>.Count;
        for (; i <= positionX.Length - lanes; i += lanes)
        {
            var px = LoadVector(positionX.Slice(i, lanes));
            var py = LoadVector(positionY.Slice(i, lanes));
            var dx = centerXVector - px;
            var dy = centerYVector - py;
            var distanceSquaredRaw = dx * dx + dy * dy;
            var distanceSquared = Vector.Max(distanceSquaredRaw, minimumDistanceSquared);
            var distance = Vector.SquareRoot(distanceSquared);
            var inRange = Vector.BitwiseAnd(
                Vector.LessThan(distance, radiusVector),
                Vector.Equals(distanceSquaredRaw, distanceSquaredRaw));
            var falloff = Vector.Max(zero, one - distance / radiusVector);
            var magnitude = strengthVector * falloff;
            var deltaX = dx / distance * magnitude;
            var deltaY = dy / distance * magnitude;

            var accXSlice = accelerationX.Slice(i, lanes);
            var accYSlice = accelerationY.Slice(i, lanes);
            var accX = LoadVector(accXSlice);
            var accY = LoadVector(accYSlice);
            StoreVector(accXSlice, Vector.ConditionalSelect(inRange, accX + deltaX, accX));
            StoreVector(accYSlice, Vector.ConditionalSelect(inRange, accY + deltaY, accY));
        }

        for (; i < positionX.Length; i++)
        {
            var dx = centerX - positionX[i];
            var dy = centerY - positionY[i];
            var distanceSquared = MathF.Max(dx * dx + dy * dy, MinimumDistanceSquared);
            var distance = MathF.Sqrt(distanceSquared);
            if (!(distance < radius))
            {
                continue;
            }

            var falloff = MathF.Max(0.0f, 1.0f - distance / radius);
            var magnitude = strength * falloff;
            accelerationX[i] += dx / distance * magnitude;
            accelerationY[i] += dy / distance * magnitude;
        }
    }

    public static void AddRadialFalloffAcceleration2D(
        ReadOnlySpan<float2> positions,
        float2 center,
        float strength,
        float radius,
        Span<float2> acceleration)
    {
        ValidateEqualLengths(positions.Length, acceleration.Length);
        if (MemoryMarshal.AsBytes(acceleration).Overlaps(MemoryMarshal.AsBytes(positions)))
        {
            throw new ArgumentException("CultMath batch acceleration span must not overlap positions span.");
        }

        if (!(radius > 0.0f) || !float.IsFinite(radius) || !float.IsFinite(strength) || strength == 0.0f || positions.Length == 0)
        {
            return;
        }

        for (var i = 0; i < positions.Length; i++)
        {
            var delta = center - positions[i];
            var distanceSquared = MathF.Max(delta.x * delta.x + delta.y * delta.y, MinimumDistanceSquared);
            var distance = MathF.Sqrt(distanceSquared);
            if (!(distance < radius))
            {
                continue;
            }

            var falloff = MathF.Max(0.0f, 1.0f - distance / radius);
            acceleration[i] += delta / distance * (strength * falloff);
        }
    }

    public static void IntegrateSemiImplicitEuler2D(
        float deltaTime,
        ReadOnlySpan<float> dynamicMask,
        Span<float> positionX,
        Span<float> positionY,
        Span<float> velocityX,
        Span<float> velocityY,
        ReadOnlySpan<float> accelerationX,
        ReadOnlySpan<float> accelerationY)
    {
        if (!(deltaTime > 0.0f) || !float.IsFinite(deltaTime))
        {
            throw new ArgumentOutOfRangeException(nameof(deltaTime), "Delta time must be finite and positive.");
        }

        ValidateEqualLengths(
            dynamicMask.Length,
            positionX.Length,
            positionY.Length,
            velocityX.Length,
            velocityY.Length,
            accelerationX.Length,
            accelerationY.Length);

        var maskBytes = MemoryMarshal.AsBytes(dynamicMask);
        var pxBytes = MemoryMarshal.AsBytes(positionX);
        var pyBytes = MemoryMarshal.AsBytes(positionY);
        var vxBytes = MemoryMarshal.AsBytes(velocityX);
        var vyBytes = MemoryMarshal.AsBytes(velocityY);
        var axBytes = MemoryMarshal.AsBytes(accelerationX);
        var ayBytes = MemoryMarshal.AsBytes(accelerationY);
        if (pxBytes.Overlaps(maskBytes) || pxBytes.Overlaps(axBytes) || pxBytes.Overlaps(ayBytes) ||
            pyBytes.Overlaps(maskBytes) || pyBytes.Overlaps(axBytes) || pyBytes.Overlaps(ayBytes) ||
            vxBytes.Overlaps(maskBytes) || vxBytes.Overlaps(axBytes) || vxBytes.Overlaps(ayBytes) ||
            vyBytes.Overlaps(maskBytes) || vyBytes.Overlaps(axBytes) || vyBytes.Overlaps(ayBytes) ||
            pxBytes.Overlaps(pyBytes) || pxBytes.Overlaps(vxBytes) || pxBytes.Overlaps(vyBytes) ||
            pyBytes.Overlaps(vxBytes) || pyBytes.Overlaps(vyBytes) || vxBytes.Overlaps(vyBytes))
        {
            throw new ArgumentException("CultMath batch integration output spans must not overlap input spans or each other.");
        }

        ValidateDynamicMask(dynamicMask);

        var zero = Vector<float>.Zero;
        var delta = new Vector<float>(deltaTime);
        var i = 0;
        var lanes = Vector<float>.Count;
        for (; i <= positionX.Length - lanes; i += lanes)
        {
            var mask = LoadVector(dynamicMask.Slice(i, lanes));
            var inactive = Vector.Equals(mask, zero);
            var vxSlice = velocityX.Slice(i, lanes);
            var vySlice = velocityY.Slice(i, lanes);
            var pxSlice = positionX.Slice(i, lanes);
            var pySlice = positionY.Slice(i, lanes);
            var vx = LoadVector(vxSlice);
            var vy = LoadVector(vySlice);
            var px = LoadVector(pxSlice);
            var py = LoadVector(pySlice);
            var ax = LoadVector(accelerationX.Slice(i, lanes));
            var ay = LoadVector(accelerationY.Slice(i, lanes));

            var nextVx = vx + ax * delta * mask;
            var nextVy = vy + ay * delta * mask;
            var nextPx = px + nextVx * delta * mask;
            var nextPy = py + nextVy * delta * mask;

            StoreVector(vxSlice, Vector.ConditionalSelect(inactive, vx, nextVx));
            StoreVector(vySlice, Vector.ConditionalSelect(inactive, vy, nextVy));
            StoreVector(pxSlice, Vector.ConditionalSelect(inactive, px, nextPx));
            StoreVector(pySlice, Vector.ConditionalSelect(inactive, py, nextPy));
        }

        for (; i < positionX.Length; i++)
        {
            var mask = dynamicMask[i];
            if (mask == 0.0f)
            {
                continue;
            }

            velocityX[i] += accelerationX[i] * deltaTime * mask;
            velocityY[i] += accelerationY[i] * deltaTime * mask;
            positionX[i] += velocityX[i] * deltaTime * mask;
            positionY[i] += velocityY[i] * deltaTime * mask;
        }
    }

    public static void IntegrateSemiImplicitEuler2D(
        float deltaTime,
        ReadOnlySpan<float> dynamicMask,
        Span<float2> position,
        Span<float2> velocity,
        ReadOnlySpan<float2> acceleration)
    {
        if (!(deltaTime > 0.0f) || !float.IsFinite(deltaTime))
        {
            throw new ArgumentOutOfRangeException(nameof(deltaTime), "Delta time must be finite and positive.");
        }

        ValidateEqualLengths(dynamicMask.Length, position.Length, velocity.Length, acceleration.Length);

        var maskBytes = MemoryMarshal.AsBytes(dynamicMask);
        var posBytes = MemoryMarshal.AsBytes(position);
        var velBytes = MemoryMarshal.AsBytes(velocity);
        var accBytes = MemoryMarshal.AsBytes(acceleration);
        if (posBytes.Overlaps(maskBytes) || posBytes.Overlaps(accBytes) ||
            velBytes.Overlaps(maskBytes) || velBytes.Overlaps(accBytes) ||
            posBytes.Overlaps(velBytes))
        {
            throw new ArgumentException("CultMath batch integration output spans must not overlap input spans or each other.");
        }

        ValidateDynamicMask(dynamicMask);

        for (var i = 0; i < position.Length; i++)
        {
            var mask = dynamicMask[i];
            if (mask == 0.0f)
            {
                continue;
            }

            velocity[i] += acceleration[i] * deltaTime * mask;
            position[i] += velocity[i] * deltaTime * mask;
        }
    }

    private static void ValidateDynamicMask(ReadOnlySpan<float> dynamicMask)
    {
        for (var i = 0; i < dynamicMask.Length; i++)
        {
            var value = dynamicMask[i];
            if (!(value >= 0.0f && value <= 1.0f))
            {
                throw new ArgumentOutOfRangeException(nameof(dynamicMask), "Dynamic mask values must be finite and within [0, 1].");
            }
        }
    }

    private static void ValidateEqualLengths(int length0, int length1)
    {
        if (length1 != length0)
        {
            throw new ArgumentException("CultMath batch spans must have equal length.");
        }
    }

    private static void ValidateEqualLengths(int length0, int length1, int length2, int length3)
    {
        if (length1 != length0 || length2 != length0 || length3 != length0)
        {
            throw new ArgumentException("CultMath batch spans must have equal length.");
        }
    }

    private static void ValidateEqualLengths(
        int length0,
        int length1,
        int length2,
        int length3,
        int length4,
        int length5,
        int length6)
    {
        if (length1 != length0 ||
            length2 != length0 ||
            length3 != length0 ||
            length4 != length0 ||
            length5 != length0 ||
            length6 != length0)
        {
            throw new ArgumentException("CultMath batch spans must have equal length.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> LoadVector(ReadOnlySpan<float> source) =>
#if NET8_0_OR_GREATER
        new(source);
#else
        MemoryMarshal.Read<Vector<float>>(MemoryMarshal.AsBytes(source));
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVector(Span<float> destination, Vector<float> value)
    {
#if NET8_0_OR_GREATER
        value.CopyTo(destination);
#else
        MemoryMarshal.Write(MemoryMarshal.AsBytes(destination), ref value);
#endif
    }
}
