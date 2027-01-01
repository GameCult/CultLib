using CultMath;
using Xunit;

namespace CultMath.Tests;

// math.first_order_intercept_time / first_order_intercept had one happy-path test before this
// (MathTests.FirstOrderInterceptSolvesSimpleClosingTarget). Stryker's baseline on
// hands/adopt-stryker found L264 (zero relative velocity), L270 (the a-approx-zero linear
// fallback), L280/L283 (the quadratic determinant and its roots) and L285 (the t1>0 branch)
// all undefended by fixtures that never varied relative velocity, never went linear, never
// lacked a solution, and never used off-axis/off-origin shooter and target state.
//
// For the closing cases (a genuine positive root exists), the assertion is behavioural: the
// returned aim point, fired at shotSpeed from a moving shooter, and the target's own motion
// must put the shot and the target at the same place at the returned time. That is verified by
// computing both positions independently in the test from math.first_order_intercept's own
// contract (targetPosition + time * targetRelativeVelocity is the aim point; the shot's actual
// world position folds in the shooter's velocity), not by re-deriving a second copy of the
// production formula.
//
// For the no-solution branches, there is no physical coincidence to check (the fallback is not
// a root of the intercept equation), so the assertion instead pins the contract read directly
// from the source at math.cs:264-298: velocitySquared < 0.001 => 0; determinant < 0 => 0;
// determinant > 0 with both roots <= 0 => 0 (via max(t2, 0)).
public sealed class FirstOrderInterceptTests
{
    private const int Precision = 4;

    [Fact]
    public void ZeroRelativeVelocityReturnsZeroTime()
    {
        // Target and shooter share a velocity: targetRelativeVelocity is exactly zero, well
        // under the 0.001 lengthsq guard, regardless of either party's absolute speed.
        var time = math.first_order_intercept_time(
            shotSpeed: 50.0f,
            targetRelativePosition: new float3(12.0f, -7.0f, 3.0f),
            targetRelativeVelocity: float3.zero);

        Assert.Equal(0.0f, time);

        var aimPoint = math.first_order_intercept(
            shooterPosition: new float3(1.0f, 2.0f, 3.0f),
            shooterVelocity: new float3(4.0f, 4.0f, 4.0f),
            shotSpeed: 50.0f,
            targetPosition: new float3(13.0f, -5.0f, 6.0f),
            targetVelocity: new float3(4.0f, 4.0f, 4.0f));

        // Contract: with time 0, the aim point is exactly the target's current position.
        Assert.Equal(13.0f, aimPoint.x, Precision);
        Assert.Equal(-5.0f, aimPoint.y, Precision);
        Assert.Equal(6.0f, aimPoint.z, Precision);
    }

    [Fact]
    public void LinearFallbackWhenRelativeSpeedMatchesShotSpeedProducesPhysicalIntercept()
    {
        // velocitySquared == shotSpeed*shotSpeed makes a == 0 (|a| < 0.001), forcing the
        // linear branch: time = -lengthsq(pos) / (2 * dot(vel, pos)), clamped to >= 0.
        var shooterPosition = new float3(2.0f, -3.0f, 1.0f);
        var shooterVelocity = new float3(1.0f, 0.5f, -0.5f);
        var targetRelativePosition = new float3(10.0f, 0.0f, 0.0f);
        var targetRelativeVelocity = new float3(-2.0f, 0.0f, 0.0f);
        const float shotSpeed = 2.0f; // |targetRelativeVelocity| == 2 == shotSpeed => a == 0

        var time = math.first_order_intercept_time(shotSpeed, targetRelativePosition, targetRelativeVelocity);

        // -100 / (2 * -20) = 2.5, computed independently of the production formula's code path.
        Assert.Equal(2.5f, time, Precision);

        var targetPosition = shooterPosition + targetRelativePosition;
        var targetVelocity = shooterVelocity + targetRelativeVelocity;

        var aimPoint = math.first_order_intercept(shooterPosition, shooterVelocity, shotSpeed, targetPosition, targetVelocity);
        AssertShotAndTargetCoincideAtTime(shooterPosition, shooterVelocity, shotSpeed, aimPoint, targetPosition, targetVelocity, time);
    }

    [Fact]
    public void NegativeDeterminantReturnsZeroWhenTargetOutrunsTheProjectile()
    {
        // Target moving fast and mostly sideways, with a slow shot, so no real root of the
        // intercept quadratic exists. b = 2*dot(vel, pos) is deliberately nonzero (-40): if it
        // were 0, a mutant that drops the "determinant < 0" branch entirely and falls through to
        // `max(-b / (2a), 0)` would coincidentally also compute 0 and this test would not
        // distinguish the two.
        var time = math.first_order_intercept_time(
            shotSpeed: 1.0f,
            targetRelativePosition: new float3(10.0f, 0.0f, 0.0f),
            targetRelativeVelocity: new float3(-2.0f, 30.0f, 0.0f));

        Assert.Equal(0.0f, time);
    }

    [Fact]
    public void BothQuadraticRootsPositiveReturnsTheEarlierOne()
    {
        // velocitySquared > shotSpeed*shotSpeed (a > 0): the target is relatively faster than
        // the shot, but closing almost head-on, so both quadratic roots are real and positive
        // (lengthsq(pos) >= 0 forces same-signed roots whenever a > 0). This is the only shape
        // that reaches the `t1 > 0` branch's `t2 > 0 ? min(t1, t2) : t1` line at all; every other
        // fixture in this file keeps t1 <= 0.
        var shooterPosition = new float3(4.0f, -2.0f, 1.0f);
        var shooterVelocity = new float3(0.5f, -0.5f, 0.0f);
        var shotSpeed = 5.0f;
        var targetRelativePosition = new float3(10.0f, 0.0f, 0.0f);
        var targetRelativeVelocity = new float3(-20.0f, 0.0f, 0.0f);

        var time = math.first_order_intercept_time(shotSpeed, targetRelativePosition, targetRelativeVelocity);

        // a = 400 - 25 = 375, b = -400, c = 100, determinant = 10000, root = 100:
        // t1 = (400 + 100) / 750 = 0.6667, t2 = (400 - 100) / 750 = 0.4. Both positive; the
        // earlier one (0.4) is the physically correct intercept time.
        Assert.Equal(0.4f, time, Precision);

        var targetPosition = shooterPosition + targetRelativePosition;
        var targetVelocity = shooterVelocity + targetRelativeVelocity;
        var aimPoint = math.first_order_intercept(shooterPosition, shooterVelocity, shotSpeed, targetPosition, targetVelocity);
        AssertShotAndTargetCoincideAtTime(shooterPosition, shooterVelocity, shotSpeed, aimPoint, targetPosition, targetVelocity, time);
    }

    [Fact]
    public void RecedingTargetWithBothRootsNonPositiveReturnsZero()
    {
        // Target moving directly away from the shooter, faster than a slow shot: a real
        // determinant exists but both quadratic roots are negative, so t1 > 0 is false and the
        // function falls through to max(t2, 0) == 0.
        var time = math.first_order_intercept_time(
            shotSpeed: 1.0f,
            targetRelativePosition: new float3(10.0f, 0.0f, 0.0f),
            targetRelativeVelocity: new float3(5.0f, 0.0f, 0.0f));

        Assert.Equal(0.0f, time);
    }

    [Fact]
    public void ClosingCaseWithOffOriginOffAxisPositionsProducesPhysicallyConsistentIntercept()
    {
        // Neither shooter nor target sits at the origin, no vector is axis-aligned, and both
        // parties are moving. This is the fixture shape ("degenerate fixtures are how these
        // survived") the earlier single test never exercised.
        var shooterPosition = new float3(2.0f, 3.0f, -1.0f);
        var shooterVelocity = new float3(1.0f, -1.0f, 0.5f);
        var shotSpeed = 10.0f;
        var targetPosition = new float3(15.0f, 8.0f, 4.0f);
        var targetVelocity = new float3(-3.0f, 2.0f, 1.0f);

        var targetRelativePosition = targetPosition - shooterPosition;
        var targetRelativeVelocity = targetVelocity - shooterVelocity;
        var time = math.first_order_intercept_time(shotSpeed, targetRelativePosition, targetRelativeVelocity);

        Assert.True(time > 0.0f, "fixture must produce a genuine closing solution");

        var aimPoint = math.first_order_intercept(shooterPosition, shooterVelocity, shotSpeed, targetPosition, targetVelocity);
        AssertShotAndTargetCoincideAtTime(shooterPosition, shooterVelocity, shotSpeed, aimPoint, targetPosition, targetVelocity, time);
    }

    /// <summary>
    /// Fires from <paramref name="shooterPosition"/>, inheriting <paramref name="shooterVelocity"/>
    /// and adding <paramref name="shotSpeed"/> toward <paramref name="aimPoint"/>, and asserts the
    /// shot's world position at <paramref name="time"/> coincides with the target's own actual
    /// motion (<paramref name="targetPosition"/> + time * <paramref name="targetVelocity"/>).
    /// This is the behavioural contract first_order_intercept exists to serve: aim here, and the
    /// target will be there when the shot arrives.
    /// </summary>
    private static void AssertShotAndTargetCoincideAtTime(
        float3 shooterPosition,
        float3 shooterVelocity,
        float shotSpeed,
        float3 aimPoint,
        float3 targetPosition,
        float3 targetVelocity,
        float time)
    {
        var direction = math.normalize(aimPoint - shooterPosition);
        var shotVelocity = shooterVelocity + shotSpeed * direction;
        var shotPositionAtTime = shooterPosition + time * shotVelocity;
        var targetPositionAtTime = targetPosition + time * targetVelocity;

        Assert.Equal(targetPositionAtTime.x, shotPositionAtTime.x, Precision);
        Assert.Equal(targetPositionAtTime.y, shotPositionAtTime.y, Precision);
        Assert.Equal(targetPositionAtTime.z, shotPositionAtTime.z, Precision);
    }

    [Theory]
    [InlineData(0.0f)]
    [InlineData(-10.0f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void RejectsNonPositiveAndNonFiniteShotSpeed(float badSpeed)
    {
        var time = math.first_order_intercept_time(
            badSpeed,
            new float3(10.0f, 0.0f, 0.0f),
            new float3(-2.0f, 0.0f, 0.0f));

        Assert.Equal(0.0f, time);
    }

    [Fact]
    public void LinearBranchWithOrthogonalVelocityReturnsZeroWithoutDivByZero()
    {
        // |relV| == shotSpeed => a == 0, and relV perpendicular to relP => dot(relV, relP) == 0.
        var time = math.first_order_intercept_time(
            5.0f,
            new float3(10.0f, 0.0f, 0.0f),
            new float3(0.0f, 5.0f, 0.0f));

        Assert.Equal(0.0f, time);
        Assert.True(float.IsFinite(time));
    }

    [Fact]
    public void QuadraticAvoidsCatastrophicCancellationWhenFourAcIsTinyRelativeToBSquared()
    {
        // a > 0, b < 0, and 4ac << b^2: naive (-b - sqrt(b^2 - 4ac)) / (2a) cancels heavily.
        var shooterPosition = float3.zero;
        var shooterVelocity = float3.zero;
        var shotSpeed = 1.0f;
        var targetRelativePosition = new float3(0.01f, 0.0f, 0.0f);
        var targetRelativeVelocity = new float3(-1000.0f, 0.0f, 0.0f);

        var time = math.first_order_intercept_time(shotSpeed, targetRelativePosition, targetRelativeVelocity);
        var expected = 0.01f / 1001.0f;
        Assert.True(MathF.Abs(time - expected) <= 1e-8f, $"expected {expected:R}, got {time:R}");
    }

    [Fact]
    public void ExtremeDistanceOverflowReturnsZeroInsteadOfPositiveInfinity()
    {
        var time = math.first_order_intercept_time(
            1.0f,
            new float3(1e38f, 0.0f, 0.0f),
            new float3(-1e-3f, 1.0f, 0.0f));

        Assert.Equal(0.0f, time);
        Assert.True(float.IsFinite(time));
    }

    [Fact]
    public void SmallShotSpeedUsesScaledNearLinearThresholdAndSolvesSlowMovingTargets()
    {
        // Previously hardcoded |a| < 0.001 falsely routed this to the linear branch (2.14 error).
        var shotSpeedSmall = 0.02f;
        var relPSmall = new float3(10.0f, 0.0f, 0.0f);
        var relVSmall = new float3(-0.035f, 0.0f, 0.0f);
        var tSmall = math.first_order_intercept_time(shotSpeedSmall, relPSmall, relVSmall);
        var expectedSmall = 10.0f / (0.02f + 0.035f);
        Assert.True(MathF.Abs(tSmall - expectedSmall) <= 1e-3f, $"expected {expectedSmall:R}, got {tSmall:R}");
        AssertShotAndTargetCoincideAtTime(float3.zero, float3.zero, shotSpeedSmall, relPSmall + tSmall * relVSmall, relPSmall, relVSmall, tSmall);

        // Previously hardcoded velocitySquared < 0.001 falsely zeroed out slow moving targets.
        var shotSpeedSlow = 1.0f;
        var relPSlow = new float3(10.0f, 0.0f, 0.0f);
        var relVSlow = new float3(-0.02f, 0.0f, 0.0f);
        var tSlow = math.first_order_intercept_time(shotSpeedSlow, relPSlow, relVSlow);
        var expectedSlow = 10.0f / 1.02f;
        Assert.True(MathF.Abs(tSlow - expectedSlow) <= 1e-4f, $"expected {expectedSlow:R}, got {tSlow:R}");
        AssertShotAndTargetCoincideAtTime(float3.zero, float3.zero, shotSpeedSlow, relPSlow + tSlow * relVSlow, relPSlow, relVSlow, tSlow);
    }
}
