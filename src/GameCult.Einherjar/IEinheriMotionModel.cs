using System;
using System.Numerics;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Result of querying whether and at what cost an actor can reach a target position.
    /// </summary>
    public readonly struct EinheriReachEstimate : IEquatable<EinheriReachEstimate>
    {
        /// <summary>Whether the destination is reachable by the actor's movement envelope.</summary>
        public readonly bool IsReachable;

        /// <summary>Estimated travel time in seconds.</summary>
        public readonly float EstimatedTimeSec;

        /// <summary>Normalized or relative traversal risk cost (0 = safe, higher = riskier).</summary>
        public readonly float RiskCost;

        /// <summary>True when reaching the destination requires a discontinuous jump (blink, warp, portal).</summary>
        public readonly bool UsesDiscontinuousJump;

        /// <summary>Standard unreachable estimate.</summary>
        public static EinheriReachEstimate Unreachable => new EinheriReachEstimate(false, float.PositiveInfinity, float.PositiveInfinity, false);

        /// <summary>
        /// Initializes an <see cref="EinheriReachEstimate"/>.
        /// </summary>
        public EinheriReachEstimate(
            bool isReachable,
            float estimatedTimeSec,
            float riskCost = 0f,
            bool usesDiscontinuousJump = false)
        {
            IsReachable = isReachable;
            EstimatedTimeSec = estimatedTimeSec;
            RiskCost = riskCost;
            UsesDiscontinuousJump = usesDiscontinuousJump;
        }

        /// <summary>Creates a reachable <see cref="EinheriReachEstimate"/>.</summary>
        public static EinheriReachEstimate Reachable(
            float estimatedTimeSec,
            float riskCost = 0f,
            bool usesDiscontinuousJump = false)
        {
            return new EinheriReachEstimate(true, estimatedTimeSec, riskCost, usesDiscontinuousJump);
        }

        /// <inheritdoc />
        public bool Equals(EinheriReachEstimate other)
        {
            return IsReachable == other.IsReachable
                && EstimatedTimeSec.Equals(other.EstimatedTimeSec)
                && RiskCost.Equals(other.RiskCost)
                && UsesDiscontinuousJump == other.UsesDiscontinuousJump;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriReachEstimate other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return HashCode.Combine(IsReachable, EstimatedTimeSec, RiskCost, UsesDiscontinuousJump);
        }
    }

    /// <summary>
    /// Universal reachability and line-of-sight query implemented by a host game's navigation or orbital planner
    /// without exposing game physics or map geometry into Einherjar.
    /// </summary>
    public interface IEinheriMotionModel
    {
        /// <summary>Estimates reachability, travel time, and traversal risk from <paramref name="from"/> to <paramref name="to"/>.</summary>
        EinheriReachEstimate EstimateReach(Vector3 from, Vector3 to);

        /// <summary>Returns whether unobstructed line of sight exists between <paramref name="from"/> and <paramref name="to"/>.</summary>
        bool HasLineOfSight(Vector3 from, Vector3 to);
    }

    /// <summary>
    /// Default locomotion-agnostic kinematic fallback for <see cref="IEinheriMotionModel"/>
    /// using linear speed, acceleration, and turn-rate estimates in unobstructed space.
    /// </summary>
    public sealed class KinematicMotionModel : IEinheriMotionModel
    {
        private readonly float _maxSpeed;
        private readonly float _maxAccel;
        private readonly float _turnRateRadPerSec;
        private readonly Vector3 _currentVelocity;
        private readonly Vector3 _currentForward;
        private readonly float _maxReachDistance;

        /// <summary>
        /// Creates a <see cref="KinematicMotionModel"/> from actor kinematic parameters.
        /// </summary>
        public KinematicMotionModel(
            float maxSpeed,
            float maxAccel = 40f,
            float turnRateRadPerSec = MathF.PI,
            Vector3 currentVelocity = default,
            Vector3 currentForward = default,
            float maxReachDistance = float.PositiveInfinity)
        {
            _maxSpeed = maxSpeed > 0.01f && float.IsFinite(maxSpeed) ? maxSpeed : 20f;
            _maxAccel = maxAccel >= 0f && float.IsFinite(maxAccel) ? maxAccel : 40f;
            _turnRateRadPerSec = turnRateRadPerSec >= 0f && float.IsFinite(turnRateRadPerSec) ? turnRateRadPerSec : MathF.PI;
            _currentVelocity = IsFinite(currentVelocity) ? currentVelocity : Vector3.Zero;
            _currentForward = IsFinite(currentForward) ? currentForward : Vector3.Zero;
            _maxReachDistance = maxReachDistance > 0f ? maxReachDistance : float.PositiveInfinity;
        }

        /// <summary>
        /// Creates a <see cref="KinematicMotionModel"/> directly from an <see cref="EinheriSelfState"/>.
        /// </summary>
        public static KinematicMotionModel FromSelf(in EinheriSelfState self)
        {
            return new KinematicMotionModel(
                self.MaxSpeed,
                self.MaxAccel,
                self.TurnRateRadPerSec,
                self.Velocity,
                self.Forward);
        }

        /// <inheritdoc />
        public EinheriReachEstimate EstimateReach(Vector3 from, Vector3 to)
        {
            return EstimateReachCore(
                from,
                to,
                _maxSpeed,
                _maxAccel,
                _turnRateRadPerSec,
                _currentVelocity,
                _currentForward,
                _maxReachDistance);
        }

        internal static EinheriReachEstimate EstimateReach(in EinheriSelfState self, Vector3 from, Vector3 to)
        {
            float maxSpeed = self.MaxSpeed > 0.01f && float.IsFinite(self.MaxSpeed) ? self.MaxSpeed : 20f;
            float maxAccel = self.MaxAccel >= 0f && float.IsFinite(self.MaxAccel) ? self.MaxAccel : 40f;
            float turnRate = self.TurnRateRadPerSec >= 0f && float.IsFinite(self.TurnRateRadPerSec) ? self.TurnRateRadPerSec : MathF.PI;
            return EstimateReachCore(
                from,
                to,
                maxSpeed,
                maxAccel,
                turnRate,
                self.Velocity,
                self.Forward,
                float.PositiveInfinity);
        }

        private static EinheriReachEstimate EstimateReachCore(
            Vector3 from,
            Vector3 to,
            float maxSpeed,
            float maxAccel,
            float turnRateRadPerSec,
            Vector3 currentVelocity,
            Vector3 currentForward,
            float maxReachDistance)
        {
            if (!IsFinite(from) || !IsFinite(to))
            {
                return EinheriReachEstimate.Unreachable;
            }

            Vector3 delta = to - from;
            float dist = delta.Length();
            if (!float.IsFinite(dist) || dist > maxReachDistance)
            {
                return EinheriReachEstimate.Unreachable;
            }

            if (dist <= 1e-4f)
            {
                return EinheriReachEstimate.Reachable(0f, 0f, false);
            }

            Vector3 dir = delta / dist;
            Vector3 safeForward = IsFinite(currentForward) ? currentForward : Vector3.Zero;
            Vector3 safeVelocity = IsFinite(currentVelocity) ? currentVelocity : Vector3.Zero;

            float turnTime = 0f;
            float fwdLenSq = safeForward.LengthSquared();
            if (fwdLenSq > 1e-6f && turnRateRadPerSec > 1e-4f)
            {
                Vector3 fwdNorm = safeForward / MathF.Sqrt(fwdLenSq);
                float cosAngle = Math.Clamp(Vector3.Dot(fwdNorm, dir), -1f, 1f);
                float angle = MathF.Acos(cosAngle);
                turnTime = float.IsFinite(angle) ? angle / turnRateRadPerSec : 0f;
            }

            float moveTime;
            if (maxAccel <= 1e-4f)
            {
                moveTime = dist / maxSpeed;
            }
            else
            {
                float vAlong = Math.Clamp(Vector3.Dot(safeVelocity, dir), -maxSpeed, maxSpeed);
                float extraTime = 0f;
                float effectiveDist = dist;
                float vStart = vAlong;
                if (vAlong < 0f)
                {
                    float brakeTime = -vAlong / maxAccel;
                    float brakeDist = 0.5f * (-vAlong) * brakeTime;
                    extraTime = brakeTime;
                    effectiveDist += brakeDist;
                    vStart = 0f;
                }

                float tAccel = (maxSpeed - vStart) / maxAccel;
                float dAccel = 0.5f * (vStart + maxSpeed) * tAccel;
                if (effectiveDist <= dAccel)
                {
                    float disc = vStart * vStart + 2f * maxAccel * effectiveDist;
                    float segTime = (-vStart + MathF.Sqrt(MathF.Max(0f, disc))) / maxAccel;
                    moveTime = extraTime + segTime;
                }
                else
                {
                    moveTime = extraTime + tAccel + (effectiveDist - dAccel) / maxSpeed;
                }
            }

            float totalTime = 0.5f * turnTime + moveTime;
            if (!float.IsFinite(totalTime))
            {
                return EinheriReachEstimate.Unreachable;
            }
            return EinheriReachEstimate.Reachable(totalTime, riskCost: 0f, usesDiscontinuousJump: false);
        }

        /// <inheritdoc />
        public bool HasLineOfSight(Vector3 from, Vector3 to)
        {
            if (!IsFinite(from) || !IsFinite(to))
            {
                return false;
            }
            float distSq = Vector3.DistanceSquared(from, to);
            return float.IsFinite(distSq) &&
                   (float.IsPositiveInfinity(_maxReachDistance) || distSq <= _maxReachDistance * _maxReachDistance);
        }

        internal static bool HasUnobstructedLineOfSight(Vector3 from, Vector3 to)
        {
            if (!IsFinite(from) || !IsFinite(to))
            {
                return false;
            }
            return float.IsFinite(Vector3.DistanceSquared(from, to));
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }
}
