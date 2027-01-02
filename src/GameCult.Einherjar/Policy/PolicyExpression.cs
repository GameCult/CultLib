using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace GameCult.Einherjar.Policy
{
    /// <summary>
    /// Bytecode opcodes executed by the zero-allocation <see cref="PolicyExpressionVm"/>.
    /// </summary>
    public enum PolicyOpCode : byte
    {
        /// <summary>Push <see cref="PolicyOp.FloatArg"/> onto the evaluation stack.</summary>
        PushConst = 0,

        /// <summary>Load sensor <see cref="PolicyOp.ArgA"/> (<see cref="PolicySensorId"/>) onto the stack.</summary>
        LoadSensor = 1,

        /// <summary>Load precomputed policy variable slot <see cref="PolicyOp.ArgA"/> onto the stack.</summary>
        LoadVar = 2,

        /// <summary>Push 1 if branch index <see cref="PolicyOp.ArgA"/> is currently active, otherwise 0.</summary>
        IsBranchActive = 3,

        /// <summary>Pop two values and push <c>a + b</c>.</summary>
        Add = 4,

        /// <summary>Pop two values and push <c>a - b</c>.</summary>
        Sub = 5,

        /// <summary>Pop two values and push <c>a * b</c>.</summary>
        Mul = 6,

        /// <summary>Pop two values and push <c>a / b</c>, returning 0 if divisor is near-zero or non-finite.</summary>
        DivSafe = 7,

        /// <summary>Pop two values and push <c>a % b</c>, returning 0 if divisor is near-zero or non-finite.</summary>
        ModSafe = 8,

        /// <summary>Pop one value and push <c>-a</c>.</summary>
        Neg = 9,

        /// <summary>Pop one value and push <c>ToBool(a) ? 0 : 1</c>.</summary>
        Not = 10,

        /// <summary>Pop two values and push <c>a &lt; b ? 1 : 0</c>.</summary>
        Lt = 11,

        /// <summary>Pop two values and push <c>a &lt;= b ? 1 : 0</c>.</summary>
        Le = 12,

        /// <summary>Pop two values and push <c>a &gt; b ? 1 : 0</c>.</summary>
        Gt = 13,

        /// <summary>Pop two values and push <c>a &gt;= b ? 1 : 0</c>.</summary>
        Ge = 14,

        /// <summary>Pop two values and push <c>a == b ? 1 : 0</c>.</summary>
        Eq = 15,

        /// <summary>Pop two values and push <c>a != b ? 1 : 0</c>.</summary>
        Ne = 16,

        /// <summary>Pop two values and push <c>(ToBool(a) &amp;&amp; ToBool(b)) ? 1 : 0</c>.</summary>
        And = 17,

        /// <summary>Pop two values and push <c>(ToBool(a) || ToBool(b)) ? 1 : 0</c>.</summary>
        Or = 18,

        /// <summary>Ternary select: pop <c>falseVal</c>, <c>trueVal</c>, <c>cond</c>; push <c>ToBool(cond) ? trueVal : falseVal</c>.</summary>
        Select = 19,

        /// <summary>Pop two values and push <c>min(a, b)</c>.</summary>
        FnMin = 20,

        /// <summary>Pop two values and push <c>max(a, b)</c>.</summary>
        FnMax = 21,

        /// <summary>Pop one value and push <c>abs(a)</c>.</summary>
        FnAbs = 22,

        /// <summary>Pop three values (<c>x</c>, <c>lo</c>, <c>hi</c>) and push <c>clamp(x, lo, hi)</c>.</summary>
        FnClamp = 23,

        /// <summary>Pop one value and push <c>clamp01(x)</c>.</summary>
        FnClamp01 = 24,

        /// <summary>Pop one value and push <c>sqrt(x)</c>, returning 0 for non-positive or non-finite inputs.</summary>
        FnSqrtSafe = 25,

        /// <summary>Pop three values (<c>x</c>, <c>min</c>, <c>max</c>) and push normalized linear [0, 1].</summary>
        FnNorm = 26,

        /// <summary>Pop three values (<c>x</c>, <c>min</c>, <c>max</c>) and push inverse normalized linear [0, 1].</summary>
        FnInvNorm = 27,

        /// <summary>Pop two values (<c>x</c>, <c>exp</c>) and push <see cref="UtilityCurves.Quadratic"/>.</summary>
        FnQuad = 28,

        /// <summary>Pop three values (<c>x</c>, <c>k</c>, <c>m</c>) and push <see cref="UtilityCurves.Logistic"/>.</summary>
        FnLogistic = 29,

        /// <summary>Pop three values (<c>x</c>, <c>edge0</c>, <c>edge1</c>) and push normalized smoothstep [0, 1].</summary>
        FnSmoothstep = 30,

        /// <summary>Pop radius <c>r</c> and push count of non-disabled hostile combatants within <c>r</c>.</summary>
        QueryHostilesWithin = 31,

        /// <summary>Pop radius <c>r</c> and push count of non-disabled threatening/ordnance/hostile contacts within <c>r</c>.</summary>
        QueryThreatsWithin = 32,

        /// <summary>Pop radius <c>r</c> and push count of non-disabled allied combatants within <c>r</c>.</summary>
        QueryAlliesWithin = 33,

        /// <summary>Pop radius <c>r</c> and push count of non-disabled loot contacts within <c>r</c>.</summary>
        QueryLootWithin = 34,

        /// <summary>Pop <c>x</c>, <c>z</c> and push 2D XZ distance from <c>self</c> to <c>(x, z)</c>.</summary>
        QueryDistTo2D = 35,

        /// <summary>Pop <c>x</c>, <c>y</c>, <c>z</c> and push 3D distance from <c>self</c> to <c>(x, y, z)</c>.</summary>
        QueryDistTo3D = 36
    }

    /// <summary>
    /// Built-in typed sensor identifiers readable by policy and <c>break_when</c> expressions.
    /// </summary>
    public enum PolicySensorId : byte
    {
        /// <summary><c>self.health</c></summary>
        SelfHealth = 0,
        /// <summary><c>self.shield</c></summary>
        SelfShield = 1,
        /// <summary><c>self.heat</c></summary>
        SelfHeat = 2,
        /// <summary><c>self.speed</c></summary>
        SelfSpeed = 3,
        /// <summary><c>self.speed_ratio</c></summary>
        SelfSpeedRatio = 4,
        /// <summary><c>self.can_fire</c></summary>
        SelfCanFire = 5,
        /// <summary><c>self.max_range</c></summary>
        SelfMaxRange = 6,
        /// <summary><c>self.preferred_range</c></summary>
        SelfPreferredRange = 7,
        /// <summary><c>self.x</c></summary>
        SelfX = 8,
        /// <summary><c>self.y</c></summary>
        SelfY = 9,
        /// <summary><c>self.z</c></summary>
        SelfZ = 10,

        /// <summary><c>zone.active</c></summary>
        ZoneActive = 11,
        /// <summary><c>zone.dist</c> / <c>zone.signed_dist</c></summary>
        ZoneDistToEdge = 12,
        /// <summary><c>zone.urgency</c></summary>
        ZoneUrgency = 13,

        /// <summary><c>window.elapsed</c></summary>
        WindowElapsed = 14,
        /// <summary><c>window.remaining</c></summary>
        WindowRemaining = 15,
        /// <summary><c>sim.time</c></summary>
        SimTime = 16,

        /// <summary><c>feedback.completed</c></summary>
        FeedbackCompleted = 17,
        /// <summary><c>feedback.blocked</c></summary>
        FeedbackBlocked = 18,
        /// <summary><c>feedback.invalid_handle</c></summary>
        FeedbackInvalidHandle = 19,
        /// <summary><c>feedback.terminal</c></summary>
        FeedbackTerminal = 20,
        /// <summary><c>feedback.age</c></summary>
        FeedbackAge = 21,
        /// <summary><c>feedback.blocker_dist</c></summary>
        FeedbackBlockerDist = 22,

        /// <summary><c>nearest_hostile.exists</c></summary>
        NearestHostileExists = 32,
        /// <summary><c>nearest_hostile.dist</c></summary>
        NearestHostileDist = 33,
        /// <summary><c>nearest_hostile.health</c></summary>
        NearestHostileHealth = 34,
        /// <summary><c>nearest_hostile.threat</c></summary>
        NearestHostileThreat = 35,
        /// <summary><c>nearest_hostile.value</c></summary>
        NearestHostileValue = 36,
        /// <summary><c>nearest_hostile.has_los</c></summary>
        NearestHostileHasLos = 37,
        /// <summary><c>nearest_hostile.can_engage</c></summary>
        NearestHostileCanEngage = 38,
        /// <summary><c>nearest_hostile.is_live</c></summary>
        NearestHostileIsLive = 39,
        /// <summary><c>nearest_hostile.is_threatening</c></summary>
        NearestHostileIsThreatening = 40,
        /// <summary><c>nearest_hostile.closing_speed</c></summary>
        NearestHostileClosingSpeed = 41,
        /// <summary><c>nearest_hostile.uncertainty</c></summary>
        NearestHostileUncertainty = 42,

        /// <summary><c>best_hostile.exists</c></summary>
        BestHostileExists = 43,
        /// <summary><c>best_hostile.dist</c></summary>
        BestHostileDist = 44,
        /// <summary><c>best_hostile.health</c></summary>
        BestHostileHealth = 45,
        /// <summary><c>best_hostile.threat</c></summary>
        BestHostileThreat = 46,
        /// <summary><c>best_hostile.value</c></summary>
        BestHostileValue = 47,
        /// <summary><c>best_hostile.has_los</c></summary>
        BestHostileHasLos = 48,
        /// <summary><c>best_hostile.can_engage</c></summary>
        BestHostileCanEngage = 49,
        /// <summary><c>best_hostile.is_live</c></summary>
        BestHostileIsLive = 50,
        /// <summary><c>best_hostile.is_threatening</c></summary>
        BestHostileIsThreatening = 51,
        /// <summary><c>best_hostile.closing_speed</c></summary>
        BestHostileClosingSpeed = 52,
        /// <summary><c>best_hostile.uncertainty</c></summary>
        BestHostileUncertainty = 53,

        /// <summary><c>nearest_structure.exists</c></summary>
        NearestStructureExists = 54,
        /// <summary><c>nearest_structure.dist</c></summary>
        NearestStructureDist = 55,
        /// <summary><c>nearest_structure.health</c></summary>
        NearestStructureHealth = 56,
        /// <summary><c>nearest_structure.threat</c></summary>
        NearestStructureThreat = 57,
        /// <summary><c>nearest_structure.value</c></summary>
        NearestStructureValue = 58,
        /// <summary><c>nearest_structure.has_los</c></summary>
        NearestStructureHasLos = 59,
        /// <summary><c>nearest_structure.can_engage</c></summary>
        NearestStructureCanEngage = 60,
        /// <summary><c>nearest_structure.is_live</c></summary>
        NearestStructureIsLive = 61,
        /// <summary><c>nearest_structure.is_threatening</c></summary>
        NearestStructureIsThreatening = 62,
        /// <summary><c>nearest_structure.closing_speed</c></summary>
        NearestStructureClosingSpeed = 63,
        /// <summary><c>nearest_structure.uncertainty</c></summary>
        NearestStructureUncertainty = 64,

        /// <summary><c>nearest_loot.exists</c></summary>
        NearestLootExists = 65,
        /// <summary><c>nearest_loot.dist</c></summary>
        NearestLootDist = 66,
        /// <summary><c>nearest_loot.health</c></summary>
        NearestLootHealth = 67,
        /// <summary><c>nearest_loot.threat</c></summary>
        NearestLootThreat = 68,
        /// <summary><c>nearest_loot.value</c></summary>
        NearestLootValue = 69,
        /// <summary><c>nearest_loot.has_los</c></summary>
        NearestLootHasLos = 70,
        /// <summary><c>nearest_loot.can_engage</c></summary>
        NearestLootCanEngage = 71,
        /// <summary><c>nearest_loot.is_live</c></summary>
        NearestLootIsLive = 72,
        /// <summary><c>nearest_loot.is_threatening</c></summary>
        NearestLootIsThreatening = 73,
        /// <summary><c>nearest_loot.closing_speed</c></summary>
        NearestLootClosingSpeed = 74,
        /// <summary><c>nearest_loot.uncertainty</c></summary>
        NearestLootUncertainty = 75,

        /// <summary><c>nearest_repair.exists</c></summary>
        NearestRepairExists = 76,
        /// <summary><c>nearest_repair.dist</c></summary>
        NearestRepairDist = 77,
        /// <summary><c>nearest_repair.health</c></summary>
        NearestRepairHealth = 78,
        /// <summary><c>nearest_repair.threat</c></summary>
        NearestRepairThreat = 79,
        /// <summary><c>nearest_repair.value</c></summary>
        NearestRepairValue = 80,
        /// <summary><c>nearest_repair.has_los</c></summary>
        NearestRepairHasLos = 81,
        /// <summary><c>nearest_repair.can_engage</c></summary>
        NearestRepairCanEngage = 82,
        /// <summary><c>nearest_repair.is_live</c></summary>
        NearestRepairIsLive = 83,
        /// <summary><c>nearest_repair.is_threatening</c></summary>
        NearestRepairIsThreatening = 84,
        /// <summary><c>nearest_repair.closing_speed</c></summary>
        NearestRepairClosingSpeed = 85,
        /// <summary><c>nearest_repair.uncertainty</c></summary>
        NearestRepairUncertainty = 86,

        /// <summary><c>nearest_objective.exists</c></summary>
        NearestObjectiveExists = 87,
        /// <summary><c>nearest_objective.dist</c></summary>
        NearestObjectiveDist = 88,
        /// <summary><c>nearest_objective.health</c></summary>
        NearestObjectiveHealth = 89,
        /// <summary><c>nearest_objective.threat</c></summary>
        NearestObjectiveThreat = 90,
        /// <summary><c>nearest_objective.value</c></summary>
        NearestObjectiveValue = 91,
        /// <summary><c>nearest_objective.has_los</c></summary>
        NearestObjectiveHasLos = 92,
        /// <summary><c>nearest_objective.can_engage</c></summary>
        NearestObjectiveCanEngage = 93,
        /// <summary><c>nearest_objective.is_live</c></summary>
        NearestObjectiveIsLive = 94,
        /// <summary><c>nearest_objective.is_threatening</c></summary>
        NearestObjectiveIsThreatening = 95,
        /// <summary><c>nearest_objective.closing_speed</c></summary>
        NearestObjectiveClosingSpeed = 96,
        /// <summary><c>nearest_objective.uncertainty</c></summary>
        NearestObjectiveUncertainty = 97,

        /// <summary><c>nearest_ordnance.exists</c></summary>
        NearestOrdnanceExists = 98,
        /// <summary><c>nearest_ordnance.dist</c></summary>
        NearestOrdnanceDist = 99,
        /// <summary><c>nearest_ordnance.health</c></summary>
        NearestOrdnanceHealth = 100,
        /// <summary><c>nearest_ordnance.threat</c></summary>
        NearestOrdnanceThreat = 101,
        /// <summary><c>nearest_ordnance.value</c></summary>
        NearestOrdnanceValue = 102,
        /// <summary><c>nearest_ordnance.has_los</c></summary>
        NearestOrdnanceHasLos = 103,
        /// <summary><c>nearest_ordnance.can_engage</c></summary>
        NearestOrdnanceCanEngage = 104,
        /// <summary><c>nearest_ordnance.is_live</c></summary>
        NearestOrdnanceIsLive = 105,
        /// <summary><c>nearest_ordnance.is_threatening</c></summary>
        NearestOrdnanceIsThreatening = 106,
        /// <summary><c>nearest_ordnance.closing_speed</c></summary>
        NearestOrdnanceClosingSpeed = 107,
        /// <summary><c>nearest_ordnance.uncertainty</c></summary>
        NearestOrdnanceUncertainty = 108,

        /// <summary><c>nearest_ally.exists</c></summary>
        NearestAllyExists = 109,
        /// <summary><c>nearest_ally.dist</c></summary>
        NearestAllyDist = 110,
        /// <summary><c>nearest_ally.health</c></summary>
        NearestAllyHealth = 111,
        /// <summary><c>nearest_ally.threat</c></summary>
        NearestAllyThreat = 112,
        /// <summary><c>nearest_ally.value</c></summary>
        NearestAllyValue = 113,
        /// <summary><c>nearest_ally.has_los</c></summary>
        NearestAllyHasLos = 114,
        /// <summary><c>nearest_ally.can_engage</c></summary>
        NearestAllyCanEngage = 115,
        /// <summary><c>nearest_ally.is_live</c></summary>
        NearestAllyIsLive = 116,
        /// <summary><c>nearest_ally.is_threatening</c></summary>
        NearestAllyIsThreatening = 117,
        /// <summary><c>nearest_ally.closing_speed</c></summary>
        NearestAllyClosingSpeed = 118,
        /// <summary><c>nearest_ally.uncertainty</c></summary>
        NearestAllyUncertainty = 119,

        /// <summary><c>pinned_target.exists</c></summary>
        PinnedTargetExists = 120,
        /// <summary><c>pinned_target.dist</c></summary>
        PinnedTargetDist = 121,
        /// <summary><c>pinned_target.health</c></summary>
        PinnedTargetHealth = 122,
        /// <summary><c>pinned_target.threat</c></summary>
        PinnedTargetThreat = 123,
        /// <summary><c>pinned_target.value</c></summary>
        PinnedTargetValue = 124,
        /// <summary><c>pinned_target.has_los</c></summary>
        PinnedTargetHasLos = 125,
        /// <summary><c>pinned_target.can_engage</c></summary>
        PinnedTargetCanEngage = 126,
        /// <summary><c>pinned_target.is_live</c></summary>
        PinnedTargetIsLive = 127,
        /// <summary><c>pinned_target.is_threatening</c></summary>
        PinnedTargetIsThreatening = 128,
        /// <summary><c>pinned_target.closing_speed</c></summary>
        PinnedTargetClosingSpeed = 129,
        /// <summary><c>pinned_target.uncertainty</c></summary>
        PinnedTargetUncertainty = 130
    }

    /// <summary>
    /// Fixed 8-byte stack-VM bytecode instruction for policy expressions.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 8)]
    public readonly struct PolicyOp
    {
        /// <summary>Instruction opcode.</summary>
        [FieldOffset(0)]
        public readonly PolicyOpCode Op;

        /// <summary>8-bit operand (sensor ID, variable index, or branch index).</summary>
        [FieldOffset(1)]
        public readonly byte ArgA;

        /// <summary>16-bit auxiliary operand.</summary>
        [FieldOffset(2)]
        public readonly ushort ArgB;

        /// <summary>32-bit floating-point constant operand.</summary>
        [FieldOffset(4)]
        public readonly float FloatArg;

        /// <summary>
        /// Initializes a <see cref="PolicyOp"/> instruction.
        /// </summary>
        public PolicyOp(PolicyOpCode op, byte argA = 0, ushort argB = 0, float floatArg = 0f)
        {
            Op = op;
            ArgA = argA;
            ArgB = argB;
            FloatArg = floatArg;
        }
    }

    /// <summary>
    /// Compiled straight-line bytecode program for a single policy or <c>break_when</c> expression.
    /// </summary>
    public readonly struct CompiledExpression
    {
        /// <summary>Compiled bytecode operations.</summary>
        public readonly PolicyOp[] Ops;

        /// <summary>Peak stack depth required during evaluation.</summary>
        public readonly byte MaxStackUsed;

        /// <summary>True when this expression reads any <c>pinned_target.*</c> sensor.</summary>
        public readonly bool UsesPinnedTarget;

        /// <summary>True when this expression contains at least one operation.</summary>
        public bool IsValid => Ops != null && Ops.Length > 0;

        internal CompiledExpression(PolicyOp[] ops, byte maxStackUsed, bool usesPinnedTarget)
        {
            Ops = ops;
            MaxStackUsed = maxStackUsed;
            UsesPinnedTarget = usesPinnedTarget;
        }
    }

    /// <summary>
    /// Diagnostic error returned when compiling a policy or <c>break_when</c> expression fails.
    /// </summary>
    public readonly struct PolicyCompileError : IEquatable<PolicyCompileError>
    {
        /// <summary>Human-readable error description.</summary>
        public readonly string Message;

        /// <summary>Logical scope where compilation failed (e.g., <c>branch[retreat].when</c>).</summary>
        public readonly string Scope;

        /// <summary>0-based character offset in the offending expression, or -1 if structural.</summary>
        public readonly int Offset;

        /// <summary>1-based source line number when available, or 0 if not line-mapped.</summary>
        public readonly int Line;

        /// <summary>1-based source column number when available, or 0 if not column-mapped.</summary>
        public readonly int Column;

        /// <summary>True when an error message is present.</summary>
        public bool HasError => !string.IsNullOrEmpty(Message);

        /// <summary>Initializes a <see cref="PolicyCompileError"/>.</summary>
        public PolicyCompileError(string message, string scope = "", int offset = -1)
            : this(message, scope, offset, line: 0, column: 0)
        {
        }

        /// <summary>Initializes a <see cref="PolicyCompileError"/> with source line and column diagnostics.</summary>
        public PolicyCompileError(string message, string scope, int offset, int line, int column)
        {
            Message = message ?? string.Empty;
            Scope = scope ?? string.Empty;
            Offset = offset;
            Line = line;
            Column = column;
        }

        /// <inheritdoc />
        public bool Equals(PolicyCompileError other)
        {
            return string.Equals(Message, other.Message, StringComparison.Ordinal)
                && string.Equals(Scope, other.Scope, StringComparison.Ordinal)
                && Offset == other.Offset
                && Line == other.Line
                && Column == other.Column;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is PolicyCompileError other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Message, Scope, Offset, Line, Column);

        /// <inheritdoc />
        public override string ToString()
        {
            if (string.IsNullOrEmpty(Scope))
            {
                if (Line > 0)
                {
                    return $"{Message} (at {Line}:{Column})";
                }
                return Offset >= 0 ? $"{Message} (at offset {Offset})" : Message;
            }
            if (Line > 0)
            {
                return $"[{Scope}@{Line}:{Column}] {Message}";
            }
            return Offset >= 0 ? $"[{Scope}@{Offset}] {Message}" : $"[{Scope}] {Message}";
        }
    }

    /// <summary>
    /// Projected contact-slot snapshot stored on the stack inside <see cref="PolicySenseCache"/>.
    /// </summary>
    public readonly struct PolicyContactSlot
    {
        /// <summary>Missing-contact sentinel distance (<c>999999f</c>).</summary>
        public const float MissingDist = 999999f;

        /// <summary>Missing-contact sentinel uncertainty (<c>999999f</c>).</summary>
        public const float MissingUncertainty = 999999f;

        /// <summary>True when a matching contact is present.</summary>
        public readonly bool Exists;

        /// <summary>Contact handle ID, or 0 when absent.</summary>
        public readonly ulong HandleId;

        /// <summary>World position of the contact.</summary>
        public readonly Vector3 Position;

        /// <summary>Primary aim position of the contact.</summary>
        public readonly Vector3 AimPosition;

        /// <summary>World velocity of the contact.</summary>
        public readonly Vector3 Velocity;

        /// <summary>Contact semantic kind.</summary>
        public readonly EinheriContactKind Kind;

        /// <summary>Packed smart-object state snapshot.</summary>
        public readonly SmartObjectSnapshot SmartObject;

        /// <summary>Distance from self to contact (<see cref="MissingDist"/> when absent).</summary>
        public readonly float Dist;

        /// <summary>Contact normalized health ratio (0 when absent).</summary>
        public readonly float Health;

        /// <summary>Contact threat score (0 when absent).</summary>
        public readonly float Threat;

        /// <summary>Contact value score (0 when absent).</summary>
        public readonly float Value;

        /// <summary>True when contact has unobstructed line of sight.</summary>
        public readonly bool HasLos;

        /// <summary>True when contact can be engaged.</summary>
        public readonly bool CanEngage;

        /// <summary>True when contact is live-sensed.</summary>
        public readonly bool IsLive;

        /// <summary>True when contact is actively threatening.</summary>
        public readonly bool IsThreatening;

        /// <summary>Closing speed along line of sight (&gt; 0 closing, 0 when absent).</summary>
        public readonly float ClosingSpeed;

        /// <summary>Position uncertainty in meters (<see cref="MissingUncertainty"/> when absent or non-finite).</summary>
        public readonly float Uncertainty;

        /// <summary>Empty missing-contact slot with safe sentinels.</summary>
        public static PolicyContactSlot Missing => new PolicyContactSlot(
            exists: false,
            handleId: 0UL,
            position: default,
            aimPosition: default,
            velocity: default,
            kind: EinheriContactKind.Unknown,
            smartObject: default,
            dist: MissingDist,
            health: 0f,
            threat: 0f,
            value: 0f,
            hasLos: false,
            canEngage: false,
            isLive: false,
            isThreatening: false,
            closingSpeed: 0f,
            uncertainty: MissingUncertainty);

        private PolicyContactSlot(
            bool exists,
            ulong handleId,
            Vector3 position,
            Vector3 aimPosition,
            Vector3 velocity,
            EinheriContactKind kind,
            SmartObjectSnapshot smartObject,
            float dist,
            float health,
            float threat,
            float value,
            bool hasLos,
            bool canEngage,
            bool isLive,
            bool isThreatening,
            float closingSpeed,
            float uncertainty)
        {
            Exists = exists;
            HandleId = handleId;
            Position = position;
            AimPosition = aimPosition;
            Velocity = velocity;
            Kind = kind;
            SmartObject = smartObject;
            Dist = dist;
            Health = health;
            Threat = threat;
            Value = value;
            HasLos = hasLos;
            CanEngage = canEngage;
            IsLive = isLive;
            IsThreatening = isThreatening;
            ClosingSpeed = closingSpeed;
            Uncertainty = uncertainty;
        }

        /// <summary>Creates a populated <see cref="PolicyContactSlot"/> from a sensed contact.</summary>
        public static PolicyContactSlot FromContact(in EinheriSelfState self, in EinheriContact contact, float dist)
        {
            float safeDist = float.IsFinite(dist) ? dist : MissingDist;
            float closing = 0f;
            if (safeDist > 1e-5f)
            {
                Vector3 toContact = contact.Position - self.Position;
                Vector3 dir = toContact / safeDist;
                float rawClosing = Vector3.Dot(self.Velocity - contact.Velocity, dir);
                if (float.IsFinite(rawClosing))
                {
                    closing = rawClosing;
                }
            }

            float unc = float.IsFinite(contact.PositionUncertaintyM)
                ? contact.PositionUncertaintyM
                : MissingUncertainty;

            return new PolicyContactSlot(
                exists: true,
                handleId: contact.HandleId,
                position: contact.Position,
                aimPosition: contact.AimPosition,
                velocity: contact.Velocity,
                kind: contact.Kind,
                smartObject: contact.SmartObject,
                dist: safeDist,
                health: contact.HealthRatio,
                threat: contact.ThreatScore,
                value: contact.ValueScore,
                hasLos: contact.HasLineOfSight,
                canEngage: contact.CanEngage,
                isLive: contact.IsLiveSensed,
                isThreatening: (contact.Flags & EinheriContactFlags.IsThreatening) != 0,
                closingSpeed: closing,
                uncertainty: unc);
        }
    }

    /// <summary>
    /// Single-pass stack-allocated contact projection used by policy and <c>break_when</c> evaluation.
    /// </summary>
    public readonly struct PolicySenseCache
    {
        /// <summary>Nearest non-disabled, engageable, non-bearing-only hostile combatant.</summary>
        public readonly PolicyContactSlot NearestHostile;

        /// <summary>Highest-scoring live engageable hostile combatant.</summary>
        public readonly PolicyContactSlot BestHostile;

        /// <summary>Nearest non-disabled structure contact.</summary>
        public readonly PolicyContactSlot NearestStructure;

        /// <summary>Nearest reachable non-disabled loot drop.</summary>
        public readonly PolicyContactSlot NearestLoot;

        /// <summary>Nearest reachable non-disabled repair pickup.</summary>
        public readonly PolicyContactSlot NearestRepair;

        /// <summary>Nearest reachable non-disabled objective.</summary>
        public readonly PolicyContactSlot NearestObjective;

        /// <summary>Nearest non-disabled ordnance threat.</summary>
        public readonly PolicyContactSlot NearestOrdnance;

        /// <summary>Nearest non-disabled allied combatant.</summary>
        public readonly PolicyContactSlot NearestAlly;

        private PolicySenseCache(
            in PolicyContactSlot nearestHostile,
            in PolicyContactSlot bestHostile,
            in PolicyContactSlot nearestStructure,
            in PolicyContactSlot nearestLoot,
            in PolicyContactSlot nearestRepair,
            in PolicyContactSlot nearestObjective,
            in PolicyContactSlot nearestOrdnance,
            in PolicyContactSlot nearestAlly)
        {
            NearestHostile = nearestHostile;
            BestHostile = bestHostile;
            NearestStructure = nearestStructure;
            NearestLoot = nearestLoot;
            NearestRepair = nearestRepair;
            NearestObjective = nearestObjective;
            NearestOrdnance = nearestOrdnance;
            NearestAlly = nearestAlly;
        }

        /// <summary>
        /// Builds a <see cref="PolicySenseCache"/> in one linear pass over <see cref="EinheriObservation.Contacts"/>.
        /// </summary>
        public static PolicySenseCache Build(in EinheriObservation obs)
        {
            return BuildInternal(in obs, hasSuppression: false, default);
        }

        internal static PolicySenseCache Build(in EinheriObservation obs, in BuiltinBrains.BlockedHandleMemory blocked)
        {
            return BuildInternal(in obs, hasSuppression: true, in blocked);
        }

        private static PolicySenseCache BuildInternal(
            in EinheriObservation obs,
            bool hasSuppression,
            in BuiltinBrains.BlockedHandleMemory blocked)
        {
            bool hasNearestHostile = false;
            EinheriContact nearestHostile = default;
            float nearestHostileDist = float.PositiveInfinity;

            bool hasBestHostile = false;
            EinheriContact bestHostile = default;
            float bestHostileDist = float.PositiveInfinity;
            float bestHostileScore = float.NegativeInfinity;

            bool hasStruct = false;
            EinheriContact nearestStruct = default;
            float nearestStructDist = float.PositiveInfinity;

            bool hasLoot = false;
            EinheriContact nearestLoot = default;
            float nearestLootDist = float.PositiveInfinity;

            bool hasRepair = false;
            EinheriContact nearestRepair = default;
            float nearestRepairDist = float.PositiveInfinity;

            bool hasObj = false;
            EinheriContact nearestObj = default;
            float nearestObjDist = float.PositiveInfinity;

            bool hasOrd = false;
            EinheriContact nearestOrd = default;
            float nearestOrdDist = float.PositiveInfinity;

            bool hasAlly = false;
            EinheriContact nearestAlly = default;
            float nearestAllyDist = float.PositiveInfinity;

            Vector3 selfPos = obs.Self.Position;
            IEinheriMotionModel? motion = obs.Motion;
            ReadOnlySpan<EinheriContact> contacts = obs.Contacts;

            for (int i = 0; i < contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref contacts[i];
                if (c.IsDisabled)
                {
                    continue;
                }

                bool suppressed = hasSuppression && blocked.IsSuppressed(c.HandleId);
                float dist = Vector3.Distance(selfPos, c.Position);
                if (!float.IsFinite(dist))
                {
                    continue;
                }

                switch (c.Kind)
                {
                    case EinheriContactKind.HostileCombatant:
                    {
                        if (suppressed ||
                            !c.CanEngage ||
                            c.IsDisabled ||
                            (c.Flags & EinheriContactFlags.BearingOnly) != 0)
                        {
                            break;
                        }
                        if (dist < nearestHostileDist)
                        {
                            hasNearestHostile = true;
                            nearestHostile = c;
                            nearestHostileDist = dist;
                        }

                        if (c.IsLiveSensed)
                        {
                            float uncertaintyPenalty = float.IsFinite(c.PositionUncertaintyM)
                                ? MathF.Min(1.5f, c.PositionUncertaintyM * 0.02f)
                                : 1.5f;
                            float healthTerm = 1f - UtilityCurves.Clamp01(c.HealthRatio);
                            float score = c.ThreatScore * 1.6f
                                + healthTerm * 1.2f
                                + (c.HasLineOfSight ? 0.8f : 0f)
                                + ((c.Flags & EinheriContactFlags.IsPriority) != 0 ? 1.5f : 0f)
                                - uncertaintyPenalty
                                - dist * 0.008f;
                            if (float.IsFinite(score) && score > bestHostileScore)
                            {
                                hasBestHostile = true;
                                bestHostile = c;
                                bestHostileDist = dist;
                                bestHostileScore = score;
                            }
                        }
                        break;
                    }

                    case EinheriContactKind.Structure:
                    {
                        if (suppressed)
                        {
                            break;
                        }
                        if (dist < nearestStructDist)
                        {
                            hasStruct = true;
                            nearestStruct = c;
                            nearestStructDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.LootDrop:
                    {
                        if (suppressed || c.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            break;
                        }
                        if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                        {
                            break;
                        }
                        // Prefer positive-value loot over zero-value wrecks when both exist;
                        // only fall back to <=0 value if no positive-value loot has been seen.
                        bool cPositive = c.ValueScore > 0f;
                        bool curPositive = hasLoot && nearestLoot.ValueScore > 0f;
                        if (!hasLoot || (cPositive && !curPositive) || (cPositive == curPositive && dist < nearestLootDist))
                        {
                            hasLoot = true;
                            nearestLoot = c;
                            nearestLootDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.RepairPickup:
                    {
                        if (suppressed || c.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            break;
                        }
                        if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                        {
                            break;
                        }
                        if (dist < nearestRepairDist)
                        {
                            hasRepair = true;
                            nearestRepair = c;
                            nearestRepairDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.Objective:
                    {
                        if (suppressed || c.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            break;
                        }
                        if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                        {
                            break;
                        }
                        if (dist < nearestObjDist)
                        {
                            hasObj = true;
                            nearestObj = c;
                            nearestObjDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.OrdnanceThreat:
                    {
                        if (dist < nearestOrdDist)
                        {
                            hasOrd = true;
                            nearestOrd = c;
                            nearestOrdDist = dist;
                        }
                        break;
                    }

                    case EinheriContactKind.AlliedCombatant:
                    {
                        if (dist < nearestAllyDist)
                        {
                            hasAlly = true;
                            nearestAlly = c;
                            nearestAllyDist = dist;
                        }
                        break;
                    }
                }
            }

            PolicyContactSlot slotNearestHostile = hasNearestHostile
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestHostile, nearestHostileDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotBestHostile = hasBestHostile
                ? PolicyContactSlot.FromContact(in obs.Self, in bestHostile, bestHostileDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotStruct = hasStruct
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestStruct, nearestStructDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotLoot = hasLoot
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestLoot, nearestLootDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotRepair = hasRepair
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestRepair, nearestRepairDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotObj = hasObj
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestObj, nearestObjDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotOrd = hasOrd
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestOrd, nearestOrdDist)
                : PolicyContactSlot.Missing;
            PolicyContactSlot slotAlly = hasAlly
                ? PolicyContactSlot.FromContact(in obs.Self, in nearestAlly, nearestAllyDist)
                : PolicyContactSlot.Missing;

            return new PolicySenseCache(
                in slotNearestHostile,
                in slotBestHostile,
                in slotStruct,
                in slotLoot,
                in slotRepair,
                in slotObj,
                in slotOrd,
                in slotAlly);
        }

        /// <summary>
        /// Resolves a specific non-disabled contact by <paramref name="pinnedHandle"/> in <paramref name="obs"/>.
        /// </summary>
        public static PolicyContactSlot ResolvePinned(in EinheriObservation obs, ulong pinnedHandle)
        {
            if (pinnedHandle == 0UL)
            {
                return PolicyContactSlot.Missing;
            }

            ReadOnlySpan<EinheriContact> contacts = obs.Contacts;
            for (int i = 0; i < contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref contacts[i];
                if (c.HandleId == pinnedHandle && !c.IsDisabled)
                {
                    float dist = Vector3.Distance(obs.Self.Position, c.Position);
                    return PolicyContactSlot.FromContact(in obs.Self, in c, dist);
                }
            }
            return PolicyContactSlot.Missing;
        }
    }

    /// <summary>
    /// Zero-allocation evaluation context passed to <see cref="PolicyExpressionVm.Evaluate"/>.
    /// </summary>
    public readonly ref struct PolicyEvalContext
    {
        /// <summary>Current world observation.</summary>
        public readonly EinheriObservation Observation;

        /// <summary>Precomputed contact-slot sense cache.</summary>
        public readonly PolicySenseCache Sense;

        /// <summary>Resolved slot for <c>pinned_target.*</c> within the enclosing branch.</summary>
        public readonly PolicyContactSlot PinnedTarget;

        /// <summary>Precomputed topological policy variable values.</summary>
        public readonly ReadOnlySpan<float> Vars;

        /// <summary>Bitmask of currently active branch indices.</summary>
        public readonly ulong ActiveBranchMask;

        /// <summary>Simulated elapsed seconds within the active Hamr command window.</summary>
        public readonly float WindowElapsedSec;

        /// <summary>Simulated remaining seconds within the active Hamr command window.</summary>
        public readonly float WindowRemainingSec;

        /// <summary>Initializes a <see cref="PolicyEvalContext"/>.</summary>
        public PolicyEvalContext(
            in EinheriObservation observation,
            in PolicySenseCache sense,
            in PolicyContactSlot pinnedTarget,
            ReadOnlySpan<float> vars,
            ulong activeBranchMask,
            float windowElapsedSec = 0f,
            float windowRemainingSec = 0f)
        {
            Observation = observation;
            Sense = sense;
            PinnedTarget = pinnedTarget;
            Vars = vars;
            ActiveBranchMask = activeBranchMask;
            WindowElapsedSec = windowElapsedSec;
            WindowRemainingSec = windowRemainingSec;
        }
    }

    /// <summary>
    /// Total, NaN-safe, zero-allocation stack VM evaluating <see cref="CompiledExpression"/> bytecode.
    /// </summary>
    public static class PolicyExpressionVm
    {
        /// <summary>
        /// Converts a scalar float to a deterministic truth value, treating <c>NaN</c>, infinities, and <c>+-0</c> as false.
        /// </summary>
        public static bool ToBool(float v) => float.IsFinite(v) && v != 0f;

        /// <summary>
        /// Evaluates <paramref name="expr"/> to a deterministic boolean using <see cref="ToBool"/>.
        /// </summary>
        public static bool EvaluateBool(in CompiledExpression expr, in PolicyEvalContext ctx)
        {
            return ToBool(Evaluate(in expr, in ctx));
        }

        /// <summary>
        /// Evaluates <paramref name="expr"/> and coerces any non-finite result to <c>0f</c> at finite numeric output seams.
        /// </summary>
        public static float EvaluateFinite(in CompiledExpression expr, in PolicyEvalContext ctx)
            => SanitizeFinite(Evaluate(in expr, in ctx));

        /// <summary>
        /// Evaluates <paramref name="expr"/> over <paramref name="ctx"/> using a 32-float <c>stackalloc</c> stack.
        /// Preserves IEEE-754 <c>NaN</c>/non-finite propagation so comparisons and hysteresis gates fail closed;
        /// use <see cref="EvaluateFinite"/> when a finite scalar output is required.
        /// </summary>
        public static float Evaluate(in CompiledExpression expr, in PolicyEvalContext ctx)
        {
            PolicyOp[] ops = expr.Ops;
            if (ops == null || ops.Length == 0)
            {
                return 0f;
            }

            Span<float> stack = stackalloc float[PolicyExpressionCompiler.MaxStackDepth];
            int sp = 0;

            for (int i = 0; i < ops.Length; i++)
            {
                ref readonly PolicyOp op = ref ops[i];
                switch (op.Op)
                {
                    case PolicyOpCode.PushConst:
                        if (sp >= stack.Length) return 0f;
                        stack[sp++] = op.FloatArg;
                        break;

                    case PolicyOpCode.LoadSensor:
                        if (sp >= stack.Length) return 0f;
                        stack[sp++] = ReadSensor((PolicySensorId)op.ArgA, in ctx);
                        break;

                    case PolicyOpCode.LoadVar:
                        if (sp >= stack.Length) return 0f;
                        stack[sp++] = op.ArgA < (uint)ctx.Vars.Length
                            ? ctx.Vars[op.ArgA]
                            : 0f;
                        break;

                    case PolicyOpCode.IsBranchActive:
                        if (sp >= stack.Length) return 0f;
                        stack[sp++] = op.ArgA < 64 && (ctx.ActiveBranchMask & (1UL << op.ArgA)) != 0UL ? 1f : 0f;
                        break;

                    case PolicyOpCode.Add:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = a + b;
                        break;
                    }

                    case PolicyOpCode.Sub:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = a - b;
                        break;
                    }

                    case PolicyOpCode.Mul:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = a * b;
                        break;
                    }

                    case PolicyOpCode.DivSafe:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(b) || MathF.Abs(b) < 1e-6f)
                            ? 0f
                            : (a / b);
                        break;
                    }

                    case PolicyOpCode.ModSafe:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(b) || MathF.Abs(b) < 1e-6f)
                            ? 0f
                            : (a % b);
                        break;
                    }

                    case PolicyOpCode.Neg:
                    {
                        if (sp < 1) return 0f;
                        stack[sp - 1] = -stack[sp - 1];
                        break;
                    }

                    case PolicyOpCode.Not:
                    {
                        if (sp < 1) return 0f;
                        stack[sp - 1] = ToBool(stack[sp - 1]) ? 0f : 1f;
                        break;
                    }

                    case PolicyOpCode.Lt:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b) && a < b) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Le:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b) && a <= b) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Gt:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b) && a > b) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Ge:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b) && a >= b) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Eq:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b) && a == b) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Ne:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b) && a != b) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.And:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (ToBool(a) && ToBool(b)) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Or:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (ToBool(a) || ToBool(b)) ? 1f : 0f;
                        break;
                    }

                    case PolicyOpCode.Select:
                    {
                        if (sp < 3) return 0f;
                        float falseVal = stack[--sp];
                        float trueVal = stack[--sp];
                        float cond = stack[sp - 1];
                        stack[sp - 1] = ToBool(cond) ? trueVal : falseVal;
                        break;
                    }

                    case PolicyOpCode.FnMin:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b)) ? MathF.Min(a, b) : float.NaN;
                        break;
                    }

                    case PolicyOpCode.FnMax:
                    {
                        if (sp < 2) return 0f;
                        float b = stack[--sp];
                        float a = stack[sp - 1];
                        stack[sp - 1] = (float.IsFinite(a) && float.IsFinite(b)) ? MathF.Max(a, b) : float.NaN;
                        break;
                    }

                    case PolicyOpCode.FnAbs:
                    {
                        if (sp < 1) return 0f;
                        float a = stack[sp - 1];
                        stack[sp - 1] = float.IsFinite(a) ? MathF.Abs(a) : float.NaN;
                        break;
                    }

                    case PolicyOpCode.FnClamp:
                    {
                        if (sp < 3) return 0f;
                        float hi = stack[--sp];
                        float lo = stack[--sp];
                        float x = stack[sp - 1];
                        if (!float.IsFinite(x) || !float.IsFinite(lo) || !float.IsFinite(hi))
                        {
                            stack[sp - 1] = float.NaN;
                        }
                        else
                        {
                            if (lo > hi)
                            {
                                float tmp = lo;
                                lo = hi;
                                hi = tmp;
                            }
                            stack[sp - 1] = x < lo ? lo : (x > hi ? hi : x);
                        }
                        break;
                    }

                    case PolicyOpCode.FnClamp01:
                    {
                        if (sp < 1) return 0f;
                        float x = stack[sp - 1];
                        stack[sp - 1] = float.IsFinite(x) ? UtilityCurves.Clamp01(x) : float.NaN;
                        break;
                    }

                    case PolicyOpCode.FnSqrtSafe:
                    {
                        if (sp < 1) return 0f;
                        float x = stack[sp - 1];
                        if (!float.IsFinite(x))
                        {
                            stack[sp - 1] = float.NaN;
                        }
                        else
                        {
                            stack[sp - 1] = x <= 0f ? 0f : MathF.Sqrt(x);
                        }
                        break;
                    }

                    case PolicyOpCode.FnNorm:
                    {
                        if (sp < 3) return 0f;
                        float max = stack[--sp];
                        float min = stack[--sp];
                        float x = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(x) || !float.IsFinite(min) || !float.IsFinite(max))
                            ? float.NaN
                            : UtilityCurves.Normalize(x, min, max);
                        break;
                    }

                    case PolicyOpCode.FnInvNorm:
                    {
                        if (sp < 3) return 0f;
                        float max = stack[--sp];
                        float min = stack[--sp];
                        float x = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(x) || !float.IsFinite(min) || !float.IsFinite(max))
                            ? float.NaN
                            : UtilityCurves.Clamp01(1f - UtilityCurves.Normalize(x, min, max));
                        break;
                    }

                    case PolicyOpCode.FnQuad:
                    {
                        if (sp < 2) return 0f;
                        float exp = stack[--sp];
                        float x = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(x) || !float.IsFinite(exp))
                            ? float.NaN
                            : UtilityCurves.Quadratic(x, exp);
                        break;
                    }

                    case PolicyOpCode.FnLogistic:
                    {
                        if (sp < 3) return 0f;
                        float m = stack[--sp];
                        float k = stack[--sp];
                        float x = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(x) || !float.IsFinite(k) || !float.IsFinite(m))
                            ? float.NaN
                            : UtilityCurves.Logistic(x, k, m);
                        break;
                    }

                    case PolicyOpCode.FnSmoothstep:
                    {
                        if (sp < 3) return 0f;
                        float edge1 = stack[--sp];
                        float edge0 = stack[--sp];
                        float x = stack[sp - 1];
                        stack[sp - 1] = (!float.IsFinite(x) || !float.IsFinite(edge0) || !float.IsFinite(edge1))
                            ? float.NaN
                            : UtilityCurves.Smoothstep(UtilityCurves.Normalize(x, edge0, edge1));
                        break;
                    }

                    case PolicyOpCode.QueryHostilesWithin:
                    {
                        if (sp < 1) return 0f;
                        stack[sp - 1] = CountWithin(in ctx, QueryFilter.Hostiles, stack[sp - 1]);
                        break;
                    }

                    case PolicyOpCode.QueryThreatsWithin:
                    {
                        if (sp < 1) return 0f;
                        stack[sp - 1] = CountWithin(in ctx, QueryFilter.Threats, stack[sp - 1]);
                        break;
                    }

                    case PolicyOpCode.QueryAlliesWithin:
                    {
                        if (sp < 1) return 0f;
                        stack[sp - 1] = CountWithin(in ctx, QueryFilter.Allies, stack[sp - 1]);
                        break;
                    }

                    case PolicyOpCode.QueryLootWithin:
                    {
                        if (sp < 1) return 0f;
                        stack[sp - 1] = CountWithin(in ctx, QueryFilter.Loot, stack[sp - 1]);
                        break;
                    }

                    case PolicyOpCode.QueryDistTo2D:
                    {
                        if (sp < 2) return 0f;
                        float z = stack[--sp];
                        float x = stack[sp - 1];
                        float sx = ctx.Observation.Self.Position.X;
                        float sz = ctx.Observation.Self.Position.Z;
                        if (!float.IsFinite(x) || !float.IsFinite(z) || !float.IsFinite(sx) || !float.IsFinite(sz))
                        {
                            stack[sp - 1] = float.NaN;
                        }
                        else
                        {
                            float dx = x - sx;
                            float dz = z - sz;
                            stack[sp - 1] = MathF.Sqrt(dx * dx + dz * dz);
                        }
                        break;
                    }

                    case PolicyOpCode.QueryDistTo3D:
                    {
                        if (sp < 3) return 0f;
                        float z = stack[--sp];
                        float y = stack[--sp];
                        float x = stack[sp - 1];
                        Vector3 selfPos = ctx.Observation.Self.Position;
                        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) ||
                            !float.IsFinite(selfPos.X) || !float.IsFinite(selfPos.Y) || !float.IsFinite(selfPos.Z))
                        {
                            stack[sp - 1] = float.NaN;
                        }
                        else
                        {
                            stack[sp - 1] = Vector3.Distance(selfPos, new Vector3(x, y, z));
                        }
                        break;
                    }

                    default:
                        return 0f;
                }
            }

            return sp == 1 ? stack[0] : 0f;
        }

        private enum QueryFilter : byte
        {
            Hostiles,
            Threats,
            Allies,
            Loot
        }

        private static float CountWithin(in PolicyEvalContext ctx, QueryFilter filter, float radius)
        {
            if (!float.IsFinite(radius) || radius < 0f)
            {
                return 0f;
            }

            float rSq = radius * radius;
            if (!float.IsFinite(rSq))
            {
                rSq = float.MaxValue;
            }

            Vector3 selfPos = ctx.Observation.Self.Position;
            ReadOnlySpan<EinheriContact> contacts = ctx.Observation.Contacts;
            int count = 0;

            for (int i = 0; i < contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref contacts[i];
                if (c.IsDisabled)
                {
                    continue;
                }

                bool matches;
                switch (filter)
                {
                    case QueryFilter.Hostiles:
                        matches = c.Kind == EinheriContactKind.HostileCombatant
                            && c.CanEngage
                            && (c.Flags & EinheriContactFlags.BearingOnly) == 0;
                        break;
                    case QueryFilter.Threats:
                        matches = (c.Flags & EinheriContactFlags.BearingOnly) == 0
                            && ((c.Kind == EinheriContactKind.HostileCombatant && c.CanEngage)
                                || c.Kind == EinheriContactKind.OrdnanceThreat
                                || (c.Flags & EinheriContactFlags.IsThreatening) != 0);
                        break;
                    case QueryFilter.Allies:
                        matches = c.Kind == EinheriContactKind.AlliedCombatant;
                        break;
                    case QueryFilter.Loot:
                        matches = c.Kind == EinheriContactKind.LootDrop;
                        break;
                    default:
                        matches = false;
                        break;
                }

                if (!matches)
                {
                    continue;
                }

                float distSq = Vector3.DistanceSquared(selfPos, c.Position);
                if (float.IsFinite(distSq) && distSq <= rSq)
                {
                    count++;
                }
            }

            return count;
        }

        private static float ReadSensor(PolicySensorId id, in PolicyEvalContext ctx)
        {
            ref readonly EinheriSelfState self = ref ctx.Observation.Self;
            switch (id)
            {
                case PolicySensorId.SelfHealth: return self.HealthRatio;
                case PolicySensorId.SelfShield: return self.ShieldOrArmorRatio;
                case PolicySensorId.SelfHeat: return self.HeatOrResourceLoad;
                case PolicySensorId.SelfSpeed: return self.Velocity.Length();
                case PolicySensorId.SelfSpeedRatio:
                {
                    float speed = self.Velocity.Length();
                    if (!float.IsFinite(speed))
                    {
                        return speed;
                    }
                    float maxSpeed = self.MaxSpeed;
                    if (!float.IsFinite(maxSpeed) || maxSpeed <= 1e-6f)
                    {
                        return 0f;
                    }
                    return speed / maxSpeed;
                }
                case PolicySensorId.SelfCanFire: return self.CanFire ? 1f : 0f;
                case PolicySensorId.SelfMaxRange: return self.MaxWeaponRange;
                case PolicySensorId.SelfPreferredRange: return self.PreferredRange;
                case PolicySensorId.SelfX: return self.Position.X;
                case PolicySensorId.SelfY: return self.Position.Y;
                case PolicySensorId.SelfZ: return self.Position.Z;

                case PolicySensorId.ZoneActive: return ctx.Observation.Zone.HasActiveZone ? 1f : 0f;
                case PolicySensorId.ZoneDistToEdge: return ctx.Observation.Zone.SignedDistanceToEdge;
                case PolicySensorId.ZoneUrgency: return ctx.Observation.Zone.Urgency;

                case PolicySensorId.WindowElapsed: return ctx.WindowElapsedSec;
                case PolicySensorId.WindowRemaining: return ctx.WindowRemainingSec;
                case PolicySensorId.SimTime: return ctx.Observation.Tick.ElapsedTimeSec;

                case PolicySensorId.FeedbackCompleted:
                    return ctx.Observation.LastFeedback.Status == EinheriIntentStatus.Completed ? 1f : 0f;
                case PolicySensorId.FeedbackBlocked:
                    return ctx.Observation.LastFeedback.Status == EinheriIntentStatus.Blocked ? 1f : 0f;
                case PolicySensorId.FeedbackInvalidHandle:
                    return ctx.Observation.LastFeedback.Status == EinheriIntentStatus.InvalidHandle ? 1f : 0f;
                case PolicySensorId.FeedbackTerminal:
                    return ctx.Observation.LastFeedback.IsTerminal ? 1f : 0f;
                case PolicySensorId.FeedbackAge:
                    return ctx.Observation.LastFeedback.AgeSec;
                case PolicySensorId.FeedbackBlockerDist:
                    return ctx.Observation.LastFeedback.BlockerDistanceM;
            }

            int rawId = (int)id;
            const int baseContactId = (int)PolicySensorId.NearestHostileExists;
            if (rawId >= baseContactId && rawId <= (int)PolicySensorId.PinnedTargetUncertainty)
            {
                int rel = rawId - baseContactId;
                int slotIdx = rel / 11;
                int propIdx = rel % 11;

                switch (slotIdx)
                {
                    case 0: return ReadSlotProp(in ctx.Sense.NearestHostile, propIdx);
                    case 1: return ReadSlotProp(in ctx.Sense.BestHostile, propIdx);
                    case 2: return ReadSlotProp(in ctx.Sense.NearestStructure, propIdx);
                    case 3: return ReadSlotProp(in ctx.Sense.NearestLoot, propIdx);
                    case 4: return ReadSlotProp(in ctx.Sense.NearestRepair, propIdx);
                    case 5: return ReadSlotProp(in ctx.Sense.NearestObjective, propIdx);
                    case 6: return ReadSlotProp(in ctx.Sense.NearestOrdnance, propIdx);
                    case 7: return ReadSlotProp(in ctx.Sense.NearestAlly, propIdx);
                    case 8: return ReadSlotProp(in ctx.PinnedTarget, propIdx);
                }
            }

            return 0f;
        }

        private static float ReadSlotProp(in PolicyContactSlot slot, int propIdx)
        {
            switch (propIdx)
            {
                case 0: return slot.Exists ? 1f : 0f;
                case 1: return slot.Exists ? slot.Dist : PolicyContactSlot.MissingDist;
                case 2: return slot.Exists ? slot.Health : 0f;
                case 3: return slot.Exists ? slot.Threat : 0f;
                case 4: return slot.Exists ? slot.Value : 0f;
                case 5: return slot.Exists && slot.HasLos ? 1f : 0f;
                case 6: return slot.Exists && slot.CanEngage ? 1f : 0f;
                case 7: return slot.Exists && slot.IsLive ? 1f : 0f;
                case 8: return slot.Exists && slot.IsThreatening ? 1f : 0f;
                case 9: return slot.Exists ? slot.ClosingSpeed : 0f;
                case 10: return slot.Exists ? slot.Uncertainty : PolicyContactSlot.MissingUncertainty;
                default: return 0f;
            }
        }

        private static float SanitizeFinite(float v) => float.IsFinite(v) ? v : 0f;
    }

    /// <summary>
    /// Compiles policy and <c>break_when</c> DSL expressions into bounded <see cref="CompiledExpression"/> bytecode.
    /// </summary>
    public static class PolicyExpressionCompiler
    {
        /// <summary>Maximum allowed expression length in characters.</summary>
        public const int MaxExprLen = 512;

        /// <summary>Maximum allowed bytecode operations per expression.</summary>
        public const int MaxOpsPerExpr = 64;

        /// <summary>Maximum evaluation stack depth per expression.</summary>
        public const int MaxStackDepth = 32;

        /// <summary>Maximum declared <c>vars</c> in a policy.</summary>
        public const int MaxVars = 16;

        /// <summary>Maximum total branches in a policy tree.</summary>
        public const int MaxBranches = 16;

        /// <summary>Maximum branch nesting depth in a policy tree.</summary>
        public const int MaxNestingDepth = 4;

        /// <summary>Maximum <c>break_when</c> rules per Hamr command.</summary>
        public const int MaxBreakRules = 8;

        private const int MaxParserDepth = 32;

        private enum TokenKind : byte
        {
            Eof = 0,
            Number = 1,
            Ident = 2,
            String = 3,
            LParen = 4,
            RParen = 5,
            Comma = 6,
            Dot = 7,
            Question = 8,
            Colon = 9,
            Plus = 10,
            Minus = 11,
            Star = 12,
            Slash = 13,
            Percent = 14,
            Bang = 15,
            Lt = 16,
            Le = 17,
            Gt = 18,
            Ge = 19,
            Eq = 20,
            Ne = 21,
            And = 22,
            Or = 23,
            KwNot = 24,
            KwIf = 25,
            KwElse = 26
        }

        private readonly struct Token
        {
            public readonly TokenKind Kind;
            public readonly int Start;
            public readonly int Length;
            public readonly float Number;
            public readonly string Text;

            public Token(TokenKind kind, int start, int length, float number = 0f, string text = "")
            {
                Kind = kind;
                Start = start;
                Length = length;
                Number = number;
                Text = text;
            }
        }

        internal readonly struct CompileOptions
        {
            public readonly bool PolicyMode;
            public readonly bool AllowPinnedTarget;
            public readonly IReadOnlyDictionary<string, byte>? VarIndices;
            public readonly IReadOnlyDictionary<string, byte>? BranchIndices;

            public CompileOptions(
                bool policyMode,
                bool allowPinnedTarget,
                IReadOnlyDictionary<string, byte>? varIndices,
                IReadOnlyDictionary<string, byte>? branchIndices)
            {
                PolicyMode = policyMode;
                AllowPinnedTarget = allowPinnedTarget;
                VarIndices = varIndices;
                BranchIndices = branchIndices;
            }
        }

        /// <summary>
        /// Compiles a standalone expression (e.g., for Hamr <c>break_when</c>), disallowing policy-only
        /// constructs (<c>in_branch(...)</c>, <c>pinned_target.*</c>, and policy <c>vars</c>).
        /// </summary>
        public static bool TryCompileStandalone(
            string? source,
            out CompiledExpression expr,
            out PolicyCompileError error,
            string scope = "break_when")
        {
            var opts = new CompileOptions(
                policyMode: false,
                allowPinnedTarget: false,
                varIndices: null,
                branchIndices: null);
            return TryCompileInternal(source, in opts, scope, out expr, out error, referencedVars: null);
        }

        internal static bool TryCompileInternal(
            string? source,
            in CompileOptions options,
            string scope,
            out CompiledExpression expr,
            out PolicyCompileError error,
            List<byte>? referencedVars)
        {
            expr = default;
            if (string.IsNullOrWhiteSpace(source))
            {
                error = new PolicyCompileError("Expression cannot be empty.", scope, 0);
                return false;
            }

            string text = source!;
            if (text.Length > MaxExprLen)
            {
                error = new PolicyCompileError(
                    $"Expression length {text.Length} exceeds limit {MaxExprLen}.",
                    scope,
                    MaxExprLen);
                return false;
            }

            if (!Tokenize(text, scope, out List<Token> tokens, out error))
            {
                return false;
            }

            var parser = new Parser(tokens, in options, scope, referencedVars);
            if (!parser.ParseAll(out PolicyOp[] ops, out byte maxStack, out bool usesPinned, out error))
            {
                return false;
            }

            expr = new CompiledExpression(ops, maxStack, usesPinned);
            error = default;
            return true;
        }

        internal static bool IsValidIdentifier(string? name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }
            string s = name!;
            char c0 = s[0];
            if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= 'A' && c0 <= 'Z') || c0 == '_'))
            {
                return false;
            }
            for (int i = 1; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'))
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool IsReservedKeywordOrNamespace(string name)
        {
            switch (name)
            {
                case "true":
                case "false":
                case "True":
                case "False":
                case "and":
                case "or":
                case "not":
                case "if":
                case "else":
                case "self":
                case "zone":
                case "window":
                case "sim":
                case "feedback":
                case "nearest_hostile":
                case "best_hostile":
                case "nearest_structure":
                case "nearest_loot":
                case "nearest_repair":
                case "nearest_objective":
                case "nearest_ordnance":
                case "nearest_ally":
                case "pinned_target":
                case "in_branch":
                case "min":
                case "max":
                case "abs":
                case "clamp":
                case "clamp01":
                case "sqrt":
                case "linear":
                case "norm":
                case "inv_linear":
                case "quad":
                case "logistic":
                case "smoothstep":
                case "hostiles_within":
                case "threats_within":
                case "allies_within":
                case "loot_within":
                case "dist_to":
                case "dist_to_3d":
                    return true;
                default:
                    return false;
            }
        }

        private static bool Tokenize(
            string text,
            string scope,
            out List<Token> tokens,
            out PolicyCompileError error)
        {
            tokens = new List<Token>(32);
            int i = 0;
            int n = text.Length;

            while (i < n)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                // Number literal: digits or .digits
                if ((c >= '0' && c <= '9') || (c == '.' && i + 1 < n && text[i + 1] >= '0' && text[i + 1] <= '9'))
                {
                    int start = i;
                    bool sawDot = false;
                    if (c == '.')
                    {
                        sawDot = true;
                        i++;
                    }
                    while (i < n && text[i] >= '0' && text[i] <= '9')
                    {
                        i++;
                    }
                    if (!sawDot && i < n && text[i] == '.')
                    {
                        sawDot = true;
                        i++;
                        while (i < n && text[i] >= '0' && text[i] <= '9')
                        {
                            i++;
                        }
                    }
                    if (i < n && (text[i] == 'e' || text[i] == 'E'))
                    {
                        i++;
                        if (i < n && (text[i] == '+' || text[i] == '-'))
                        {
                            i++;
                        }
                        if (i >= n || text[i] < '0' || text[i] > '9')
                        {
                            error = new PolicyCompileError("Malformed numeric exponent.", scope, start);
                            return false;
                        }
                        while (i < n && text[i] >= '0' && text[i] <= '9')
                        {
                            i++;
                        }
                    }

                    // Reject trailing identifier characters glued to number (e.g., 123abc)
                    if (i < n && ((text[i] >= 'a' && text[i] <= 'z') || (text[i] >= 'A' && text[i] <= 'Z') || text[i] == '_'))
                    {
                        error = new PolicyCompileError("Invalid numeric literal suffix.", scope, start);
                        return false;
                    }

                    string slice = text.Substring(start, i - start);
                    if (!float.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out float val) ||
                        !float.IsFinite(val))
                    {
                        error = new PolicyCompileError($"Numeric literal '{slice}' is out of finite range.", scope, start);
                        return false;
                    }

                    tokens.Add(new Token(TokenKind.Number, start, i - start, val));
                    continue;
                }

                // Identifier
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_')
                {
                    int start = i;
                    i++;
                    while (i < n && ((text[i] >= 'a' && text[i] <= 'z') || (text[i] >= 'A' && text[i] <= 'Z') || (text[i] >= '0' && text[i] <= '9') || text[i] == '_'))
                    {
                        i++;
                    }
                    string ident = text.Substring(start, i - start);
                    switch (ident)
                    {
                        case "and":
                            tokens.Add(new Token(TokenKind.And, start, i - start, 0f, ident));
                            break;
                        case "or":
                            tokens.Add(new Token(TokenKind.Or, start, i - start, 0f, ident));
                            break;
                        case "not":
                            tokens.Add(new Token(TokenKind.KwNot, start, i - start, 0f, ident));
                            break;
                        case "if":
                            tokens.Add(new Token(TokenKind.KwIf, start, i - start, 0f, ident));
                            break;
                        case "else":
                            tokens.Add(new Token(TokenKind.KwElse, start, i - start, 0f, ident));
                            break;
                        case "True":
                            tokens.Add(new Token(TokenKind.Ident, start, i - start, 0f, "true"));
                            break;
                        case "False":
                            tokens.Add(new Token(TokenKind.Ident, start, i - start, 0f, "false"));
                            break;
                        default:
                            tokens.Add(new Token(TokenKind.Ident, start, i - start, 0f, ident));
                            break;
                    }
                    continue;
                }

                // String literal ('...' or "...")
                if (c == '\'' || c == '"')
                {
                    char quote = c;
                    int start = i;
                    i++;
                    var sb = new System.Text.StringBuilder();
                    bool closed = false;
                    while (i < n)
                    {
                        char sc = text[i];
                        if (sc == '\\')
                        {
                            i++;
                            if (i >= n)
                            {
                                break;
                            }
                            sb.Append(text[i]);
                            i++;
                            continue;
                        }
                        if (sc == quote)
                        {
                            closed = true;
                            i++;
                            break;
                        }
                        sb.Append(sc);
                        i++;
                    }
                    if (!closed)
                    {
                        error = new PolicyCompileError("Unterminated string literal.", scope, start);
                        return false;
                    }
                    tokens.Add(new Token(TokenKind.String, start, i - start, 0f, sb.ToString()));
                    continue;
                }

                // Two-character operators
                if (i + 1 < n)
                {
                    char next = text[i + 1];
                    if (c == '<' && next == '=') { tokens.Add(new Token(TokenKind.Le, i, 2)); i += 2; continue; }
                    if (c == '>' && next == '=') { tokens.Add(new Token(TokenKind.Ge, i, 2)); i += 2; continue; }
                    if (c == '=' && next == '=') { tokens.Add(new Token(TokenKind.Eq, i, 2)); i += 2; continue; }
                    if (c == '!' && next == '=') { tokens.Add(new Token(TokenKind.Ne, i, 2)); i += 2; continue; }
                    if (c == '&' && next == '&') { tokens.Add(new Token(TokenKind.And, i, 2)); i += 2; continue; }
                    if (c == '|' && next == '|') { tokens.Add(new Token(TokenKind.Or, i, 2)); i += 2; continue; }
                }

                // Single-character operators/punctuation
                switch (c)
                {
                    case '(': tokens.Add(new Token(TokenKind.LParen, i, 1)); i++; break;
                    case ')': tokens.Add(new Token(TokenKind.RParen, i, 1)); i++; break;
                    case ',': tokens.Add(new Token(TokenKind.Comma, i, 1)); i++; break;
                    case '.': tokens.Add(new Token(TokenKind.Dot, i, 1)); i++; break;
                    case '?': tokens.Add(new Token(TokenKind.Question, i, 1)); i++; break;
                    case ':': tokens.Add(new Token(TokenKind.Colon, i, 1)); i++; break;
                    case '+': tokens.Add(new Token(TokenKind.Plus, i, 1)); i++; break;
                    case '-': tokens.Add(new Token(TokenKind.Minus, i, 1)); i++; break;
                    case '*': tokens.Add(new Token(TokenKind.Star, i, 1)); i++; break;
                    case '/': tokens.Add(new Token(TokenKind.Slash, i, 1)); i++; break;
                    case '%': tokens.Add(new Token(TokenKind.Percent, i, 1)); i++; break;
                    case '!': tokens.Add(new Token(TokenKind.Bang, i, 1)); i++; break;
                    case '<': tokens.Add(new Token(TokenKind.Lt, i, 1)); i++; break;
                    case '>': tokens.Add(new Token(TokenKind.Gt, i, 1)); i++; break;
                    default:
                        error = new PolicyCompileError($"Unexpected character '{c}'.", scope, i);
                        return false;
                }
            }

            tokens.Add(new Token(TokenKind.Eof, n, 0));
            error = default;
            return true;
        }

        private sealed class Parser
        {
            private readonly List<Token> _tokens;
            private readonly CompileOptions _options;
            private readonly string _scope;
            private readonly List<byte>? _referencedVars;
            private readonly List<PolicyOp> _ops = new List<PolicyOp>(16);

            private int _pos;
            private int _depth;
            private int _curStack;
            private byte _maxStack;
            private bool _usesPinned;
            private PolicyCompileError _error;

            public Parser(
                List<Token> tokens,
                in CompileOptions options,
                string scope,
                List<byte>? referencedVars)
            {
                _tokens = tokens;
                _options = options;
                _scope = scope;
                _referencedVars = referencedVars;
            }

            private Token Current => _tokens[_pos];

            public bool ParseAll(
                out PolicyOp[] ops,
                out byte maxStack,
                out bool usesPinned,
                out PolicyCompileError error)
            {
                if (!ParseTernary())
                {
                    ops = Array.Empty<PolicyOp>();
                    maxStack = 0;
                    usesPinned = false;
                    error = _error;
                    return false;
                }

                if (Current.Kind != TokenKind.Eof)
                {
                    ops = Array.Empty<PolicyOp>();
                    maxStack = 0;
                    usesPinned = false;
                    error = new PolicyCompileError("Unexpected trailing token.", _scope, Current.Start);
                    return false;
                }

                if (_ops.Count == 0)
                {
                    ops = Array.Empty<PolicyOp>();
                    maxStack = 0;
                    usesPinned = false;
                    error = new PolicyCompileError("Empty expression.", _scope, 0);
                    return false;
                }

                ops = _ops.ToArray();
                maxStack = _maxStack;
                usesPinned = _usesPinned;
                error = default;
                return true;
            }

            private bool Fail(string msg, int offset)
            {
                if (!_error.HasError)
                {
                    _error = new PolicyCompileError(msg, _scope, offset);
                }
                return false;
            }

            private bool Emit(in PolicyOp op, int pops, int pushes, int offset)
            {
                if (_ops.Count >= MaxOpsPerExpr)
                {
                    return Fail($"Expression exceeds maximum bytecode budget of {MaxOpsPerExpr} ops.", offset);
                }
                _curStack -= pops;
                if (_curStack < 0)
                {
                    return Fail("Internal stack underflow.", offset);
                }
                _curStack += pushes;
                if (_curStack > MaxStackDepth)
                {
                    return Fail($"Expression stack depth exceeds {MaxStackDepth}.", offset);
                }
                if (_curStack > _maxStack)
                {
                    _maxStack = (byte)_curStack;
                }
                _ops.Add(op);
                return true;
            }

            private bool EnterDepth(int offset)
            {
                _depth++;
                if (_depth > MaxParserDepth)
                {
                    return Fail($"Expression nesting exceeds {MaxParserDepth}.", offset);
                }
                return true;
            }

            private void ExitDepth()
            {
                _depth--;
            }

            private bool ParseTernary()
            {
                if (!EnterDepth(Current.Start)) return false;
                try
                {
                    int startOps = _ops.Count;
                    if (!ParseOr()) return false;
                    if (Current.Kind == TokenKind.Question)
                    {
                        int qOff = Current.Start;
                        _pos++;
                        if (!ParseTernary()) return false;
                        if (Current.Kind != TokenKind.Colon)
                        {
                            return Fail("Expected ':' in ternary conditional expression.", Current.Start);
                        }
                        _pos++;
                        if (!ParseTernary()) return false;
                        if (!Emit(new PolicyOp(PolicyOpCode.Select), pops: 3, pushes: 1, qOff)) return false;
                    }
                    else if (Current.Kind == TokenKind.KwIf)
                    {
                        int ifOff = Current.Start;
                        int trueEndOps = _ops.Count;
                        _pos++;
                        if (!ParseOr()) return false;
                        int condEndOps = _ops.Count;
                        if (Current.Kind != TokenKind.KwElse)
                        {
                            return Fail("Expected 'else' in conditional expression.", Current.Start);
                        }
                        _pos++;
                        // Reorder ops from [a, cond] to [cond, a] so bytecode matches (cond ? a : b) byte-for-byte.
                        int trueLen = trueEndOps - startOps;
                        int condLen = condEndOps - trueEndOps;
                        if (trueLen > 0 && condLen > 0)
                        {
                            ReverseOps(_ops, startOps, startOps + trueLen - 1);
                            ReverseOps(_ops, trueEndOps, condEndOps - 1);
                            ReverseOps(_ops, startOps, condEndOps - 1);
                        }
                        if (!ParseTernary()) return false;
                        if (!Emit(new PolicyOp(PolicyOpCode.Select), pops: 3, pushes: 1, ifOff)) return false;
                        if (!RecomputeStackDepth(ifOff)) return false;
                    }
                    return true;
                }
                finally
                {
                    ExitDepth();
                }
            }

            private static void ReverseOps(List<PolicyOp> ops, int lo, int hi)
            {
                while (lo < hi)
                {
                    PolicyOp tmp = ops[lo];
                    ops[lo] = ops[hi];
                    ops[hi] = tmp;
                    lo++;
                    hi--;
                }
            }

            private bool RecomputeStackDepth(int offset)
            {
                int cur = 0;
                int max = 0;
                for (int i = 0; i < _ops.Count; i++)
                {
                    GetOpStackEffect(_ops[i].Op, out int pops, out int pushes);
                    cur -= pops;
                    if (cur < 0)
                    {
                        return Fail("Internal stack underflow.", offset);
                    }
                    cur += pushes;
                    if (cur > MaxStackDepth)
                    {
                        return Fail($"Expression stack depth exceeds {MaxStackDepth}.", offset);
                    }
                    if (cur > max)
                    {
                        max = cur;
                    }
                }
                _curStack = cur;
                _maxStack = (byte)max;
                return true;
            }

            private static void GetOpStackEffect(PolicyOpCode op, out int pops, out int pushes)
            {
                switch (op)
                {
                    case PolicyOpCode.PushConst:
                    case PolicyOpCode.LoadSensor:
                    case PolicyOpCode.LoadVar:
                    case PolicyOpCode.IsBranchActive:
                        pops = 0;
                        pushes = 1;
                        return;

                    case PolicyOpCode.Neg:
                    case PolicyOpCode.Not:
                    case PolicyOpCode.FnAbs:
                    case PolicyOpCode.FnClamp01:
                    case PolicyOpCode.FnSqrtSafe:
                    case PolicyOpCode.QueryHostilesWithin:
                    case PolicyOpCode.QueryThreatsWithin:
                    case PolicyOpCode.QueryAlliesWithin:
                    case PolicyOpCode.QueryLootWithin:
                        pops = 1;
                        pushes = 1;
                        return;

                    case PolicyOpCode.Select:
                    case PolicyOpCode.FnClamp:
                    case PolicyOpCode.FnNorm:
                    case PolicyOpCode.FnInvNorm:
                    case PolicyOpCode.FnLogistic:
                    case PolicyOpCode.FnSmoothstep:
                    case PolicyOpCode.QueryDistTo3D:
                        pops = 3;
                        pushes = 1;
                        return;

                    default:
                        pops = 2;
                        pushes = 1;
                        return;
                }
            }

            private bool ParseOr()
            {
                if (!ParseAnd()) return false;
                while (Current.Kind == TokenKind.Or)
                {
                    int off = Current.Start;
                    _pos++;
                    if (!ParseAnd()) return false;
                    if (!Emit(new PolicyOp(PolicyOpCode.Or), pops: 2, pushes: 1, off)) return false;
                }
                return true;
            }

            private bool ParseAnd()
            {
                if (!ParseNot()) return false;
                while (Current.Kind == TokenKind.And)
                {
                    int off = Current.Start;
                    _pos++;
                    if (!ParseNot()) return false;
                    if (!Emit(new PolicyOp(PolicyOpCode.And), pops: 2, pushes: 1, off)) return false;
                }
                return true;
            }

            private bool ParseNot()
            {
                if (Current.Kind == TokenKind.KwNot)
                {
                    if (!EnterDepth(Current.Start)) return false;
                    try
                    {
                        int off = Current.Start;
                        _pos++;
                        if (!ParseNot()) return false;
                        return Emit(new PolicyOp(PolicyOpCode.Not), pops: 1, pushes: 1, off);
                    }
                    finally
                    {
                        ExitDepth();
                    }
                }
                return ParseEquality();
            }

            private bool ParseEquality()
            {
                if (!ParseRelational()) return false;
                if (Current.Kind == TokenKind.Eq || Current.Kind == TokenKind.Ne)
                {
                    TokenKind kind = Current.Kind;
                    int off = Current.Start;
                    _pos++;
                    if (!ParseRelational()) return false;
                    if (Current.Kind == TokenKind.Eq || Current.Kind == TokenKind.Ne)
                    {
                        return Fail(
                            "Chained equality comparisons (e.g. 'a == b == c') are not supported; combine comparisons explicitly with 'and' / '&&'.",
                            Current.Start);
                    }
                    PolicyOpCode op = kind == TokenKind.Eq ? PolicyOpCode.Eq : PolicyOpCode.Ne;
                    if (!Emit(new PolicyOp(op), pops: 2, pushes: 1, off)) return false;
                }
                return true;
            }

            private bool ParseRelational()
            {
                if (!ParseAdditive()) return false;
                if (Current.Kind == TokenKind.Lt || Current.Kind == TokenKind.Le ||
                    Current.Kind == TokenKind.Gt || Current.Kind == TokenKind.Ge)
                {
                    TokenKind kind = Current.Kind;
                    int off = Current.Start;
                    _pos++;
                    if (!ParseAdditive()) return false;
                    if (Current.Kind == TokenKind.Lt || Current.Kind == TokenKind.Le ||
                        Current.Kind == TokenKind.Gt || Current.Kind == TokenKind.Ge)
                    {
                        return Fail(
                            "Chained relational comparisons (e.g. 'a < b < c') are not supported; combine comparisons explicitly with 'and' / '&&'.",
                            Current.Start);
                    }
                    PolicyOpCode op = kind switch
                    {
                        TokenKind.Lt => PolicyOpCode.Lt,
                        TokenKind.Le => PolicyOpCode.Le,
                        TokenKind.Gt => PolicyOpCode.Gt,
                        _ => PolicyOpCode.Ge
                    };
                    if (!Emit(new PolicyOp(op), pops: 2, pushes: 1, off)) return false;
                }
                return true;
            }

            private bool ParseAdditive()
            {
                if (!ParseMultiplicative()) return false;
                while (Current.Kind == TokenKind.Plus || Current.Kind == TokenKind.Minus)
                {
                    TokenKind kind = Current.Kind;
                    int off = Current.Start;
                    _pos++;
                    if (!ParseMultiplicative()) return false;
                    PolicyOpCode op = kind == TokenKind.Plus ? PolicyOpCode.Add : PolicyOpCode.Sub;
                    if (!Emit(new PolicyOp(op), pops: 2, pushes: 1, off)) return false;
                }
                return true;
            }

            private bool ParseMultiplicative()
            {
                if (!ParseUnary()) return false;
                while (Current.Kind == TokenKind.Star || Current.Kind == TokenKind.Slash || Current.Kind == TokenKind.Percent)
                {
                    TokenKind kind = Current.Kind;
                    int off = Current.Start;
                    _pos++;
                    if (!ParseUnary()) return false;
                    PolicyOpCode op = kind switch
                    {
                        TokenKind.Star => PolicyOpCode.Mul,
                        TokenKind.Slash => PolicyOpCode.DivSafe,
                        _ => PolicyOpCode.ModSafe
                    };
                    if (!Emit(new PolicyOp(op), pops: 2, pushes: 1, off)) return false;
                }
                return true;
            }

            private bool ParseUnary()
            {
                if (!EnterDepth(Current.Start)) return false;
                try
                {
                    if (Current.Kind == TokenKind.Plus)
                    {
                        _pos++;
                        return ParseUnary();
                    }
                    if (Current.Kind == TokenKind.Minus)
                    {
                        int off = Current.Start;
                        _pos++;
                        int beforeCount = _ops.Count;
                        if (!ParseUnary()) return false;
                        // Fold constant unary negation to save op budget.
                        if (_ops.Count == beforeCount + 1 && _ops[beforeCount].Op == PolicyOpCode.PushConst)
                        {
                            float negated = -_ops[beforeCount].FloatArg;
                            _ops[beforeCount] = new PolicyOp(PolicyOpCode.PushConst, floatArg: negated);
                            return true;
                        }
                        return Emit(new PolicyOp(PolicyOpCode.Neg), pops: 1, pushes: 1, off);
                    }
                    if (Current.Kind == TokenKind.Bang)
                    {
                        int off = Current.Start;
                        _pos++;
                        if (!ParseUnary()) return false;
                        return Emit(new PolicyOp(PolicyOpCode.Not), pops: 1, pushes: 1, off);
                    }
                    return ParsePrimary();
                }
                finally
                {
                    ExitDepth();
                }
            }

            private bool ParsePrimary()
            {
                Token tok = Current;
                switch (tok.Kind)
                {
                    case TokenKind.Number:
                        _pos++;
                        return Emit(new PolicyOp(PolicyOpCode.PushConst, floatArg: tok.Number), pops: 0, pushes: 1, tok.Start);

                    case TokenKind.LParen:
                        _pos++;
                        if (!ParseTernary()) return false;
                        if (Current.Kind != TokenKind.RParen)
                        {
                            return Fail("Expected closing ')'.", Current.Start);
                        }
                        _pos++;
                        return true;

                    case TokenKind.String:
                        return Fail("String literals are only allowed as the single argument to in_branch('name').", tok.Start);

                    case TokenKind.Ident:
                        return ParseIdentOrCall();

                    default:
                        return Fail("Expected expression operand.", tok.Start);
                }
            }

            private bool ParseIdentOrCall()
            {
                Token ident = Current;
                _pos++;

                if (ident.Text == "true")
                {
                    return Emit(new PolicyOp(PolicyOpCode.PushConst, floatArg: 1f), pops: 0, pushes: 1, ident.Start);
                }
                if (ident.Text == "false")
                {
                    return Emit(new PolicyOp(PolicyOpCode.PushConst, floatArg: 0f), pops: 0, pushes: 1, ident.Start);
                }

                // Function call
                if (Current.Kind == TokenKind.LParen)
                {
                    return ParseCall(ident);
                }

                // Dotted sensor reference
                if (Current.Kind == TokenKind.Dot)
                {
                    _pos++;
                    if (Current.Kind != TokenKind.Ident)
                    {
                        return Fail("Expected sensor property identifier after '.'.", Current.Start);
                    }
                    Token prop = Current;
                    _pos++;
                    if (Current.Kind == TokenKind.Dot)
                    {
                        return Fail("Nested '.' member access beyond '<namespace>.<property>' is not supported.", Current.Start);
                    }
                    if (Current.Kind == TokenKind.LParen)
                    {
                        return Fail("Method calls on sensors are not supported.", Current.Start);
                    }

                    if (ident.Text == "pinned_target")
                    {
                        if (!_options.AllowPinnedTarget)
                        {
                            return Fail("'pinned_target.*' is only allowed inside branch 'when' or 'hysteresis.expr'.", ident.Start);
                        }
                        _usesPinned = true;
                    }

                    if (!TryResolveSensor(ident.Text, prop.Text, out PolicySensorId sensorId))
                    {
                        return Fail($"Unknown sensor '{ident.Text}.{prop.Text}'.", ident.Start);
                    }
                    return Emit(new PolicyOp(PolicyOpCode.LoadSensor, argA: (byte)sensorId), pops: 0, pushes: 1, ident.Start);
                }

                // Variable reference
                if (_options.VarIndices != null && _options.VarIndices.TryGetValue(ident.Text, out byte varSlot))
                {
                    _referencedVars?.Add(varSlot);
                    return Emit(new PolicyOp(PolicyOpCode.LoadVar, argA: varSlot), pops: 0, pushes: 1, ident.Start);
                }

                return Fail($"Unknown identifier '{ident.Text}'.", ident.Start);
            }

            private bool ParseCall(Token fnTok)
            {
                _pos++; // consume '('

                if (fnTok.Text == "in_branch")
                {
                    if (!_options.PolicyMode || _options.BranchIndices == null)
                    {
                        return Fail("'in_branch(...)' is only supported inside policy expressions.", fnTok.Start);
                    }
                    if (Current.Kind != TokenKind.String)
                    {
                        return Fail("'in_branch(...)' requires a single string literal branch name.", Current.Start);
                    }
                    Token strTok = Current;
                    _pos++;
                    if (Current.Kind != TokenKind.RParen)
                    {
                        return Fail("'in_branch(...)' takes exactly 1 string argument.", Current.Start);
                    }
                    _pos++;

                    if (!_options.BranchIndices.TryGetValue(strTok.Text, out byte branchIndex))
                    {
                        return Fail($"Unknown branch name '{strTok.Text}' in in_branch(...).", strTok.Start);
                    }
                    return Emit(new PolicyOp(PolicyOpCode.IsBranchActive, argA: branchIndex), pops: 0, pushes: 1, fnTok.Start);
                }

                if (!TryResolveFunction(fnTok.Text, out PolicyOpCode opCode, out int expectedArgs))
                {
                    return Fail($"Unknown function '{fnTok.Text}'.", fnTok.Start);
                }

                int argCount = 0;
                if (Current.Kind != TokenKind.RParen)
                {
                    while (true)
                    {
                        if (!ParseTernary()) return false;
                        argCount++;
                        if (Current.Kind == TokenKind.Comma)
                        {
                            _pos++;
                            continue;
                        }
                        if (Current.Kind == TokenKind.RParen)
                        {
                            break;
                        }
                        return Fail("Expected ',' or ')' in function call.", Current.Start);
                    }
                }
                _pos++; // consume ')'

                if (argCount != expectedArgs)
                {
                    return Fail($"Function '{fnTok.Text}' expects {expectedArgs} argument(s), got {argCount}.", fnTok.Start);
                }

                return Emit(new PolicyOp(opCode), pops: expectedArgs, pushes: 1, fnTok.Start);
            }
        }

        /// <summary>
        /// Authoritative read-only descriptor list for all functions recognized by <see cref="PolicyExpressionCompiler"/>.
        /// Both the compiler and <see cref="PolicySchema.Describe"/> read from this list.
        /// </summary>
        public static readonly IReadOnlyList<PolicyFunctionDescriptor> AllFunctions = Array.AsReadOnly(new[]
        {
            new PolicyFunctionDescriptor("min", PolicyOpCode.FnMin, 2),
            new PolicyFunctionDescriptor("max", PolicyOpCode.FnMax, 2),
            new PolicyFunctionDescriptor("abs", PolicyOpCode.FnAbs, 1),
            new PolicyFunctionDescriptor("clamp", PolicyOpCode.FnClamp, 3),
            new PolicyFunctionDescriptor("clamp01", PolicyOpCode.FnClamp01, 1),
            new PolicyFunctionDescriptor("sqrt", PolicyOpCode.FnSqrtSafe, 1),
            new PolicyFunctionDescriptor("linear", PolicyOpCode.FnNorm, 3),
            new PolicyFunctionDescriptor("norm", PolicyOpCode.FnNorm, 3),
            new PolicyFunctionDescriptor("inv_linear", PolicyOpCode.FnInvNorm, 3),
            new PolicyFunctionDescriptor("quad", PolicyOpCode.FnQuad, 2),
            new PolicyFunctionDescriptor("logistic", PolicyOpCode.FnLogistic, 3),
            new PolicyFunctionDescriptor("smoothstep", PolicyOpCode.FnSmoothstep, 3),
            new PolicyFunctionDescriptor("hostiles_within", PolicyOpCode.QueryHostilesWithin, 1),
            new PolicyFunctionDescriptor("threats_within", PolicyOpCode.QueryThreatsWithin, 1),
            new PolicyFunctionDescriptor("allies_within", PolicyOpCode.QueryAlliesWithin, 1),
            new PolicyFunctionDescriptor("loot_within", PolicyOpCode.QueryLootWithin, 1),
            new PolicyFunctionDescriptor("dist_to", PolicyOpCode.QueryDistTo2D, 2),
            new PolicyFunctionDescriptor("dist_to_3d", PolicyOpCode.QueryDistTo3D, 3)
        });

        /// <summary>
        /// Authoritative read-only descriptor list for all sensors recognized by <see cref="PolicyExpressionCompiler"/>.
        /// Both the compiler and <see cref="PolicySchema.Describe"/> read from this list.
        /// </summary>
        public static readonly IReadOnlyList<PolicySensorDescriptor> AllSensors = Array.AsReadOnly(BuildAllSensors());

        private static readonly Dictionary<string, PolicyFunctionDescriptor> FunctionLookup = BuildFunctionLookup();
        private static readonly Dictionary<string, PolicySensorDescriptor> SensorLookup = BuildSensorLookup();

        private static PolicySensorDescriptor[] BuildAllSensors()
        {
            var list = new List<PolicySensorDescriptor>(128)
            {
                new PolicySensorDescriptor("self", "health", PolicySensorId.SelfHealth),
                new PolicySensorDescriptor("self", "shield", PolicySensorId.SelfShield),
                new PolicySensorDescriptor("self", "heat", PolicySensorId.SelfHeat),
                new PolicySensorDescriptor("self", "speed", PolicySensorId.SelfSpeed),
                new PolicySensorDescriptor("self", "speed_ratio", PolicySensorId.SelfSpeedRatio),
                new PolicySensorDescriptor("self", "can_fire", PolicySensorId.SelfCanFire),
                new PolicySensorDescriptor("self", "max_range", PolicySensorId.SelfMaxRange),
                new PolicySensorDescriptor("self", "preferred_range", PolicySensorId.SelfPreferredRange),
                new PolicySensorDescriptor("self", "x", PolicySensorId.SelfX),
                new PolicySensorDescriptor("self", "y", PolicySensorId.SelfY),
                new PolicySensorDescriptor("self", "z", PolicySensorId.SelfZ),

                new PolicySensorDescriptor("zone", "active", PolicySensorId.ZoneActive),
                new PolicySensorDescriptor("zone", "dist", PolicySensorId.ZoneDistToEdge),
                new PolicySensorDescriptor("zone", "signed_dist", PolicySensorId.ZoneDistToEdge),
                new PolicySensorDescriptor("zone", "urgency", PolicySensorId.ZoneUrgency),

                new PolicySensorDescriptor("window", "elapsed", PolicySensorId.WindowElapsed),
                new PolicySensorDescriptor("window", "remaining", PolicySensorId.WindowRemaining),

                new PolicySensorDescriptor("sim", "time", PolicySensorId.SimTime),

                new PolicySensorDescriptor("feedback", "completed", PolicySensorId.FeedbackCompleted),
                new PolicySensorDescriptor("feedback", "blocked", PolicySensorId.FeedbackBlocked),
                new PolicySensorDescriptor("feedback", "invalid_handle", PolicySensorId.FeedbackInvalidHandle),
                new PolicySensorDescriptor("feedback", "terminal", PolicySensorId.FeedbackTerminal),
                new PolicySensorDescriptor("feedback", "age", PolicySensorId.FeedbackAge),
                new PolicySensorDescriptor("feedback", "blocker_dist", PolicySensorId.FeedbackBlockerDist)
            };

            (string Ns, PolicySensorId BaseId, bool PolicyOnly)[] contactSlots =
            {
                ("nearest_hostile", PolicySensorId.NearestHostileExists, false),
                ("best_hostile", PolicySensorId.BestHostileExists, false),
                ("nearest_structure", PolicySensorId.NearestStructureExists, false),
                ("nearest_loot", PolicySensorId.NearestLootExists, false),
                ("nearest_repair", PolicySensorId.NearestRepairExists, false),
                ("nearest_objective", PolicySensorId.NearestObjectiveExists, false),
                ("nearest_ordnance", PolicySensorId.NearestOrdnanceExists, false),
                ("nearest_ally", PolicySensorId.NearestAllyExists, false),
                ("pinned_target", PolicySensorId.PinnedTargetExists, true)
            };

            string[] contactProps =
            {
                "exists",
                "dist",
                "health",
                "threat",
                "value",
                "has_los",
                "can_engage",
                "is_live",
                "is_threatening",
                "closing_speed",
                "uncertainty"
            };

            for (int s = 0; s < contactSlots.Length; s++)
            {
                int slotBase = (int)contactSlots[s].BaseId;
                for (int p = 0; p < contactProps.Length; p++)
                {
                    list.Add(new PolicySensorDescriptor(
                        contactSlots[s].Ns,
                        contactProps[p],
                        (PolicySensorId)(slotBase + p),
                        contactSlots[s].PolicyOnly));
                }
            }

            return list.ToArray();
        }

        private static Dictionary<string, PolicyFunctionDescriptor> BuildFunctionLookup()
        {
            var map = new Dictionary<string, PolicyFunctionDescriptor>(AllFunctions.Count, StringComparer.Ordinal);
            for (int i = 0; i < AllFunctions.Count; i++)
            {
                map[AllFunctions[i].Name] = AllFunctions[i];
            }
            return map;
        }

        private static Dictionary<string, PolicySensorDescriptor> BuildSensorLookup()
        {
            var map = new Dictionary<string, PolicySensorDescriptor>(AllSensors.Count, StringComparer.Ordinal);
            for (int i = 0; i < AllSensors.Count; i++)
            {
                map[AllSensors[i].Name] = AllSensors[i];
            }
            return map;
        }

        private static bool TryResolveFunction(string name, out PolicyOpCode opCode, out int argCount)
        {
            if (FunctionLookup.TryGetValue(name, out PolicyFunctionDescriptor desc))
            {
                opCode = desc.OpCode;
                argCount = desc.Arity;
                return true;
            }
            opCode = default;
            argCount = 0;
            return false;
        }

        private static bool TryResolveSensor(string ns, string prop, out PolicySensorId id)
        {
            if (SensorLookup.TryGetValue(ns + "." + prop, out PolicySensorDescriptor desc))
            {
                id = desc.Id;
                return true;
            }
            id = default;
            return false;
        }
    }

    /// <summary>
    /// Metadata descriptor for a single sensor recognized by <see cref="PolicyExpressionCompiler"/>.
    /// </summary>
    public readonly struct PolicySensorDescriptor
    {
        /// <summary>Fully qualified sensor wire name (<c>namespace.property</c>).</summary>
        public readonly string Name;

        /// <summary>Sensor namespace prefix.</summary>
        public readonly string Namespace;

        /// <summary>Sensor property name.</summary>
        public readonly string Property;

        /// <summary>Compiled VM sensor identifier.</summary>
        public readonly PolicySensorId Id;

        /// <summary>True when this sensor is only valid inside policy branch expressions (not standalone <c>break_when</c>).</summary>
        public readonly bool PolicyOnly;

        /// <summary>Initializes a <see cref="PolicySensorDescriptor"/>.</summary>
        public PolicySensorDescriptor(string ns, string prop, PolicySensorId id, bool policyOnly = false)
        {
            Namespace = ns ?? throw new ArgumentNullException(nameof(ns));
            Property = prop ?? throw new ArgumentNullException(nameof(prop));
            Name = ns + "." + prop;
            Id = id;
            PolicyOnly = policyOnly;
        }
    }

    /// <summary>
    /// Metadata descriptor for a single function recognized by <see cref="PolicyExpressionCompiler"/>.
    /// </summary>
    public readonly struct PolicyFunctionDescriptor
    {
        /// <summary>Function wire name.</summary>
        public readonly string Name;

        /// <summary>Compiled VM opcode.</summary>
        public readonly PolicyOpCode OpCode;

        /// <summary>Required argument count.</summary>
        public readonly int Arity;

        /// <summary>Initializes a <see cref="PolicyFunctionDescriptor"/>.</summary>
        public PolicyFunctionDescriptor(string name, PolicyOpCode opCode, int arity)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            OpCode = opCode;
            Arity = arity;
        }
    }

    /// <summary>
    /// Plain C# metadata snapshot of the Einherjar policy expression and intent vocabulary.
    /// </summary>
    public sealed class PolicySchemaDescriptor
    {
        /// <summary>All compiler-recognized sensors.</summary>
        public IReadOnlyList<PolicySensorDescriptor> Sensors { get; }

        /// <summary>All compiler-recognized numeric functions.</summary>
        public IReadOnlyList<PolicyFunctionDescriptor> Functions { get; }

        /// <summary>Canonical snake_case names of <see cref="TacticalIntentKind"/>.</summary>
        public IReadOnlyList<string> IntentKinds { get; }

        /// <summary>Canonical snake_case names of <see cref="EinheriLootFilter"/>.</summary>
        public IReadOnlyList<string> LootFilters { get; }

        /// <summary>Canonical snake_case names of <see cref="EinheriFirePolicy"/>.</summary>
        public IReadOnlyList<string> FirePolicies { get; }

        internal PolicySchemaDescriptor(
            IReadOnlyList<PolicySensorDescriptor> sensors,
            IReadOnlyList<PolicyFunctionDescriptor> functions,
            IReadOnlyList<string> intentKinds,
            IReadOnlyList<string> lootFilters,
            IReadOnlyList<string> firePolicies)
        {
            Sensors = sensors;
            Functions = functions;
            IntentKinds = intentKinds;
            LootFilters = lootFilters;
            FirePolicies = firePolicies;
        }
    }

    /// <summary>
    /// Describes the live compiler-backed policy expression and intent vocabulary.
    /// </summary>
    public static class PolicySchema
    {
        private static readonly string[] CachedIntentKinds = BuildEnumWireNames(typeof(TacticalIntentKind));
        private static readonly string[] CachedLootFilters = BuildEnumWireNames(typeof(EinheriLootFilter));
        private static readonly string[] CachedFirePolicies = BuildEnumWireNames(typeof(EinheriFirePolicy));

        /// <summary>
        /// Returns a <see cref="PolicySchemaDescriptor"/> backed directly by
        /// <see cref="PolicyExpressionCompiler.AllSensors"/> and <see cref="PolicyExpressionCompiler.AllFunctions"/>.
        /// </summary>
        public static PolicySchemaDescriptor Describe()
        {
            return new PolicySchemaDescriptor(
                PolicyExpressionCompiler.AllSensors,
                PolicyExpressionCompiler.AllFunctions,
                CachedIntentKinds,
                CachedLootFilters,
                CachedFirePolicies);
        }

        private static string[] BuildEnumWireNames(Type enumType)
        {
            string[] names = Enum.GetNames(enumType);
            var wire = new string[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                wire[i] = EinheriAffordanceId.ToSnakeCase(names[i]);
            }
            return wire;
        }
    }
}
