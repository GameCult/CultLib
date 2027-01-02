using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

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
    /// Enforcement policy when a side exceeds <see cref="VerseConfig.CpuBudgetMs"/>.
    /// </summary>
    public enum CpuBudgetPolicy
    {
        /// <summary>Record over-budget telemetry without forfeiting or aborting.</summary>
        Advisory = 0,

        /// <summary>Forfeit only the offending side and continue the match while non-forfeited sides remain.</summary>
        ForfeitSide = 1,

        /// <summary>Abort the entire match immediately as disqualified.</summary>
        AbortMatch = 2
    }

    /// <summary>
    /// Specification for one tactical side within a <see cref="VerseRosterSpec"/>.
    /// </summary>
    public readonly struct SideSpec : IEquatable<SideSpec>
    {
        private readonly string? _roleId;

        /// <summary>Role identifier for this side (e.g., <c>"convoy"</c>, <c>"raider"</c>, <c>"contender"</c>).</summary>
        public string RoleId => _roleId ?? string.Empty;

        /// <summary>Number of units controlled by this side's single brain (<c>&gt;= 1</c>).</summary>
        public int UnitCount { get; }

        /// <summary>
        /// Initializes a <see cref="SideSpec"/>.
        /// </summary>
        public SideSpec(string roleId, int unitCount = 1)
        {
            if (string.IsNullOrWhiteSpace(roleId))
            {
                throw new ArgumentException("RoleId cannot be null or whitespace.", nameof(roleId));
            }
            if (unitCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(unitCount), "UnitCount must be >= 1.");
            }
            _roleId = roleId;
            UnitCount = unitCount;
        }

        /// <inheritdoc />
        public bool Equals(SideSpec other)
            => string.Equals(RoleId, other.RoleId, StringComparison.Ordinal) && UnitCount == other.UnitCount;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is SideSpec other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(RoleId, StringComparer.Ordinal);
            hc.Add(UnitCount);
            return hc.ToHashCode();
        }

        /// <summary>Equality operator.</summary>
        public static bool operator ==(SideSpec left, SideSpec right) => left.Equals(right);

        /// <summary>Inequality operator.</summary>
        public static bool operator !=(SideSpec left, SideSpec right) => !left.Equals(right);

        /// <inheritdoc />
        public override string ToString() => $"{RoleId}x{UnitCount}";
    }

    /// <summary>
    /// Immutable multi-side tactical roster topology (symmetrical or asymmetrical).
    /// </summary>
    public sealed class VerseRosterSpec : IEquatable<VerseRosterSpec>
    {
        /// <summary>Maximum allowed sides per match.</summary>
        public const int MaxSides = 1024;

        private readonly SideSpec[] _sides;
        private readonly string[] _distinctRoles;

        /// <summary>Ordered side specifications (<c>Length &gt;= 1</c>).</summary>
        public IReadOnlyList<SideSpec> Sides => _sides;

        /// <summary>Number of sides in each match.</summary>
        public int SideCount => _sides.Length;

        /// <summary>Sum of <see cref="SideSpec.UnitCount"/> across all sides.</summary>
        public int TotalUnits { get; }

        /// <summary>True when every side has the same <see cref="SideSpec.RoleId"/> and <see cref="SideSpec.UnitCount"/>.</summary>
        public bool IsSymmetric { get; }

        /// <summary>Distinct <see cref="SideSpec.RoleId"/> values in order of first appearance.</summary>
        public IReadOnlyList<string> DistinctRoles => _distinctRoles;

        /// <summary>
        /// Initializes a <see cref="VerseRosterSpec"/> from an ordered list of <paramref name="sides"/>.
        /// </summary>
        public VerseRosterSpec(IReadOnlyList<SideSpec> sides)
        {
            if (sides == null)
            {
                throw new ArgumentNullException(nameof(sides));
            }
            if (sides.Count < 1 || sides.Count > MaxSides)
            {
                throw new ArgumentOutOfRangeException(nameof(sides), $"SideCount must be in [1, {MaxSides}].");
            }

            var copy = new SideSpec[sides.Count];
            int totalUnits = 0;
            bool symmetric = true;
            var distinct = new List<string>();
            var seenRoles = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < sides.Count; i++)
            {
                SideSpec s = sides[i];
                if (string.IsNullOrWhiteSpace(s.RoleId))
                {
                    throw new ArgumentException($"Side at index {i} has empty RoleId.", nameof(sides));
                }
                if (s.UnitCount < 1)
                {
                    throw new ArgumentOutOfRangeException(nameof(sides), $"Side at index {i} must have UnitCount >= 1.");
                }
                copy[i] = s;
                totalUnits = checked(totalUnits + s.UnitCount);
                if (i > 0 && !s.Equals(copy[0]))
                {
                    symmetric = false;
                }
                if (seenRoles.Add(s.RoleId))
                {
                    distinct.Add(s.RoleId);
                }
            }

            _sides = copy;
            TotalUnits = totalUnits;
            IsSymmetric = symmetric;
            _distinctRoles = distinct.ToArray();
        }

        /// <summary>
        /// Creates a symmetric roster with <paramref name="sideCount"/> sides of <paramref name="unitsPerSide"/> units each.
        /// </summary>
        public static VerseRosterSpec Symmetric(int sideCount, int unitsPerSide = 1, string roleId = "contender")
        {
            if (sideCount < 1 || sideCount > MaxSides)
            {
                throw new ArgumentOutOfRangeException(nameof(sideCount), $"SideCount must be in [1, {MaxSides}].");
            }
            var sides = new SideSpec[sideCount];
            for (int i = 0; i < sideCount; i++)
            {
                sides[i] = new SideSpec(roleId, unitsPerSide);
            }
            return new VerseRosterSpec(sides);
        }

        /// <summary>
        /// Creates an asymmetric roster from explicit <paramref name="sides"/>.
        /// </summary>
        public static VerseRosterSpec Asymmetric(params SideSpec[] sides)
            => new VerseRosterSpec(sides);

        /// <summary>
        /// Creates an asymmetric roster from explicit <paramref name="sides"/>.
        /// </summary>
        public static VerseRosterSpec Asymmetric(IReadOnlyList<SideSpec> sides)
            => new VerseRosterSpec(sides);

        /// <inheritdoc />
        public bool Equals(VerseRosterSpec? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null || _sides.Length != other._sides.Length) return false;
            for (int i = 0; i < _sides.Length; i++)
            {
                if (!_sides[i].Equals(other._sides[i])) return false;
            }
            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as VerseRosterSpec);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(_sides.Length);
            for (int i = 0; i < _sides.Length; i++)
            {
                hc.Add(_sides[i]);
            }
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Canonical host determinism class identifier (<c>{RuntimeFamily}-{Os}-{Arch}</c>).
    /// </summary>
    public sealed class HostDeterminismClass : IEquatable<HostDeterminismClass>
    {
        /// <summary>Normalized runtime family token (e.g., <c>"net10"</c>).</summary>
        public string RuntimeFamily { get; }

        /// <summary>Normalized operating system token (e.g., <c>"win"</c>, <c>"linux"</c>, <c>"osx"</c>).</summary>
        public string Os { get; }

        /// <summary>Normalized process architecture token (e.g., <c>"x64"</c>, <c>"arm64"</c>).</summary>
        public string Arch { get; }

        /// <summary>
        /// Initializes a <see cref="HostDeterminismClass"/>.
        /// </summary>
        public HostDeterminismClass(string runtimeFamily, string os, string arch)
        {
            RuntimeFamily = NormalizeSegment(runtimeFamily, nameof(runtimeFamily));
            Os = NormalizeSegment(os, nameof(os));
            Arch = NormalizeSegment(arch, nameof(arch));
        }

        private static string NormalizeSegment(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("HostDeterminismClass segment cannot be null or whitespace.", paramName);
            }
            string trimmed = value.Trim().ToLowerInvariant();
            if (trimmed.IndexOf('-') >= 0)
            {
                throw new ArgumentException("HostDeterminismClass segment cannot contain '-'.", paramName);
            }
            return trimmed;
        }

        /// <summary>
        /// Detects the determinism class of the current process runtime, OS, and architecture.
        /// </summary>
        public static HostDeterminismClass Current()
        {
            string desc = RuntimeInformation.FrameworkDescription ?? string.Empty;
            string runtimeFamily;
            if (desc.StartsWith(".NET Framework", StringComparison.OrdinalIgnoreCase))
            {
                runtimeFamily = $"netfx{Environment.Version.Major}";
            }
            else if (desc.StartsWith(".NET", StringComparison.OrdinalIgnoreCase))
            {
                runtimeFamily = $"net{Environment.Version.Major}";
            }
            else
            {
                runtimeFamily = $"rt{Environment.Version.Major}";
            }

            string os;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                os = "win";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                os = "linux";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                os = "osx";
            }
            else
            {
                os = "other";
            }

            string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            return new HostDeterminismClass(runtimeFamily, os, arch);
        }

        /// <summary>
        /// Parses a canonical <c>{RuntimeFamily}-{Os}-{Arch}</c> string.
        /// </summary>
        public static HostDeterminismClass Parse(string value)
        {
            if (!TryParse(value, out HostDeterminismClass? parsed) || parsed is null)
            {
                throw new FormatException($"Invalid HostDeterminismClass '{value}'. Expected '<runtime>-<os>-<arch>'.");
            }
            return parsed;
        }

        /// <summary>
        /// Attempts to parse a canonical <c>{RuntimeFamily}-{Os}-{Arch}</c> string.
        /// </summary>
        public static bool TryParse(string? value, out HostDeterminismClass? result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }
            string[] parts = value!.Trim().Split('-');
            if (parts.Length != 3 ||
                string.IsNullOrWhiteSpace(parts[0]) ||
                string.IsNullOrWhiteSpace(parts[1]) ||
                string.IsNullOrWhiteSpace(parts[2]))
            {
                return false;
            }
            result = new HostDeterminismClass(parts[0], parts[1], parts[2]);
            return true;
        }

        /// <inheritdoc />
        public override string ToString() => $"{RuntimeFamily}-{Os}-{Arch}";

        /// <inheritdoc />
        public bool Equals(HostDeterminismClass? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return string.Equals(RuntimeFamily, other.RuntimeFamily, StringComparison.Ordinal)
                && string.Equals(Os, other.Os, StringComparison.Ordinal)
                && string.Equals(Arch, other.Arch, StringComparison.Ordinal);
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as HostDeterminismClass);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(RuntimeFamily, StringComparer.Ordinal);
            hc.Add(Os, StringComparer.Ordinal);
            hc.Add(Arch, StringComparer.Ordinal);
            return hc.ToHashCode();
        }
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
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(ScenarioId, StringComparer.Ordinal);
            hc.Add(Seed);
            hc.Add(VariantTag, StringComparer.Ordinal);
            return hc.ToHashCode();
        }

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
    /// Immutable benchmark verse specification governing determinism, league, multi-side roster, and CPU budget enforcement.
    /// </summary>
    public sealed class VerseConfig : IEquatable<VerseConfig>
    {
        /// <summary>Stable verse identifier (e.g., <c>"arena-duelist-v1"</c>).</summary>
        public string VerseId { get; }

        /// <summary>Monotonic verse rules revision.</summary>
        public int Revision { get; }

        /// <summary>League identifier within the verse (e.g., <c>"duelist"</c>, <c>"escort"</c>, <c>"raid"</c>).</summary>
        public string LeagueId { get; }

        /// <summary>Simulation engine code revision hash or tag.</summary>
        public string CodeRev { get; }

        /// <summary>Scenario/asset catalog revision hash or tag.</summary>
        public string CatalogRev { get; }

        /// <summary>Canonical host determinism class.</summary>
        public HostDeterminismClass HostClass { get; }

        /// <summary>Multi-side tactical roster topology.</summary>
        public VerseRosterSpec Roster { get; }

        /// <summary>Maximum simulated match duration in seconds before timeout.</summary>
        public double MaxSimSeconds { get; }

        /// <summary>Fixed simulation step duration in seconds.</summary>
        public double FixedDt { get; }

        /// <summary>Derived integer tick limit: <c>max(1, ceil(MaxSimSeconds / FixedDt - 1e-9))</c>.</summary>
        public long MaxTicks { get; }

        /// <summary>Per-decision CPU budget in milliseconds (0 disables budget threshold).</summary>
        public double CpuBudgetMs { get; }

        /// <summary>Policy enforced when a side exceeds <see cref="CpuBudgetMs"/>.</summary>
        public CpuBudgetPolicy CpuPolicy { get; }

        /// <summary>Number of initial decision calls per side excluded from CPU budget enforcement.</summary>
        public int CpuWarmupCalls { get; }

        /// <summary>Consecutive over-budget decision calls required to trigger CPU budget enforcement.</summary>
        public int CpuConsecutiveViolationsToForfeit { get; }

        /// <summary>Ontology schema/contract digest bound to this verse configuration.</summary>
        public string OntologyDigest { get; }

        /// <summary>
        /// Initializes an immutable <see cref="VerseConfig"/>.
        /// </summary>
        public VerseConfig(
            string verseId,
            int revision,
            string leagueId,
            string codeRev,
            string catalogRev,
            HostDeterminismClass hostClass,
            VerseRosterSpec roster,
            double maxSimSeconds,
            double fixedDt,
            double cpuBudgetMs = 0.0,
            CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory,
            string ontologyDigest = "",
            int cpuWarmupCalls = 0,
            int cpuConsecutiveViolationsToForfeit = 1)
        {
            if (string.IsNullOrWhiteSpace(verseId))
            {
                throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            }
            if (revision < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(revision), "Revision must be >= 0.");
            }
            if (string.IsNullOrWhiteSpace(leagueId))
            {
                throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            }
            if (hostClass == null)
            {
                throw new ArgumentNullException(nameof(hostClass));
            }
            if (roster == null)
            {
                throw new ArgumentNullException(nameof(roster));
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
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), cpuPolicy))
            {
                throw new ArgumentOutOfRangeException(nameof(cpuPolicy), "Invalid CpuBudgetPolicy.");
            }
            if (cpuWarmupCalls < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cpuWarmupCalls), "CpuWarmupCalls must be >= 0.");
            }
            if (cpuConsecutiveViolationsToForfeit < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(cpuConsecutiveViolationsToForfeit), "CpuConsecutiveViolationsToForfeit must be >= 1.");
            }
            if (!string.IsNullOrEmpty(ontologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }

            VerseId = verseId;
            Revision = revision;
            LeagueId = leagueId;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            HostClass = hostClass;
            Roster = roster;
            MaxSimSeconds = maxSimSeconds;
            FixedDt = fixedDt;
            MaxTicks = Math.Max(1L, (long)Math.Ceiling(maxSimSeconds / fixedDt - 1e-9));
            CpuBudgetMs = cpuBudgetMs;
            CpuPolicy = cpuPolicy;
            OntologyDigest = ontologyDigest ?? string.Empty;
            CpuWarmupCalls = cpuWarmupCalls;
            CpuConsecutiveViolationsToForfeit = cpuConsecutiveViolationsToForfeit;
        }

        /// <inheritdoc />
        public bool Equals(VerseConfig? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is null) return false;
            return string.Equals(VerseId, other.VerseId, StringComparison.Ordinal)
                && Revision == other.Revision
                && string.Equals(LeagueId, other.LeagueId, StringComparison.Ordinal)
                && string.Equals(CodeRev, other.CodeRev, StringComparison.Ordinal)
                && string.Equals(CatalogRev, other.CatalogRev, StringComparison.Ordinal)
                && HostClass.Equals(other.HostClass)
                && Roster.Equals(other.Roster)
                && MaxSimSeconds.Equals(other.MaxSimSeconds)
                && FixedDt.Equals(other.FixedDt)
                && MaxTicks == other.MaxTicks
                && CpuBudgetMs.Equals(other.CpuBudgetMs)
                && CpuPolicy == other.CpuPolicy
                && string.Equals(OntologyDigest, other.OntologyDigest, StringComparison.Ordinal)
                && CpuWarmupCalls == other.CpuWarmupCalls
                && CpuConsecutiveViolationsToForfeit == other.CpuConsecutiveViolationsToForfeit;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as VerseConfig);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(VerseId, StringComparer.Ordinal);
            hc.Add(Revision);
            hc.Add(LeagueId, StringComparer.Ordinal);
            hc.Add(CodeRev, StringComparer.Ordinal);
            hc.Add(CatalogRev, StringComparer.Ordinal);
            hc.Add(HostClass);
            hc.Add(Roster);
            hc.Add(MaxSimSeconds);
            hc.Add(FixedDt);
            hc.Add(MaxTicks);
            hc.Add(CpuBudgetMs);
            hc.Add(CpuPolicy);
            hc.Add(OntologyDigest, StringComparer.Ordinal);
            hc.Add(CpuWarmupCalls);
            hc.Add(CpuConsecutiveViolationsToForfeit);
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// Recorded per-side command payload emitted by <see cref="IVerseHost{TBrain}.DrainRecordedCommands"/>
    /// for deterministic replay verification.
    /// </summary>
    public readonly struct RecordedSideCommand : IEquatable<RecordedSideCommand>
    {
        private readonly byte[]? _payload;

        /// <summary>0-based side identifier in <c>[0, Roster.SideCount)</c>.</summary>
        public int SideId { get; }

        /// <summary>Opaque serialized command payload bytes (defensive copy).</summary>
        public byte[] Payload => _payload == null || _payload.Length == 0
            ? Array.Empty<byte>()
            : (byte[])_payload.Clone();

        /// <summary>
        /// Initializes a <see cref="RecordedSideCommand"/>.
        /// </summary>
        public RecordedSideCommand(int sideId, byte[] payload)
        {
            if (sideId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sideId), "SideId must be >= 0.");
            }
            SideId = sideId;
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
        public bool Equals(RecordedSideCommand other)
        {
            if (SideId != other.SideId) return false;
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
        public override bool Equals(object? obj) => obj is RecordedSideCommand other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(SideId);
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
    /// Kind of host-emitted deterministic system event recorded in VHLR v3 (v2 read-compatible) replays.
    /// </summary>
    public enum RecordedSystemEventKind
    {
        /// <summary>A side was forfeited during match execution.</summary>
        SideForfeited = 0,

        /// <summary>The match reached a natural terminal condition.</summary>
        MatchCompleted = 1,

        /// <summary>Host-defined deterministic diagnostic event.</summary>
        HostDiagnostic = 2
    }

    /// <summary>
    /// Recorded system event emitted by <see cref="IVerseHost{TBrain}.DrainSystemEvents"/>.
    /// </summary>
    public readonly struct RecordedSystemEvent : IEquatable<RecordedSystemEvent>
    {
        private readonly byte[]? _payload;

        /// <summary>Simulation tick index when the event occurred.</summary>
        public long Tick { get; }

        /// <summary>Classification of the system event.</summary>
        public RecordedSystemEventKind EventKind { get; }

        /// <summary>Opaque event payload bytes (defensive copy).</summary>
        public byte[] Payload => _payload == null || _payload.Length == 0
            ? Array.Empty<byte>()
            : (byte[])_payload.Clone();

        internal byte[] UnsafePayload => _payload ?? Array.Empty<byte>();

        /// <summary>
        /// Initializes a <see cref="RecordedSystemEvent"/>.
        /// </summary>
        public RecordedSystemEvent(long tick, RecordedSystemEventKind eventKind, byte[] payload)
        {
            if (tick < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(tick), "Tick must be >= 0.");
            }
            if (!Enum.IsDefined(typeof(RecordedSystemEventKind), eventKind))
            {
                throw new ArgumentOutOfRangeException(nameof(eventKind), "Invalid RecordedSystemEventKind.");
            }
            Tick = tick;
            EventKind = eventKind;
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
        public bool Equals(RecordedSystemEvent other)
        {
            if (Tick != other.Tick || EventKind != other.EventKind) return false;
            byte[] a = UnsafePayload;
            byte[] b = other.UnsafePayload;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is RecordedSystemEvent other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Tick);
            hc.Add(EventKind);
            byte[] p = UnsafePayload;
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
    /// <typeparam name="TBrain">Game-specific brain or policy adapter type bound to each side.</typeparam>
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
        /// Resets and initializes the simulation state for <paramref name="fixture"/> and <paramref name="sideBrains"/>.
        /// </summary>
        void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TBrain> sideBrains);

        /// <summary>
        /// Advances the simulation by one fixed step <paramref name="fixedDt"/>, optionally wrapping
        /// each side brain decision with <paramref name="decisionMeter"/>.
        /// </summary>
        void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null);

        /// <summary>
        /// Notifies the host that <paramref name="sideId"/> was forfeited due to CPU budget policy so it stops invoking its brain.
        /// </summary>
        void OnSideForfeited(int sideId);

        /// <summary>
        /// Returns 1-based placement ranks indexed by <c>sideId</c> (lower is better; ties share rank).
        /// </summary>
        IReadOnlyList<int> GetPlacements();

        /// <summary>
        /// Computes a deterministic 64-bit state digest for the current tick.
        /// </summary>
        ulong ComputeStateDigest();

        /// <summary>
        /// Reads generic numeric metrics for <paramref name="sideId"/>.
        /// </summary>
        IReadOnlyDictionary<string, double> ReadMetrics(int sideId);

        /// <summary>
        /// Drains any recorded per-side commands emitted during the most recent tick.
        /// </summary>
        IReadOnlyList<RecordedSideCommand> DrainRecordedCommands();

        /// <summary>
        /// Drains any recorded system events emitted during the most recent tick.
        /// </summary>
        IReadOnlyList<RecordedSystemEvent> DrainSystemEvents();
    }
}
