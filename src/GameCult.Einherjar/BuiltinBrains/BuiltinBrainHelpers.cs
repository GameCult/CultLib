using System;
using System.Numerics;

namespace GameCult.Einherjar.BuiltinBrains
{
    /// <summary>
    /// Allocation-free blocked/invalid handle cooldown memory shared by built-in brains.
    /// </summary>
    internal struct BlockedHandleMemory
    {
        private const float SideFlipCooldownSec = 1.0f;

        private ulong _h0, _h1, _h2, _h3;
        private float _t0, _t1, _t2, _t3;
        private uint _seq, _s0, _s1, _s2, _s3;
        private float _sideFlipCooldown;

        public void Reset()
        {
            _h0 = _h1 = _h2 = _h3 = 0;
            _t0 = _t1 = _t2 = _t3 = 0f;
            _seq = _s0 = _s1 = _s2 = _s3 = 0;
            _sideFlipCooldown = 0f;
        }

        public void TickTimers(float dt)
        {
            if (dt > 0f)
            {
                if (_t0 > 0f) _t0 = MathF.Max(0f, _t0 - dt);
                if (_t1 > 0f) _t1 = MathF.Max(0f, _t1 - dt);
                if (_t2 > 0f) _t2 = MathF.Max(0f, _t2 - dt);
                if (_t3 > 0f) _t3 = MathF.Max(0f, _t3 - dt);
                if (_sideFlipCooldown > 0f) _sideFlipCooldown = MathF.Max(0f, _sideFlipCooldown - dt);
            }
        }

        public bool RecordFeedback(in EinheriExecutionFeedback feedback)
        {
            if (feedback.Status == EinheriIntentStatus.Blocked ||
                feedback.Status == EinheriIntentStatus.InvalidHandle ||
                feedback.Status == EinheriIntentStatus.Unsupported)
            {
                float duration = feedback.IsTerminal || feedback.Status == EinheriIntentStatus.InvalidHandle
                    ? 8.0f
                    : 2.0f;
                if (feedback.TargetHandle != 0)
                {
                    Suppress(feedback.TargetHandle, duration);
                }
                if (feedback.BlockerHandle != 0 && feedback.BlockerHandle != feedback.TargetHandle)
                {
                    Suppress(feedback.BlockerHandle, 2.0f);
                }

                if (_sideFlipCooldown <= 0f)
                {
                    _sideFlipCooldown = SideFlipCooldownSec;
                    return true;
                }
                return false;
            }

            return false;
        }

        public void RecordBlocked(ulong handle, float duration)
        {
            if (handle != 0 && duration > 0f)
            {
                Suppress(handle, duration);
            }
        }

        public bool Update(float dt, in EinheriExecutionFeedback feedback)
        {
            TickTimers(dt);
            return RecordFeedback(in feedback);
        }

        public bool IsSuppressed(ulong handle)
        {
            if (handle == 0)
            {
                return false;
            }
            return (handle == _h0 && _t0 > 0f)
                || (handle == _h1 && _t1 > 0f)
                || (handle == _h2 && _t2 > 0f)
                || (handle == _h3 && _t3 > 0f);
        }

        private void Suppress(ulong handle, float duration)
        {
            uint stamp = ++_seq;
            if (_h0 == handle) { _t0 = duration; _s0 = stamp; return; }
            if (_h1 == handle) { _t1 = duration; _s1 = stamp; return; }
            if (_h2 == handle) { _t2 = duration; _s2 = stamp; return; }
            if (_h3 == handle) { _t3 = duration; _s3 = stamp; return; }

            if (_t0 <= 0f) { _h0 = handle; _t0 = duration; _s0 = stamp; return; }
            if (_t1 <= 0f) { _h1 = handle; _t1 = duration; _s1 = stamp; return; }
            if (_t2 <= 0f) { _h2 = handle; _t2 = duration; _s2 = stamp; return; }
            if (_t3 <= 0f) { _h3 = handle; _t3 = duration; _s3 = stamp; return; }

            // Evict the soonest-expiring slot (tie-breaking by oldest stamp).
            int evictIdx = 0;
            float minT = _t0;
            uint minS = _s0;
            if (_t1 < minT || (_t1 == minT && _s1 < minS)) { evictIdx = 1; minT = _t1; minS = _s1; }
            if (_t2 < minT || (_t2 == minT && _s2 < minS)) { evictIdx = 2; minT = _t2; minS = _s2; }
            if (_t3 < minT || (_t3 == minT && _s3 < minS)) { evictIdx = 3; }

            switch (evictIdx)
            {
                case 0: _h0 = handle; _t0 = duration; _s0 = stamp; break;
                case 1: _h1 = handle; _t1 = duration; _s1 = stamp; break;
                case 2: _h2 = handle; _t2 = duration; _s2 = stamp; break;
                default: _h3 = handle; _t3 = duration; _s3 = stamp; break;
            }
        }
    }

    internal readonly struct SensedTargets
    {
        public readonly bool HasEnemy;
        public readonly EinheriContact Enemy;
        public readonly float EnemyDist;

        public readonly bool HasBearingTrack;
        public readonly EinheriContact BearingTrack;
        public readonly float BearingDist;

        public readonly bool HasStructure;
        public readonly EinheriContact Structure;
        public readonly float StructureDist;

        public readonly bool HasLoot;
        public readonly EinheriContact Loot;
        public readonly float LootDist;

        public readonly bool HasRepair;
        public readonly EinheriContact Repair;
        public readonly float RepairDist;

        public readonly bool HasObjective;
        public readonly EinheriContact Objective;
        public readonly float ObjectiveDist;

        public readonly bool HasOrdnance;
        public readonly EinheriContact Ordnance;
        public readonly float OrdnanceDist;

        public SensedTargets(
            bool hasEnemy, EinheriContact enemy, float enemyDist,
            bool hasBearingTrack, EinheriContact bearingTrack, float bearingDist,
            bool hasStructure, EinheriContact structure, float structureDist,
            bool hasLoot, EinheriContact loot, float lootDist,
            bool hasRepair, EinheriContact repair, float repairDist,
            bool hasObjective, EinheriContact objective, float objectiveDist,
            bool hasOrdnance, EinheriContact ordnance, float ordnanceDist)
        {
            HasEnemy = hasEnemy; Enemy = enemy; EnemyDist = enemyDist;
            HasBearingTrack = hasBearingTrack; BearingTrack = bearingTrack; BearingDist = bearingDist;
            HasStructure = hasStructure; Structure = structure; StructureDist = structureDist;
            HasLoot = hasLoot; Loot = loot; LootDist = lootDist;
            HasRepair = hasRepair; Repair = repair; RepairDist = repairDist;
            HasObjective = hasObjective; Objective = objective; ObjectiveDist = objectiveDist;
            HasOrdnance = hasOrdnance; Ordnance = ordnance; OrdnanceDist = ordnanceDist;
        }
    }

    internal static class BuiltinBrainHelpers
    {
        public static bool TryFindContact(ReadOnlySpan<EinheriContact> contacts, ulong handleId, out EinheriContact found)
        {
            if (handleId == 0)
            {
                found = default;
                return false;
            }
            for (int i = 0; i < contacts.Length; i++)
            {
                if (contacts[i].HandleId == handleId)
                {
                    found = contacts[i];
                    return true;
                }
            }
            found = default;
            return false;
        }

        public static void ResolveObjectiveAffordance(
            in EinheriObservation obs,
            in EinheriContact objective,
            out AffordanceHandle affordance,
            out float desiredRange)
        {
            if (obs.Ontology != null &&
                objective.SmartObject.HasArchetype &&
                objective.SmartObject.OntologyId == obs.Ontology.OntologyId)
            {
                obs.Ontology.TryGetFirstExecutableAffordance(
                    objective.SmartObject,
                    obs.Self.Capabilities,
                    obs.Self.ActorTags,
                    out affordance);
                desiredRange = obs.Ontology.GetInteractionRange(objective.SmartObject);
                return;
            }

            affordance = default;
            desiredRange = 0f;
        }

        public static SensedTargets Sense(in EinheriObservation obs, in BlockedHandleMemory blocked)
        {
            bool hasEnemy = false; EinheriContact bestEnemy = default; float bestEnemyScore = float.NegativeInfinity; float enemyDist = 0f;
            bool hasBearing = false; EinheriContact bestBearing = default; float bestBearingDist = float.PositiveInfinity;
            bool hasStruct = false; EinheriContact bestStruct = default; float bestStructScore = float.NegativeInfinity; float structDist = 0f;
            bool hasLoot = false; EinheriContact bestLoot = default; float bestLootScore = float.NegativeInfinity; float lootDist = 0f;
            bool hasRepair = false; EinheriContact bestRepair = default; float bestRepairDist = float.PositiveInfinity;
            bool hasObj = false; EinheriContact bestObj = default; float bestObjScore = float.NegativeInfinity; float objDist = 0f;
            bool hasOrd = false; EinheriContact bestOrd = default; float bestOrdDist = float.PositiveInfinity;

            IEinheriMotionModel? motion = obs.Motion;
            Vector3 selfPos = obs.Self.Position;

            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref obs.Contacts[i];
                if (c.IsDisabled || blocked.IsSuppressed(c.HandleId))
                {
                    continue;
                }

                float dist = Vector3.Distance(selfPos, c.Position);
                switch (c.Kind)
                {
                    case EinheriContactKind.HostileCombatant:
                    {
                        if (!c.CanEngage || !c.IsLiveSensed)
                        {
                            if (dist < bestBearingDist)
                            {
                                hasBearing = true;
                                bestBearing = c;
                                bestBearingDist = dist;
                            }
                            break;
                        }

                        float uncertaintyPenalty = float.IsFinite(c.PositionUncertaintyM)
                            ? MathF.Min(1.5f, c.PositionUncertaintyM * 0.02f)
                            : 1.5f;
                        float score = c.ThreatScore * 1.6f + (1f - UtilityCurves.Clamp01(c.HealthRatio)) * 1.2f
                            + (c.HasLineOfSight ? 0.8f : 0f)
                            + ((c.Flags & EinheriContactFlags.IsPriority) != 0 ? 1.5f : 0f)
                            - uncertaintyPenalty
                            - dist * 0.008f;
                        if (score > bestEnemyScore)
                        {
                            hasEnemy = true;
                            bestEnemy = c;
                            bestEnemyScore = score;
                            enemyDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.Structure:
                    {
                        if (!c.CanEngage || !c.IsLiveSensed)
                        {
                            break;
                        }
                        float score = c.ValueScore + c.ThreatScore + (c.HasLineOfSight ? 0.5f : 0f) - dist * 0.006f;
                        if (score > bestStructScore)
                        {
                            hasStruct = true;
                            bestStruct = c;
                            bestStructScore = score;
                            structDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.LootDrop:
                    {
                        if (c.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            break;
                        }
                        if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                        {
                            break;
                        }
                        float score = MathF.Max(0.25f, c.ValueScore) - dist * 0.015f;
                        if (score > bestLootScore)
                        {
                            hasLoot = true;
                            bestLoot = c;
                            bestLootScore = score;
                            lootDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.RepairPickup:
                    {
                        if (c.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            break;
                        }
                        if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                        {
                            break;
                        }
                        if (dist < bestRepairDist)
                        {
                            hasRepair = true;
                            bestRepair = c;
                            bestRepairDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.Objective:
                    {
                        if (c.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            break;
                        }
                        if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                        {
                            break;
                        }
                        float score = MathF.Max(0.5f, c.ValueScore)
                            + ((c.Flags & EinheriContactFlags.IsPriority) != 0 ? 1.2f : 0f)
                            - dist * 0.005f;
                        if (score > bestObjScore)
                        {
                            hasObj = true;
                            bestObj = c;
                            bestObjScore = score;
                            objDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.OrdnanceThreat:
                    {
                        if (dist < bestOrdDist)
                        {
                            hasOrd = true;
                            bestOrd = c;
                            bestOrdDist = dist;
                        }
                        break;
                    }
                }
            }

            return new SensedTargets(
                hasEnemy, bestEnemy, enemyDist,
                hasBearing, bestBearing, bestBearingDist,
                hasStruct, bestStruct, structDist,
                hasLoot, bestLoot, lootDist,
                hasRepair, bestRepair, bestRepairDist,
                hasObj, bestObj, objDist,
                hasOrd, bestOrd, bestOrdDist);
        }

        public static EinheriFirePolicy SelectFirePolicy(in EinheriSelfState self, bool opportunistic = false)
        {
            if (!self.CanFire || self.HeatOrResourceLoad >= 0.92f)
            {
                return EinheriFirePolicy.HoldFire;
            }
            if (opportunistic)
            {
                return EinheriFirePolicy.Opportunistic;
            }
            if (self.HeatOrResourceLoad >= 0.72f)
            {
                return EinheriFirePolicy.Burst;
            }
            return EinheriFirePolicy.FireWhenAligned;
        }

        public static float ResolvePreferredRange(in EinheriSelfState self)
        {
            if (self.PreferredRange > 1f)
            {
                return self.PreferredRange;
            }
            if (self.MaxWeaponRange > 2f)
            {
                return self.MaxWeaponRange * 0.65f;
            }
            return 50f;
        }

        public static TacticalIntent BuildCombatIntent(
            in EinheriObservation obs,
            in EinheriContact target,
            float targetDist,
            float sideSign,
            bool forceOrbit,
            uint reasonCode)
        {
            float desiredRange = ResolvePreferredRange(in obs.Self);
            float maxRange = MathF.Max(desiredRange, obs.Self.MaxWeaponRange);

            Vector3 aimPoint = target.AimPosition;
            Vector3 shooterVel = obs.Self.ProjectilesInheritVelocity ? obs.Self.Velocity : Vector3.Zero;
            if (EinherjarSpatialTactics.TryComputeIntercept(
                    obs.Self.Position,
                    shooterVel,
                    target.AimPosition,
                    target.Velocity,
                    obs.Self.ProjectileSpeed,
                    out Vector3 solvedAim,
                    out _))
            {
                aimPoint = solvedAim;
            }

            Vector3 targetForward = TryNormalize(target.Velocity, out Vector3 targetFwdNorm)
                ? targetFwdNorm
                : default;

            var query = new EinheriTacticalQuery(
                obs.Self.Position,
                target.Position,
                targetForward,
                desiredRange: desiredRange,
                minRange: desiredRange * 0.55f,
                maxRange: maxRange,
                preferredSideSign: sideSign,
                is3D: obs.Self.Is3D,
                requireLineOfSight: false);

            Vector3 moveGoal = target.Position;
            if (EinherjarSpatialTactics.TrySelectBestTacticalPosition(in obs, in query, out EinheriTacticalCandidate best))
            {
                moveGoal = best.Position;
            }
            else if (obs.Zone.HasActiveZone)
            {
                moveGoal = EinherjarSpatialTactics.ClampGoalToZone(obs.Self.Position, moveGoal, in obs.Zone, obs.Self.Is3D);
            }

            EinheriFirePolicy firePolicy = SelectFirePolicy(in obs.Self);
            bool shouldOrbit = forceOrbit || !target.HasLineOfSight || targetDist <= maxRange * 1.1f;

            if (target.Kind == EinheriContactKind.Structure)
            {
                return TacticalIntent.AttackStructure(
                    target.HandleId,
                    aimPoint,
                    moveGoal,
                    desiredRange,
                    firePolicy,
                    speedScale: 1f,
                    reasonCode: reasonCode);
            }

            if (shouldOrbit)
            {
                return TacticalIntent.OrbitOrFlank(
                    target.HandleId,
                    moveGoal,
                    aimPoint,
                    desiredRange,
                    firePolicy,
                    speedScale: 1f,
                    reasonCode: reasonCode);
            }

            return TacticalIntent.EngageTarget(
                target.HandleId,
                aimPoint,
                moveGoal,
                desiredRange,
                firePolicy,
                speedScale: 1f,
                reasonCode: reasonCode);
        }

        public static bool TryNormalize(Vector3 v, out Vector3 normalized, float minLengthSq = 1e-4f)
        {
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            {
                normalized = default;
                return false;
            }

            float maxAbs = MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z)));
            if (maxAbs <= 0f)
            {
                normalized = default;
                return false;
            }

            if (maxAbs < 1e15f && maxAbs > 1e-15f)
            {
                float lenSq = v.LengthSquared();
                if (!(lenSq > minLengthSq))
                {
                    normalized = default;
                    return false;
                }
                normalized = v / MathF.Sqrt(lenSq);
                return true;
            }

            Vector3 scaled = v / maxAbs;
            float scaledLen = scaled.Length();
            if (!float.IsFinite(scaledLen) || scaledLen <= 0f)
            {
                normalized = default;
                return false;
            }

            if (minLengthSq > 0f && maxAbs <= 1e-15f)
            {
                double exactLenSq = (double)v.X * v.X + (double)v.Y * v.Y + (double)v.Z * v.Z;
                if (!(exactLenSq > minLengthSq))
                {
                    normalized = default;
                    return false;
                }
            }

            normalized = scaled / scaledLen;
            return true;
        }

        public static Vector3 ComputeZoneEscapeGoal(in EinheriObservation obs)
        {
            if (TryNormalize(obs.Zone.EscapeDirection, out Vector3 dir))
            {
                float step = MathF.Max(30f, obs.Self.MaxSpeed * 2.5f);
                Vector3 candidate = obs.Self.Position + dir * step;
                return EinherjarSpatialTactics.ClampGoalToZone(obs.Self.Position, candidate, in obs.Zone, obs.Self.Is3D, margin: 8f);
            }
            return obs.Zone.SafeCenter;
        }

        public static Vector3 ComputeRetreatGoal(in EinheriObservation obs, in SensedTargets sensed, float patrolAngleRad)
        {
            if (sensed.HasRepair)
            {
                return sensed.Repair.Position;
            }
            if (obs.Zone.HasActiveZone)
            {
                return obs.Zone.SafeCenter;
            }

            Vector3? threatPos = null;
            if (sensed.HasEnemy)
            {
                threatPos = sensed.Enemy.Position;
            }
            else if (sensed.HasOrdnance)
            {
                threatPos = sensed.Ordnance.Position;
            }
            else if (sensed.HasStructure)
            {
                threatPos = sensed.Structure.Position;
            }
            else if (sensed.HasBearingTrack)
            {
                threatPos = sensed.BearingTrack.Position;
            }

            if (threatPos.HasValue)
            {
                Vector3 away = obs.Self.Position - threatPos.Value;
                if (!obs.Self.Is3D)
                {
                    away.Y = 0f;
                }
                if (!TryNormalize(away, out Vector3 dir))
                {
                    Vector3 fwd = obs.Self.Forward;
                    if (!obs.Self.Is3D)
                    {
                        fwd.Y = 0f;
                    }
                    dir = TryNormalize(fwd, out Vector3 fwdDir) ? -fwdDir : Vector3.UnitX;
                }
                float maxSpeed = float.IsFinite(obs.Self.MaxSpeed) && obs.Self.MaxSpeed > 0f ? obs.Self.MaxSpeed : 10f;
                float retreatDist = MathF.Max(30f, maxSpeed * 2f);
                return obs.Self.Position + dir * retreatDist;
            }

            return ComputePatrolGoal(in obs, patrolAngleRad);
        }

        public static Vector3 ComputeOrdnanceEvadeGoal(in EinheriObservation obs, in EinheriContact ordnance, float sideSign)
        {
            Vector3 rel = obs.Self.Position - ordnance.Position;
            if (!obs.Self.Is3D)
            {
                rel.Y = 0f;
            }
            Vector3 away = TryNormalize(rel, out Vector3 awayDir) ? awayDir : new Vector3(1f, 0f, 0f);
            Vector3 perp = new Vector3(-away.Z * sideSign, 0f, away.X * sideSign);
            Vector3 dodgeDir = TryNormalize(away * 0.65f + perp * 0.75f, out Vector3 dodgeNorm)
                ? dodgeNorm
                : away;
            float step = MathF.Max(20f, obs.Self.MaxSpeed * 1.5f);
            Vector3 goal = obs.Self.Position + dodgeDir * step;
            return EinherjarSpatialTactics.ClampGoalToZone(obs.Self.Position, goal, in obs.Zone, obs.Self.Is3D);
        }

        public static Vector3 ComputePatrolGoal(in EinheriObservation obs, float angleRad)
        {
            Vector3 center = obs.Zone.HasActiveZone ? obs.Zone.SafeCenter : obs.Self.Position;
            float radius = obs.Zone.HasActiveZone ? MathF.Max(15f, obs.Zone.SafeRadius * 0.45f) : 45f;
            Vector3 offset = new Vector3(MathF.Cos(angleRad) * radius, 0f, MathF.Sin(angleRad) * radius);
            if (!obs.Self.Is3D)
            {
                offset.Y = 0f;
                center.Y = obs.Self.Position.Y;
            }
            Vector3 goal = center + offset;
            return EinherjarSpatialTactics.ClampGoalToZone(obs.Self.Position, goal, in obs.Zone, obs.Self.Is3D);
        }
    }
}
