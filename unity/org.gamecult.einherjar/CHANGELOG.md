# Changelog

All notable changes to this package are documented in this file.

## [0.4.0] - 2027-01-01

### Breaking

- Extended `EinheriSelfState` and `TacticalIntent` constructors with trailing optional parameters (`projectilesInheritVelocity` on `EinheriSelfState`; `toleranceM`, `orbitArcRad`, `sideSign`, `altitudeHintM`, `preferCover`, and `allowSelfHeal` on `TacticalIntent`), changing their binary constructor signatures relative to `0.3.0` (source-compatible for callers using named/default arguments).

### Added

- Added `PythonicPolicyParser` for indentation-scoped Pythonic policy DSL compilation (`policy`, `rule`, `if`/`elif`/`else`, expressions, and `raw_override` convenience parameters).
- Added `EinheriSelfState.ProjectilesInheritVelocity` for velocity-inheriting projectile intercept prediction.

### Fixed

- Propagated enclosing `PolicyBranchSpec.PinnedHandle` to nested child branches when unset, rejected chained relational and equality comparisons (`a < b < c`, `a == b == c`) at compile time with `PolicyCompileError`, and validated numeric `affordance=<ulong>` handles against `SmartObjectOntology` (rejecting `OntologyId == 0` and unknown handles).
- Guarded vector normalization across `BuiltinBrainHelpers`, `GoapEinherjarBrain`, and `EinherjarPolicyBrain` against `LengthSquared()` overflow on large finite vectors; fixed `BuiltinBrainHelpers.Sense` `NaN` health handling via `UtilityCurves.Clamp01`; updated `UtilityCurves.Inverse(float.NaN)` to return `0f` and `UtilityCurves.Normalize` to compute in `double`.
- Factored `CanFire`, low hull, and high heat readiness into `UtilityEinherjarBrain` combat scoring so critical-hull, overheated, or unarmed actors prefer `RetreatAndRepair` over `EngageEnemy`.
- Required `FactHealthyHull` on `GoapEinherjarBrain` `ActLootNearest`, retreated away from nearest hostile threat (instead of `(0, 0, 0)` when no repair/zone is active), and forced `HoldFire` during high-heat retreat (`>= 0.85f` GOAP / `>= 0.90f` Behavior Tree).
- Added non-finite/`NaN` guards across `UtilityEinherjarBrain` (`Zone.Urgency` / `SignedDistanceToEdge`), `KinematicMotionModel` (`currentVelocity` / `currentForward`), `EinheriAffordance.Estimate` (`MaxWeaponRange` / `RiskCost`, plus `UsesDiscontinuousJump` enforcement on `LootNearest` and `InteractObjective`), and `BtCooldown` (`bb.Dt`).
- Keyed `SmartObjectOntology.TryPlanClearEffect` search states by `(StateBits, Depth)` so cheaper deeper detours do not block shallower valid plans within `maxDepth`.
- Clamped `PythonicPolicyParser` `raw_override` `primary_fire` and `secondary_fire` outputs to `[0, 1]`.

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
