using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Benchmark evaluation track for a contender submission.
    /// </summary>
    public enum BenchmarkTrack
    {
        /// <summary>Single-shot submission evaluated against anchor cohorts.</summary>
        OneShot = 0,

        /// <summary>Iterative champion-challenging league track.</summary>
        Iterative = 1
    }

    /// <summary>
    /// Submission payload format admitted by Valhalla.
    /// </summary>
    public enum SubmissionKind
    {
        /// <summary>Pythonic Einherjar policy DSL source compiled to bytecode.</summary>
        PolicyDsl = 0,

        /// <summary>Pre-compiled managed .NET assembly audited and loaded in isolation.</summary>
        CompiledDll = 1,

        /// <summary>Declarative JSON configuration payload for a registered host brain architecture.</summary>
        ConfigJson = 2
    }

    internal static class ValhallaModelHelpers
    {
        private static readonly IReadOnlyDictionary<string, double> EmptyMetricsInstance =
            new ReadOnlyDictionary<string, double>(new Dictionary<string, double>(0, StringComparer.Ordinal));

        internal static IReadOnlyDictionary<string, double> CopyMetrics(IReadOnlyDictionary<string, double>? metrics)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return EmptyMetricsInstance;
            }

            var copy = new Dictionary<string, double>(metrics.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, double> pair in metrics)
            {
                copy[pair.Key] = pair.Value;
            }
            return new ReadOnlyDictionary<string, double>(copy);
        }

        internal static string RequireNonWhiteSpace(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{paramName} cannot be null or whitespace.", paramName);
            }
            return value;
        }
    }

    /// <summary>
    /// Immutable contender specification submitted for evaluation or champion promotion in a verse.
    /// </summary>
    public sealed class BotCandidateSpec
    {
        /// <summary>Verse identifier this candidate belongs to.</summary>
        public string VerseId { get; }

        /// <summary>Unique bot identifier within the verse.</summary>
        public string BotId { get; }

        /// <summary>Brain architecture identifier (e.g., <c>"policy_dsl"</c>, <c>"dll"</c>).</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy slot identifier within the architecture.</summary>
        public string StrategyId { get; }

        /// <summary>Submission payload kind.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>Lowercase SHA-256 hex digest of the canonical submission payload.</summary>
        public string SourceSha256 { get; }

        /// <summary>Submission payload text or base64/reference content.</summary>
        public string SourcePayload { get; }

        /// <summary>Optional parent incumbent bot identifier this candidate iterates upon.</summary>
        public string? ParentChampionId { get; }

        /// <summary>Optional hypothesis statement describing the intended improvement.</summary>
        public string? Hypothesis { get; }

        /// <summary>Optional author or agent identifier.</summary>
        public string? AuthorAgent { get; }

        /// <summary>Optional ISO-8601 UTC creation timestamp.</summary>
        public string? CreatedUtc { get; }

        /// <summary>Canonical league slot key (<c>"{ArchitectureId}__{StrategyId}"</c>).</summary>
        public string SlotKey => $"{ArchitectureId}__{StrategyId}";

        /// <summary>
        /// Initializes a <see cref="BotCandidateSpec"/>.
        /// </summary>
        public BotCandidateSpec(
            string verseId,
            string botId,
            string architectureId,
            string strategyId,
            SubmissionKind sourceKind,
            string sourceSha256,
            string sourcePayload,
            string? parentChampionId = null,
            string? hypothesis = null,
            string? authorAgent = null,
            string? createdUtc = null)
        {
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            BotId = ValhallaModelHelpers.RequireNonWhiteSpace(botId, nameof(botId));
            ArchitectureId = ValhallaModelHelpers.RequireNonWhiteSpace(architectureId, nameof(architectureId));
            StrategyId = ValhallaModelHelpers.RequireNonWhiteSpace(strategyId, nameof(strategyId));
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256 ?? throw new ArgumentNullException(nameof(sourceSha256));
            SourcePayload = sourcePayload ?? throw new ArgumentNullException(nameof(sourcePayload));
            ParentChampionId = parentChampionId;
            Hypothesis = hypothesis;
            AuthorAgent = authorAgent;
            CreatedUtc = createdUtc;
        }
    }

    /// <summary>
    /// Historical champion entry displaced by a newer promotion in a <see cref="ChampionSlot"/>.
    /// </summary>
    public sealed class ChampionHistoryEntry
    {
        /// <summary>Former champion bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Submission payload kind.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>Lowercase SHA-256 hex digest of the former champion payload.</summary>
        public string SourceSha256 { get; }

        /// <summary>Submission payload.</summary>
        public string SourcePayload { get; }

        /// <summary>ISO-8601 UTC timestamp when this champion was originally promoted.</summary>
        public string PromotedUtc { get; }

        /// <summary>ISO-8601 UTC timestamp when this champion was replaced.</summary>
        public string ReplacedUtc { get; }

        /// <summary>Optional evaluation run identifier that crowned this champion.</summary>
        public string? EvalRunId { get; }

        /// <summary>Conservative score (<c>mu - 3*sigma</c>) at replacement.</summary>
        public double ConservativeScore { get; }

        /// <summary>Elo rating at replacement.</summary>
        public double Elo { get; }

        /// <summary>OpenSkill mean <c>mu</c> at replacement.</summary>
        public double Mu { get; }

        /// <summary>OpenSkill standard deviation <c>sigma</c> at replacement.</summary>
        public double Sigma { get; }

        /// <summary>
        /// Initializes a <see cref="ChampionHistoryEntry"/>.
        /// </summary>
        public ChampionHistoryEntry(
            string botId,
            string architectureId,
            string strategyId,
            SubmissionKind sourceKind,
            string sourceSha256,
            string sourcePayload,
            string promotedUtc,
            string replacedUtc,
            string? evalRunId,
            double conservativeScore,
            double elo,
            double mu,
            double sigma)
        {
            BotId = ValhallaModelHelpers.RequireNonWhiteSpace(botId, nameof(botId));
            ArchitectureId = ValhallaModelHelpers.RequireNonWhiteSpace(architectureId, nameof(architectureId));
            StrategyId = ValhallaModelHelpers.RequireNonWhiteSpace(strategyId, nameof(strategyId));
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256 ?? throw new ArgumentNullException(nameof(sourceSha256));
            SourcePayload = sourcePayload ?? throw new ArgumentNullException(nameof(sourcePayload));
            PromotedUtc = promotedUtc ?? string.Empty;
            ReplacedUtc = replacedUtc ?? string.Empty;
            EvalRunId = evalRunId;
            ConservativeScore = conservativeScore;
            Elo = elo;
            Mu = mu;
            Sigma = sigma;
        }
    }

    /// <summary>
    /// Current reigning champion for one <c>(VerseId, SlotKey)</c> pair plus its promotion history.
    /// </summary>
    public sealed class ChampionSlot
    {
        /// <summary>Verse identifier this slot belongs to.</summary>
        public string VerseId { get; }

        /// <summary>Canonical league slot key (<c>"{ArchitectureId}__{StrategyId}"</c>).</summary>
        public string SlotKey { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Active champion bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Submission payload kind.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>Lowercase SHA-256 hex digest of the champion payload.</summary>
        public string SourceSha256 { get; }

        /// <summary>Submission payload.</summary>
        public string SourcePayload { get; }

        /// <summary>ISO-8601 UTC timestamp of latest promotion.</summary>
        public string PromotedUtc { get; }

        /// <summary>Optional evaluation run identifier that produced current rating.</summary>
        public string? EvalRunId { get; }

        /// <summary>Conservative score (<c>mu - 3*sigma</c>).</summary>
        public double ConservativeScore { get; }

        /// <summary>Elo rating.</summary>
        public double Elo { get; }

        /// <summary>OpenSkill mean <c>mu</c>.</summary>
        public double Mu { get; }

        /// <summary>OpenSkill standard deviation <c>sigma</c>.</summary>
        public double Sigma { get; }

        /// <summary>Ordered history of prior champions in this slot.</summary>
        public IReadOnlyList<ChampionHistoryEntry> History { get; }

        /// <summary>
        /// Initializes a <see cref="ChampionSlot"/>.
        /// </summary>
        public ChampionSlot(
            string verseId,
            string slotKey,
            string architectureId,
            string strategyId,
            string botId,
            SubmissionKind sourceKind,
            string sourceSha256,
            string sourcePayload,
            string promotedUtc,
            string? evalRunId,
            double conservativeScore,
            double elo,
            double mu,
            double sigma,
            IReadOnlyList<ChampionHistoryEntry>? history = null)
        {
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            SlotKey = ValhallaModelHelpers.RequireNonWhiteSpace(slotKey, nameof(slotKey));
            ArchitectureId = ValhallaModelHelpers.RequireNonWhiteSpace(architectureId, nameof(architectureId));
            StrategyId = ValhallaModelHelpers.RequireNonWhiteSpace(strategyId, nameof(strategyId));
            BotId = ValhallaModelHelpers.RequireNonWhiteSpace(botId, nameof(botId));
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256 ?? throw new ArgumentNullException(nameof(sourceSha256));
            SourcePayload = sourcePayload ?? throw new ArgumentNullException(nameof(sourcePayload));
            PromotedUtc = promotedUtc ?? string.Empty;
            EvalRunId = evalRunId;
            ConservativeScore = conservativeScore;
            Elo = elo;
            Mu = mu;
            Sigma = sigma;

            if (history == null || history.Count == 0)
            {
                History = Array.Empty<ChampionHistoryEntry>();
            }
            else
            {
                var copy = new ChampionHistoryEntry[history.Count];
                for (int i = 0; i < history.Count; i++)
                {
                    copy[i] = history[i] ?? throw new ArgumentException($"History[{i}] cannot be null.", nameof(history));
                }
                History = Array.AsReadOnly(copy);
            }
        }
    }

    /// <summary>
    /// Snapshot of all champion slots for one verse.
    /// </summary>
    public sealed class LeagueRosterState
    {
        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Roster schema version.</summary>
        public int SchemaVersion { get; }

        /// <summary>ISO-8601 UTC timestamp when the roster was last updated.</summary>
        public string UpdatedUtc { get; }

        /// <summary>Champion slots keyed by <see cref="ChampionSlot.SlotKey"/>.</summary>
        public IReadOnlyDictionary<string, ChampionSlot> Champions { get; }

        /// <summary>
        /// Initializes a <see cref="LeagueRosterState"/>.
        /// </summary>
        public LeagueRosterState(
            string verseId,
            int schemaVersion,
            string updatedUtc,
            IReadOnlyDictionary<string, ChampionSlot> champions)
        {
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            if (schemaVersion < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(schemaVersion), "SchemaVersion must be >= 1.");
            }
            if (champions == null)
            {
                throw new ArgumentNullException(nameof(champions));
            }
            SchemaVersion = schemaVersion;
            UpdatedUtc = updatedUtc ?? string.Empty;

            var copy = new Dictionary<string, ChampionSlot>(champions.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, ChampionSlot> pair in champions)
            {
                if (pair.Value == null)
                {
                    throw new ArgumentException($"Champion slot '{pair.Key}' cannot be null.", nameof(champions));
                }
                copy[pair.Key] = pair.Value;
            }
            Champions = new ReadOnlyDictionary<string, ChampionSlot>(copy);
        }
    }

    /// <summary>
    /// Recorded hypothesis evaluation outcome linking candidate performance to a verse run.
    /// </summary>
    public sealed class HypothesisRecord
    {
        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Unique hypothesis identifier within the verse.</summary>
        public string HypothesisId { get; }

        /// <summary>ISO-8601 UTC timestamp.</summary>
        public string TimestampUtc { get; }

        /// <summary>Authoring agent or operator identifier.</summary>
        public string AuthorAgent { get; }

        /// <summary>Target slot key.</summary>
        public string SlotKey { get; }

        /// <summary>Evaluated candidate bot identifier.</summary>
        public string CandidateBotId { get; }

        /// <summary>Optional parent champion identifier.</summary>
        public string? ParentChampionId { get; }

        /// <summary>Hypothesis summary.</summary>
        public string Hypothesis { get; }

        /// <summary>Evaluation status (e.g., <c>"DevMeasured"</c>, <c>"EvalPromoted"</c>, <c>"EvalRejected"</c>).</summary>
        public string Status { get; }

        /// <summary>Optional development run identifier.</summary>
        public string? DevRunId { get; }

        /// <summary>Optional held-out evaluation run identifier.</summary>
        public string? EvalRunId { get; }

        /// <summary>Candidate conservative score (<c>mu - 3*sigma</c>).</summary>
        public double CandidateConservativeScore { get; }

        /// <summary>Incumbent conservative score (<c>mu - 3*sigma</c>).</summary>
        public double IncumbentConservativeScore { get; }

        /// <summary>Conservative score difference (<c>CandidateConservativeScore - IncumbentConservativeScore</c>).</summary>
        public double ConservativeLift { get; }

        /// <summary>Candidate Elo rating.</summary>
        public double CandidateElo { get; }

        /// <summary>Incumbent Elo rating.</summary>
        public double IncumbentElo { get; }

        /// <summary>Average CPU milliseconds per decision tick.</summary>
        public double AvgCpuMsPerTick { get; }

        /// <summary>Generic host-reported numeric extension metrics.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>Optional verdict or status explanation.</summary>
        public string? Reason { get; }

        /// <summary>
        /// Initializes a <see cref="HypothesisRecord"/>.
        /// </summary>
        public HypothesisRecord(
            string verseId,
            string hypothesisId,
            string timestampUtc,
            string authorAgent,
            string slotKey,
            string candidateBotId,
            string? parentChampionId,
            string hypothesis,
            string status,
            string? devRunId = null,
            string? evalRunId = null,
            double candidateConservativeScore = 0.0,
            double incumbentConservativeScore = 0.0,
            double conservativeLift = 0.0,
            double candidateElo = 0.0,
            double incumbentElo = 0.0,
            double avgCpuMsPerTick = 0.0,
            IReadOnlyDictionary<string, double>? metrics = null,
            string? reason = null)
        {
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            HypothesisId = ValhallaModelHelpers.RequireNonWhiteSpace(hypothesisId, nameof(hypothesisId));
            TimestampUtc = timestampUtc ?? string.Empty;
            AuthorAgent = authorAgent ?? string.Empty;
            SlotKey = slotKey ?? string.Empty;
            CandidateBotId = candidateBotId ?? string.Empty;
            ParentChampionId = parentChampionId;
            Hypothesis = hypothesis ?? string.Empty;
            Status = status ?? string.Empty;
            DevRunId = devRunId;
            EvalRunId = evalRunId;
            CandidateConservativeScore = candidateConservativeScore;
            IncumbentConservativeScore = incumbentConservativeScore;
            ConservativeLift = conservativeLift;
            CandidateElo = candidateElo;
            IncumbentElo = incumbentElo;
            AvgCpuMsPerTick = avgCpuMsPerTick;
            Metrics = ValhallaModelHelpers.CopyMetrics(metrics);
            Reason = reason;
        }
    }

    /// <summary>
    /// Deterministic promotion decision emitted by <see cref="PromotionGate.Evaluate"/>.
    /// </summary>
    public sealed class PromotionVerdict
    {
        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>True when the candidate cleared all promotion checks.</summary>
        public bool Promoted { get; }

        /// <summary>Target league slot key.</summary>
        public string SlotKey { get; }

        /// <summary>Candidate bot identifier.</summary>
        public string CandidateBotId { get; }

        /// <summary>Incumbent champion bot identifier.</summary>
        public string IncumbentBotId { get; }

        /// <summary>Benchmark suite requested for the gate.</summary>
        public BenchmarkSuite Suite { get; }

        /// <summary>Whether strict CPU budget enforcement held on both gate and run metadata.</summary>
        public bool StrictCpu { get; }

        /// <summary>Minimum required conservative score lift.</summary>
        public double MinLift { get; }

        /// <summary>Candidate conservative score (<c>mu - 3*sigma</c>).</summary>
        public double CandidateConservativeScore { get; }

        /// <summary>Incumbent conservative score (<c>mu - 3*sigma</c>).</summary>
        public double IncumbentConservativeScore { get; }

        /// <summary>Observed conservative score lift.</summary>
        public double ConservativeLift { get; }

        /// <summary>Candidate Elo rating.</summary>
        public double CandidateElo { get; }

        /// <summary>Incumbent Elo rating.</summary>
        public double IncumbentElo { get; }

        /// <summary>Total matches played by candidate in the evaluation run.</summary>
        public int CandidateMatches { get; }

        /// <summary>True if the candidate was disqualified.</summary>
        public bool Disqualified { get; }

        /// <summary>Human-readable promotion or rejection explanation.</summary>
        public string Reason { get; }

        /// <summary>
        /// Initializes a <see cref="PromotionVerdict"/>.
        /// </summary>
        public PromotionVerdict(
            string verseId,
            bool promoted,
            string slotKey,
            string candidateBotId,
            string incumbentBotId,
            BenchmarkSuite suite,
            bool strictCpu,
            double minLift,
            double candidateConservativeScore,
            double incumbentConservativeScore,
            double conservativeLift,
            double candidateElo,
            double incumbentElo,
            int candidateMatches,
            bool disqualified,
            string reason)
        {
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            Promoted = promoted;
            SlotKey = slotKey ?? string.Empty;
            CandidateBotId = candidateBotId ?? string.Empty;
            IncumbentBotId = incumbentBotId ?? string.Empty;
            Suite = suite;
            StrictCpu = strictCpu;
            MinLift = minLift;
            CandidateConservativeScore = candidateConservativeScore;
            IncumbentConservativeScore = incumbentConservativeScore;
            ConservativeLift = conservativeLift;
            CandidateElo = candidateElo;
            IncumbentElo = incumbentElo;
            CandidateMatches = candidateMatches;
            Disqualified = disqualified;
            Reason = reason ?? string.Empty;
        }
    }

    /// <summary>
    /// Ranked contender summary row in a <see cref="BenchmarkRunResult"/>.
    /// </summary>
    public sealed class LeaderboardEntry
    {
        /// <summary>1-based leaderboard rank.</summary>
        public int Rank { get; }

        /// <summary>Bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Elo rating.</summary>
        public double Elo { get; }

        /// <summary>95% confidence interval half-width in Elo points.</summary>
        public double Uncertainty95 { get; }

        /// <summary>OpenSkill mean <c>mu</c>.</summary>
        public double Mu { get; }

        /// <summary>OpenSkill standard deviation <c>sigma</c>.</summary>
        public double Sigma { get; }

        /// <summary>Conservative rating (<c>mu - 3*sigma</c>).</summary>
        public double ConservativeScore { get; }

        /// <summary>Number of matches completed.</summary>
        public int Matches { get; }

        /// <summary>Number of slot appearances across fixtures.</summary>
        public int SlotAppearances { get; }

        /// <summary>Win percentage in <c>[0, 100]</c>.</summary>
        public double WinPct { get; }

        /// <summary>Mean 1-based match placement.</summary>
        public double AvgPlace { get; }

        /// <summary>Mean decision CPU time in milliseconds per tick.</summary>
        public double AvgCpuMsPerTick { get; }

        /// <summary>Maximum single-decision CPU time in milliseconds.</summary>
        public double MaxTickMs { get; }

        /// <summary>Identifier of worst-performing seed.</summary>
        public string WorstSeed { get; }

        /// <summary>Status label (e.g., <c>"OK"</c>, <c>"DQ_CPU"</c>, <c>"FAULT"</c>).</summary>
        public string Status { get; }

        /// <summary>True when disqualified by CPU budget or fault.</summary>
        public bool Disqualified { get; }

        /// <summary>Generic host-reported numeric extension metrics.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>
        /// Initializes a <see cref="LeaderboardEntry"/>.
        /// </summary>
        public LeaderboardEntry(
            int rank,
            string botId,
            string architectureId,
            string strategyId,
            double elo,
            double uncertainty95,
            double mu,
            double sigma,
            double conservativeScore,
            int matches,
            int slotAppearances,
            double winPct,
            double avgPlace,
            double avgCpuMsPerTick,
            double maxTickMs,
            string worstSeed,
            string status,
            bool disqualified,
            IReadOnlyDictionary<string, double>? metrics = null)
        {
            Rank = rank;
            BotId = ValhallaModelHelpers.RequireNonWhiteSpace(botId, nameof(botId));
            ArchitectureId = architectureId ?? string.Empty;
            StrategyId = strategyId ?? string.Empty;
            Elo = elo;
            Uncertainty95 = uncertainty95;
            Mu = mu;
            Sigma = sigma;
            ConservativeScore = conservativeScore;
            Matches = matches;
            SlotAppearances = slotAppearances;
            WinPct = winPct;
            AvgPlace = avgPlace;
            AvgCpuMsPerTick = avgCpuMsPerTick;
            MaxTickMs = maxTickMs;
            WorstSeed = worstSeed ?? string.Empty;
            Status = status ?? string.Empty;
            Disqualified = disqualified;
            Metrics = ValhallaModelHelpers.CopyMetrics(metrics);
        }
    }

    /// <summary>
    /// Provenance and execution configuration metadata for a benchmark run.
    /// </summary>
    public sealed class BenchmarkRunMetadata
    {
        /// <summary>Unique benchmark run identifier within the verse.</summary>
        public string RunId { get; }

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Verse rules revision.</summary>
        public int VerseRev { get; }

        /// <summary>Engine code revision.</summary>
        public string CodeRev { get; }

        /// <summary>Scenario/catalog revision.</summary>
        public string CatalogRev { get; }

        /// <summary>Host determinism class identifier.</summary>
        public string HostClass { get; }

        /// <summary>Benchmark seed suite tier.</summary>
        public BenchmarkSuite Suite { get; }

        /// <summary>Tournament mode label (e.g., <c>"Ffa"</c>, <c>"Squads"</c>).</summary>
        public string Mode { get; }

        /// <summary>Optional scenario filter applied to the suite.</summary>
        public string? ScenarioFilter { get; }

        /// <summary>Number of mirrored slot rotations.</summary>
        public int Mirrors { get; }

        /// <summary>Maximum simulated match duration in seconds.</summary>
        public double MaxSimSeconds { get; }

        /// <summary>Worker thread count used to execute fixtures.</summary>
        public int Threads { get; }

        /// <summary>Total wall-clock elapsed duration in seconds.</summary>
        public double ElapsedSec { get; }

        /// <summary>Throughput in matches per second.</summary>
        public double MatchesPerSec { get; }

        /// <summary>Per-decision CPU budget in milliseconds.</summary>
        public double CpuBudgetMs { get; }

        /// <summary>Whether strict CPU disqualification was enforced.</summary>
        public bool StrictCpu { get; }

        /// <summary>ISO-8601 UTC completion timestamp.</summary>
        public string TimestampUtc { get; }

        /// <summary>
        /// Initializes a <see cref="BenchmarkRunMetadata"/>.
        /// </summary>
        public BenchmarkRunMetadata(
            string runId,
            string verseId,
            int verseRev,
            string codeRev,
            string catalogRev,
            string hostClass,
            BenchmarkSuite suite,
            string mode,
            string? scenarioFilter,
            int mirrors,
            double maxSimSeconds,
            int threads,
            double elapsedSec,
            double matchesPerSec,
            double cpuBudgetMs,
            bool strictCpu,
            string timestampUtc)
        {
            RunId = ValhallaModelHelpers.RequireNonWhiteSpace(runId, nameof(runId));
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            VerseRev = verseRev;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            HostClass = ValhallaModelHelpers.RequireNonWhiteSpace(hostClass, nameof(hostClass));
            Suite = suite;
            Mode = mode ?? string.Empty;
            ScenarioFilter = scenarioFilter;
            Mirrors = mirrors;
            MaxSimSeconds = maxSimSeconds;
            Threads = threads;
            ElapsedSec = elapsedSec;
            MatchesPerSec = matchesPerSec;
            CpuBudgetMs = cpuBudgetMs;
            StrictCpu = strictCpu;
            TimestampUtc = timestampUtc ?? string.Empty;
        }
    }

    /// <summary>
    /// Per-slot per-fixture telemetry row including pre/post OpenSkill ratings and generic metrics.
    /// </summary>
    public sealed class MatchSlotTelemetryRow
    {
        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Run identifier.</summary>
        public string RunId { get; }

        /// <summary>0-based fixture index.</summary>
        public int FixtureIndex { get; }

        /// <summary>Scenario identifier.</summary>
        public string ScenarioId { get; }

        /// <summary>Deterministic simulation seed.</summary>
        public int Seed { get; }

        /// <summary>Contender slots per squad.</summary>
        public int SquadSize { get; }

        /// <summary>Scenario variant tag.</summary>
        public string VariantTag { get; }

        /// <summary>0-based contender slot identifier.</summary>
        public int SlotId { get; }

        /// <summary>Bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy identifier.</summary>
        public string StrategyId { get; }

        /// <summary>1-based finish rank.</summary>
        public int Rank { get; }

        /// <summary>True if disqualified in this match.</summary>
        public bool Disqualified { get; }

        /// <summary>True if an exception faulted this slot.</summary>
        public bool Faulted { get; }

        /// <summary>Total metered decision calls.</summary>
        public long DecisionCalls { get; }

        /// <summary>Mean decision CPU time in milliseconds per tick.</summary>
        public double AvgCpuMsPerTick { get; }

        /// <summary>Maximum single-decision CPU time in milliseconds.</summary>
        public double MaxDecisionMs { get; }

        /// <summary>Pre-match OpenSkill <c>mu</c>.</summary>
        public double PreMu { get; }

        /// <summary>Pre-match OpenSkill <c>sigma</c>.</summary>
        public double PreSigma { get; }

        /// <summary>Post-match OpenSkill <c>mu</c>.</summary>
        public double PostMu { get; }

        /// <summary>Post-match OpenSkill <c>sigma</c>.</summary>
        public double PostSigma { get; }

        /// <summary>Generic host-reported numeric extension metrics.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>
        /// Initializes a <see cref="MatchSlotTelemetryRow"/>.
        /// </summary>
        public MatchSlotTelemetryRow(
            string verseId,
            string runId,
            int fixtureIndex,
            string scenarioId,
            int seed,
            int squadSize,
            string variantTag,
            int slotId,
            string botId,
            string architectureId,
            string strategyId,
            int rank,
            bool disqualified,
            bool faulted,
            long decisionCalls,
            double avgCpuMsPerTick,
            double maxDecisionMs,
            double preMu,
            double preSigma,
            double postMu,
            double postSigma,
            IReadOnlyDictionary<string, double>? metrics = null)
        {
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            RunId = ValhallaModelHelpers.RequireNonWhiteSpace(runId, nameof(runId));
            FixtureIndex = fixtureIndex;
            ScenarioId = scenarioId ?? string.Empty;
            Seed = seed;
            SquadSize = squadSize;
            VariantTag = variantTag ?? string.Empty;
            SlotId = slotId;
            BotId = botId ?? string.Empty;
            ArchitectureId = architectureId ?? string.Empty;
            StrategyId = strategyId ?? string.Empty;
            Rank = rank;
            Disqualified = disqualified;
            Faulted = faulted;
            DecisionCalls = decisionCalls;
            AvgCpuMsPerTick = avgCpuMsPerTick;
            MaxDecisionMs = maxDecisionMs;
            PreMu = preMu;
            PreSigma = preSigma;
            PostMu = postMu;
            PostSigma = postSigma;
            Metrics = ValhallaModelHelpers.CopyMetrics(metrics);
        }
    }

    /// <summary>
    /// Complete output of a benchmark run including metadata, leaderboard, fixtures, warnings, and slot telemetry.
    /// </summary>
    public sealed class BenchmarkRunResult
    {
        /// <summary>Run provenance and execution parameters.</summary>
        public BenchmarkRunMetadata Metadata { get; }

        /// <summary>Ranked contender leaderboard.</summary>
        public IReadOnlyList<LeaderboardEntry> Leaderboard { get; }

        /// <summary>Executed fixture results.</summary>
        public IReadOnlyList<MatchFixtureResult> Fixtures { get; }

        /// <summary>Diagnostic warnings emitted during the run.</summary>
        public IReadOnlyList<string> Warnings { get; }

        /// <summary>Per-slot telemetry rows across executed fixtures.</summary>
        public IReadOnlyList<MatchSlotTelemetryRow> MatchTelemetryRows { get; }

        /// <summary>
        /// Initializes a <see cref="BenchmarkRunResult"/>.
        /// </summary>
        public BenchmarkRunResult(
            BenchmarkRunMetadata metadata,
            IReadOnlyList<LeaderboardEntry> leaderboard,
            IReadOnlyList<MatchFixtureResult> fixtures,
            IReadOnlyList<string>? warnings = null,
            IReadOnlyList<MatchSlotTelemetryRow>? matchTelemetryRows = null)
        {
            Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
            Leaderboard = leaderboard ?? throw new ArgumentNullException(nameof(leaderboard));
            Fixtures = fixtures ?? throw new ArgumentNullException(nameof(fixtures));
            Warnings = warnings ?? Array.Empty<string>();
            MatchTelemetryRows = matchTelemetryRows ?? Array.Empty<MatchSlotTelemetryRow>();
        }
    }

    /// <summary>
    /// Summary report emitted for a benchmarked external submission.
    /// </summary>
    public sealed class BenchmarkSubmissionReport
    {
        /// <summary>Unique submission identifier within the verse.</summary>
        public string SubmissionId { get; }

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>Submitted bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Submission benchmark track.</summary>
        public BenchmarkTrack Track { get; }

        /// <summary>Submission payload format.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>Lowercase SHA-256 hex digest of the submission payload.</summary>
        public string SourceSha256 { get; }

        /// <summary>Benchmark suite tier executed.</summary>
        public BenchmarkSuite Suite { get; }

        /// <summary>ISO-8601 UTC submission evaluation timestamp.</summary>
        public string TimestampUtc { get; }

        /// <summary>Elo rating achieved.</summary>
        public double Elo { get; }

        /// <summary>95% confidence interval half-width in Elo points.</summary>
        public double Uncertainty95 { get; }

        /// <summary>OpenSkill mean <c>mu</c>.</summary>
        public double Mu { get; }

        /// <summary>OpenSkill standard deviation <c>sigma</c>.</summary>
        public double Sigma { get; }

        /// <summary>Conservative rating (<c>mu - 3*sigma</c>).</summary>
        public double ConservativeScore { get; }

        /// <summary>1-based leaderboard rank among competitors.</summary>
        public int Rank { get; }

        /// <summary>Total number of competitors in the benchmark cohort.</summary>
        public int TotalCompetitors { get; }

        /// <summary>Win percentage in <c>[0, 100]</c>.</summary>
        public double WinPct { get; }

        /// <summary>Mean 1-based match placement.</summary>
        public double AvgPlace { get; }

        /// <summary>Mean decision CPU time in milliseconds per tick.</summary>
        public double AvgCpuMsPerTick { get; }

        /// <summary>Maximum single-decision CPU time in milliseconds.</summary>
        public double MaxTickMs { get; }

        /// <summary>True if disqualified by CPU budget or fault.</summary>
        public bool Disqualified { get; }

        /// <summary>Status label.</summary>
        public string Status { get; }

        /// <summary>Generic host-reported numeric extension metrics.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>Anchor cohort bot identifiers evaluated against.</summary>
        public IReadOnlyList<string> AnchorBots { get; }

        /// <summary>
        /// Initializes a <see cref="BenchmarkSubmissionReport"/>.
        /// </summary>
        public BenchmarkSubmissionReport(
            string submissionId,
            string verseId,
            string botId,
            string architectureId,
            string strategyId,
            BenchmarkTrack track,
            SubmissionKind sourceKind,
            string sourceSha256,
            BenchmarkSuite suite,
            string timestampUtc,
            double elo,
            double uncertainty95,
            double mu,
            double sigma,
            double conservativeScore,
            int rank,
            int totalCompetitors,
            double winPct,
            double avgPlace,
            double avgCpuMsPerTick,
            double maxTickMs,
            bool disqualified,
            string status,
            IReadOnlyDictionary<string, double>? metrics = null,
            IReadOnlyList<string>? anchorBots = null)
        {
            SubmissionId = ValhallaModelHelpers.RequireNonWhiteSpace(submissionId, nameof(submissionId));
            VerseId = ValhallaModelHelpers.RequireNonWhiteSpace(verseId, nameof(verseId));
            BotId = ValhallaModelHelpers.RequireNonWhiteSpace(botId, nameof(botId));
            ArchitectureId = architectureId ?? string.Empty;
            StrategyId = strategyId ?? string.Empty;
            Track = track;
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256 ?? throw new ArgumentNullException(nameof(sourceSha256));
            Suite = suite;
            TimestampUtc = timestampUtc ?? string.Empty;
            Elo = elo;
            Uncertainty95 = uncertainty95;
            Mu = mu;
            Sigma = sigma;
            ConservativeScore = conservativeScore;
            Rank = rank;
            TotalCompetitors = totalCompetitors;
            WinPct = winPct;
            AvgPlace = avgPlace;
            AvgCpuMsPerTick = avgCpuMsPerTick;
            MaxTickMs = maxTickMs;
            Disqualified = disqualified;
            Status = status ?? string.Empty;
            Metrics = ValhallaModelHelpers.CopyMetrics(metrics);
            AnchorBots = anchorBots ?? Array.Empty<string>();
        }
    }
}
