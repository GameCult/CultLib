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
    /// Structured reason classifying why an intent failed, was blocked, or has reduced affordance.
    /// </summary>
    public enum EinheriFailureReason : byte
    {
        /// <summary>No failure.</summary>
        None = 0,

        /// <summary>Unspecified failure or blockage.</summary>
        Unknown = 1,

        /// <summary>Blocked by physical geometry, obstacle, or friendly unit.</summary>
        Obstructed = 2,

        /// <summary>Destination is unreachable under the actor's motion model.</summary>
        Unreachable = 3,

        /// <summary>Target is outside effective weapon or interaction range.</summary>
        OutOfRange = 4,

        /// <summary>Target lacks unobstructed line of sight.</summary>
        NoLineOfSight = 5,

        /// <summary>Insufficient energy, heat margin, ammo, or cooldown.</summary>
        InsufficientResource = 6,

        /// <summary>Target handle is missing, expired, or non-engageable.</summary>
        InvalidTarget = 7,

        /// <summary>Target or smart object is already claimed by another actor.</summary>
        ClaimedByOther = 8,

        /// <summary>Actor lacks the <see cref="EinheriCapabilities"/> required for the intent.</summary>
        UnsupportedCapability = 9,

        /// <summary>Smart-object state or actor-tag precondition for the requested affordance was not met.</summary>
        PreconditionNotMet = 10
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
    /// SayCan-style executability confidence in [0, 1] with a structured <see cref="EinheriFailureReason"/>.
    /// </summary>
    public readonly struct EinheriAffordanceEstimate : IEquatable<EinheriAffordanceEstimate>
    {
        /// <summary>Estimated probability/confidence in [0, 1] that the intent can succeed right now.</summary>
        public readonly float Confidence;

        /// <summary>Primary limiting reason when <see cref="Confidence"/> is below 1.</summary>
        public readonly EinheriFailureReason Reason;

        /// <summary>True when <see cref="Confidence"/> is strictly positive.</summary>
        public bool IsExecutable => Confidence > 0f;

        /// <summary>Full confidence (1.0) with no failure reason.</summary>
        public static EinheriAffordanceEstimate Full => new EinheriAffordanceEstimate(1f, EinheriFailureReason.None);

        /// <summary>
        /// Initializes an <see cref="EinheriAffordanceEstimate"/>.
        /// </summary>
        public EinheriAffordanceEstimate(float confidence, EinheriFailureReason reason = EinheriFailureReason.None)
        {
            Confidence = UtilityCurves.Clamp01(confidence);
            Reason = reason;
        }

        /// <summary>Creates a zero-confidence unavailable estimate with the given reason.</summary>
        public static EinheriAffordanceEstimate Unavailable(EinheriFailureReason reason)
            => new EinheriAffordanceEstimate(0f, reason);

        /// <summary>Creates a bounded confidence estimate.</summary>
        public static EinheriAffordanceEstimate Of(float confidence, EinheriFailureReason reason = EinheriFailureReason.None)
            => new EinheriAffordanceEstimate(confidence, reason);

        /// <inheritdoc />
        public bool Equals(EinheriAffordanceEstimate other)
            => Confidence.Equals(other.Confidence) && Reason == other.Reason;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriAffordanceEstimate other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Confidence, Reason);
    }

    /// <summary>
    /// Default capability, motion-reach, and contact-based affordance estimator for <see cref="IEinheri"/> implementations.
    /// </summary>
    public static class EinheriAffordance
    {
        /// <summary>
        /// Estimates SayCan-style executability confidence in [0, 1] for <paramref name="intent"/>
        /// using <paramref name="capabilities"/> and the current <paramref name="obs"/>.
        /// </summary>
        public static EinheriAffordanceEstimate Estimate(
            EinheriCapabilities capabilities,
            in TacticalIntent intent,
            in EinheriObservation obs)
        {
            if (!HasRequiredCapability(capabilities, intent.Kind))
            {
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.UnsupportedCapability);
            }

            switch (intent.Kind)
            {
                case TacticalIntentKind.Hold:
                case TacticalIntentKind.RawOverride:
                    return EinheriAffordanceEstimate.Full;

                case TacticalIntentKind.MoveTo:
                case TacticalIntentKind.RetreatAndRepair:
                {
                    if (!IsFinite(obs.Self.Position) || !IsFinite(intent.TargetPosition))
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable);
                    }
                    EinheriReachEstimate reach = obs.Motion != null
                        ? obs.Motion.EstimateReach(obs.Self.Position, intent.TargetPosition)
                        : KinematicMotionModel.EstimateReach(in obs.Self, obs.Self.Position, intent.TargetPosition);
                    if (!reach.IsReachable)
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable);
                    }
                    if (reach.UsesDiscontinuousJump && (capabilities & EinheriCapabilities.DiscontinuousJump) == 0)
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.UnsupportedCapability);
                    }
                    return EinheriAffordanceEstimate.Of(ComputeReachConfidence(reach.RiskCost), EinheriFailureReason.None);
                }

                case TacticalIntentKind.EngageTarget:
                case TacticalIntentKind.AttackStructure:
                case TacticalIntentKind.OrbitOrFlank:
                {
                    if (!TryFindContact(obs.Contacts, intent.TargetHandle, out EinheriContact contact) || contact.IsDisabled)
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
                    }
                    if (!contact.CanEngage)
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
                    }
                    if (!IsFinite(obs.Self.Position) || !IsFinite(contact.Position))
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
                    }
                    float dist = Vector3.Distance(obs.Self.Position, contact.Position);
                    if (!float.IsFinite(dist))
                    {
                        return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
                    }
                    if (!obs.Self.CanFire && intent.FirePolicy != EinheriFirePolicy.HoldFire)
                    {
                        return EinheriAffordanceEstimate.Of(0.25f, EinheriFailureReason.InsufficientResource);
                    }

                    float maxRange = float.IsFinite(obs.Self.MaxWeaponRange) ? MathF.Max(1f, obs.Self.MaxWeaponRange) : 1f;
                    if (dist > maxRange * 1.6f && intent.Kind != TacticalIntentKind.OrbitOrFlank)
                    {
                        return EinheriAffordanceEstimate.Of(0.35f, EinheriFailureReason.OutOfRange);
                    }
                    if (!contact.HasLineOfSight && intent.Kind != TacticalIntentKind.OrbitOrFlank)
                    {
                        return EinheriAffordanceEstimate.Of(0.4f, EinheriFailureReason.NoLineOfSight);
                    }

                    float certaintyFactor = contact.IsLiveSensed
                        ? 1f
                        : UtilityCurves.Clamp01(1f - contact.PositionUncertaintyM * 0.02f);
                    return EinheriAffordanceEstimate.Of(MathF.Max(0.2f, certaintyFactor), EinheriFailureReason.None);
                }

                case TacticalIntentKind.LootNearest:
                case TacticalIntentKind.InteractObjective:
                {
                    if (intent.TargetHandle != 0 && TryFindContact(obs.Contacts, intent.TargetHandle, out EinheriContact contact))
                    {
                        if (contact.IsClaimedByOther(obs.Tick.ActorId))
                        {
                            return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.ClaimedByOther);
                        }
                        if (!IsFinite(obs.Self.Position) || !IsFinite(contact.Position))
                        {
                            return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable);
                        }

                        float interactionRange = 0f;
                        if (intent.Kind == TacticalIntentKind.InteractObjective &&
                            obs.Ontology != null &&
                            intent.Affordance.IsValid)
                        {
                            if (!contact.SmartObject.HasArchetype)
                            {
                                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
                            }
                            if (!obs.Ontology.CanExecute(
                                    contact.SmartObject,
                                    intent.Affordance,
                                    capabilities,
                                    obs.Self.ActorTags,
                                    out EinheriFailureReason reason))
                            {
                                return EinheriAffordanceEstimate.Unavailable(reason);
                            }
                            interactionRange = obs.Ontology.GetInteractionRange(contact.SmartObject);
                        }

                        EinheriReachEstimate reach = obs.Motion != null
                            ? obs.Motion.EstimateReach(obs.Self.Position, contact.Position)
                            : KinematicMotionModel.EstimateReach(in obs.Self, obs.Self.Position, contact.Position);
                        if (!reach.IsReachable)
                        {
                            return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable);
                        }
                        if (reach.UsesDiscontinuousJump && (capabilities & EinheriCapabilities.DiscontinuousJump) == 0)
                        {
                            return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.UnsupportedCapability);
                        }

                        float dist = Vector3.Distance(obs.Self.Position, contact.Position);
                        if (!float.IsFinite(dist))
                        {
                            return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable);
                        }
                        if (interactionRange > 0f && dist > interactionRange)
                        {
                            return EinheriAffordanceEstimate.Of(0.35f, EinheriFailureReason.OutOfRange);
                        }

                        return EinheriAffordanceEstimate.Of(ComputeReachConfidence(reach.RiskCost));
                    }

                    return intent.TargetHandle == 0 && intent.Kind == TacticalIntentKind.LootNearest
                        ? EinheriAffordanceEstimate.Of(0.5f, EinheriFailureReason.None)
                        : EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
                }

                default:
                    return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unknown);
            }
        }

        private static float ComputeReachConfidence(float riskCost)
        {
            float safeRisk = float.IsFinite(riskCost) ? MathF.Max(0f, riskCost) : 1.5f;
            return UtilityCurves.Clamp01(1f - MathF.Min(0.75f, safeRisk * 0.5f));
        }

        private static bool HasRequiredCapability(EinheriCapabilities capabilities, TacticalIntentKind kind)
        {
            switch (kind)
            {
                case TacticalIntentKind.Hold:
                    return true;
                case TacticalIntentKind.MoveTo:
                    return (capabilities & EinheriCapabilities.Move) != 0;
                case TacticalIntentKind.EngageTarget:
                    return (capabilities & EinheriCapabilities.Engage) != 0;
                case TacticalIntentKind.AttackStructure:
                    return (capabilities & EinheriCapabilities.AttackStructure) != 0;
                case TacticalIntentKind.LootNearest:
                    return (capabilities & EinheriCapabilities.Loot) != 0;
                case TacticalIntentKind.RetreatAndRepair:
                    return (capabilities & EinheriCapabilities.Repair) != 0;
                case TacticalIntentKind.OrbitOrFlank:
                    return (capabilities & EinheriCapabilities.OrbitOrFlank) != 0;
                case TacticalIntentKind.InteractObjective:
                    return (capabilities & EinheriCapabilities.InteractObjective) != 0;
                case TacticalIntentKind.RawOverride:
                    return (capabilities & EinheriCapabilities.RawOverride) != 0;
                default:
                    return false;
            }
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

        private static bool TryFindContact(ReadOnlySpan<EinheriContact> contacts, ulong handleId, out EinheriContact found)
        {
            if (handleId == 0)
            {
                found = default;
                return false;
            }
            for (int i = 0; i < contacts.Length; i++)
            {
                if (contacts[i].HandleId == handleId)
                {
                    found = contacts[i];
                    return true;
                }
            }
            found = default;
            return false;
        }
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

        /// <summary>Typed smart-object affordance handle for <see cref="TacticalIntentKind.InteractObjective"/> interactions.</summary>
        public readonly AffordanceHandle Affordance;

        /// <summary>Optional diagnostic reason code set by the brain.</summary>
        public readonly uint ReasonCode;

        /// <summary>Arrival or interaction tolerance in meters, or 0 if unspecified.</summary>
        public readonly float ToleranceM;

        /// <summary>Orbit arc angle in radians for flanking maneuvers, or 0 if unspecified.</summary>
        public readonly float OrbitArcRad;

        /// <summary>Preferred orbit/flank side sign (+1 or -1), or 0 if unspecified.</summary>
        public readonly float SideSign;

        /// <summary>Preferred altitude/hover hint in meters, or 0 if unspecified.</summary>
        public readonly float AltitudeHintM;

        /// <summary>Whether the actor should prefer cover along the route.</summary>
        public readonly bool PreferCover;

        /// <summary>Whether self-repair/healing is permitted during execution.</summary>
        public readonly bool AllowSelfHeal;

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
            AffordanceHandle affordance = default,
            uint reasonCode = 0,
            float toleranceM = 0f,
            float orbitArcRad = 0f,
            float sideSign = 0f,
            float altitudeHintM = 0f,
            bool preferCover = false,
            bool allowSelfHeal = false)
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
            Affordance = affordance;
            ReasonCode = reasonCode;
            ToleranceM = toleranceM;
            OrbitArcRad = orbitArcRad;
            SideSign = sideSign;
            AltitudeHintM = altitudeHintM;
            PreferCover = preferCover;
            AllowSelfHeal = allowSelfHeal;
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
            AffordanceHandle affordance = default,
            uint reasonCode = 0,
            float desiredRange = 0f)
        {
            return new TacticalIntent(
                TacticalIntentKind.InteractObjective,
                targetHandle: objectiveHandle,
                targetPosition: objectivePosition,
                secondaryPosition: default,
                desiredRange: desiredRange,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: EinheriLootFilter.None,
                rawInput: default,
                affordance: affordance,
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
                && Affordance.Equals(other.Affordance)
                && ReasonCode == other.ReasonCode
                && ToleranceM.Equals(other.ToleranceM)
                && OrbitArcRad.Equals(other.OrbitArcRad)
                && SideSign.Equals(other.SideSign)
                && AltitudeHintM.Equals(other.AltitudeHintM)
                && PreferCover == other.PreferCover
                && AllowSelfHeal == other.AllowSelfHeal;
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
            hc.Add(Affordance);
            hc.Add(ReasonCode);
            hc.Add(ToleranceM);
            hc.Add(OrbitArcRad);
            hc.Add(SideSign);
            hc.Add(AltitudeHintM);
            hc.Add(PreferCover);
            hc.Add(AllowSelfHeal);
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Execution result returned by <see cref="IEinheri.Execute"/> and surfaced on the next observation,
    /// including structured geometric blocker diagnostics to prevent planner thrashing.
    /// </summary>
    public readonly struct EinheriExecutionFeedback : IEquatable<EinheriExecutionFeedback>
    {
        /// <summary>Kind of the last submitted intent.</summary>
        public readonly TacticalIntentKind LastIntentKind;

        /// <summary>Outcome status of the last submitted intent.</summary>
        public readonly EinheriIntentStatus Status;

        /// <summary>Target handle associated with the feedback, if any.</summary>
        public readonly ulong TargetHandle;

        /// <summary>Game-specific reason or diagnostic code.</summary>
        public readonly uint ReasonCode;

        /// <summary>Elapsed time in seconds since this intent/status began.</summary>
        public readonly float AgeSec;

        /// <summary>Structured failure classification when <see cref="Status"/> indicates blockage or failure.</summary>
        public readonly EinheriFailureReason FailureReason;

        /// <summary>Normalized world-space direction from the actor toward the blocker, or zero if none.</summary>
        public readonly Vector3 BlockerDirection;

        /// <summary>Distance in meters/world units to the blocker, or 0 if not applicable.</summary>
        public readonly float BlockerDistanceM;

        /// <summary>Handle of the blocking contact/obstacle, or 0 if terrain/static geometry.</summary>
        public readonly ulong BlockerHandle;

        /// <summary>True when retrying the same intent/target without state change is futile.</summary>
        public readonly bool IsTerminal;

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
            float ageSec = 0f,
            EinheriFailureReason failureReason = EinheriFailureReason.None,
            Vector3 blockerDirection = default,
            float blockerDistanceM = 0f,
            ulong blockerHandle = 0,
            bool isTerminal = false)
        {
            LastIntentKind = lastIntentKind;
            Status = status;
            TargetHandle = targetHandle;
            ReasonCode = reasonCode;
            AgeSec = ageSec;
            FailureReason = failureReason;
            BlockerDirection = blockerDirection;
            BlockerDistanceM = blockerDistanceM;
            BlockerHandle = blockerHandle;
            IsTerminal = isTerminal;
        }

        /// <summary>Creates an <see cref="EinheriIntentStatus.Accepted"/> feedback value.</summary>
        public static EinheriExecutionFeedback Accepted(TacticalIntentKind kind, ulong targetHandle = 0, float ageSec = 0f)
            => new EinheriExecutionFeedback(kind, EinheriIntentStatus.Accepted, targetHandle, 0, ageSec);

        /// <summary>Creates a <see cref="EinheriIntentStatus.Blocked"/> feedback value with optional structured blocker geometry.</summary>
        public static EinheriExecutionFeedback Blocked(
            TacticalIntentKind kind,
            ulong targetHandle = 0,
            uint reasonCode = 0,
            float ageSec = 0f,
            EinheriFailureReason failureReason = EinheriFailureReason.Obstructed,
            Vector3 blockerDirection = default,
            float blockerDistanceM = 0f,
            ulong blockerHandle = 0,
            bool isTerminal = false)
            => new EinheriExecutionFeedback(
                kind,
                EinheriIntentStatus.Blocked,
                targetHandle,
                reasonCode,
                ageSec,
                failureReason,
                blockerDirection,
                blockerDistanceM,
                blockerHandle,
                isTerminal);

        /// <summary>Creates an <see cref="EinheriIntentStatus.InvalidHandle"/> terminal feedback value.</summary>
        public static EinheriExecutionFeedback InvalidHandle(TacticalIntentKind kind, ulong targetHandle, uint reasonCode = 0)
            => new EinheriExecutionFeedback(
                kind,
                EinheriIntentStatus.InvalidHandle,
                targetHandle,
                reasonCode,
                ageSec: 0f,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);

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
                && AgeSec.Equals(other.AgeSec)
                && FailureReason == other.FailureReason
                && BlockerDirection.Equals(other.BlockerDirection)
                && BlockerDistanceM.Equals(other.BlockerDistanceM)
                && BlockerHandle == other.BlockerHandle
                && IsTerminal == other.IsTerminal;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriExecutionFeedback other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(LastIntentKind);
            hc.Add(Status);
            hc.Add(TargetHandle);
            hc.Add(ReasonCode);
            hc.Add(AgeSec);
            hc.Add(FailureReason);
            hc.Add(BlockerDirection);
            hc.Add(BlockerDistanceM);
            hc.Add(BlockerHandle);
            hc.Add(IsTerminal);
            return hc.ToHashCode();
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

        /// <summary>
        /// Estimates SayCan-style executability confidence in [0, 1] and limiting reason for <paramref name="intent"/>.
        /// Implementations may delegate to <see cref="EinheriAffordance.Estimate"/>.
        /// </summary>
        EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent);

        /// <summary>Applies a tactical intent to the underlying actor and returns execution feedback.</summary>
        EinheriExecutionFeedback Execute(in TacticalIntent intent);
    }
}
