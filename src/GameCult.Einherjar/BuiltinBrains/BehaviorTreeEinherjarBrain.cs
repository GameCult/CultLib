using System;
using System.Numerics;

namespace GameCult.Einherjar.BuiltinBrains
{
    /// <summary>
    /// Built-in deterministic Behavior Tree brain built on <see cref="BtNode{TBlackboard}"/>
    /// and <see cref="EinherjarSpatialTactics"/>.
    /// </summary>
    public sealed class BehaviorTreeEinherjarBrain : IEinherjarBrain
    {
        private sealed class Blackboard : IBtBlackboard
        {
            public float Dt { get; set; }
            public EinheriSelfState Self;
            public EinheriZonePressure Zone;
            public SensedTargets Sensed;
            public IEinheriMotionModel? Motion;
            public SmartObjectOntology? Ontology;
            public float SideSign = 1f;
            public float PatrolAngle;
            public TacticalIntent Result;

            public EinheriObservation AsObservation(in EinheriTickContext tick, in EinheriExecutionFeedback feedback)
            {
                return new EinheriObservation(tick, Self, ReadOnlySpan<EinheriContact>.Empty, Zone, feedback, Motion, Ontology);
            }
        }

        private readonly Blackboard _bb = new Blackboard();
        private readonly BtNode<Blackboard> _root;
        private EinherjarRng _rng;
        private BlockedHandleMemory _blocked;
        private EinheriTickContext _currentTick;
        private EinheriExecutionFeedback _currentFeedback;

        /// <summary>Creates a <see cref="BehaviorTreeEinherjarBrain"/>.</summary>
        public BehaviorTreeEinherjarBrain()
        {
            _root = BuildTree();
            Reset(0, 0, 0);
        }

        /// <inheritdoc />
        public BrainKey Key => EinherjarBrains.BehaviorTree;

        /// <inheritdoc />
        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            _rng = EinherjarRng.FromMatch(matchSeed, actorId, salt: 0x42545245u);
            _bb.SideSign = _rng.NextSign();
            _bb.PatrolAngle = _rng.NextFloat(0f, 2f * MathF.PI);
            _bb.Dt = 0f;
            _blocked.Reset();
            _root.Reset();
        }

        /// <inheritdoc />
        public TacticalIntent Decide(in EinheriObservation obs)
        {
            float dt = obs.Tick.Dt > 0f && float.IsFinite(obs.Tick.Dt) ? obs.Tick.Dt : 0f;
            if (_blocked.Update(dt, in obs.LastFeedback))
            {
                _bb.SideSign = -_bb.SideSign;
            }

            _bb.Dt = dt;
            _bb.PatrolAngle += dt * 0.25f * _bb.SideSign;
            _bb.Self = obs.Self;
            _bb.Zone = obs.Zone;
            _bb.Motion = obs.Motion;
            _bb.Ontology = obs.Ontology;
            _bb.Sensed = BuiltinBrainHelpers.Sense(in obs, in _blocked);
            _bb.Result = TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 20f, EinheriFirePolicy.HoldFire);
            _currentTick = obs.Tick;
            _currentFeedback = obs.LastFeedback;

            _root.Tick(_bb);
            return _bb.Result;
        }

        private BtNode<Blackboard> BuildTree()
        {
            return new BtSelector<Blackboard>(
                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Zone.HasActiveZone && (bb.Zone.SignedDistanceToEdge <= 2f || bb.Zone.Urgency >= 0.7f)),
                    new BtAction<Blackboard>(bb =>
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        bb.Result = TacticalIntent.MoveTo(
                            BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs),
                            speedScale: 1f,
                            firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in bb.Self, opportunistic: true),
                            reasonCode: 101);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Sensed.HasOrdnance && bb.Sensed.OrdnanceDist < 22f),
                    new BtAction<Blackboard>(bb =>
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        bb.Result = TacticalIntent.MoveTo(
                            BuiltinBrainHelpers.ComputeOrdnanceEvadeGoal(in obs, in bb.Sensed.Ordnance, bb.SideSign),
                            speedScale: 1f,
                            firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in bb.Self, opportunistic: true),
                            reasonCode: 102);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb =>
                        !float.IsFinite(bb.Self.HealthRatio) ||
                        bb.Self.HealthRatio < 0.32f ||
                        !float.IsFinite(bb.Self.HeatOrResourceLoad) ||
                        bb.Self.HeatOrResourceLoad >= 0.90f),
                    new BtAction<Blackboard>(bb =>
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        Vector3 safePos = BuiltinBrainHelpers.ComputeRetreatGoal(in obs, in bb.Sensed, bb.PatrolAngle);
                        ulong handle = bb.Sensed.HasRepair ? bb.Sensed.Repair.HandleId : 0;
                        EinheriFirePolicy firePolicy = !float.IsFinite(bb.Self.HeatOrResourceLoad) || bb.Self.HeatOrResourceLoad >= 0.90f
                            ? EinheriFirePolicy.HoldFire
                            : BuiltinBrainHelpers.SelectFirePolicy(in bb.Self, opportunistic: true);
                        bb.Result = TacticalIntent.RetreatAndRepair(
                            safePos,
                            repairHandle: handle,
                            speedScale: 1f,
                            firePolicy: firePolicy,
                            reasonCode: 103);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Sensed.HasEnemy),
                    new BtAction<Blackboard>(bb =>
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        bool forceOrbit = !bb.Sensed.Enemy.HasLineOfSight;
                        bb.Result = BuiltinBrainHelpers.BuildCombatIntent(
                            in obs,
                            in bb.Sensed.Enemy,
                            bb.Sensed.EnemyDist,
                            bb.SideSign,
                            forceOrbit,
                            reasonCode: 104);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Sensed.HasStructure),
                    new BtAction<Blackboard>(bb =>
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        bb.Result = BuiltinBrainHelpers.BuildCombatIntent(
                            in obs,
                            in bb.Sensed.Structure,
                            bb.Sensed.StructureDist,
                            bb.SideSign,
                            forceOrbit: false,
                            reasonCode: 105);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Sensed.HasLoot),
                    new BtAction<Blackboard>(bb =>
                    {
                        bb.Result = TacticalIntent.LootNearest(
                            bb.Sensed.Loot.LootCategory != EinheriLootFilter.None ? bb.Sensed.Loot.LootCategory : EinheriLootFilter.Any,
                            preferredHandle: bb.Sensed.Loot.HandleId,
                            fallbackPosition: bb.Sensed.Loot.Position,
                            speedScale: 1f,
                            firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in bb.Self, opportunistic: true),
                            reasonCode: 106);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Sensed.HasObjective),
                    new BtAction<Blackboard>(bb =>
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        BuiltinBrainHelpers.ResolveObjectiveAffordance(in obs, in bb.Sensed.Objective, out AffordanceHandle affordance, out float desiredRange);
                        bb.Result = TacticalIntent.InteractObjective(
                            bb.Sensed.Objective.HandleId,
                            bb.Sensed.Objective.Position,
                            speedScale: 1f,
                            firePolicy: BuiltinBrainHelpers.SelectFirePolicy(in bb.Self, opportunistic: true),
                            affordance: affordance,
                            reasonCode: 107,
                            desiredRange: desiredRange);
                        return BtStatus.Success;
                    })),

                new BtSequence<Blackboard>(
                    new BtCondition<Blackboard>(bb => bb.Sensed.HasBearingTrack),
                    new BtAction<Blackboard>(bb =>
                    {
                        Vector3 goal = EinherjarSpatialTactics.ClampGoalToZone(
                            bb.Self.Position,
                            bb.Sensed.BearingTrack.Position,
                            in bb.Zone,
                            bb.Self.Is3D);
                        bb.Result = TacticalIntent.MoveTo(
                            goal,
                            speedScale: 0.9f,
                            firePolicy: EinheriFirePolicy.HoldFire,
                            targetHandle: bb.Sensed.BearingTrack.HandleId,
                            reasonCode: 108);
                        return BtStatus.Success;
                    })),

                new BtAction<Blackboard>(bb =>
                {
                    if (bb.Zone.HasActiveZone)
                    {
                        var obs = bb.AsObservation(in _currentTick, in _currentFeedback);
                        bb.Result = TacticalIntent.MoveTo(
                            BuiltinBrainHelpers.ComputePatrolGoal(in obs, bb.PatrolAngle),
                            speedScale: 0.75f,
                            firePolicy: EinheriFirePolicy.HoldFire,
                            reasonCode: 109);
                    }
                    else
                    {
                        bb.Result = TacticalIntent.Hold(bb.Self.Position + bb.Self.Forward * 20f, EinheriFirePolicy.HoldFire, reasonCode: 110);
                    }
                    return BtStatus.Success;
                }));
        }
    }
}
