using System;
using System.Numerics;

namespace GameCult.Einherjar.BuiltinBrains
{
    /// <summary>
    /// Built-in deterministic utility AI brain scoring actions via <see cref="UtilityCurves"/>
    /// (with Dave Mark's IAUS compensation and commitment hysteresis)
    /// and selecting positions with <see cref="EinherjarSpatialTactics"/>.
    /// </summary>
    public sealed class UtilityEinherjarBrain : IEinherjarBrain
    {
        /// <summary>Default commitment inertia bonus applied to the currently active action/target.</summary>
        public const float DefaultCommitmentHysteresis = 0.12f;

        private enum ActionKind : uint
        {
            None = 0,
            Hold = 1,
            EscapeZone = 2,
            EvadeOrdnance = 3,
            RetreatAndRepair = 4,
            EngageEnemy = 5,
            OrbitFlank = 6,
            AttackStructure = 7,
            LootNearest = 8,
            InteractObjective = 9,
            InvestigateBearing = 10,
            Patrol = 11
        }

        private readonly float _commitmentHysteresis;
        private float _sideSign = 1f;
        private float _strafeTimer;
        private float _patrolAngle;
        private ActionKind _committedAction;
        private ulong _committedTargetHandle;
        private EinherjarRng _rng;
        private BlockedHandleMemory _blocked;

        /// <summary>Creates a <see cref="UtilityEinherjarBrain"/> with configurable commitment hysteresis bonus.</summary>
        public UtilityEinherjarBrain(float commitmentHysteresis = DefaultCommitmentHysteresis)
        {
            _commitmentHysteresis = commitmentHysteresis >= 0f && float.IsFinite(commitmentHysteresis)
                ? commitmentHysteresis
                : DefaultCommitmentHysteresis;
            Reset(0, 0, 0);
        }

        /// <summary>Configured commitment hysteresis bonus applied to avoid action thrashing.</summary>
        public float CommitmentHysteresis => _commitmentHysteresis;

        /// <inheritdoc />
        public BrainKey Key => EinherjarBrains.Utility;

        /// <inheritdoc />
        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            _rng = EinherjarRng.FromMatch(matchSeed, actorId, salt: 0x5554494Cu);
            _sideSign = _rng.NextSign();
            _strafeTimer = _rng.NextFloat(1.5f, 3.0f);
            _patrolAngle = _rng.NextFloat(0f, 2f * MathF.PI);
            _committedAction = ActionKind.None;
            _committedTargetHandle = 0;
            _blocked.Reset();
        }

        /// <inheritdoc />
        public TacticalIntent Decide(in EinheriObservation obs)
        {
            float dt = obs.Tick.Dt > 0f && float.IsFinite(obs.Tick.Dt) ? obs.Tick.Dt : 0f;
            bool wasBlocked = _blocked.Update(dt, in obs.LastFeedback);
            if (wasBlocked)
            {
                _sideSign = -_sideSign;
                _strafeTimer = 2.0f;
                if (obs.LastFeedback.IsTerminal || obs.LastFeedback.TargetHandle == _committedTargetHandle)
                {
                    _committedAction = ActionKind.None;
                    _committedTargetHandle = 0;
                }
            }
            else
            {
                _strafeTimer -= dt;
                if (_strafeTimer <= 0f)
                {
                    _sideSign = -_sideSign;
                    _strafeTimer = _rng.NextFloat(1.8f, 3.2f);
                }
            }
            _patrolAngle += dt * 0.30f * _sideSign;

            SensedTargets sensed = BuiltinBrainHelpers.Sense(in obs, in _blocked);

            bool hasFiniteHealth = float.IsFinite(obs.Self.HealthRatio);

            ActionKind bestAction = ActionKind.Patrol;
            ulong bestHandle = 0;
            float bestScore = 0.08f + (hasFiniteHealth && _committedAction == ActionKind.Patrol ? _commitmentHysteresis * 0.5f : 0f);

            // 1. Escape contracting zone.
            if (obs.Zone.HasActiveZone)
            {
                float edgeRisk = !float.IsFinite(obs.Zone.SignedDistanceToEdge) || obs.Zone.SignedDistanceToEdge <= 0f
                    ? 1f
                    : UtilityCurves.Inverse(obs.Zone.SignedDistanceToEdge / 25f);
                float urgency = float.IsFinite(obs.Zone.Urgency) ? UtilityCurves.Clamp01(obs.Zone.Urgency) : 0f;
                float score = UtilityCurves.Compensate(MathF.Max(urgency, edgeRisk), 2) * 1.15f;
                if (hasFiniteHealth)
                {
                    score += CommitmentBonus(ActionKind.EscapeZone, 0);
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAction = ActionKind.EscapeZone;
                    bestHandle = 0;
                }
            }

            // 2. Evade ordnance threat.
            if (sensed.HasOrdnance && sensed.OrdnanceDist < 30f)
            {
                float prox = UtilityCurves.Inverse(sensed.OrdnanceDist / 30f);
                float score = UtilityCurves.Logistic(prox, steepness: 8f, midpoint: 0.45f) * 1.05f;
                if (hasFiniteHealth)
                {
                    score += CommitmentBonus(ActionKind.EvadeOrdnance, sensed.Ordnance.HandleId);
                }
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAction = ActionKind.EvadeOrdnance;
                    bestHandle = sensed.Ordnance.HandleId;
                }
            }

            // 3. Retreat & repair when hull is low or overheated (non-finite health fails closed as damaged).
            bool hasFiniteHeat = float.IsFinite(obs.Self.HeatOrResourceLoad);
            float lowHull = hasFiniteHealth ? UtilityCurves.Inverse(obs.Self.HealthRatio, slope: 1.5f) : 1f;
            float highHeat = hasFiniteHeat ? UtilityCurves.Quadratic(obs.Self.HeatOrResourceLoad, 2f) : 0f;
            if (lowHull > 0.35f || highHeat > 0.72f || (hasFiniteHealth && sensed.HasRepair && obs.Self.HealthRatio < 0.75f))
            {
                float repairBonus = sensed.HasRepair ? UtilityCurves.Inverse(sensed.RepairDist / 120f) * 0.25f : 0f;
                ulong repairHandle = sensed.HasRepair ? sensed.Repair.HandleId : 0;
                float score = MathF.Max(lowHull * 0.98f, highHeat * 0.85f) + repairBonus;
                score += CommitmentBonus(ActionKind.RetreatAndRepair, repairHandle);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAction = ActionKind.RetreatAndRepair;
                    bestHandle = repairHandle;
                }
            }

            float fireReadiness = obs.Self.CanFire ? 1f : 0.25f;
            float hullReadiness = hasFiniteHealth
                ? UtilityCurves.Clamp01(0.20f + 0.80f * UtilityCurves.Clamp01(obs.Self.HealthRatio / 0.45f))
                : 0.20f;
            float heatReadiness = 1f - 0.65f * highHeat;
            float combatReadiness = fireReadiness * hullReadiness * heatReadiness;

            // 4. Engage or flank hostile combatant.
            if (sensed.HasEnemy)
            {
                float maxRange = MathF.Max(10f, obs.Self.MaxWeaponRange);
                float rangeFit = 0.55f + 0.45f * UtilityCurves.Smoothstep(
                    1f - UtilityCurves.Normalize(sensed.EnemyDist, 0f, maxRange * 1.6f));
                float healthAdv = UtilityCurves.Clamp01(
                    0.55f + UtilityCurves.Clamp01(obs.Self.HealthRatio) * 0.25f + (1f - UtilityCurves.Clamp01(sensed.Enemy.HealthRatio)) * 0.20f);
                float threat = UtilityCurves.Clamp01(0.65f + MathF.Max(0f, sensed.Enemy.ThreatScore) * 0.35f);
                float raw = rangeFit * healthAdv * threat;
                bool needFlank = !sensed.Enemy.HasLineOfSight || sensed.EnemyDist < obs.Self.PreferredRange * 0.65f;
                ActionKind combatKind = needFlank ? ActionKind.OrbitFlank : ActionKind.EngageEnemy;
                float combatScore = UtilityCurves.Compensate(raw, 3) * 0.95f * combatReadiness
                    + (hasFiniteHealth ? CommitmentBonus(combatKind, sensed.Enemy.HandleId) : 0f);

                if (combatScore > bestScore)
                {
                    bestScore = combatScore;
                    bestAction = combatKind;
                    bestHandle = sensed.Enemy.HandleId;
                }
            }

            // 5. Attack structure.
            if (sensed.HasStructure)
            {
                float maxRange = MathF.Max(10f, obs.Self.MaxWeaponRange);
                float rangeFit = 1f - UtilityCurves.Normalize(sensed.StructureDist, 0f, maxRange * 1.6f);
                float structScore = UtilityCurves.Compensate(rangeFit * MathF.Max(0.4f, sensed.Structure.ValueScore), 2) * 0.72f * combatReadiness
                    + (hasFiniteHealth ? CommitmentBonus(ActionKind.AttackStructure, sensed.Structure.HandleId) : 0f);
                if (structScore > bestScore)
                {
                    bestScore = structScore;
                    bestAction = ActionKind.AttackStructure;
                    bestHandle = sensed.Structure.HandleId;
                }
            }

            // 6. Loot pickup.
            if (sensed.HasLoot)
            {
                float distFactor = UtilityCurves.Inverse(sensed.LootDist / 120f);
                float valFactor = sensed.Loot.ValueScore <= 0f
                    ? 0.05f
                    : UtilityCurves.Clamp01(0.30f + sensed.Loot.ValueScore * 0.55f);
                float lootScore = UtilityCurves.Compensate(distFactor * valFactor, 2) * 0.68f
                    + (hasFiniteHealth ? CommitmentBonus(ActionKind.LootNearest, sensed.Loot.HandleId) : 0f);
                if (lootScore > bestScore)
                {
                    bestScore = lootScore;
                    bestAction = ActionKind.LootNearest;
                    bestHandle = sensed.Loot.HandleId;
                }
            }

            // 7. Interact with objective.
            if (sensed.HasObjective)
            {
                float distFactor = UtilityCurves.Inverse(sensed.ObjectiveDist / 160f);
                float objScore = UtilityCurves.Compensate(distFactor * UtilityCurves.Clamp01(0.5f + sensed.Objective.ValueScore * 0.4f), 2) * 0.70f
                    + (hasFiniteHealth ? CommitmentBonus(ActionKind.InteractObjective, sensed.Objective.HandleId) : 0f);
                if (objScore > bestScore)
                {
                    bestScore = objScore;
                    bestAction = ActionKind.InteractObjective;
                    bestHandle = sensed.Objective.HandleId;
                }
            }

            // 8. Investigate bearing-only / LKP track when no higher action won.
            if (sensed.HasBearingTrack && !sensed.HasEnemy && bestScore < 0.35f)
            {
                bestAction = ActionKind.InvestigateBearing;
                bestHandle = sensed.BearingTrack.HandleId;
            }
            else if (!obs.Zone.HasActiveZone && !sensed.HasEnemy && !sensed.HasStructure && !sensed.HasObjective && !sensed.HasLoot && !sensed.HasBearingTrack)
            {
                bestAction = ActionKind.Hold;
                bestHandle = 0;
            }

            _committedAction = bestAction;
            _committedTargetHandle = bestHandle;

            return BuildIntent(bestAction, in obs, in sensed);
        }

        private float CommitmentBonus(ActionKind candidateAction, ulong candidateHandle)
        {
            if (_commitmentHysteresis <= 0f || _committedAction != candidateAction)
            {
                return 0f;
            }
            if (candidateHandle != 0 && _committedTargetHandle != 0 && candidateHandle != _committedTargetHandle)
            {
                return 0f;
            }
            return _commitmentHysteresis;
        }

        private TacticalIntent BuildIntent(ActionKind action, in EinheriObservation obs, in SensedTargets sensed)
        {
            switch (action)
            {
                case ActionKind.EscapeZone:
                    return TacticalIntent.MoveTo(
                        BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs),
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: (uint)ActionKind.EscapeZone);

                case ActionKind.EvadeOrdnance when sensed.HasOrdnance:
                    return TacticalIntent.MoveTo(
                        BuiltinBrainHelpers.ComputeOrdnanceEvadeGoal(in obs, in sensed.Ordnance, _sideSign),
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: (uint)ActionKind.EvadeOrdnance);

                case ActionKind.RetreatAndRepair:
                {
                    Vector3 safePos = BuiltinBrainHelpers.ComputeRetreatGoal(in obs, in sensed, _patrolAngle);
                    ulong handle = sensed.HasRepair ? sensed.Repair.HandleId : 0;
                    EinheriFirePolicy firePolicy = !float.IsFinite(obs.Self.HeatOrResourceLoad) || obs.Self.HeatOrResourceLoad >= 0.85f
                        ? EinheriFirePolicy.HoldFire
                        : BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true);
                    return TacticalIntent.RetreatAndRepair(
                        safePos,
                        repairHandle: handle,
                        speedScale: 1f,
                        firePolicy: firePolicy,
                        reasonCode: (uint)ActionKind.RetreatAndRepair);
                }

                case ActionKind.OrbitFlank when sensed.HasEnemy:
                    return BuiltinBrainHelpers.BuildCombatIntent(
                        in obs,
                        in sensed.Enemy,
                        sensed.EnemyDist,
                        _sideSign,
                        forceOrbit: true,
                        reasonCode: (uint)ActionKind.OrbitFlank);

                case ActionKind.EngageEnemy when sensed.HasEnemy:
                    return BuiltinBrainHelpers.BuildCombatIntent(
                        in obs,
                        in sensed.Enemy,
                        sensed.EnemyDist,
                        _sideSign,
                        forceOrbit: false,
                        reasonCode: (uint)ActionKind.EngageEnemy);

                case ActionKind.AttackStructure when sensed.HasStructure:
                    return BuiltinBrainHelpers.BuildCombatIntent(
                        in obs,
                        in sensed.Structure,
                        sensed.StructureDist,
                        _sideSign,
                        forceOrbit: false,
                        reasonCode: (uint)ActionKind.AttackStructure);

                case ActionKind.LootNearest when sensed.HasLoot:
                    return TacticalIntent.LootNearest(
                        sensed.Loot.LootCategory != EinheriLootFilter.None ? sensed.Loot.LootCategory : EinheriLootFilter.Any,
                        preferredHandle: sensed.Loot.HandleId,
                        fallbackPosition: sensed.Loot.Position,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: (uint)ActionKind.LootNearest);

                case ActionKind.InteractObjective when sensed.HasObjective:
                {
                    BuiltinBrainHelpers.ResolveObjectiveAffordance(in obs, in sensed.Objective, out AffordanceHandle affordance, out float desiredRange);
                    return TacticalIntent.InteractObjective(
                        sensed.Objective.HandleId,
                        sensed.Objective.Position,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        affordance: affordance,
                        reasonCode: (uint)ActionKind.InteractObjective,
                        desiredRange: desiredRange);
                }

                case ActionKind.InvestigateBearing when sensed.HasBearingTrack:
                    return TacticalIntent.MoveTo(
                        EinherjarSpatialTactics.ClampGoalToZone(obs.Self.Position, sensed.BearingTrack.Position, in obs.Zone, obs.Self.Is3D),
                        speedScale: 0.9f,
                        firePolicy: EinheriFirePolicy.HoldFire,
                        targetHandle: sensed.BearingTrack.HandleId,
                        reasonCode: (uint)ActionKind.InvestigateBearing);

                case ActionKind.Patrol:
                    return TacticalIntent.MoveTo(
                        BuiltinBrainHelpers.ComputePatrolGoal(in obs, _patrolAngle),
                        speedScale: 0.75f,
                        firePolicy: EinheriFirePolicy.HoldFire,
                        reasonCode: (uint)ActionKind.Patrol);

                default:
                    return TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 20f, EinheriFirePolicy.HoldFire, reasonCode: (uint)ActionKind.Hold);
            }
        }
    }
}
