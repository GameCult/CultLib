using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Benchmark evaluation track tier.
    /// </summary>
    public enum BenchmarkTrack
    {
        /// <summary>Fast smoke-check track.</summary>
        Quick = 0,

        /// <summary>Development iteration track.</summary>
        Dev = 1,

        /// <summary>Held-out promotion evaluation track.</summary>
        Eval = 2
    }

    /// <summary>
    /// Supported submission artifact kind for a Valhalla competitor.
    /// </summary>
    public enum SubmissionKind
    {
        /// <summary>Einherjar Pythonic Policy DSL source/bytecode.</summary>
        PolicyDsl = 0,

        // Discriminant 1 is intentionally retired and never reused so persisted records fail closed.

        /// <summary>Built-in reference brain registered by the host.</summary>
        BuiltIn = 2
    }

    /// <summary>
    /// Run-level status classification for a competitor in a tournament.
    /// </summary>
    public enum CompetitorStatus
    {
        /// <summary>All matches ran within CPU budget with at least one metered decision.</summary>
        Ok = 0,

        /// <summary>Average CPU decision time exceeded budget under <see cref="CpuBudgetPolicy.Advisory"/>.</summary>
        CpuBudgetExceeded = 1,

        /// <summary>Disqualified or forfeited due to CPU budget enforcement.</summary>
        DisqualifiedCpu = 2,

        /// <summary>Raised an unhandled exception in at least one fixture.</summary>
        Faulted = 3,

        /// <summary>Produced zero metered decision calls across the run.</summary>
        NoDecisions = 4
    }

    /// <summary>
    /// Metadata describing a registered competitor participating in a Valhalla tournament.
    /// </summary>
    public sealed class BotEntryMeta
    {
        /// <summary>Architecture identifier (e.g., <c>"pythonic-dsl"</c>, <c>"utility-ai"</c>).</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy line identifier (e.g., <c>"kiter"</c>, <c>"brawler"</c>).</summary>
        public string StrategyId { get; }

        /// <summary>Submission artifact kind.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>64-character lowercase SHA-256 hex digest of the submission payload.</summary>
        public string SourceSha256 { get; }

        /// <summary>Optional canonical ontology schema digest associated with this competitor (e.g., from <c>PolicySubmissionResult.OntologyDigest</c>).</summary>
        public string? OntologyDigest { get; }

        /// <summary>
        /// Initializes a <see cref="BotEntryMeta"/>.
        /// </summary>
        public BotEntryMeta(
            string architectureId,
            string strategyId,
            SubmissionKind sourceKind,
            string sourceSha256,
            string? ontologyDigest = null)
        {
            if (string.IsNullOrWhiteSpace(architectureId))
            {
                throw new ArgumentException("ArchitectureId cannot be null or whitespace.", nameof(architectureId));
            }
            if (string.IsNullOrWhiteSpace(strategyId))
            {
                throw new ArgumentException("StrategyId cannot be null or whitespace.", nameof(strategyId));
            }
            if (!Enum.IsDefined(typeof(SubmissionKind), sourceKind))
            {
                throw new ArgumentOutOfRangeException(nameof(sourceKind), "Invalid SubmissionKind.");
            }
            if (!ValhallaReplayEnvelope.IsValidSha256Hex(sourceSha256))
            {
                throw new ArgumentException("SourceSha256 must be a 64-character lowercase SHA-256 hex digest.", nameof(sourceSha256));
            }
            if (!string.IsNullOrEmpty(ontologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }

            ArchitectureId = architectureId;
            StrategyId = strategyId;
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256;
            OntologyDigest = string.IsNullOrEmpty(ontologyDigest) ? null : ontologyDigest;
        }

        /// <summary>
        /// Computes the canonical 64-hex lowercase SHA-256 hash for a built-in brain identifier.
        /// </summary>
        public static string ComputeBuiltInHash(string builtInId)
        {
            if (string.IsNullOrWhiteSpace(builtInId))
            {
                throw new ArgumentException("BuiltInId cannot be null or whitespace.", nameof(builtInId));
            }
            return ComputeUtf8Sha256Hex("builtin:" + builtInId);
        }

        /// <summary>
        /// Computes the canonical 64-hex lowercase SHA-256 hash over UTF-8 bytes of a Policy DSL source payload.
        /// </summary>
        public static string ComputePolicyDslHash(string policyDslSource)
        {
            if (string.IsNullOrWhiteSpace(policyDslSource))
            {
                throw new ArgumentException("PolicyDslSource cannot be null or whitespace.", nameof(policyDslSource));
            }
            return ComputeUtf8Sha256Hex(policyDslSource);
        }

        internal static string ComputeUtf8Sha256Hex(string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            using var sha = SHA256.Create();
            byte[] digest = sha.ComputeHash(utf8);
            var sb = new StringBuilder(64);
            for (int i = 0; i < digest.Length; i++)
            {
                sb.Append(digest[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Durable candidate bot specification stored in an <see cref="IValhallaStore"/>.
    /// </summary>
    public sealed class BotCandidateSpec
    {
        /// <summary>Canonical bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy line identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Submission artifact kind.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>64-character lowercase SHA-256 hex digest.</summary>
        public string SourceSha256 { get; }

        /// <summary>Optional Policy DSL source payload (required when <see cref="SourceKind"/> is <see cref="SubmissionKind.PolicyDsl"/>).</summary>
        public string? PolicyDslSource { get; }

        /// <summary>Human-readable candidate notes.</summary>
        public string Notes { get; }

        /// <summary>Caller-supplied UTC creation timestamp.</summary>
        public DateTimeOffset CreatedUtc { get; }

        /// <summary>Optional canonical ontology schema digest bound to this candidate (e.g., from <c>PolicySubmissionResult.OntologyDigest</c>).</summary>
        public string? OntologyDigest { get; }

        /// <summary>
        /// Initializes a <see cref="BotCandidateSpec"/>.
        /// </summary>
        public BotCandidateSpec(
            string botId,
            string verseId,
            string leagueId,
            string architectureId,
            string strategyId,
            SubmissionKind sourceKind,
            string sourceSha256,
            DateTimeOffset createdUtc,
            string? policyDslSource = null,
            string notes = "",
            string? ontologyDigest = null)
        {
            if (string.IsNullOrWhiteSpace(botId)) throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            if (string.IsNullOrWhiteSpace(architectureId)) throw new ArgumentException("ArchitectureId cannot be null or whitespace.", nameof(architectureId));
            if (string.IsNullOrWhiteSpace(strategyId)) throw new ArgumentException("StrategyId cannot be null or whitespace.", nameof(strategyId));
            if (!Enum.IsDefined(typeof(SubmissionKind), sourceKind)) throw new ArgumentOutOfRangeException(nameof(sourceKind));
            if (!ValhallaReplayEnvelope.IsValidSha256Hex(sourceSha256))
            {
                throw new ArgumentException("SourceSha256 must be a 64-character lowercase SHA-256 hex digest.", nameof(sourceSha256));
            }
            if (!string.IsNullOrEmpty(ontologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }
            if (sourceKind == SubmissionKind.PolicyDsl)
            {
                if (string.IsNullOrWhiteSpace(policyDslSource))
                {
                    throw new ArgumentException("PolicyDslSource is required for SubmissionKind.PolicyDsl.", nameof(policyDslSource));
                }
                string computed = BotEntryMeta.ComputePolicyDslHash(policyDslSource!);
                if (!string.Equals(computed, sourceSha256, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"PolicyDslSource SHA-256 '{computed}' does not match SourceSha256 '{sourceSha256}'.", nameof(sourceSha256));
                }
            }

            BotId = botId;
            VerseId = verseId;
            LeagueId = leagueId;
            ArchitectureId = architectureId;
            StrategyId = strategyId;
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256;
            CreatedUtc = createdUtc;
            PolicyDslSource = policyDslSource;
            Notes = notes ?? string.Empty;
            OntologyDigest = string.IsNullOrEmpty(ontologyDigest) ? null : ontologyDigest;
        }
    }

    /// <summary>
    /// Historical promotion entry recorded on a <see cref="ChampionSlot"/>.
    /// </summary>
    public sealed class ChampionHistoryEntry
    {
        /// <summary>1-based monotonic sequence within the champion slot history.</summary>
        public int Sequence { get; }

        /// <summary>UTC timestamp when this champion was promoted.</summary>
        public DateTimeOffset PromotedUtc { get; }

        /// <summary>UTC timestamp when this champion was replaced, or null if still active.</summary>
        public DateTimeOffset? ReplacedUtc { get; }

        /// <summary>Bot identifier of the promoted champion.</summary>
        public string BotId { get; }

        /// <summary>Evaluation run identifier that justified promotion.</summary>
        public string EvalRunId { get; }

        /// <summary>64-hex lowercase SHA-256 submission digest.</summary>
        public string SourceSha256 { get; }

        /// <summary>Conservative skill score at promotion.</summary>
        public double ConservativeScore { get; }

        /// <summary>Elo rating at promotion.</summary>
        public double Elo { get; }

        /// <summary>OpenSkill mean <c>mu</c> at promotion.</summary>
        public double Mu { get; }

        /// <summary>OpenSkill standard deviation <c>sigma</c> at promotion.</summary>
        public double Sigma { get; }

        /// <summary>
        /// Initializes a <see cref="ChampionHistoryEntry"/>.
        /// </summary>
        public ChampionHistoryEntry(
            int sequence,
            DateTimeOffset promotedUtc,
            DateTimeOffset? replacedUtc,
            string botId,
            string evalRunId,
            string sourceSha256,
            double conservativeScore,
            double elo,
            double mu,
            double sigma)
        {
            if (sequence < 1) throw new ArgumentOutOfRangeException(nameof(sequence), "Sequence must be >= 1.");
            if (string.IsNullOrWhiteSpace(botId)) throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            if (string.IsNullOrWhiteSpace(evalRunId)) throw new ArgumentException("EvalRunId cannot be null or whitespace.", nameof(evalRunId));
            if (!ValhallaReplayEnvelope.IsValidSha256Hex(sourceSha256))
            {
                throw new ArgumentException("SourceSha256 must be a 64-character lowercase SHA-256 hex digest.", nameof(sourceSha256));
            }
            if (!double.IsFinite(conservativeScore) || !double.IsFinite(elo) || !double.IsFinite(mu) || !double.IsFinite(sigma) || sigma <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(sigma), "ChampionHistoryEntry scores must be finite with positive sigma.");
            }
            if (Math.Abs(conservativeScore - (mu - 3.0 * sigma)) > 1e-6)
            {
                throw new ArgumentException(
                    $"ConservativeScore ({conservativeScore}) must match Mu - 3 * Sigma ({mu - 3.0 * sigma}).",
                    nameof(conservativeScore));
            }
            Sequence = sequence;
            PromotedUtc = promotedUtc;
            ReplacedUtc = replacedUtc;
            BotId = botId;
            EvalRunId = evalRunId;
            SourceSha256 = sourceSha256;
            ConservativeScore = conservativeScore;
            Elo = elo;
            Mu = mu;
            Sigma = sigma;
        }
    }

    /// <summary>
    /// Active incumbent champion slot for a <c>(VerseId, LeagueId, ArchitectureId, StrategyId)</c> lineage.
    /// </summary>
    public sealed class ChampionSlot
    {
        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy line identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Derived lineage slot key (<c>ArchitectureId::StrategyId</c>).</summary>
        public string SlotKey { get; }

        /// <summary>Current champion bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Host determinism class under which the champion was evaluated.</summary>
        public HostDeterminismClass HostClass { get; }

        /// <summary>Verse rules revision at promotion.</summary>
        public int VerseRev { get; }

        /// <summary>Code revision at promotion.</summary>
        public string CodeRev { get; }

        /// <summary>Catalog revision at promotion.</summary>
        public string CatalogRev { get; }

        /// <summary>Ontology schema digest at promotion.</summary>
        public string OntologyDigest { get; }

        /// <summary>64-hex lowercase SHA-256 submission digest of the active champion.</summary>
        public string SourceSha256 { get; }

        /// <summary>UTC timestamp when the active champion was promoted or seeded.</summary>
        public DateTimeOffset PromotedUtc { get; }

        /// <summary>Evaluation run identifier (empty for an unrated baseline seed).</summary>
        public string EvalRunId { get; }

        /// <summary>Current conservative skill score (<c>mu - 3 * sigma</c>).</summary>
        public double ConservativeScore { get; }

        /// <summary>Current Elo rating.</summary>
        public double Elo { get; }

        /// <summary>Current OpenSkill mean <c>mu</c>.</summary>
        public double Mu { get; }

        /// <summary>Current OpenSkill standard deviation <c>sigma</c>.</summary>
        public double Sigma { get; }

        /// <summary>Ordered promotion history for this lineage slot.</summary>
        public IReadOnlyList<ChampionHistoryEntry> History { get; }

        /// <summary>
        /// Derives the canonical <see cref="SlotKey"/> from <paramref name="architectureId"/> and <paramref name="strategyId"/>.
        /// </summary>
        public static string DeriveSlotKey(string architectureId, string strategyId)
            => $"{architectureId}::{strategyId}";

        /// <summary>
        /// Initializes a <see cref="ChampionSlot"/>.
        /// </summary>
        public ChampionSlot(
            string verseId,
            string leagueId,
            string architectureId,
            string strategyId,
            string botId,
            HostDeterminismClass hostClass,
            int verseRev,
            string codeRev,
            string catalogRev,
            string ontologyDigest,
            string sourceSha256,
            DateTimeOffset promotedUtc,
            string evalRunId,
            double conservativeScore,
            double elo,
            double mu,
            double sigma,
            IReadOnlyList<ChampionHistoryEntry>? history = null)
        {
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            if (string.IsNullOrWhiteSpace(architectureId)) throw new ArgumentException("ArchitectureId cannot be null or whitespace.", nameof(architectureId));
            if (string.IsNullOrWhiteSpace(strategyId)) throw new ArgumentException("StrategyId cannot be null or whitespace.", nameof(strategyId));
            if (string.IsNullOrWhiteSpace(botId)) throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            if (hostClass == null) throw new ArgumentNullException(nameof(hostClass));
            if (verseRev < 0) throw new ArgumentOutOfRangeException(nameof(verseRev));
            if (!ValhallaReplayEnvelope.IsValidSha256Hex(sourceSha256))
            {
                throw new ArgumentException("SourceSha256 must be a 64-character lowercase SHA-256 hex digest.", nameof(sourceSha256));
            }
            if (!string.IsNullOrEmpty(ontologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }
            if (!double.IsFinite(conservativeScore) || !double.IsFinite(elo) || !double.IsFinite(mu) || !double.IsFinite(sigma) || sigma <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(sigma), "ChampionSlot scores must be finite with positive sigma.");
            }
            if (Math.Abs(conservativeScore - (mu - 3.0 * sigma)) > 1e-6)
            {
                throw new ArgumentException(
                    $"ConservativeScore ({conservativeScore}) must match Mu - 3 * Sigma ({mu - 3.0 * sigma}).",
                    nameof(conservativeScore));
            }

            VerseId = verseId;
            LeagueId = leagueId;
            ArchitectureId = architectureId;
            StrategyId = strategyId;
            SlotKey = DeriveSlotKey(architectureId, strategyId);
            BotId = botId;
            HostClass = hostClass;
            VerseRev = verseRev;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            OntologyDigest = ontologyDigest ?? string.Empty;
            SourceSha256 = sourceSha256;
            PromotedUtc = promotedUtc;
            EvalRunId = evalRunId ?? string.Empty;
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
                int prevSequence = 0;
                for (int i = 0; i < copy.Length; i++)
                {
                    ChampionHistoryEntry entry = history[i] ?? throw new ArgumentException("History cannot contain null entries.", nameof(history));
                    if (entry.Sequence <= prevSequence)
                    {
                        throw new ArgumentException(
                            $"History entries must have strictly increasing unique Sequence (entry[{i}].Sequence={entry.Sequence} <= {prevSequence}).",
                            nameof(history));
                    }
                    prevSequence = entry.Sequence;
                    copy[i] = entry;
                }
                History = copy;
            }
        }
    }

    /// <summary>
    /// Durable hypothesis record linking an experiment to a candidate/incumbent evaluation.
    /// </summary>
    public sealed class HypothesisRecord
    {
        /// <summary>Unique hypothesis identifier within the verse/league.</summary>
        public string HypothesisId { get; }

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Caller-supplied UTC creation timestamp.</summary>
        public DateTimeOffset CreatedUtc { get; }

        /// <summary>Short hypothesis title.</summary>
        public string Title { get; }

        /// <summary>Hypothesis rationale or change summary.</summary>
        public string Summary { get; }

        /// <summary>Candidate bot identifier tested by this hypothesis.</summary>
        public string CandidateBotId { get; }

        /// <summary>Incumbent bot identifier compared against, if any.</summary>
        public string? IncumbentBotId { get; }

        /// <summary>Evaluation run identifier, if executed.</summary>
        public string? EvalRunId { get; }

        /// <summary>Promotion verdict acceptance flag, if evaluated.</summary>
        public bool? Accepted { get; }

        /// <summary>Verdict explanation or rejection reason summary.</summary>
        public string VerdictReason { get; }

        /// <summary>
        /// Initializes a <see cref="HypothesisRecord"/>.
        /// </summary>
        public HypothesisRecord(
            string hypothesisId,
            string verseId,
            string leagueId,
            DateTimeOffset createdUtc,
            string title,
            string summary,
            string candidateBotId,
            string? incumbentBotId = null,
            string? evalRunId = null,
            bool? accepted = null,
            string verdictReason = "")
        {
            if (string.IsNullOrWhiteSpace(hypothesisId)) throw new ArgumentException("HypothesisId cannot be null or whitespace.", nameof(hypothesisId));
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title cannot be null or whitespace.", nameof(title));
            if (string.IsNullOrWhiteSpace(candidateBotId)) throw new ArgumentException("CandidateBotId cannot be null or whitespace.", nameof(candidateBotId));

            HypothesisId = hypothesisId;
            VerseId = verseId;
            LeagueId = leagueId;
            CreatedUtc = createdUtc;
            Title = title;
            Summary = summary ?? string.Empty;
            CandidateBotId = candidateBotId;
            IncumbentBotId = string.IsNullOrWhiteSpace(incumbentBotId) ? null : incumbentBotId;
            EvalRunId = string.IsNullOrWhiteSpace(evalRunId) ? null : evalRunId;
            Accepted = accepted;
            VerdictReason = verdictReason ?? string.Empty;
        }
    }

    /// <summary>
    /// Snapshot of all durable champions, candidates, and hypotheses for a verse and league.
    /// </summary>
    public sealed class LeagueRosterState
    {
        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Active champion slots.</summary>
        public IReadOnlyList<ChampionSlot> Champions { get; }

        /// <summary>Registered candidate bots.</summary>
        public IReadOnlyList<BotCandidateSpec> Candidates { get; }

        /// <summary>Recorded hypotheses.</summary>
        public IReadOnlyList<HypothesisRecord> Hypotheses { get; }

        /// <summary>
        /// Initializes a <see cref="LeagueRosterState"/>.
        /// </summary>
        public LeagueRosterState(
            string verseId,
            string leagueId,
            IReadOnlyList<ChampionSlot> champions,
            IReadOnlyList<BotCandidateSpec> candidates,
            IReadOnlyList<HypothesisRecord> hypotheses)
        {
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            VerseId = verseId;
            LeagueId = leagueId;
            Champions = champions ?? throw new ArgumentNullException(nameof(champions));
            Candidates = candidates ?? throw new ArgumentNullException(nameof(candidates));
            Hypotheses = hypotheses ?? throw new ArgumentNullException(nameof(hypotheses));
        }
    }

    /// <summary>
    /// Aggregated per-bot leaderboard entry produced by <see cref="ValhallaTournamentRunner"/>.
    /// </summary>
    public sealed class LeaderboardEntry
    {
        /// <summary>Bot identifier.</summary>
        public string BotId { get; }

        /// <summary>Architecture identifier.</summary>
        public string ArchitectureId { get; }

        /// <summary>Strategy line identifier.</summary>
        public string StrategyId { get; }

        /// <summary>Submission artifact kind.</summary>
        public SubmissionKind SourceKind { get; }

        /// <summary>64-hex lowercase SHA-256 submission digest.</summary>
        public string SourceSha256 { get; }

        /// <summary>Run-level status classification.</summary>
        public CompetitorStatus Status { get; }

        /// <summary>Total side appearances across scheduled fixtures.</summary>
        public int Matches { get; }

        /// <summary>Sole-first-place finishes in completed/timeout fixtures.</summary>
        public int Wins { get; }

        /// <summary>Non-first-place finishes in completed/timeout fixtures.</summary>
        public int Losses { get; }

        /// <summary>Tied-first-place finishes in completed/timeout fixtures.</summary>
        public int Draws { get; }

        /// <summary>Number of side appearances marked disqualified.</summary>
        public int Disqualified { get; }

        /// <summary>Number of side appearances that faulted.</summary>
        public int Faulted { get; }

        /// <summary>Total metered decision calls across all appearances.</summary>
        public long DecisionCalls { get; }

        /// <summary>Mean decision duration in milliseconds across all decision calls.</summary>
        public double AvgCpuMs { get; }

        /// <summary>Maximum single-decision duration in milliseconds.</summary>
        public double MaxCpuMs { get; }

        /// <summary>Conservative OpenSkill score (<c>mu - 3 * sigma</c>).</summary>
        public double ConservativeScore { get; }

        /// <summary>Anchor-normalized Elo rating.</summary>
        public double Elo { get; }

        /// <summary>OpenSkill mean <c>mu</c>.</summary>
        public double Mu { get; }

        /// <summary>OpenSkill standard deviation <c>sigma</c>.</summary>
        public double Sigma { get; }

        /// <summary>Match counts partitioned by <see cref="SideSpec.RoleId"/>.</summary>
        public IReadOnlyDictionary<string, int> RoleCounts { get; }

        /// <summary>Mean host-reported numeric metrics across appearances.</summary>
        public IReadOnlyDictionary<string, double> Metrics { get; }

        /// <summary>Optional canonical ontology schema digest associated with this competitor.</summary>
        public string? OntologyDigest { get; }

        /// <summary>
        /// Initializes a <see cref="LeaderboardEntry"/>.
        /// </summary>
        public LeaderboardEntry(
            string botId,
            string architectureId,
            string strategyId,
            SubmissionKind sourceKind,
            string sourceSha256,
            CompetitorStatus status,
            int matches,
            int wins,
            int losses,
            int draws,
            int disqualified,
            int faulted,
            long decisionCalls,
            double avgCpuMs,
            double maxCpuMs,
            double conservativeScore,
            double elo,
            double mu,
            double sigma,
            IReadOnlyDictionary<string, int> roleCounts,
            IReadOnlyDictionary<string, double> metrics,
            string? ontologyDigest = null)
        {
            if (!Enum.IsDefined(typeof(SubmissionKind), sourceKind))
            {
                throw new ArgumentOutOfRangeException(nameof(sourceKind), "Invalid SubmissionKind.");
            }
            if (!string.IsNullOrEmpty(ontologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }
            BotId = botId ?? string.Empty;
            ArchitectureId = architectureId ?? string.Empty;
            StrategyId = strategyId ?? string.Empty;
            SourceKind = sourceKind;
            SourceSha256 = sourceSha256 ?? string.Empty;
            Status = status;
            Matches = matches;
            Wins = wins;
            Losses = losses;
            Draws = draws;
            Disqualified = disqualified;
            Faulted = faulted;
            DecisionCalls = decisionCalls;
            AvgCpuMs = avgCpuMs;
            MaxCpuMs = maxCpuMs;
            ConservativeScore = conservativeScore;
            Elo = elo;
            Mu = mu;
            Sigma = sigma;
            RoleCounts = roleCounts ?? throw new ArgumentNullException(nameof(roleCounts));
            Metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            OntologyDigest = string.IsNullOrEmpty(ontologyDigest) ? null : ontologyDigest;
        }
    }

    /// <summary>
    /// Promotion gate decision produced by <see cref="PromotionGate.Evaluate"/>.
    /// </summary>
    public sealed class PromotionVerdict
    {
        /// <summary>True when all promotion criteria passed.</summary>
        public bool Accepted { get; }

        /// <summary>Ordered failure reasons (empty when <see cref="Accepted"/> is true).</summary>
        public IReadOnlyList<string> Reasons { get; }

        /// <summary>Candidate conservative score minus incumbent conservative score (or candidate score when no incumbent).</summary>
        public double ConservativeLift { get; }

        /// <summary>Candidate leaderboard entry, if found.</summary>
        public LeaderboardEntry? CandidateEntry { get; }

        /// <summary>Incumbent leaderboard entry, if applicable and found.</summary>
        public LeaderboardEntry? IncumbentEntry { get; }

        /// <summary>Candidate bot identifier.</summary>
        public string CandidateBotId { get; }

        /// <summary>Incumbent bot identifier, if any.</summary>
        public string? IncumbentBotId { get; }

        /// <summary>
        /// Initializes a <see cref="PromotionVerdict"/>.
        /// </summary>
        public PromotionVerdict(
            bool accepted,
            IReadOnlyList<string> reasons,
            double conservativeLift,
            LeaderboardEntry? candidateEntry,
            LeaderboardEntry? incumbentEntry,
            string candidateBotId,
            string? incumbentBotId)
        {
            Accepted = accepted;
            Reasons = reasons ?? throw new ArgumentNullException(nameof(reasons));
            ConservativeLift = conservativeLift;
            CandidateEntry = candidateEntry;
            IncumbentEntry = incumbentEntry;
            CandidateBotId = candidateBotId ?? string.Empty;
            IncumbentBotId = incumbentBotId;
        }
    }

    /// <summary>
    /// Immutable metadata header for a completed tournament benchmark run.
    /// </summary>
    public sealed class BenchmarkRunMetadata
    {
        /// <summary>Unique benchmark run identifier.</summary>
        public string RunId { get; }

        /// <summary>Caller-supplied UTC run timestamp.</summary>
        public DateTimeOffset TimestampUtc { get; }

        /// <summary>Benchmark evaluation track.</summary>
        public BenchmarkTrack Track { get; }

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Verse rules revision.</summary>
        public int VerseRev { get; }

        /// <summary>Engine code revision.</summary>
        public string CodeRev { get; }

        /// <summary>Scenario catalog revision.</summary>
        public string CatalogRev { get; }

        /// <summary>Ontology schema digest.</summary>
        public string OntologyDigest { get; }

        /// <summary>Host determinism class.</summary>
        public HostDeterminismClass HostClass { get; }

        /// <summary>Per-decision CPU budget in milliseconds.</summary>
        public double CpuBudgetMs { get; }

        /// <summary>CPU budget enforcement policy.</summary>
        public CpuBudgetPolicy CpuPolicy { get; }

        /// <summary>Roster topology used in this run.</summary>
        public VerseRosterSpec Roster { get; }

        /// <summary>Optional Elo anchor bot identifier (null anchors to prior mean).</summary>
        public string? AnchorBotId { get; }

        /// <summary>Total fixtures executed.</summary>
        public int FixtureCount { get; }

        /// <summary>Total scenario seeds scheduled.</summary>
        public int SeedCount { get; }

        /// <summary>Mirror count configured for scheduling.</summary>
        public int Mirrors { get; }

        /// <summary>Number of initial decision calls per side excluded from CPU budget enforcement.</summary>
        public int CpuWarmupCalls { get; }

        /// <summary>Consecutive over-budget decision calls required to trigger CPU budget enforcement.</summary>
        public int CpuConsecutiveViolationsToForfeit { get; }

        /// <summary>Optional OpenSkill configuration used to compute leaderboard ratings (null implies default <see cref="OpenSkillConfig"/>).</summary>
        public OpenSkillConfig? OpenSkillConfig { get; }

        /// <summary>
        /// Initializes a <see cref="BenchmarkRunMetadata"/>.
        /// </summary>
        public BenchmarkRunMetadata(
            string runId,
            DateTimeOffset timestampUtc,
            BenchmarkTrack track,
            string verseId,
            string leagueId,
            int verseRev,
            string codeRev,
            string catalogRev,
            string ontologyDigest,
            HostDeterminismClass hostClass,
            double cpuBudgetMs,
            CpuBudgetPolicy cpuPolicy,
            VerseRosterSpec roster,
            string? anchorBotId,
            int fixtureCount,
            int seedCount,
            int mirrors,
            int cpuWarmupCalls = 0,
            int cpuConsecutiveViolationsToForfeit = 1,
            OpenSkillConfig? openSkillConfig = null)
        {
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));
            if (!Enum.IsDefined(typeof(BenchmarkTrack), track)) throw new ArgumentOutOfRangeException(nameof(track));
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            if (!string.IsNullOrEmpty(ontologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(ontologyDigest))
            {
                throw new ArgumentException("OntologyDigest must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(ontologyDigest));
            }
            if (hostClass == null) throw new ArgumentNullException(nameof(hostClass));
            if (!double.IsFinite(cpuBudgetMs) || cpuBudgetMs < 0.0) throw new ArgumentOutOfRangeException(nameof(cpuBudgetMs), "CpuBudgetMs must be finite and >= 0.");
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), cpuPolicy)) throw new ArgumentOutOfRangeException(nameof(cpuPolicy), "Invalid CpuBudgetPolicy.");
            if (roster == null) throw new ArgumentNullException(nameof(roster));
            if (cpuWarmupCalls < 0) throw new ArgumentOutOfRangeException(nameof(cpuWarmupCalls), "CpuWarmupCalls must be >= 0.");
            if (cpuConsecutiveViolationsToForfeit < 1) throw new ArgumentOutOfRangeException(nameof(cpuConsecutiveViolationsToForfeit), "CpuConsecutiveViolationsToForfeit must be >= 1.");
            if (openSkillConfig != null)
            {
                OpenSkillEngine.ValidateConfig(openSkillConfig, nameof(openSkillConfig));
            }

            RunId = runId;
            TimestampUtc = timestampUtc;
            Track = track;
            VerseId = verseId;
            LeagueId = leagueId;
            VerseRev = verseRev;
            CodeRev = codeRev ?? string.Empty;
            CatalogRev = catalogRev ?? string.Empty;
            OntologyDigest = ontologyDigest ?? string.Empty;
            HostClass = hostClass;
            CpuBudgetMs = cpuBudgetMs;
            CpuPolicy = cpuPolicy;
            Roster = roster;
            AnchorBotId = string.IsNullOrWhiteSpace(anchorBotId) ? null : anchorBotId;
            FixtureCount = fixtureCount;
            SeedCount = seedCount;
            Mirrors = mirrors;
            CpuWarmupCalls = cpuWarmupCalls;
            CpuConsecutiveViolationsToForfeit = cpuConsecutiveViolationsToForfeit;
            OpenSkillConfig = openSkillConfig;
        }
    }

    /// <summary>
    /// Complete result of a tournament run produced by <see cref="ValhallaTournamentRunner"/>.
    /// </summary>
    public sealed class BenchmarkRunResult
    {
        /// <summary>Run metadata header.</summary>
        public BenchmarkRunMetadata Metadata { get; }

        /// <summary>Deterministically sorted leaderboard entries.</summary>
        public IReadOnlyList<LeaderboardEntry> Leaderboard { get; }

        /// <summary>Per-fixture results ordered by <see cref="MatchFixture.FixtureIndex"/>.</summary>
        public IReadOnlyList<MatchFixtureResult> Fixtures { get; }

        /// <summary>Submission SHA-256 hashes keyed by <c>BotId</c>.</summary>
        public IReadOnlyDictionary<string, string> SubmissionHashesByBotId { get; }

        /// <summary>Non-fatal run warnings.</summary>
        public IReadOnlyList<string> Warnings { get; }

        /// <summary>
        /// Initializes a <see cref="BenchmarkRunResult"/>.
        /// </summary>
        public BenchmarkRunResult(
            BenchmarkRunMetadata metadata,
            IReadOnlyList<LeaderboardEntry> leaderboard,
            IReadOnlyList<MatchFixtureResult> fixtures,
            IReadOnlyDictionary<string, string> submissionHashesByBotId,
            IReadOnlyList<string> warnings)
        {
            Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
            Leaderboard = leaderboard ?? throw new ArgumentNullException(nameof(leaderboard));
            Fixtures = fixtures ?? throw new ArgumentNullException(nameof(fixtures));
            SubmissionHashesByBotId = submissionHashesByBotId ?? throw new ArgumentNullException(nameof(submissionHashesByBotId));
            Warnings = warnings ?? throw new ArgumentNullException(nameof(warnings));
        }
    }

    /// <summary>
    /// Durable submission evaluation card linking a candidate run and its promotion verdict.
    /// </summary>
    public sealed class BenchmarkSubmissionReport
    {
        /// <summary>Unique submission report identifier.</summary>
        public string SubmissionId { get; }

        /// <summary>Evaluation run identifier.</summary>
        public string RunId { get; }

        /// <summary>Caller-supplied UTC report timestamp.</summary>
        public DateTimeOffset TimestampUtc { get; }

        /// <summary>Benchmark track.</summary>
        public BenchmarkTrack Track { get; }

        /// <summary>Verse identifier.</summary>
        public string VerseId { get; }

        /// <summary>League identifier.</summary>
        public string LeagueId { get; }

        /// <summary>Host determinism class.</summary>
        public HostDeterminismClass HostClass { get; }

        /// <summary>Candidate bot identifier.</summary>
        public string CandidateBotId { get; }

        /// <summary>Incumbent bot identifier, if any.</summary>
        public string? IncumbentBotId { get; }

        /// <summary>64-hex lowercase SHA-256 submission digest of the candidate.</summary>
        public string CandidateSourceSha256 { get; }

        /// <summary>64-hex lowercase SHA-256 submission digest of the incumbent, if any.</summary>
        public string? IncumbentSourceSha256 { get; }

        /// <summary>Promotion gate verdict.</summary>
        public PromotionVerdict Verdict { get; }

        /// <summary>Pre-rendered Markdown summary card.</summary>
        public string SummaryMarkdown { get; }

        /// <summary>
        /// Initializes a <see cref="BenchmarkSubmissionReport"/>.
        /// </summary>
        public BenchmarkSubmissionReport(
            string submissionId,
            string runId,
            DateTimeOffset timestampUtc,
            BenchmarkTrack track,
            string verseId,
            string leagueId,
            HostDeterminismClass hostClass,
            string candidateBotId,
            string? incumbentBotId,
            string candidateSourceSha256,
            string? incumbentSourceSha256,
            PromotionVerdict verdict,
            string summaryMarkdown)
        {
            if (string.IsNullOrWhiteSpace(submissionId)) throw new ArgumentException("SubmissionId cannot be null or whitespace.", nameof(submissionId));
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
            if (hostClass == null) throw new ArgumentNullException(nameof(hostClass));
            if (string.IsNullOrWhiteSpace(candidateBotId)) throw new ArgumentException("CandidateBotId cannot be null or whitespace.", nameof(candidateBotId));
            if (!ValhallaReplayEnvelope.IsValidSha256Hex(candidateSourceSha256))
            {
                throw new ArgumentException("CandidateSourceSha256 must be a 64-character lowercase SHA-256 hex digest.", nameof(candidateSourceSha256));
            }
            if (!string.IsNullOrEmpty(incumbentSourceSha256) && !ValhallaReplayEnvelope.IsValidSha256Hex(incumbentSourceSha256))
            {
                throw new ArgumentException("IncumbentSourceSha256 must be null/empty or a 64-character lowercase SHA-256 hex digest.", nameof(incumbentSourceSha256));
            }

            SubmissionId = submissionId;
            RunId = runId;
            TimestampUtc = timestampUtc;
            Track = track;
            VerseId = verseId;
            LeagueId = leagueId;
            HostClass = hostClass;
            CandidateBotId = candidateBotId;
            IncumbentBotId = string.IsNullOrWhiteSpace(incumbentBotId) ? null : incumbentBotId;
            CandidateSourceSha256 = candidateSourceSha256;
            IncumbentSourceSha256 = string.IsNullOrWhiteSpace(incumbentSourceSha256) ? null : incumbentSourceSha256;
            Verdict = verdict ?? throw new ArgumentNullException(nameof(verdict));
            SummaryMarkdown = summaryMarkdown ?? string.Empty;
        }
    }
}
