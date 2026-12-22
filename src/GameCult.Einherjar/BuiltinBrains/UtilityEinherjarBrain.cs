using System;
using System.Numerics;

namespace GameCult.Einherjar.BuiltinBrains
{
    /// <summary>
    /// Built-in deterministic utility AI brain scoring actions via <see cref="UtilityCurves"/>
    /// and selecting positions with <see cref="EinherjarSpatialTactics"/>.
    /// </summary>
    public sealed class UtilityEinherjarBrain : IEinherjarBrain
    {
        /// <summary>Default registry ID for <see cref="UtilityEinherjarBrain"/>.</summary>
        public const string DefaultId = "einherjar.utility";

        private enum ActionKind : uint
        {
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

        private readonly string _id;
        private float _sideSign = 1f;
        private float _strafeTimer;
        private float _patrolAngle;
        private EinherjarRng _rng;
        private BlockedHandleMemory _blocked;

        /// <summary>Creates a <see cref="UtilityEinherjarBrain"/> with the default or custom ID.</summary>
        public UtilityEinherjarBrain(string id = DefaultId)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("Brain ID cannot be empty.", nameof(id));
            }
            _id = id;
            Reset(0, 0, 0);
        }

        /// <inheritdoc />
        public string Id => _id;

        /// <inheritdoc />
        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            _rng = EinherjarRng.FromMatch(matchSeed, actorId, salt: 0x5554494Cu);
            _sideSign = _rng.NextSign();
            _strafeTimer = _rng.NextFloat(1.5f, 3.0f);
            _patrolAngle = _rng.NextFloat(0f, 2f * MathF.PI);
            _blocked.Reset();
        }

        /// <inheritdoc />
        public TacticalIntent Decide(in EinheriObservation obs)
        {
            float dt = obs.Tick.Dt > 0f && float.IsFinite(obs.Tick.Dt) ? obs.Tick.Dt : 0f;
            if (_blocked.Update(dt, in obs.LastFeedback))
            {
                _sideSign = -_sideSign;
                _strafeTimer = 2.0f;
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

            ActionKind bestAction = ActionKind.Patrol;
            float bestScore = 0.08f;

            // 1. Escape contracting zone.
            if (obs.Zone.HasActiveZone)
            {
                float edgeRisk = obs.Zone.SignedDistanceToEdge <= 0f
                    ? 1f
                    : UtilityCurves.Inverse(obs.Zone.SignedDistanceToEdge / 25f);
                float score = UtilityCurves.Compensate(MathF.Max(obs.Zone.Urgency, edgeRisk), 2) * 1.15f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAction = ActionKind.EscapeZone;
                }
            }

            // 2. Evade ordnance threat.
            if (sensed.HasOrdnance && sensed.OrdnanceDist < 30f)
            {
                float prox = UtilityCurves.Inverse(sensed.OrdnanceDist / 30f);
                float score = UtilityCurves.Logistic(prox, steepness: 8f, midpoint: 0.45f) * 1.05f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAction = ActionKind.EvadeOrdnance;
                }
            }

            // 3. Retreat & repair when hull is low or overheated.
            float lowHull = UtilityCurves.Inverse(obs.Self.HealthRatio, slope: 1.5f);
            float highHeat = UtilityCurves.Quadratic(obs.Self.HeatOrResourceLoad, 2f);
            if (lowHull > 0.35f || highHeat > 0.72f || (sensed.HasRepair && obs.Self.HealthRatio < 0.75f))
            {
                float repairBonus = sensed.HasRepair ? UtilityCurves.Inverse(sensed.RepairDist / 120f) * 0.25f : 0f;
                float score = MathF.Max(lowHull * 0.98f, highHeat * 0.75f) + repairBonus;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAction = ActionKind.RetreatAndRepair;
                }
            }

            // 4. Engage or flank hostile combatant.
            if (sensed.HasEnemy)
            {
                float maxRange = MathF.Max(10f, obs.Self.MaxWeaponRange);
                float rangeFit = UtilityCurves.Smoothstep(1f - UtilityCurves.Normalize(sensed.EnemyDist, 0f, maxRange * 1.5f));
                float healthAdv = UtilityCurves.Linear(obs.Self.HealthRatio * 0.6f + (1f - sensed.Enemy.HealthRatio) * 0.4f);
                float threat = UtilityCurves.Clamp01(0.4f + sensed.Enemy.ThreatScore * 0.4f);
                float raw = rangeFit * healthAdv * threat;
                float combatScore = UtilityCurves.Compensate(raw, 3) * 0.92f;

                if (combatScore > bestScore)
                {
                    bestScore = combatScore;
                    bool needFlank = !sensed.Enemy.HasLineOfSight || sensed.EnemyDist < obs.Self.PreferredRange * 0.65f;
                    bestAction = needFlank ? ActionKind.OrbitFlank : ActionKind.EngageEnemy;
                }
            }

            // 5. Attack structure.
            if (sensed.HasStructure)
            {
                float maxRange = MathF.Max(10f, obs.Self.MaxWeaponRange);
                float rangeFit = 1f - UtilityCurves.Normalize(sensed.StructureDist, 0f, maxRange * 1.6f);
                float structScore = UtilityCurves.Compensate(rangeFit * MathF.Max(0.4f, sensed.Structure.ValueScore), 2) * 0.72f;
                if (structScore > bestScore)
                {
                    bestScore = structScore;
                    bestAction = ActionKind.AttackStructure;
                }
            }

            // 6. Loot pickup.
            if (sensed.HasLoot)
            {
                float distFactor = UtilityCurves.Inverse(sensed.LootDist / 120f);
                float valFactor = UtilityCurves.Clamp01(0.35f + sensed.Loot.ValueScore * 0.5f);
                float lootScore = UtilityCurves.Compensate(distFactor * valFactor, 2) * 0.68f;
                if (lootScore > bestScore)
                {
                    bestScore = lootScore;
                    bestAction = ActionKind.LootNearest;
                }
            }

            // 7. Interact with objective.
            if (sensed.HasObjective)
            {
                float distFactor = UtilityCurves.Inverse(sensed.ObjectiveDist / 160f);
                float objScore = UtilityCurves.Compensate(distFactor * UtilityCurves.Clamp01(0.5f + sensed.Objective.ValueScore * 0.4f), 2) * 0.70f;
                if (objScore > bestScore)
                {
                    bestScore = objScore;
                    bestAction = ActionKind.InteractObjective;
                }
            }

            // 8. Investigate bearing-only EW track when no higher action won.
            if (sensed.HasBearingTrack && bestScore < 0.35f)
            {
                bestAction = ActionKind.InvestigateBearing;
            }
            else if (!obs.Zone.HasActiveZone && !sensed.HasEnemy && !sensed.HasStructure && !sensed.HasObjective && !sensed.HasLoot && !sensed.HasBearingTrack)
            {
                bestAction = ActionKind.Hold;
            }

            return BuildIntent(bestAction, in obs, in sensed);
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
                    Vector3 safePos = sensed.HasRepair
                        ? sensed.Repair.Position
                        : (obs.Zone.HasActiveZone ? obs.Zone.SafeCenter : BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs));
                    ulong handle = sensed.HasRepair ? sensed.Repair.HandleId : 0;
                    return TacticalIntent.RetreatAndRepair(
                        safePos,
                        repairHandle: handle,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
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
                    return TacticalIntent.InteractObjective(
                        sensed.Objective.HandleId,
                        sensed.Objective.Position,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: (uint)ActionKind.InteractObjective);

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
