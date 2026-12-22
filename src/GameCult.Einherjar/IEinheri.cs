using System;
using System.Numerics;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Capability flags advertised by an actor implementing <see cref="IEinheri"/>.
    /// </summary>
    [Flags]
    public enum EinheriCapabilities : uint
    {
        /// <summary>No capabilities declared.</summary>
        None = 0,

        /// <summary>Can translate or navigate toward world positions.</summary>
        Move = 1u << 0,

        /// <summary>Supports full 3D movement (e.g., VTOL or orbital flight).</summary>
        Flight3D = 1u << 1,

        /// <summary>Can engage hostile combatants with weapons or abilities.</summary>
        Engage = 1u << 2,

        /// <summary>Can attack structures or fortifications.</summary>
        AttackStructure = 1u << 3,

        /// <summary>Can scavenge or collect loot pickups.</summary>
        Loot = 1u << 4,

        /// <summary>Can execute retreat/repair or thermal venting actions.</summary>
        Repair = 1u << 5,

        /// <summary>Can orbit, flank, or strafe around a target.</summary>
        OrbitOrFlank = 1u << 6,

        /// <summary>Can interact with or capture tactical objectives.</summary>
        InteractObjective = 1u << 7,

        /// <summary>Supports direct raw control overrides.</summary>
        RawOverride = 1u << 8,

        /// <summary>Can use discontinuous jumps (blink, warp, jump-gate) reported by its motion model.</summary>
        DiscontinuousJump = 1u << 9,

        /// <summary>Standard surface combatant capabilities.</summary>
        StandardGround = Move | Engage | AttackStructure | Loot | Repair | OrbitOrFlank | InteractObjective | RawOverride,

        /// <summary>Standard 3D flight/space combatant capabilities.</summary>
        Standard3D = StandardGround | Flight3D
    }

    /// <summary>
    /// Broad semantic classification of a sensed contact in an <see cref="EinheriObservation"/>.
    /// </summary>
    public enum EinheriContactKind : byte
    {
        /// <summary>Unclassified contact.</summary>
        Unknown = 0,

        /// <summary>Hostile combatant unit, vehicle, or ship.</summary>
        HostileCombatant = 1,

        /// <summary>Allied combatant unit, vehicle, or ship.</summary>
        AlliedCombatant = 2,

        /// <summary>Hostile or neutral tactical structure (turret, station, relay).</summary>
        Structure = 3,

        /// <summary>Incoming ordnance, missile, mine, or area hazard.</summary>
        OrdnanceThreat = 4,

        /// <summary>Collectible salvage, module, or upgrade drop.</summary>
        LootDrop = 5,

        /// <summary>Repair, resupply, or dock node.</summary>
        RepairPickup = 6,

        /// <summary>Capture zone, beacon, or mission objective.</summary>
        Objective = 7,

        /// <summary>Solid obstacle or cover anchor.</summary>
        Obstacle = 8
    }

    /// <summary>
    /// Bitflags describing sensor quality, engageability, and threat state of a contact.
    /// </summary>
    [Flags]
    public enum EinheriContactFlags : uint
    {
        /// <summary>No flags set.</summary>
        None = 0,

        /// <summary>Contact is directly observed by visual/primary sensors.</summary>
        Visible = 1u << 0,

        /// <summary>Unobstructed line of sight exists to the contact's aim position.</summary>
        HasLineOfSight = 1u << 1,

        /// <summary>Contact may be directly engaged by weapons or abilities; false for bearing-only EW tracks.</summary>
        CanEngage = 1u << 2,

        /// <summary>Contact is a bearing-only electronic warfare or radar track without firing lock.</summary>
        BearingOnly = 1u << 3,

        /// <summary>Contact is actively threatening or locking onto the actor.</summary>
        IsThreatening = 1u << 4,

        /// <summary>Contact is disabled, wrecked, or non-operational.</summary>
        IsDisabled = 1u << 5,

        /// <summary>High-priority target or primary objective.</summary>
        IsPriority = 1u << 6
    }

    /// <summary>
    /// Execution status reported back to a brain after submitting a <see cref="TacticalIntent"/>.
    /// </summary>
    public enum EinheriIntentStatus : byte
    {
        /// <summary>No intent has been executed yet.</summary>
        None = 0,

        /// <summary>The intent was accepted for execution.</summary>
        Accepted = 1,

        /// <summary>The intent is actively executing.</summary>
        InProgress = 2,

        /// <summary>The intent completed its goal.</summary>
        Completed = 3,

        /// <summary>Execution was blocked (e.g., obstacle, unreachable goal, or cooldown).</summary>
        Blocked = 4,

        /// <summary>The referenced <see cref="TacticalIntent.TargetHandle"/> is invalid or expired.</summary>
        InvalidHandle = 5,

        /// <summary>The actor lacks the capability required for the intent.</summary>
        Unsupported = 6
    }

    /// <summary>
    /// High-level locomotion-agnostic tactical intent emitted by an <see cref="IEinherjarBrain"/>.
    /// </summary>
    public enum TacticalIntentKind : byte
    {
        /// <summary>Hold position and optionally maintain orientation/fire discipline.</summary>
        Hold = 0,

        /// <summary>Navigate toward <see cref="TacticalIntent.TargetPosition"/>.</summary>
        MoveTo = 1,

        /// <summary>Engage a hostile combatant identified by <see cref="TacticalIntent.TargetHandle"/>.</summary>
        EngageTarget = 2,

        /// <summary>Attack a tactical structure identified by <see cref="TacticalIntent.TargetHandle"/>.</summary>
        AttackStructure = 3,

        /// <summary>Move to and collect the nearest matching loot contact.</summary>
        LootNearest = 4,

        /// <summary>Disengage toward safety and repair or vent heat.</summary>
        RetreatAndRepair = 5,

        /// <summary>Orbit or flank around a target at <see cref="TacticalIntent.DesiredRange"/>.</summary>
        OrbitOrFlank = 6,

        /// <summary>Move to and interact with an objective identified by <see cref="TacticalIntent.TargetHandle"/>.</summary>
        InteractObjective = 7,

        /// <summary>Apply direct low-level control inputs via <see cref="TacticalIntent.RawInput"/>.</summary>
        RawOverride = 8
    }

    /// <summary>
    /// Category filter used with <see cref="TacticalIntentKind.LootNearest"/> and <see cref="EinheriContact"/>.
    /// </summary>
    [Flags]
    public enum EinheriLootFilter : uint
    {
        /// <summary>No loot category.</summary>
        None = 0,

        /// <summary>Weapon pickup or ordnance resupply.</summary>
        Weapon = 1u << 0,

        /// <summary>Chassis, hull, or frame upgrade.</summary>
        ChassisOrHull = 1u << 1,

        /// <summary>Subsystem or utility module.</summary>
        Module = 1u << 2,

        /// <summary>Repair or shield restoration pickup.</summary>
        Repair = 1u << 3,

        /// <summary>Ammunition, fuel, or energy cell.</summary>
        AmmoOrEnergy = 1u << 4,

        /// <summary>General salvage or cargo.</summary>
        Salvage = 1u << 5,

        /// <summary>Any loot category.</summary>
        Any = 0xFFFFFFFFu
    }

    /// <summary>
    /// Weapon engagement discipline accompanying a tactical intent.
    /// </summary>
    public enum EinheriFirePolicy : byte
    {
        /// <summary>Do not fire weapons.</summary>
        HoldFire = 0,

        /// <summary>Fire when weapons are aligned and clear of friendly fire.</summary>
        FireWhenAligned = 1,

        /// <summary>Fire whenever target is in range.</summary>
        FireAtWill = 2,

        /// <summary>Fire controlled bursts to manage heat or ammo.</summary>
        Burst = 3,

        /// <summary>Fire only on targets of opportunity while performing another maneuver.</summary>
        Opportunistic = 4
    }

    /// <summary>
    /// Direct raw actuator inputs used when emitting <see cref="TacticalIntentKind.RawOverride"/>.
    /// </summary>
    public readonly struct EinheriRawInput : IEquatable<EinheriRawInput>
    {
        /// <summary>Normalized movement/thrust axis in actor or world space.</summary>
        public readonly Vector3 MoveAxis;

        /// <summary>Desired world aim direction when <see cref="HasAimDirection"/> is true.</summary>
        public readonly Vector3 AimDirection;

        /// <summary>Primary weapon trigger value in [0, 1].</summary>
        public readonly float PrimaryFire;

        /// <summary>Secondary weapon trigger value in [0, 1].</summary>
        public readonly float SecondaryFire;

        /// <summary>Game-defined auxiliary action bitmask.</summary>
        public readonly uint ActionMask;

        /// <summary>Whether <see cref="AimDirection"/> is populated.</summary>
        public readonly bool HasAimDirection;

        /// <summary>Empty zeroed raw input.</summary>
        public static EinheriRawInput None => default;

        /// <summary>
        /// Creates a new <see cref="EinheriRawInput"/> value.
        /// </summary>
        public EinheriRawInput(
            Vector3 moveAxis,
            Vector3 aimDirection = default,
            float primaryFire = 0f,
            float secondaryFire = 0f,
            uint actionMask = 0,
            bool hasAimDirection = false)
        {
            MoveAxis = moveAxis;
            AimDirection = aimDirection;
            PrimaryFire = primaryFire;
            SecondaryFire = secondaryFire;
            ActionMask = actionMask;
            HasAimDirection = hasAimDirection;
        }

        /// <inheritdoc />
        public bool Equals(EinheriRawInput other)
        {
            return MoveAxis.Equals(other.MoveAxis)
                && AimDirection.Equals(other.AimDirection)
                && PrimaryFire.Equals(other.PrimaryFire)
                && SecondaryFire.Equals(other.SecondaryFire)
                && ActionMask == other.ActionMask
                && HasAimDirection == other.HasAimDirection;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriRawInput other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return HashCode.Combine(MoveAxis, AimDirection, PrimaryFire, SecondaryFire, ActionMask, HasAimDirection);
        }
    }

    /// <summary>
    /// Locomotion-agnostic tactical command produced by a brain and executed by an <see cref="IEinheri"/>.
    /// </summary>
    public readonly struct TacticalIntent : IEquatable<TacticalIntent>
    {
        /// <summary>Kind of tactical action requested.</summary>
        public readonly TacticalIntentKind Kind;

        /// <summary>Opaque target handle from <see cref="EinheriContact.HandleId"/>, or 0 if none.</summary>
        public readonly ulong TargetHandle;

        /// <summary>Primary world-space goal, destination, or intercept aim position.</summary>
        public readonly Vector3 TargetPosition;

        /// <summary>Secondary world-space position (e.g., orbit center or look-at point).</summary>
        public readonly Vector3 SecondaryPosition;

        /// <summary>Preferred standoff or orbit radius in world units, or 0 if unspecified.</summary>
        public readonly float DesiredRange;

        /// <summary>Normalized movement speed multiplier in [0, 1].</summary>
        public readonly float SpeedScale;

        /// <summary>Firing discipline while executing this intent.</summary>
        public readonly EinheriFirePolicy FirePolicy;

        /// <summary>Loot category filter when <see cref="Kind"/> is <see cref="TacticalIntentKind.LootNearest"/>.</summary>
        public readonly EinheriLootFilter LootFilter;

        /// <summary>Direct raw control payload when <see cref="Kind"/> is <see cref="TacticalIntentKind.RawOverride"/>.</summary>
        public readonly EinheriRawInput RawInput;

        /// <summary>Optional diagnostic reason code set by the brain.</summary>
        public readonly uint ReasonCode;

        /// <summary>
        /// Initializes a <see cref="TacticalIntent"/> with explicit field values.
        /// </summary>
        public TacticalIntent(
            TacticalIntentKind kind,
            ulong targetHandle = 0,
            Vector3 targetPosition = default,
            Vector3 secondaryPosition = default,
            float desiredRange = 0f,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.HoldFire,
            EinheriLootFilter lootFilter = EinheriLootFilter.None,
            EinheriRawInput rawInput = default,
            uint reasonCode = 0)
        {
            Kind = kind;
            TargetHandle = targetHandle;
            TargetPosition = targetPosition;
            SecondaryPosition = secondaryPosition;
            DesiredRange = desiredRange;
            SpeedScale = speedScale;
            FirePolicy = firePolicy;
            LootFilter = lootFilter;
            RawInput = rawInput;
            ReasonCode = reasonCode;
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.Hold"/> intent.</summary>
        public static TacticalIntent Hold(
            Vector3 lookAt = default,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.HoldFire,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.Hold,
                targetHandle: 0,
                targetPosition: lookAt,
                secondaryPosition: default,
                desiredRange: 0f,
                speedScale: 0f,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.MoveTo"/> intent.</summary>
        public static TacticalIntent MoveTo(
            Vector3 destination,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.HoldFire,
            ulong targetHandle = 0,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.MoveTo,
                targetHandle: targetHandle,
                targetPosition: destination,
                secondaryPosition: default,
                desiredRange: 0f,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.EngageTarget"/> intent.</summary>
        public static TacticalIntent EngageTarget(
            ulong targetHandle,
            Vector3 aimPosition,
            Vector3 moveGoal,
            float desiredRange = 0f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.FireWhenAligned,
            float speedScale = 1f,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.EngageTarget,
                targetHandle: targetHandle,
                targetPosition: aimPosition,
                secondaryPosition: moveGoal,
                desiredRange: desiredRange,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.AttackStructure"/> intent.</summary>
        public static TacticalIntent AttackStructure(
            ulong structureHandle,
            Vector3 aimPosition,
            Vector3 moveGoal,
            float desiredRange = 0f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.FireWhenAligned,
            float speedScale = 1f,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.AttackStructure,
                targetHandle: structureHandle,
                targetPosition: aimPosition,
                secondaryPosition: moveGoal,
                desiredRange: desiredRange,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.LootNearest"/> intent.</summary>
        public static TacticalIntent LootNearest(
            EinheriLootFilter filter = EinheriLootFilter.Any,
            ulong preferredHandle = 0,
            Vector3 fallbackPosition = default,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.Opportunistic,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.LootNearest,
                targetHandle: preferredHandle,
                targetPosition: fallbackPosition,
                secondaryPosition: default,
                desiredRange: 0f,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: filter,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.RetreatAndRepair"/> intent.</summary>
        public static TacticalIntent RetreatAndRepair(
            Vector3 safePosition,
            ulong repairHandle = 0,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.Opportunistic,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.RetreatAndRepair,
                targetHandle: repairHandle,
                targetPosition: safePosition,
                secondaryPosition: default,
                desiredRange: 0f,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.Repair,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.OrbitOrFlank"/> intent.</summary>
        public static TacticalIntent OrbitOrFlank(
            ulong targetHandle,
            Vector3 orbitGoalPosition,
            Vector3 targetAimPosition,
            float desiredRange,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.FireWhenAligned,
            float speedScale = 1f,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.OrbitOrFlank,
                targetHandle: targetHandle,
                targetPosition: orbitGoalPosition,
                secondaryPosition: targetAimPosition,
                desiredRange: desiredRange,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.InteractObjective"/> intent.</summary>
        public static TacticalIntent InteractObjective(
            ulong objectiveHandle,
            Vector3 objectivePosition,
            float speedScale = 1f,
            EinheriFirePolicy firePolicy = EinheriFirePolicy.Opportunistic,
            uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.InteractObjective,
                targetHandle: objectiveHandle,
                targetPosition: objectivePosition,
                secondaryPosition: default,
                desiredRange: 0f,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                reasonCode: reasonCode);
        }

        /// <summary>Creates a <see cref="TacticalIntentKind.RawOverride"/> intent.</summary>
        public static TacticalIntent RawOverride(in EinheriRawInput rawInput, uint reasonCode = 0)
        {
            return new TacticalIntent(
                TacticalIntentKind.RawOverride,
                targetHandle: 0,
                targetPosition: default,
                secondaryPosition: default,
                desiredRange: 0f,
                speedScale: 1f,
                firePolicy: EinheriFirePolicy.HoldFire,
                lootFilter: EinheriLootFilter.None,
                rawInput: rawInput,
                reasonCode: reasonCode);
        }

        /// <inheritdoc />
        public bool Equals(TacticalIntent other)
        {
            return Kind == other.Kind
                && TargetHandle == other.TargetHandle
                && TargetPosition.Equals(other.TargetPosition)
                && SecondaryPosition.Equals(other.SecondaryPosition)
                && DesiredRange.Equals(other.DesiredRange)
                && SpeedScale.Equals(other.SpeedScale)
                && FirePolicy == other.FirePolicy
                && LootFilter == other.LootFilter
                && RawInput.Equals(other.RawInput)
                && ReasonCode == other.ReasonCode;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is TacticalIntent other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Kind);
            hc.Add(TargetHandle);
            hc.Add(TargetPosition);
            hc.Add(SecondaryPosition);
            hc.Add(DesiredRange);
            hc.Add(SpeedScale);
            hc.Add(FirePolicy);
            hc.Add(LootFilter);
            hc.Add(RawInput);
            hc.Add(ReasonCode);
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Execution result returned by <see cref="IEinheri.Execute"/> and surfaced on the next observation.
    /// </summary>
    public readonly struct EinheriExecutionFeedback : IEquatable<EinheriExecutionFeedback>
    {
        /// <summary>Kind of the last submitted intent.</summary>
        public readonly TacticalIntentKind LastIntentKind;

        /// <summary>Outcome status of the last submitted intent.</summary>
        public readonly EinheriIntentStatus Status;

        /// <summary>Target handle associated with the feedback, if any.</summary>
        public readonly ulong TargetHandle;

        /// <summary>Game-specific reason or blockage code.</summary>
        public readonly uint ReasonCode;

        /// <summary>Elapsed time in seconds since this intent/status began.</summary>
        public readonly float AgeSec;

        /// <summary>Empty feedback representing no prior execution.</summary>
        public static EinheriExecutionFeedback None => default;

        /// <summary>
        /// Creates an <see cref="EinheriExecutionFeedback"/> record.
        /// </summary>
        public EinheriExecutionFeedback(
            TacticalIntentKind lastIntentKind,
            EinheriIntentStatus status,
            ulong targetHandle = 0,
            uint reasonCode = 0,
            float ageSec = 0f)
        {
            LastIntentKind = lastIntentKind;
            Status = status;
            TargetHandle = targetHandle;
            ReasonCode = reasonCode;
            AgeSec = ageSec;
        }

        /// <summary>Creates an <see cref="EinheriIntentStatus.Accepted"/> feedback value.</summary>
        public static EinheriExecutionFeedback Accepted(TacticalIntentKind kind, ulong targetHandle = 0, float ageSec = 0f)
            => new EinheriExecutionFeedback(kind, EinheriIntentStatus.Accepted, targetHandle, 0, ageSec);

        /// <summary>Creates a <see cref="EinheriIntentStatus.Blocked"/> feedback value.</summary>
        public static EinheriExecutionFeedback Blocked(TacticalIntentKind kind, ulong targetHandle = 0, uint reasonCode = 0, float ageSec = 0f)
            => new EinheriExecutionFeedback(kind, EinheriIntentStatus.Blocked, targetHandle, reasonCode, ageSec);

        /// <summary>Creates an <see cref="EinheriIntentStatus.InvalidHandle"/> feedback value.</summary>
        public static EinheriExecutionFeedback InvalidHandle(TacticalIntentKind kind, ulong targetHandle, uint reasonCode = 0)
            => new EinheriExecutionFeedback(kind, EinheriIntentStatus.InvalidHandle, targetHandle, reasonCode, 0f);

        /// <summary>Creates a <see cref="EinheriIntentStatus.Completed"/> feedback value.</summary>
        public static EinheriExecutionFeedback Completed(TacticalIntentKind kind, ulong targetHandle = 0, float ageSec = 0f)
            => new EinheriExecutionFeedback(kind, EinheriIntentStatus.Completed, targetHandle, 0, ageSec);

        /// <inheritdoc />
        public bool Equals(EinheriExecutionFeedback other)
        {
            return LastIntentKind == other.LastIntentKind
                && Status == other.Status
                && TargetHandle == other.TargetHandle
                && ReasonCode == other.ReasonCode
                && AgeSec.Equals(other.AgeSec);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriExecutionFeedback other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return HashCode.Combine(LastIntentKind, Status, TargetHandle, ReasonCode, AgeSec);
        }
    }

    /// <summary>
    /// Host-side actor adapter bridging a concrete game entity (vehicle, ship, mech, drone) to Einherjar brains.
    /// </summary>
    public interface IEinheri
    {
        /// <summary>Capability flags supported by this actor.</summary>
        EinheriCapabilities Capabilities { get; }

        /// <summary>
        /// Optional motion/reachability model for this actor. May be null to fall back to <see cref="KinematicMotionModel"/>.
        /// </summary>
        IEinheriMotionModel? MotionModel { get; }

        /// <summary>Captures a deterministic observation snapshot for the current simulation tick.</summary>
        EinheriObservation Observe();

        /// <summary>Applies a tactical intent to the underlying actor and returns execution feedback.</summary>
        EinheriExecutionFeedback Execute(in TacticalIntent intent);
    }
}
