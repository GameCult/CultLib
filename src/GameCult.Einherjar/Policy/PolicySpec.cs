using System;
using System.Collections.Generic;
using System.Numerics;

namespace GameCult.Einherjar.Policy
{
    /// <summary>
    /// Built-in target slot bound by a <see cref="PolicyActionSpec"/>.
    /// </summary>
    public enum PolicyTargetSlot : byte
    {
        /// <summary>No target contact binding (<c>handle == 0</c>).</summary>
        None = 0,

        /// <summary>Highest-scoring live engageable hostile combatant.</summary>
        BestHostile = 1,

        /// <summary>Nearest non-disabled hostile combatant.</summary>
        NearestHostile = 2,

        /// <summary>Nearest non-disabled structure contact.</summary>
        NearestStructure = 3,

        /// <summary>Nearest reachable loot drop.</summary>
        NearestLoot = 4,

        /// <summary>Nearest reachable repair pickup.</summary>
        NearestRepair = 5,

        /// <summary>Nearest reachable objective.</summary>
        NearestObjective = 6,

        /// <summary>Nearest ordnance threat.</summary>
        NearestOrdnance = 7,

        /// <summary>Nearest allied combatant.</summary>
        NearestAlly = 8,

        /// <summary>The enclosing branch's <see cref="PolicyBranchSpec.PinnedHandle"/>.</summary>
        PinnedTarget = 9,

        /// <summary>An explicit contact handle specified directly on the binding.</summary>
        ExplicitHandle = 10
    }

    /// <summary>
    /// Target contact binding specifying either a semantic sense slot, <c>pinned_target</c>,
    /// or an explicit <see cref="ExplicitHandle"/>.
    /// </summary>
    public readonly struct PolicyTargetBinding : IEquatable<PolicyTargetBinding>
    {
        /// <summary>Target contact slot.</summary>
        public readonly PolicyTargetSlot Slot;

        /// <summary>Explicit contact handle used when <see cref="Slot"/> is <see cref="PolicyTargetSlot.ExplicitHandle"/>.</summary>
        public readonly ulong ExplicitHandle;

        /// <summary>True when a target slot or handle is configured.</summary>
        public bool IsConfigured => Slot != PolicyTargetSlot.None;

        /// <summary>Initializes a <see cref="PolicyTargetBinding"/>.</summary>
        public PolicyTargetBinding(PolicyTargetSlot slot, ulong explicitHandle = 0UL)
        {
            Slot = slot;
            ExplicitHandle = slot == PolicyTargetSlot.ExplicitHandle ? explicitHandle : 0UL;
        }

        /// <summary>No target binding.</summary>
        public static PolicyTargetBinding None => default;

        /// <summary>Bind to <c>best_hostile</c>.</summary>
        public static PolicyTargetBinding BestHostile => new PolicyTargetBinding(PolicyTargetSlot.BestHostile);

        /// <summary>Bind to <c>nearest_hostile</c>.</summary>
        public static PolicyTargetBinding NearestHostile => new PolicyTargetBinding(PolicyTargetSlot.NearestHostile);

        /// <summary>Bind to <c>nearest_structure</c>.</summary>
        public static PolicyTargetBinding NearestStructure => new PolicyTargetBinding(PolicyTargetSlot.NearestStructure);

        /// <summary>Bind to <c>nearest_loot</c>.</summary>
        public static PolicyTargetBinding NearestLoot => new PolicyTargetBinding(PolicyTargetSlot.NearestLoot);

        /// <summary>Bind to <c>nearest_repair</c>.</summary>
        public static PolicyTargetBinding NearestRepair => new PolicyTargetBinding(PolicyTargetSlot.NearestRepair);

        /// <summary>Bind to <c>nearest_objective</c>.</summary>
        public static PolicyTargetBinding NearestObjective => new PolicyTargetBinding(PolicyTargetSlot.NearestObjective);

        /// <summary>Bind to <c>nearest_ordnance</c>.</summary>
        public static PolicyTargetBinding NearestOrdnance => new PolicyTargetBinding(PolicyTargetSlot.NearestOrdnance);

        /// <summary>Bind to <c>nearest_ally</c>.</summary>
        public static PolicyTargetBinding NearestAlly => new PolicyTargetBinding(PolicyTargetSlot.NearestAlly);

        /// <summary>Bind to the enclosing branch's <c>pinned_target</c>.</summary>
        public static PolicyTargetBinding PinnedTarget => new PolicyTargetBinding(PolicyTargetSlot.PinnedTarget);

        /// <summary>Bind to a specific entity handle.</summary>
        public static PolicyTargetBinding Handle(ulong handleId) =>
            handleId == 0UL
                ? None
                : new PolicyTargetBinding(PolicyTargetSlot.ExplicitHandle, handleId);

        /// <inheritdoc />
        public bool Equals(PolicyTargetBinding other)
            => Slot == other.Slot && ExplicitHandle == other.ExplicitHandle;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is PolicyTargetBinding other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Slot, ExplicitHandle);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(PolicyTargetBinding left, PolicyTargetBinding right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(PolicyTargetBinding left, PolicyTargetBinding right) => !left.Equals(right);
    }

    /// <summary>
    /// Leaf action specification emitted by an active <see cref="PolicyBranchSpec"/>.
    /// Uses typed <see cref="AffordanceHandle"/> values rather than wire strings.
    /// </summary>
    public sealed class PolicyActionSpec
    {
        /// <summary>Tactical intent kind to emit.</summary>
        public TacticalIntentKind Kind { get; set; } = TacticalIntentKind.Hold;

        /// <summary>Target contact binding.</summary>
        public PolicyTargetBinding Target { get; set; } = PolicyTargetBinding.None;

        /// <summary>Explicit or fallback primary world-space position.</summary>
        public Vector3 Position { get; set; }

        /// <summary>True when <see cref="Position"/> was explicitly provided (notably for <see cref="TacticalIntentKind.LootNearest"/> fallback).</summary>
        public bool HasPosition { get; set; }

        /// <summary>Optional secondary world-space position.</summary>
        public Vector3 SecondaryPosition { get; set; }

        /// <summary>True when <see cref="SecondaryPosition"/> was explicitly provided.</summary>
        public bool HasSecondaryPosition { get; set; }

        /// <summary>Explicit standoff or orbit range in world units (0 = auto from actor preferred range / ontology).</summary>
        public float DesiredRange { get; set; }

        /// <summary>Optional range multiplier applied to <see cref="EinheriSelfState.PreferredRange"/> when <see cref="DesiredRange"/> is 0.</summary>
        public float RangeRatio { get; set; }

        /// <summary>Normalized movement speed multiplier in <c>[0, 1]</c>.</summary>
        public float SpeedScale { get; set; } = 1f;

        /// <summary>Optional explicit orbit/flank side sign (<c>+1</c> or <c>-1</c>; 0 uses deterministic brain RNG).</summary>
        public float SideSign { get; set; }

        /// <summary>Weapon fire discipline (null selects kind-appropriate default).</summary>
        public EinheriFirePolicy? FirePolicy { get; set; }

        /// <summary>Loot category filter (null selects kind-appropriate default).</summary>
        public EinheriLootFilter? LootFilter { get; set; }

        /// <summary>Typed smart-object affordance handle for <see cref="TacticalIntentKind.InteractObjective"/>.</summary>
        public AffordanceHandle Affordance { get; set; }

        /// <summary>Direct raw actuator inputs when <see cref="Kind"/> is <see cref="TacticalIntentKind.RawOverride"/>.</summary>
        public EinheriRawInput RawInput { get; set; }

        /// <summary>Optional diagnostic reason code.</summary>
        public uint ReasonCode { get; set; }

        /// <summary>Creates a <see cref="TacticalIntentKind.Hold"/> action.</summary>
        public static PolicyActionSpec Hold(
            Vector3? lookAt = null,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.HoldFire,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.Hold,
                Position = lookAt ?? Vector3.Zero,
                HasPosition = lookAt.HasValue,
                SpeedScale = 0f,
                FirePolicy = firePolicy,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.MoveTo"/> action.</summary>
        public static PolicyActionSpec MoveTo(
            Vector3 destination,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.HoldFire,
            PolicyTargetBinding target = default,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.MoveTo,
                Target = target,
                Position = destination,
                HasPosition = true,
                SpeedScale = speedScale,
                FirePolicy = firePolicy,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.EngageTarget"/> action.</summary>
        public static PolicyActionSpec EngageTarget(
            PolicyTargetBinding target,
            float desiredRange = 0f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.FireWhenAligned,
            float speedScale = 1f,
            float sideSign = 0f,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.EngageTarget,
                Target = target,
                DesiredRange = desiredRange,
                SpeedScale = speedScale,
                SideSign = sideSign,
                FirePolicy = firePolicy,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.AttackStructure"/> action.</summary>
        public static PolicyActionSpec AttackStructure(
            PolicyTargetBinding target,
            float desiredRange = 0f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.FireWhenAligned,
            float speedScale = 1f,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.AttackStructure,
                Target = target,
                DesiredRange = desiredRange,
                SpeedScale = speedScale,
                FirePolicy = firePolicy,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.LootNearest"/> action.</summary>
        public static PolicyActionSpec LootNearest(
            EinheriLootFilter filter = EinheriLootFilter.Any,
            PolicyTargetBinding target = default,
            Vector3? fallbackPosition = null,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.Opportunistic,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.LootNearest,
                Target = target.IsConfigured ? target : PolicyTargetBinding.NearestLoot,
                Position = fallbackPosition ?? Vector3.Zero,
                HasPosition = fallbackPosition.HasValue,
                SpeedScale = speedScale,
                FirePolicy = firePolicy,
                LootFilter = filter,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.RetreatAndRepair"/> action.</summary>
        public static PolicyActionSpec RetreatAndRepair(
            Vector3? safePosition = null,
            PolicyTargetBinding target = default,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.Opportunistic,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.RetreatAndRepair,
                Target = target.IsConfigured ? target : PolicyTargetBinding.NearestRepair,
                Position = safePosition ?? Vector3.Zero,
                HasPosition = safePosition.HasValue,
                SpeedScale = speedScale,
                FirePolicy = firePolicy,
                LootFilter = EinheriLootFilter.Repair,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.OrbitOrFlank"/> action.</summary>
        public static PolicyActionSpec OrbitOrFlank(
            PolicyTargetBinding target,
            float desiredRange = 0f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.FireWhenAligned,
            float speedScale = 1f,
            float sideSign = 0f,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.OrbitOrFlank,
                Target = target,
                DesiredRange = desiredRange,
                SpeedScale = speedScale,
                SideSign = sideSign,
                FirePolicy = firePolicy,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.InteractObjective"/> action with a typed <see cref="AffordanceHandle"/>.</summary>
        public static PolicyActionSpec InteractObjective(
            PolicyTargetBinding target,
            AffordanceHandle affordance = default,
            float desiredRange = 0f,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.Opportunistic,
            Vector3? fallbackPosition = null,
            uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.InteractObjective,
                Target = target,
                Affordance = affordance,
                DesiredRange = desiredRange,
                SpeedScale = speedScale,
                FirePolicy = firePolicy,
                Position = fallbackPosition ?? Vector3.Zero,
                HasPosition = fallbackPosition.HasValue,
                ReasonCode = reasonCode
            };
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.RawOverride"/> action.</summary>
        public static PolicyActionSpec RawOverride(in EinheriRawInput rawInput, uint reasonCode = 0)
        {
            return new PolicyActionSpec
            {
                Kind = TacticalIntentKind.RawOverride,
                RawInput = rawInput,
                SpeedScale = 1f,
                FirePolicy = EinheriFirePolicy.HoldFire,
                ReasonCode = reasonCode
            };
        }
    }

    /// <summary>
    /// Schmitt-trigger hysteresis specification supporting both rising (<c>Enter &gt; Exit</c>)
    /// and falling (<c>Enter &lt; Exit</c>) activation bands.
    /// </summary>
    public sealed class PolicyHysteresisSpec
    {
        /// <summary>Scalar expression evaluated for Schmitt-trigger threshold comparison.</summary>
        public string Expr { get; set; } = string.Empty;

        /// <summary>Threshold at which the branch enters (activates).</summary>
        public float Enter { get; set; }

        /// <summary>Threshold at which an active branch exits (deactivates); must differ from <see cref="Enter"/>.</summary>
        public float Exit { get; set; }
    }

    /// <summary>
    /// Named scalar/boolean variable computed once per tick before evaluating policy branches.
    /// </summary>
    public sealed class PolicyVarSpec
    {
        /// <summary>Unique identifier name (cannot shadow built-in keywords, functions, or sensor namespaces).</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Policy expression computing the variable's value.</summary>
        public string Expr { get; set; } = string.Empty;
    }

    /// <summary>
    /// Priority-ordered reactive policy branch containing strictly either a leaf <see cref="Action"/>
    /// or nested child <see cref="Branches"/>.
    /// </summary>
    public sealed class PolicyBranchSpec
    {
        /// <summary>Unique branch name within the policy (referenceable via <c>in_branch('name')</c>).</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Optional activation predicate expression (null means unconditionally eligible).</summary>
        public string? When { get; set; }

        /// <summary>Optional Schmitt-trigger hysteresis gate.</summary>
        public PolicyHysteresisSpec? Hysteresis { get; set; }

        /// <summary>Minimum active dwell time in seconds before non-preempted condition exit.</summary>
        public float MinDwellSec { get; set; }

        /// <summary>Re-activation cooldown in seconds started on branch exit/halt.</summary>
        public float CooldownSec { get; set; }

        /// <summary>When true, edge-triggered activation (<c>!wasActive &amp;&amp; isActive</c>) interrupts a Hamr window.</summary>
        public bool Interrupt { get; set; }

        /// <summary>Optional entity handle bound to <c>pinned_target.*</c> inside this branch.</summary>
        public ulong PinnedHandle { get; set; }

        /// <summary>Leaf action emitted when this branch is selected (mutually exclusive with <see cref="Branches"/>).</summary>
        public PolicyActionSpec? Action { get; set; }

        /// <summary>Nested child branches evaluated in priority order (mutually exclusive with <see cref="Action"/>).</summary>
        public IReadOnlyList<PolicyBranchSpec>? Branches { get; set; }
    }

    /// <summary>
    /// Authoring specification for a reactive priority-branch <see cref="EinherjarPolicyBrain"/>.
    /// </summary>
    public sealed class EinherjarPolicySpec
    {
        /// <summary>Optional policy label for telemetry and diagnostics.</summary>
        public string? Name { get; set; }

        /// <summary>Optional computed variables (topologically sorted at compile time, max 16).</summary>
        public IReadOnlyList<PolicyVarSpec>? Vars { get; set; }

        /// <summary>Top-level priority-ordered policy branches (max 16 total across depth &lt;= 4).</summary>
        public IReadOnlyList<PolicyBranchSpec> Branches { get; set; } = Array.Empty<PolicyBranchSpec>();

        /// <summary>
        /// When false (default), an <see cref="PolicyBranchSpec.Interrupt"/> branch activating on tick 1
        /// does not trigger a Hamr interrupt, preventing immediate re-submit loops.
        /// </summary>
        public bool InterruptOnInitialTick { get; set; }
    }

    /// <summary>
    /// Compiled variable entry stored in topological evaluation order.
    /// </summary>
    public readonly struct CompiledPolicyVar
    {
        /// <summary>Declared variable name.</summary>
        public readonly string Name;

        /// <summary>Compiled bytecode computing this variable's value.</summary>
        public readonly CompiledExpression Expr;

        internal CompiledPolicyVar(string name, in CompiledExpression expr)
        {
            Name = name;
            Expr = expr;
        }
    }

    /// <summary>
    /// Compiled Schmitt-trigger hysteresis gate.
    /// </summary>
    public readonly struct CompiledHysteresis
    {
        /// <summary>Compiled threshold expression.</summary>
        public readonly CompiledExpression Expr;

        /// <summary>Activation threshold.</summary>
        public readonly float Enter;

        /// <summary>Deactivation threshold.</summary>
        public readonly float Exit;

        /// <summary>True when rising (<c>Enter &gt; Exit</c>); false when falling (<c>Enter &lt; Exit</c>).</summary>
        public readonly bool IsRising;

        internal CompiledHysteresis(in CompiledExpression expr, float enter, float exit)
        {
            Expr = expr;
            Enter = enter;
            Exit = exit;
            IsRising = enter > exit;
        }
    }

    /// <summary>
    /// Compiled policy action payload with resolved defaults.
    /// </summary>
    public readonly struct CompiledPolicyAction
    {
        /// <summary>Tactical intent kind.</summary>
        public readonly TacticalIntentKind Kind;

        /// <summary>Target contact binding.</summary>
        public readonly PolicyTargetBinding Target;

        /// <summary>Primary/fallback position.</summary>
        public readonly Vector3 Position;

        /// <summary>True when <see cref="Position"/> was explicitly provided.</summary>
        public readonly bool HasPosition;

        /// <summary>Secondary position.</summary>
        public readonly Vector3 SecondaryPosition;

        /// <summary>True when <see cref="SecondaryPosition"/> was explicitly provided.</summary>
        public readonly bool HasSecondaryPosition;

        /// <summary>Explicit desired standoff/orbit range.</summary>
        public readonly float DesiredRange;

        /// <summary>Optional range multiplier relative to self preferred range.</summary>
        public readonly float RangeRatio;

        /// <summary>Clamped movement speed multiplier.</summary>
        public readonly float SpeedScale;

        /// <summary>Explicit side sign (<c>+1</c>, <c>-1</c>, or 0 for RNG).</summary>
        public readonly float SideSign;

        /// <summary>Weapon fire discipline.</summary>
        public readonly EinheriFirePolicy FirePolicy;

        /// <summary>Loot category filter.</summary>
        public readonly EinheriLootFilter LootFilter;

        /// <summary>Typed smart-object affordance handle.</summary>
        public readonly AffordanceHandle Affordance;

        /// <summary>Direct raw control inputs.</summary>
        public readonly EinheriRawInput RawInput;

        /// <summary>Optional diagnostic reason code.</summary>
        public readonly uint ReasonCode;

        internal CompiledPolicyAction(PolicyActionSpec spec)
        {
            Kind = spec.Kind;
            Target = spec.Target;
            Position = spec.Position;
            HasPosition = spec.HasPosition;
            SecondaryPosition = spec.SecondaryPosition;
            HasSecondaryPosition = spec.HasSecondaryPosition;
            DesiredRange = float.IsFinite(spec.DesiredRange) ? MathF.Max(0f, spec.DesiredRange) : 0f;
            RangeRatio = float.IsFinite(spec.RangeRatio) ? MathF.Max(0f, spec.RangeRatio) : 0f;
            SpeedScale = float.IsFinite(spec.SpeedScale)
                ? UtilityCurves.Clamp01(spec.SpeedScale)
                : (spec.Kind == TacticalIntentKind.Hold ? 0f : 1f);
            SideSign = float.IsFinite(spec.SideSign) ? spec.SideSign : 0f;
            FirePolicy = spec.FirePolicy ?? DefaultFirePolicy(spec.Kind);
            LootFilter = spec.LootFilter ?? DefaultLootFilter(spec.Kind);
            Affordance = spec.Affordance;
            RawInput = spec.RawInput;
            ReasonCode = spec.ReasonCode;
        }

        private static EinheriFirePolicy DefaultFirePolicy(TacticalIntentKind kind)
        {
            switch (kind)
            {
                case TacticalIntentKind.EngageTarget:
                case TacticalIntentKind.AttackStructure:
                case TacticalIntentKind.OrbitOrFlank:
                    return EinheriFirePolicy.FireWhenAligned;
                case TacticalIntentKind.LootNearest:
                case TacticalIntentKind.RetreatAndRepair:
                case TacticalIntentKind.InteractObjective:
                    return EinheriFirePolicy.Opportunistic;
                default:
                    return EinheriFirePolicy.HoldFire;
            }
        }

        private static EinheriLootFilter DefaultLootFilter(TacticalIntentKind kind)
        {
            switch (kind)
            {
                case TacticalIntentKind.LootNearest:
                    return EinheriLootFilter.Any;
                case TacticalIntentKind.RetreatAndRepair:
                    return EinheriLootFilter.Repair;
                default:
                    return EinheriLootFilter.None;
            }
        }
    }

    /// <summary>
    /// Compiled branch entry within a <see cref="CompiledPolicy"/>.
    /// </summary>
    public sealed class CompiledPolicyBranch
    {
        /// <summary>0-based pre-order branch index (<c>0..BranchCount-1</c>).</summary>
        public byte Index { get; }

        /// <summary>Unique branch name.</summary>
        public string Name { get; }

        /// <summary>True when a <c>when</c> predicate was provided.</summary>
        public bool HasWhen { get; }

        /// <summary>Compiled <c>when</c> predicate bytecode.</summary>
        public readonly CompiledExpression WhenExpr;

        /// <summary>True when a hysteresis gate was provided.</summary>
        public bool HasHysteresis { get; }

        /// <summary>Compiled Schmitt-trigger hysteresis gate.</summary>
        public readonly CompiledHysteresis Hysteresis;

        /// <summary>Minimum active dwell time in seconds.</summary>
        public float MinDwellSec { get; }

        /// <summary>Exit cooldown time in seconds.</summary>
        public float CooldownSec { get; }

        /// <summary>True when edge activation raises a Hamr interrupt.</summary>
        public bool Interrupt { get; }

        /// <summary>True when this branch is a leaf emitting an action; false when it has child branches.</summary>
        public bool IsLeaf { get; }

        /// <summary>Compiled leaf action when <see cref="IsLeaf"/> is true.</summary>
        public readonly CompiledPolicyAction Action;

        /// <summary>Indices into <see cref="CompiledPolicy.Branches"/> for child branches.</summary>
        public int[] ChildIndices { get; }

        internal CompiledPolicyBranch(
            byte index,
            string name,
            bool hasWhen,
            in CompiledExpression whenExpr,
            bool hasHysteresis,
            in CompiledHysteresis hysteresis,
            float minDwellSec,
            float cooldownSec,
            bool interrupt,
            bool isLeaf,
            in CompiledPolicyAction action,
            int[] childIndices)
        {
            Index = index;
            Name = name;
            HasWhen = hasWhen;
            WhenExpr = whenExpr;
            HasHysteresis = hasHysteresis;
            Hysteresis = hysteresis;
            MinDwellSec = minDwellSec;
            CooldownSec = cooldownSec;
            Interrupt = interrupt;
            IsLeaf = isLeaf;
            Action = action;
            ChildIndices = childIndices;
        }
    }

    /// <summary>
    /// Immutable compiled reactive policy executed by <see cref="EinherjarPolicyBrain"/>.
    /// </summary>
    public sealed class CompiledPolicy
    {
        /// <summary>Optional policy label.</summary>
        public string Name { get; }

        /// <summary>Whether tick-1 edge activation of an <c>interrupt: true</c> branch fires immediately.</summary>
        public bool InterruptOnInitialTick { get; }

        /// <summary>Variables sorted in topological evaluation order.</summary>
        public CompiledPolicyVar[] Vars { get; }

        /// <summary>All branches in pre-order traversal.</summary>
        public CompiledPolicyBranch[] Branches { get; }

        /// <summary>Indices of top-level branches in priority order.</summary>
        public int[] RootBranchIndices { get; }

        /// <summary>Constant table of per-branch <c>pinned_target</c> handles indexed by branch index.</summary>
        public ulong[] PinnedHandles { get; }

        /// <summary>Total number of branches in this policy.</summary>
        public int BranchCount => Branches.Length;

        internal CompiledPolicy(
            string name,
            bool interruptOnInitialTick,
            CompiledPolicyVar[] vars,
            CompiledPolicyBranch[] branches,
            int[] rootBranchIndices,
            ulong[] pinnedHandles)
        {
            Name = name;
            InterruptOnInitialTick = interruptOnInitialTick;
            Vars = vars;
            Branches = branches;
            RootBranchIndices = rootBranchIndices;
            PinnedHandles = pinnedHandles;
        }
    }

    /// <summary>
    /// Validates and compiles an <see cref="EinherjarPolicySpec"/> into a <see cref="CompiledPolicy"/>.
    /// </summary>
    public static class EinherjarPolicyCompiler
    {
        private sealed class FlatBranchDraft
        {
            public byte Index;
            public string Name = string.Empty;
            public PolicyBranchSpec Spec = null!;
            public ulong EffectivePinnedHandle;
            public int[] ChildIndices = Array.Empty<int>();
        }

        /// <summary>
        /// Attempts to validate and compile <paramref name="spec"/> into <paramref name="compiled"/>.
        /// </summary>
        public static bool TryCompile(
            EinherjarPolicySpec? spec,
            out CompiledPolicy compiled,
            out PolicyCompileError error)
        {
            compiled = null!;
            if (spec == null)
            {
                error = new PolicyCompileError("Policy spec cannot be null.", "policy");
                return false;
            }

            if (spec.Branches == null || spec.Branches.Count == 0)
            {
                error = new PolicyCompileError("Policy must define at least one branch.", "policy");
                return false;
            }

            var flatBranches = new List<FlatBranchDraft>(16);
            var branchIndexMap = new Dictionary<string, byte>(StringComparer.Ordinal);
            var rootIndices = new List<int>(spec.Branches.Count);

            for (int i = 0; i < spec.Branches.Count; i++)
            {
                if (!CollectBranch(
                        spec.Branches[i],
                        depth: 1,
                        inheritedPinnedHandle: 0UL,
                        flatBranches,
                        branchIndexMap,
                        out int rootIdx,
                        out error))
                {
                    return false;
                }
                rootIndices.Add(rootIdx);
            }

            // Validate and topologically sort vars.
            if (!CompileVars(spec.Vars, branchIndexMap, out CompiledPolicyVar[] compiledVars, out int[] declToTopo, out error))
            {
                return false;
            }

            var declVarMap = new Dictionary<string, byte>(StringComparer.Ordinal);
            if (spec.Vars != null)
            {
                for (int i = 0; i < spec.Vars.Count; i++)
                {
                    declVarMap[spec.Vars[i].Name.Trim()] = (byte)i;
                }
            }

            var branchOpts = new PolicyExpressionCompiler.CompileOptions(
                policyMode: true,
                allowPinnedTarget: true,
                varIndices: declVarMap,
                branchIndices: branchIndexMap);

            var compiledBranches = new CompiledPolicyBranch[flatBranches.Count];
            var pinnedHandles = new ulong[flatBranches.Count];

            for (int i = 0; i < flatBranches.Count; i++)
            {
                FlatBranchDraft draft = flatBranches[i];
                PolicyBranchSpec bSpec = draft.Spec;
                string branchScope = $"branch[{draft.Name}]";

                bool hasWhen = false;
                CompiledExpression whenExpr = default;
                if (bSpec.When != null)
                {
                    if (string.IsNullOrWhiteSpace(bSpec.When))
                    {
                        error = new PolicyCompileError("Branch 'when' expression cannot be empty/whitespace.", $"{branchScope}.when", 0);
                        return false;
                    }
                    if (!PolicyExpressionCompiler.TryCompileInternal(
                            bSpec.When,
                            in branchOpts,
                            $"{branchScope}.when",
                            out whenExpr,
                            out error,
                            referencedVars: null))
                    {
                        return false;
                    }
                    whenExpr = RemapVars(in whenExpr, declToTopo);
                    hasWhen = true;
                }

                bool hasHysteresis = false;
                CompiledHysteresis hysteresis = default;
                if (bSpec.Hysteresis != null)
                {
                    PolicyHysteresisSpec hSpec = bSpec.Hysteresis;
                    if (!float.IsFinite(hSpec.Enter) || !float.IsFinite(hSpec.Exit) || hSpec.Enter == hSpec.Exit)
                    {
                        error = new PolicyCompileError(
                            "Hysteresis requires finite 'enter' and 'exit' thresholds with enter != exit.",
                            $"{branchScope}.hysteresis");
                        return false;
                    }
                    if (!PolicyExpressionCompiler.TryCompileInternal(
                            hSpec.Expr,
                            in branchOpts,
                            $"{branchScope}.hysteresis.expr",
                            out CompiledExpression hExpr,
                            out error,
                            referencedVars: null))
                    {
                        return false;
                    }
                    hExpr = RemapVars(in hExpr, declToTopo);
                    hysteresis = new CompiledHysteresis(in hExpr, hSpec.Enter, hSpec.Exit);
                    hasHysteresis = true;
                }

                bool isLeaf = bSpec.Action != null;
                CompiledPolicyAction compiledAction = isLeaf
                    ? new CompiledPolicyAction(bSpec.Action!)
                    : default;

                pinnedHandles[i] = draft.EffectivePinnedHandle;
                compiledBranches[i] = new CompiledPolicyBranch(
                    draft.Index,
                    draft.Name,
                    hasWhen,
                    in whenExpr,
                    hasHysteresis,
                    in hysteresis,
                    bSpec.MinDwellSec,
                    bSpec.CooldownSec,
                    bSpec.Interrupt,
                    isLeaf,
                    in compiledAction,
                    draft.ChildIndices);
            }

            compiled = new CompiledPolicy(
                string.IsNullOrWhiteSpace(spec.Name) ? "policy" : spec.Name!.Trim(),
                spec.InterruptOnInitialTick,
                compiledVars,
                compiledBranches,
                rootIndices.ToArray(),
                pinnedHandles);
            error = default;
            return true;
        }

        private static bool CollectBranch(
            PolicyBranchSpec? branch,
            int depth,
            ulong inheritedPinnedHandle,
            List<FlatBranchDraft> flatBranches,
            Dictionary<string, byte> branchIndexMap,
            out int branchIndex,
            out PolicyCompileError error)
        {
            branchIndex = -1;
            if (branch == null)
            {
                error = new PolicyCompileError("Policy branch entry cannot be null.", "policy");
                return false;
            }

            if (depth > PolicyExpressionCompiler.MaxNestingDepth)
            {
                error = new PolicyCompileError(
                    $"Branch '{branch.Name}' exceeds maximum nesting depth of {PolicyExpressionCompiler.MaxNestingDepth}.",
                    $"branch[{branch.Name}]");
                return false;
            }

            if (string.IsNullOrWhiteSpace(branch.Name))
            {
                error = new PolicyCompileError("Every policy branch must specify a non-empty name.", "policy");
                return false;
            }

            string name = branch.Name.Trim();
            if (branchIndexMap.ContainsKey(name))
            {
                error = new PolicyCompileError($"Duplicate branch name '{name}'.", $"branch[{name}]");
                return false;
            }

            if (flatBranches.Count >= PolicyExpressionCompiler.MaxBranches)
            {
                error = new PolicyCompileError(
                    $"Policy exceeds maximum branch count of {PolicyExpressionCompiler.MaxBranches}.",
                    $"branch[{name}]");
                return false;
            }

            bool hasAction = branch.Action != null;
            bool hasBranchesProp = branch.Branches != null;
            bool hasChildren = hasBranchesProp && branch.Branches!.Count > 0;
            if (hasAction && hasBranchesProp)
            {
                error = new PolicyCompileError(
                    $"Branch '{name}' cannot specify both 'action' and 'branches'.",
                    $"branch[{name}]");
                return false;
            }
            if (!hasAction && !hasChildren)
            {
                error = new PolicyCompileError(
                    $"Branch '{name}' must specify either 'action' or non-empty 'branches'.",
                    $"branch[{name}]");
                return false;
            }

            if (!float.IsFinite(branch.MinDwellSec) || branch.MinDwellSec < 0f)
            {
                error = new PolicyCompileError(
                    $"Branch '{name}' has invalid min_dwell_s '{branch.MinDwellSec}'.",
                    $"branch[{name}]");
                return false;
            }
            if (!float.IsFinite(branch.CooldownSec) || branch.CooldownSec < 0f)
            {
                error = new PolicyCompileError(
                    $"Branch '{name}' has invalid cooldown_s '{branch.CooldownSec}'.",
                    $"branch[{name}]");
                return false;
            }

            if (hasAction)
            {
                PolicyActionSpec act = branch.Action!;
                if (!Enum.IsDefined(typeof(TacticalIntentKind), act.Kind))
                {
                    error = new PolicyCompileError(
                        $"Action has invalid TacticalIntentKind '{act.Kind}'.",
                        $"branch[{name}].action.kind");
                    return false;
                }
                if (!Enum.IsDefined(typeof(PolicyTargetSlot), act.Target.Slot))
                {
                    error = new PolicyCompileError(
                        $"Action has invalid PolicyTargetSlot '{act.Target.Slot}'.",
                        $"branch[{name}].action.target");
                    return false;
                }
                if (act.FirePolicy.HasValue && !Enum.IsDefined(typeof(EinheriFirePolicy), act.FirePolicy.Value))
                {
                    error = new PolicyCompileError(
                        $"Action has invalid EinheriFirePolicy '{act.FirePolicy.Value}'.",
                        $"branch[{name}].action.fire_policy");
                    return false;
                }
                if (act.LootFilter.HasValue)
                {
                    const EinheriLootFilter validLootFlags =
                        EinheriLootFilter.Weapon |
                        EinheriLootFilter.ChassisOrHull |
                        EinheriLootFilter.Module |
                        EinheriLootFilter.Repair |
                        EinheriLootFilter.AmmoOrEnergy |
                        EinheriLootFilter.Salvage;
                    EinheriLootFilter lf = act.LootFilter.Value;
                    if (lf != EinheriLootFilter.Any && (lf & ~validLootFlags) != 0)
                    {
                        error = new PolicyCompileError(
                            $"Action has invalid EinheriLootFilter '{lf}'.",
                            $"branch[{name}].action.loot_filter");
                        return false;
                    }
                }
                if ((act.Kind == TacticalIntentKind.EngageTarget ||
                     act.Kind == TacticalIntentKind.OrbitOrFlank ||
                     act.Kind == TacticalIntentKind.AttackStructure) &&
                    (act.Target.Slot == PolicyTargetSlot.None || act.Target.Slot == PolicyTargetSlot.ExplicitHandle) &&
                    act.Target.ExplicitHandle == 0UL)
                {
                    error = new PolicyCompileError(
                        $"Action '{act.Kind}' requires a target binding (cannot have target slot 'None' with explicit handle 0).",
                        $"branch[{name}].action.target");
                    return false;
                }
                if (!float.IsFinite(act.DesiredRange) || act.DesiredRange < 0f)
                {
                    error = new PolicyCompileError("Action desired_range must be finite and non-negative.", $"branch[{name}].action");
                    return false;
                }
                if (!float.IsFinite(act.RangeRatio) || act.RangeRatio < 0f)
                {
                    error = new PolicyCompileError("Action range_ratio must be finite and non-negative.", $"branch[{name}].action");
                    return false;
                }
                if (!float.IsFinite(act.SpeedScale) || act.SpeedScale < 0f)
                {
                    error = new PolicyCompileError("Action speed_scale must be finite and non-negative.", $"branch[{name}].action");
                    return false;
                }
                if (!float.IsFinite(act.SideSign))
                {
                    error = new PolicyCompileError("Action side_sign must be finite.", $"branch[{name}].action");
                    return false;
                }
            }

            byte idx = (byte)flatBranches.Count;
            branchIndex = idx;
            branchIndexMap[name] = idx;
            ulong effectivePinnedHandle = branch.PinnedHandle != 0UL ? branch.PinnedHandle : inheritedPinnedHandle;

            var draft = new FlatBranchDraft
            {
                Index = idx,
                Name = name,
                Spec = branch,
                EffectivePinnedHandle = effectivePinnedHandle
            };
            flatBranches.Add(draft);

            if (hasChildren)
            {
                var childIndices = new int[branch.Branches!.Count];
                for (int i = 0; i < branch.Branches.Count; i++)
                {
                    if (!CollectBranch(
                            branch.Branches[i],
                            depth + 1,
                            effectivePinnedHandle,
                            flatBranches,
                            branchIndexMap,
                            out int childIdx,
                            out error))
                    {
                        return false;
                    }
                    childIndices[i] = childIdx;
                }
                draft.ChildIndices = childIndices;
            }

            error = default;
            return true;
        }

        private static bool CompileVars(
            IReadOnlyList<PolicyVarSpec>? vars,
            IReadOnlyDictionary<string, byte> branchIndexMap,
            out CompiledPolicyVar[] compiledVars,
            out int[] declToTopo,
            out PolicyCompileError error)
        {
            if (vars == null || vars.Count == 0)
            {
                compiledVars = Array.Empty<CompiledPolicyVar>();
                declToTopo = Array.Empty<int>();
                error = default;
                return true;
            }

            if (vars.Count > PolicyExpressionCompiler.MaxVars)
            {
                compiledVars = Array.Empty<CompiledPolicyVar>();
                declToTopo = Array.Empty<int>();
                error = new PolicyCompileError(
                    $"Policy defines {vars.Count} vars, exceeding maximum of {PolicyExpressionCompiler.MaxVars}.",
                    "vars");
                return false;
            }

            int n = vars.Count;
            var names = new string[n];
            var declMap = new Dictionary<string, byte>(n, StringComparer.Ordinal);

            for (int i = 0; i < n; i++)
            {
                PolicyVarSpec? v = vars[i];
                if (v == null || string.IsNullOrWhiteSpace(v.Name))
                {
                    compiledVars = Array.Empty<CompiledPolicyVar>();
                    declToTopo = Array.Empty<int>();
                    error = new PolicyCompileError("Policy variable name cannot be empty.", $"vars[{i}]");
                    return false;
                }

                string name = v.Name.Trim();
                if (!PolicyExpressionCompiler.IsValidIdentifier(name))
                {
                    compiledVars = Array.Empty<CompiledPolicyVar>();
                    declToTopo = Array.Empty<int>();
                    error = new PolicyCompileError($"Invalid variable identifier '{name}'.", $"vars[{name}]");
                    return false;
                }

                if (PolicyExpressionCompiler.IsReservedKeywordOrNamespace(name))
                {
                    compiledVars = Array.Empty<CompiledPolicyVar>();
                    declToTopo = Array.Empty<int>();
                    error = new PolicyCompileError($"Variable '{name}' cannot shadow built-in keyword, function, or sensor namespace.", $"vars[{name}]");
                    return false;
                }

                if (declMap.ContainsKey(name))
                {
                    compiledVars = Array.Empty<CompiledPolicyVar>();
                    declToTopo = Array.Empty<int>();
                    error = new PolicyCompileError($"Duplicate variable name '{name}'.", $"vars[{name}]");
                    return false;
                }

                names[i] = name;
                declMap[name] = (byte)i;
            }

            var varOpts = new PolicyExpressionCompiler.CompileOptions(
                policyMode: true,
                allowPinnedTarget: false,
                varIndices: declMap,
                branchIndices: branchIndexMap);

            var rawExprs = new CompiledExpression[n];
            var dependents = new List<int>[n];
            var inDegree = new int[n];
            for (int i = 0; i < n; i++)
            {
                dependents[i] = new List<int>(4);
            }

            var refs = new List<byte>(8);
            for (int i = 0; i < n; i++)
            {
                refs.Clear();
                if (!PolicyExpressionCompiler.TryCompileInternal(
                        vars[i].Expr,
                        in varOpts,
                        $"vars[{names[i]}]",
                        out rawExprs[i],
                        out error,
                        refs))
                {
                    compiledVars = Array.Empty<CompiledPolicyVar>();
                    declToTopo = Array.Empty<int>();
                    return false;
                }

                for (int r = 0; r < refs.Count; r++)
                {
                    int depDeclIdx = refs[r];
                    if (depDeclIdx == i)
                    {
                        compiledVars = Array.Empty<CompiledPolicyVar>();
                        declToTopo = Array.Empty<int>();
                        error = new PolicyCompileError($"Variable '{names[i]}' cannot reference itself.", $"vars[{names[i]}]");
                        return false;
                    }
                    if (!dependents[depDeclIdx].Contains(i))
                    {
                        dependents[depDeclIdx].Add(i);
                        inDegree[i]++;
                    }
                }
            }

            // Kahn's algorithm with deterministic tie-break by smallest declaration index.
            var sortedDeclIndices = new List<int>(n);
            var visited = new bool[n];
            while (sortedDeclIndices.Count < n)
            {
                int chosen = -1;
                for (int i = 0; i < n; i++)
                {
                    if (!visited[i] && inDegree[i] == 0)
                    {
                        chosen = i;
                        break;
                    }
                }

                if (chosen < 0)
                {
                    compiledVars = Array.Empty<CompiledPolicyVar>();
                    declToTopo = Array.Empty<int>();
                    error = new PolicyCompileError("Cyclic dependency detected among policy 'vars'.", "vars");
                    return false;
                }

                visited[chosen] = true;
                sortedDeclIndices.Add(chosen);

                List<int> deps = dependents[chosen];
                for (int d = 0; d < deps.Count; d++)
                {
                    inDegree[deps[d]]--;
                }
            }

            declToTopo = new int[n];
            for (int topoSlot = 0; topoSlot < n; topoSlot++)
            {
                declToTopo[sortedDeclIndices[topoSlot]] = topoSlot;
            }

            compiledVars = new CompiledPolicyVar[n];
            for (int topoSlot = 0; topoSlot < n; topoSlot++)
            {
                int declIdx = sortedDeclIndices[topoSlot];
                CompiledExpression remapped = RemapVars(in rawExprs[declIdx], declToTopo);
                compiledVars[topoSlot] = new CompiledPolicyVar(names[declIdx], in remapped);
            }

            error = default;
            return true;
        }

        private static CompiledExpression RemapVars(in CompiledExpression expr, int[] declToTopo)
        {
            if (expr.Ops == null || expr.Ops.Length == 0 || declToTopo.Length == 0)
            {
                return expr;
            }

            PolicyOp[] ops = expr.Ops;
            bool changed = false;
            for (int i = 0; i < ops.Length; i++)
            {
                if (ops[i].Op == PolicyOpCode.LoadVar)
                {
                    changed = true;
                    break;
                }
            }
            if (!changed)
            {
                return expr;
            }

            var remapped = new PolicyOp[ops.Length];
            for (int i = 0; i < ops.Length; i++)
            {
                PolicyOp op = ops[i];
                if (op.Op == PolicyOpCode.LoadVar && op.ArgA < declToTopo.Length)
                {
                    remapped[i] = new PolicyOp(PolicyOpCode.LoadVar, argA: (byte)declToTopo[op.ArgA], argB: op.ArgB, floatArg: op.FloatArg);
                }
                else
                {
                    remapped[i] = op;
                }
            }
            return new CompiledExpression(remapped, expr.MaxStackUsed, expr.UsesPinnedTarget);
        }
    }
}
