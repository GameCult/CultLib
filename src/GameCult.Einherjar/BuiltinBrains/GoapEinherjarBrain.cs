using System;
using System.Numerics;

namespace GameCult.Einherjar.BuiltinBrains
{
    /// <summary>
    /// Built-in deterministic GOAP brain combining <see cref="GoapPlanner"/> symbolic planning
    /// with <see cref="EinherjarSpatialTactics"/> positioning and intercept prediction.
    /// </summary>
    public sealed class GoapEinherjarBrain : IEinherjarBrain
    {
        /// <summary>Default registry ID for <see cref="GoapEinherjarBrain"/>.</summary>
        public const string DefaultId = "einherjar.goap";

        private const uint FactInsideSafeZone = 1u << 0;
        private const uint FactHealthyHull = 1u << 1;
        private const uint FactThermalReady = 1u << 2;
        private const uint FactOrdnanceSafe = 1u << 3;
        private const uint FactHasEnemy = 1u << 4;
        private const uint FactHasEnemyLos = 1u << 5;
        private const uint FactHasRepair = 1u << 6;
        private const uint FactHasLoot = 1u << 7;
        private const uint FactHasStructure = 1u << 8;
        private const uint FactHasObjective = 1u << 9;
        private const uint FactMissionComplete = 1u << 10;

        private const byte ActEscapeZone = 1;
        private const byte ActEvadeOrdnance = 2;
        private const byte ActRetreatRepair = 3;
        private const byte ActLootNearest = 4;
        private const byte ActFlankForLos = 5;
        private const byte ActEngageEnemy = 6;
        private const byte ActAttackStructure = 7;
        private const byte ActInteractObjective = 8;
        private const byte ActInvestigateBearing = 9;
        private const byte ActPatrolOrHold = 10;

        private static readonly GoapOperator[] Operators = new GoapOperator[]
        {
            new GoapOperator(
                ActEscapeZone,
                requiredTrue: 0u,
                requiredFalse: FactInsideSafeZone,
                addFacts: FactInsideSafeZone,
                removeFacts: 0u,
                cost: 0.4f),
            new GoapOperator(
                ActEvadeOrdnance,
                requiredTrue: FactInsideSafeZone,
                requiredFalse: FactOrdnanceSafe,
                addFacts: FactOrdnanceSafe,
                removeFacts: 0u,
                cost: 0.5f),
            new GoapOperator(
                ActRetreatRepair,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe,
                requiredFalse: FactHealthyHull,
                addFacts: FactHealthyHull | FactThermalReady,
                removeFacts: 0u,
                cost: 0.8f),
            new GoapOperator(
                ActLootNearest,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHasLoot,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: FactHasLoot,
                cost: 2.2f),
            new GoapOperator(
                ActFlankForLos,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHasEnemy,
                requiredFalse: FactHasEnemyLos,
                addFacts: FactHasEnemyLos,
                removeFacts: 0u,
                cost: 1.0f),
            new GoapOperator(
                ActEngageEnemy,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull | FactThermalReady | FactHasEnemy | FactHasEnemyLos,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: 0u,
                cost: 1.1f),
            new GoapOperator(
                ActAttackStructure,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull | FactThermalReady | FactHasStructure,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: 0u,
                cost: 1.4f),
            new GoapOperator(
                ActInteractObjective,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull | FactHasObjective,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: 0u,
                cost: 1.5f),
            new GoapOperator(
                ActPatrolOrHold,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: 0u,
                cost: 3.5f)
        };

        private readonly string _id;
        private readonly byte[] _plan = new byte[16];
        private int _planLength;
        private float _replanTimer;
        private uint _lastWorldState;
        private float _sideSign = 1f;
        private float _patrolAngle;
        private EinherjarRng _rng;
        private BlockedHandleMemory _blocked;

        /// <summary>Creates a <see cref="GoapEinherjarBrain"/> with the default or custom ID.</summary>
        public GoapEinherjarBrain(string id = DefaultId)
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
            _rng = EinherjarRng.FromMatch(matchSeed, actorId, salt: 0x474F4150u);
            _sideSign = _rng.NextSign();
            _patrolAngle = _rng.NextFloat(0f, 2f * MathF.PI);
            _planLength = 0;
            _replanTimer = 0f;
            _lastWorldState = 0u;
            _blocked.Reset();
            Array.Clear(_plan, 0, _plan.Length);
        }

        /// <inheritdoc />
        public TacticalIntent Decide(in EinheriObservation obs)
        {
            float dt = obs.Tick.Dt > 0f && float.IsFinite(obs.Tick.Dt) ? obs.Tick.Dt : 0f;
            bool wasBlocked = _blocked.Update(dt, in obs.LastFeedback);
            if (wasBlocked)
            {
                _sideSign = -_sideSign;
                _replanTimer = 0f;
            }
            _patrolAngle += dt * 0.35f * _sideSign;

            SensedTargets sensed = BuiltinBrainHelpers.Sense(in obs, in _blocked);

            uint worldState = BuildWorldState(in obs, in sensed);
            if (_replanTimer > 0f)
            {
                _replanTimer = MathF.Max(0f, _replanTimer - dt);
            }

            if (_replanTimer <= 0f || worldState != _lastWorldState || _planLength == 0)
            {
                _planLength = GoapPlanner.Plan(worldState, FactMissionComplete, Operators, maxHorizon: 6, _plan);
                _lastWorldState = worldState;
                _replanTimer = 0.25f;
            }

            byte action = _planLength > 0 ? _plan[0] : ActPatrolOrHold;
            if (action == ActPatrolOrHold && !sensed.HasEnemy && !sensed.HasStructure && !sensed.HasObjective && sensed.HasBearingTrack)
            {
                action = ActInvestigateBearing;
            }

            return ExecuteAction(action, in obs, in sensed);
        }

        private static uint BuildWorldState(in EinheriObservation obs, in SensedTargets sensed)
        {
            uint state = 0u;
            bool insideZone = !obs.Zone.HasActiveZone || (obs.Zone.SignedDistanceToEdge > 4f && obs.Zone.Urgency < 0.7f);
            if (insideZone) state |= FactInsideSafeZone;
            if (obs.Self.HealthRatio >= 0.32f) state |= FactHealthyHull;
            if (obs.Self.HeatOrResourceLoad < 0.85f) state |= FactThermalReady;
            if (!sensed.HasOrdnance || sensed.OrdnanceDist > 25f) state |= FactOrdnanceSafe;
            if (sensed.HasEnemy)
            {
                state |= FactHasEnemy;
                if (sensed.Enemy.HasLineOfSight) state |= FactHasEnemyLos;
            }
            if (sensed.HasRepair) state |= FactHasRepair;
            if (sensed.HasLoot) state |= FactHasLoot;
            if (sensed.HasStructure) state |= FactHasStructure;
            if (sensed.HasObjective) state |= FactHasObjective;
            return state;
        }

        private TacticalIntent ExecuteAction(byte action, in EinheriObservation obs, in SensedTargets sensed)
        {
            switch (action)
            {
                case ActEscapeZone:
                    return TacticalIntent.MoveTo(
                        BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs),
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: ActEscapeZone);

                case ActEvadeOrdnance when sensed.HasOrdnance:
                    return TacticalIntent.MoveTo(
                        BuiltinBrainHelpers.ComputeOrdnanceEvadeGoal(in obs, in sensed.Ordnance, _sideSign),
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: ActEvadeOrdnance);

                case ActRetreatRepair:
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
                        reasonCode: ActRetreatRepair);
                }

                case ActLootNearest when sensed.HasLoot:
                    return TacticalIntent.LootNearest(
                        sensed.Loot.LootCategory != EinheriLootFilter.None ? sensed.Loot.LootCategory : EinheriLootFilter.Any,
                        preferredHandle: sensed.Loot.HandleId,
                        fallbackPosition: sensed.Loot.Position,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        reasonCode: ActLootNearest);

                case ActFlankForLos when sensed.HasEnemy:
                    return BuiltinBrainHelpers.BuildCombatIntent(
                        in obs,
                        in sensed.Enemy,
                        sensed.EnemyDist,
                        _sideSign,
                        forceOrbit: true,
                        reasonCode: ActFlankForLos);

                case ActEngageEnemy when sensed.HasEnemy:
                    return BuiltinBrainHelpers.BuildCombatIntent(
                        in obs,
                        in sensed.Enemy,
                        sensed.EnemyDist,
                        _sideSign,
                        forceOrbit: false,
                        reasonCode: ActEngageEnemy);

                case ActAttackStructure when sensed.HasStructure:
                    return BuiltinBrainHelpers.BuildCombatIntent(
                        in obs,
                        in sensed.Structure,
                        sensed.StructureDist,
                        _sideSign,
                        forceOrbit: false,
                        reasonCode: ActAttackStructure);

                case ActInteractObjective when sensed.HasObjective:
                    return TacticalIntent.InteractObjective(
                        sensed.Objective.HandleId,
                        sensed.Objective.Position,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        affordanceBit: sensed.Objective.AffordanceMask,
                        reasonCode: ActInteractObjective);

                case ActInvestigateBearing when sensed.HasBearingTrack:
                {
                    Vector3 goal = EinherjarSpatialTactics.ClampGoalToZone(
                        obs.Self.Position,
                        sensed.BearingTrack.Position,
                        in obs.Zone,
                        obs.Self.Is3D);
                    return TacticalIntent.MoveTo(
                        goal,
                        speedScale: 0.9f,
                        firePolicy: EinheriFirePolicy.HoldFire,
                        targetHandle: sensed.BearingTrack.HandleId,
                        reasonCode: ActInvestigateBearing);
                }

                default:
                    if (obs.Zone.HasActiveZone || sensed.HasBearingTrack)
                    {
                        Vector3 patrol = BuiltinBrainHelpers.ComputePatrolGoal(in obs, _patrolAngle);
                        return TacticalIntent.MoveTo(patrol, speedScale: 0.75f, firePolicy: EinheriFirePolicy.HoldFire, reasonCode: ActPatrolOrHold);
                    }
                    return TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 20f, EinheriFirePolicy.HoldFire, reasonCode: ActPatrolOrHold);
            }
        }
    }
}
