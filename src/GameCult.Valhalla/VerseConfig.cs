using System;
using System.Collections.Generic;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Benchmark seed suite tier.
    /// </summary>
    public enum BenchmarkSuite
    {
        /// <summary>Fast smoke-check seed suite.</summary>
        Quick = 0,

        /// <summary>Development iteration seed suite.</summary>
        Dev = 1,

        /// <summary>Held-out evaluation seed suite.</summary>
        Eval = 2
    }

    /// <summary>
    /// Scenario and seed specification scheduled by <see cref="TournamentScheduler"/>.
    /// </summary>
    public readonly struct ScenarioSeedSpec : IEquatable<ScenarioSeedSpec>
    {
        private readonly string? _scenarioId;
        private readonly string? _variantTag;

        /// <summary>Game-defined scenario identifier (e.g., map or mission name).</summary>
        public string ScenarioId => _scenarioId ?? string.Empty;

        /// <summary>Deterministic simulation seed.</summary>
        public int Seed { get; }

        /// <summary>Optional scenario variant tag (e.g., drop mode or mutator label).</summary>
        public string VariantTag => _variantTag ?? string.Empty;

        /// <summary>
        /// Initializes a <see cref="ScenarioSeedSpec"/>.
        /// </summary>
        public ScenarioSeedSpec(string scenarioId, int seed, string variantTag = "")
        {
            if (string.IsNullOrWhiteSpace(scenarioId))
            {
                throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(scenarioId));
            }
            _scenarioId = scenarioId;
            Seed = seed;
            _variantTag = variantTag ?? string.Empty;
        }

        /// <inheritdoc />
        public bool Equals(ScenarioSeedSpec other)
        {
            return string.Equals(ScenarioId, other.ScenarioId, StringComparison.Ordinal)
                && Seed == other.Seed
                && string.Equals(VariantTag, other.VariantTag, StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is ScenarioSeedSpec other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(ScenarioId, Seed, VariantTag);

        /// <summary>Equality operator.</summary>
        public static bool operator ==(ScenarioSeedSpec left, ScenarioSeedSpec right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(ScenarioSeedSpec left, ScenarioSeedSpec right) => !left.Equals(right);

        /// <inheritdoc />
        public override string ToString()
        {
            return string.IsNullOrEmpty(VariantTag)
                ? $"{ScenarioId}:{Seed}"
                : $"{ScenarioId}:{Seed}({VariantTag})";
        }
    }

    /// <summary>
    /// Generic registry mapping <see cref="BenchmarkSuite"/> tiers to ordered <see cref="ScenarioSeedSpec"/> lists.
    /// </summary>
    public sealed class SuiteCatalog
    {
        private readonly Dictionary<BenchmarkSuite, IReadOnlyList<ScenarioSeedSpec>> _suites =
            new Dictionary<BenchmarkSuite, IReadOnlyList<ScenarioSeedSpec>>();

        /// <summary>
        /// Registers or replaces the seed list for <paramref name="suite"/>.
        /// </summary>
        public void Register(BenchmarkSuite suite, IEnumerable<ScenarioSeedSpec> seeds)
        {
            if (seeds == null)
            {
                throw new ArgumentNullException(nameof(seeds));
            }

            var copy = new List<ScenarioSeedSpec>();
            foreach (ScenarioSeedSpec s in seeds)
            {
                if (string.IsNullOrWhiteSpace(s.ScenarioId))
                {
                    throw new ArgumentException("ScenarioSeedSpec.ScenarioId cannot be null or whitespace.", nameof(seeds));
                }
                copy.Add(s);
            }
            _suites[suite] = copy.ToArray();
        }

        /// <summary>
        /// Registers or replaces the seed list for <paramref name="suite"/>.
        /// </summary>
        public void Register(BenchmarkSuite suite, params ScenarioSeedSpec[] seeds)
        {
            Register(suite, (IEnumerable<ScenarioSeedSpec>)seeds);
        }

        /// <summary>
        /// Returns true if <paramref name="suite"/> has been registered in this catalog.
        /// </summary>
        public bool HasSuite(BenchmarkSuite suite) => _suites.ContainsKey(suite);

        /// <summary>
        /// Returns all seeds registered for <paramref name="suite"/>, optionally filtered to a specific <paramref name="scenarioId"/>.
        /// </summary>
        public IReadOnlyList<ScenarioSeedSpec> GetSeeds(BenchmarkSuite suite, string? scenarioId = null)
        {
            if (!_suites.TryGetValue(suite, out IReadOnlyList<ScenarioSeedSpec>? list))
            {
                throw new KeyNotFoundException($"Benchmark suite '{suite}' is not registered in this SuiteCatalog.");
            }

            if (string.IsNullOrEmpty(scenarioId))
            {
                return list;
            }

            var filtered = new List<ScenarioSeedSpec>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].ScenarioId, scenarioId, StringComparison.Ordinal))
                {
                    filtered.Add(list[i]);
                }
            }
            return filtered;
        }
    }

    /// <summary>
    /// Immutable benchmark verse specification governing determinism, slot layout, and CPU budget enforcement.
    /// </summary>
    public sealed class VerseConfig : IEquatable<VerseConfig>
    {
        /// <summary>Stable verse identifier (e.g., <c>"arena-trios-v1"</c>).</summary>
        public string VerseId { get; }

        /// <summary>Monotonic verse rules revision.</summary>
        public int Revision { get; }

        /// <summary>Simulation engine code revision hash or tag.</summary>
        public string CodeRev { get; }

        /// <summary>Scenario/asset catalog revision hash or tag.</summary>
        public string CatalogRev { get; }

        /// <summary>Host determinism class identifier (e.g., <c>"net10-win-x64"</c>).</summary>
        public string HostClass { get; }

        /// <summary>Total contender slots per match.</summary>
        public int SlotCount { get; }

        /// <summary>Number of contender slots per squad (<c>1</c> for FFA).</summary>
        public int SquadSize { get; }

        /// <summary>Maximum simulated match duration in seconds before timeout.</summary>
        public double MaxSimSeconds { get; }

        /// <summary>Fixed simulation step duration in seconds.</summary>
        public double FixedDt { get; }

        /// <summary>Per-decision CPU budget in milliseconds (0 disables budget threshold).</summary>
        public double CpuBudgetMs { get; }

        /// <summary>When true, exceeding <see cref="CpuBudgetMs"/> disqualifies the offending slot.</summary>
        public bool StrictCpu { get; }

        /// <summary>
        /// Initializes an immutable <see cref="VerseConfig"/>.
        /// </summary>
        public VerseConfig(
            string verseId,
            int revision,
            string codeRev,
            string catalogRev,
            string hostClass,
            int slotCount,
            int squadSize,
            double maxSimSeconds,
            double fixedDt,
            double cpuBudgetMs = 0.0,
            bool strictCpu = false)
        {
            if (string.IsNullOrWhiteSpace(verseId))
            {
                throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            }
            if (revision < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(revision), "Revision must be >= 0.");
            }
            if (string.IsNullOrWhiteSpace(hostClass))
            {
                throw new ArgumentException("HostClass cannot be null or whitespace.", nameof(hostClass));
            }
            if (slotCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(slotCount), "SlotCount must be >= 1.");
            }
            if (squadSize < 1 || slotCount % squadSize != 0)
            {
                throw new ArgumentException("SquadSize must be >= 1 and evenly divide SlotCount.", nameof(squadSize));
            }
            if (!double.IsFinite(maxSimSeconds) || maxSimSeconds <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSimSeconds), "MaxSimSeconds must be finite and > 0.");
            }
            if (!double.IsFinite(fixedDt) || fixedDt <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(fixedDt), "FixedDt must be finite and > 0.");
            }
            if (!double.IsFinite(cpuBudgetMs) || cpuBudgetMs < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(cpuBudgetMs), "CpuBudgetMs must be finite and >= 0.");
            }

            VerseId = verseId;
            Revision = revision;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            HostClass = hostClass;
            SlotCount = slotCount;
            SquadSize = squadSize;
            MaxSimSeconds = maxSimSeconds;
            FixedDt = fixedDt;
            CpuBudgetMs = cpuBudgetMs;
            StrictCpu = strictCpu;
        }

        /// <inheritdoc />
        public bool Equals(VerseConfig? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return string.Equals(VerseId, other.VerseId, StringComparison.Ordinal)
                && Revision == other.Revision
                && string.Equals(CodeRev, other.CodeRev, StringComparison.Ordinal)
                && string.Equals(CatalogRev, other.CatalogRev, StringComparison.Ordinal)
                && string.Equals(HostClass, other.HostClass, StringComparison.Ordinal)
                && SlotCount == other.SlotCount
                && SquadSize == other.SquadSize
                && MaxSimSeconds.Equals(other.MaxSimSeconds)
                && FixedDt.Equals(other.FixedDt)
                && CpuBudgetMs.Equals(other.CpuBudgetMs)
                && StrictCpu == other.StrictCpu;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as VerseConfig);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(VerseId, StringComparer.Ordinal);
            hc.Add(Revision);
            hc.Add(CodeRev, StringComparer.Ordinal);
            hc.Add(CatalogRev, StringComparer.Ordinal);
            hc.Add(HostClass, StringComparer.Ordinal);
            hc.Add(SlotCount);
            hc.Add(SquadSize);
            hc.Add(MaxSimSeconds);
            hc.Add(FixedDt);
            hc.Add(CpuBudgetMs);
            hc.Add(StrictCpu);
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Recorded slot command payload emitted by <see cref="IVerseHost{TBrain}.DrainRecordedCommands"/>
    /// for deterministic replay verification.
    /// </summary>
    public readonly struct RecordedSlotCommand : IEquatable<RecordedSlotCommand>
    {
        private readonly byte[]? _payload;

        /// <summary>0-based contender slot identifier.</summary>
        public int SlotId { get; }

        /// <summary>Opaque serialized command payload bytes (defensive copy).</summary>
        public byte[] Payload => _payload == null || _payload.Length == 0
            ? Array.Empty<byte>()
            : (byte[])_payload.Clone();

        /// <summary>
        /// Initializes a <see cref="RecordedSlotCommand"/>.
        /// </summary>
        public RecordedSlotCommand(int slotId, byte[] payload)
        {
            if (slotId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(slotId), "SlotId must be >= 0.");
            }
            SlotId = slotId;
            if (payload != null && payload.Length > 0)
            {
                var copy = new byte[payload.Length];
                Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
                _payload = copy;
            }
            else
            {
                _payload = Array.Empty<byte>();
            }
        }

        /// <inheritdoc />
        public bool Equals(RecordedSlotCommand other)
        {
            if (SlotId != other.SlotId) return false;
            byte[] a = Payload;
            byte[] b = other.Payload;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is RecordedSlotCommand other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(SlotId);
            byte[] p = Payload;
            hc.Add(p.Length);
            for (int i = 0; i < p.Length; i++)
            {
                hc.Add(p[i]);
            }
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Deterministic simulation host contract driven by <see cref="ValhallaMatchRunner"/>.
    /// </summary>
    /// <typeparam name="TBrain">Game-specific brain or policy adapter type bound to each contender slot.</typeparam>
    public interface IVerseHost<TBrain>
    {
        /// <summary>Verse configuration enforced by this host.</summary>
        VerseConfig Config { get; }

        /// <summary>True once the match has reached a natural terminal state.</summary>
        bool IsCompleted { get; }

        /// <summary>Current accumulated simulation time in seconds.</summary>
        double SimTime { get; }

        /// <summary>Current completed fixed-tick count.</summary>
        long TickCount { get; }

        /// <summary>
        /// Resets and initializes the simulation state for <paramref name="fixture"/> and <paramref name="slotBrains"/>.
        /// </summary>
        void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TBrain> slotBrains);

        /// <summary>
        /// Advances the simulation by one fixed step <paramref name="fixedDt"/>, optionally wrapping
        /// each slot brain decision with <paramref name="decisionMeter"/>.
        /// </summary>
        void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null);

        /// <summary>
        /// Returns 1-based placement ranks indexed by <c>slotId</c> (lower is better; ties share rank).
        /// </summary>
        IReadOnlyList<int> GetPlacements();

        /// <summary>
        /// Computes a deterministic 64-bit state digest for the current tick.
        /// </summary>
        ulong ComputeStateDigest();

        /// <summary>
        /// Reads generic numeric metrics for <paramref name="slotId"/>.
        /// </summary>
        IReadOnlyDictionary<string, double> ReadMetrics(int slotId);

        /// <summary>
        /// Drains any recorded per-slot commands emitted during the most recent tick.
        /// </summary>
        IReadOnlyList<RecordedSlotCommand> DrainRecordedCommands();
    }
}
