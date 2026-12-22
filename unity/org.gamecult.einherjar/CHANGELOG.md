# Changelog

All notable changes to this package are documented in this file.

## [0.3.0] - 2026-12-22

### Added

- Added ad-hoc reactive policy / NPC & boss-fight behavior substrate in `GameCult.Einherjar.Policy`: `PolicyOp`, `PolicyOpCode`, `PolicySensorId`, `PolicyExpressionCompiler`, `PolicyExpressionVm`, `PolicySenseCache`, `PolicyEvalContext`, `EinherjarPolicySpec`, `EinherjarPolicyCompiler`, `CompiledPolicy`, and zero-allocation `EinherjarPolicyBrain`.
- Added `EinherjarBrainArchitecture.Policy` and `EinherjarBrains.Policy` (`einherjar.policy`) to `EinherjarRegistry`.
- Eliminated per-tick `KinematicMotionModel.FromSelf` allocation inside `EinherjarSpatialTactics.TrySelectBestTacticalPosition`.

## [0.2.0] - 2026-12-22

### Breaking

- Replaced `EinheriAffordanceCatalog`, `EinheriContact.AffordanceMask`, and `TacticalIntent.AffordanceBit` with SAS+ multi-valued `SmartObjectOntology`, `SmartObjectSnapshot`, and `AffordanceHandle`.
- Replaced string-keyed `EinherjarRegistry` lookups/constructors and `DefaultId` constants with typed `BrainKey`, `BrainKey<TBrain>`, `EinherjarBrains`, and `IEinherjarBrain.Key`.
- Replaced `IEinherjarBrain.Id` with `BrainKey Key`.

### Added

- Added `SmartObjectOntologyBuilder`, `SmartObjectOntology`, `SmartObjectArchetype<TVerb>`, `StateVar<TEnum>`, `StatePredicate`, `StateAssignment`, `SmartObjectSnapshot`, `AffordanceHandle`, `AffordanceHandle<TVerb>`, `SmartObjectWorldEffects`, `SmartObjectRoleDef`, and `EinheriActorTags` with zero-allocation bounded 64-node stack-allocated causal planning (`TryPlanClearEffect`).
- Added generic SAS+ causal blocker replanning to `GoapEinherjarBrain` for any obstructed intent (`Obstructed`, `Unreachable`, `NoLineOfSight`).
- Added `EinheriSelfState.Capabilities`, `EinheriSelfState.ActorTags`, `EinheriContact.WithSmartObject`, `EinheriObservation.Ontology`, and `EinheriFailureReason.PreconditionNotMet`.

## [0.1.0] - 2026-12-22

### Added

- Initial Unity UPM release of `GameCult.Einherjar` (`netstandard2.1` managed plugin): `IEinheri`, `IEinheriMotionModel`, `KinematicMotionModel`, `EinheriObservation`, `EinheriAffordanceCatalog`, `EinherjarSpatialTactics`, `EinherjarRegistry`, `EinherjarCoordinator`, `EinherjarRng`, `GoapPlanner`, `UtilityCurves`, `BehaviorTreeNodes` (`BtNode<TBlackboard>`, `BtSelector<TBlackboard>`, `BtSequence<TBlackboard>`, `BtMemSequence<TBlackboard>`, `BtCondition<TBlackboard>`, `BtCooldown<TBlackboard>`, `BtAction<TBlackboard>`), and built-in brains (`GoapEinherjarBrain`, `UtilityEinherjarBrain`, `BehaviorTreeEinherjarBrain`).
