using System;
using System.Numerics;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Parameters describing a tactical positioning search around a target or anchor.
    /// </summary>
    public readonly struct EinheriTacticalQuery
    {
        /// <summary>Actor's current world position.</summary>
        public readonly Vector3 SelfPos;

        /// <summary>Target or anchor world position to position around.</summary>
        public readonly Vector3 TargetPos;

        /// <summary>Target's forward/threat direction (zero if unknown or omnidirectional).</summary>
        public readonly Vector3 TargetForward;

        /// <summary>Ideal standoff/orbit distance from <see cref="TargetPos"/>.</summary>
        public readonly float DesiredRange;

        /// <summary>Minimum acceptable distance from <see cref="TargetPos"/>.</summary>
        public readonly float MinRange;

        /// <summary>Maximum acceptable distance from <see cref="TargetPos"/>.</summary>
        public readonly float MaxRange;

        /// <summary>Preferred orbit direction sign (+1 or -1) for deterministic strafe continuity.</summary>
        public readonly float PreferredSideSign;

        /// <summary>Cosine threshold of the target's forward threat cone to avoid (e.g., 0.5 for 60 deg half-angle).</summary>
        public readonly float ThreatConeCos;

        /// <summary>Weight applied to threat-cone avoidance.</summary>
        public readonly float ThreatWeight;

        /// <summary>Weight applied to safe-zone margin preservation.</summary>
        public readonly float ZoneWeight;

        /// <summary>Weight applied to having line of sight from candidate to <see cref="TargetPos"/>.</summary>
        public readonly float LosWeight;

        /// <summary>Weight applied to reachability time and risk cost.</summary>
        public readonly float ReachWeight;

        /// <summary>Whether candidates should include 3D elevation bands instead of remaining planar.</summary>
        public readonly bool Is3D;

        /// <summary>If true, candidates without line of sight to <see cref="TargetPos"/> are rejected.</summary>
        public readonly bool RequireLineOfSight;

        /// <summary>
        /// Initializes an <see cref="EinheriTacticalQuery"/>.
        /// </summary>
        public EinheriTacticalQuery(
            Vector3 selfPos,
            Vector3 targetPos,
            Vector3 targetForward = default,
            float desiredRange = 60f,
            float minRange = 20f,
            float maxRange = 120f,
            float preferredSideSign = 1f,
            float threatConeCos = 0.5f,
            float threatWeight = 1.25f,
            float zoneWeight = 2.5f,
            float losWeight = 1.5f,
            float reachWeight = 1.0f,
            bool is3D = false,
            bool requireLineOfSight = false)
        {
            SelfPos = selfPos;
            TargetPos = targetPos;
            TargetForward = targetForward;
            DesiredRange = desiredRange;
            MinRange = minRange;
            MaxRange = maxRange;
            PreferredSideSign = preferredSideSign >= 0f ? 1f : -1f;
            ThreatConeCos = threatConeCos;
            ThreatWeight = threatWeight;
            ZoneWeight = zoneWeight;
            LosWeight = losWeight;
            ReachWeight = reachWeight;
            Is3D = is3D;
            RequireLineOfSight = requireLineOfSight;
        }
    }

    /// <summary>
    /// Evaluated candidate tactical position returned by <see cref="EinherjarSpatialTactics"/>.
    /// </summary>
    public readonly struct EinheriTacticalCandidate
    {
        /// <summary>Candidate world position.</summary>
        public readonly Vector3 Position;

        /// <summary>Composite tactical score (higher is better).</summary>
        public readonly float Score;

        /// <summary>Motion-model reachability estimate from self to <see cref="Position"/>.</summary>
        public readonly EinheriReachEstimate Reach;

        /// <summary>Whether unobstructed line of sight exists from <see cref="Position"/> to the target.</summary>
        public readonly bool HasLineOfSight;

        /// <summary>Normalized distance error relative to <see cref="EinheriTacticalQuery.DesiredRange"/>.</summary>
        public readonly float RangeError;

        /// <summary>Cosine alignment with the target's forward threat axis.</summary>
        public readonly float ThreatAlignment;

        /// <summary>
        /// Initializes an <see cref="EinheriTacticalCandidate"/>.
        /// </summary>
        public EinheriTacticalCandidate(
            Vector3 position,
            float score,
            EinheriReachEstimate reach,
            bool hasLineOfSight,
            float rangeError,
            float threatAlignment)
        {
            Position = position;
            Score = score;
            Reach = reach;
            HasLineOfSight = hasLineOfSight;
            RangeError = rangeError;
            ThreatAlignment = threatAlignment;
        }
    }

    /// <summary>
    /// Pure locomotion-agnostic spatial and ballistic reasoning shared across ground vehicles, VTOLs, and Newtonian ships.
    /// </summary>
    public static class EinherjarSpatialTactics
    {
        /// <summary>
        /// Solves exact quadratic intercept lead using relative velocity (<c>targetVel - shooterVel</c>).
        /// Pass <see cref="Vector3.Zero"/> for <paramref name="shooterVel"/> when projectiles do not inherit shooter velocity.
        /// </summary>
        public static bool TryComputeIntercept(
            Vector3 shooterPos,
            Vector3 shooterVel,
            Vector3 targetPos,
            Vector3 targetVel,
            float projectileSpeed,
            out Vector3 interceptPoint,
            out float timeToImpact)
        {
            if (!IsFinite(shooterPos) || !IsFinite(shooterVel) || !IsFinite(targetPos) || !IsFinite(targetVel))
            {
                interceptPoint = targetPos;
                timeToImpact = 0f;
                return false;
            }

            if (float.IsPositiveInfinity(projectileSpeed))
            {
                interceptPoint = targetPos;
                timeToImpact = 0f;
                return true;
            }

            if (!float.IsFinite(projectileSpeed) || projectileSpeed <= 1e-3f)
            {
                interceptPoint = targetPos;
                timeToImpact = 0f;
                return false;
            }

            Vector3 relPos = targetPos - shooterPos;
            Vector3 relVel = targetVel - shooterVel;

            float c = Vector3.Dot(relPos, relPos);
            if (c <= 1e-8f)
            {
                interceptPoint = targetPos;
                timeToImpact = 0f;
                return true;
            }

            float a = Vector3.Dot(relVel, relVel) - projectileSpeed * projectileSpeed;
            float b = 2f * Vector3.Dot(relPos, relVel);

            float t;
            if (MathF.Abs(a) < 1e-5f)
            {
                if (b >= -1e-6f)
                {
                    interceptPoint = targetPos;
                    timeToImpact = 0f;
                    return false;
                }
                t = -c / b;
                if (!float.IsFinite(t) || t < 0f)
                {
                    interceptPoint = targetPos;
                    timeToImpact = 0f;
                    return false;
                }
            }
            else
            {
                float disc = b * b - 4f * a * c;
                if (disc < 0f)
                {
                    interceptPoint = targetPos;
                    timeToImpact = 0f;
                    return false;
                }

                float sqrtD = MathF.Sqrt(disc);
                float inv2A = 0.5f / a;
                float t1 = (-b - sqrtD) * inv2A;
                float t2 = (-b + sqrtD) * inv2A;

                t = float.PositiveInfinity;
                if (t1 >= 0f && t1 < t)
                {
                    t = t1;
                }
                if (t2 >= 0f && t2 < t)
                {
                    t = t2;
                }

                if (!float.IsFinite(t))
                {
                    interceptPoint = targetPos;
                    timeToImpact = 0f;
                    return false;
                }
            }

            interceptPoint = targetPos + relVel * t;
            timeToImpact = t;
            return true;
        }

        /// <summary>
        /// Generates and scores candidate orbit, flank, kite, or zone-safe positions around a target,
        /// writing the highest-scoring candidates in descending order into <paramref name="outCandidates"/>.
        /// </summary>
        public static int EvaluateTacticalCandidates(
            in EinheriTacticalQuery query,
            in EinheriZonePressure zone,
            IEinheriMotionModel motion,
            Span<EinheriTacticalCandidate> outCandidates)
        {
            if (motion == null)
            {
                throw new ArgumentNullException(nameof(motion));
            }
            return EvaluateTacticalCandidatesCore(in query, in zone, motion, default, outCandidates);
        }

        private static int EvaluateTacticalCandidatesCore(
            in EinheriTacticalQuery query,
            in EinheriZonePressure zone,
            IEinheriMotionModel? motion,
            in EinheriSelfState fallbackSelf,
            Span<EinheriTacticalCandidate> outCandidates)
        {
            if (outCandidates.Length == 0
                || !IsFinite(query.SelfPos)
                || !IsFinite(query.TargetPos)
                || !float.IsFinite(query.DesiredRange)
                || (zone.HasActiveZone && (!IsFinite(zone.SafeCenter) || !float.IsFinite(zone.SafeRadius) || !float.IsFinite(zone.Urgency))))
            {
                return 0;
            }

            Vector3 toSelf = query.SelfPos - query.TargetPos;
            if (!query.Is3D)
            {
                toSelf.Y = 0f;
            }

            Vector3 radialDir;
            float currentDist = toSelf.Length();
            if (currentDist > 1e-4f)
            {
                radialDir = toSelf / currentDist;
            }
            else
            {
                radialDir = new Vector3(0f, 0f, 1f);
            }

            // Orthonormal basis around radialDir (in XZ plane when !Is3D).
            Vector3 upAxis = new Vector3(0f, 1f, 0f);
            Vector3 tangent = Vector3.Cross(upAxis, radialDir);
            if (tangent.LengthSquared() <= 1e-6f)
            {
                tangent = new Vector3(1f, 0f, 0f);
            }
            else
            {
                tangent = Vector3.Normalize(tangent);
            }
            Vector3 bitangent = query.Is3D ? Vector3.Normalize(Vector3.Cross(tangent, radialDir)) : upAxis;

            Vector3 targetFwdNorm = default;
            bool hasTargetFwd = query.TargetForward.LengthSquared() > 1e-6f;
            if (hasTargetFwd)
            {
                Vector3 tf = query.TargetForward;
                if (!query.Is3D)
                {
                    tf.Y = 0f;
                }
                float tfLen = tf.Length();
                if (tfLen > 1e-4f)
                {
                    targetFwdNorm = tf / tfLen;
                }
                else
                {
                    hasTargetFwd = false;
                }
            }

            float desiredRange = MathF.Max(1f, query.DesiredRange);
            float minRange = MathF.Max(0.5f, MathF.Min(query.MinRange, desiredRange));
            float maxRange = MathF.Max(desiredRange, query.MaxRange);

            const int AzimuthCount = 12;
            int elevCount = query.Is3D ? 3 : 1;
            Span<float> elevAngles = stackalloc float[3];
            elevAngles[0] = 0f;
            elevAngles[1] = 0.42f;
            elevAngles[2] = -0.42f;

            Span<EinheriTacticalCandidate> scratch = stackalloc EinheriTacticalCandidate[36];
            int count = 0;

            float sideSign = query.PreferredSideSign >= 0f ? 1f : -1f;
            float angleStep = (2f * MathF.PI) / AzimuthCount;

            for (int e = 0; e < elevCount; e++)
            {
                float elev = elevAngles[e];
                float cosElev = MathF.Cos(elev);
                float sinElev = MathF.Sin(elev);

                for (int a = 0; a < AzimuthCount; a++)
                {
                    // Offset azimuth slightly toward PreferredSideSign so orbit progresses smoothly.
                    float az = (a * angleStep + 0.35f) * sideSign;
                    float cosAz = MathF.Cos(az);
                    float sinAz = MathF.Sin(az);

                    Vector3 horizDir = radialDir * cosAz + tangent * sinAz;
                    Vector3 candDir = query.Is3D
                        ? Vector3.Normalize(horizDir * cosElev + bitangent * sinElev)
                        : Vector3.Normalize(horizDir);

                    Vector3 candPos = query.TargetPos + candDir * desiredRange;
                    if (!query.Is3D)
                    {
                        candPos.Y = query.SelfPos.Y;
                    }

                    if (zone.HasActiveZone)
                    {
                        candPos = ClampGoalToZone(query.SelfPos, candPos, in zone, query.Is3D, margin: 4f);
                    }

                    float distToTarget = DistanceInFrame(candPos, query.TargetPos, query.Is3D);
                    if (distToTarget < minRange * 0.5f || distToTarget > maxRange * 1.5f)
                    {
                        // Still allow if inside zone clamp, just let rangeError penalize naturally.
                    }

                    EinheriReachEstimate reach = motion != null
                        ? motion.EstimateReach(query.SelfPos, candPos)
                        : KinematicMotionModel.EstimateReach(in fallbackSelf, query.SelfPos, candPos);
                    if (!reach.IsReachable || !float.IsFinite(reach.EstimatedTimeSec))
                    {
                        continue;
                    }

                    bool hasLos = motion != null
                        ? motion.HasLineOfSight(candPos, query.TargetPos)
                        : KinematicMotionModel.HasUnobstructedLineOfSight(candPos, query.TargetPos);
                    if (query.RequireLineOfSight && !hasLos)
                    {
                        continue;
                    }

                    float rangeError = MathF.Abs(distToTarget - desiredRange) / desiredRange;
                    float score = 2.0f - rangeError * 1.8f;

                    // Orbit continuity: mildly prefer forward tangent on PreferredSideSign over dead opposite.
                    float tangentAlign = Vector3.Dot(candDir, tangent * sideSign);
                    score += 0.35f * tangentAlign;

                    // Line of sight bonus/penalty.
                    score += hasLos ? query.LosWeight : -query.LosWeight;

                    // Threat-cone avoidance relative to TargetForward.
                    float threatAlign = 0f;
                    if (hasTargetFwd)
                    {
                        Vector3 fromTarget = candPos - query.TargetPos;
                        if (!query.Is3D)
                        {
                            fromTarget.Y = 0f;
                        }
                        float ftLen = fromTarget.Length();
                        if (ftLen > 1e-4f)
                        {
                            threatAlign = Vector3.Dot(fromTarget / ftLen, targetFwdNorm);
                            if (threatAlign > query.ThreatConeCos)
                            {
                                float excess = (threatAlign - query.ThreatConeCos) / MathF.Max(0.05f, 1f - query.ThreatConeCos);
                                score -= excess * query.ThreatWeight * 1.5f;
                            }
                            else
                            {
                                score += (query.ThreatConeCos - threatAlign) * 0.35f * query.ThreatWeight;
                            }
                        }
                    }

                    // Reachability time and risk cost.
                    float reachCost = reach.EstimatedTimeSec * 0.10f + MathF.Max(0f, reach.RiskCost);
                    score -= reachCost * query.ReachWeight;
                    if (reach.UsesDiscontinuousJump)
                    {
                        // Small bias to avoid spamming jumps when an equivalent continuous path exists.
                        score -= 0.1f;
                    }

                    // Zone safety pressure.
                    if (zone.HasActiveZone)
                    {
                        float urgency = MathF.Max(0f, zone.Urgency);
                        float distFromCenter = DistanceInFrame(candPos, zone.SafeCenter, query.Is3D);
                        float margin = zone.SafeRadius - distFromCenter;
                        if (margin < 0f)
                        {
                            score -= (2.5f + MathF.Abs(margin) * 0.15f) * query.ZoneWeight * (1f + urgency);
                        }
                        else
                        {
                            float normMargin = Math.Clamp(margin / MathF.Max(10f, zone.SafeRadius), 0f, 1f);
                            score += normMargin * 0.6f * query.ZoneWeight * (0.25f + urgency);
                        }
                    }

                    if (float.IsFinite(score) && count < scratch.Length)
                    {
                        scratch[count++] = new EinheriTacticalCandidate(
                            candPos,
                            score,
                            reach,
                            hasLos,
                            rangeError,
                            threatAlign);
                    }
                }
            }

            // Deterministic insertion sort descending by score.
            for (int i = 1; i < count; i++)
            {
                EinheriTacticalCandidate key = scratch[i];
                int j = i - 1;
                while (j >= 0 && scratch[j].Score < key.Score)
                {
                    scratch[j + 1] = scratch[j];
                    j--;
                }
                scratch[j + 1] = key;
            }

            int writeCount = Math.Min(count, outCandidates.Length);
            for (int i = 0; i < writeCount; i++)
            {
                outCandidates[i] = scratch[i];
            }
            return writeCount;
        }

        /// <summary>
        /// Convenience wrapper resolving the motion model from <paramref name="obs"/> (or falling back to
        /// <see cref="KinematicMotionModel"/>) and returning the single highest-scoring tactical candidate.
        /// </summary>
        public static bool TrySelectBestTacticalPosition(
            in EinheriObservation obs,
            in EinheriTacticalQuery query,
            out EinheriTacticalCandidate best)
        {
            Span<EinheriTacticalCandidate> top = stackalloc EinheriTacticalCandidate[1];
            int count = EvaluateTacticalCandidatesCore(in query, in obs.Zone, obs.Motion, in obs.Self, top);
            if (count > 0)
            {
                best = top[0];
                return true;
            }

            best = default;
            return false;
        }

        /// <summary>
        /// Clamps a desired goal position inside an active safe zone with the specified inward margin.
        /// </summary>
        public static Vector3 ClampGoalToZone(
            Vector3 selfPos,
            Vector3 goalPos,
            in EinheriZonePressure zone,
            bool is3D,
            float margin = 5f)
        {
            if (!IsFinite(goalPos))
            {
                if (IsFinite(selfPos))
                {
                    goalPos = selfPos;
                }
                else if (zone.HasActiveZone && IsFinite(zone.SafeCenter))
                {
                    goalPos = zone.SafeCenter;
                }
                else
                {
                    return Vector3.Zero;
                }
            }

            if (!zone.HasActiveZone
                || !float.IsFinite(zone.SafeRadius)
                || zone.SafeRadius <= 0f
                || !IsFinite(zone.SafeCenter))
            {
                return goalPos;
            }

            float safeMargin = float.IsFinite(margin) ? MathF.Max(0f, margin) : 0f;
            float limit = MathF.Max(0f, zone.SafeRadius - safeMargin);
            Vector3 offset = goalPos - zone.SafeCenter;
            if (!is3D)
            {
                offset.Y = 0f;
            }

            float dist = offset.Length();
            if (dist <= limit)
            {
                return goalPos;
            }

            Vector3 dir;
            if (dist > 1e-4f)
            {
                dir = offset / dist;
            }
            else
            {
                Vector3 fallback = selfPos - zone.SafeCenter;
                if (!is3D)
                {
                    fallback.Y = 0f;
                }
                float fbLen = fallback.Length();
                dir = fbLen > 1e-4f ? fallback / fbLen : new Vector3(0f, 0f, 1f);
            }

            Vector3 clamped = zone.SafeCenter + dir * limit;
            if (!is3D)
            {
                clamped.Y = goalPos.Y;
            }
            return clamped;
        }

        private static float DistanceInFrame(Vector3 a, Vector3 b, bool is3D)
        {
            if (is3D)
            {
                return Vector3.Distance(a, b);
            }
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            return MathF.Sqrt(dx * dx + dz * dz);
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }
}
