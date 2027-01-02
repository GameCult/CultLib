# GameCult.Einherjar

Engine-agnostic tactical AI primitives for GameCult games (`netstandard2.1`, zero NuGet dependencies, zero engine references).

Einherjar defines a single narrow seam—`IEinheri`—between **tactical decision-making** (brains, planners, spatial scoring, squad coordination) and **game-specific embodiment** (physics, locomotion, navmeshes, orbital solvers, weapon ballistics).

It stands completely on its own. You do not need LLMs, video harnesses, or `GameCult.Hamr` to use it.

---

## Why bother? (The skeptical case)

Writing a 300-line FSM, behavior tree, or GOAP planner directly inside a game is fast on day one. By month three, every bespoke NPC stack hits the same four walls:

1. **Brains fused to locomotion.** Steering math, turret lead, and navmesh queries leak into planner nodes. The moment you add a second locomotion model—a hovercraft, a VTOL, a mech, or an orbital ship—you fork the whole AI.
2. **Wall-headbutting planners.** A planner emits "go here" or "shoot that", the physics layer gets wedged on a corner or loses line of sight, and the planner keeps re-emitting the same goal every tick because nothing reports *why* execution failed or *where* the blocker is.
3. **Omniscience and dogpiling.** Every bot reads global entity lists directly, so adding stealth, electronic warfare, bearing-only tracks, or "don't send four bots to the same crate" means retrofitting every brain by hand.
4. **Split affordance vocabularies.** Combat/tactical AI uses one set of hardcoded enums while narrative/storylet systems (such as Aetherlight) use another, so an actor can't cleanly reason about world interactions without glue code.

Einherjar is the minimum shared contract that eliminates those four failure modes without taking over your simulation.

### What Einherjar is *not*

- **Not a pathfinder or physics engine.** Your game keeps 100% of its terrain, navmesh, flight controller, and collision authority.
- **Not a visual node editor or framework runtime.** There is no scene graph, no reflection magic, no `MonoBehaviour` or `Godot.Node` base class, and no GC churn on the hot path (`readonly struct` observations over `ReadOnlySpan<EinheriContact>`).
- **Not a mandatory brain architecture.** Three deterministic brains ship in the box (`goap`, `utility`, `behaviortree`), or you can plug in your own `IEinherjarBrain` and keep only the seam, spatial tactics, and coordinator.

---

## Architecture at a glance

```text
  Your Game Simulation (Godot / Unity / Headless .NET)
  ┌──────────────────────────────────────────────────────────┐
  │  Physics, Navmesh / Orbital Solver, Sensors, Weapons     │
  │                          │                               │
  │              implements IEinheri (+ optional             │
  │                   IEinheriMotionModel)                   │
  └──────────────────────────┼───────────────────────────────┘
                             │  EinheriObservation (readonly structs)
                             │  EinheriAffordanceEstimate (SayCan)
                             │  TacticalIntent + EinheriExecutionFeedback
                             ▼
  GameCult.Einherjar (netstandard2.1, zero dependencies)
  ┌──────────────────────────────────────────────────────────┐
  │  IEinherjarBrain  ──► BuiltinBrains: GOAP / Utility / BT │
  │  EinherjarSpatialTactics (EQS-style candidate scoring)   │
  │  EinherjarCoordinator    (TTL claims & attack tokens)    │
  │  SmartObjectOntology     (SAS+ StateVar & causal A*)     │
  └──────────────────────────────────────────────────────────┘
```

### The five pieces of the seam

1. **`IEinheri` (Observe / EstimateAffordance / Execute)**
   - `Observe()` returns a zero-allocation `EinheriObservation`: explicit `EinheriTickContext` (`Tick`, `Dt`, `ActorId`, `TeamId`, `MatchSeed`—no hardcoded 60 Hz assumption), `EinheriSelfState`, `ReadOnlySpan<EinheriContact>`, `EinheriZonePressure`, `EinheriExecutionFeedback`, and an optional `IEinheriMotionModel`.
   - `EstimateAffordance(in TacticalIntent)` returns a SayCan-style `EinheriAffordanceEstimate` (`Confidence` in `[0, 1]` + `EinheriFailureReason`) before a brain commits. A default `EinheriAffordance.Estimate(...)` helper handles capability, reach, range, LOS, claim, and certainty checks out of the box.
   - `Execute(in TacticalIntent)` translates a high-level intent (`Hold`, `MoveTo`, `EngageTarget`, `AttackStructure`, `LootNearest`, `RetreatAndRepair`, `OrbitOrFlank`, `InteractObjective`, `RawOverride`) into your game's local controls and returns `EinheriExecutionFeedback`—including PDDLStream-style structured blocker diagnostics (`FailureReason`, `BlockerDirection`, `BlockerDistanceM`, `BlockerHandle`, `IsTerminal`) so planners pivot instead of thrashing.

2. **`IEinheriMotionModel` (Universal reachability without exposing physics)**
   - Exposes just two queries: `EstimateReach(Vector3 from, Vector3 to)` -> `EinheriReachEstimate(IsReachable, EstimatedTimeSec, RiskCost, UsesDiscontinuousJump)` and `HasLineOfSight(Vector3 from, Vector3 to)`.
   - Works identically whether your actor is a wheeled tank on a heightmap, a 3D VTOL, or an orbital ship with fuel/delta-v constraints and jump-gate discontinuities.
   - If you return `null` from `IEinheri.MotionModel`, Einherjar falls back to `KinematicMotionModel` (linear speed, acceleration, and turn-rate estimate).

3. **POMDP-ready contacts (`EinheriContact`)**
   - Contacts carry explicit sensor truth: `Flags` (`Visible`, `HasLineOfSight`, `CanEngage`, `BearingOnly`, `IsThreatening`, `IsDisabled`, `IsPriority`), `IsLiveSensed`, `PositionUncertaintyM`, `SmartObject` (`SmartObjectSnapshot`), and `ClaimedByActorId`.
   - A bearing-only EW track or stale Last Known Position naturally downgrades affordance confidence instead of letting bots pre-fire through walls.

4. **SAS+ Smart-Object Ontology (`SmartObjectOntology` & `EinheriAffordanceId`)**
   - Uses the exact canonical Aetherlight/Ghostlight grammar (`^[a-z][a-z0-9_]{0,47}$`, role grammar `^[a-z][a-z0-9_]{0,31}$` rejecting `"actor"`) paired with deterministic 32-bit FNV-1a hashes and no-echo validation.
   - `SmartObjectOntologyBuilder` packs multi-valued `StateVar<TEnum>` enums by ordinal index (`0..N-1`) into a 12-byte `SmartObjectSnapshot`, compiles `StatePredicate` / `StateAssignment` rules and `SmartObjectWorldEffects` implications, and plans minimum-cost unblock sequences via zero-allocation bounded 64-node stack-allocated A* (`TryPlanClearEffect`).
   - `GoapEinherjarBrain` automatically chains smart-object affordances to clear `BlocksNavigation` or `BlocksLineOfSight` blockers on any obstructed intent without suppressing the blocker until an unblock attempt actually fails.

5. **Tactical building blocks**
   - `EinherjarSpatialTactics`: EQS/TPS-style candidate generation and scoring around a target (range error, threat-cone avoidance, safe-zone margin, LOS, reachability time/risk, 2D or 3D).
   - `EinherjarCoordinator`: Deterministic, `simTime`-driven TTL claims (`TryClaim`, `ReleaseClaim`, `GetClaimOwner`) and bounded concurrency pools (`TryAcquireToken`) so squads don't dogpile one target or loot pod.
   - `GoapPlanner`, `UtilityCurves` (IAUS compensation + hysteresis), `BehaviorTreeNodes`, `EinherjarRng`, and `EinherjarRegistry` (`EinherjarRegistry.Default` / `EinherjarRegistry.CreateDefault()`, pre-populated with `EinherjarBrains.Goap`, `EinherjarBrains.Utility`, and `EinherjarBrains.BehaviorTree`; `EinherjarBrains.Policy` is a registered key identity that requires a `CompiledPolicy` and must be instantiated directly via `new EinherjarPolicyBrain(compiled)`).
   - `GameCult.Einherjar.Policy`: zero-allocation priority-branch reactive policy VM, `PythonicPolicyParser` (indentation-scoped Pythonic policy DSL lowered to `EinherjarPolicySpec`), and `EinherjarPolicyBrain` (`EinherjarBrains.Policy`) for boss phases, NPC scripts, and ad-hoc tactical behaviors.

---

## How to use it

### 1. Install

- **.NET / Godot (`ProjectReference` or NuGet `.nupkg`):**
  Reference `src/GameCult.Einherjar/GameCult.Einherjar.csproj` (or pack with `dotnet pack`). Targets `netstandard2.1`, `LangVersion 9.0`.
- **Unity (UPM):**
  ```text
  https://github.com/GameCult/CultLib.git?path=/unity/org.gamecult.einherjar#einherjar-unity-v0.4.0
  ```
  (Note: the `einherjar-unity-v0.4.0` release tag is published on merge.)
  Ships a single precompiled `GameCult.Einherjar.dll` with zero third-party dependencies.

### 2. Implement `IEinheri` on your actor adapter

Keep a reusable contact buffer on the adapter so `Observe()` allocates nothing per tick:

```csharp
using System;
using System.Numerics;
using GameCult.Einherjar;

public sealed class ShipEinheriAdapter : IEinheri
{
    private readonly ShipSim _sim;
    private readonly uint _shipId;
    private readonly EinheriContact[] _contacts = new EinheriContact[64];
    private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.None;

    public ShipEinheriAdapter(ShipSim sim, uint shipId, IEinheriMotionModel? motionModel = null)
    {
        _sim = sim;
        _shipId = shipId;
        MotionModel = motionModel;
    }

    public EinheriCapabilities Capabilities => EinheriCapabilities.Standard3D;
    public IEinheriMotionModel? MotionModel { get; }

    public EinheriObservation Observe()
    {
        Ship s = _sim.GetShip(_shipId);
        int count = _sim.FillSensedContacts(_shipId, _contacts);

        var tick = new EinheriTickContext(
            _sim.Tick, _sim.Dt, _sim.ElapsedSec, _shipId, s.TeamId, _sim.Seed);

        var self = new EinheriSelfState(
            s.Position, s.Velocity, s.Forward,
            s.HealthRatio, s.ShieldRatio, s.HeatLoad,
            s.MaxSpeed, s.MaxAccel, s.TurnRateRadPerSec,
            s.MaxWeaponRange, s.PreferredRange, s.ProjectileSpeed,
            is3D: true, canFire: s.WeaponsReady,
            capabilities: Capabilities);

        return new EinheriObservation(
            tick, self, _contacts.AsSpan(0, count),
            _sim.GetZonePressure(s.Position),
            _lastFeedback, MotionModel);
    }

    public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
    {
        EinheriObservation obs = Observe();
        return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
    }

    public EinheriExecutionFeedback Execute(in TacticalIntent intent)
    {
        // Translate TacticalIntent into your ship's local helm/fire controller.
        // Return EinheriExecutionFeedback.Blocked(...) with BlockerDirection / FailureReason
        // whenever geometry, range, or resources prevent execution.
        _lastFeedback = _sim.ApplyTacticalIntent(_shipId, in intent);
        return _lastFeedback;
    }
}
```

### 3. Drive it with a built-in (or custom) brain

```csharp
GoapEinherjarBrain brain = EinherjarRegistry.Default.Create(EinherjarBrains.Goap);
brain.Reset(matchSeed: sim.Seed, actorId: shipId, teamId: teamId);

// Register a custom brain on a fresh default-populated registry (wire name auto-derived as snake_case):
var registry = EinherjarRegistry.CreateDefault();
BrainKey<MyScoutBrain> scoutKey = registry.Register(() => new MyScoutBrain());
MyScoutBrain scout = registry.Create(scoutKey);

// Inside your fixed simulation tick:
EinheriObservation obs = adapter.Observe();
TacticalIntent intent = brain.Decide(in obs);
EinheriExecutionFeedback feedback = adapter.Execute(in intent);
```

### 4. Define a SAS+ `SmartObjectOntology` (optional, Aetherlight-compatible)

```csharp
enum GateLock { Unlocked, Locked }
enum GateOpen { Closed, Open }
enum GateVerb { UnlockGate, OpenGate }

var engineerTag = new EinheriActorTags(1u << 0);
var builder = new SmartObjectOntologyBuilder();

SmartObjectArchetype<GateVerb> gateArch = builder.DefineArchetype<GateVerb>(interactionRange: 4f);
StateVar<GateLock> lockVar = gateArch.AddStateVar<GateLock>();
StateVar<GateOpen> openVar = gateArch.AddStateVar<GateOpen>();

gateArch.When(openVar.Is(GateOpen.Closed), SmartObjectWorldEffects.BlocksNavigation);

AffordanceHandle<GateVerb> unlockGate = gateArch.AddAffordance(
    GateVerb.UnlockGate,
    when: lockVar.Is(GateLock.Locked),
    then: lockVar.Set(GateLock.Unlocked),
    requiredActorTags: engineerTag);

AffordanceHandle<GateVerb> openGate = gateArch.AddAffordance(
    GateVerb.OpenGate,
    when: lockVar.Is(GateLock.Unlocked) & openVar.Is(GateOpen.Closed),
    then: openVar.Set(GateOpen.Open));

SmartObjectOntology ontology = builder.Build();
SmartObjectSnapshot gateSnap = gateArch.Snapshot(lockVar.Set(GateLock.Locked) | openVar.Set(GateOpen.Closed));

// Attach gateSnap to an EinheriContact via WithSmartObject(gateSnap) and pass ontology in EinheriObservation.
// Explicit interaction intents carry typed AffordanceHandle values:
var intent = TacticalIntent.InteractObjective(
    objectiveHandle: gateHandle,
    objectivePosition: gatePos,
    affordance: unlockGate,
    desiredRange: ontology.GetInteractionRange(gateSnap));
```

### 5. Author reactive NPC / boss behaviors with `GameCult.Einherjar.Policy`

`EinherjarPolicySpec` compiles priority-ordered branches, topologically sorted `vars`, Schmitt-trigger `hysteresis`, `min_dwell_s` / exit-based `cooldown_s`, `pinned_target` bindings, and typed `AffordanceHandle` actions into fixed 8-byte bytecode evaluated with zero heap allocations per tick:

```csharp
using GameCult.Einherjar.Policy;

var spec = new EinherjarPolicySpec
{
    Name = "boss_escort",
    Vars = new[]
    {
        new PolicyVarSpec { Name = "danger", Expr = "threats_within(60) + (1 - self.health)" }
    },
    Branches = new[]
    {
        new PolicyBranchSpec
        {
            Name = "shield_recover",
            Hysteresis = new PolicyHysteresisSpec { Expr = "self.shield", Enter = 0.25f, Exit = 0.75f },
            MinDwellSec = 1.0f,
            Action = PolicyActionSpec.RetreatAndRepair(new Vector3(0f, 0f, 0f))
        },
        new PolicyBranchSpec
        {
            Name = "focus_target",
            PinnedHandle = bossHandle,
            When = "pinned_target.exists && danger > 0.2",
            Action = PolicyActionSpec.OrbitOrFlank(PolicyTargetBinding.PinnedTarget, desiredRange: 45f)
        },
        new PolicyBranchSpec
        {
            Name = "fallback_patrol",
            Action = PolicyActionSpec.MoveTo(new Vector3(0f, 0f, 120f))
        }
    }
};

if (EinherjarPolicyCompiler.TryCompile(spec, out CompiledPolicy compiled, out PolicyCompileError err))
{
    var policyBrain = new EinherjarPolicyBrain(compiled);
    policyBrain.Reset(sim.Seed, actorId, teamId);
    TacticalIntent intent = policyBrain.Decide(in obs);
}

// Or author policies in the indentation-scoped Pythonic DSL via PythonicPolicyParser:
const string policySource = """
    policy "boss_escort":
        danger = threats_within(60) + (1 - self.health)
        if self.health < 0.25:
            retreat_and_repair((0, 0, 0))
        elif danger > 0.2:
            orbit_or_flank(nearest_hostile, desired_range=45)
        else:
            move_to((0, 0, 120))
    """;
if (PythonicPolicyParser.TryCompile(policySource, out CompiledPolicy pyCompiled, out PolicyCompileError pyErr, ontology))
{
    var pyBrain = new EinherjarPolicyBrain(pyCompiled);
}
```

---

## Tradeoffs and limits (what you give up)

- **64-affordance ceiling and 32-bit state word per ontology/archetype.** `SmartObjectOntology` caps global affordances at 64 per ontology and packs each archetype's `StateVar<TEnum>` ordinals into 32 bits (`SmartObjectSnapshot` is 12 bytes) for zero-allocation hot loops. Partition ontologies by domain if a game exceeds 64 verbs.
- **Coarse intent vocabulary.** `TacticalIntentKind` intentionally has nine verbs (`Hold`, `MoveTo`, `EngageTarget`, `AttackStructure`, `LootNearest`, `RetreatAndRepair`, `OrbitOrFlank`, `InteractObjective`, `RawOverride`). Game-specific interactions go through `InteractObjective` + `AffordanceHandle` (or custom `IEinherjarBrain`s); Einherjar will not grow game-specific verbs.
- **You still write the local controller.** Einherjar decides *what* to do and *where* to position; your adapter still turns `MoveTo(pos)` or `OrbitOrFlank(...)` into steering/thrust/aiming for your physics engine. That is the boundary that keeps it reusable across games.

---

## Relationship to other GameCult libraries

Einherjar is one composable piece of the GameCult stack:

- **Einherjar** — actor sensing, affordance gating, and tactical brains (`IEinheri`).
- **Aetherlight** — narrative/storylet simulation sharing the same canonical snake_case affordance grammar.
- **[GameCult.Hamr](../GameCult.Hamr/README.md)** — optional pause-step-record-act harness that lets multimodal AI agents play and audit any game implementing `IEinheri`.
