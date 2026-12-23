using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Terminal reason a scheduled match fixture stopped running.
    /// </summary>
    public enum MatchEndReason
    {
        /// <summary>The host reached <see cref="IVerseHost{TBrain}.IsCompleted"/> normally.</summary>
        Completed = 0,

        /// <summary>The simulation reached <see cref="VerseConfig.MaxSimSeconds"/> before completing.</summary>
        Timeout = 1,

        /// <summary>An unhandled exception escaped from a brain decision or host step.</summary>
        Faulted = 2,

        /// <summary>A slot exceeded <see cref="VerseConfig.CpuBudgetMs"/> while <see cref="VerseConfig.StrictCpu"/> was enabled.</summary>
        Disqualified = 3
    }

    /// <summary>
    /// Per-slot CPU timing and decision profiler passed into <see cref="IVerseHost{TBrain}.Step"/>.
    /// </summary>
    public sealed class SlotDecisionMeter
    {
        private readonly long[] _stopwatchTicks;
        private readonly long[] _calls;
        private readonly double[] _maxDecisionMs;
        private readonly bool[] _disqualified;
        private readonly double _cpuBudgetMs;
        private readonly bool _strictCpu;

        private int _activeSlot = -1;
        private int _faultedSlot = -1;
        private long _activeStartTicks;

        /// <summary>
        /// Initializes a <see cref="SlotDecisionMeter"/>.
        /// </summary>
        public SlotDecisionMeter(int slotCount, double cpuBudgetMs, bool strictCpu)
        {
            if (slotCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(slotCount), "SlotCount must be >= 1.");
            }
            _stopwatchTicks = new long[slotCount];
            _calls = new long[slotCount];
            _maxDecisionMs = new double[slotCount];
            _disqualified = new bool[slotCount];
            _cpuBudgetMs = cpuBudgetMs;
            _strictCpu = strictCpu;
        }

        /// <summary>Currently active slot inside an open <see cref="BeginDecision"/> block, or -1.</summary>
        public int ActiveSlotId => _activeSlot;

        /// <summary>Slot that raised an exception during a metered decision, or the active slot if still open.</summary>
        public int FaultedSlotId => _faultedSlot >= 0 ? _faultedSlot : _activeSlot;

        /// <summary>True when at least one slot exceeded the strict CPU budget.</summary>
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
        /// Begins timing a brain decision for <paramref name="slotId"/>.
        /// </summary>
        public void BeginDecision(int slotId)
        {
            ValidateSlot(slotId);
            if (_activeSlot >= 0)
            {
                throw new InvalidOperationException($"Nested BeginDecision({slotId}) while slot {_activeSlot} is active.");
            }
            _activeSlot = slotId;
            _activeStartTicks = Stopwatch.GetTimestamp();
        }

        /// <summary>
        /// Completes timing for the active decision on <paramref name="slotId"/>.
        /// </summary>
        public void EndDecision(int slotId)
        {
            long endTicks = Stopwatch.GetTimestamp();
            ValidateSlot(slotId);
            if (_activeSlot != slotId)
            {
                throw new InvalidOperationException($"EndDecision({slotId}) does not match active slot {_activeSlot}.");
            }
            _activeSlot = -1;

            long elapsed = Math.Max(0L, endTicks - _activeStartTicks);
            _stopwatchTicks[slotId] += elapsed;
            _calls[slotId]++;

            double elapsedMs = (elapsed * 1000.0) / Stopwatch.Frequency;
            if (elapsedMs > _maxDecisionMs[slotId])
            {
                _maxDecisionMs[slotId] = elapsedMs;
            }

            if (_strictCpu && _cpuBudgetMs > 0.0 && elapsedMs > _cpuBudgetMs)
            {
                _disqualified[slotId] = true;
            }
        }

        /// <summary>
        /// Marks <paramref name="slotId"/> as having faulted during a decision and clears the active slot.
        /// </summary>
        public void RecordFault(int slotId)
        {
            ValidateSlot(slotId);
            _faultedSlot = slotId;
            if (_activeSlot == slotId)
            {
                _activeSlot = -1;
            }
        }

        /// <summary>
        /// Invokes <paramref name="decide"/> for <paramref name="slotId"/> under <see cref="Stopwatch"/> measurement.
        /// </summary>
        public TResult Measure<TResult>(int slotId, Func<TResult> decide)
        {
            if (decide == null)
            {
                throw new ArgumentNullException(nameof(decide));
            }
            BeginDecision(slotId);
            try
            {
                TResult result = decide();
                EndDecision(slotId);
                return result;
            }
            catch
            {
                _faultedSlot = slotId;
                _activeSlot = -1;
                throw;
            }
        }

        internal long GetTicks(int slotId) => _stopwatchTicks[slotId];
        internal long GetCalls(int slotId) => _calls[slotId];
        internal double GetMaxMs(int slotId) => _maxDecisionMs[slotId];
        internal bool IsDisqualified(int slotId) => _disqualified[slotId];

        private void ValidateSlot(int slotId)
        {
            if ((uint)slotId >= (uint)_stopwatchTicks.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(slotId));
            }
        }
    }

    /// <summary>
    /// Per-slot outcome, CPU telemetry, and generic metrics emitted by <see cref="ValhallaMatchRunner"/>.
    /// </summary>
    public sealed class SlotMatchResult
    {
        /// <summary>0-based contender slot identifier.</summary>
        public int SlotId { get; }

        /// <summary>Bot identifier assigned to this slot.</summary>
        public string BotId { get; }

        /// <summary>1-based finish rank reported by the host.</summary>
        public int Rank { get; }

        /// <summary>True when this slot was disqualified for exceeding strict CPU budget.</summary>
        public bool Disqualified { get; }

        /// <summary>True when this slot caused an unhandled exception.</summary>
        public bool Faulted { get; }

        /// <summary>Exception message if <see cref="Faulted"/> is true.</summary>
        public string? FaultMessage { get; }

        /// <summary>Cumulative <see cref="Stopwatch"/> ticks spent inside brain decisions for this slot.</summary>
        public long DecisionStopwatchTicks { get; }

        /// <summary>Total number of metered brain decision calls for this slot.</summary>
        public long DecisionCalls { get; }

        /// <summary>Maximum single-decision wall time in milliseconds observed for this slot.</summary>
        public double MaxDecisionMs { get; }

        /// <summary>Generic host-reported numeric metrics for this slot.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>
        /// Initializes a <see cref="SlotMatchResult"/>.
        /// </summary>
        public SlotMatchResult(
            int slotId,
            string botId,
            int rank,
            bool disqualified,
            bool faulted,
            string? faultMessage,
            long decisionStopwatchTicks,
            long decisionCalls,
            double maxDecisionMs,
            IReadOnlyDictionary<string, double> metrics)
        {
            SlotId = slotId;
            BotId = botId ?? string.Empty;
            Rank = rank;
            Disqualified = disqualified;
            Faulted = faulted;
            FaultMessage = faultMessage;
            DecisionStopwatchTicks = decisionStopwatchTicks;
            DecisionCalls = decisionCalls;
            MaxDecisionMs = maxDecisionMs;
            Metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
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

        /// <summary>Per-slot match results ordered by slot ID.</summary>
        public IReadOnlyList<SlotMatchResult> SlotResults { get; }

        /// <summary>Optional deterministic replay envelope when replay capture was enabled.</summary>
        public ValhallaReplayEnvelope? Replay { get; }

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
            IReadOnlyList<SlotMatchResult> slotResults,
            ValhallaReplayEnvelope? replay)
        {
            Fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
            EndReason = endReason;
            SimTime = simTime;
            TickCount = tickCount;
            FinalDigest = finalDigest;
            FaultMessage = faultMessage;
            SlotResults = slotResults ?? throw new ArgumentNullException(nameof(slotResults));
            Replay = replay;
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
        /// Executes <paramref name="fixture"/> on <paramref name="host"/> with <paramref name="slotBrains"/>
        /// using fixed time step <see cref="VerseConfig.FixedDt"/>.
        /// </summary>
        public static MatchFixtureResult Run<TBrain>(
            IVerseHost<TBrain> host,
            MatchFixture fixture,
            IReadOnlyList<TBrain> slotBrains,
            bool captureReplay = false,
            IReadOnlyList<string>? submissionHashes = null)
        {
            if (host == null)
            {
                throw new ArgumentNullException(nameof(host));
            }
            if (fixture == null)
            {
                throw new ArgumentNullException(nameof(fixture));
            }
            if (slotBrains == null)
            {
                throw new ArgumentNullException(nameof(slotBrains));
            }

            VerseConfig config = host.Config ?? throw new InvalidOperationException("Host Config cannot be null.");
            if (slotBrains.Count != config.SlotCount)
            {
                throw new ArgumentException($"Expected {config.SlotCount} slot brains, got {slotBrains.Count}.", nameof(slotBrains));
            }
            if (fixture.SlotBotIds.Length != config.SlotCount)
            {
                throw new ArgumentException($"Fixture SlotBotIds length ({fixture.SlotBotIds.Length}) does not match VerseConfig.SlotCount ({config.SlotCount}).", nameof(fixture));
            }

            host.InitializeForFixture(fixture, slotBrains);

            var meter = new SlotDecisionMeter(config.SlotCount, config.CpuBudgetMs, config.StrictCpu);
            List<ReplayCommandFrame>? commandFrames = captureReplay ? new List<ReplayCommandFrame>() : null;
            List<ReplayDigestFrame>? digestFrames = captureReplay ? new List<ReplayDigestFrame>() : null;

            double fixedDt = config.FixedDt;
            double maxSimSeconds = config.MaxSimSeconds;
            long maxTicks = Math.Max(1L, (long)Math.Ceiling(maxSimSeconds / fixedDt));

            MatchEndReason endReason = MatchEndReason.Completed;
            string? faultMessage = null;
            int faultedSlot = -1;

            while (!host.IsCompleted)
            {
                if (host.TickCount >= maxTicks || host.SimTime >= maxSimSeconds - 1e-12)
                {
                    endReason = MatchEndReason.Timeout;
                    break;
                }

                try
                {
                    host.Step(fixedDt, meter);
                }
                catch (Exception ex)
                {
                    endReason = MatchEndReason.Faulted;
                    faultedSlot = meter.FaultedSlotId;
                    faultMessage = ex.Message;
                    break;
                }

                long tick = host.TickCount;

                if (captureReplay)
                {
                    IReadOnlyList<RecordedSlotCommand> drained = host.DrainRecordedCommands();
                    if (drained != null)
                    {
                        for (int i = 0; i < drained.Count; i++)
                        {
                            RecordedSlotCommand cmd = drained[i];
                            commandFrames!.Add(new ReplayCommandFrame(tick, cmd.SlotId, cmd.Payload));
                        }
                    }

                    ulong tickDigest = host.ComputeStateDigest();
                    digestFrames!.Add(new ReplayDigestFrame(tick, tickDigest));
                }

                if (config.StrictCpu && meter.HasAnyDisqualification)
                {
                    endReason = MatchEndReason.Disqualified;
                    break;
                }

                if (host.IsCompleted)
                {
                    endReason = MatchEndReason.Completed;
                    break;
                }

                if (host.TickCount >= maxTicks || host.SimTime >= maxSimSeconds - 1e-12)
                {
                    endReason = MatchEndReason.Timeout;
                    break;
                }
            }

            ulong finalDigest = (digestFrames != null && digestFrames.Count > 0)
                ? digestFrames[digestFrames.Count - 1].Digest
                : host.ComputeStateDigest();

            IReadOnlyList<int> placements = host.GetPlacements();
            if (placements == null || placements.Count != config.SlotCount)
            {
                throw new InvalidOperationException($"Host GetPlacements() must return {config.SlotCount} entries.");
            }

            var slotResults = new SlotMatchResult[config.SlotCount];
            for (int slot = 0; slot < config.SlotCount; slot++)
            {
                IReadOnlyDictionary<string, double> rawMetrics = host.ReadMetrics(slot) ?? EmptyMetrics;
                var copiedMetrics = new Dictionary<string, double>(rawMetrics.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, double> kvp in rawMetrics)
                {
                    copiedMetrics[kvp.Key] = kvp.Value;
                }

                bool isFaulted = endReason == MatchEndReason.Faulted && faultedSlot == slot;
                slotResults[slot] = new SlotMatchResult(
                    slotId: slot,
                    botId: fixture.SlotBotIds[slot],
                    rank: placements[slot],
                    disqualified: meter.IsDisqualified(slot),
                    faulted: isFaulted,
                    faultMessage: isFaulted ? faultMessage : null,
                    decisionStopwatchTicks: meter.GetTicks(slot),
                    decisionCalls: meter.GetCalls(slot),
                    maxDecisionMs: meter.GetMaxMs(slot),
                    metrics: copiedMetrics);
            }

            ValhallaReplayEnvelope? replay = null;
            if (captureReplay)
            {
                replay = new ValhallaReplayEnvelope(
                    verseId: config.VerseId,
                    verseRev: config.Revision,
                    codeRev: config.CodeRev,
                    catalogRev: config.CatalogRev,
                    scenarioId: fixture.ScenarioId,
                    seed: fixture.Seed,
                    hostClass: config.HostClass,
                    fixedDt: config.FixedDt,
                    submissionHashes: submissionHashes ?? Array.Empty<string>(),
                    commandFrames: commandFrames!.ToArray(),
                    digestFrames: digestFrames!.ToArray(),
                    finalDigest: finalDigest);
            }

            return new MatchFixtureResult(
                fixture: fixture,
                endReason: endReason,
                simTime: host.SimTime,
                tickCount: host.TickCount,
                finalDigest: finalDigest,
                faultMessage: faultMessage,
                slotResults: slotResults,
                replay: replay);
        }
    }
}
