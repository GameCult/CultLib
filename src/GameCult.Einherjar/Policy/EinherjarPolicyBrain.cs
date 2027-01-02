using System;
using System.Collections.Generic;
using System.Numerics;
using GameCult.Einherjar.BuiltinBrains;

namespace GameCult.Einherjar.Policy
{
    /// <summary>
    /// Snapshot of runtime telemetry for a single branch in <see cref="EinherjarPolicyBrain"/>.
    /// </summary>
    public readonly struct PolicyBranchTelemetry
    {
        /// <summary>Branch name.</summary>
        public readonly string Name;

        /// <summary>True when the branch is currently active.</summary>
        public readonly bool IsActive;

        /// <summary>True when the branch's hysteresis gate is currently latched.</summary>
        public readonly bool HysteresisLatched;

        /// <summary>Total number of times the branch has activated since last reset.</summary>
        public readonly uint Activations;

        /// <summary>Total cumulative active time in seconds.</summary>
        public readonly float ActiveTimeSec;

        /// <summary>Number of times the branch activated within the current telemetry window.</summary>
        public readonly uint WindowActivations;

        /// <summary>Active time in seconds accumulated within the current telemetry window.</summary>
        public readonly float WindowActiveTimeSec;

        /// <summary>Remaining minimum dwell time in seconds.</summary>
        public readonly float DwellRemainingSec;

        /// <summary>Remaining exit cooldown time in seconds.</summary>
        public readonly float CooldownRemainingSec;

        internal PolicyBranchTelemetry(
            string name,
            bool isActive,
            bool hysteresisLatched,
            uint activations,
            float activeTimeSec,
            uint windowActivations,
            float windowActiveTimeSec,
            float dwellRemainingSec,
            float cooldownRemainingSec)
        {
            Name = name;
            IsActive = isActive;
            HysteresisLatched = hysteresisLatched;
            Activations = activations;
            ActiveTimeSec = activeTimeSec;
            WindowActivations = windowActivations;
            WindowActiveTimeSec = windowActiveTimeSec;
            DwellRemainingSec = dwellRemainingSec;
            CooldownRemainingSec = cooldownRemainingSec;
        }
    }

    /// <summary>
    /// Deterministic, zero-allocation reactive priority-branch brain driven by a compiled
    /// <see cref="CompiledPolicy"/>.
    /// </summary>
    public sealed class EinherjarPolicyBrain : IEinherjarBrain
    {
        private struct BranchState
        {
            public bool IsActive;
            public bool HysteresisLatched;
            public float DwellRemainingSec;
            public float CooldownRemainingSec;
            public uint Activations;
            public float ActiveTimeSec;
            public uint WindowActivations;
            public float WindowActiveTimeSec;
        }

        private readonly CompiledPolicy _policy;
        private readonly float[] _varValues;
        private readonly BranchState[] _branchStates;

        private EinherjarRng _rng;
        private BlockedHandleMemory _blocked;
        private float _sideSign = 1f;
        private ulong _activeBranchMask;
        private int _activeLeafIndex = -1;
        private bool _pendingInterrupt;
        private string? _lastInterruptBranch;
        private bool _isInitialTick = true;
        private float _windowElapsedSec;
        private float _windowRemainingSec;
        private uint _ticksEvaluated;
        private uint _windowTicksEvaluated;
        private uint _branchSwitches;
        private uint _windowBranchSwitches;

        /// <summary>Compiled policy executed by this brain instance.</summary>
        public CompiledPolicy Policy => _policy;

        /// <inheritdoc />
        public BrainKey Key => EinherjarBrains.Policy;

        /// <summary>Bitmask of currently active branch indices (ancestor-to-leaf path).</summary>
        public ulong ActiveBranchMask => _activeBranchMask;

        /// <summary>Name of the currently active leaf branch, or null if falling back to Hold.</summary>
        public string? ActiveLeafBranchName =>
            _activeLeafIndex >= 0 && _activeLeafIndex < _policy.Branches.Length
                ? _policy.Branches[_activeLeafIndex].Name
                : null;

        /// <summary>Index of the currently active leaf branch, or -1 if falling back to Hold.</summary>
        public int ActiveLeafIndex => _activeLeafIndex;

        /// <summary>Name of the branch that most recently fired an interrupt, if any.</summary>
        public string? LastInterruptBranchName => _lastInterruptBranch;

        /// <summary>Total ticks evaluated since the last <see cref="Reset"/>.</summary>
        public uint TicksEvaluated => _ticksEvaluated;

        /// <summary>Ticks evaluated since the last <see cref="BeginWindowTelemetry"/> or <see cref="Reset"/>.</summary>
        public uint WindowTicksEvaluated => _windowTicksEvaluated;

        /// <summary>Total leaf branch transitions since the last <see cref="Reset"/>.</summary>
        public uint BranchSwitches => _branchSwitches;

        /// <summary>Leaf branch transitions since the last <see cref="BeginWindowTelemetry"/> or <see cref="Reset"/>.</summary>
        public uint WindowBranchSwitches => _windowBranchSwitches;

        /// <summary>
        /// Initializes an <see cref="EinherjarPolicyBrain"/> executing <paramref name="policy"/>.
        /// Pre-allocates all runtime state buffers so <see cref="Decide"/> allocates zero bytes.
        /// </summary>
        public EinherjarPolicyBrain(CompiledPolicy policy)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _varValues = _policy.Vars.Length == 0 ? Array.Empty<float>() : new float[_policy.Vars.Length];
            _branchStates = new BranchState[_policy.BranchCount];
            Reset(0, 0, 0);
        }

        /// <summary>
        /// Updates the Hamr window elapsed/remaining seconds read by <c>window.elapsed</c> and <c>window.remaining</c>.
        /// </summary>
        public void SetWindowTiming(float elapsedSec, float remainingSec)
        {
            _windowElapsedSec = float.IsFinite(elapsedSec) && elapsedSec > 0f ? elapsedSec : 0f;
            _windowRemainingSec = float.IsFinite(remainingSec) && remainingSec > 0f ? remainingSec : 0f;
        }

        /// <summary>
        /// Consumes any pending edge-triggered <c>interrupt: true</c> signal raised on the latest tick.
        /// </summary>
        public bool ConsumePendingInterrupt(out string? branchName)
        {
            if (_pendingInterrupt)
            {
                _pendingInterrupt = false;
                branchName = _lastInterruptBranch;
                return true;
            }
            branchName = null;
            return false;
        }

        /// <summary>
        /// Resets per-window telemetry counters without disturbing cumulative totals or active branch state.
        /// Zero-allocation.
        /// </summary>
        public void BeginWindowTelemetry()
        {
            _windowTicksEvaluated = 0u;
            _windowBranchSwitches = 0u;
            for (int i = 0; i < _branchStates.Length; i++)
            {
                _branchStates[i].WindowActivations = 0u;
                _branchStates[i].WindowActiveTimeSec = 0f;
            }
        }

        /// <summary>
        /// Copies current variable and branch telemetry into caller-owned collections (for Hamr snapshots).
        /// </summary>
        public void CopyTelemetry(
            List<string> activePathOut,
            Dictionary<string, float> varsOut,
            List<PolicyBranchTelemetry> branchesOut)
        {
            if (activePathOut == null) throw new ArgumentNullException(nameof(activePathOut));
            if (varsOut == null) throw new ArgumentNullException(nameof(varsOut));
            if (branchesOut == null) throw new ArgumentNullException(nameof(branchesOut));

            activePathOut.Clear();
            varsOut.Clear();
            branchesOut.Clear();

            for (int i = 0; i < _policy.Vars.Length; i++)
            {
                float v = _varValues[i];
                varsOut[_policy.Vars[i].Name] = float.IsFinite(v) ? v : 0f;
            }

            for (int i = 0; i < _policy.Branches.Length; i++)
            {
                CompiledPolicyBranch b = _policy.Branches[i];
                ref readonly BranchState st = ref _branchStates[i];
                if (st.IsActive)
                {
                    activePathOut.Add(b.Name);
                }
                branchesOut.Add(new PolicyBranchTelemetry(
                    b.Name,
                    st.IsActive,
                    st.HysteresisLatched,
                    st.Activations,
                    st.ActiveTimeSec,
                    st.WindowActivations,
                    st.WindowActiveTimeSec,
                    st.DwellRemainingSec,
                    st.CooldownRemainingSec));
            }
        }

        /// <inheritdoc />
        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            _rng = EinherjarRng.FromMatch(matchSeed, actorId, salt: 0x504F4C59u);
            _sideSign = _rng.NextSign();
            _blocked.Reset();
            Array.Clear(_varValues, 0, _varValues.Length);
            Array.Clear(_branchStates, 0, _branchStates.Length);
            _activeBranchMask = 0UL;
            _activeLeafIndex = -1;
            _pendingInterrupt = false;
            _lastInterruptBranch = null;
            _isInitialTick = true;
            _windowElapsedSec = 0f;
            _windowRemainingSec = 0f;
            _ticksEvaluated = 0u;
            _windowTicksEvaluated = 0u;
            _branchSwitches = 0u;
            _windowBranchSwitches = 0u;
        }

        /// <inheritdoc />
        public TacticalIntent Decide(in EinheriObservation obs)
        {
            float dt = obs.Tick.Dt > 0f && float.IsFinite(obs.Tick.Dt) ? obs.Tick.Dt : 0f;
            _ticksEvaluated++;
            _windowTicksEvaluated++;
            if (_blocked.Update(dt, in obs.LastFeedback))
            {
                _sideSign = -_sideSign;
            }

            for (int i = 0; i < _branchStates.Length; i++)
            {
                ref BranchState st = ref _branchStates[i];
                if (st.CooldownRemainingSec > 0f)
                {
                    st.CooldownRemainingSec = MathF.Max(0f, st.CooldownRemainingSec - dt);
                    if (st.CooldownRemainingSec <= 1e-6f)
                    {
                        st.CooldownRemainingSec = 0f;
                    }
                }
                if (st.IsActive && st.DwellRemainingSec > 0f)
                {
                    st.DwellRemainingSec = MathF.Max(0f, st.DwellRemainingSec - dt);
                    if (st.DwellRemainingSec <= 1e-6f)
                    {
                        st.DwellRemainingSec = 0f;
                    }
                }
            }

            PolicySenseCache sense = PolicySenseCache.Build(in obs, in _blocked);

            for (int i = 0; i < _policy.Vars.Length; i++)
            {
                var varCtx = new PolicyEvalContext(
                    in obs,
                    in sense,
                    PolicyContactSlot.Missing,
                    new ReadOnlySpan<float>(_varValues, 0, i),
                    _activeBranchMask,
                    _windowElapsedSec,
                    _windowRemainingSec);
                _varValues[i] = PolicyExpressionVm.Evaluate(in _policy.Vars[i].Expr, in varCtx);
            }

            ulong prevMask = _activeBranchMask;
            int prevLeaf = _activeLeafIndex;
            ulong newMask = 0UL;
            int activeLeaf = -1;
            TacticalIntent result = TacticalIntent.Hold(
                obs.Self.Position + obs.Self.Forward * 20f,
                EinheriFirePolicy.HoldFire);

            TryEvaluateBranchList(
                _policy.RootBranchIndices,
                in obs,
                in sense,
                ref newMask,
                ref activeLeaf,
                ref result);

            // Halt any branch that was previously active and is no longer on the active path
            // (covers higher-priority preemption even during min_dwell_s, sibling switches, and exits).
            ulong exitedMask = prevMask & ~newMask;
            if (exitedMask != 0UL)
            {
                for (int i = 0; i < _branchStates.Length; i++)
                {
                    if ((exitedMask & (1UL << i)) != 0UL)
                    {
                        HaltSingleBranch(i);
                    }
                }
            }

            // Accrue active time AFTER branch evaluation so a 1-tick activation records dt
            // and an exiting branch is not over-credited.
            if (newMask != 0UL)
            {
                for (int i = 0; i < _branchStates.Length; i++)
                {
                    if ((newMask & (1UL << i)) != 0UL)
                    {
                        _branchStates[i].ActiveTimeSec += dt;
                        _branchStates[i].WindowActiveTimeSec += dt;
                    }
                }
            }

            if (activeLeaf != prevLeaf && prevLeaf >= 0)
            {
                _branchSwitches++;
                _windowBranchSwitches++;
            }

            _activeBranchMask = newMask;
            _activeLeafIndex = activeLeaf;

            ulong enteredMask = newMask & ~prevMask;
            _pendingInterrupt = false;
            if (enteredMask != 0UL && (!_isInitialTick || _policy.InterruptOnInitialTick))
            {
                for (int i = 0; i < _policy.Branches.Length; i++)
                {
                    if ((enteredMask & (1UL << i)) != 0UL && _policy.Branches[i].Interrupt)
                    {
                        _pendingInterrupt = true;
                        _lastInterruptBranch = _policy.Branches[i].Name;
                        break;
                    }
                }
            }
            _isInitialTick = false;

            return result;
        }

        private bool TryEvaluateBranchList(
            int[] branchIndices,
            in EinheriObservation obs,
            in PolicySenseCache sense,
            ref ulong newMask,
            ref int activeLeaf,
            ref TacticalIntent intent)
        {
            for (int i = 0; i < branchIndices.Length; i++)
            {
                if (TryEvaluateBranch(
                        branchIndices[i],
                        in obs,
                        in sense,
                        ref newMask,
                        ref activeLeaf,
                        ref intent))
                {
                    return true;
                }
            }
            return false;
        }

        private bool TryEvaluateBranch(
            int branchIdx,
            in EinheriObservation obs,
            in PolicySenseCache sense,
            ref ulong newMask,
            ref int activeLeaf,
            ref TacticalIntent intent)
        {
            CompiledPolicyBranch b = _policy.Branches[branchIdx];
            ref BranchState st = ref _branchStates[branchIdx];

            if (!st.IsActive && st.CooldownRemainingSec > 0f)
            {
                return false;
            }

            ulong pinnedHandle = _policy.PinnedHandles[branchIdx];
            PolicyContactSlot pinnedSlot = pinnedHandle != 0UL
                ? PolicySenseCache.ResolvePinned(in obs, pinnedHandle)
                : PolicyContactSlot.Missing;

            bool eligible;
            if (st.IsActive && st.DwellRemainingSec > 0f)
            {
                eligible = true;
            }
            else
            {
                var ctx = new PolicyEvalContext(
                    in obs,
                    in sense,
                    in pinnedSlot,
                    new ReadOnlySpan<float>(_varValues),
                    _activeBranchMask,
                    _windowElapsedSec,
                    _windowRemainingSec);

                bool whenOk = !b.HasWhen || PolicyExpressionVm.EvaluateBool(in b.WhenExpr, in ctx);
                bool hystOk = !b.HasHysteresis || EvaluateHysteresis(in b.Hysteresis, in ctx, st.HysteresisLatched);
                eligible = whenOk && hystOk;
            }

            if (!eligible)
            {
                if (st.IsActive)
                {
                    HaltSubtree(branchIdx);
                }
                return false;
            }

            if (b.IsLeaf)
            {
                if (!TryBuildIntent(in b.Action, in obs, in sense, in pinnedSlot, out TacticalIntent candidate))
                {
                    if (st.IsActive)
                    {
                        HaltSingleBranch(branchIdx);
                    }
                    return false;
                }

                if (!st.IsActive)
                {
                    st.IsActive = true;
                    st.Activations++;
                    st.WindowActivations++;
                    st.DwellRemainingSec = b.MinDwellSec;
                }
                st.HysteresisLatched = b.HasHysteresis;
                newMask |= 1UL << branchIdx;
                activeLeaf = branchIdx;
                intent = candidate;
                return true;
            }

            // Parent branch: evaluate child branches in priority order.
            if (!TryEvaluateBranchList(
                    b.ChildIndices,
                    in obs,
                    in sense,
                    ref newMask,
                    ref activeLeaf,
                    ref intent))
            {
                if (st.IsActive)
                {
                    HaltSubtree(branchIdx);
                }
                return false;
            }

            if (!st.IsActive)
            {
                st.IsActive = true;
                st.Activations++;
                st.WindowActivations++;
                st.DwellRemainingSec = b.MinDwellSec;
            }
            st.HysteresisLatched = b.HasHysteresis;
            newMask |= 1UL << branchIdx;
            return true;
        }

        private void HaltSingleBranch(int branchIdx)
        {
            ref BranchState st = ref _branchStates[branchIdx];
            if (st.IsActive)
            {
                st.IsActive = false;
                st.HysteresisLatched = false;
                st.DwellRemainingSec = 0f;
                st.CooldownRemainingSec = _policy.Branches[branchIdx].CooldownSec;
            }
        }

        private void HaltSubtree(int branchIdx)
        {
            HaltSingleBranch(branchIdx);
            int[] children = _policy.Branches[branchIdx].ChildIndices;
            for (int i = 0; i < children.Length; i++)
            {
                HaltSubtree(children[i]);
            }
        }

        private static bool EvaluateHysteresis(
            in CompiledHysteresis hyst,
            in PolicyEvalContext ctx,
            bool wasLatched)
        {
            float v = PolicyExpressionVm.Evaluate(in hyst.Expr, in ctx);
            if (!float.IsFinite(v))
            {
                return false;
            }

            if (hyst.IsRising)
            {
                return wasLatched ? (v > hyst.Exit) : (v >= hyst.Enter);
            }

            return wasLatched ? (v < hyst.Exit) : (v <= hyst.Enter);
        }

        private bool TryBuildIntent(
            in CompiledPolicyAction action,
            in EinheriObservation obs,
            in PolicySenseCache sense,
            in PolicyContactSlot pinnedSlot,
            out TacticalIntent intent)
        {
            PolicyContactSlot slot = ResolveTargetSlot(action.Target, in obs, in sense, in pinnedSlot);

            switch (action.Kind)
            {
                case TacticalIntentKind.Hold:
                {
                    Vector3 lookAt = action.HasPosition
                        ? action.Position
                        : (slot.Exists ? slot.Position : obs.Self.Position + obs.Self.Forward * 20f);
                    intent = TacticalIntent.Hold(lookAt, action.FirePolicy, action.ReasonCode);
                    return true;
                }

                case TacticalIntentKind.RawOverride:
                {
                    intent = TacticalIntent.RawOverride(in action.RawInput, action.ReasonCode);
                    return true;
                }

                case TacticalIntentKind.MoveTo:
                {
                    Vector3 dest;
                    ulong handle = 0UL;
                    if (action.HasPosition)
                    {
                        dest = action.Position;
                        handle = slot.Exists ? slot.HandleId : 0UL;
                    }
                    else if (slot.Exists)
                    {
                        dest = slot.Position;
                        handle = slot.HandleId;
                    }
                    else if (obs.Zone.HasActiveZone)
                    {
                        dest = BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs);
                    }
                    else
                    {
                        dest = obs.Self.Position;
                    }

                    intent = TacticalIntent.MoveTo(
                        dest,
                        action.SpeedScale,
                        action.FirePolicy,
                        handle,
                        action.ReasonCode);
                    return true;
                }

                case TacticalIntentKind.RetreatAndRepair:
                {
                    Vector3 safePos;
                    ulong handle = 0UL;
                    if (slot.Exists)
                    {
                        safePos = slot.Position;
                        handle = slot.HandleId;
                    }
                    else if (action.HasPosition)
                    {
                        safePos = action.Position;
                    }
                    else if (obs.Zone.HasActiveZone && obs.Zone.SignedDistanceToEdge < 35f)
                    {
                        safePos = BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs);
                    }
                    else if (sense.NearestHostile.Exists)
                    {
                        Vector3 away = obs.Self.Position - sense.NearestHostile.Position;
                        if (!obs.Self.Is3D)
                        {
                            away.Y = 0f;
                        }
                        Vector3 dir = BuiltinBrainHelpers.TryNormalize(away, out Vector3 awayDir)
                            ? awayDir
                            : new Vector3(1f, 0f, 0f);
                        float step = MathF.Max(45f, obs.Self.MaxSpeed * 3.0f);
                        safePos = obs.Self.Position + dir * step;
                        if (obs.Zone.HasActiveZone && obs.Zone.SafeRadius > 10f)
                        {
                            Vector3 offset = safePos - obs.Zone.SafeCenter;
                            if (!obs.Self.Is3D)
                            {
                                offset.Y = 0f;
                            }
                            float maxR = MathF.Max(5f, obs.Zone.SafeRadius - 12f);
                            float len = offset.Length();
                            if (len > maxR)
                            {
                                safePos = obs.Zone.SafeCenter + offset * (maxR / len);
                                if (!obs.Self.Is3D)
                                {
                                    safePos.Y = obs.Self.Position.Y;
                                }
                            }
                        }
                    }
                    else if (obs.Zone.HasActiveZone)
                    {
                        safePos = BuiltinBrainHelpers.ComputeZoneEscapeGoal(in obs);
                    }
                    else
                    {
                        safePos = obs.Self.Position;
                    }

                    intent = TacticalIntent.RetreatAndRepair(
                        safePos,
                        handle,
                        action.SpeedScale,
                        action.FirePolicy,
                        action.ReasonCode);
                    return true;
                }

                case TacticalIntentKind.LootNearest:
                {
                    if (action.Target.Slot == PolicyTargetSlot.None)
                    {
                        PolicyContactSlot autoLoot = (action.LootFilter != EinheriLootFilter.Any &&
                                                      action.LootFilter != EinheriLootFilter.None)
                            ? FindNearestFilteredLoot(in obs, action.LootFilter)
                            : sense.NearestLoot;

                        if (!autoLoot.Exists && !action.HasPosition)
                        {
                            intent = default;
                            return false;
                        }

                        intent = TacticalIntent.LootNearest(
                            action.LootFilter,
                            preferredHandle: 0UL,
                            fallbackPosition: action.HasPosition ? action.Position : autoLoot.Position,
                            speedScale: action.SpeedScale,
                            firePolicy: action.FirePolicy,
                            reasonCode: action.ReasonCode);
                        return true;
                    }

                    if (action.Target.Slot == PolicyTargetSlot.NearestLoot &&
                        action.LootFilter != EinheriLootFilter.Any &&
                        action.LootFilter != EinheriLootFilter.None)
                    {
                        slot = FindNearestFilteredLoot(in obs, action.LootFilter);
                    }

                    if (!slot.Exists)
                    {
                        if (!action.HasPosition)
                        {
                            intent = default;
                            return false;
                        }
                        intent = TacticalIntent.LootNearest(
                            action.LootFilter,
                            preferredHandle: 0UL,
                            fallbackPosition: action.Position,
                            speedScale: action.SpeedScale,
                            firePolicy: action.FirePolicy,
                            reasonCode: action.ReasonCode);
                        return true;
                    }

                    intent = TacticalIntent.LootNearest(
                        action.LootFilter,
                        preferredHandle: slot.HandleId,
                        fallbackPosition: action.HasPosition ? action.Position : slot.Position,
                        speedScale: action.SpeedScale,
                        firePolicy: action.FirePolicy,
                        reasonCode: action.ReasonCode);
                    return true;
                }

                case TacticalIntentKind.EngageTarget:
                case TacticalIntentKind.AttackStructure:
                case TacticalIntentKind.OrbitOrFlank:
                {
                    if (!slot.Exists || slot.HandleId == 0UL)
                    {
                        intent = default;
                        return false;
                    }

                    float side = action.SideSign != 0f
                        ? (action.SideSign > 0f ? 1f : -1f)
                        : _sideSign;
                    float preferred = BuiltinBrainHelpers.ResolvePreferredRange(in obs.Self);
                    float desiredRange = action.DesiredRange > 0f
                        ? action.DesiredRange
                        : (action.RangeRatio > 0f ? action.RangeRatio * preferred : preferred);
                    float maxRange = MathF.Max(desiredRange, obs.Self.MaxWeaponRange);

                    Vector3 aimPoint = slot.AimPosition;
                    Vector3 shooterVel = obs.Self.ProjectilesInheritVelocity ? obs.Self.Velocity : Vector3.Zero;
                    if (EinherjarSpatialTactics.TryComputeIntercept(
                            obs.Self.Position,
                            shooterVel,
                            slot.AimPosition,
                            slot.Velocity,
                            obs.Self.ProjectileSpeed,
                            out Vector3 solvedAim,
                            out _))
                    {
                        aimPoint = solvedAim;
                    }

                    Vector3 moveGoal;
                    if (action.Kind == TacticalIntentKind.OrbitOrFlank && action.HasPosition)
                    {
                        moveGoal = action.Position;
                    }
                    else if (action.Kind != TacticalIntentKind.OrbitOrFlank && action.HasSecondaryPosition)
                    {
                        moveGoal = action.SecondaryPosition;
                    }
                    else
                    {
                        Vector3 targetForward = BuiltinBrainHelpers.TryNormalize(slot.Velocity, out Vector3 slotFwd)
                            ? slotFwd
                            : default;
                        var query = new EinheriTacticalQuery(
                            obs.Self.Position,
                            slot.Position,
                            targetForward,
                            desiredRange: desiredRange,
                            minRange: desiredRange * 0.55f,
                            maxRange: maxRange,
                            preferredSideSign: side,
                            is3D: obs.Self.Is3D,
                            requireLineOfSight: false);

                        if (EinherjarSpatialTactics.TrySelectBestTacticalPosition(in obs, in query, out EinheriTacticalCandidate best))
                        {
                            moveGoal = best.Position;
                        }
                        else if (obs.Zone.HasActiveZone)
                        {
                            moveGoal = EinherjarSpatialTactics.ClampGoalToZone(obs.Self.Position, slot.Position, in obs.Zone, obs.Self.Is3D);
                        }
                        else
                        {
                            moveGoal = slot.Position;
                        }
                    }

                    if (action.Kind == TacticalIntentKind.AttackStructure)
                    {
                        intent = TacticalIntent.AttackStructure(
                            slot.HandleId,
                            aimPoint,
                            moveGoal,
                            desiredRange,
                            action.FirePolicy,
                            action.SpeedScale,
                            action.ReasonCode);
                    }
                    else if (action.Kind == TacticalIntentKind.OrbitOrFlank)
                    {
                        intent = TacticalIntent.OrbitOrFlank(
                            slot.HandleId,
                            moveGoal,
                            aimPoint,
                            desiredRange,
                            action.FirePolicy,
                            action.SpeedScale,
                            action.ReasonCode);
                    }
                    else
                    {
                        intent = TacticalIntent.EngageTarget(
                            slot.HandleId,
                            aimPoint,
                            moveGoal,
                            desiredRange,
                            action.FirePolicy,
                            action.SpeedScale,
                            action.ReasonCode);
                    }
                    return true;
                }

                case TacticalIntentKind.InteractObjective:
                {
                    if (!slot.Exists || slot.HandleId == 0UL)
                    {
                        intent = default;
                        return false;
                    }

                    AffordanceHandle affordance = action.Affordance;
                    float desiredRange = action.DesiredRange;
                    if (obs.Ontology != null &&
                        slot.SmartObject.HasArchetype &&
                        slot.SmartObject.OntologyId == obs.Ontology.OntologyId)
                    {
                        if (!affordance.IsValid)
                        {
                            obs.Ontology.TryGetFirstExecutableAffordance(
                                slot.SmartObject,
                                obs.Self.Capabilities,
                                obs.Self.ActorTags,
                                out affordance);
                        }
                        if (desiredRange <= 0f)
                        {
                            desiredRange = obs.Ontology.GetInteractionRange(slot.SmartObject);
                        }
                    }

                    Vector3 goalPos = action.HasPosition ? action.Position : slot.Position;
                    intent = TacticalIntent.InteractObjective(
                        slot.HandleId,
                        goalPos,
                        action.SpeedScale,
                        action.FirePolicy,
                        affordance,
                        action.ReasonCode,
                        desiredRange);
                    return true;
                }

                default:
                    intent = default;
                    return false;
            }
        }

        private static PolicyContactSlot ResolveTargetSlot(
            PolicyTargetBinding binding,
            in EinheriObservation obs,
            in PolicySenseCache sense,
            in PolicyContactSlot pinnedSlot)
        {
            switch (binding.Slot)
            {
                case PolicyTargetSlot.BestHostile: return sense.BestHostile;
                case PolicyTargetSlot.NearestHostile: return sense.NearestHostile;
                case PolicyTargetSlot.NearestStructure: return sense.NearestStructure;
                case PolicyTargetSlot.NearestLoot: return sense.NearestLoot;
                case PolicyTargetSlot.NearestRepair: return sense.NearestRepair;
                case PolicyTargetSlot.NearestObjective: return sense.NearestObjective;
                case PolicyTargetSlot.NearestOrdnance: return sense.NearestOrdnance;
                case PolicyTargetSlot.NearestAlly: return sense.NearestAlly;
                case PolicyTargetSlot.PinnedTarget: return pinnedSlot;
                case PolicyTargetSlot.ExplicitHandle:
                    return PolicySenseCache.ResolvePinned(in obs, binding.ExplicitHandle);
                default:
                    return PolicyContactSlot.Missing;
            }
        }

        private PolicyContactSlot FindNearestFilteredLoot(in EinheriObservation obs, EinheriLootFilter filter)
        {
            ReadOnlySpan<EinheriContact> contacts = obs.Contacts;
            Vector3 selfPos = obs.Self.Position;
            IEinheriMotionModel? motion = obs.Motion;
            bool found = false;
            EinheriContact best = default;
            float bestDist = float.PositiveInfinity;

            for (int i = 0; i < contacts.Length; i++)
            {
                ref readonly EinheriContact c = ref contacts[i];
                if (c.IsDisabled ||
                    c.Kind != EinheriContactKind.LootDrop ||
                    (c.LootCategory & filter) == 0 ||
                    _blocked.IsSuppressed(c.HandleId) ||
                    c.IsClaimedByOther(obs.Tick.ActorId))
                {
                    continue;
                }
                if (motion != null && !motion.EstimateReach(selfPos, c.Position).IsReachable)
                {
                    continue;
                }

                float dist = Vector3.Distance(selfPos, c.Position);
                if (!float.IsFinite(dist))
                {
                    continue;
                }
                bool cPositive = c.ValueScore > 0f;
                bool curPositive = found && best.ValueScore > 0f;
                if (!found || (cPositive && !curPositive) || (cPositive == curPositive && dist < bestDist))
                {
                    found = true;
                    best = c;
                    bestDist = dist;
                }
            }

            return found
                ? PolicyContactSlot.FromContact(in obs.Self, in best, bestDist)
                : PolicyContactSlot.Missing;
        }
    }
}
