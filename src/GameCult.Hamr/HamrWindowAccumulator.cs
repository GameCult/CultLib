using System;
using System.Collections.Generic;
using System.Numerics;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;

namespace GameCult.Hamr
{
    /// <summary>
    /// Decoupled, zero-allocation per-tick telemetry accumulator producing compact
    /// <see cref="HamrWindowDigestDto"/> summaries at window boundaries.
    /// Designed to be reused both by <see cref="HamrSession"/> and by non-pausing live in-process NPCs.
    /// </summary>
    public sealed class HamrWindowAccumulator
    {
        /// <summary>Maximum notable events retained per window before incrementing <c>events_dropped</c>.</summary>
        public const int MaxDigestEvents = 32;

        private const float HealthEventDeltaThreshold = 0.01f;
        private const float OverheatEnterThreshold = 0.85f;
        private const float OverheatExitThreshold = 0.75f;
        private const float ZoneUrgencyEnterThreshold = 0.5f;
        private const float ZoneUrgencyExitThreshold = 0.3f;

        private readonly bool _leftHanded;
        private readonly float[] _branchDwellSec = new float[PolicyExpressionCompiler.MaxBranches];
        private readonly List<HamrDigestEventDto> _events = new List<HamrDigestEventDto>(MaxDigestEvents);
        private readonly List<HamrDigestEventDto> _hostEventScratch = new List<HamrDigestEventDto>(16);

        /// <summary>
        /// Initializes a <see cref="HamrWindowAccumulator"/>.
        /// Defaults to right-handed Y-up coordinates (<paramref name="leftHanded"/> = <c>false</c>, matching
        /// <see cref="System.Numerics"/> and Godot). Pass <c>true</c> for left-handed Y-up hosts such as Unity.
        /// </summary>
        public HamrWindowAccumulator(bool leftHanded = false)
        {
            _leftHanded = leftHanded;
        }

        private double _simDurationS;
        private int _ticks;
        private bool _hasFirstTick;
        private bool _hasValidPos;
        private bool _hasValidHealth;
        private bool _hasValidHeat;

        private Vector3 _startPos;
        private Vector3 _prevPos;
        private Vector3 _endPos;
        private float _pathDistanceM;

        private float _healthStart;
        private float _healthMin;
        private float _healthMax;
        private float _healthEnd;
        private float _lastReportedHealth;

        private float _heatStart;
        private float _heatMin;
        private float _heatMax;
        private float _heatEnd;

        private int _peakHostileCount;
        private bool _hasHostileDist;
        private float _minHostileDistM;
        private float _blockedTimeS;

        private bool _wasOverheated;
        private bool _wasZoneWarning;
        private bool _wasBlocked;
        private int _eventsDropped;

        /// <summary>Number of ticks recorded since the last <see cref="Reset"/>.</summary>
        public int Ticks => _ticks;

        /// <summary>Simulated duration accumulated since the last <see cref="Reset"/>.</summary>
        public double SimDurationS => _simDurationS;

        /// <summary>
        /// Resets all window accumulators and clears buffered events without reallocating internal storage.
        /// </summary>
        public void Reset()
        {
            Array.Clear(_branchDwellSec, 0, _branchDwellSec.Length);
            _events.Clear();
            _hostEventScratch.Clear();

            _simDurationS = 0.0;
            _ticks = 0;
            _hasFirstTick = false;
            _hasValidPos = false;
            _hasValidHealth = false;
            _hasValidHeat = false;

            _startPos = Vector3.Zero;
            _prevPos = Vector3.Zero;
            _endPos = Vector3.Zero;
            _pathDistanceM = 0f;

            _healthStart = 0f;
            _healthMin = 0f;
            _healthMax = 0f;
            _healthEnd = 0f;
            _lastReportedHealth = 0f;

            _heatStart = 0f;
            _heatMin = 0f;
            _heatMax = 0f;
            _heatEnd = 0f;

            _peakHostileCount = 0;
            _hasHostileDist = false;
            _minHostileDistM = float.PositiveInfinity;
            _blockedTimeS = 0f;

            _wasOverheated = false;
            _wasZoneWarning = false;
            _wasBlocked = false;
            _eventsDropped = 0;
        }

        /// <summary>
        /// Records one simulation tick of observation telemetry. Allocates zero heap memory on ordinary ticks
        /// (when no new notable events trigger).
        /// </summary>
        public void RecordTick(
            in EinheriObservation obs,
            double simDt,
            int activeLeafBranchIndex = -1,
            IHamrRichTelemetryHost? richHost = null)
        {
            double dt = double.IsFinite(simDt) && simDt > 0.0 ? simDt : 0.0;
            float dtF = (float)dt;
            _simDurationS += dt;
            _ticks++;

            ref readonly EinheriSelfState self = ref obs.Self;
            bool posFinite = IsFinite(self.Position);
            Vector3 pos = posFinite ? self.Position : _prevPos;
            bool healthFinite = float.IsFinite(self.HealthRatio);
            bool heatFinite = float.IsFinite(self.HeatOrResourceLoad);
            double simTimeS = double.IsFinite(obs.Tick.ElapsedTimeSec) ? obs.Tick.ElapsedTimeSec : _simDurationS;

            _hasFirstTick = true;

            if (posFinite)
            {
                if (!_hasValidPos)
                {
                    _hasValidPos = true;
                    _startPos = self.Position;
                    _prevPos = self.Position;
                    _endPos = self.Position;
                }
                else
                {
                    float stepDist = Vector3.Distance(_prevPos, self.Position);
                    if (float.IsFinite(stepDist) && stepDist > 0f)
                    {
                        float nextPathDist = _pathDistanceM + stepDist;
                        if (float.IsFinite(nextPathDist))
                        {
                            _pathDistanceM = nextPathDist;
                        }
                    }
                    _prevPos = self.Position;
                    _endPos = self.Position;
                }
            }

            if (healthFinite)
            {
                float health = self.HealthRatio;
                if (!_hasValidHealth)
                {
                    _hasValidHealth = true;
                    _healthStart = health;
                    _healthMin = health;
                    _healthMax = health;
                    _healthEnd = health;
                    _lastReportedHealth = health;
                }
                else
                {
                    if (health < _healthMin) _healthMin = health;
                    if (health > _healthMax) _healthMax = health;
                    _healthEnd = health;
                }
            }

            if (heatFinite)
            {
                float heat = self.HeatOrResourceLoad;
                if (!_hasValidHeat)
                {
                    _hasValidHeat = true;
                    _heatStart = heat;
                    _heatMin = heat;
                    _heatMax = heat;
                    _heatEnd = heat;
                }
                else
                {
                    if (heat < _heatMin) _heatMin = heat;
                    if (heat > _heatMax) _heatMax = heat;
                    _heatEnd = heat;
                }
            }

            // Scan sensed contacts for hostile count and nearest hostile distance.
            int hostileCount = 0;
            ulong nearestHostileHandle = 0UL;
            float nearestHostileDist = float.PositiveInfinity;
            Vector3 nearestHostilePos = Vector3.Zero;

            ReadOnlySpan<EinheriContact> contacts = obs.Contacts;
            for (int i = 0; i < contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref contacts[i];
                if (c.Kind == EinheriContactKind.HostileCombatant &&
                    !c.IsDisabled &&
                    c.CanEngage &&
                    (c.Flags & EinheriContactFlags.BearingOnly) == 0)
                {
                    hostileCount++;
                    if (posFinite && IsFinite(c.Position))
                    {
                        float d = Vector3.Distance(pos, c.Position);
                        if (float.IsFinite(d) && d < nearestHostileDist)
                        {
                            nearestHostileDist = d;
                            nearestHostileHandle = c.HandleId;
                            nearestHostilePos = c.Position;
                        }
                    }
                }
            }

            if (hostileCount > _peakHostileCount)
            {
                _peakHostileCount = hostileCount;
            }
            if (float.IsFinite(nearestHostileDist))
            {
                if (!_hasHostileDist || nearestHostileDist < _minHostileDistM)
                {
                    _hasHostileDist = true;
                    _minHostileDistM = nearestHostileDist;
                }
            }

            if (activeLeafBranchIndex >= 0 && activeLeafBranchIndex < _branchDwellSec.Length)
            {
                _branchDwellSec[activeLeafBranchIndex] += dtF;
            }

            bool isBlocked = obs.LastFeedback.Status == EinheriIntentStatus.Blocked;
            if (isBlocked)
            {
                _blockedTimeS += dtF;
            }

            // Baseline auto-detected events (cumulative DoT / heal tracking across ticks).
            if (healthFinite && _ticks > 1)
            {
                float health = self.HealthRatio;
                float cumDelta = health - _lastReportedHealth;
                if (float.IsFinite(cumDelta))
                {
                    if (cumDelta <= -(HealthEventDeltaThreshold - 1e-6f))
                    {
                        float? bearing = nearestHostileHandle != 0UL && posFinite
                            ? ComputeBearingDeg(self.Forward, nearestHostilePos - pos, _leftHanded)
                            : (float?)null;
                        float? dist = nearestHostileHandle != 0UL ? MathF.Round(nearestHostileDist, 3) : (float?)null;
                        AddEvent(simTimeS, "damage_taken", nearestHostileHandle, bearing, dist, MathF.Round(cumDelta, 4), null);
                        _lastReportedHealth = health;
                    }
                    else if (cumDelta >= HealthEventDeltaThreshold - 1e-6f)
                    {
                        AddEvent(simTimeS, "healed", 0UL, null, null, MathF.Round(cumDelta, 4), null);
                        _lastReportedHealth = health;
                    }
                }
            }

            if (heatFinite)
            {
                float heat = self.HeatOrResourceLoad;
                if (heat >= OverheatEnterThreshold && !_wasOverheated)
                {
                    _wasOverheated = true;
                    AddEvent(simTimeS, "overheat_warning", 0UL, null, null, MathF.Round(heat, 4), null);
                }
                else if (heat < OverheatExitThreshold)
                {
                    _wasOverheated = false;
                }
            }

            bool zoneHigh = obs.Zone.HasActiveZone &&
                float.IsFinite(obs.Zone.Urgency) &&
                obs.Zone.Urgency >= ZoneUrgencyEnterThreshold;
            if (zoneHigh && !_wasZoneWarning)
            {
                _wasZoneWarning = true;
                float? zoneBearing = posFinite && IsFinite(obs.Zone.SafeCenter)
                    ? ComputeBearingDeg(self.Forward, obs.Zone.SafeCenter - pos, _leftHanded)
                    : (float?)null;
                float? edgeDist = float.IsFinite(obs.Zone.SignedDistanceToEdge)
                    ? MathF.Round(obs.Zone.SignedDistanceToEdge, 3)
                    : (float?)null;
                AddEvent(simTimeS, "zone_warning", 0UL, zoneBearing, edgeDist, MathF.Round(obs.Zone.Urgency, 4), null);
            }
            else if (!obs.Zone.HasActiveZone ||
                     !float.IsFinite(obs.Zone.Urgency) ||
                     obs.Zone.Urgency < ZoneUrgencyExitThreshold)
            {
                _wasZoneWarning = false;
            }

            if (isBlocked && !_wasBlocked)
            {
                _wasBlocked = true;
                Vector3 blockerDir = obs.LastFeedback.BlockerDirection;
                float? blockerBearing = blockerDir.LengthSquared() > 1e-6f
                    ? ComputeBearingDeg(self.Forward, blockerDir, _leftHanded)
                    : (float?)null;
                float? blockerDist = float.IsFinite(obs.LastFeedback.BlockerDistanceM) && obs.LastFeedback.BlockerDistanceM > 0f
                    ? MathF.Round(obs.LastFeedback.BlockerDistanceM, 3)
                    : (float?)null;
                AddEvent(
                    simTimeS,
                    "blocked_started",
                    obs.LastFeedback.BlockerHandle,
                    blockerBearing,
                    blockerDist,
                    null,
                    obs.LastFeedback.FailureReason != EinheriFailureReason.None
                        ? EinheriAffordanceId.ToSnakeCase(obs.LastFeedback.FailureReason.ToString())
                        : null);
            }
            else if (!isBlocked)
            {
                _wasBlocked = false;
            }

            // Ingest structured host events if provided.
            if (richHost != null)
            {
                _hostEventScratch.Clear();
                richHost.DrainStructuredEvents(_hostEventScratch);
                for (int i = 0; i < _hostEventScratch.Count; i++)
                {
                    HamrDigestEventDto ev = _hostEventScratch[i];
                    if (ev == null)
                    {
                        continue;
                    }
                    if (_events.Count >= MaxDigestEvents)
                    {
                        _eventsDropped++;
                        continue;
                    }
                    _events.Add(new HamrDigestEventDto
                    {
                        SimTimeS = double.IsFinite(ev.SimTimeS) ? Math.Round(ev.SimTimeS, 4) : Math.Round(simTimeS, 4),
                        Kind = string.IsNullOrWhiteSpace(ev.Kind) ? "host_event" : ev.Kind.Trim(),
                        SubjectHandle = ev.SubjectHandle,
                        BearingDeg = ev.BearingDeg.HasValue && float.IsFinite(ev.BearingDeg.Value)
                            ? MathF.Round(NormalizeBearingDeg(ev.BearingDeg.Value), 2)
                            : (float?)null,
                        DistanceM = ev.DistanceM.HasValue && float.IsFinite(ev.DistanceM.Value)
                            ? MathF.Round(ev.DistanceM.Value, 3)
                            : (float?)null,
                        Delta = ev.Delta.HasValue && float.IsFinite(ev.Delta.Value)
                            ? MathF.Round(ev.Delta.Value, 4)
                            : (float?)null,
                        Detail = string.IsNullOrWhiteSpace(ev.Detail) ? null : ev.Detail!.Trim()
                    });
                }
            }
        }

        private static float SafeRound4(float value) => float.IsFinite(value) ? MathF.Round(value, 4) : 0f;

        /// <summary>
        /// Materializes a serializable <see cref="HamrWindowDigestDto"/> snapshot at window finalize.
        /// </summary>
        public HamrWindowDigestDto BuildDigest(CompiledPolicy? policy = null)
        {
            float netDisp = _hasFirstTick && _hasValidPos ? Vector3.Distance(_startPos, _endPos) : 0f;
            if (!float.IsFinite(netDisp)) netDisp = 0f;
            float pathDist = float.IsFinite(_pathDistanceM) ? _pathDistanceM : 0f;
            float avgSpeed = _simDurationS > 1e-6 ? (float)(pathDist / _simDurationS) : 0f;
            if (!float.IsFinite(avgSpeed)) avgSpeed = 0f;

            var branchDwell = new Dictionary<string, float>(StringComparer.Ordinal);
            for (int i = 0; i < _branchDwellSec.Length; i++)
            {
                if (_branchDwellSec[i] > 0f && float.IsFinite(_branchDwellSec[i]))
                {
                    string name = policy != null && i < policy.Branches.Length
                        ? policy.Branches[i].Name
                        : $"branch_{i}";
                    branchDwell[name] = MathF.Round(_branchDwellSec[i], 4);
                }
            }

            float healthDelta = _hasValidHealth ? (_healthEnd - _healthStart) : 0f;
            float heatDelta = _hasValidHeat ? (_heatEnd - _heatStart) : 0f;

            return new HamrWindowDigestDto
            {
                SimDurationS = double.IsFinite(_simDurationS) ? Math.Round(_simDurationS, 4) : 0.0,
                Ticks = _ticks,
                NetDisplacementM = SafeRound4(netDisp),
                PathDistanceM = SafeRound4(pathDist),
                AvgSpeed = SafeRound4(avgSpeed),
                Health = new HamrScalarRangeDto
                {
                    Start = SafeRound4(_healthStart),
                    Min = SafeRound4(_healthMin),
                    Max = SafeRound4(_healthMax),
                    End = SafeRound4(_healthEnd),
                    Delta = SafeRound4(healthDelta)
                },
                HeatOrResource = new HamrScalarRangeDto
                {
                    Start = SafeRound4(_heatStart),
                    Min = SafeRound4(_heatMin),
                    Max = SafeRound4(_heatMax),
                    End = SafeRound4(_heatEnd),
                    Delta = SafeRound4(heatDelta)
                },
                PeakHostileCount = _peakHostileCount,
                MinHostileDistM = _hasHostileDist && float.IsFinite(_minHostileDistM) ? MathF.Round(_minHostileDistM, 4) : (float?)null,
                BlockedTimeS = SafeRound4(_blockedTimeS),
                BranchDwellS = branchDwell,
                NotableEvents = new List<HamrDigestEventDto>(_events),
                EventsDropped = _eventsDropped
            };
        }

        /// <summary>
        /// Computes horizontal actor-relative bearing in degrees in <c>[-180, +180]</c> on the XZ plane:
        /// <c>0</c> = ahead, <c>+90</c> = right, <c>-90</c> = left, <c>±180</c> = behind.
        /// Defaults to right-handed Y-up (<c>right = Cross(forward, UnitY) = (-fz, 0, fx)</c>);
        /// pass <paramref name="leftHanded"/> = <c>true</c> for left-handed Y-up (<c>right = Cross(UnitY, forward) = (fz, 0, -fx)</c>).
        /// </summary>
        public static float ComputeBearingDeg(Vector3 selfForward, Vector3 toTarget, bool leftHanded = false)
        {
            float fx = float.IsFinite(selfForward.X) ? selfForward.X : 0f;
            float fz = float.IsFinite(selfForward.Z) ? selfForward.Z : 0f;
            float fLenSq = fx * fx + fz * fz;
            if (fLenSq <= 1e-8f)
            {
                fx = 0f;
                fz = leftHanded ? 1f : -1f;
            }
            else
            {
                float invF = 1f / MathF.Sqrt(fLenSq);
                fx *= invF;
                fz *= invF;
            }

            float tx = float.IsFinite(toTarget.X) ? toTarget.X : 0f;
            float tz = float.IsFinite(toTarget.Z) ? toTarget.Z : 0f;
            float tLenSq = tx * tx + tz * tz;
            if (tLenSq <= 1e-8f)
            {
                return 0f;
            }

            float dotFwd = fx * tx + fz * tz;
            // Right-handed Y-up: right = Cross(forward, UnitY) = (-fz, 0, fx).
            // Left-handed Y-up:  right = Cross(UnitY, forward) = (fz, 0, -fx).
            float dotRight = leftHanded
                ? (fz * tx - fx * tz)
                : (-fz * tx + fx * tz);
            float deg = MathF.Atan2(dotRight, dotFwd) * (180f / MathF.PI);
            return float.IsFinite(deg) ? MathF.Round(NormalizeBearingDeg(deg), 2) : 0f;
        }

        private static float NormalizeBearingDeg(float deg)
        {
            if (!float.IsFinite(deg))
            {
                return 0f;
            }
            float rem = MathF.IEEERemainder(deg, 360f);
            return float.IsFinite(rem) ? rem : 0f;
        }

        private void AddEvent(
            double simTimeS,
            string kind,
            ulong subjectHandle,
            float? bearingDeg,
            float? distanceM,
            float? delta,
            string? detail)
        {
            if (_events.Count >= MaxDigestEvents)
            {
                _eventsDropped++;
                return;
            }

            _events.Add(new HamrDigestEventDto
            {
                SimTimeS = Math.Round(simTimeS, 4),
                Kind = kind,
                SubjectHandle = subjectHandle,
                BearingDeg = bearingDeg,
                DistanceM = distanceM,
                Delta = delta,
                Detail = detail
            });
        }

        private static bool IsFinite(Vector3 v)
            => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }
}
