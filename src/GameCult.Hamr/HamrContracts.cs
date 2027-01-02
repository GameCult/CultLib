using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;

namespace GameCult.Hamr
{
    /// <summary>
    /// Execution mode driving the actor during a Hamr command window.
    /// </summary>
    public enum HamrMode : byte
    {
        /// <summary>Execute an explicit <see cref="TacticalIntent"/> constructed from <see cref="HamrIntentDto"/>.</summary>
        Intent = 0,

        /// <summary>Delegate tick-by-tick decisions to a registered <see cref="IEinherjarBrain"/>.</summary>
        Brain = 1,

        /// <summary>Bypass high-level intent/brain planning and submit <see cref="TacticalIntentKind.RawOverride"/> physics probes.</summary>
        Raw = 2,

        /// <summary>Delegate tick-by-tick decisions to an ad-hoc reactive <see cref="EinherjarPolicyBrain"/>.</summary>
        Policy = 3
    }

    /// <summary>
    /// Reason a Hamr command window terminated.
    /// </summary>
    public enum HamrWindowEndReason : byte
    {
        /// <summary>The requested <c>duration_s</c> elapsed normally.</summary>
        DurationElapsed = 0,

        /// <summary>A cross-mode <c>break_when</c> rule fired early.</summary>
        BreakWhen = 1,

        /// <summary>A policy branch marked <c>interrupt: true</c> activated on a rising edge.</summary>
        BranchInterrupt = 2,

        /// <summary>Transactional compilation of <c>policy</c> or <c>break_when</c> failed before execution.</summary>
        PolicyCompileError = 3,

        /// <summary>Command specified <c>duration_s == 0</c> (immediate snapshot).</summary>
        ZeroDuration = 4,

        /// <summary>
        /// Opaque early stop in a multi-seat session caused by another seat's shorter duration,
        /// interrupt, or compile error. Never leaks peer rule names, branches, or diagnostics.
        /// </summary>
        PeerWindowEnded = 5,

        /// <summary>A seat-scoped host wake alert fired via <see cref="IHamrAlertSeat"/>.</summary>
        HostAlert = 6
    }

    /// <summary>
    /// Participation status of a seat in a multi-seat <see cref="HamrSession"/>.
    /// </summary>
    public enum HamrSeatStatus : byte
    {
        /// <summary>Seat is participating in command barriers and executing its submitted commands.</summary>
        Active = 0,

        /// <summary>Seat missed a barrier timeout under <see cref="HamrSeatTimeoutPolicy.HoldOnce"/> and held for one step.</summary>
        TimedOutHold = 1,

        /// <summary>Seat forfeited under <see cref="HamrSeatTimeoutPolicy.Forfeit"/> and no longer blocks barriers.</summary>
        Forfeited = 2,

        /// <summary>Seat disconnected via <c>quit: true</c> and no longer blocks barriers.</summary>
        Quit = 3
    }

    /// <summary>
    /// Policy applied to seats that fail to submit a command before <see cref="HamrSessionOptions.SeatCommandTimeoutSec"/> elapses.
    /// </summary>
    public enum HamrSeatTimeoutPolicy : byte
    {
        /// <summary>Inject a deterministic Hold for the timed-out step and restore the seat to <see cref="HamrSeatStatus.Active"/> on the next step.</summary>
        HoldOnce = 0,

        /// <summary>Permanently mark the seat <see cref="HamrSeatStatus.Forfeited"/> so it runs Hold and no longer blocks barriers.</summary>
        Forfeit = 1
    }

    /// <summary>
    /// Policy applied when a seat submits <c>quit: true</c> in a multi-seat session.
    /// </summary>
    public enum HamrSeatQuitPolicy : byte
    {
        /// <summary>Disconnect only the quitting seat (which runs Hold afterward); exit the session when the last active seat quits.</summary>
        SeatDisconnect = 0,

        /// <summary>Terminate the entire multi-seat session immediately after the current step completes.</summary>
        TerminateSession = 1
    }

    /// <summary>
    /// Visual capture mode controlling PNG/MP4 generation and render settling for a Hamr step.
    /// </summary>
    public enum HamrCaptureMode : byte
    {
        /// <summary>Headless visionless telemetry: skips render flushes, settle frames, PNGs, and FFmpeg.</summary>
        None = 0,

        /// <summary>Captures a single end-of-window PNG frame; skips mid-window sequence frames and FFmpeg.</summary>
        FrameOnly = 1,

        /// <summary>Captures mid-window sequence frames, muxes MP4 clip via FFmpeg, and captures end-of-window PNG.</summary>
        VideoAndFrame = 2
    }

    /// <summary>
    /// Rich semantic descriptor for the controlled actor or a sensed contact, supplied by
    /// <see cref="IHamrRichTelemetryHost"/> and sanitized before serialization.
    /// </summary>
    public sealed class HamrContactDescriptor
    {
        /// <summary>Maximum tags retained after sanitization.</summary>
        public const int MaxTags = 8;

        /// <summary>Maximum stats entries retained after sanitization.</summary>
        public const int MaxStats = 12;

        /// <summary>Human- or agent-readable display name.</summary>
        [JsonPropertyName("display_name")]
        public string? DisplayName { get; set; }

        /// <summary>Semantic category label (e.g. hull class, faction, item tier).</summary>
        [JsonPropertyName("category")]
        public string? Category { get; set; }

        /// <summary>Bounded list of semantic tags (capped at <see cref="MaxTags"/>).</summary>
        [JsonPropertyName("tags")]
        public List<string>? Tags { get; set; }

        /// <summary>Bounded dictionary of finite scalar stats (capped at <see cref="MaxStats"/>).</summary>
        [JsonPropertyName("stats")]
        public Dictionary<string, float>? Stats { get; set; }

        /// <summary>
        /// Returns a sanitized defensive copy enforcing tag/stat bounds and finite scalar values.
        /// </summary>
        public static HamrContactDescriptor? Sanitize(HamrContactDescriptor? raw)
        {
            if (raw == null)
            {
                return null;
            }

            List<string>? sanitizedTags = null;
            if (raw.Tags != null && raw.Tags.Count > 0)
            {
                sanitizedTags = new List<string>(Math.Min(raw.Tags.Count, MaxTags));
                for (int i = 0; i < raw.Tags.Count && sanitizedTags.Count < MaxTags; i++)
                {
                    string? tag = raw.Tags[i];
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        sanitizedTags.Add(tag!.Trim());
                    }
                }
            }

            Dictionary<string, float>? sanitizedStats = null;
            if (raw.Stats != null && raw.Stats.Count > 0)
            {
                sanitizedStats = new Dictionary<string, float>(Math.Min(raw.Stats.Count, MaxStats), StringComparer.Ordinal);
                foreach (KeyValuePair<string, float> kv in raw.Stats)
                {
                    if (sanitizedStats.Count >= MaxStats)
                    {
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(kv.Key))
                    {
                        continue;
                    }
                    float safeVal = float.IsFinite(kv.Value) ? kv.Value : 0f;
                    sanitizedStats[kv.Key.Trim()] = safeVal;
                }
            }

            return new HamrContactDescriptor
            {
                DisplayName = string.IsNullOrWhiteSpace(raw.DisplayName) ? null : raw.DisplayName!.Trim(),
                Category = string.IsNullOrWhiteSpace(raw.Category) ? null : raw.Category!.Trim(),
                Tags = sanitizedTags,
                Stats = sanitizedStats
            };
        }
    }

    /// <summary>
    /// Scalar trajectory summary across a simulation window.
    /// </summary>
    public sealed class HamrScalarRangeDto
    {
        /// <summary>Value on the first tick of the window.</summary>
        [JsonPropertyName("start")]
        public float Start { get; set; }

        /// <summary>Minimum value observed across the window.</summary>
        [JsonPropertyName("min")]
        public float Min { get; set; }

        /// <summary>Maximum value observed across the window.</summary>
        [JsonPropertyName("max")]
        public float Max { get; set; }

        /// <summary>Value on the final tick of the window.</summary>
        [JsonPropertyName("end")]
        public float End { get; set; }

        /// <summary>Net change (<c>end - start</c>).</summary>
        [JsonPropertyName("delta")]
        public float Delta { get; set; }
    }

    /// <summary>
    /// Structured notable event recorded within a <see cref="HamrWindowDigestDto"/>.
    /// </summary>
    public sealed class HamrDigestEventDto
    {
        /// <summary>Simulation timestamp in seconds when the event occurred.</summary>
        [JsonPropertyName("sim_time_s")]
        public double SimTimeS { get; set; }

        /// <summary>Canonical event kind (e.g. <c>damage_taken</c>, <c>healed</c>, <c>overheat_warning</c>).</summary>
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        /// <summary>Optional entity handle associated with the event (0 if none).</summary>
        [JsonPropertyName("subject_handle")]
        public ulong SubjectHandle { get; set; }

        /// <summary>Optional actor-relative bearing in degrees in <c>[-180, +180]</c> (0 = ahead, +90 = right, -90 = left).</summary>
        [JsonPropertyName("bearing_deg")]
        public float? BearingDeg { get; set; }

        /// <summary>Optional distance in meters from the actor.</summary>
        [JsonPropertyName("distance_m")]
        public float? DistanceM { get; set; }

        /// <summary>Optional signed scalar delta (e.g. health change).</summary>
        [JsonPropertyName("delta")]
        public float? Delta { get; set; }

        /// <summary>Optional short detail string.</summary>
        [JsonPropertyName("detail")]
        public string? Detail { get; set; }
    }

    /// <summary>
    /// Compact kinematic, survival, threat, and event digest aggregated across a simulation window.
    /// </summary>
    public sealed class HamrWindowDigestDto
    {
        /// <summary>Total simulated duration accumulated in this window (seconds).</summary>
        [JsonPropertyName("sim_duration_s")]
        public double SimDurationS { get; set; }

        /// <summary>Total simulation ticks accumulated in this window.</summary>
        [JsonPropertyName("ticks")]
        public int Ticks { get; set; }

        /// <summary>Straight-line distance between window start and end positions (meters).</summary>
        [JsonPropertyName("net_displacement_m")]
        public float NetDisplacementM { get; set; }

        /// <summary>Total integrated path length traveled during the window (meters).</summary>
        [JsonPropertyName("path_distance_m")]
        public float PathDistanceM { get; set; }

        /// <summary>Average speed (<c>path_distance_m / sim_duration_s</c>).</summary>
        [JsonPropertyName("avg_speed")]
        public float AvgSpeed { get; set; }

        /// <summary>Health ratio trajectory across the window.</summary>
        [JsonPropertyName("health")]
        public HamrScalarRangeDto Health { get; set; } = new HamrScalarRangeDto();

        /// <summary>Heat or resource load trajectory across the window.</summary>
        [JsonPropertyName("heat_or_resource")]
        public HamrScalarRangeDto HeatOrResource { get; set; } = new HamrScalarRangeDto();

        /// <summary>Peak simultaneous engageable hostile combatant count observed in this window.</summary>
        [JsonPropertyName("peak_hostile_count")]
        public int PeakHostileCount { get; set; }

        /// <summary>Minimum distance to an engageable hostile combatant observed in this window, or null if none.</summary>
        [JsonPropertyName("min_hostile_dist_m")]
        public float? MinHostileDistM { get; set; }

        /// <summary>Cumulative simulated time spent in <see cref="EinheriIntentStatus.Blocked"/> during this window.</summary>
        [JsonPropertyName("blocked_time_s")]
        public float BlockedTimeS { get; set; }

        /// <summary>Per-leaf-branch dwell time in seconds accumulated during this window.</summary>
        [JsonPropertyName("branch_dwell_s")]
        public Dictionary<string, float> BranchDwellS { get; set; } = new Dictionary<string, float>();

        /// <summary>Capped list of notable events observed during this window.</summary>
        [JsonPropertyName("notable_events")]
        public List<HamrDigestEventDto> NotableEvents { get; set; } = new List<HamrDigestEventDto>();

        /// <summary>Number of events dropped due to the digest event cap.</summary>
        [JsonPropertyName("events_dropped")]
        public int EventsDropped { get; set; }
    }

    /// <summary>Serializable sensor entry in <c>schema.json</c>.</summary>
    public sealed class HamrSensorSchemaDto
    {
        /// <summary>Fully qualified sensor wire name (<c>namespace.property</c>).</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Sensor namespace prefix.</summary>
        [JsonPropertyName("namespace")]
        public string Namespace { get; set; } = string.Empty;

        /// <summary>Sensor property name.</summary>
        [JsonPropertyName("property")]
        public string Property { get; set; } = string.Empty;

        /// <summary>True when only valid inside policy branch expressions.</summary>
        [JsonPropertyName("policy_only")]
        public bool PolicyOnly { get; set; }
    }

    /// <summary>Serializable function entry in <c>schema.json</c>.</summary>
    public sealed class HamrFunctionSchemaDto
    {
        /// <summary>Function wire name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Required argument count.</summary>
        [JsonPropertyName("arity")]
        public int Arity { get; set; }
    }

    /// <summary>Serializable smart-object state variable entry in <c>schema.json</c>.</summary>
    public sealed class HamrOntologyStateVarSchemaDto
    {
        /// <summary>State variable wire name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Allowed value wire names.</summary>
        [JsonPropertyName("values")]
        public List<string> Values { get; set; } = new List<string>();
    }

    /// <summary>Serializable smart-object affordance entry in <c>schema.json</c>.</summary>
    public sealed class HamrOntologyAffordanceSchemaDto
    {
        /// <summary>Canonical snake_case affordance wire name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Required actor capabilities.</summary>
        [JsonPropertyName("required_capabilities")]
        public EinheriCapabilities RequiredCapabilities { get; set; }
    }

    /// <summary>Serializable smart-object archetype entry in <c>schema.json</c>.</summary>
    public sealed class HamrOntologyArchetypeSchemaDto
    {
        /// <summary>Archetype wire name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Nominal interaction range in meters.</summary>
        [JsonPropertyName("interaction_range")]
        public float InteractionRange { get; set; }

        /// <summary>State variables declared on this archetype.</summary>
        [JsonPropertyName("state_vars")]
        public List<HamrOntologyStateVarSchemaDto> StateVars { get; set; } = new List<HamrOntologyStateVarSchemaDto>();

        /// <summary>Affordances declared on this archetype.</summary>
        [JsonPropertyName("affordances")]
        public List<HamrOntologyAffordanceSchemaDto> Affordances { get; set; } = new List<HamrOntologyAffordanceSchemaDto>();
    }

    /// <summary>
    /// Live compiler-backed session schema written to <c>schema.json</c> alongside <c>ready.json</c>.
    /// </summary>
    public sealed class HamrSchemaDto
    {
        /// <summary>All compiler-recognized sensors.</summary>
        [JsonPropertyName("sensors")]
        public List<HamrSensorSchemaDto> Sensors { get; set; } = new List<HamrSensorSchemaDto>();

        /// <summary>All compiler-recognized numeric functions.</summary>
        [JsonPropertyName("functions")]
        public List<HamrFunctionSchemaDto> Functions { get; set; } = new List<HamrFunctionSchemaDto>();

        /// <summary>Canonical snake_case names of <see cref="TacticalIntentKind"/>.</summary>
        [JsonPropertyName("intent_kinds")]
        public List<string> IntentKinds { get; set; } = new List<string>();

        /// <summary>Canonical snake_case names of <see cref="EinheriLootFilter"/>.</summary>
        [JsonPropertyName("loot_filters")]
        public List<string> LootFilters { get; set; } = new List<string>();

        /// <summary>Canonical snake_case names of <see cref="EinheriFirePolicy"/>.</summary>
        [JsonPropertyName("fire_policies")]
        public List<string> FirePolicies { get; set; } = new List<string>();

        /// <summary>Registered brain wire names.</summary>
        [JsonPropertyName("registered_brains")]
        public List<string> RegisteredBrains { get; set; } = new List<string>();

        /// <summary>Supported <see cref="HamrCaptureMode"/> wire names.</summary>
        [JsonPropertyName("capture_modes")]
        public List<string> CaptureModes { get; set; } = new List<string>();

        /// <summary>Smart-object ontology archetypes registered by the host.</summary>
        [JsonPropertyName("ontology_archetypes")]
        public List<HamrOntologyArchetypeSchemaDto> OntologyArchetypes { get; set; } = new List<HamrOntologyArchetypeSchemaDto>();
    }

    /// <summary>
    /// Serializable DTO mapping 1:1 to <see cref="EinheriRawInput"/> (plus optional convenience axes)
    /// for low-level physics probes.
    /// </summary>
    public sealed class HamrRawInputDto
    {
        /// <summary>Normalized 3D movement/thrust axis <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("move_axis")]
        public float[]? MoveAxis { get; set; }

        /// <summary>Desired world aim direction <c>[x, y, z]</c> when <see cref="HasAimDirection"/> is true.</summary>
        [JsonPropertyName("aim_direction")]
        public float[]? AimDirection { get; set; }

        /// <summary>Primary weapon trigger value in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("primary_fire")]
        public float? PrimaryFire { get; set; }

        /// <summary>Secondary weapon trigger value in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("secondary_fire")]
        public float? SecondaryFire { get; set; }

        /// <summary>Game-defined auxiliary action bitmask.</summary>
        [JsonPropertyName("action_mask")]
        public uint? ActionMask { get; set; }

        /// <summary>Whether <see cref="AimDirection"/> is populated.</summary>
        [JsonPropertyName("has_aim_direction")]
        public bool? HasAimDirection { get; set; }

        /// <summary>Optional convenience forward/backward throttle in <c>[-1, 1]</c> mapped to <c>MoveAxis.Z</c> when <see cref="MoveAxis"/> is omitted.</summary>
        [JsonPropertyName("throttle")]
        public float? Throttle { get; set; }

        /// <summary>Optional convenience steering input in <c>[-1, 1]</c> mapped to <c>MoveAxis.X</c> when <see cref="MoveAxis"/> is omitted.</summary>
        [JsonPropertyName("steer")]
        public float? Steer { get; set; }

        /// <summary>Optional convenience lateral strafe input in <c>[-1, 1]</c> mapped to <c>MoveAxis.X</c> when <see cref="MoveAxis"/> is omitted.</summary>
        [JsonPropertyName("strafe")]
        public float? Strafe { get; set; }

        /// <summary>Optional convenience vertical thrust input in <c>[-1, 1]</c> mapped to <c>MoveAxis.Y</c> when <see cref="MoveAxis"/> is omitted.</summary>
        [JsonPropertyName("vertical")]
        public float? Vertical { get; set; }

        /// <summary>Optional convenience primary fire flag mapped to <see cref="PrimaryFire"/> = 1 when set.</summary>
        [JsonPropertyName("fire")]
        public bool? Fire { get; set; }

        /// <summary>Optional convenience boost flag mapped to bit 0 of <see cref="ActionMask"/> when set.</summary>
        [JsonPropertyName("boost")]
        public bool? Boost { get; set; }

        /// <summary>Converts this DTO to an <see cref="EinheriRawInput"/>.</summary>
        public EinheriRawInput ToRawInput()
        {
            Vector3 moveAxis;
            if (MoveAxis != null && MoveAxis.Length >= 3)
            {
                moveAxis = HamrJson.ToVector3(MoveAxis);
            }
            else if (MoveAxis != null && MoveAxis.Length == 2)
            {
                moveAxis = new Vector3(
                    SanitizeFinite(MoveAxis[0]),
                    SanitizeFinite(Vertical ?? 0f),
                    SanitizeFinite(MoveAxis[1]));
            }
            else
            {
                float x = Math.Clamp(SanitizeFinite(Strafe ?? 0f) + SanitizeFinite(Steer ?? 0f), -1f, 1f);
                float y = Math.Clamp(SanitizeFinite(Vertical ?? 0f), -1f, 1f);
                float z = Math.Clamp(SanitizeFinite(Throttle ?? 0f), -1f, 1f);
                moveAxis = new Vector3(x, y, z);
            }

            Vector3 aimDir = AimDirection != null ? HamrJson.ToVector3(AimDirection) : Vector3.Zero;
            bool hasAim = HasAimDirection ?? (AimDirection != null && aimDir.LengthSquared() > 1e-6f);
            float primary = Math.Clamp(SanitizeFinite(PrimaryFire ?? (Fire == true ? 1f : 0f)), 0f, 1f);
            float secondary = Math.Clamp(SanitizeFinite(SecondaryFire ?? 0f), 0f, 1f);
            uint mask = (ActionMask ?? 0u) | (Boost == true ? 1u : 0u);

            return new EinheriRawInput(moveAxis, aimDir, primary, secondary, mask, hasAim);
        }

        private static float SanitizeFinite(float v) => float.IsFinite(v) ? v : 0f;
    }

    /// <summary>
    /// Serializable DTO mapping 1:1 to <see cref="TacticalIntent"/> with optional
    /// <see cref="SmartObjectOntology"/> resolution for <see cref="AffordanceName"/>.
    /// </summary>
    public sealed class HamrIntentDto
    {
        /// <summary>Tactical intent kind.</summary>
        [JsonPropertyName("kind")]
        public TacticalIntentKind Kind { get; set; } = TacticalIntentKind.Hold;

        /// <summary>Target contact handle ID (or 0 when none).</summary>
        [JsonPropertyName("target_handle")]
        public ulong TargetHandle { get; set; }

        /// <summary>Primary world-space goal or destination <c>[x, y, z]</c> (or <c>[x, z]</c>).</summary>
        [JsonPropertyName("position")]
        public float[]? Position { get; set; }

        /// <summary>Optional secondary world-space position (e.g. move goal while engaging).</summary>
        [JsonPropertyName("secondary_position")]
        public float[]? SecondaryPosition { get; set; }

        /// <summary>Arrival or interaction tolerance in meters.</summary>
        [JsonPropertyName("tolerance_m")]
        public float? ToleranceM { get; set; }

        /// <summary>Explicit standoff or orbit radius in world units (overrides <see cref="RangeRatio"/> when set).</summary>
        [JsonPropertyName("desired_range")]
        public float? DesiredRange { get; set; }

        /// <summary>Normalized standoff range ratio relative to actor's preferred range.</summary>
        [JsonPropertyName("range_ratio")]
        public float? RangeRatio { get; set; }

        /// <summary>Orbit arc angle in radians for flanking maneuvers.</summary>
        [JsonPropertyName("orbit_arc_rad")]
        public float? OrbitArcRad { get; set; }

        /// <summary>Preferred orbit/flank side sign (<c>+1</c> or <c>-1</c>).</summary>
        [JsonPropertyName("side_sign")]
        public float? SideSign { get; set; }

        /// <summary>Preferred altitude/hover hint in meters.</summary>
        [JsonPropertyName("altitude_hint_m")]
        public float? AltitudeHintM { get; set; }

        /// <summary>Normalized movement speed bias/scale in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("speed_bias")]
        public float? SpeedBias { get; set; }

        /// <summary>Whether the actor should prefer cover along the route.</summary>
        [JsonPropertyName("prefer_cover")]
        public bool? PreferCover { get; set; }

        /// <summary>Whether self-repair/healing is permitted during execution.</summary>
        [JsonPropertyName("allow_self_heal")]
        public bool? AllowSelfHeal { get; set; }

        /// <summary>Loot category filter when <see cref="Kind"/> is <see cref="TacticalIntentKind.LootNearest"/>.</summary>
        [JsonPropertyName("loot_filter")]
        public EinheriLootFilter? LootFilter { get; set; }

        /// <summary>Weapon fire discipline.</summary>
        [JsonPropertyName("fire_policy")]
        public EinheriFirePolicy? FirePolicy { get; set; }

        /// <summary>Canonical snake_case affordance name resolved against <see cref="IHamrHost.Ontology"/>.</summary>
        [JsonPropertyName("affordance_name")]
        public string? AffordanceName { get; set; }

        /// <summary>Optional diagnostic reason code.</summary>
        [JsonPropertyName("reason_code")]
        public uint ReasonCode { get; set; }

        /// <summary>
        /// Materializes a <see cref="TacticalIntent"/>, resolving <see cref="AffordanceName"/> via
        /// <paramref name="ontology"/> when present.
        /// </summary>
        public TacticalIntent ToTacticalIntent(
            SmartObjectOntology? ontology,
            float preferredRange,
            out string? unresolvedAffordanceName)
        {
            unresolvedAffordanceName = null;
            AffordanceHandle affordance = default;
            if (!string.IsNullOrWhiteSpace(AffordanceName))
            {
                string trimmed = AffordanceName!.Trim();
                if (ontology != null && ontology.TryResolveAffordanceWireName(trimmed, out AffordanceHandle resolved))
                {
                    affordance = resolved;
                }
                else
                {
                    unresolvedAffordanceName = trimmed;
                }
            }

            float altitudeHint = AltitudeHintM.HasValue && float.IsFinite(AltitudeHintM.Value)
                ? AltitudeHintM.Value
                : 0f;

            Vector3 primaryPos = Position != null && Position.Length > 0
                ? HamrJson.ToVector3(Position, altitudeHint)
                : Vector3.Zero;
            Vector3 secondaryPos = SecondaryPosition != null && SecondaryPosition.Length > 0
                ? HamrJson.ToVector3(SecondaryPosition, altitudeHint)
                : Vector3.Zero;

            float desiredRange = 0f;
            if (DesiredRange.HasValue && float.IsFinite(DesiredRange.Value))
            {
                desiredRange = MathF.Max(0f, DesiredRange.Value);
            }
            else if (RangeRatio.HasValue && float.IsFinite(RangeRatio.Value))
            {
                float basis = preferredRange > 0f && float.IsFinite(preferredRange) ? preferredRange : 1f;
                desiredRange = MathF.Max(0f, RangeRatio.Value * basis);
            }

            float speedScale = SpeedBias.HasValue && float.IsFinite(SpeedBias.Value)
                ? Math.Clamp(SpeedBias.Value, 0f, 1f)
                : (Kind == TacticalIntentKind.Hold ? 0f : 1f);

            float toleranceM = ToleranceM.HasValue && float.IsFinite(ToleranceM.Value)
                ? MathF.Max(0f, ToleranceM.Value)
                : 0f;
            float orbitArcRad = OrbitArcRad.HasValue && float.IsFinite(OrbitArcRad.Value)
                ? OrbitArcRad.Value
                : 0f;
            float sideSign = SideSign.HasValue && float.IsFinite(SideSign.Value)
                ? SideSign.Value
                : 0f;
            bool preferCover = PreferCover ?? false;
            bool allowSelfHeal = AllowSelfHeal ?? false;

            EinheriFirePolicy firePolicy = FirePolicy ?? DefaultFirePolicy(Kind);
            EinheriLootFilter lootFilter = LootFilter ?? DefaultLootFilter(Kind);

            return new TacticalIntent(
                Kind,
                targetHandle: TargetHandle,
                targetPosition: primaryPos,
                secondaryPosition: secondaryPos,
                desiredRange: desiredRange,
                speedScale: speedScale,
                firePolicy: firePolicy,
                lootFilter: lootFilter,
                rawInput: default,
                affordance: affordance,
                reasonCode: ReasonCode,
                toleranceM: toleranceM,
                orbitArcRad: orbitArcRad,
                sideSign: sideSign,
                altitudeHintM: altitudeHint,
                preferCover: preferCover,
                allowSelfHeal: allowSelfHeal);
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
    /// Test-only developer operation applied exclusively through <see cref="IHamrHost.ApplyDevOp"/>
    /// and never exposed through <see cref="IEinheri"/>.
    /// </summary>
    public sealed class HamrDevOp
    {
        /// <summary>Optional teleport coordinates <c>[x, y, z]</c> or <c>[x, z]</c>.</summary>
        [JsonPropertyName("teleport")]
        public float[]? Teleport { get; set; }

        /// <summary>Optional archetype/hull/chassis identifier to swap the actor into.</summary>
        [JsonPropertyName("swap_archetype")]
        public string? SwapArchetype { get; set; }

        /// <summary>When true, requests the host to reset actor/world state.</summary>
        [JsonPropertyName("reset")]
        public bool Reset { get; set; }

        /// <summary>Optional custom host-defined operation name.</summary>
        [JsonPropertyName("custom_op")]
        public string? CustomOp { get; set; }

        /// <summary>Optional JSON or string payload accompanying <see cref="CustomOp"/>.</summary>
        [JsonPropertyName("custom_payload")]
        public string? CustomPayload { get; set; }
    }

    /// <summary>
    /// Command file payload read from <c>cmd_NNNN.json</c>.
    /// </summary>
    public sealed class HamrStepCommand
    {
        /// <summary>Simulated window duration in seconds (0 captures immediately without stepping physics).</summary>
        [JsonPropertyName("duration_s")]
        public double? DurationS { get; set; }

        /// <summary>
        /// When true in a multi-seat session, this seat continues executing across shorter peer windows
        /// without blocking intermediate barriers until its own window target elapses, an alert/interrupt fires,
        /// or the session terminates.
        /// </summary>
        [JsonPropertyName("auto_hold")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool AutoHold { get; set; }

        /// <summary>
        /// Optional absolute simulation timestamp in seconds until which this seat holds across peer windows
        /// (implies <see cref="AutoHold"/> behavior). Mutually exclusive with <see cref="DurationS"/>.
        /// Deltas &lt;= 1e-6s snap to 0.0 (<see cref="HamrWindowEndReason.ZeroDuration"/>).
        /// Because <see cref="EinheriTickContext.ElapsedTimeSec"/> is float32, ULP granularity at
        /// <c>t &gt;= 256s</c> can add at most 1 tick after fractional wakes.
        /// </summary>
        [JsonPropertyName("auto_hold_until_s")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? AutoHoldUntilS { get; set; }

        /// <summary>Viewport frame capture rate in Hz while the window runs.</summary>
        [JsonPropertyName("capture_fps")]
        public double? CaptureFps { get; set; }

        /// <summary>Optional visual capture mode override for this step.</summary>
        [JsonPropertyName("capture_mode")]
        public HamrCaptureMode? CaptureMode { get; set; }

        /// <summary>Execution mode (<see cref="HamrMode.Intent"/>, <see cref="HamrMode.Brain"/>, <see cref="HamrMode.Raw"/>, or <see cref="HamrMode.Policy"/>).</summary>
        [JsonPropertyName("mode")]
        public HamrMode? Mode { get; set; }

        /// <summary>Tactical intent specification used when <see cref="Mode"/> is <see cref="HamrMode.Intent"/>.</summary>
        [JsonPropertyName("intent")]
        public HamrIntentDto? Intent { get; set; }

        /// <summary>Registered brain ID or architecture name used when <see cref="Mode"/> is <see cref="HamrMode.Brain"/>.</summary>
        [JsonPropertyName("brain_id")]
        public string? BrainId { get; set; }

        /// <summary>Direct raw probe payload used when <see cref="Mode"/> is <see cref="HamrMode.Raw"/>.</summary>
        [JsonPropertyName("raw")]
        public HamrRawInputDto? Raw { get; set; }

        /// <summary>Reactive policy DSL payload used when <see cref="Mode"/> is <see cref="HamrMode.Policy"/>.</summary>
        [JsonPropertyName("policy")]
        public HamrPolicyDto? Policy { get; set; }

        /// <summary>Pythonic reactive policy DSL source payload used when <see cref="Mode"/> is <see cref="HamrMode.Policy"/>.</summary>
        [JsonPropertyName("policy_source")]
        public string? PolicySource { get; set; }

        /// <summary>Cross-mode early-exit interrupt rules evaluated after each simulation tick.</summary>
        [JsonPropertyName("break_when")]
        [JsonConverter(typeof(HamrBreakRuleListConverter))]
        public List<HamrBreakRuleDto>? BreakWhen { get; set; }

        /// <summary>Optional camera yaw override in degrees.</summary>
        [JsonPropertyName("look_yaw_deg")]
        public float? LookYawDeg { get; set; }

        /// <summary>Optional camera pitch override in degrees.</summary>
        [JsonPropertyName("look_pitch_deg")]
        public float? LookPitchDeg { get; set; }

        /// <summary>Optional host camera mode identifier.</summary>
        [JsonPropertyName("camera_mode")]
        public string? CameraMode { get; set; }

        /// <summary>Test-only dev operations applied via <see cref="IHamrHost.ApplyDevOp"/> before stepping.</summary>
        [JsonPropertyName("dev_ops")]
        public List<HamrDevOp>? DevOps { get; set; }

        /// <summary>When true, requests host shutdown after this step state is written.</summary>
        [JsonPropertyName("quit")]
        public bool Quit { get; set; }

        /// <summary>Optional scenario file path applied via <see cref="IHamrDirectorHost.ApplyScenario"/> before stepping.</summary>
        [JsonPropertyName("scenario_path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ScenarioPath { get; set; }

        /// <summary>Optional inline scenario payload applied via <see cref="IHamrDirectorHost.ApplyScenario"/> before stepping.</summary>
        [JsonPropertyName("scenario")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Scenario { get; set; }

        /// <summary>Optional timeline cues scheduled via <see cref="IHamrDirectorHost.ScheduleCues"/> before stepping.</summary>
        [JsonPropertyName("cues")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<HamrTimelineCueDto>? Cues { get; set; }

        /// <summary>Optional bookmark name recorded via <see cref="IHamrRewindHost.RecordBookmark"/> at the end of the step.</summary>
        [JsonPropertyName("bookmark")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Bookmark { get; set; }

        /// <summary>Optional rewind request applied via <see cref="IHamrRewindHost.Rewind"/> before stepping.</summary>
        [JsonPropertyName("rewind")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HamrRewindRequestDto? Rewind { get; set; }

        /// <summary>Optional primary camera rig override applied via <see cref="IHamrCameraHost.SetCameraRig"/> before stepping.</summary>
        [JsonPropertyName("camera_rig")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HamrCameraRigDto? CameraRig { get; set; }

        /// <summary>Optional extra camera rigs captured via <see cref="IHamrCameraHost.CaptureCameraBatchPng"/> during the step.</summary>
        [JsonPropertyName("extra_cameras")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<HamrCameraRigDto>? ExtraCameras { get; set; }

        /// <summary>Optional reshoot request executed via <see cref="IHamrCameraHost.Reshoot"/> before stepping.</summary>
        [JsonPropertyName("reshoot")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HamrReshootRequestDto? Reshoot { get; set; }
    }

    /// <summary>
    /// Serializable collision event drained from <see cref="IHamrHost.DrainCollisions"/>.
    /// </summary>
    public sealed class HamrCollisionEvent
    {
        /// <summary>Handle of the collided entity, or 0 for terrain/static geometry.</summary>
        [JsonPropertyName("other_handle")]
        public ulong OtherHandle { get; set; }

        /// <summary>Collision classification label.</summary>
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        /// <summary>Relative approach speed at impact.</summary>
        [JsonPropertyName("approach_speed")]
        public float ApproachSpeed { get; set; }

        /// <summary>Impact impulse magnitude.</summary>
        [JsonPropertyName("impulse")]
        public float Impulse { get; set; }

        /// <summary>World-space contact point <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("point")]
        public float[] Point { get; set; } = Array.Empty<float>();

        /// <summary>Simulation timestamp in seconds when the collision occurred.</summary>
        [JsonPropertyName("sim_time_s")]
        public double SimTimeS { get; set; }

        /// <summary>Returns a copy with all non-finite floats sanitized to finite values.</summary>
        internal HamrCollisionEvent SanitizedCopy()
        {
            float[] safePoint;
            if (Point == null || Point.Length == 0)
            {
                safePoint = Array.Empty<float>();
            }
            else
            {
                safePoint = new float[Point.Length];
                for (int i = 0; i < Point.Length; i++)
                {
                    safePoint[i] = HamrJson.SanitizeFinite(Point[i]);
                }
            }

            return new HamrCollisionEvent
            {
                OtherHandle = OtherHandle,
                Kind = Kind ?? string.Empty,
                ApproachSpeed = HamrJson.SanitizeFinite(ApproachSpeed),
                Impulse = HamrJson.SanitizeFinite(Impulse),
                Point = safePoint,
                SimTimeS = HamrJson.SanitizeFinite(SimTimeS)
            };
        }
    }

    /// <summary>
    /// Serializable SayCan-style <see cref="EinheriAffordanceEstimate"/> snapshot.
    /// </summary>
    public sealed class HamrAffordanceEstimateDto
    {
        /// <summary>Confidence in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("confidence")]
        public float Confidence { get; set; }

        /// <summary>Limiting reason when confidence is below 1.</summary>
        [JsonPropertyName("reason")]
        public EinheriFailureReason Reason { get; set; }

        /// <summary>True when <see cref="Confidence"/> is strictly positive.</summary>
        [JsonPropertyName("is_executable")]
        public bool IsExecutable { get; set; }

        /// <summary>Creates a DTO from <see cref="EinheriAffordanceEstimate"/>.</summary>
        public static HamrAffordanceEstimateDto From(in EinheriAffordanceEstimate estimate) => new HamrAffordanceEstimateDto
        {
            Confidence = HamrJson.SanitizeFinite(estimate.Confidence),
            Reason = estimate.Reason,
            IsExecutable = estimate.IsExecutable
        };
    }

    /// <summary>
    /// Serializable <see cref="EinheriExecutionFeedback"/> snapshot including structured blocker geometry.
    /// </summary>
    public sealed class HamrExecutionFeedbackDto
    {
        /// <summary>Kind of the last executed intent.</summary>
        [JsonPropertyName("last_intent_kind")]
        public TacticalIntentKind LastIntentKind { get; set; }

        /// <summary>Execution outcome status.</summary>
        [JsonPropertyName("status")]
        public EinheriIntentStatus Status { get; set; }

        /// <summary>Target handle associated with the feedback.</summary>
        [JsonPropertyName("target_handle")]
        public ulong TargetHandle { get; set; }

        /// <summary>Game-specific diagnostic reason code.</summary>
        [JsonPropertyName("reason_code")]
        public uint ReasonCode { get; set; }

        /// <summary>Elapsed time in seconds since this intent/status began.</summary>
        [JsonPropertyName("age_sec")]
        public float AgeSec { get; set; }

        /// <summary>Structured failure classification.</summary>
        [JsonPropertyName("failure_reason")]
        public EinheriFailureReason FailureReason { get; set; }

        /// <summary>Normalized world-space direction toward the blocker <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("blocker_direction")]
        public float[] BlockerDirection { get; set; } = Array.Empty<float>();

        /// <summary>Distance in meters to the blocker.</summary>
        [JsonPropertyName("blocker_distance_m")]
        public float BlockerDistanceM { get; set; }

        /// <summary>Handle of the blocking obstacle/contact, or 0 for terrain/static geometry.</summary>
        [JsonPropertyName("blocker_handle")]
        public ulong BlockerHandle { get; set; }

        /// <summary>True when retrying the same intent/target without state change is futile.</summary>
        [JsonPropertyName("is_terminal")]
        public bool IsTerminal { get; set; }

        /// <summary>Creates a DTO from <see cref="EinheriExecutionFeedback"/>.</summary>
        public static HamrExecutionFeedbackDto From(in EinheriExecutionFeedback feedback) => new HamrExecutionFeedbackDto
        {
            LastIntentKind = feedback.LastIntentKind,
            Status = feedback.Status,
            TargetHandle = feedback.TargetHandle,
            ReasonCode = feedback.ReasonCode,
            AgeSec = HamrJson.SanitizeFinite(feedback.AgeSec),
            FailureReason = feedback.FailureReason,
            BlockerDirection = HamrJson.FromVector3(feedback.BlockerDirection),
            BlockerDistanceM = HamrJson.SanitizeFinite(feedback.BlockerDistanceM),
            BlockerHandle = feedback.BlockerHandle,
            IsTerminal = feedback.IsTerminal
        };
    }

    /// <summary>
    /// Serializable actor self-state snapshot derived from <see cref="EinheriSelfState"/>.
    /// </summary>
    public sealed class HamrSelfStateDto
    {
        /// <summary>World position <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("position")]
        public float[] Position { get; set; } = Array.Empty<float>();

        /// <summary>World velocity <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("velocity")]
        public float[] Velocity { get; set; } = Array.Empty<float>();

        /// <summary>Unit forward vector <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("forward")]
        public float[] Forward { get; set; } = Array.Empty<float>();

        /// <summary>Normalized hull/core health ratio in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("health_ratio")]
        public float HealthRatio { get; set; }

        /// <summary>Normalized shield/armor ratio in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("shield_or_armor_ratio")]
        public float ShieldOrArmorRatio { get; set; }

        /// <summary>Normalized heat/resource load in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("heat_or_resource_load")]
        public float HeatOrResourceLoad { get; set; }

        /// <summary>Maximum linear speed.</summary>
        [JsonPropertyName("max_speed")]
        public float MaxSpeed { get; set; }

        /// <summary>Maximum weapon range.</summary>
        [JsonPropertyName("max_weapon_range")]
        public float MaxWeaponRange { get; set; }

        /// <summary>Preferred engagement range.</summary>
        [JsonPropertyName("preferred_range")]
        public float PreferredRange { get; set; }

        /// <summary>Whether actor maneuvers in 3D space.</summary>
        [JsonPropertyName("is_3d")]
        public bool Is3D { get; set; }

        /// <summary>Whether weapons can currently fire.</summary>
        [JsonPropertyName("can_fire")]
        public bool CanFire { get; set; }

        /// <summary>Optional rich semantic descriptor supplied by <see cref="IHamrRichTelemetryHost"/>.</summary>
        [JsonPropertyName("descriptor")]
        public HamrContactDescriptor? Descriptor { get; set; }

        /// <summary>Creates a DTO from <see cref="EinheriSelfState"/>.</summary>
        public static HamrSelfStateDto From(in EinheriSelfState self) => new HamrSelfStateDto
        {
            Position = HamrJson.FromVector3(self.Position),
            Velocity = HamrJson.FromVector3(self.Velocity),
            Forward = HamrJson.FromVector3(self.Forward),
            HealthRatio = HamrJson.SanitizeFinite(self.HealthRatio),
            ShieldOrArmorRatio = HamrJson.SanitizeFinite(self.ShieldOrArmorRatio),
            HeatOrResourceLoad = HamrJson.SanitizeFinite(self.HeatOrResourceLoad),
            MaxSpeed = HamrJson.SanitizeFinite(self.MaxSpeed),
            MaxWeaponRange = HamrJson.SanitizeFinite(self.MaxWeaponRange),
            PreferredRange = HamrJson.SanitizeFinite(self.PreferredRange),
            Is3D = self.Is3D,
            CanFire = self.CanFire
        };
    }

    /// <summary>
    /// Serializable sensed contact entry exposing handles, uncertainty, affordances, and claims
    /// so external vision/VLM puppeteers can target real entities.
    /// </summary>
    public sealed class HamrContactDto
    {
        /// <summary>Opaque contact handle ID.</summary>
        [JsonPropertyName("handle_id")]
        public ulong HandleId { get; set; }

        /// <summary>Contact category.</summary>
        [JsonPropertyName("kind")]
        public EinheriContactKind Kind { get; set; }

        /// <summary>Sensor/engagement capability flags.</summary>
        [JsonPropertyName("flags")]
        public uint Flags { get; set; }

        /// <summary>World position <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("position")]
        public float[] Position { get; set; } = Array.Empty<float>();

        /// <summary>World velocity <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("velocity")]
        public float[] Velocity { get; set; } = Array.Empty<float>();

        /// <summary>Primary aim point <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("aim_position")]
        public float[] AimPosition { get; set; } = Array.Empty<float>();

        /// <summary>Normalized health ratio in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("health_ratio")]
        public float HealthRatio { get; set; }

        /// <summary>Normalized threat intensity.</summary>
        [JsonPropertyName("threat_score")]
        public float ThreatScore { get; set; }

        /// <summary>Normalized tactical/loot value.</summary>
        [JsonPropertyName("value_score")]
        public float ValueScore { get; set; }

        /// <summary>True when actively sensed right now; false for Last Known Position tracks.</summary>
        [JsonPropertyName("is_live_sensed")]
        public bool IsLiveSensed { get; set; }

        /// <summary>Position uncertainty in meters (null/large when bearing-only).</summary>
        [JsonPropertyName("position_uncertainty_m")]
        public float PositionUncertaintyM { get; set; }

        /// <summary>Smart-object archetype name when <see cref="EinheriContact.SmartObject"/> has an archetype and an ontology is attached.</summary>
        [JsonPropertyName("archetype_name")]
        public string? ArchetypeName { get; set; }

        /// <summary>Active SAS+ state labels (<c>var=state</c>) when an ontology is attached.</summary>
        [JsonPropertyName("active_states")]
        public List<string>? ActiveStates { get; set; }

        /// <summary>Executable canonical affordance wire names for the observing actor when an ontology is attached.</summary>
        [JsonPropertyName("available_affordances")]
        public List<string>? AvailableAffordances { get; set; }

        /// <summary>Actor ID currently claiming this contact, or 0 if unclaimed.</summary>
        [JsonPropertyName("claimed_by_actor_id")]
        public ulong ClaimedByActorId { get; set; }

        /// <summary>Loot category when <see cref="Kind"/> is <see cref="EinheriContactKind.LootDrop"/>.</summary>
        [JsonPropertyName("loot_category")]
        public EinheriLootFilter LootCategory { get; set; }

        /// <summary>Optional rich semantic descriptor supplied by <see cref="IHamrRichTelemetryHost"/>.</summary>
        [JsonPropertyName("descriptor")]
        public HamrContactDescriptor? Descriptor { get; set; }

        /// <summary>Creates a DTO from an <see cref="EinheriContact"/> and optional <see cref="SmartObjectOntology"/>.</summary>
        public static HamrContactDto From(
            in EinheriContact contact,
            SmartObjectOntology? ontology,
            EinheriCapabilities actorCapabilities = EinheriCapabilities.StandardGround,
            EinheriActorTags actorTags = default)
        {
            string? archetypeName = null;
            List<string>? activeStates = null;
            List<string>? availableAffordances = null;

            if (ontology != null &&
                contact.SmartObject.HasArchetype &&
                contact.SmartObject.OntologyId == ontology.OntologyId &&
                contact.SmartObject.ArchetypeId <= ontology.ArchetypeCount)
            {
                archetypeName = ontology.GetArchetypeName(contact.SmartObject.ArchetypeId);
                activeStates = new List<string>();
                ontology.GetActiveStateNames(contact.SmartObject, activeStates);
                availableAffordances = new List<string>();
                ontology.GetAvailableAffordanceNames(contact.SmartObject, actorCapabilities, actorTags, availableAffordances);
            }

            float uncertainty = float.IsFinite(contact.PositionUncertaintyM)
                ? contact.PositionUncertaintyM
                : 999999f;

            return new HamrContactDto
            {
                HandleId = contact.HandleId,
                Kind = contact.Kind,
                Flags = (uint)contact.Flags,
                Position = HamrJson.FromVector3(contact.Position),
                Velocity = HamrJson.FromVector3(contact.Velocity),
                AimPosition = HamrJson.FromVector3(contact.AimPosition),
                HealthRatio = HamrJson.SanitizeFinite(contact.HealthRatio),
                ThreatScore = HamrJson.SanitizeFinite(contact.ThreatScore),
                ValueScore = HamrJson.SanitizeFinite(contact.ValueScore),
                IsLiveSensed = contact.IsLiveSensed,
                PositionUncertaintyM = uncertainty,
                ArchetypeName = archetypeName,
                ActiveStates = activeStates,
                AvailableAffordances = availableAffordances,
                ClaimedByActorId = contact.ClaimedByActorId,
                LootCategory = contact.LootCategory
            };
        }
    }

    /// <summary>
    /// Serializable zone boundary pressure summary.
    /// </summary>
    public sealed class HamrZonePressureDto
    {
        /// <summary>Whether an active zone boundary exists.</summary>
        [JsonPropertyName("has_active_zone")]
        public bool HasActiveZone { get; set; }

        /// <summary>Safe zone center <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("safe_center")]
        public float[] SafeCenter { get; set; } = Array.Empty<float>();

        /// <summary>Safe zone radius.</summary>
        [JsonPropertyName("safe_radius")]
        public float SafeRadius { get; set; }

        /// <summary>Signed distance to the safe edge.</summary>
        [JsonPropertyName("signed_distance_to_edge")]
        public float SignedDistanceToEdge { get; set; }

        /// <summary>Escape urgency.</summary>
        [JsonPropertyName("urgency")]
        public float Urgency { get; set; }

        /// <summary>Creates a DTO from <see cref="EinheriZonePressure"/>.</summary>
        public static HamrZonePressureDto From(in EinheriZonePressure zone) => new HamrZonePressureDto
        {
            HasActiveZone = zone.HasActiveZone,
            SafeCenter = HamrJson.FromVector3(zone.SafeCenter),
            SafeRadius = HamrJson.SanitizeFinite(zone.SafeRadius),
            SignedDistanceToEdge = HamrJson.SanitizeFinite(zone.SignedDistanceToEdge),
            Urgency = HamrJson.SanitizeFinite(zone.Urgency)
        };
    }

    /// <summary>
    /// Compact JSON-safe projection of <see cref="EinheriObservationSummary"/> with top-N contacts.
    /// </summary>
    public sealed class HamrObservationSummaryDto
    {
        /// <summary>Controlled actor ID.</summary>
        [JsonPropertyName("actor_id")]
        public uint ActorId { get; set; }

        /// <summary>Actor team ID.</summary>
        [JsonPropertyName("team_id")]
        public uint TeamId { get; set; }

        /// <summary>Simulation tick delta in seconds.</summary>
        [JsonPropertyName("dt")]
        public float Dt { get; set; }

        /// <summary>Actor self-state.</summary>
        [JsonPropertyName("self")]
        public HamrSelfStateDto Self { get; set; } = new HamrSelfStateDto();

        /// <summary>Total number of sensed contacts prior to top-N truncation.</summary>
        [JsonPropertyName("total_contact_count")]
        public int TotalContactCount { get; set; }

        /// <summary>Top-N sensed contacts ordered by priority/threat/proximity.</summary>
        [JsonPropertyName("contacts")]
        public List<HamrContactDto> Contacts { get; set; } = new List<HamrContactDto>();

        /// <summary>Active zone pressure summary.</summary>
        [JsonPropertyName("zone")]
        public HamrZonePressureDto Zone { get; set; } = new HamrZonePressureDto();

        /// <summary>Whether the actor provided a custom <see cref="IEinheriMotionModel"/>.</summary>
        [JsonPropertyName("has_custom_motion_model")]
        public bool HasCustomMotionModel { get; set; }

        /// <summary>Builds a bounded DTO from an <see cref="EinheriObservationSummary"/>.</summary>
        public static HamrObservationSummaryDto From(
            EinheriObservationSummary summary,
            SmartObjectOntology? ontology,
            int maxContacts)
        {
            var indices = new List<int>(summary.Contacts.Count);
            for (int i = 0; i < summary.Contacts.Count; i++)
            {
                indices.Add(i);
            }

            Vector3 selfPos = summary.Self.Position;
            indices.Sort((a, b) =>
            {
                EinheriContact ca = summary.Contacts[a];
                EinheriContact cb = summary.Contacts[b];
                int tierA = ContactSummaryTier(in ca);
                int tierB = ContactSummaryTier(in cb);
                if (tierA != tierB)
                {
                    return tierA.CompareTo(tierB);
                }
                bool pa = (ca.Flags & EinheriContactFlags.IsPriority) != 0;
                bool pb = (cb.Flags & EinheriContactFlags.IsPriority) != 0;
                if (pa != pb)
                {
                    return pb.CompareTo(pa);
                }
                int liveCmp = cb.IsLiveSensed.CompareTo(ca.IsLiveSensed);
                if (liveCmp != 0)
                {
                    return liveCmp;
                }
                double da = DistanceSqFiniteOrNan(selfPos, ca.Position);
                double db = DistanceSqFiniteOrNan(selfPos, cb.Position);
                bool fa = double.IsFinite(da);
                bool fb = double.IsFinite(db);
                if (fa != fb)
                {
                    return fb.CompareTo(fa);
                }
                if (fa)
                {
                    int distCmp = da.CompareTo(db);
                    if (distCmp != 0)
                    {
                        return distCmp;
                    }
                }
                return ca.HandleId.CompareTo(cb.HandleId);
            });

            static double DistanceSqFiniteOrNan(Vector3 a, Vector3 b)
            {
                double dx = (double)a.X - b.X;
                double dy = (double)a.Y - b.Y;
                double dz = (double)a.Z - b.Z;
                return dx * dx + dy * dy + dz * dz;
            }

            SmartObjectOntology? resolvedOntology = ontology ?? summary.Ontology;
            int take = maxContacts > 0 ? Math.Min(maxContacts, indices.Count) : 0;
            var contacts = new List<HamrContactDto>(take);
            for (int i = 0; i < take; i++)
            {
                EinheriContact c = summary.Contacts[indices[i]];
                contacts.Add(HamrContactDto.From(in c, resolvedOntology, summary.Self.Capabilities, summary.Self.ActorTags));
            }

            EinheriSelfState self = summary.Self;
            EinheriZonePressure zone = summary.Zone;

            return new HamrObservationSummaryDto
            {
                ActorId = summary.Tick.ActorId,
                TeamId = summary.Tick.TeamId,
                Dt = HamrJson.SanitizeFinite(summary.Tick.Dt),
                Self = HamrSelfStateDto.From(in self),
                TotalContactCount = summary.Contacts.Count,
                Contacts = contacts,
                Zone = HamrZonePressureDto.From(in zone),
                HasCustomMotionModel = summary.HasCustomMotionModel
            };
        }

        private static int ContactSummaryTier(in EinheriContact c)
        {
            if (c.IsDisabled)
            {
                return 3;
            }
            if ((c.Kind == EinheriContactKind.HostileCombatant && c.CanEngage && (c.Flags & EinheriContactFlags.BearingOnly) == 0)
                || c.Kind == EinheriContactKind.OrdnanceThreat)
            {
                return 0;
            }
            if (c.Kind == EinheriContactKind.Objective
                || c.Kind == EinheriContactKind.RepairPickup
                || (c.Kind == EinheriContactKind.LootDrop && c.ValueScore > 0f))
            {
                return 1;
            }
            return 2;
        }
    }

    /// <summary>
    /// Step state written to <c>state_NNNN.json</c> after initial settle or each command window.
    /// </summary>
    public sealed class HamrStepState
    {
        /// <summary>0-based step index (0 for initial ready snapshot, 1+ for commands).</summary>
        [JsonPropertyName("step")]
        public int Step { get; set; }

        /// <summary>Simulation elapsed time in seconds.</summary>
        [JsonPropertyName("sim_time_s")]
        public double SimTimeS { get; set; }

        /// <summary>Current simulation tick index from <see cref="EinheriTickContext.Tick"/>.</summary>
        [JsonPropertyName("tick_index")]
        public uint TickIndex { get; set; }

        /// <summary>Execution mode active for this step.</summary>
        [JsonPropertyName("mode")]
        public HamrMode Mode { get; set; }

        /// <summary>Explicit flag set to true when <see cref="Mode"/> is <see cref="HamrMode.Raw"/>.</summary>
        [JsonPropertyName("is_raw_probe")]
        public bool IsRawProbe { get; set; }

        /// <summary>Active brain ID when <see cref="Mode"/> is <see cref="HamrMode.Brain"/>, otherwise null.</summary>
        [JsonPropertyName("active_brain_id")]
        public string? ActiveBrainId { get; set; }

        /// <summary>Active <see cref="TacticalIntentKind"/> driven during this step.</summary>
        [JsonPropertyName("active_intent_kind")]
        public TacticalIntentKind ActiveIntentKind { get; set; }

        /// <summary>Latest SayCan affordance estimate for the active intent.</summary>
        [JsonPropertyName("affordance_estimate")]
        public HamrAffordanceEstimateDto? AffordanceEstimate { get; set; }

        /// <summary>Latest execution feedback returned by <see cref="IEinheri.Execute"/>.</summary>
        [JsonPropertyName("execution_feedback")]
        public HamrExecutionFeedbackDto? ExecutionFeedback { get; set; }

        /// <summary>Compact observation summary with top-N contacts.</summary>
        [JsonPropertyName("observation_summary")]
        public HamrObservationSummaryDto? ObservationSummary { get; set; }

        /// <summary>Collisions recorded during the step window.</summary>
        [JsonPropertyName("collision_events")]
        public List<HamrCollisionEvent> CollisionEvents { get; set; } = new List<HamrCollisionEvent>();

        /// <summary>Host/harness diagnostic events recorded during the step window.</summary>
        [JsonPropertyName("events")]
        public List<string> Events { get; set; } = new List<string>();

        /// <summary>Average wall-clock render FPS across the step window.</summary>
        [JsonPropertyName("avg_fps")]
        public double AvgFps { get; set; }

        /// <summary>Path to the muxed MP4 clip for this step, or null if headless/unavailable.</summary>
        [JsonPropertyName("clip_path")]
        public string? ClipPath { get; set; }

        /// <summary>Path to the final PNG frame captured for this step, or null if headless.</summary>
        [JsonPropertyName("last_frame_path")]
        public string? LastFramePath { get; set; }

        /// <summary>True if the session is terminating after this step.</summary>
        [JsonPropertyName("quit")]
        public bool Quit { get; set; }

        /// <summary>Reason the step window ended.</summary>
        [JsonPropertyName("window_end_reason")]
        public HamrWindowEndReason WindowEndReason { get; set; }

        /// <summary>Name/label of the <c>break_when</c> rule that triggered early exit, if any.</summary>
        [JsonPropertyName("break_rule_triggered")]
        public string? BreakRuleTriggered { get; set; }

        /// <summary>Name of the policy branch that triggered <see cref="HamrWindowEndReason.BranchInterrupt"/>, if any.</summary>
        [JsonPropertyName("interrupt_branch")]
        public string? InterruptBranch { get; set; }

        /// <summary>
        /// Name of the host wake alert that triggered <see cref="HamrWindowEndReason.HostAlert"/>, if any.
        /// Always null on all other window end reasons and never leaked to peers.
        /// </summary>
        [JsonPropertyName("alert_triggered")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AlertTriggered { get; set; }

        /// <summary>Policy runtime telemetry and compile error diagnostics when applicable.</summary>
        [JsonPropertyName("policy_telemetry")]
        public HamrPolicyTelemetryDto? PolicyTelemetry { get; set; }

        /// <summary>Compact kinematic, survival, threat, and event digest aggregated across this step window.</summary>
        [JsonPropertyName("window_digest")]
        public HamrWindowDigestDto? WindowDigest { get; set; }

        /// <summary>Seat identifier in multi-seat mode; omitted in legacy single-seat mode.</summary>
        [JsonPropertyName("seat_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SeatId { get; set; }

        /// <summary>Current seat participation status in multi-seat mode; omitted in legacy single-seat mode.</summary>
        [JsonPropertyName("seat_status")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public HamrSeatStatus? SeatStatus { get; set; }

        /// <summary>Active take identifier reported by <see cref="IHamrRewindHost.ActiveTakeId"/>; omitted when unsupported or null.</summary>
        [JsonPropertyName("take_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? TakeId { get; set; }

        /// <summary>Recorded bookmarks reported by <see cref="IHamrRewindHost.Bookmarks"/>; omitted when unsupported or empty.</summary>
        [JsonPropertyName("bookmarks")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<HamrBookmarkDto>? Bookmarks { get; set; }

        /// <summary>Captured extra camera clip metadata produced by <see cref="IHamrCameraHost.CaptureCameraBatchPng"/>; omitted when unsupported or empty.</summary>
        [JsonPropertyName("extra_camera_clips")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<HamrCameraClipDto>? ExtraCameraClips { get; set; }

        /// <summary>Reshoot clip outputs returned by <see cref="IHamrCameraHost.Reshoot"/>; omitted when unsupported or empty.</summary>
        [JsonPropertyName("reshoot_outputs")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<HamrCameraClipDto>? ReshootOutputs { get; set; }
    }

    /// <summary>
    /// Serializable variable entry inside <see cref="HamrPolicyDto.Vars"/>.
    /// </summary>
    public sealed class HamrPolicyVarDto
    {
        /// <summary>Variable identifier.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Policy expression string.</summary>
        [JsonPropertyName("expr")]
        public string Expr { get; set; } = string.Empty;
    }

    /// <summary>
    /// Serializable hysteresis gate inside <see cref="HamrPolicyBranchDto"/>.
    /// </summary>
    public sealed class HamrPolicyHysteresisDto
    {
        /// <summary>Scalar threshold expression.</summary>
        [JsonPropertyName("expr")]
        public string Expr { get; set; } = string.Empty;

        /// <summary>Threshold at which the branch enters.</summary>
        [JsonPropertyName("enter")]
        public float Enter { get; set; } = float.NaN;

        /// <summary>Threshold at which the active branch exits.</summary>
        [JsonPropertyName("exit")]
        public float Exit { get; set; } = float.NaN;
    }

    /// <summary>
    /// Serializable leaf action inside <see cref="HamrPolicyBranchDto"/>.
    /// </summary>
    public sealed class HamrPolicyActionDto
    {
        /// <summary>Tactical intent kind.</summary>
        [JsonPropertyName("kind")]
        public TacticalIntentKind Kind { get; set; } = TacticalIntentKind.Hold;

        /// <summary>Named contact slot (<c>best_hostile</c>, <c>nearest_hostile</c>, <c>pinned_target</c>, etc.).</summary>
        [JsonPropertyName("target")]
        public string? Target { get; set; }

        /// <summary>Explicit target contact handle ID.</summary>
        [JsonPropertyName("target_handle")]
        public ulong? TargetHandle { get; set; }

        /// <summary>Explicit or fallback world position <c>[x, y, z]</c> or <c>[x, z]</c>.</summary>
        [JsonPropertyName("position")]
        public float[]? Position { get; set; }

        /// <summary>Optional secondary world position.</summary>
        [JsonPropertyName("secondary_position")]
        public float[]? SecondaryPosition { get; set; }

        /// <summary>Explicit standoff or orbit range in world units.</summary>
        [JsonPropertyName("desired_range")]
        public float? DesiredRange { get; set; }

        /// <summary>Optional range multiplier relative to actor preferred range.</summary>
        [JsonPropertyName("range_ratio")]
        public float? RangeRatio { get; set; }

        /// <summary>Normalized movement speed multiplier in <c>[0, 1]</c>.</summary>
        [JsonPropertyName("speed_bias")]
        public float? SpeedBias { get; set; }

        /// <summary>Optional explicit orbit/flank side sign (<c>+1</c> or <c>-1</c>).</summary>
        [JsonPropertyName("side_sign")]
        public float? SideSign { get; set; }

        /// <summary>Weapon firing discipline.</summary>
        [JsonPropertyName("fire_policy")]
        public EinheriFirePolicy? FirePolicy { get; set; }

        /// <summary>Loot filter when <see cref="Kind"/> is <see cref="TacticalIntentKind.LootNearest"/>.</summary>
        [JsonPropertyName("loot_filter")]
        public EinheriLootFilter? LootFilter { get; set; }

        /// <summary>Canonical snake_case affordance name resolved against <see cref="IHamrHost.Ontology"/>.</summary>
        [JsonPropertyName("affordance_name")]
        public string? AffordanceName { get; set; }

        /// <summary>Raw actuator payload when <see cref="Kind"/> is <see cref="TacticalIntentKind.RawOverride"/>.</summary>
        [JsonPropertyName("raw")]
        public HamrRawInputDto? Raw { get; set; }

        /// <summary>Optional diagnostic reason code.</summary>
        [JsonPropertyName("reason_code")]
        public uint? ReasonCode { get; set; }

        /// <summary>
        /// Converts this DTO to a pure <see cref="PolicyActionSpec"/>, resolving <see cref="AffordanceName"/>
        /// against <paramref name="ontology"/> and rejecting unresolved non-empty names.
        /// </summary>
        public bool TryToPolicyActionSpec(
            SmartObjectOntology? ontology,
            out PolicyActionSpec spec,
            out string? error)
        {
            spec = null!;
            error = null;

            AffordanceHandle affordance = default;
            if (!string.IsNullOrWhiteSpace(AffordanceName))
            {
                string trimmed = AffordanceName!.Trim();
                if (ontology != null && ontology.TryResolveAffordanceWireName(trimmed, out AffordanceHandle resolved))
                {
                    affordance = resolved;
                }
                else
                {
                    error = $"Unresolved affordance_name '{trimmed}'.";
                    return false;
                }
            }

            bool hasSlotText = !string.IsNullOrWhiteSpace(Target);
            bool hasHandle = TargetHandle.HasValue && TargetHandle.Value != 0UL;
            if (hasSlotText && hasHandle)
            {
                error = "Policy action cannot specify both 'target' and 'target_handle'.";
                return false;
            }

            PolicyTargetBinding binding = PolicyTargetBinding.None;
            if (hasHandle)
            {
                binding = PolicyTargetBinding.Handle(TargetHandle!.Value);
            }
            else if (hasSlotText)
            {
                if (!TryParseTargetSlot(Target!.Trim(), out binding))
                {
                    error = $"Unknown policy action target '{Target}'.";
                    return false;
                }
            }

            spec = new PolicyActionSpec
            {
                Kind = Kind,
                Target = binding,
                Position = Position != null ? HamrJson.ToVector3(Position) : Vector3.Zero,
                HasPosition = Position != null && Position.Length > 0,
                SecondaryPosition = SecondaryPosition != null ? HamrJson.ToVector3(SecondaryPosition) : Vector3.Zero,
                HasSecondaryPosition = SecondaryPosition != null && SecondaryPosition.Length > 0,
                DesiredRange = DesiredRange ?? 0f,
                RangeRatio = RangeRatio ?? 0f,
                SpeedScale = SpeedBias ?? (Kind == TacticalIntentKind.Hold ? 0f : 1f),
                SideSign = SideSign ?? 0f,
                FirePolicy = FirePolicy,
                LootFilter = LootFilter,
                Affordance = affordance,
                RawInput = Raw != null ? Raw.ToRawInput() : EinheriRawInput.None,
                ReasonCode = ReasonCode ?? 0u
            };
            return true;
        }

        private static bool TryParseTargetSlot(string raw, out PolicyTargetBinding binding)
        {
            switch (raw.ToLowerInvariant())
            {
                case "none": binding = PolicyTargetBinding.None; return true;
                case "best_hostile": binding = PolicyTargetBinding.BestHostile; return true;
                case "nearest_hostile": binding = PolicyTargetBinding.NearestHostile; return true;
                case "nearest_structure": binding = PolicyTargetBinding.NearestStructure; return true;
                case "nearest_loot": binding = PolicyTargetBinding.NearestLoot; return true;
                case "nearest_repair": binding = PolicyTargetBinding.NearestRepair; return true;
                case "nearest_objective": binding = PolicyTargetBinding.NearestObjective; return true;
                case "nearest_ordnance": binding = PolicyTargetBinding.NearestOrdnance; return true;
                case "nearest_ally": binding = PolicyTargetBinding.NearestAlly; return true;
                case "pinned_target": binding = PolicyTargetBinding.PinnedTarget; return true;
                default:
                    binding = PolicyTargetBinding.None;
                    return false;
            }
        }
    }

    /// <summary>
    /// Serializable priority branch inside <see cref="HamrPolicyDto"/>.
    /// </summary>
    public sealed class HamrPolicyBranchDto
    {
        /// <summary>Unique branch name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Optional activation predicate expression.</summary>
        [JsonPropertyName("when")]
        public string? When { get; set; }

        /// <summary>Optional Schmitt-trigger hysteresis gate.</summary>
        [JsonPropertyName("hysteresis")]
        public HamrPolicyHysteresisDto? Hysteresis { get; set; }

        /// <summary>Minimum active dwell time in seconds.</summary>
        [JsonPropertyName("min_dwell_s")]
        public float? MinDwellS { get; set; }

        /// <summary>Exit cooldown in seconds.</summary>
        [JsonPropertyName("cooldown_s")]
        public float? CooldownS { get; set; }

        /// <summary>Whether rising-edge activation interrupts the Hamr window.</summary>
        [JsonPropertyName("interrupt")]
        public bool? Interrupt { get; set; }

        /// <summary>Optional entity handle bound to <c>pinned_target.*</c> inside this branch.</summary>
        [JsonPropertyName("pinned_handle")]
        public ulong? PinnedHandle { get; set; }

        /// <summary>Leaf action payload (mutually exclusive with <see cref="Branches"/>).</summary>
        [JsonPropertyName("action")]
        public HamrPolicyActionDto? Action { get; set; }

        /// <summary>Nested child branches (mutually exclusive with <see cref="Action"/>).</summary>
        [JsonPropertyName("branches")]
        public List<HamrPolicyBranchDto>? Branches { get; set; }
    }

    /// <summary>
    /// Serializable reactive policy DSL payload on <see cref="HamrStepCommand.Policy"/>.
    /// </summary>
    public sealed class HamrPolicyDto
    {
        /// <summary>Optional policy label.</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>Optional policy variables (accepts JSON object map or array of <c>{name, expr}</c>).</summary>
        [JsonPropertyName("vars")]
        [JsonConverter(typeof(HamrPolicyVarListConverter))]
        public List<HamrPolicyVarDto>? Vars { get; set; }

        /// <summary>Top-level priority branches.</summary>
        [JsonPropertyName("branches")]
        public List<HamrPolicyBranchDto>? Branches { get; set; }

        /// <summary>When false (default), tick-1 activation of an interrupt branch does not fire.</summary>
        [JsonPropertyName("interrupt_on_initial_tick")]
        public bool? InterruptOnInitialTick { get; set; }

        /// <summary>
        /// Converts this DTO to an <see cref="EinherjarPolicySpec"/>, resolving any <c>affordance_name</c>
        /// against <paramref name="ontology"/>.
        /// </summary>
        public bool TryToPolicySpec(
            SmartObjectOntology? ontology,
            out EinherjarPolicySpec spec,
            out PolicyCompileError error)
        {
            spec = null!;

            List<PolicyVarSpec>? vars = null;
            if (Vars != null)
            {
                vars = new List<PolicyVarSpec>(Vars.Count);
                for (int i = 0; i < Vars.Count; i++)
                {
                    HamrPolicyVarDto v = Vars[i];
                    vars.Add(new PolicyVarSpec
                    {
                        Name = v?.Name ?? string.Empty,
                        Expr = v?.Expr ?? string.Empty
                    });
                }
            }

            if (Branches == null)
            {
                error = new PolicyCompileError("Policy must specify 'branches'.", "policy");
                return false;
            }

            var branches = new List<PolicyBranchSpec>(Branches.Count);
            for (int i = 0; i < Branches.Count; i++)
            {
                if (!TryConvertBranch(Branches[i], ontology, out PolicyBranchSpec converted, out error))
                {
                    return false;
                }
                branches.Add(converted);
            }

            spec = new EinherjarPolicySpec
            {
                Name = Name,
                Vars = vars,
                Branches = branches,
                InterruptOnInitialTick = InterruptOnInitialTick ?? false
            };
            error = default;
            return true;
        }

        private static bool TryConvertBranch(
            HamrPolicyBranchDto? dto,
            SmartObjectOntology? ontology,
            out PolicyBranchSpec branch,
            out PolicyCompileError error)
        {
            branch = null!;
            if (dto == null)
            {
                error = new PolicyCompileError("Policy branch entry cannot be null.", "policy");
                return false;
            }

            PolicyActionSpec? actionSpec = null;
            if (dto.Action != null)
            {
                if (!dto.Action.TryToPolicyActionSpec(ontology, out actionSpec, out string? actErr))
                {
                    error = new PolicyCompileError(actErr ?? "Invalid action.", $"branch[{dto.Name}].action");
                    return false;
                }
            }

            List<PolicyBranchSpec>? childSpecs = null;
            if (dto.Branches != null)
            {
                childSpecs = new List<PolicyBranchSpec>(dto.Branches.Count);
                for (int i = 0; i < dto.Branches.Count; i++)
                {
                    if (!TryConvertBranch(dto.Branches[i], ontology, out PolicyBranchSpec child, out error))
                    {
                        return false;
                    }
                    childSpecs.Add(child);
                }
            }

            PolicyHysteresisSpec? hystSpec = null;
            if (dto.Hysteresis != null)
            {
                hystSpec = new PolicyHysteresisSpec
                {
                    Expr = dto.Hysteresis.Expr ?? string.Empty,
                    Enter = dto.Hysteresis.Enter,
                    Exit = dto.Hysteresis.Exit
                };
            }

            branch = new PolicyBranchSpec
            {
                Name = dto.Name ?? string.Empty,
                When = dto.When,
                Hysteresis = hystSpec,
                MinDwellSec = dto.MinDwellS ?? 0f,
                CooldownSec = dto.CooldownS ?? 0f,
                Interrupt = dto.Interrupt ?? false,
                PinnedHandle = dto.PinnedHandle ?? 0UL,
                Action = actionSpec,
                Branches = childSpecs
            };
            error = default;
            return true;
        }
    }

    /// <summary>
    /// Serializable cross-mode early-exit interrupt rule for <see cref="HamrStepCommand.BreakWhen"/>.
    /// </summary>
    public sealed class HamrBreakRuleDto
    {
        /// <summary>Rule name surfaced in <see cref="HamrStepState.BreakRuleTriggered"/>.</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>Optional alias for <see cref="Name"/>.</summary>
        [JsonPropertyName("label")]
        public string? Label { get; set; }

        /// <summary>Boolean predicate expression evaluated after each simulation tick.</summary>
        [JsonPropertyName("when")]
        public string When { get; set; } = string.Empty;

        /// <summary>Minimum simulated elapsed seconds within the window before this rule may fire.</summary>
        [JsonPropertyName("min_elapsed_s")]
        public float? MinElapsedS { get; set; }

        /// <summary>
        /// When true, fires only on a false-to-true rising edge after post-DevOp baseline sampling.
        /// A rising edge occurring before <see cref="MinElapsedS"/> is latched while the predicate remains true
        /// and cleared if the predicate returns false before <see cref="MinElapsedS"/> elapses.
        /// </summary>
        [JsonPropertyName("on_edge")]
        public bool? OnEdge { get; set; }

        /// <summary>Returns the resolved rule identifier (<see cref="Name"/>, <see cref="Label"/>, or fallback).</summary>
        public string GetEffectiveName(int index)
        {
            if (!string.IsNullOrWhiteSpace(Name))
            {
                return Name!.Trim();
            }
            if (!string.IsNullOrWhiteSpace(Label))
            {
                return Label!.Trim();
            }
            return $"break_{index}";
        }
    }

    /// <summary>
    /// Per-branch telemetry summary serialized inside <see cref="HamrPolicyTelemetryDto"/>.
    /// </summary>
    public sealed class HamrPolicyBranchTelemetryDto
    {
        /// <summary>Branch name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Whether the branch is currently active.</summary>
        [JsonPropertyName("active")]
        public bool Active { get; set; }

        /// <summary>Whether hysteresis is currently latched.</summary>
        [JsonPropertyName("latched")]
        public bool Latched { get; set; }

        /// <summary>Cumulative activation count.</summary>
        [JsonPropertyName("activations")]
        public uint Activations { get; set; }

        /// <summary>Cumulative active duration in seconds.</summary>
        [JsonPropertyName("active_time_s")]
        public float ActiveTimeS { get; set; }

        /// <summary>Activations recorded during the latest step window.</summary>
        [JsonPropertyName("window_activations")]
        public uint WindowActivations { get; set; }

        /// <summary>Active duration in seconds recorded during the latest step window.</summary>
        [JsonPropertyName("window_active_time_s")]
        public float WindowActiveTimeS { get; set; }

        /// <summary>Remaining minimum dwell time in seconds.</summary>
        [JsonPropertyName("dwell_remaining_s")]
        public float DwellRemainingS { get; set; }

        /// <summary>Remaining exit cooldown in seconds.</summary>
        [JsonPropertyName("cooldown_remaining_s")]
        public float CooldownRemainingS { get; set; }
    }

    /// <summary>
    /// Policy runtime telemetry and compile error diagnostics written to <see cref="HamrStepState.PolicyTelemetry"/>.
    /// </summary>
    public sealed class HamrPolicyTelemetryDto
    {
        /// <summary>Active policy name.</summary>
        [JsonPropertyName("policy_name")]
        public string? PolicyName { get; set; }

        /// <summary>Active leaf branch name, or null when falling back to Hold.</summary>
        [JsonPropertyName("active_branch")]
        public string? ActiveBranch { get; set; }

        /// <summary>Ancestor-to-leaf active branch names.</summary>
        [JsonPropertyName("active_path")]
        public List<string> ActivePath { get; set; } = new List<string>();

        /// <summary>Name of the branch that most recently fired an interrupt, if any.</summary>
        [JsonPropertyName("last_interrupt_branch")]
        public string? LastInterruptBranch { get; set; }

        /// <summary>Evaluated policy variable values from the latest tick.</summary>
        [JsonPropertyName("vars")]
        public Dictionary<string, float> Vars { get; set; } = new Dictionary<string, float>();

        /// <summary>Per-branch telemetry entries.</summary>
        [JsonPropertyName("branches")]
        public List<HamrPolicyBranchTelemetryDto> Branches { get; set; } = new List<HamrPolicyBranchTelemetryDto>();

        /// <summary>Ticks evaluated during the latest step window.</summary>
        [JsonPropertyName("ticks_evaluated")]
        public uint TicksEvaluated { get; set; }

        /// <summary>Cumulative ticks evaluated since policy activation or reset.</summary>
        [JsonPropertyName("total_ticks_evaluated")]
        public uint TotalTicksEvaluated { get; set; }

        /// <summary>Leaf branch switches during the latest step window.</summary>
        [JsonPropertyName("branch_switches")]
        public uint BranchSwitches { get; set; }

        /// <summary>Cumulative leaf branch switches since policy activation or reset.</summary>
        [JsonPropertyName("total_branch_switches")]
        public uint TotalBranchSwitches { get; set; }

        /// <summary>Compile error message when <see cref="HamrStepState.WindowEndReason"/> is <see cref="HamrWindowEndReason.PolicyCompileError"/>.</summary>
        [JsonPropertyName("compile_error")]
        public string? CompileError { get; set; }
    }

    /// <summary>
    /// Accepts <c>vars</c> as either a JSON object (<c>{"name": "expr"}</c>) or an array of <c>{"name": ..., "expr": ...}</c>.
    /// </summary>
    internal sealed class HamrPolicyVarListConverter : JsonConverter<List<HamrPolicyVarDto>?>
    {
        public override List<HamrPolicyVarDto>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                var list = new List<HamrPolicyVarDto>();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        return list;
                    }
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        throw new JsonException("Expected property name in policy vars object.");
                    }
                    string varName = reader.GetString() ?? string.Empty;
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                    {
                        throw new JsonException("Policy var value must be a string expression.");
                    }
                    string expr = reader.GetString() ?? string.Empty;
                    list.Add(new HamrPolicyVarDto { Name = varName, Expr = expr });
                }
                throw new JsonException("Unterminated policy vars object.");
            }

            if (reader.TokenType == JsonTokenType.StartArray)
            {
                var list = new List<HamrPolicyVarDto>();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        return list;
                    }
                    HamrPolicyVarDto? item = JsonSerializer.Deserialize<HamrPolicyVarDto>(ref reader, options);
                    if (item != null)
                    {
                        list.Add(item);
                    }
                }
                throw new JsonException("Unterminated policy vars array.");
            }

            throw new JsonException("Policy 'vars' must be a JSON object or array.");
        }

        public override void Write(Utf8JsonWriter writer, List<HamrPolicyVarDto>? value, JsonSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNullValue();
                return;
            }
            writer.WriteStartArray();
            for (int i = 0; i < value.Count; i++)
            {
                JsonSerializer.Serialize(writer, value[i], options);
            }
            writer.WriteEndArray();
        }
    }

    /// <summary>
    /// Accepts <c>break_when</c> as a string expression, a single rule object, or an array of strings/rule objects.
    /// </summary>
    internal sealed class HamrBreakRuleListConverter : JsonConverter<List<HamrBreakRuleDto>?>
    {
        public override List<HamrBreakRuleDto>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                return new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto { When = reader.GetString() ?? string.Empty }
                };
            }

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                HamrBreakRuleDto single = JsonSerializer.Deserialize<HamrBreakRuleDto>(ref reader, options)
                    ?? new HamrBreakRuleDto();
                return new List<HamrBreakRuleDto> { single };
            }

            if (reader.TokenType == JsonTokenType.StartArray)
            {
                var list = new List<HamrBreakRuleDto>();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        return list;
                    }
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        list.Add(new HamrBreakRuleDto { When = reader.GetString() ?? string.Empty });
                    }
                    else if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        HamrBreakRuleDto? item = JsonSerializer.Deserialize<HamrBreakRuleDto>(ref reader, options);
                        if (item != null)
                        {
                            list.Add(item);
                        }
                    }
                    else
                    {
                        throw new JsonException("Each break_when entry must be a string or rule object.");
                    }
                }
                throw new JsonException("Unterminated break_when array.");
            }

            throw new JsonException("break_when must be a string, object, or array.");
        }

        public override void Write(Utf8JsonWriter writer, List<HamrBreakRuleDto>? value, JsonSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNullValue();
                return;
            }
            writer.WriteStartArray();
            for (int i = 0; i < value.Count; i++)
            {
                JsonSerializer.Serialize(writer, value[i], options);
            }
            writer.WriteEndArray();
        }
    }

    /// <summary>
    /// Handshake payload written to <c>ready.json</c> once initial settling completes.
    /// </summary>
    public sealed class HamrReadyState
    {
        /// <summary>Initial step index (0).</summary>
        [JsonPropertyName("step")]
        public int Step { get; set; }

        /// <summary>Initial simulation time in seconds.</summary>
        [JsonPropertyName("sim_time_s")]
        public double SimTimeS { get; set; }

        /// <summary>Initial simulation tick index.</summary>
        [JsonPropertyName("tick_index")]
        public uint TickIndex { get; set; }

        /// <summary>Controlled actor ID.</summary>
        [JsonPropertyName("actor_id")]
        public uint ActorId { get; set; }

        /// <summary>Bitmask of <see cref="EinheriCapabilities"/> advertised by <see cref="IHamrHost.Actor"/>.</summary>
        [JsonPropertyName("capabilities")]
        public uint Capabilities { get; set; }

        /// <summary>Path to <c>state_0000.json</c>.</summary>
        [JsonPropertyName("state_path")]
        public string StatePath { get; set; } = string.Empty;

        /// <summary>Path to <c>frame_0000.png</c>, or null if headless.</summary>
        [JsonPropertyName("frame_path")]
        public string? FramePath { get; set; }

        /// <summary>True if <c>ffmpeg</c> was probed and is available on PATH.</summary>
        [JsonPropertyName("ffmpeg_available")]
        public bool FfmpegAvailable { get; set; }

        /// <summary>True if <c>ffmpeg</c> availability was actually probed before emitting <c>ready.json</c>; false when lazy probing was deferred.</summary>
        [JsonPropertyName("ffmpeg_probed")]
        public bool FfmpegProbed { get; set; }

        /// <summary>Nominal capture width in pixels.</summary>
        [JsonPropertyName("capture_width")]
        public int CaptureWidth { get; set; }

        /// <summary>Nominal capture height in pixels.</summary>
        [JsonPropertyName("capture_height")]
        public int CaptureHeight { get; set; }

        /// <summary>Brain wire names available in the configured <see cref="EinherjarRegistry"/>.</summary>
        [JsonPropertyName("registered_brains")]
        public List<string> RegisteredBrains { get; set; } = new List<string>();

        /// <summary>Canonical affordance wire names registered in <see cref="IHamrHost.Ontology"/>.</summary>
        [JsonPropertyName("registered_affordances")]
        public List<string> RegisteredAffordances { get; set; } = new List<string>();

        /// <summary>Default visual capture mode configured for this session.</summary>
        [JsonPropertyName("default_capture_mode")]
        public HamrCaptureMode DefaultCaptureMode { get; set; } = HamrCaptureMode.VideoAndFrame;

        /// <summary>Path to <c>schema.json</c> describing live sensors, functions, intents, and ontology.</summary>
        [JsonPropertyName("schema_path")]
        public string? SchemaPath { get; set; }

        /// <summary>Seat identifier when this <c>ready.json</c> belongs to a specific seat; omitted in legacy single-seat and root manifests.</summary>
        [JsonPropertyName("seat_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SeatId { get; set; }

        /// <summary>True on multi-seat ready manifests (root and per-seat); omitted in legacy single-seat mode.</summary>
        [JsonPropertyName("is_multi_seat")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsMultiSeat { get; set; }

        /// <summary>
        /// Public seat directory manifest populated ONLY in the root multi-seat <c>ready.json</c>.
        /// MUST be null in per-seat <c>ready.json</c> so sandboxed seats never see peer paths.
        /// </summary>
        [JsonPropertyName("seats")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<HamrSeatReadySummary>? Seats { get; set; }
    }

    /// <summary>
    /// Public per-seat entry included in the root multi-seat <c>ready.json</c> manifest.
    /// Contains zero private observations, contacts, or diagnostics.
    /// </summary>
    public sealed class HamrSeatReadySummary
    {
        /// <summary>Unique seat identifier.</summary>
        [JsonPropertyName("seat_id")]
        public string SeatId { get; set; } = string.Empty;

        /// <summary>Controlled actor ID for this seat.</summary>
        [JsonPropertyName("actor_id")]
        public uint ActorId { get; set; }

        /// <summary>Team ID for this seat's controlled actor.</summary>
        [JsonPropertyName("team_id")]
        public uint TeamId { get; set; }

        /// <summary>Bitmask of <see cref="EinheriCapabilities"/> advertised by this seat's actor.</summary>
        [JsonPropertyName("capabilities")]
        public uint Capabilities { get; set; }

        /// <summary>Isolated IPC directory for this seat (<c>&lt;session-dir&gt;/seats/&lt;seat_id&gt;</c>).</summary>
        [JsonPropertyName("seat_dir")]
        public string SeatDir { get; set; } = string.Empty;

        /// <summary>Path to this seat's <c>ready.json</c>.</summary>
        [JsonPropertyName("ready_path")]
        public string ReadyPath { get; set; } = string.Empty;

        /// <summary>Path to this seat's initial <c>state_0000.json</c>.</summary>
        [JsonPropertyName("state_path")]
        public string StatePath { get; set; } = string.Empty;

        /// <summary>Path to this seat's self-contained <c>schema.json</c>.</summary>
        [JsonPropertyName("schema_path")]
        public string SchemaPath { get; set; } = string.Empty;

        /// <summary>Path to this seat's initial <c>frame_0000.png</c>, or null if headless.</summary>
        [JsonPropertyName("frame_path")]
        public string? FramePath { get; set; }
    }

    /// <summary>
    /// Host boundary integrating <see cref="HamrSession"/> with a concrete game runtime (Godot, Unity, or headless test rig).
    /// </summary>
    public interface IHamrHost
    {
        /// <summary>Controlled actor exposed through the locomotion-agnostic <see cref="IEinheri"/> contract.</summary>
        IEinheri Actor { get; }

        /// <summary>Optional SAS+ smart-object ontology mapping canonical affordance wire names and states.</summary>
        SmartObjectOntology? Ontology { get; }

        /// <summary>Applies a test-only developer operation outside <see cref="IEinheri"/>.</summary>
        void ApplyDevOp(HamrDevOp op);

        /// <summary>Updates host camera look angles and/or camera mode.</summary>
        void SetCamera(float? yawDeg, float? pitchDeg, string? mode);

        /// <summary>Synchronizes simulation pause state with the host runtime.</summary>
        void SyncPauseState(bool paused);

        /// <summary>Flushes pending world transforms and visual state before frame capture.</summary>
        void FlushRender();

        /// <summary>Captures the current viewport to <paramref name="outPath"/> and returns the path, or null when headless.</summary>
        string? CaptureFramePng(string outPath);

        /// <summary>Drains collision events accumulated since the previous call into <paramref name="destination"/>.</summary>
        void DrainCollisions(List<HamrCollisionEvent> destination);

        /// <summary>Drains diagnostic event strings accumulated since the previous call into <paramref name="destination"/>.</summary>
        void DrainEvents(List<string> destination);

        /// <summary>Requests host termination with <paramref name="exitCode"/>.</summary>
        void RequestQuit(int exitCode);
    }

    /// <summary>
    /// Optional capability interface implemented by <see cref="IHamrHost"/> or <see cref="IMultiSeatHamrHost"/>
    /// runtimes that support loading scenarios and scheduling game-agnostic timeline cues.
    /// </summary>
    public interface IHamrDirectorHost
    {
        /// <summary>Applies a scenario loaded from <paramref name="scenarioPath"/> or <paramref name="inlineScenario"/>.</summary>
        HamrDirectorResult ApplyScenario(string? scenarioPath, JsonElement? inlineScenario);

        /// <summary>Schedules a batch of timeline cues for the upcoming simulation window.</summary>
        HamrDirectorResult ScheduleCues(IReadOnlyList<HamrTimelineCueDto> cues);
    }

    /// <summary>
    /// Optional capability interface implemented by <see cref="IHamrHost"/> or <see cref="IMultiSeatHamrHost"/>
    /// runtimes that support deterministic bookmarks, rewind, and branching takes.
    /// </summary>
    public interface IHamrRewindHost
    {
        /// <summary>Identifier of the currently active take, or null if none.</summary>
        string? ActiveTakeId { get; }

        /// <summary>Bookmarks recorded by the host.</summary>
        IReadOnlyList<HamrBookmarkDto> Bookmarks { get; }

        /// <summary>Rewinds simulation state according to <paramref name="request"/>.</summary>
        HamrRewindResult Rewind(HamrRewindRequestDto request);

        /// <summary>Records a named bookmark at the current simulation point, returning the stored DTO or null.</summary>
        HamrBookmarkDto? RecordBookmark(string name);
    }

    /// <summary>
    /// Game-agnostic timeline cue payload scheduled via <see cref="IHamrDirectorHost.ScheduleCues"/>.
    /// </summary>
    public sealed class HamrTimelineCueDto
    {
        /// <summary>Optional simulation tick at which this cue should trigger.</summary>
        [JsonPropertyName("at_tick")]
        public int? AtTick { get; set; }

        /// <summary>Optional simulation time in seconds at which this cue should trigger.</summary>
        [JsonPropertyName("at_s")]
        public double? AtSec { get; set; }

        /// <summary>Host-defined cue kind identifier.</summary>
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        /// <summary>Optional opaque JSON payload for the cue.</summary>
        [JsonPropertyName("payload")]
        public JsonElement? Payload { get; set; }
    }

    /// <summary>
    /// Rewind request payload processed via <see cref="IHamrRewindHost.Rewind"/>.
    /// </summary>
    public sealed class HamrRewindRequestDto
    {
        /// <summary>Optional bookmark name to rewind to.</summary>
        [JsonPropertyName("bookmark")]
        public string? Bookmark { get; set; }

        /// <summary>Optional simulation tick to rewind to.</summary>
        [JsonPropertyName("to_tick")]
        public int? ToTick { get; set; }

        /// <summary>Optional simulation time in seconds to rewind to.</summary>
        [JsonPropertyName("to_s")]
        public double? ToSec { get; set; }

        /// <summary>Optional name for the branched take created by this rewind.</summary>
        [JsonPropertyName("new_take_name")]
        public string? NewTakeName { get; set; }
    }

    /// <summary>
    /// Serializable bookmark entry recorded by <see cref="IHamrRewindHost"/>.
    /// </summary>
    public sealed class HamrBookmarkDto
    {
        /// <summary>Bookmark name.</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Simulation tick index when the bookmark was recorded.</summary>
        [JsonPropertyName("tick")]
        public int Tick { get; set; }

        /// <summary>Simulation time in seconds when the bookmark was recorded.</summary>
        [JsonPropertyName("sim_time_s")]
        public double SimTimeSec { get; set; }

        /// <summary>Take identifier active when the bookmark was recorded.</summary>
        [JsonPropertyName("take_id")]
        public string TakeId { get; set; } = string.Empty;
    }

    /// <summary>
    /// Result returned by <see cref="IHamrDirectorHost"/> operations.
    /// </summary>
    public readonly struct HamrDirectorResult
    {
        /// <summary>True when the operation succeeded.</summary>
        public bool Succeeded { get; }

        /// <summary>Error message when <see cref="Succeeded"/> is false.</summary>
        public string? Error { get; }

        /// <summary>Initializes a <see cref="HamrDirectorResult"/>.</summary>
        public HamrDirectorResult(bool succeeded, string? error = null)
        {
            Succeeded = succeeded;
            Error = error;
        }

        /// <summary>Creates a successful result.</summary>
        public static HamrDirectorResult Ok() => new HamrDirectorResult(true, null);

        /// <summary>Creates a failed result with <paramref name="error"/>.</summary>
        public static HamrDirectorResult Fail(string error) => new HamrDirectorResult(false, error);
    }

    /// <summary>
    /// Result returned by <see cref="IHamrRewindHost.Rewind"/>.
    /// </summary>
    public readonly struct HamrRewindResult
    {
        /// <summary>True when the rewind succeeded.</summary>
        public bool Succeeded { get; }

        /// <summary>Error message when <see cref="Succeeded"/> is false.</summary>
        public string? Error { get; }

        /// <summary>Take identifier active after the rewind.</summary>
        public string? TakeId { get; }

        /// <summary>Simulation tick landed on after the rewind.</summary>
        public int LandedTick { get; }

        /// <summary>Simulation time in seconds landed on after the rewind.</summary>
        public double LandedSimTimeSec { get; }

        /// <summary>Initializes a <see cref="HamrRewindResult"/>.</summary>
        public HamrRewindResult(
            bool succeeded,
            string? error,
            string? takeId,
            int landedTick,
            double landedSimTimeSec)
        {
            Succeeded = succeeded;
            Error = error;
            TakeId = takeId;
            LandedTick = landedTick;
            LandedSimTimeSec = landedSimTimeSec;
        }

        /// <summary>Creates a successful rewind result.</summary>
        public static HamrRewindResult Ok(string? takeId, int landedTick, double landedSimTimeSec) =>
            new HamrRewindResult(true, null, takeId, landedTick, landedSimTimeSec);

        /// <summary>Creates a failed rewind result with <paramref name="error"/>.</summary>
        public static HamrRewindResult Fail(string error) =>
            new HamrRewindResult(false, error, null, 0, 0.0);
    }

    /// <summary>
    /// Serializable keyframe entry inside <see cref="HamrCameraRigDto.Keyframes"/>.
    /// </summary>
    public sealed class HamrCameraKeyframeDto
    {
        /// <summary>Keyframe timestamp in seconds.</summary>
        [JsonPropertyName("t_s")]
        public double TimeSec { get; set; }

        /// <summary>Optional world-space camera position <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("position")]
        public float[]? Position { get; set; }

        /// <summary>Optional world-space look-at target position <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("look_at")]
        public float[]? LookAt { get; set; }

        /// <summary>Optional host-resolved target handle string.</summary>
        [JsonPropertyName("target_handle")]
        public string? TargetHandle { get; set; }

        /// <summary>Optional host-resolved contender/actor target identifier.</summary>
        [JsonPropertyName("target_contender_id")]
        public int? TargetContenderId { get; set; }

        /// <summary>Optional vertical field of view in degrees.</summary>
        [JsonPropertyName("fov_deg")]
        public float? FovDeg { get; set; }

        /// <summary>Optional easing curve name (e.g. <c>linear</c>, <c>smoothstep</c>).</summary>
        [JsonPropertyName("ease")]
        public string? Ease { get; set; }
    }

    /// <summary>
    /// Declarative camera rig specification applied via <see cref="IHamrCameraHost"/>.
    /// </summary>
    public sealed class HamrCameraRigDto
    {
        /// <summary>Optional camera name used for output directories and clip metadata.</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>Camera rig mode (<c>chase</c>, <c>orbit</c>, <c>free</c>, <c>look_at</c>, <c>dolly</c>, or <c>host_rig</c>).</summary>
        [JsonPropertyName("mode")]
        public string Mode { get; set; } = string.Empty;

        /// <summary>Optional world-space camera position <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("position")]
        public float[]? Position { get; set; }

        /// <summary>Optional world-space look-at target position <c>[x, y, z]</c>.</summary>
        [JsonPropertyName("look_at")]
        public float[]? LookAt { get; set; }

        /// <summary>Optional camera yaw angle in degrees.</summary>
        [JsonPropertyName("yaw_deg")]
        public float? YawDeg { get; set; }

        /// <summary>Optional camera pitch angle in degrees.</summary>
        [JsonPropertyName("pitch_deg")]
        public float? PitchDeg { get; set; }

        /// <summary>Optional orbit/chase distance from target in meters.</summary>
        [JsonPropertyName("distance_m")]
        public float? DistanceM { get; set; }

        /// <summary>Optional orbit angular velocity in degrees per second.</summary>
        [JsonPropertyName("orbit_speed_deg_s")]
        public float? OrbitSpeedDegPerSec { get; set; }

        /// <summary>Optional vertical field of view in degrees.</summary>
        [JsonPropertyName("fov_deg")]
        public float? FovDeg { get; set; }

        /// <summary>Optional host-resolved target handle string.</summary>
        [JsonPropertyName("target_handle")]
        public string? TargetHandle { get; set; }

        /// <summary>Optional host-resolved contender/actor target identifier.</summary>
        [JsonPropertyName("target_contender_id")]
        public int? TargetContenderId { get; set; }

        /// <summary>Optional host-defined rig identifier (e.g. <c>patron_drone</c>).</summary>
        [JsonPropertyName("rig_id")]
        public string? RigId { get; set; }

        /// <summary>Optional host-defined drone identifier.</summary>
        [JsonPropertyName("drone_id")]
        public int? DroneId { get; set; }

        /// <summary>Optional ordered camera keyframes for animated rigs.</summary>
        [JsonPropertyName("keyframes")]
        public List<HamrCameraKeyframeDto>? Keyframes { get; set; }
    }

    /// <summary>
    /// Request payload for <see cref="IHamrCameraHost.Reshoot"/>.
    /// </summary>
    public sealed class HamrReshootRequestDto
    {
        /// <summary>Optional take identifier to reshoot from.</summary>
        [JsonPropertyName("take_id")]
        public string? TakeId { get; set; }

        /// <summary>Optional start simulation timestamp in seconds.</summary>
        [JsonPropertyName("from_s")]
        public double? FromSec { get; set; }

        /// <summary>Optional end simulation timestamp in seconds.</summary>
        [JsonPropertyName("to_s")]
        public double? ToSec { get; set; }

        /// <summary>Optional start simulation tick.</summary>
        [JsonPropertyName("from_tick")]
        public int? FromTick { get; set; }

        /// <summary>Optional end simulation tick.</summary>
        [JsonPropertyName("to_tick")]
        public int? ToTick { get; set; }

        /// <summary>Optional capture frame rate for the reshoot.</summary>
        [JsonPropertyName("fps")]
        public int? Fps { get; set; }

        /// <summary>Optional list of camera rigs to render during the reshoot.</summary>
        [JsonPropertyName("cameras")]
        public List<HamrCameraRigDto>? Cameras { get; set; }
    }

    /// <summary>
    /// Metadata describing a captured extra-camera or reshoot output.
    /// </summary>
    public sealed class HamrCameraClipDto
    {
        /// <summary>Camera name associated with this output.</summary>
        [JsonPropertyName("camera")]
        public string Camera { get; set; } = string.Empty;

        /// <summary>Path to the muxed video clip, or null if only frames were written.</summary>
        [JsonPropertyName("clip_path")]
        public string? ClipPath { get; set; }

        /// <summary>Path to the representative or final PNG frame, or null if none.</summary>
        [JsonPropertyName("frame_path")]
        public string? FramePath { get; set; }

        /// <summary>Number of frames captured for this camera.</summary>
        [JsonPropertyName("frame_count")]
        public int FrameCount { get; set; }
    }

    /// <summary>
    /// Result returned by <see cref="IHamrCameraHost.Reshoot"/>.
    /// </summary>
    public readonly struct HamrReshootResult
    {
        /// <summary>True when the reshoot succeeded.</summary>
        public bool Succeeded { get; }

        /// <summary>Error message when <see cref="Succeeded"/> is false.</summary>
        public string? Error { get; }

        /// <summary>Clip/frame outputs produced by the reshoot, if any.</summary>
        public List<HamrCameraClipDto>? Outputs { get; }

        /// <summary>Initializes a <see cref="HamrReshootResult"/>.</summary>
        public HamrReshootResult(bool succeeded, string? error = null, List<HamrCameraClipDto>? outputs = null)
        {
            Succeeded = succeeded;
            Error = error;
            Outputs = outputs;
        }

        /// <summary>Creates a successful reshoot result with optional <paramref name="outputs"/>.</summary>
        public static HamrReshootResult Ok(List<HamrCameraClipDto>? outputs = null) =>
            new HamrReshootResult(true, null, outputs);

        /// <summary>Creates a failed reshoot result with <paramref name="error"/>.</summary>
        public static HamrReshootResult Fail(string error) =>
            new HamrReshootResult(false, error, null);
    }

    /// <summary>
    /// Optional capability interface implemented by <see cref="IHamrHost"/> or <see cref="IMultiSeatHamrHost"/>
    /// runtimes supporting declarative camera rigs, multi-camera capture batches, and deterministic reshoots.
    /// </summary>
    public interface IHamrCameraHost
    {
        /// <summary>Applies or clears (when null) the active camera rig.</summary>
        void SetCameraRig(HamrCameraRigDto? rig);

        /// <summary>
        /// Captures PNG-encoded frames for each rig in <paramref name="rigs"/> in order.
        /// Entries may be null when a camera rig fails or is unavailable.
        /// </summary>
        IReadOnlyList<byte[]?> CaptureCameraBatchPng(IReadOnlyList<HamrCameraRigDto> rigs);

        /// <summary>Executes a reshoot request writing outputs under <paramref name="outputDir"/>.</summary>
        HamrReshootResult Reshoot(HamrReshootRequestDto request, string outputDir);
    }

    /// <summary>
    /// Optional capability interface implemented by <see cref="IHamrHost"/> runtimes that can provide
    /// rich semantic contact descriptors and structured per-tick events for visionless telemetry.
    /// </summary>
    public interface IHamrRichTelemetryHost
    {
        /// <summary>Returns a rich semantic descriptor for the controlled actor, or null.</summary>
        HamrContactDescriptor? DescribeSelf();

        /// <summary>
        /// Returns a rich semantic descriptor for a sensor-gated contact handle, or null.
        /// Callers MUST only pass handles already present in the actor's sensed observation.
        /// </summary>
        HamrContactDescriptor? DescribeContact(ulong handleId);

        /// <summary>
        /// Drains structured notable events accumulated since the previous tick into <paramref name="eventsOut"/>.
        /// </summary>
        void DrainStructuredEvents(List<HamrDigestEventDto> eventsOut);
    }

    /// <summary>
    /// One independently controlled seat in an <see cref="IMultiSeatHamrHost"/> session.
    /// In multi-seat hosts, <see cref="Actor"/>.<see cref="IEinheri.Execute"/> stages or applies that seat's
    /// input without advancing the shared world clock; <see cref="IMultiSeatHamrHost.AdvanceSimulationTick"/>
    /// advances the shared world once per tick after all seats execute.
    /// </summary>
    public interface IHamrSeat
    {
        /// <summary>Stable seat identifier matching <c>^[A-Za-z0-9_-]{1,32}$</c>.</summary>
        string SeatId { get; }

        /// <summary>Controlled actor exposed through the locomotion-agnostic <see cref="IEinheri"/> contract.</summary>
        IEinheri Actor { get; }

        /// <summary>Optional seat-scoped rich semantic telemetry provider (strictly fog-of-war isolated per seat).</summary>
        IHamrRichTelemetryHost? RichTelemetry { get; }

        /// <summary>Applies a test-only developer operation scoped to this seat.</summary>
        void ApplyDevOp(HamrDevOp op);

        /// <summary>Updates this seat's camera look angles and/or camera mode.</summary>
        void SetCamera(float? yawDeg, float? pitchDeg, string? mode);

        /// <summary>Captures this seat's viewport to <paramref name="outPath"/> and returns the path, or null when headless.</summary>
        string? CaptureFramePng(string outPath);

        /// <summary>Drains collision events accumulated for this seat since the previous call into <paramref name="destination"/>.</summary>
        void DrainCollisions(List<HamrCollisionEvent> destination);

        /// <summary>Drains diagnostic event strings accumulated for this seat since the previous call into <paramref name="destination"/>.</summary>
        void DrainEvents(List<string> destination);
    }

    /// <summary>
    /// Opt-in capability interface implemented by an <see cref="IHamrSeat"/> (or legacy <see cref="IHamrHost"/>)
    /// that can raise seat-scoped wake alerts to interrupt an active or holding command window.
    /// </summary>
    public interface IHamrAlertSeat
    {
        /// <summary>
        /// Consumes a pending seat-scoped wake alert if one was raised during the current simulation tick.
        /// Returning true wakes this seat with <see cref="HamrWindowEndReason.HostAlert"/> (unless a higher-priority
        /// <see cref="HamrWindowEndReason.BranchInterrupt"/> or <see cref="HamrWindowEndReason.BreakWhen"/> already
        /// triggered on the same tick, in which case the alert is still consumed and logged to <c>events</c> so no
        /// phantom wake occurs on the next window's first tick).
        /// Whitespace-only or null <paramref name="alertName"/> values are normalized to <c>"host_alert"</c>;
        /// non-empty names are trimmed.
        /// </summary>
        bool TryConsumeWakeAlert(out string? alertName);
    }

    /// <summary>
    /// Opt-in capability interface implemented by an <see cref="IHamrSeat"/> in a multi-seat session
    /// to authorize global director, rewind, camera rig, reshoot, and global reset operations.
    /// Non-privileged multi-seat participants default to false unless explicitly opted in.
    /// </summary>
    public interface IHamrPrivilegedSeat
    {
        /// <summary>True if this seat is authorized to invoke global director/rewind/camera/reset operations.</summary>
        bool AllowDirectorOps { get; }
    }

    /// <summary>
    /// Multi-seat host boundary integrating <see cref="HamrSession"/> with a shared deterministic simulation
    /// driven by 1..N synchronized seats. In multi-seat hosts, each <see cref="IHamrSeat.Actor"/>.<see cref="IEinheri.Execute"/>
    /// stages/applies that seat's input without advancing the shared world clock, and
    /// <see cref="AdvanceSimulationTick"/> advances the shared world once per tick.
    /// </summary>
    public interface IMultiSeatHamrHost
    {
        /// <summary>Ordered list of seats participating in this session. Registration order is the deterministic evaluation order.</summary>
        IReadOnlyList<IHamrSeat> Seats { get; }

        /// <summary>Optional SAS+ smart-object ontology shared across the simulation.</summary>
        SmartObjectOntology? Ontology { get; }

        /// <summary>Synchronizes simulation pause state with the host runtime.</summary>
        void SyncPauseState(bool paused);

        /// <summary>Flushes pending world transforms and visual state before frame capture.</summary>
        void FlushRender();

        /// <summary>Advances the shared simulation world by <paramref name="simDt"/> seconds once per tick after all seats execute.</summary>
        void AdvanceSimulationTick(double simDt);

        /// <summary>Notifies the host when a seat transitions participation status (e.g., <see cref="HamrSeatStatus.Forfeited"/> or <see cref="HamrSeatStatus.Quit"/>).</summary>
        void OnSeatStatusChanged(string seatId, HamrSeatStatus status);

        /// <summary>Requests host termination with <paramref name="exitCode"/>.</summary>
        void RequestQuit(int exitCode);
    }

    /// <summary>
    /// Shared JSON serialization options and vector/enum helpers for Hamr IPC.
    /// </summary>
    public static class HamrJson
    {
        /// <summary>UTF-8 encoding without BOM.</summary>
        public static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        /// <summary>Default <see cref="JsonSerializerOptions"/> for Hamr command and state files.</summary>
        public static JsonSerializerOptions SerializerOptions { get; } = CreateOptions(safeFloatFallback: false);

        /// <summary>Fallback <see cref="JsonSerializerOptions"/> coercing any non-finite float/double to 0.</summary>
        internal static JsonSerializerOptions SafeSerializerOptions { get; } = CreateOptions(safeFloatFallback: true);

        private static JsonSerializerOptions CreateOptions(bool safeFloatFallback)
        {
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.Never
            };
            opts.Converters.Add(new SnakeCaseEnumConverter<HamrMode>());
            opts.Converters.Add(new SnakeCaseEnumConverter<HamrWindowEndReason>());
            opts.Converters.Add(new SnakeCaseEnumConverter<HamrCaptureMode>());
            opts.Converters.Add(new SnakeCaseEnumConverter<HamrSeatStatus>());
            opts.Converters.Add(new SnakeCaseEnumConverter<HamrSeatTimeoutPolicy>());
            opts.Converters.Add(new SnakeCaseEnumConverter<HamrSeatQuitPolicy>());
            opts.Converters.Add(new SnakeCaseEnumConverter<TacticalIntentKind>());
            opts.Converters.Add(new SnakeCaseEnumConverter<EinheriIntentStatus>());
            opts.Converters.Add(new SnakeCaseEnumConverter<EinheriFailureReason>());
            opts.Converters.Add(new SnakeCaseEnumConverter<EinheriFirePolicy>());
            opts.Converters.Add(new SnakeCaseEnumConverter<EinheriContactKind>());
            opts.Converters.Add(new SnakeCaseEnumConverter<EinheriLootFilter>());
            opts.Converters.Add(new SnakeCaseEnumConverter<EinheriCapabilities>());
            if (safeFloatFallback)
            {
                opts.Converters.Add(new SafeFiniteSingleConverter());
                opts.Converters.Add(new SafeFiniteDoubleConverter());
            }
            return opts;
        }

        /// <summary>Converts a <see cref="Vector3"/> to a sanitized 3-element float array.</summary>
        public static float[] FromVector3(Vector3 v) => new[]
        {
            SanitizeFinite(v.X),
            SanitizeFinite(v.Y),
            SanitizeFinite(v.Z)
        };

        /// <summary>Converts a 2- or 3-element float array to <see cref="Vector3"/>.</summary>
        public static Vector3 ToVector3(float[] values, float defaultY = 0f)
        {
            if (values == null || values.Length == 0)
            {
                return Vector3.Zero;
            }
            if (values.Length == 1)
            {
                return new Vector3(SanitizeFinite(values[0]), SanitizeFinite(defaultY), 0f);
            }
            if (values.Length == 2)
            {
                return new Vector3(SanitizeFinite(values[0]), SanitizeFinite(defaultY), SanitizeFinite(values[1]));
            }
            return new Vector3(SanitizeFinite(values[0]), SanitizeFinite(values[1]), SanitizeFinite(values[2]));
        }

        internal static float SanitizeFinite(float v) => float.IsFinite(v) ? v : 0f;

        internal static double SanitizeFinite(double v) => double.IsFinite(v) ? v : 0.0;

        private sealed class SafeFiniteSingleConverter : JsonConverter<float>
        {
            public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                => reader.GetSingle();

            public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
                => writer.WriteNumberValue(float.IsFinite(value) ? value : 0f);
        }

        private sealed class SafeFiniteDoubleConverter : JsonConverter<double>
        {
            public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                => reader.GetDouble();

            public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
                => writer.WriteNumberValue(double.IsFinite(value) ? value : 0.0);
        }

        /// <summary>Converts PascalCase enum names to snake_case and parses both snake_case and PascalCase.</summary>
        internal sealed class SnakeCaseEnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
        {
            private static readonly bool IsFlags = typeof(TEnum).IsDefined(typeof(FlagsAttribute), inherit: false);
            private static readonly Type UnderlyingType = Enum.GetUnderlyingType(typeof(TEnum));
            private static readonly ulong AllDefinedFlagsMask = ComputeAllDefinedFlagsMask();

            private static ulong ComputeAllDefinedFlagsMask()
            {
                ulong mask = 0;
                foreach (TEnum v in Enum.GetValues(typeof(TEnum)))
                {
                    ulong bits = Convert.ToUInt64(v, CultureInfo.InvariantCulture);
                    if (bits != 0UL && (bits & (bits - 1UL)) == 0UL)
                    {
                        mask |= bits;
                    }
                }
                return mask;
            }

            private static bool IsValidDefinedValue(TEnum candidate)
            {
                if (IsFlags)
                {
                    if (Enum.IsDefined(typeof(TEnum), candidate))
                    {
                        return true;
                    }
                    ulong bits = Convert.ToUInt64(candidate, CultureInfo.InvariantCulture);
                    return (bits & ~AllDefinedFlagsMask) == 0UL;
                }
                return Enum.IsDefined(typeof(TEnum), candidate);
            }

            private static bool TryConvertUnsigned(ulong numeric, out TEnum value)
            {
                if (UnderlyingType == typeof(byte) && numeric > byte.MaxValue) { value = default; return false; }
                if (UnderlyingType == typeof(sbyte) && numeric > (ulong)sbyte.MaxValue) { value = default; return false; }
                if (UnderlyingType == typeof(short) && numeric > (ulong)short.MaxValue) { value = default; return false; }
                if (UnderlyingType == typeof(ushort) && numeric > ushort.MaxValue) { value = default; return false; }
                if (UnderlyingType == typeof(int) && numeric > int.MaxValue) { value = default; return false; }
                if (UnderlyingType == typeof(uint) && numeric > uint.MaxValue) { value = default; return false; }
                if (UnderlyingType == typeof(long) && numeric > long.MaxValue) { value = default; return false; }

                value = (TEnum)Enum.ToObject(typeof(TEnum), numeric);
                return IsValidDefinedValue(value);
            }

            private static bool TryConvertSigned(long numeric, out TEnum value)
            {
                if (numeric < 0 &&
                    (UnderlyingType == typeof(byte) || UnderlyingType == typeof(ushort) ||
                     UnderlyingType == typeof(uint) || UnderlyingType == typeof(ulong)))
                {
                    value = default;
                    return false;
                }
                if (UnderlyingType == typeof(sbyte) && (numeric < sbyte.MinValue || numeric > sbyte.MaxValue)) { value = default; return false; }
                if (UnderlyingType == typeof(short) && (numeric < short.MinValue || numeric > short.MaxValue)) { value = default; return false; }
                if (UnderlyingType == typeof(int) && (numeric < int.MinValue || numeric > int.MaxValue)) { value = default; return false; }

                value = (TEnum)Enum.ToObject(typeof(TEnum), numeric);
                return IsValidDefinedValue(value);
            }

            public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.Number)
                {
                    if (reader.TryGetUInt64(out ulong numeric))
                    {
                        if (TryConvertUnsigned(numeric, out TEnum uVal))
                        {
                            return uVal;
                        }
                        throw new JsonException($"Invalid numeric value '{numeric}' for enum {typeof(TEnum).Name}.");
                    }
                    if (reader.TryGetInt64(out long signedNumeric))
                    {
                        if (TryConvertSigned(signedNumeric, out TEnum sVal))
                        {
                            return sVal;
                        }
                        throw new JsonException($"Invalid numeric value '{signedNumeric}' for enum {typeof(TEnum).Name}.");
                    }
                }
                else if (reader.TokenType == JsonTokenType.String)
                {
                    string raw = reader.GetString() ?? string.Empty;
                    if (TryParseFlexible(raw, out TEnum parsed))
                    {
                        return parsed;
                    }
                }
                throw new JsonException($"Unable to convert JSON value to {typeof(TEnum).Name}.");
            }

            public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
            {
                if (IsFlags)
                {
                    string name = value.ToString();
                    if (Enum.IsDefined(typeof(TEnum), value))
                    {
                        writer.WriteStringValue(ToSnakeCase(name));
                    }
                    else
                    {
                        writer.WriteNumberValue(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
                    }
                    return;
                }

                writer.WriteStringValue(ToSnakeCase(value.ToString()));
            }

            private static bool TryParseFlexible(string raw, out TEnum value)
            {
                string trimmed = raw.Trim();
                if (trimmed.Length == 0 || char.IsDigit(trimmed[0]) || trimmed[0] == '-' || trimmed[0] == '+')
                {
                    value = default;
                    return false;
                }

                if (Enum.TryParse(trimmed, ignoreCase: true, out value) && IsValidDefinedValue(value))
                {
                    return true;
                }

                string normalized = NormalizeIdentifier(raw);
                foreach (string name in Enum.GetNames(typeof(TEnum)))
                {
                    if (string.Equals(NormalizeIdentifier(name), normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        value = (TEnum)Enum.Parse(typeof(TEnum), name);
                        return true;
                    }
                }

                if (IsFlags && raw.IndexOf(',') >= 0)
                {
                    ulong combined = 0;
                    string[] parts = raw.Split(',');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (!TryParseFlexible(parts[i].Trim(), out TEnum part))
                        {
                            value = default;
                            return false;
                        }
                        combined |= Convert.ToUInt64(part, CultureInfo.InvariantCulture);
                    }
                    value = (TEnum)Enum.ToObject(typeof(TEnum), combined);
                    return IsValidDefinedValue(value);
                }

                value = default;
                return false;
            }

            private static string NormalizeIdentifier(string s)
            {
                var sb = new StringBuilder(s.Length);
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c != '_' && c != '-' && c != ' ')
                    {
                        sb.Append(char.ToLowerInvariant(c));
                    }
                }
                return sb.ToString();
            }

            private static string ToSnakeCase(string pascal)
            {
                if (string.IsNullOrEmpty(pascal))
                {
                    return string.Empty;
                }

                var sb = new StringBuilder(pascal.Length + 4);
                for (int i = 0; i < pascal.Length; i++)
                {
                    char c = pascal[i];
                    if (char.IsUpper(c))
                    {
                        if (i > 0 && (char.IsLower(pascal[i - 1]) || char.IsDigit(pascal[i - 1])))
                        {
                            sb.Append('_');
                        }
                        else if (i > 0 && i + 1 < pascal.Length && char.IsLower(pascal[i + 1]))
                        {
                            sb.Append('_');
                        }
                        sb.Append(char.ToLowerInvariant(c));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }
        }
    }
}
