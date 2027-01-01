using System;
using System.Collections.Generic;
using System.Numerics;

namespace GameCult.Einherjar
{
    /// <summary>
    /// Simulation tick metadata passed into every observation. Uses an explicit <see cref="Dt"/>
    /// rather than assuming a fixed simulation rate.
    /// </summary>
    public readonly struct EinheriTickContext : IEquatable<EinheriTickContext>
    {
        /// <summary>Monotonic simulation tick counter.</summary>
        public readonly uint Tick;

        /// <summary>Simulation step duration in seconds (e.g., 1/60 for 60 Hz or 1/30 for 30 Hz).</summary>
        public readonly float Dt;

        /// <summary>Total elapsed match/simulation time in seconds.</summary>
        public readonly float ElapsedTimeSec;

        /// <summary>Stable actor identifier within the match.</summary>
        public readonly uint ActorId;

        /// <summary>Team or faction identifier.</summary>
        public readonly uint TeamId;

        /// <summary>Deterministic match seed.</summary>
        public readonly int MatchSeed;

        /// <summary>
        /// Initializes an <see cref="EinheriTickContext"/>.
        /// </summary>
        public EinheriTickContext(
            uint tick,
            float dt,
            float elapsedTimeSec,
            uint actorId,
            uint teamId,
            int matchSeed)
        {
            Tick = tick;
            Dt = dt;
            ElapsedTimeSec = elapsedTimeSec;
            ActorId = actorId;
            TeamId = teamId;
            MatchSeed = matchSeed;
        }

        /// <inheritdoc />
        public bool Equals(EinheriTickContext other)
        {
            return Tick == other.Tick
                && Dt.Equals(other.Dt)
                && ElapsedTimeSec.Equals(other.ElapsedTimeSec)
                && ActorId == other.ActorId
                && TeamId == other.TeamId
                && MatchSeed == other.MatchSeed;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriTickContext other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return HashCode.Combine(Tick, Dt, ElapsedTimeSec, ActorId, TeamId, MatchSeed);
        }
    }

    /// <summary>
    /// Locomotion-agnostic snapshot of the controlled actor's own state and weapon/kinematic envelope.
    /// </summary>
    public readonly struct EinheriSelfState : IEquatable<EinheriSelfState>
    {
        /// <summary>Current world position.</summary>
        public readonly Vector3 Position;

        /// <summary>Current world velocity.</summary>
        public readonly Vector3 Velocity;

        /// <summary>Current unit forward vector.</summary>
        public readonly Vector3 Forward;

        /// <summary>Normalized hull/core health ratio in [0, 1].</summary>
        public readonly float HealthRatio;

        /// <summary>Normalized armor or shield ratio in [0, 1].</summary>
        public readonly float ShieldOrArmorRatio;

        /// <summary>Normalized thermal/capacitor/resource load in [0, 1] (0 = cool/nominal, 1 = overheated/depleted).</summary>
        public readonly float HeatOrResourceLoad;

        /// <summary>Maximum cruise or top speed in world units per second.</summary>
        public readonly float MaxSpeed;

        /// <summary>Maximum linear acceleration in world units per second squared.</summary>
        public readonly float MaxAccel;

        /// <summary>Maximum turn rate in radians per second.</summary>
        public readonly float TurnRateRadPerSec;

        /// <summary>Effective maximum weapon range in world units.</summary>
        public readonly float MaxWeaponRange;

        /// <summary>Preferred engagement standoff distance in world units.</summary>
        public readonly float PreferredRange;

        /// <summary>Nominal projectile speed in world units per second (0 or infinity for hitscan).</summary>
        public readonly float ProjectileSpeed;

        /// <summary>Whether the actor maneuvers in full 3D space rather than a horizontal plane.</summary>
        public readonly bool Is3D;

        /// <summary>Whether weapons are currently able to fire.</summary>
        public readonly bool CanFire;

        /// <summary>Whether fired projectiles inherit the shooter's velocity vector (Newtonian/inertial ballistics).</summary>
        public readonly bool ProjectilesInheritVelocity;

        /// <summary>Capability flags advertised by the actor.</summary>
        public readonly EinheriCapabilities Capabilities;

        /// <summary>Actor tags used for smart-object affordance gating.</summary>
        public readonly EinheriActorTags ActorTags;

        /// <summary>
        /// Initializes an <see cref="EinheriSelfState"/>.
        /// </summary>
        public EinheriSelfState(
            Vector3 position,
            Vector3 velocity = default,
            Vector3 forward = default,
            float healthRatio = 1f,
            float shieldOrArmorRatio = 1f,
            float heatOrResourceLoad = 0f,
            float maxSpeed = 20f,
            float maxAccel = 40f,
            float turnRateRadPerSec = MathF.PI,
            float maxWeaponRange = 120f,
            float preferredRange = 75f,
            float projectileSpeed = 250f,
            bool is3D = false,
            bool canFire = true,
            EinheriCapabilities capabilities = EinheriCapabilities.StandardGround,
            EinheriActorTags actorTags = default,
            bool projectilesInheritVelocity = false)
        {
            Position = position;
            Velocity = velocity;
            Forward = forward;
            HealthRatio = healthRatio;
            ShieldOrArmorRatio = shieldOrArmorRatio;
            HeatOrResourceLoad = heatOrResourceLoad;
            MaxSpeed = maxSpeed;
            MaxAccel = maxAccel;
            TurnRateRadPerSec = turnRateRadPerSec;
            MaxWeaponRange = maxWeaponRange;
            PreferredRange = preferredRange;
            ProjectileSpeed = projectileSpeed;
            Is3D = is3D;
            CanFire = canFire;
            Capabilities = capabilities;
            ActorTags = actorTags;
            ProjectilesInheritVelocity = projectilesInheritVelocity;
        }

        /// <inheritdoc />
        public bool Equals(EinheriSelfState other)
        {
            return Position.Equals(other.Position)
                && Velocity.Equals(other.Velocity)
                && Forward.Equals(other.Forward)
                && HealthRatio.Equals(other.HealthRatio)
                && ShieldOrArmorRatio.Equals(other.ShieldOrArmorRatio)
                && HeatOrResourceLoad.Equals(other.HeatOrResourceLoad)
                && MaxSpeed.Equals(other.MaxSpeed)
                && MaxAccel.Equals(other.MaxAccel)
                && TurnRateRadPerSec.Equals(other.TurnRateRadPerSec)
                && MaxWeaponRange.Equals(other.MaxWeaponRange)
                && PreferredRange.Equals(other.PreferredRange)
                && ProjectileSpeed.Equals(other.ProjectileSpeed)
                && Is3D == other.Is3D
                && CanFire == other.CanFire
                && ProjectilesInheritVelocity == other.ProjectilesInheritVelocity
                && Capabilities == other.Capabilities
                && ActorTags.Equals(other.ActorTags);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriSelfState other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Position);
            hc.Add(Velocity);
            hc.Add(Forward);
            hc.Add(HealthRatio);
            hc.Add(ShieldOrArmorRatio);
            hc.Add(HeatOrResourceLoad);
            hc.Add(MaxSpeed);
            hc.Add(MaxAccel);
            hc.Add(TurnRateRadPerSec);
            hc.Add(MaxWeaponRange);
            hc.Add(PreferredRange);
            hc.Add(ProjectileSpeed);
            hc.Add(Is3D);
            hc.Add(CanFire);
            hc.Add(ProjectilesInheritVelocity);
            hc.Add(Capabilities);
            hc.Add(ActorTags);
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Sensed entity, smart object, hazard, or belief-state track in an actor's tactical neighborhood.
    /// </summary>
    public readonly struct EinheriContact : IEquatable<EinheriContact>
    {
        /// <summary>Opaque game-owned entity or track handle.</summary>
        public readonly ulong HandleId;

        /// <summary>Semantic category of the contact.</summary>
        public readonly EinheriContactKind Kind;

        /// <summary>Sensor, visibility, and engagement capability flags.</summary>
        public readonly EinheriContactFlags Flags;

        /// <summary>World position (live, Last Known Position, or estimated bearing projection).</summary>
        public readonly Vector3 Position;

        /// <summary>World velocity vector (zero if stationary or unknown).</summary>
        public readonly Vector3 Velocity;

        /// <summary>Primary aim point on the contact.</summary>
        public readonly Vector3 AimPosition;

        /// <summary>Normalized health ratio in [0, 1].</summary>
        public readonly float HealthRatio;

        /// <summary>Normalized threat intensity (0 = benign, 1+ = high threat).</summary>
        public readonly float ThreatScore;

        /// <summary>Normalized tactical or loot value (0 = low, 1+ = high value).</summary>
        public readonly float ValueScore;

        /// <summary>Loot category when <see cref="Kind"/> is <see cref="EinheriContactKind.LootDrop"/>.</summary>
        public readonly EinheriLootFilter LootCategory;

        /// <summary>
        /// Packed SAS+ smart-object state snapshot for this contact (default empty if not a smart object).
        /// </summary>
        public readonly SmartObjectSnapshot SmartObject;

        /// <summary>Actor ID currently claiming this contact or smart object, or 0 if unclaimed.</summary>
        public readonly ulong ClaimedByActorId;

        /// <summary>
        /// Spatial position uncertainty in meters (0 for live sight, grows with track age, or
        /// <see cref="float.PositiveInfinity"/> for bearing-only EW tracks).
        /// </summary>
        public readonly float PositionUncertaintyM;

        /// <summary>
        /// True when the contact is actively sensed right now; false when representing a Last Known Position (LKP)
        /// or decayed belief-state track.
        /// </summary>
        public readonly bool IsLiveSensed;

        /// <summary>True if the contact can be directly engaged by weapons or abilities.</summary>
        public bool CanEngage => (Flags & EinheriContactFlags.CanEngage) != 0;

        /// <summary>True if the contact has unobstructed line of sight.</summary>
        public bool HasLineOfSight => (Flags & EinheriContactFlags.HasLineOfSight) != 0;

        /// <summary>True if the contact is a bearing-only EW/radar track.</summary>
        public bool IsBearingOnly => (Flags & EinheriContactFlags.BearingOnly) != 0;

        /// <summary>True if the contact is directly visible.</summary>
        public bool IsVisible => (Flags & EinheriContactFlags.Visible) != 0;

        /// <summary>True if the contact is disabled or wrecked.</summary>
        public bool IsDisabled => (Flags & EinheriContactFlags.IsDisabled) != 0;

        /// <summary>True if the contact is claimed by any actor.</summary>
        public bool IsClaimed => ClaimedByActorId != 0;

        /// <summary>True if the contact is claimed by an actor other than <paramref name="actorId"/>.</summary>
        public bool IsClaimedByOther(uint actorId) => ClaimedByActorId != 0 && ClaimedByActorId != actorId;

        /// <summary>
        /// Initializes an <see cref="EinheriContact"/>.
        /// </summary>
        public EinheriContact(
            ulong handleId,
            EinheriContactKind kind,
            EinheriContactFlags flags,
            Vector3 position,
            Vector3 velocity = default,
            Vector3? aimPosition = null,
            float healthRatio = 1f,
            float threatScore = 0f,
            float valueScore = 0f,
            EinheriLootFilter lootCategory = EinheriLootFilter.None,
            SmartObjectSnapshot smartObject = default,
            ulong claimedByActorId = 0,
            float positionUncertaintyM = 0f,
            bool isLiveSensed = true)
        {
            HandleId = handleId;
            Kind = kind;
            Flags = flags;
            Position = position;
            Velocity = velocity;
            AimPosition = aimPosition ?? position;
            HealthRatio = healthRatio;
            ThreatScore = threatScore;
            ValueScore = valueScore;
            LootCategory = lootCategory;
            SmartObject = smartObject;
            ClaimedByActorId = claimedByActorId;
            PositionUncertaintyM = positionUncertaintyM;
            IsLiveSensed = isLiveSensed;
        }

        /// <summary>Returns a copy of this contact with <see cref="SmartObject"/> replaced.</summary>
        public EinheriContact WithSmartObject(SmartObjectSnapshot smartObject)
        {
            return new EinheriContact(
                HandleId,
                Kind,
                Flags,
                Position,
                Velocity,
                AimPosition,
                HealthRatio,
                ThreatScore,
                ValueScore,
                LootCategory,
                smartObject,
                ClaimedByActorId,
                PositionUncertaintyM,
                IsLiveSensed);
        }

        /// <inheritdoc />
        public bool Equals(EinheriContact other)
        {
            return HandleId == other.HandleId
                && Kind == other.Kind
                && Flags == other.Flags
                && Position.Equals(other.Position)
                && Velocity.Equals(other.Velocity)
                && AimPosition.Equals(other.AimPosition)
                && HealthRatio.Equals(other.HealthRatio)
                && ThreatScore.Equals(other.ThreatScore)
                && ValueScore.Equals(other.ValueScore)
                && LootCategory == other.LootCategory
                && SmartObject.Equals(other.SmartObject)
                && ClaimedByActorId == other.ClaimedByActorId
                && PositionUncertaintyM.Equals(other.PositionUncertaintyM)
                && IsLiveSensed == other.IsLiveSensed;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriContact other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(HandleId);
            hc.Add(Kind);
            hc.Add(Flags);
            hc.Add(Position);
            hc.Add(Velocity);
            hc.Add(AimPosition);
            hc.Add(HealthRatio);
            hc.Add(ThreatScore);
            hc.Add(ValueScore);
            hc.Add(LootCategory);
            hc.Add(SmartObject);
            hc.Add(ClaimedByActorId);
            hc.Add(PositionUncertaintyM);
            hc.Add(IsLiveSensed);
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Contraction/hazard boundary pressure (e.g., shrinking arena ring or radiation boundary).
    /// </summary>
    public readonly struct EinheriZonePressure : IEquatable<EinheriZonePressure>
    {
        /// <summary>Whether an active zone boundary is present.</summary>
        public readonly bool HasActiveZone;

        /// <summary>Center of the safe zone.</summary>
        public readonly Vector3 SafeCenter;

        /// <summary>Current safe radius around <see cref="SafeCenter"/>.</summary>
        public readonly float SafeRadius;

        /// <summary>Signed distance to the safe edge (&gt; 0 inside safe zone, &lt;= 0 outside).</summary>
        public readonly float SignedDistanceToEdge;

        /// <summary>Normalized escape urgency (0 = safely inside, 1+ = urgent escape needed).</summary>
        public readonly float Urgency;

        /// <summary>Unit vector pointing toward safety.</summary>
        public readonly Vector3 EscapeDirection;

        /// <summary>No active zone pressure.</summary>
        public static EinheriZonePressure None => default;

        /// <summary>
        /// Initializes an <see cref="EinheriZonePressure"/>.
        /// </summary>
        public EinheriZonePressure(
            bool hasActiveZone,
            Vector3 safeCenter,
            float safeRadius,
            float signedDistanceToEdge,
            float urgency,
            Vector3 escapeDirection = default)
        {
            HasActiveZone = hasActiveZone;
            SafeCenter = safeCenter;
            SafeRadius = safeRadius;
            SignedDistanceToEdge = signedDistanceToEdge;
            Urgency = urgency;
            EscapeDirection = escapeDirection;
        }

        /// <inheritdoc />
        public bool Equals(EinheriZonePressure other)
        {
            return HasActiveZone == other.HasActiveZone
                && SafeCenter.Equals(other.SafeCenter)
                && SafeRadius.Equals(other.SafeRadius)
                && SignedDistanceToEdge.Equals(other.SignedDistanceToEdge)
                && Urgency.Equals(other.Urgency)
                && EscapeDirection.Equals(other.EscapeDirection);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is EinheriZonePressure other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            return HashCode.Combine(HasActiveZone, SafeCenter, SafeRadius, SignedDistanceToEdge, Urgency, EscapeDirection);
        }
    }

    /// <summary>
    /// Zero-allocation per-tick world observation passed to <see cref="IEinherjarBrain.Decide"/>.
    /// </summary>
    public readonly ref struct EinheriObservation
    {
        /// <summary>Tick timing and identity metadata.</summary>
        public readonly EinheriTickContext Tick;

        /// <summary>Controlled actor state and kinematic/weapon capabilities.</summary>
        public readonly EinheriSelfState Self;

        /// <summary>Span of sensed tactical contacts for this tick.</summary>
        public readonly ReadOnlySpan<EinheriContact> Contacts;

        /// <summary>Active zone/boundary pressure.</summary>
        public readonly EinheriZonePressure Zone;

        /// <summary>Execution feedback from the previous tactical intent.</summary>
        public readonly EinheriExecutionFeedback LastFeedback;

        /// <summary>Optional custom reachability and LOS model provided by the host game.</summary>
        public readonly IEinheriMotionModel? Motion;

        /// <summary>Optional SAS+ smart-object ontology shared by the host simulation.</summary>
        public readonly SmartObjectOntology? Ontology;

        /// <summary>
        /// Initializes an <see cref="EinheriObservation"/>.
        /// </summary>
        public EinheriObservation(
            EinheriTickContext tick,
            EinheriSelfState self,
            ReadOnlySpan<EinheriContact> contacts,
            EinheriZonePressure zone = default,
            EinheriExecutionFeedback lastFeedback = default,
            IEinheriMotionModel? motion = null,
            SmartObjectOntology? ontology = null)
        {
            Tick = tick;
            Self = self;
            Contacts = contacts;
            Zone = zone;
            LastFeedback = lastFeedback;
            Motion = motion;
            Ontology = ontology;
        }

        /// <summary>
        /// Materializes a heap-allocated <see cref="EinheriObservationSummary"/> DTO suitable for
        /// asynchronous diagnostics, replay logging, or Hamr inspection.
        /// </summary>
        public EinheriObservationSummary ToSummary()
        {
            EinheriContact[] copied = Contacts.Length == 0 ? Array.Empty<EinheriContact>() : Contacts.ToArray();
            return new EinheriObservationSummary(
                Tick,
                Self,
                copied,
                Zone,
                LastFeedback,
                Motion != null,
                Ontology);
        }
    }

    /// <summary>
    /// Heap-allocated snapshot DTO produced by <see cref="EinheriObservation.ToSummary"/> for Hamr and telemetry.
    /// </summary>
    public sealed class EinheriObservationSummary
    {
        /// <summary>Tick timing and identity metadata.</summary>
        public EinheriTickContext Tick { get; }

        /// <summary>Controlled actor state.</summary>
        public EinheriSelfState Self { get; }

        /// <summary>Snapshot copy of sensed contacts.</summary>
        public IReadOnlyList<EinheriContact> Contacts { get; }

        /// <summary>Zone boundary pressure.</summary>
        public EinheriZonePressure Zone { get; }

        /// <summary>Previous intent execution feedback.</summary>
        public EinheriExecutionFeedback LastFeedback { get; }

        /// <summary>Whether the observation carried a custom <see cref="IEinheriMotionModel"/>.</summary>
        public bool HasCustomMotionModel { get; }

        /// <summary>Optional SAS+ smart-object ontology carried by the observation.</summary>
        public SmartObjectOntology? Ontology { get; }

        /// <summary>
        /// Initializes an <see cref="EinheriObservationSummary"/>.
        /// </summary>
        public EinheriObservationSummary(
            EinheriTickContext tick,
            EinheriSelfState self,
            IReadOnlyList<EinheriContact> contacts,
            EinheriZonePressure zone,
            EinheriExecutionFeedback lastFeedback,
            bool hasCustomMotionModel,
            SmartObjectOntology? ontology = null)
        {
            Tick = tick;
            Self = self;
            Contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
            Zone = zone;
            LastFeedback = lastFeedback;
            HasCustomMotionModel = hasCustomMotionModel;
            Ontology = ontology;
        }
    }
}
