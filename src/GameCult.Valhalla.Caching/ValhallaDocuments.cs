using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GameCult.Caching;
using MessagePack;

namespace GameCult.Valhalla.Caching
{
    /// <summary>
    /// Injective length-prefixed record key encoder scoped by <c>VerseId</c> and <c>LeagueId</c>.
    /// </summary>
    public static class ValhallaKeyEncoding
    {
        /// <summary>
        /// Encodes an injective record key <c>{kind}/{utf8Len1}:{seg1}/...</c>.
        /// </summary>
        public static string RecordKey(string kind, params string[] segs)
        {
            if (string.IsNullOrWhiteSpace(kind) || kind.IndexOf('/') >= 0 || kind.IndexOf(':') >= 0)
            {
                throw new ArgumentException("Record key kind must be non-whitespace without '/' or ':'.", nameof(kind));
            }
            if (segs == null || segs.Length == 0)
            {
                throw new ArgumentException("At least one key segment is required.", nameof(segs));
            }

            var sb = new StringBuilder(64);
            sb.Append(kind);
            for (int i = 0; i < segs.Length; i++)
            {
                string seg = segs[i] ?? throw new ArgumentNullException(nameof(segs), $"Segment at index {i} cannot be null.");
                int byteLen = Encoding.UTF8.GetByteCount(seg);
                sb.Append('/');
                sb.Append(byteLen.ToString(CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(seg);
            }
            return sb.ToString();
        }

        /// <summary>Record key for a lineage champion slot.</summary>
        public static string ChampionKey(string verseId, string leagueId, string architectureId, string strategyId)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(architectureId, nameof(architectureId));
            RequireNonWhitespace(strategyId, nameof(strategyId));
            return RecordKey("champion", verseId, leagueId, architectureId, strategyId);
        }

        /// <summary>Record key for a candidate bot spec.</summary>
        public static string CandidateKey(string verseId, string leagueId, string botId)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(botId, nameof(botId));
            return RecordKey("candidate", verseId, leagueId, botId);
        }

        /// <summary>Record key for a hypothesis record.</summary>
        public static string HypothesisKey(string verseId, string leagueId, string hypothesisId)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(hypothesisId, nameof(hypothesisId));
            return RecordKey("hypothesis", verseId, leagueId, hypothesisId);
        }

        /// <summary>Record key for a split run summary document.</summary>
        public static string RunSummaryKey(string verseId, string leagueId, string runId)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(runId, nameof(runId));
            return RecordKey("run_summary", verseId, leagueId, runId);
        }

        /// <summary>Record key for a split run telemetry document.</summary>
        public static string RunTelemetryKey(string verseId, string leagueId, string runId)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(runId, nameof(runId));
            return RecordKey("run_telemetry", verseId, leagueId, runId);
        }

        /// <summary>Record key for a single fixture replay envelope.</summary>
        public static string ReplayKey(string verseId, string leagueId, string runId, int fixtureIndex)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(runId, nameof(runId));
            if (fixtureIndex < 0) throw new ArgumentOutOfRangeException(nameof(fixtureIndex));
            return RecordKey("replay", verseId, leagueId, runId, fixtureIndex.ToString("D", CultureInfo.InvariantCulture));
        }

        /// <summary>Record key for a benchmark submission report.</summary>
        public static string SubmissionKey(string verseId, string leagueId, string submissionId)
        {
            RequireNonWhitespace(verseId, nameof(verseId));
            RequireNonWhitespace(leagueId, nameof(leagueId));
            RequireNonWhitespace(submissionId, nameof(submissionId));
            return RecordKey("submission", verseId, leagueId, submissionId);
        }

        private static void RequireNonWhitespace(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{paramName} cannot be null or whitespace.", paramName);
            }
        }
    }

    /// <summary>
    /// Explicit CultCache document schema catalog for Valhalla persistence.
    /// </summary>
    public static class ValhallaDocuments
    {
        /// <summary>All 7 CultCache document types owned by <see cref="CultCacheValhallaStore"/>.</summary>
        public static IReadOnlyList<Type> AllTypes { get; } = new[]
        {
            typeof(ValhallaChampionDocument),
            typeof(ValhallaCandidateDocument),
            typeof(ValhallaHypothesisDocument),
            typeof(ValhallaRunSummaryDocument),
            typeof(ValhallaRunTelemetryDocument),
            typeof(ValhallaReplayDocument),
            typeof(ValhallaSubmissionDocument)
        };
    }

    [MessagePackObject]
    public sealed class ValhallaChampionHistoryDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public int Sequence { get; set; }

        [Key(3)]
        public long PromotedUtcTicks { get; set; }

        [Key(4)]
        public int PromotedOffsetMinutes { get; set; }

        [Key(5)]
        public long? ReplacedUtcTicks { get; set; }

        [Key(6)]
        public int? ReplacedOffsetMinutes { get; set; }

        [Key(7)]
        public string BotId { get; set; } = string.Empty;

        [Key(8)]
        public string EvalRunId { get; set; } = string.Empty;

        [Key(9)]
        public string SourceSha256 { get; set; } = string.Empty;

        [Key(10)]
        public double ConservativeScore { get; set; }

        [Key(11)]
        public double Elo { get; set; }

        [Key(12)]
        public double Mu { get; set; }

        [Key(13)]
        public double Sigma { get; set; }
    }

    [MessagePackObject]
    public sealed class ValhallaSideSpecDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public int SideIndex { get; set; }

        [Key(3)]
        public string RoleId { get; set; } = string.Empty;

        [Key(4)]
        public int UnitCount { get; set; }
    }

    [MessagePackObject]
    public sealed class ValhallaRoleCountDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public string RoleId { get; set; } = string.Empty;

        [Key(3)]
        public int Count { get; set; }
    }

    [MessagePackObject]
    public sealed class ValhallaMetricEntryDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public string Key { get; set; } = string.Empty;

        [Key(3)]
        public double Value { get; set; }
    }

    [MessagePackObject]
    public sealed class ValhallaStringHashEntryDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public string BotId { get; set; } = string.Empty;

        [Key(3)]
        public string Sha256 { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class ValhallaWarningDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public int Index { get; set; }

        [Key(3)]
        public string Message { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class ValhallaLeaderboardEntryDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public string BotId { get; set; } = string.Empty;

        [Key(3)]
        public string ArchitectureId { get; set; } = string.Empty;

        [Key(4)]
        public string StrategyId { get; set; } = string.Empty;

        [Key(5)]
        public int SourceKind { get; set; }

        [Key(6)]
        public string SourceSha256 { get; set; } = string.Empty;

        [Key(7)]
        public int Status { get; set; }

        [Key(8)]
        public int Matches { get; set; }

        [Key(9)]
        public int Wins { get; set; }

        [Key(10)]
        public int Losses { get; set; }

        [Key(11)]
        public int Draws { get; set; }

        [Key(12)]
        public int Disqualified { get; set; }

        [Key(13)]
        public int Faulted { get; set; }

        [Key(14)]
        public long DecisionCalls { get; set; }

        [Key(15)]
        public double AvgCpuMs { get; set; }

        [Key(16)]
        public double MaxCpuMs { get; set; }

        [Key(17)]
        public double ConservativeScore { get; set; }

        [Key(18)]
        public double Elo { get; set; }

        [Key(19)]
        public double Mu { get; set; }

        [Key(20)]
        public double Sigma { get; set; }

        [Key(21)]
        public List<ValhallaRoleCountDto> RoleCounts { get; set; } = new List<ValhallaRoleCountDto>();

        [Key(22)]
        public List<ValhallaMetricEntryDto> Metrics { get; set; } = new List<ValhallaMetricEntryDto>();

        [Key(23)]
        public string? OntologyDigest { get; set; }
    }

    [MessagePackObject]
    public sealed class ValhallaFixtureSlotDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public int SideId { get; set; }

        [Key(3)]
        public string RoleId { get; set; } = string.Empty;

        [Key(4)]
        public int UnitCount { get; set; }

        [Key(5)]
        public string BotId { get; set; } = string.Empty;

        [Key(6)]
        public int Rank { get; set; }

        [Key(7)]
        public bool Disqualified { get; set; }

        [Key(8)]
        public bool Faulted { get; set; }

        [Key(9)]
        public string? FaultMessage { get; set; }

        [Key(10)]
        public long DecisionStopwatchTicks { get; set; }

        [Key(11)]
        public long DecisionCalls { get; set; }

        [Key(12)]
        public double MaxDecisionMs { get; set; }

        [Key(13)]
        public List<ValhallaMetricEntryDto> Metrics { get; set; } = new List<ValhallaMetricEntryDto>();

        [Key(14)]
        public long? PostWarmupDecisionStopwatchTicks { get; set; }

        [Key(15)]
        public long? PostWarmupDecisionCalls { get; set; }
    }

    [MessagePackObject]
    public sealed class ValhallaFixtureDto
    {
        [Key(0), CultElementId(nameof(ElementKey))]
        public string ElementId { get; set; } = string.Empty;

        [Key(1)]
        public string ElementKey { get; set; } = string.Empty;

        [Key(2)]
        public int FixtureIndex { get; set; }

        [Key(3)]
        public string ScenarioId { get; set; } = string.Empty;

        [Key(4)]
        public int Seed { get; set; }

        [Key(5)]
        public string VariantTag { get; set; } = string.Empty;

        [Key(6)]
        public int EndReason { get; set; }

        [Key(7)]
        public double SimTime { get; set; }

        [Key(8)]
        public long TickCount { get; set; }

        [Key(9)]
        public ulong FinalDigest { get; set; }

        [Key(10)]
        public string? FaultMessage { get; set; }

        [Key(11)]
        public List<ValhallaFixtureSlotDto> SideResults { get; set; } = new List<ValhallaFixtureSlotDto>();

        [Key(12)]
        public List<string>? SideBotIds { get; set; }

        [Key(13)]
        public List<ValhallaSideSpecDto>? Sides { get; set; }
    }

    [CultDocument("valhalla.champion", "v1")]
    [MessagePackObject]
    public sealed class ValhallaChampionDocument
    {
        [Key(0), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(1), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(2), CultRole]
        public string ArchitectureId { get; set; } = string.Empty;

        [Key(3), CultRole]
        public string StrategyId { get; set; } = string.Empty;

        [Key(4)]
        public string BotId { get; set; } = string.Empty;

        [Key(5)]
        public string HostClass { get; set; } = string.Empty;

        [Key(6)]
        public int VerseRev { get; set; }

        [Key(7)]
        public string CodeRev { get; set; } = string.Empty;

        [Key(8)]
        public string CatalogRev { get; set; } = string.Empty;

        [Key(9)]
        public string OntologyDigest { get; set; } = string.Empty;

        [Key(10)]
        public string SourceSha256 { get; set; } = string.Empty;

        [Key(11)]
        public long PromotedUtcTicks { get; set; }

        [Key(12)]
        public int PromotedOffsetMinutes { get; set; }

        [Key(13)]
        public string EvalRunId { get; set; } = string.Empty;

        [Key(14)]
        public double ConservativeScore { get; set; }

        [Key(15)]
        public double Elo { get; set; }

        [Key(16)]
        public double Mu { get; set; }

        [Key(17)]
        public double Sigma { get; set; }

        [Key(18)]
        public List<ValhallaChampionHistoryDto> History { get; set; } = new List<ValhallaChampionHistoryDto>();
    }

    [CultDocument("valhalla.candidate", "v1")]
    [MessagePackObject]
    public sealed class ValhallaCandidateDocument
    {
        [Key(0), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(1), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(2), CultRole]
        public string BotId { get; set; } = string.Empty;

        [Key(3), CultRole]
        public string ArchitectureId { get; set; } = string.Empty;

        [Key(4), CultRole]
        public string StrategyId { get; set; } = string.Empty;

        [Key(5)]
        public int SourceKind { get; set; }

        [Key(6)]
        public string SourceSha256 { get; set; } = string.Empty;

        [Key(7)]
        public string? PolicyDslSource { get; set; }

        [Key(8)]
        public string Notes { get; set; } = string.Empty;

        [Key(9)]
        public long CreatedUtcTicks { get; set; }

        [Key(10)]
        public int CreatedOffsetMinutes { get; set; }

        [Key(11)]
        public string? OntologyDigest { get; set; }
    }

    [CultDocument("valhalla.hypothesis", "v1")]
    [MessagePackObject]
    public sealed class ValhallaHypothesisDocument
    {
        [Key(0), CultRole]
        public string HypothesisId { get; set; } = string.Empty;

        [Key(1), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(2), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(3)]
        public long CreatedUtcTicks { get; set; }

        [Key(4)]
        public int CreatedOffsetMinutes { get; set; }

        [Key(5)]
        public string Title { get; set; } = string.Empty;

        [Key(6)]
        public string Summary { get; set; } = string.Empty;

        [Key(7), CultRole]
        public string CandidateBotId { get; set; } = string.Empty;

        [Key(8)]
        public string? IncumbentBotId { get; set; }

        [Key(9)]
        public string? EvalRunId { get; set; }

        [Key(10)]
        public bool? Accepted { get; set; }

        [Key(11)]
        public string VerdictReason { get; set; } = string.Empty;
    }

    [MessagePackObject]
    public sealed class ValhallaOpenSkillConfigDto
    {
        [Key(0)]
        public double InitialMu { get; set; }

        [Key(1)]
        public double InitialSigma { get; set; }

        [Key(2)]
        public double Beta { get; set; }

        [Key(3)]
        public double Tau { get; set; }

        [Key(4)]
        public double Kappa { get; set; }

        [Key(5)]
        public double EloScale { get; set; }

        [Key(6)]
        public double BaselineElo { get; set; }
    }

    [CultDocument("valhalla.run_summary", "v1")]
    [MessagePackObject]
    public sealed class ValhallaRunSummaryDocument
    {
        [Key(0), CultRole]
        public string RunId { get; set; } = string.Empty;

        [Key(1)]
        public long TimestampUtcTicks { get; set; }

        [Key(2)]
        public int TimestampOffsetMinutes { get; set; }

        [Key(3)]
        public int Track { get; set; }

        [Key(4), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(5), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(6)]
        public int VerseRev { get; set; }

        [Key(7)]
        public string CodeRev { get; set; } = string.Empty;

        [Key(8)]
        public string CatalogRev { get; set; } = string.Empty;

        [Key(9)]
        public string OntologyDigest { get; set; } = string.Empty;

        [Key(10)]
        public string HostClass { get; set; } = string.Empty;

        [Key(11)]
        public double CpuBudgetMs { get; set; }

        [Key(12)]
        public int CpuPolicy { get; set; }

        [Key(13)]
        public List<ValhallaSideSpecDto> RosterSides { get; set; } = new List<ValhallaSideSpecDto>();

        [Key(14)]
        public string? AnchorBotId { get; set; }

        [Key(15)]
        public int FixtureCount { get; set; }

        [Key(16)]
        public int SeedCount { get; set; }

        [Key(17)]
        public int Mirrors { get; set; }

        [Key(18)]
        public List<ValhallaLeaderboardEntryDto> Leaderboard { get; set; } = new List<ValhallaLeaderboardEntryDto>();

        [Key(19)]
        public List<ValhallaStringHashEntryDto> SubmissionHashes { get; set; } = new List<ValhallaStringHashEntryDto>();

        [Key(20)]
        public List<ValhallaWarningDto> Warnings { get; set; } = new List<ValhallaWarningDto>();

        [Key(21)]
        public int CpuWarmupCalls { get; set; }

        [Key(22)]
        public int? CpuConsecutiveViolationsToForfeit { get; set; }

        [Key(23)]
        public ValhallaOpenSkillConfigDto? OpenSkillConfig { get; set; }
    }

    [CultDocument("valhalla.run_telemetry", "v1")]
    [MessagePackObject]
    public sealed class ValhallaRunTelemetryDocument
    {
        [Key(0), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(1), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(2), CultRole]
        public string RunId { get; set; } = string.Empty;

        [Key(3)]
        public List<ValhallaFixtureDto> Fixtures { get; set; } = new List<ValhallaFixtureDto>();
    }

    [CultDocument("valhalla.replay", "v1")]
    [MessagePackObject]
    public sealed class ValhallaReplayDocument
    {
        [Key(0), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(1), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(2), CultRole]
        public string RunId { get; set; } = string.Empty;

        [Key(3)]
        public int FixtureIndex { get; set; }

        [Key(4)]
        public byte[] EnvelopeBytes { get; set; } = Array.Empty<byte>();
    }

    [CultDocument("valhalla.submission", "v1")]
    [MessagePackObject]
    public sealed class ValhallaSubmissionDocument
    {
        [Key(0), CultRole]
        public string SubmissionId { get; set; } = string.Empty;

        [Key(1), CultRole]
        public string RunId { get; set; } = string.Empty;

        [Key(2)]
        public long TimestampUtcTicks { get; set; }

        [Key(3)]
        public int TimestampOffsetMinutes { get; set; }

        [Key(4)]
        public int Track { get; set; }

        [Key(5), CultRole]
        public string VerseId { get; set; } = string.Empty;

        [Key(6), CultRole]
        public string LeagueId { get; set; } = string.Empty;

        [Key(7)]
        public string HostClass { get; set; } = string.Empty;

        [Key(8), CultRole]
        public string CandidateBotId { get; set; } = string.Empty;

        [Key(9)]
        public string? IncumbentBotId { get; set; }

        [Key(10)]
        public string CandidateSourceSha256 { get; set; } = string.Empty;

        [Key(11)]
        public string? IncumbentSourceSha256 { get; set; }

        [Key(12)]
        public bool Accepted { get; set; }

        [Key(13)]
        public double ConservativeLift { get; set; }

        [Key(14)]
        public List<ValhallaWarningDto> Reasons { get; set; } = new List<ValhallaWarningDto>();

        [Key(15)]
        public ValhallaLeaderboardEntryDto? CandidateEntry { get; set; }

        [Key(16)]
        public ValhallaLeaderboardEntryDto? IncumbentEntry { get; set; }

        [Key(17)]
        public string SummaryMarkdown { get; set; } = string.Empty;
    }
}
