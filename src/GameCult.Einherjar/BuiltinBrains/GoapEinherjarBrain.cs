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
        private const byte ActVentHeat = 11;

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
                ActVentHeat,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe,
                requiredFalse: FactThermalReady,
                addFacts: FactThermalReady,
                removeFacts: 0u,
                cost: 0.7f),
            new GoapOperator(
                ActLootNearest,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull | FactThermalReady | FactHasLoot,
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
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull | FactThermalReady | FactHasObjective,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: 0u,
                cost: 1.5f),
            new GoapOperator(
                ActPatrolOrHold,
                requiredTrue: FactInsideSafeZone | FactOrdnanceSafe | FactHealthyHull | FactThermalReady,
                requiredFalse: 0u,
                addFacts: FactMissionComplete,
                removeFacts: 0u,
                cost: 3.5f)
        };

        private readonly byte[] _plan = new byte[16];
        private int _planLength;
        private float _replanTimer;
        private uint _lastWorldState;
        private float _sideSign = 1f;
        private float _patrolAngle;
        private EinherjarRng _rng;
        private BlockedHandleMemory _blocked;
        private bool _hasUnblockSubPlan;
        private ulong _unblockBlockerHandle;
        private SmartObjectWorldEffects _unblockEffect;
        private TacticalIntent _savedObstructedIntent;
        private bool _hasLastEmittedIntent;
        private TacticalIntent _lastEmittedIntent;

        /// <summary>Creates a <see cref="GoapEinherjarBrain"/>.</summary>
        public GoapEinherjarBrain()
        {
            Reset(0, 0, 0);
        }

        /// <inheritdoc />
        public BrainKey Key => EinherjarBrains.Goap;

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
            _hasUnblockSubPlan = false;
            _unblockBlockerHandle = 0;
            _unblockEffect = SmartObjectWorldEffects.None;
            _savedObstructedIntent = default;
            _hasLastEmittedIntent = false;
            _lastEmittedIntent = default;
            Array.Clear(_plan, 0, _plan.Length);
        }

        /// <inheritdoc />
        public TacticalIntent Decide(in EinheriObservation obs)
        {
            float dt = obs.Tick.Dt > 0f && float.IsFinite(obs.Tick.Dt) ? obs.Tick.Dt : 0f;
            _blocked.TickTimers(dt);
            _patrolAngle += dt * 0.35f * _sideSign;

            bool urgentPreempt = IsZoneOrOrdnanceUrgent(in obs, in _blocked);
            if (urgentPreempt)
            {
                _hasUnblockSubPlan = false;
                _unblockBlockerHandle = 0;
                _unblockEffect = SmartObjectWorldEffects.None;
                if (obs.LastFeedback.Status == EinheriIntentStatus.InvalidHandle ||
                    obs.LastFeedback.Status == EinheriIntentStatus.Unsupported)
                {
                    _blocked.RecordFeedback(in obs.LastFeedback);
                }
            }
            else if (_hasUnblockSubPlan)
            {
                bool feedbackFailedOnBlocker =
                    (obs.LastFeedback.Status == EinheriIntentStatus.Blocked ||
                     obs.LastFeedback.Status == EinheriIntentStatus.InvalidHandle ||
                     obs.LastFeedback.Status == EinheriIntentStatus.Unsupported) &&
                    obs.LastFeedback.TargetHandle == _unblockBlockerHandle;

                if (feedbackFailedOnBlocker)
                {
                    _hasUnblockSubPlan = false;
                    float duration = obs.LastFeedback.IsTerminal || obs.LastFeedback.Status == EinheriIntentStatus.InvalidHandle
                        ? 8.0f
                        : 2.0f;
                    _blocked.RecordBlocked(_unblockBlockerHandle, duration);
                    if (_savedObstructedIntent.TargetHandle != 0 && _savedObstructedIntent.TargetHandle != _unblockBlockerHandle)
                    {
                        _blocked.RecordBlocked(_savedObstructedIntent.TargetHandle, 2.0f);
                    }
                    _sideSign = -_sideSign;
                    _replanTimer = 0f;
                }
                else
                {
                    bool blockerFound = BuiltinBrainHelpers.TryFindContact(obs.Contacts, _unblockBlockerHandle, out EinheriContact blocker);
                    if (blockerFound && blocker.IsClaimedByOther(obs.Tick.ActorId))
                    {
                        _hasUnblockSubPlan = false;
                        _blocked.RecordBlocked(_unblockBlockerHandle, 2.0f);
                        if (_savedObstructedIntent.TargetHandle != 0 && _savedObstructedIntent.TargetHandle != _unblockBlockerHandle)
                        {
                            _blocked.RecordBlocked(_savedObstructedIntent.TargetHandle, 2.0f);
                        }
                        _unblockBlockerHandle = 0;
                        _unblockEffect = SmartObjectWorldEffects.None;
                        _sideSign = -_sideSign;
                        _replanTimer = 0f;
                    }
                    else
                    {
                        bool cleared = !blockerFound ||
                            blocker.IsDisabled ||
                            obs.Ontology == null ||
                            !blocker.SmartObject.HasArchetype ||
                            blocker.SmartObject.OntologyId != obs.Ontology.OntologyId ||
                            (obs.Ontology.GetWorldEffects(blocker.SmartObject) & _unblockEffect) == 0;

                        if (cleared)
                        {
                            _hasUnblockSubPlan = false;
                            _unblockBlockerHandle = 0;
                            _unblockEffect = SmartObjectWorldEffects.None;
                            _replanTimer = 0f;
                            if (_savedObstructedIntent.Kind == TacticalIntentKind.MoveTo)
                            {
                                _lastEmittedIntent = _savedObstructedIntent;
                                _hasLastEmittedIntent = true;
                                return _savedObstructedIntent;
                            }
                        }
                        else
                        {
                            Span<AffordanceHandle> planBuf = stackalloc AffordanceHandle[16];
                            if (obs.Ontology!.TryPlanClearEffect(
                                    blocker.SmartObject,
                                    _unblockEffect,
                                    obs.Self.Capabilities,
                                    obs.Self.ActorTags,
                                    planBuf,
                                    out int planLen) &&
                                planLen > 0)
                            {
                                TacticalIntent unblockIntent = TacticalIntent.InteractObjective(
                                    blocker.HandleId,
                                    blocker.Position,
                                    desiredRange: obs.Ontology.GetInteractionRange(blocker.SmartObject),
                                    affordance: planBuf[0]);
                                _lastEmittedIntent = unblockIntent;
                                _hasLastEmittedIntent = true;
                                return unblockIntent;
                            }

                            _hasUnblockSubPlan = false;
                            _blocked.RecordBlocked(_unblockBlockerHandle, 8.0f);
                            if (_savedObstructedIntent.TargetHandle != 0 && _savedObstructedIntent.TargetHandle != _unblockBlockerHandle)
                            {
                                _blocked.RecordBlocked(_savedObstructedIntent.TargetHandle, 2.0f);
                            }
                            _unblockBlockerHandle = 0;
                            _unblockEffect = SmartObjectWorldEffects.None;
                            _sideSign = -_sideSign;
                            _replanTimer = 0f;
                        }
                    }
                }
            }
            else
            {
                bool enteredUnblock = false;
                if (obs.LastFeedback.Status == EinheriIntentStatus.Blocked &&
                    obs.LastFeedback.BlockerHandle != 0 &&
                    (obs.LastFeedback.FailureReason == EinheriFailureReason.Obstructed ||
                     obs.LastFeedback.FailureReason == EinheriFailureReason.Unreachable ||
                     obs.LastFeedback.FailureReason == EinheriFailureReason.NoLineOfSight) &&
                    !_blocked.IsSuppressed(obs.LastFeedback.BlockerHandle) &&
                    obs.Ontology != null &&
                    BuiltinBrainHelpers.TryFindContact(obs.Contacts, obs.LastFeedback.BlockerHandle, out EinheriContact blocker) &&
                    !blocker.IsDisabled &&
                    !blocker.IsClaimedByOther(obs.Tick.ActorId) &&
                    blocker.SmartObject.HasArchetype &&
                    blocker.SmartObject.OntologyId == obs.Ontology.OntologyId)
                {
                    SmartObjectWorldEffects effect = obs.LastFeedback.FailureReason == EinheriFailureReason.NoLineOfSight
                        ? SmartObjectWorldEffects.BlocksLineOfSight
                        : SmartObjectWorldEffects.BlocksNavigation;
                    Span<AffordanceHandle> planBuf = stackalloc AffordanceHandle[16];
                    if (obs.Ontology.TryPlanClearEffect(
                            blocker.SmartObject,
                            effect,
                            obs.Self.Capabilities,
                            obs.Self.ActorTags,
                            planBuf,
                            out int planLen) &&
                        planLen > 0)
                    {
                        _hasUnblockSubPlan = true;
                        _unblockBlockerHandle = blocker.HandleId;
                        _unblockEffect = effect;
                        _savedObstructedIntent = _hasLastEmittedIntent
                            ? _lastEmittedIntent
                            : SynthesizeFallbackIntent(in obs.LastFeedback, blocker.Position);
                        TacticalIntent unblockIntent = TacticalIntent.InteractObjective(
                            blocker.HandleId,
                            blocker.Position,
                            desiredRange: obs.Ontology.GetInteractionRange(blocker.SmartObject),
                            affordance: planBuf[0]);
                        _lastEmittedIntent = unblockIntent;
                        _hasLastEmittedIntent = true;
                        enteredUnblock = true;
                        return unblockIntent;
                    }
                }

                if (!enteredUnblock && _blocked.RecordFeedback(in obs.LastFeedback))
                {
                    _sideSign = -_sideSign;
                    _replanTimer = 0f;
                }
            }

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

            TacticalIntent intent = ExecuteAction(action, in obs, in sensed);
            _lastEmittedIntent = intent;
            _hasLastEmittedIntent = true;
            return intent;
        }

        private static bool IsZoneOrOrdnanceUrgent(in EinheriObservation obs, in BlockedHandleMemory blocked)
        {
            if (obs.Zone.HasActiveZone && (obs.Zone.SignedDistanceToEdge <= 4f || obs.Zone.Urgency >= 0.7f))
            {
                return true;
            }

            Vector3 selfPos = obs.Self.Position;
            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref obs.Contacts[i];
                if (c.Kind == EinheriContactKind.OrdnanceThreat &&
                    !c.IsDisabled &&
                    !blocked.IsSuppressed(c.HandleId) &&
                    Vector3.DistanceSquared(selfPos, c.Position) <= 625f)
                {
                    return true;
                }
            }
            return false;
        }

        private static TacticalIntent SynthesizeFallbackIntent(in EinheriExecutionFeedback feedback, Vector3 blockerPosition)
        {
            if (feedback.LastIntentKind == TacticalIntentKind.MoveTo)
            {
                Vector3 dir = feedback.BlockerDirection.LengthSquared() > 1e-4f
                    ? Vector3.Normalize(feedback.BlockerDirection)
                    : Vector3.UnitX;
                return TacticalIntent.MoveTo(blockerPosition + dir * 10f, targetHandle: feedback.TargetHandle);
            }
            return new TacticalIntent(feedback.LastIntentKind, targetHandle: feedback.TargetHandle);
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
                        reasonCode: ActRetreatRepair);
                }

                case ActVentHeat:
                {
                    Vector3 safePos;
                    ulong handle = 0;
                    if (sensed.HasRepair)
                    {
                        safePos = sensed.Repair.Position;
                        handle = sensed.Repair.HandleId;
                    }
                    else if (sensed.HasEnemy)
                    {
                        Vector3 away = obs.Self.Position - sensed.Enemy.Position;
                        if (!obs.Self.Is3D) away.Y = 0f;
                        Vector3 dir = away.LengthSquared() > 1e-4f ? Vector3.Normalize(away) : Vector3.UnitX;
                        safePos = EinherjarSpatialTactics.ClampGoalToZone(
                            obs.Self.Position,
                            obs.Self.Position + dir * MathF.Max(30f, obs.Self.MaxSpeed * 2f),
                            in obs.Zone,
                            obs.Self.Is3D);
                    }
                    else
                    {
                        safePos = obs.Zone.HasActiveZone
                            ? obs.Zone.SafeCenter
                            : BuiltinBrainHelpers.ComputePatrolGoal(in obs, _patrolAngle);
                    }

                    if ((obs.Self.Capabilities & EinheriCapabilities.Repair) != 0)
                    {
                        return TacticalIntent.RetreatAndRepair(
                            safePos,
                            repairHandle: handle,
                            speedScale: 1f,
                            firePolicy: EinheriFirePolicy.HoldFire,
                            reasonCode: ActVentHeat);
                    }
                    return TacticalIntent.MoveTo(
                        safePos,
                        speedScale: 1f,
                        firePolicy: EinheriFirePolicy.HoldFire,
                        targetHandle: handle,
                        reasonCode: ActVentHeat);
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
                {
                    BuiltinBrainHelpers.ResolveObjectiveAffordance(in obs, in sensed.Objective, out AffordanceHandle affordance, out float desiredRange);
                    return TacticalIntent.InteractObjective(
                        sensed.Objective.HandleId,
                        sensed.Objective.Position,
                        speedScale: 1f,
                        firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in obs.Self, opportunistic: true),
                        affordance: affordance,
                        reasonCode: ActInteractObjective,
                        desiredRange: desiredRange);
                }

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
