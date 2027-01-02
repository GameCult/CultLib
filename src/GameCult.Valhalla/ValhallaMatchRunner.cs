using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Terminal reason a scheduled match fixture stopped running.
    /// </summary>
    public enum MatchEndReason
    {
        /// <summary>The host reached <see cref="IVerseHost{TBrain}.IsCompleted"/> normally.</summary>
        Completed = 0,

        /// <summary>The simulation reached <see cref="VerseConfig.MaxTicks"/> before completing.</summary>
        Timeout = 1,

        /// <summary>An unhandled exception escaped from a brain decision or host step.</summary>
        Faulted = 2,

        /// <summary>Match aborted because <see cref="CpuBudgetPolicy.AbortMatch"/> tripped or all sides were forfeited.</summary>
        Disqualified = 3
    }

    /// <summary>
    /// Per-side CPU timing and decision profiler passed into <see cref="IVerseHost{TBrain}.Step"/>.
    /// </summary>
    public sealed class SlotDecisionMeter
    {
        private readonly long[] _stopwatchTicks;
        private readonly long[] _calls;
        private readonly long[] _postWarmupStopwatchTicks;
        private readonly long[] _postWarmupCalls;
        private readonly double[] _maxDecisionMs;
        private readonly int[] _consecutiveViolations;
        private readonly bool[] _disqualified;
        private readonly double _cpuBudgetMs;
        private readonly CpuBudgetPolicy _cpuPolicy;
        private readonly int _warmupCalls;
        private readonly int _consecutiveViolationsToForfeit;

        private int _activeSide = -1;
        private int _faultedSide = -1;
        private long _activeStartTicks;

        /// <summary>
        /// Initializes a <see cref="SlotDecisionMeter"/>.
        /// </summary>
        public SlotDecisionMeter(
            int sideCount,
            double cpuBudgetMs,
            CpuBudgetPolicy cpuPolicy,
            int warmupCalls = 0,
            int consecutiveViolationsToForfeit = 1)
        {
            if (sideCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(sideCount), "SideCount must be >= 1.");
            }
            if (!double.IsFinite(cpuBudgetMs) || cpuBudgetMs < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(cpuBudgetMs), "CpuBudgetMs must be finite and >= 0.");
            }
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), cpuPolicy))
            {
                throw new ArgumentOutOfRangeException(nameof(cpuPolicy), "Invalid CpuBudgetPolicy.");
            }
            if (warmupCalls < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(warmupCalls), "WarmupCalls must be >= 0.");
            }
            if (consecutiveViolationsToForfeit < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(consecutiveViolationsToForfeit), "ConsecutiveViolationsToForfeit must be >= 1.");
            }
            _stopwatchTicks = new long[sideCount];
            _calls = new long[sideCount];
            _postWarmupStopwatchTicks = new long[sideCount];
            _postWarmupCalls = new long[sideCount];
            _maxDecisionMs = new double[sideCount];
            _consecutiveViolations = new int[sideCount];
            _disqualified = new bool[sideCount];
            _cpuBudgetMs = cpuBudgetMs;
            _cpuPolicy = cpuPolicy;
            _warmupCalls = warmupCalls;
            _consecutiveViolationsToForfeit = consecutiveViolationsToForfeit;
        }

        /// <summary>Number of initial decision calls per side excluded from CPU budget enforcement.</summary>
        public int WarmupCalls => _warmupCalls;

        /// <summary>Number of consecutive over-budget decisions required to trigger disqualification.</summary>
        public int ConsecutiveViolationsToForfeit => _consecutiveViolationsToForfeit;

        /// <summary>Currently active side inside an open <see cref="BeginDecision"/> block, or -1.</summary>
        public int ActiveSideId => _activeSide;

        /// <summary>Side that raised an exception during a metered decision, or the active side if still open.</summary>
        public int FaultedSideId => _faultedSide >= 0 ? _faultedSide : _activeSide;

        /// <summary>True when at least one side exceeded the non-advisory CPU budget.</summary>
        public bool HasAnyDisqualification
        {
            get
            {
                for (int i = 0; i < _disqualified.Length; i++)
                {
                    if (_disqualified[i]) return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Returns true if <paramref name="sideId"/> has been disqualified for exceeding CPU budget.
        /// </summary>
        public bool IsDisqualified(int sideId)
        {
            ValidateSide(sideId);
            return _disqualified[sideId];
        }

        /// <summary>
        /// Begins timing a brain decision for <paramref name="sideId"/>.
        /// </summary>
        public void BeginDecision(int sideId)
        {
            ValidateSide(sideId);
            if (_activeSide >= 0)
            {
                throw new InvalidOperationException($"Nested BeginDecision({sideId}) while side {_activeSide} is active.");
            }
            _faultedSide = -1;
            _activeSide = sideId;
            _activeStartTicks = Stopwatch.GetTimestamp();
        }

        /// <summary>
        /// Completes timing for the active decision on <paramref name="sideId"/>.
        /// </summary>
        public void EndDecision(int sideId)
        {
            long endTicks = Stopwatch.GetTimestamp();
            ValidateSide(sideId);
            if (_activeSide != sideId)
            {
                throw new InvalidOperationException($"EndDecision({sideId}) does not match active side {_activeSide}.");
            }
            _activeSide = -1;
            _faultedSide = -1;

            long elapsed = Math.Max(0L, endTicks - _activeStartTicks);
            _stopwatchTicks[sideId] += elapsed;
            _calls[sideId]++;

            double elapsedMs = (elapsed * 1000.0) / Stopwatch.Frequency;
            if (elapsedMs > _maxDecisionMs[sideId])
            {
                _maxDecisionMs[sideId] = elapsedMs;
            }

            if (_calls[sideId] > _warmupCalls)
            {
                _postWarmupStopwatchTicks[sideId] += elapsed;
                _postWarmupCalls[sideId]++;
                if (_cpuPolicy != CpuBudgetPolicy.Advisory && _cpuBudgetMs > 0.0)
                {
                    if (elapsedMs > _cpuBudgetMs)
                    {
                        _consecutiveViolations[sideId]++;
                        if (_consecutiveViolations[sideId] >= _consecutiveViolationsToForfeit)
                        {
                            _disqualified[sideId] = true;
                        }
                    }
                    else
                    {
                        _consecutiveViolations[sideId] = 0;
                    }
                }
            }
        }

        /// <summary>
        /// Marks <paramref name="sideId"/> as having faulted during a decision and clears the active side.
        /// </summary>
        public void RecordFault(int sideId)
        {
            ValidateSide(sideId);
            _faultedSide = sideId;
            if (_activeSide == sideId)
            {
                _activeSide = -1;
            }
        }

        internal void ResetStepFault()
        {
            _faultedSide = -1;
        }

        /// <summary>
        /// Invokes <paramref name="decide"/> for <paramref name="sideId"/> under <see cref="Stopwatch"/> measurement.
        /// </summary>
        public TResult Measure<TResult>(int sideId, Func<TResult> decide)
        {
            if (decide == null)
            {
                throw new ArgumentNullException(nameof(decide));
            }
            BeginDecision(sideId);
            try
            {
                TResult result = decide();
                EndDecision(sideId);
                return result;
            }
            catch
            {
                _faultedSide = sideId;
                _activeSide = -1;
                throw;
            }
        }

        /// <summary>Cumulative <see cref="Stopwatch"/> ticks recorded for <paramref name="sideId"/>.</summary>
        public long GetTicks(int sideId)
        {
            ValidateSide(sideId);
            return _stopwatchTicks[sideId];
        }

        /// <summary>Total metered decision calls recorded for <paramref name="sideId"/>.</summary>
        public long GetCalls(int sideId)
        {
            ValidateSide(sideId);
            return _calls[sideId];
        }

        /// <summary>Cumulative <see cref="Stopwatch"/> ticks recorded after warmup calls for <paramref name="sideId"/>.</summary>
        public long GetPostWarmupTicks(int sideId)
        {
            ValidateSide(sideId);
            return _postWarmupStopwatchTicks[sideId];
        }

        /// <summary>Total metered decision calls recorded after warmup calls for <paramref name="sideId"/>.</summary>
        public long GetPostWarmupCalls(int sideId)
        {
            ValidateSide(sideId);
            return _postWarmupCalls[sideId];
        }

        /// <summary>Maximum single-decision duration in milliseconds for <paramref name="sideId"/>.</summary>
        public double GetMaxMs(int sideId)
        {
            ValidateSide(sideId);
            return _maxDecisionMs[sideId];
        }

        /// <summary>Current consecutive over-budget violation streak for <paramref name="sideId"/>.</summary>
        public int GetConsecutiveViolations(int sideId)
        {
            ValidateSide(sideId);
            return _consecutiveViolations[sideId];
        }

        private void ValidateSide(int sideId)
        {
            if ((uint)sideId >= (uint)_stopwatchTicks.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(sideId));
            }
        }
    }

    /// <summary>
    /// Per-side outcome, CPU telemetry, and generic metrics emitted by <see cref="ValhallaMatchRunner"/>.
    /// </summary>
    public sealed class SideMatchResult
    {
        /// <summary>0-based side identifier.</summary>
        public int SideId { get; }

        /// <summary>Role identifier assigned to this side.</summary>
        public string RoleId { get; }

        /// <summary>Number of units controlled by this side.</summary>
        public int UnitCount { get; }

        /// <summary>Bot identifier assigned to this side.</summary>
        public string BotId { get; }

        /// <summary>1-based finish rank (lower is better; forfeited sides placed at maxNonForfeitedRank + 1).</summary>
        public int Rank { get; }

        /// <summary>True when this side was disqualified/forfeited for exceeding CPU budget.</summary>
        public bool Disqualified { get; }

        /// <summary>True when this side caused an unhandled exception.</summary>
        public bool Faulted { get; }

        /// <summary>Exception message if <see cref="Faulted"/> is true.</summary>
        public string? FaultMessage { get; }

        /// <summary>Cumulative <see cref="Stopwatch"/> ticks spent inside brain decisions for this side.</summary>
        public long DecisionStopwatchTicks { get; }

        /// <summary>Total number of metered brain decision calls for this side.</summary>
        public long DecisionCalls { get; }

        /// <summary>Maximum single-decision wall time in milliseconds observed for this side.</summary>
        public double MaxDecisionMs { get; }

        /// <summary>Generic host-reported numeric metrics for this side.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>Cumulative <see cref="Stopwatch"/> ticks spent inside post-warmup brain decisions for this side.</summary>
        public long PostWarmupDecisionStopwatchTicks { get; }

        /// <summary>Total number of post-warmup metered brain decision calls for this side.</summary>
        public long PostWarmupDecisionCalls { get; }

        /// <summary>
        /// Initializes a <see cref="SideMatchResult"/>.
        /// </summary>
        public SideMatchResult(
            int sideId,
            string roleId,
            int unitCount,
            string botId,
            int rank,
            bool disqualified,
            bool faulted,
            string? faultMessage,
            long decisionStopwatchTicks,
            long decisionCalls,
            double maxDecisionMs,
            IReadOnlyDictionary<string, double> metrics,
            long postWarmupDecisionStopwatchTicks = -1L,
            long postWarmupDecisionCalls = -1L)
        {
            if (decisionStopwatchTicks < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(decisionStopwatchTicks), "DecisionStopwatchTicks cannot be negative.");
            }
            if (decisionCalls < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(decisionCalls), "DecisionCalls cannot be negative.");
            }
            if (!double.IsFinite(maxDecisionMs) || maxDecisionMs < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDecisionMs), "MaxDecisionMs must be finite and non-negative.");
            }

            long effectivePostTicks = postWarmupDecisionStopwatchTicks < 0L ? decisionStopwatchTicks : postWarmupDecisionStopwatchTicks;
            long effectivePostCalls = postWarmupDecisionCalls < 0L ? decisionCalls : postWarmupDecisionCalls;
            if (effectivePostTicks > decisionStopwatchTicks)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(postWarmupDecisionStopwatchTicks),
                    "PostWarmupDecisionStopwatchTicks cannot exceed DecisionStopwatchTicks.");
            }
            if (effectivePostCalls > decisionCalls)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(postWarmupDecisionCalls),
                    "PostWarmupDecisionCalls cannot exceed DecisionCalls.");
            }

            SideId = sideId;
            RoleId = roleId ?? string.Empty;
            UnitCount = unitCount;
            BotId = botId ?? string.Empty;
            Rank = rank;
            Disqualified = disqualified;
            Faulted = faulted;
            FaultMessage = faultMessage;
            DecisionStopwatchTicks = decisionStopwatchTicks;
            DecisionCalls = decisionCalls;
            MaxDecisionMs = maxDecisionMs;
            Metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            PostWarmupDecisionStopwatchTicks = effectivePostTicks;
            PostWarmupDecisionCalls = effectivePostCalls;
        }
    }

    /// <summary>
    /// Complete result of executing one <see cref="MatchFixture"/> on an <see cref="IVerseHost{TBrain}"/>.
    /// </summary>
    public sealed class MatchFixtureResult
    {
        /// <summary>Scheduled fixture that was executed.</summary>
        public MatchFixture Fixture { get; }

        /// <summary>Reason the match loop terminated.</summary>
        public MatchEndReason EndReason { get; }

        /// <summary>Final simulated time in seconds.</summary>
        public double SimTime { get; }

        /// <summary>Total fixed simulation ticks executed.</summary>
        public long TickCount { get; }

        /// <summary>Final 64-bit state digest reported by the host.</summary>
        public ulong FinalDigest { get; }

        /// <summary>Exception message when <see cref="EndReason"/> is <see cref="MatchEndReason.Faulted"/>.</summary>
        public string? FaultMessage { get; }

        /// <summary>Per-side match results ordered by side ID.</summary>
        public IReadOnlyList<SideMatchResult> SideResults { get; }

        /// <summary>Optional deterministic replay envelope (VHLR v3 (v2 read-compatible)) when replay capture was enabled.</summary>
        public ValhallaReplayEnvelope? Replay { get; }

        /// <summary>True when at least one side was disqualified/forfeited for CPU budget.</summary>
        public bool HasCpuForfeit { get; }

        /// <summary>
        /// Initializes a <see cref="MatchFixtureResult"/>.
        /// </summary>
        public MatchFixtureResult(
            MatchFixture fixture,
            MatchEndReason endReason,
            double simTime,
            long tickCount,
            ulong finalDigest,
            string? faultMessage,
            IReadOnlyList<SideMatchResult> sideResults,
            ValhallaReplayEnvelope? replay)
        {
            Fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
            EndReason = endReason;
            SimTime = simTime;
            TickCount = tickCount;
            FinalDigest = finalDigest;
            FaultMessage = faultMessage;
            SideResults = sideResults ?? throw new ArgumentNullException(nameof(sideResults));
            Replay = replay;
            bool anyDq = false;
            for (int i = 0; i < sideResults.Count; i++)
            {
                if (sideResults[i].Disqualified)
                {
                    anyDq = true;
                    break;
                }
            }
            HasCpuForfeit = anyDq;
        }
    }

    /// <summary>
    /// Fixed-tick deterministic match runner over <see cref="IVerseHost{TBrain}"/>.
    /// </summary>
    public static class ValhallaMatchRunner
    {
        private static readonly IReadOnlyDictionary<string, double> EmptyMetrics =
            new Dictionary<string, double>(0, StringComparer.Ordinal);

        /// <summary>
        /// Executes <paramref name="fixture"/> on <paramref name="host"/> with <paramref name="sideBrains"/>
        /// using integer tick limit <see cref="VerseConfig.MaxTicks"/>.
        /// </summary>
        public static MatchFixtureResult Run<TBrain>(
            IVerseHost<TBrain> host,
            MatchFixture fixture,
            IReadOnlyList<TBrain> sideBrains,
            bool captureReplay = false,
            IReadOnlyList<string>? submissionHashes = null,
            CancellationToken cancellationToken = default)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (fixture == null) throw new ArgumentNullException(nameof(fixture));
            if (sideBrains == null) throw new ArgumentNullException(nameof(sideBrains));

            cancellationToken.ThrowIfCancellationRequested();

            VerseConfig config = host.Config ?? throw new InvalidOperationException("Host Config cannot be null.");
            int sideCount = config.Roster.SideCount;
            if (sideBrains.Count != sideCount)
            {
                throw new ArgumentException($"Expected {sideCount} side brains, got {sideBrains.Count}.", nameof(sideBrains));
            }
            if (fixture.SideBotIds.Length != sideCount || fixture.Sides.Length != sideCount)
            {
                throw new ArgumentException($"Fixture sides ({fixture.Sides.Length}) do not match VerseConfig.Roster.SideCount ({sideCount}).", nameof(fixture));
            }
            for (int s = 0; s < sideCount; s++)
            {
                if (!fixture.Sides[s].Equals(config.Roster.Sides[s]))
                {
                    throw new ArgumentException(
                        $"Fixture Sides[{s}] ({fixture.Sides[s].RoleId}x{fixture.Sides[s].UnitCount}) does not match VerseConfig.Roster.Sides[{s}] ({config.Roster.Sides[s].RoleId}x{config.Roster.Sides[s].UnitCount}).",
                        nameof(fixture));
                }
            }

            var meter = new SlotDecisionMeter(
                sideCount,
                config.CpuBudgetMs,
                config.CpuPolicy,
                config.CpuWarmupCalls,
                config.CpuConsecutiveViolationsToForfeit);
            var notifiedForfeit = new bool[sideCount];
            List<ReplayCommandFrame>? commandFrames = captureReplay ? new List<ReplayCommandFrame>() : null;
            List<ReplayDigestFrame>? digestFrames = captureReplay ? new List<ReplayDigestFrame>() : null;
            List<ReplaySystemEvent>? systemEvents = captureReplay ? new List<ReplaySystemEvent>() : null;

            double fixedDt = config.FixedDt;
            long maxTicks = config.MaxTicks;

            MatchEndReason endReason = MatchEndReason.Completed;
            string? faultMessage = null;
            int faultedSide = -1;
            bool initialized = false;

            try
            {
                host.InitializeForFixture(fixture, sideBrains);
                initialized = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                endReason = MatchEndReason.Faulted;
                faultMessage = ex.Message;
            }

            while (initialized)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool isCompleted;
                long tickBeforeStep;
                try
                {
                    isCompleted = host.IsCompleted;
                    if (isCompleted)
                    {
                        break;
                    }

                    tickBeforeStep = host.TickCount;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    endReason = MatchEndReason.Faulted;
                    faultMessage = ex.Message;
                    break;
                }

                if (tickBeforeStep >= maxTicks)
                {
                    endReason = MatchEndReason.Timeout;
                    break;
                }

                meter.ResetStepFault();
                try
                {
                    host.Step(fixedDt, meter);
                    meter.ResetStepFault();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    endReason = MatchEndReason.Faulted;
                    faultedSide = meter.FaultedSideId;
                    faultMessage = ex.Message;
                    break;
                }

                try
                {
                    long tick = host.TickCount;
                    if (tick < tickBeforeStep || (!host.IsCompleted && tick == tickBeforeStep))
                    {
                        endReason = MatchEndReason.Faulted;
                        faultMessage = $"Host stalled: TickCount did not advance across Step() (before={tickBeforeStep}, after={tick}).";
                        break;
                    }

                    IReadOnlyList<RecordedSideCommand>? drainedCmds = host.DrainRecordedCommands();

                    bool cpuBreak = false;
                    if (config.CpuPolicy != CpuBudgetPolicy.Advisory && meter.HasAnyDisqualification)
                    {
                        if (config.CpuPolicy == CpuBudgetPolicy.AbortMatch)
                        {
                            endReason = MatchEndReason.Disqualified;
                            cpuBreak = true;
                        }
                        else if (config.CpuPolicy == CpuBudgetPolicy.ForfeitSide)
                        {
                            bool allForfeited = true;
                            for (int s = 0; s < sideCount; s++)
                            {
                                if (meter.IsDisqualified(s))
                                {
                                    if (!notifiedForfeit[s])
                                    {
                                        notifiedForfeit[s] = true;
                                        host.OnSideForfeited(s);
                                    }
                                }
                                else
                                {
                                    allForfeited = false;
                                }
                            }

                            if (allForfeited)
                            {
                                endReason = MatchEndReason.Disqualified;
                                cpuBreak = true;
                            }
                        }
                    }

                    IReadOnlyList<RecordedSystemEvent>? drainedEvents = host.DrainSystemEvents();

                    if (captureReplay)
                    {
                        if (drainedCmds != null)
                        {
                            for (int i = 0; i < drainedCmds.Count; i++)
                            {
                                RecordedSideCommand cmd = drainedCmds[i];
                                commandFrames!.Add(new ReplayCommandFrame(tick, cmd.SideId, cmd.Payload));
                            }
                        }

                        if (drainedEvents != null)
                        {
                            for (int i = 0; i < drainedEvents.Count; i++)
                            {
                                RecordedSystemEvent ev = drainedEvents[i];
                                systemEvents!.Add(new ReplaySystemEvent(ev.Tick, ev.EventKind, ev.UnsafePayload));
                            }
                        }

                        ulong tickDigest = host.ComputeStateDigest();
                        digestFrames!.Add(new ReplayDigestFrame(tick, tickDigest));
                    }

                    if (cpuBreak)
                    {
                        break;
                    }

                    if (host.IsCompleted)
                    {
                        endReason = MatchEndReason.Completed;
                        break;
                    }

                    if (host.TickCount >= maxTicks)
                    {
                        endReason = MatchEndReason.Timeout;
                        break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    endReason = MatchEndReason.Faulted;
                    faultMessage = ex.Message;
                    break;
                }
            }

            ulong finalDigest = 0UL;
            if (digestFrames != null && digestFrames.Count > 0)
            {
                finalDigest = digestFrames[digestFrames.Count - 1].Digest;
            }
            else if (initialized)
            {
                try
                {
                    finalDigest = host.ComputeStateDigest();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (endReason != MatchEndReason.Faulted)
                    {
                        endReason = MatchEndReason.Faulted;
                        faultMessage = ex.Message;
                    }
                }
            }

            IReadOnlyList<int>? placements = null;
            if (initialized)
            {
                try
                {
                    IReadOnlyList<int> rawPlacements = host.GetPlacements();
                    if (rawPlacements == null || rawPlacements.Count != sideCount)
                    {
                        throw new InvalidOperationException($"Host GetPlacements() must return {sideCount} entries.");
                    }
                    for (int s = 0; s < sideCount; s++)
                    {
                        if (rawPlacements[s] < 1)
                        {
                            throw new InvalidOperationException($"Host GetPlacements()[{s}] must be >= 1 (got {rawPlacements[s]}).");
                        }
                    }
                    placements = rawPlacements;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (endReason != MatchEndReason.Faulted)
                    {
                        endReason = MatchEndReason.Faulted;
                        faultMessage = ex.Message;
                    }
                }
            }

            int maxNonForfeitedRank = 0;
            bool anyNonForfeited = false;
            for (int s = 0; s < sideCount; s++)
            {
                if (!meter.IsDisqualified(s))
                {
                    anyNonForfeited = true;
                    int r = placements != null ? placements[s] : 1;
                    if (r > maxNonForfeitedRank)
                    {
                        maxNonForfeitedRank = r;
                    }
                }
            }
            int forfeitRank = anyNonForfeited
                ? (maxNonForfeitedRank == int.MaxValue ? int.MaxValue : maxNonForfeitedRank + 1)
                : 1;

            var sideResults = new SideMatchResult[sideCount];
            for (int s = 0; s < sideCount; s++)
            {
                IReadOnlyDictionary<string, double> rawMetrics = EmptyMetrics;
                if (initialized)
                {
                    try
                    {
                        rawMetrics = host.ReadMetrics(s) ?? EmptyMetrics;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (endReason != MatchEndReason.Faulted)
                        {
                            endReason = MatchEndReason.Faulted;
                            faultMessage = ex.Message;
                        }
                    }
                }
                var copiedMetrics = new Dictionary<string, double>(rawMetrics.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, double> kvp in rawMetrics)
                {
                    copiedMetrics[kvp.Key] = kvp.Value;
                }

                bool isDq = meter.IsDisqualified(s);
                bool isFaulted = endReason == MatchEndReason.Faulted && faultedSide == s;
                int baseRank = placements != null ? placements[s] : 1;
                sideResults[s] = new SideMatchResult(
                    sideId: s,
                    roleId: fixture.Sides[s].RoleId,
                    unitCount: fixture.Sides[s].UnitCount,
                    botId: fixture.SideBotIds[s],
                    rank: isDq ? forfeitRank : baseRank,
                    disqualified: isDq,
                    faulted: isFaulted,
                    faultMessage: isFaulted ? faultMessage : null,
                    decisionStopwatchTicks: meter.GetTicks(s),
                    decisionCalls: meter.GetCalls(s),
                    maxDecisionMs: meter.GetMaxMs(s),
                    metrics: copiedMetrics,
                    postWarmupDecisionStopwatchTicks: meter.GetPostWarmupTicks(s),
                    postWarmupDecisionCalls: meter.GetPostWarmupCalls(s));
            }

            long maxRecordedTick = 0L;
            if (commandFrames != null)
            {
                for (int i = 0; i < commandFrames.Count; i++)
                {
                    if (commandFrames[i].Tick > maxRecordedTick) maxRecordedTick = commandFrames[i].Tick;
                }
            }
            if (digestFrames != null)
            {
                for (int i = 0; i < digestFrames.Count; i++)
                {
                    if (digestFrames[i].Tick > maxRecordedTick) maxRecordedTick = digestFrames[i].Tick;
                }
            }
            if (systemEvents != null)
            {
                for (int i = 0; i < systemEvents.Count; i++)
                {
                    if (systemEvents[i].Tick > maxRecordedTick) maxRecordedTick = systemEvents[i].Tick;
                }
            }

            double simTime = 0.0;
            long tickCount = maxRecordedTick;
            if (initialized)
            {
                bool hasValidTickCount = false;
                try
                {
                    long rawTickCount = host.TickCount;
                    if (rawTickCount < maxRecordedTick)
                    {
                        throw new InvalidOperationException($"Host returned TickCount {rawTickCount} < max recorded frame tick {maxRecordedTick}.");
                    }
                    tickCount = rawTickCount;
                    hasValidTickCount = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (endReason != MatchEndReason.Faulted)
                    {
                        endReason = MatchEndReason.Faulted;
                        faultMessage = ex.Message;
                    }
                    tickCount = maxRecordedTick;
                }

                try
                {
                    double rawSimTime = host.SimTime;
                    if (!double.IsFinite(rawSimTime) || rawSimTime < 0.0)
                    {
                        throw new InvalidOperationException($"Host returned invalid SimTime {rawSimTime}.");
                    }
                    simTime = rawSimTime;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (endReason != MatchEndReason.Faulted)
                    {
                        endReason = MatchEndReason.Faulted;
                        faultMessage = ex.Message;
                    }
                    double fallbackSimTime = (hasValidTickCount ? tickCount : maxRecordedTick) * fixedDt;
                    simTime = double.IsFinite(fallbackSimTime) && fallbackSimTime >= 0.0 ? fallbackSimTime : 0.0;
                }
            }

            ValhallaReplayEnvelope? replay = null;
            if (captureReplay)
            {
                try
                {
                    replay = new ValhallaReplayEnvelope(
                        verseId: config.VerseId,
                        verseRev: config.Revision,
                        leagueId: config.LeagueId,
                        codeRev: config.CodeRev,
                        catalogRev: config.CatalogRev,
                        ontologyDigest: config.OntologyDigest,
                        scenarioId: fixture.ScenarioId,
                        seed: fixture.Seed,
                        variantTag: fixture.VariantTag,
                        roster: config.Roster,
                        sideBotIds: fixture.SideBotIds,
                        endReason: endReason,
                        maxSimSeconds: config.MaxSimSeconds,
                        simTime: simTime,
                        tickCount: tickCount,
                        fixedDt: config.FixedDt,
                        cpuBudgetMs: config.CpuBudgetMs,
                        cpuPolicy: config.CpuPolicy,
                        hostClass: config.HostClass,
                        submissionHashes: submissionHashes ?? Array.Empty<string>(),
                        commandFrames: commandFrames!.ToArray(),
                        digestFrames: digestFrames!.ToArray(),
                        systemEvents: systemEvents!.ToArray(),
                        finalDigest: finalDigest,
                        cpuWarmupCalls: config.CpuWarmupCalls,
                        cpuConsecutiveViolationsToForfeit: config.CpuConsecutiveViolationsToForfeit);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (endReason != MatchEndReason.Faulted)
                    {
                        endReason = MatchEndReason.Faulted;
                        faultMessage = ex.Message;
                    }
                    replay = null;
                }
            }

            return new MatchFixtureResult(
                fixture: fixture,
                endReason: endReason,
                simTime: simTime,
                tickCount: tickCount,
                finalDigest: finalDigest,
                faultMessage: faultMessage,
                sideResults: sideResults,
                replay: replay);
        }
    }
}
