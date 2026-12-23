using System;
using System.Collections.Generic;
using System.Globalization;
using GameCult.Caching;
using MessagePack;

namespace GameCult.Valhalla.Caching
{
    /// <summary>
    /// CultCache schema identifiers for Valhalla persisted documents.
    /// </summary>
    public static class ValhallaSchemaVersions
    {
        /// <summary>Champion slot document schema v1.</summary>
        public const string Champion = "valhalla.champion.v1";

        /// <summary>Bot candidate document schema v1.</summary>
        public const string Candidate = "valhalla.candidate.v1";

        /// <summary>Hypothesis record document schema v1.</summary>
        public const string Hypothesis = "valhalla.hypothesis.v1";

        /// <summary>Benchmark run document schema v1.</summary>
        public const string Run = "valhalla.run.v1";

        /// <summary>Replay envelope document schema v1.</summary>
        public const string Replay = "valhalla.replay.v1";

        /// <summary>Submission report document schema v1.</summary>
        public const string Submission = "valhalla.submission.v1";
    }

    /// <summary>
    /// Deterministic <see cref="CultRecordKey"/> builders for Valhalla documents.
    /// </summary>
    public static class ValhallaRecordKeys
    {
        /// <summary>Key for a champion slot (<c>valhalla:champion:&lt;verseId&gt;:&lt;slotKey&gt;</c>).</summary>
        public static CultRecordKey Champion(string verseId, string slotKey) =>
            new CultRecordKey($"valhalla:champion:{verseId}:{slotKey}");

        /// <summary>Key for a candidate spec (<c>valhalla:candidate:&lt;verseId&gt;:&lt;botId&gt;</c>).</summary>
        public static CultRecordKey Candidate(string verseId, string botId) =>
            new CultRecordKey($"valhalla:candidate:{verseId}:{botId}");

        /// <summary>Key for a hypothesis record (<c>valhalla:hypothesis:&lt;verseId&gt;:&lt;hypothesisId&gt;</c>).</summary>
        public static CultRecordKey Hypothesis(string verseId, string hypothesisId) =>
            new CultRecordKey($"valhalla:hypothesis:{verseId}:{hypothesisId}");

        /// <summary>Key for a benchmark run (<c>valhalla:run:&lt;verseId&gt;:&lt;runId&gt;</c>).</summary>
        public static CultRecordKey Run(string verseId, string runId) =>
            new CultRecordKey($"valhalla:run:{verseId}:{runId}");

        /// <summary>Key for a fixture replay (<c>valhalla:replay:&lt;verseId&gt;:&lt;runId&gt;:&lt;fixtureIndex&gt;</c>).</summary>
        public static CultRecordKey Replay(string verseId, string runId, int fixtureIndex) =>
            new CultRecordKey($"valhalla:replay:{verseId}:{runId}:{fixtureIndex.ToString(CultureInfo.InvariantCulture)}");

        /// <summary>Key for a submission report (<c>valhalla:submission:&lt;verseId&gt;:&lt;submissionId&gt;</c>).</summary>
        public static CultRecordKey Submission(string verseId, string submissionId) =>
            new CultRecordKey($"valhalla:submission:{verseId}:{submissionId}");
    }

    /// <summary>
    /// MessagePack serialization DTO for <see cref="ChampionHistoryEntry"/>.
    /// </summary>
    [MessagePackObject]
    public sealed class ValhallaChampionHistoryDto
    {
        /// <summary>Former champion bot identifier.</summary>
        [Key(0)] public string BotId { get; set; } = string.Empty;
        /// <summary>Architecture identifier.</summary>
        [Key(1)] public string ArchitectureId { get; set; } = string.Empty;
        /// <summary>Strategy identifier.</summary>
        [Key(2)] public string StrategyId { get; set; } = string.Empty;
        /// <summary>Submission payload kind.</summary>
        [Key(3)] public int SourceKind { get; set; }
        /// <summary>Lowercase SHA-256 hex digest.</summary>
        [Key(4)] public string SourceSha256 { get; set; } = string.Empty;
        /// <summary>Submission payload.</summary>
        [Key(5)] public string SourcePayload { get; set; } = string.Empty;
        /// <summary>Promotion UTC timestamp.</summary>
        [Key(6)] public string PromotedUtc { get; set; } = string.Empty;
        /// <summary>Replacement UTC timestamp.</summary>
        [Key(7)] public string ReplacedUtc { get; set; } = string.Empty;
        /// <summary>Optional evaluation run identifier.</summary>
        [Key(8)] public string? EvalRunId { get; set; }
        /// <summary>Conservative score.</summary>
        [Key(9)] public double ConservativeScore { get; set; }
        /// <summary>Elo rating.</summary>
        [Key(10)] public double Elo { get; set; }
        /// <summary>OpenSkill mean <c>mu</c>.</summary>
        [Key(11)] public double Mu { get; set; }
        /// <summary>OpenSkill standard deviation <c>sigma</c>.</summary>
        [Key(12)] public double Sigma { get; set; }
        /// <summary>CultCache list element identity.</summary>
        [Key(13)] [CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    /// <summary>
    /// Persisted CultCache document for one <c>(VerseId, SlotKey)</c> reigning champion slot.
    /// </summary>
    [CultDocument("valhalla.champion", ValhallaSchemaVersions.Champion)]
    [MessagePackObject]
    public sealed class ValhallaChampionDocument
    {
        /// <summary>Verse identifier.</summary>
        [Key(0)] [CultRole] public string VerseId { get; set; } = string.Empty;
        /// <summary>Slot key.</summary>
        [Key(1)] [CultRole] public string SlotKey { get; set; } = string.Empty;
        /// <summary>Architecture identifier.</summary>
        [Key(2)] public string ArchitectureId { get; set; } = string.Empty;
        /// <summary>Strategy identifier.</summary>
        [Key(3)] public string StrategyId { get; set; } = string.Empty;
        /// <summary>Champion bot identifier.</summary>
        [Key(4)] [CultRole] public string BotId { get; set; } = string.Empty;
        /// <summary>Submission payload kind.</summary>
        [Key(5)] public int SourceKind { get; set; }
        /// <summary>Lowercase SHA-256 hex digest.</summary>
        [Key(6)] public string SourceSha256 { get; set; } = string.Empty;
        /// <summary>Submission payload.</summary>
        [Key(7)] public string SourcePayload { get; set; } = string.Empty;
        /// <summary>Promotion UTC timestamp.</summary>
        [Key(8)] public string PromotedUtc { get; set; } = string.Empty;
        /// <summary>Optional evaluation run identifier.</summary>
        [Key(9)] public string? EvalRunId { get; set; }
        /// <summary>Conservative score.</summary>
        [Key(10)] public double ConservativeScore { get; set; }
        /// <summary>Elo rating.</summary>
        [Key(11)] public double Elo { get; set; }
        /// <summary>OpenSkill mean <c>mu</c>.</summary>
        [Key(12)] public double Mu { get; set; }
        /// <summary>OpenSkill standard deviation <c>sigma</c>.</summary>
        [Key(13)] public double Sigma { get; set; }
        /// <summary>Prior champion history.</summary>
        [Key(14)] public ValhallaChampionHistoryDto[] History { get; set; } = Array.Empty<ValhallaChampionHistoryDto>();
    }

    /// <summary>
    /// Persisted CultCache document for a submitted <see cref="BotCandidateSpec"/>.
    /// </summary>
    [CultDocument("valhalla.candidate", ValhallaSchemaVersions.Candidate)]
    [MessagePackObject]
    public sealed class ValhallaCandidateDocument
    {
        /// <summary>Verse identifier.</summary>
        [Key(0)] [CultRole] public string VerseId { get; set; } = string.Empty;
        /// <summary>Bot identifier.</summary>
        [Key(1)] [CultRole] public string BotId { get; set; } = string.Empty;
        /// <summary>Architecture identifier.</summary>
        [Key(2)] public string ArchitectureId { get; set; } = string.Empty;
        /// <summary>Strategy identifier.</summary>
        [Key(3)] public string StrategyId { get; set; } = string.Empty;
        /// <summary>Slot key.</summary>
        [Key(4)] [CultRole] public string SlotKey { get; set; } = string.Empty;
        /// <summary>Submission payload kind.</summary>
        [Key(5)] public int SourceKind { get; set; }
        /// <summary>Lowercase SHA-256 hex digest.</summary>
        [Key(6)] public string SourceSha256 { get; set; } = string.Empty;
        /// <summary>Submission payload.</summary>
        [Key(7)] public string SourcePayload { get; set; } = string.Empty;
        /// <summary>Optional parent champion bot identifier.</summary>
        [Key(8)] public string? ParentChampionId { get; set; }
        /// <summary>Optional hypothesis text.</summary>
        [Key(9)] public string? Hypothesis { get; set; }
        /// <summary>Optional author identifier.</summary>
        [Key(10)] public string? AuthorAgent { get; set; }
        /// <summary>Optional UTC creation timestamp.</summary>
        [Key(11)] public string? CreatedUtc { get; set; }
    }

    /// <summary>
    /// Persisted CultCache document for a <see cref="HypothesisRecord"/>.
    /// </summary>
    [CultDocument("valhalla.hypothesis", ValhallaSchemaVersions.Hypothesis)]
    [MessagePackObject]
    public sealed class ValhallaHypothesisDocument
    {
        /// <summary>Verse identifier.</summary>
        [Key(0)] [CultRole] public string VerseId { get; set; } = string.Empty;
        /// <summary>Hypothesis identifier.</summary>
        [Key(1)] public string HypothesisId { get; set; } = string.Empty;
        /// <summary>UTC timestamp.</summary>
        [Key(2)] public string TimestampUtc { get; set; } = string.Empty;
        /// <summary>Author identifier.</summary>
        [Key(3)] public string AuthorAgent { get; set; } = string.Empty;
        /// <summary>Slot key.</summary>
        [Key(4)] [CultRole] public string SlotKey { get; set; } = string.Empty;
        /// <summary>Candidate bot identifier.</summary>
        [Key(5)] [CultRole] public string CandidateBotId { get; set; } = string.Empty;
        /// <summary>Optional parent champion identifier.</summary>
        [Key(6)] public string? ParentChampionId { get; set; }
        /// <summary>Hypothesis statement.</summary>
        [Key(7)] public string Hypothesis { get; set; } = string.Empty;
        /// <summary>Status string.</summary>
        [Key(8)] public string Status { get; set; } = string.Empty;
        /// <summary>Optional dev run identifier.</summary>
        [Key(9)] public string? DevRunId { get; set; }
        /// <summary>Optional eval run identifier.</summary>
        [Key(10)] public string? EvalRunId { get; set; }
        /// <summary>Candidate conservative score.</summary>
        [Key(11)] public double CandidateConservativeScore { get; set; }
        /// <summary>Incumbent conservative score.</summary>
        [Key(12)] public double IncumbentConservativeScore { get; set; }
        /// <summary>Conservative lift.</summary>
        [Key(13)] public double ConservativeLift { get; set; }
        /// <summary>Candidate Elo.</summary>
        [Key(14)] public double CandidateElo { get; set; }
        /// <summary>Incumbent Elo.</summary>
        [Key(15)] public double IncumbentElo { get; set; }
        /// <summary>Average CPU ms per tick.</summary>
        [Key(16)] public double AvgCpuMsPerTick { get; set; }
        /// <summary>Generic numeric metrics.</summary>
        [Key(17)] public Dictionary<string, double> Metrics { get; set; } = new Dictionary<string, double>();
        /// <summary>Optional status reason.</summary>
        [Key(18)] public string? Reason { get; set; }
    }

    /// <summary>
    /// MessagePack serialization DTO for <see cref="LeaderboardEntry"/>.
    /// </summary>
    [MessagePackObject]
    public sealed class ValhallaLeaderboardEntryDto
    {
        /// <summary>1-based rank.</summary>
        [Key(0)] public int Rank { get; set; }
        /// <summary>Bot identifier.</summary>
        [Key(1)] public string BotId { get; set; } = string.Empty;
        /// <summary>Architecture identifier.</summary>
        [Key(2)] public string ArchitectureId { get; set; } = string.Empty;
        /// <summary>Strategy identifier.</summary>
        [Key(3)] public string StrategyId { get; set; } = string.Empty;
        /// <summary>Elo rating.</summary>
        [Key(4)] public double Elo { get; set; }
        /// <summary>95% uncertainty.</summary>
        [Key(5)] public double Uncertainty95 { get; set; }
        /// <summary>OpenSkill <c>mu</c>.</summary>
        [Key(6)] public double Mu { get; set; }
        /// <summary>OpenSkill <c>sigma</c>.</summary>
        [Key(7)] public double Sigma { get; set; }
        /// <summary>Conservative score.</summary>
        [Key(8)] public double ConservativeScore { get; set; }
        /// <summary>Matches count.</summary>
        [Key(9)] public int Matches { get; set; }
        /// <summary>Slot appearances.</summary>
        [Key(10)] public int SlotAppearances { get; set; }
        /// <summary>Win percentage.</summary>
        [Key(11)] public double WinPct { get; set; }
        /// <summary>Average placement.</summary>
        [Key(12)] public double AvgPlace { get; set; }
        /// <summary>Average CPU ms per tick.</summary>
        [Key(13)] public double AvgCpuMsPerTick { get; set; }
        /// <summary>Max tick ms.</summary>
        [Key(14)] public double MaxTickMs { get; set; }
        /// <summary>Worst seed label.</summary>
        [Key(15)] public string WorstSeed { get; set; } = string.Empty;
        /// <summary>Status label.</summary>
        [Key(16)] public string Status { get; set; } = string.Empty;
        /// <summary>Disqualified flag.</summary>
        [Key(17)] public bool Disqualified { get; set; }
        /// <summary>Generic numeric metrics.</summary>
        [Key(18)] public Dictionary<string, double> Metrics { get; set; } = new Dictionary<string, double>();
        /// <summary>CultCache list element identity.</summary>
        [Key(19)] [CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    /// <summary>
    /// MessagePack serialization DTO for <see cref="SlotMatchResult"/>.
    /// </summary>
    [MessagePackObject]
    public sealed class ValhallaSlotMatchResultDto
    {
        /// <summary>Slot id.</summary>
        [Key(0)] public int SlotId { get; set; }
        /// <summary>Bot identifier.</summary>
        [Key(1)] public string BotId { get; set; } = string.Empty;
        /// <summary>Finish rank.</summary>
        [Key(2)] public int Rank { get; set; }
        /// <summary>Disqualified flag.</summary>
        [Key(3)] public bool Disqualified { get; set; }
        /// <summary>Faulted flag.</summary>
        [Key(4)] public bool Faulted { get; set; }
        /// <summary>Optional fault message.</summary>
        [Key(5)] public string? FaultMessage { get; set; }
        /// <summary>Decision stopwatch ticks.</summary>
        [Key(6)] public long DecisionStopwatchTicks { get; set; }
        /// <summary>Decision call count.</summary>
        [Key(7)] public long DecisionCalls { get; set; }
        /// <summary>Max decision ms.</summary>
        [Key(8)] public double MaxDecisionMs { get; set; }
        /// <summary>Generic numeric metrics.</summary>
        [Key(9)] public Dictionary<string, double> Metrics { get; set; } = new Dictionary<string, double>();
        /// <summary>CultCache list element identity.</summary>
        [Key(10)] [CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    /// <summary>
    /// MessagePack serialization DTO for <see cref="MatchFixtureResult"/>.
    /// </summary>
    [MessagePackObject]
    public sealed class ValhallaFixtureResultDto
    {
        /// <summary>Fixture index.</summary>
        [Key(0)] public int FixtureIndex { get; set; }
        /// <summary>Scenario identifier.</summary>
        [Key(1)] public string ScenarioId { get; set; } = string.Empty;
        /// <summary>Simulation seed.</summary>
        [Key(2)] public int Seed { get; set; }
        /// <summary>Squad size.</summary>
        [Key(3)] public int SquadSize { get; set; }
        /// <summary>Variant tag.</summary>
        [Key(4)] public string VariantTag { get; set; } = string.Empty;
        /// <summary>Slot bot IDs.</summary>
        [Key(5)] public string[] SlotBotIds { get; set; } = Array.Empty<string>();
        /// <summary>Squad bot IDs.</summary>
        [Key(6)] public string[] SquadBotIds { get; set; } = Array.Empty<string>();
        /// <summary>End reason enum ordinal.</summary>
        [Key(7)] public int EndReason { get; set; }
        /// <summary>Final simulated time.</summary>
        [Key(8)] public double SimTime { get; set; }
        /// <summary>Total ticks.</summary>
        [Key(9)] public long TickCount { get; set; }
        /// <summary>Final digest.</summary>
        [Key(10)] public ulong FinalDigest { get; set; }
        /// <summary>Optional fault message.</summary>
        [Key(11)] public string? FaultMessage { get; set; }
        /// <summary>Slot results.</summary>
        [Key(12)] public ValhallaSlotMatchResultDto[] SlotResults { get; set; } = Array.Empty<ValhallaSlotMatchResultDto>();
        /// <summary>CultCache list element identity.</summary>
        [Key(13)] [CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    /// <summary>
    /// MessagePack serialization DTO for <see cref="MatchSlotTelemetryRow"/>.
    /// </summary>
    [MessagePackObject]
    public sealed class ValhallaMatchSlotTelemetryDto
    {
        /// <summary>Fixture index.</summary>
        [Key(0)] public int FixtureIndex { get; set; }
        /// <summary>Scenario identifier.</summary>
        [Key(1)] public string ScenarioId { get; set; } = string.Empty;
        /// <summary>Seed.</summary>
        [Key(2)] public int Seed { get; set; }
        /// <summary>Squad size.</summary>
        [Key(3)] public int SquadSize { get; set; }
        /// <summary>Variant tag.</summary>
        [Key(4)] public string VariantTag { get; set; } = string.Empty;
        /// <summary>Slot id.</summary>
        [Key(5)] public int SlotId { get; set; }
        /// <summary>Bot identifier.</summary>
        [Key(6)] public string BotId { get; set; } = string.Empty;
        /// <summary>Architecture identifier.</summary>
        [Key(7)] public string ArchitectureId { get; set; } = string.Empty;
        /// <summary>Strategy identifier.</summary>
        [Key(8)] public string StrategyId { get; set; } = string.Empty;
        /// <summary>Finish rank.</summary>
        [Key(9)] public int Rank { get; set; }
        /// <summary>Disqualified flag.</summary>
        [Key(10)] public bool Disqualified { get; set; }
        /// <summary>Faulted flag.</summary>
        [Key(11)] public bool Faulted { get; set; }
        /// <summary>Decision calls.</summary>
        [Key(12)] public long DecisionCalls { get; set; }
        /// <summary>Avg CPU ms per tick.</summary>
        [Key(13)] public double AvgCpuMsPerTick { get; set; }
        /// <summary>Max decision ms.</summary>
        [Key(14)] public double MaxDecisionMs { get; set; }
        /// <summary>Pre-match <c>mu</c>.</summary>
        [Key(15)] public double PreMu { get; set; }
        /// <summary>Pre-match <c>sigma</c>.</summary>
        [Key(16)] public double PreSigma { get; set; }
        /// <summary>Post-match <c>mu</c>.</summary>
        [Key(17)] public double PostMu { get; set; }
        /// <summary>Post-match <c>sigma</c>.</summary>
        [Key(18)] public double PostSigma { get; set; }
        /// <summary>Generic numeric metrics.</summary>
        [Key(19)] public Dictionary<string, double> Metrics { get; set; } = new Dictionary<string, double>();
        /// <summary>CultCache list element identity.</summary>
        [Key(20)] [CultElementId] public string ElementId { get; set; } = string.Empty;
    }

    /// <summary>
    /// Persisted CultCache document for a complete <see cref="BenchmarkRunResult"/>.
    /// </summary>
    [CultDocument("valhalla.run", ValhallaSchemaVersions.Run)]
    [MessagePackObject]
    public sealed class ValhallaRunDocument
    {
        /// <summary>Verse identifier.</summary>
        [Key(0)] [CultRole] public string VerseId { get; set; } = string.Empty;
        /// <summary>Run identifier.</summary>
        [Key(1)] [CultRole] public string RunId { get; set; } = string.Empty;
        /// <summary>Verse rules revision.</summary>
        [Key(2)] public int VerseRev { get; set; }
        /// <summary>Engine code revision.</summary>
        [Key(3)] public string CodeRev { get; set; } = string.Empty;
        /// <summary>Catalog revision.</summary>
        [Key(4)] public string CatalogRev { get; set; } = string.Empty;
        /// <summary>Host class.</summary>
        [Key(5)] public string HostClass { get; set; } = string.Empty;
        /// <summary>Suite enum ordinal.</summary>
        [Key(6)] public int Suite { get; set; }
        /// <summary>Mode label.</summary>
        [Key(7)] public string Mode { get; set; } = string.Empty;
        /// <summary>Optional scenario filter.</summary>
        [Key(8)] public string? ScenarioFilter { get; set; }
        /// <summary>Mirror count.</summary>
        [Key(9)] public int Mirrors { get; set; }
        /// <summary>Max sim seconds.</summary>
        [Key(10)] public double MaxSimSeconds { get; set; }
        /// <summary>Thread count.</summary>
        [Key(11)] public int Threads { get; set; }
        /// <summary>Elapsed seconds.</summary>
        [Key(12)] public double ElapsedSec { get; set; }
        /// <summary>Matches per second.</summary>
        [Key(13)] public double MatchesPerSec { get; set; }
        /// <summary>CPU budget ms.</summary>
        [Key(14)] public double CpuBudgetMs { get; set; }
        /// <summary>Strict CPU flag.</summary>
        [Key(15)] public bool StrictCpu { get; set; }
        /// <summary>UTC timestamp.</summary>
        [Key(16)] public string TimestampUtc { get; set; } = string.Empty;
        /// <summary>Warnings.</summary>
        [Key(17)] public string[] Warnings { get; set; } = Array.Empty<string>();
        /// <summary>Leaderboard rows.</summary>
        [Key(18)] public ValhallaLeaderboardEntryDto[] Leaderboard { get; set; } = Array.Empty<ValhallaLeaderboardEntryDto>();
        /// <summary>Fixture results.</summary>
        [Key(19)] public ValhallaFixtureResultDto[] Fixtures { get; set; } = Array.Empty<ValhallaFixtureResultDto>();
        /// <summary>Inline slot telemetry rows.</summary>
        [Key(20)] public ValhallaMatchSlotTelemetryDto[] TelemetryRows { get; set; } = Array.Empty<ValhallaMatchSlotTelemetryDto>();
    }

    /// <summary>
    /// Persisted CultCache document storing serialized <see cref="ValhallaReplayEnvelope"/> bytes.
    /// </summary>
    [CultDocument("valhalla.replay", ValhallaSchemaVersions.Replay)]
    [MessagePackObject]
    public sealed class ValhallaReplayDocument
    {
        /// <summary>Verse identifier.</summary>
        [Key(0)] [CultRole] public string VerseId { get; set; } = string.Empty;
        /// <summary>Run identifier.</summary>
        [Key(1)] [CultRole] public string RunId { get; set; } = string.Empty;
        /// <summary>Fixture index.</summary>
        [Key(2)] public int FixtureIndex { get; set; }
        /// <summary>Serialized <see cref="ValhallaReplayEnvelope.ToBytes"/> payload.</summary>
        [Key(3)] public byte[] EnvelopeBytes { get; set; } = Array.Empty<byte>();
    }

    /// <summary>
    /// Persisted CultCache document for a <see cref="BenchmarkSubmissionReport"/>.
    /// </summary>
    [CultDocument("valhalla.submission", ValhallaSchemaVersions.Submission)]
    [MessagePackObject]
    public sealed class ValhallaSubmissionDocument
    {
        /// <summary>Verse identifier.</summary>
        [Key(0)] [CultRole] public string VerseId { get; set; } = string.Empty;
        /// <summary>Submission identifier.</summary>
        [Key(1)] public string SubmissionId { get; set; } = string.Empty;
        /// <summary>Bot identifier.</summary>
        [Key(2)] [CultRole] public string BotId { get; set; } = string.Empty;
        /// <summary>Architecture identifier.</summary>
        [Key(3)] public string ArchitectureId { get; set; } = string.Empty;
        /// <summary>Strategy identifier.</summary>
        [Key(4)] public string StrategyId { get; set; } = string.Empty;
        /// <summary>Track enum ordinal.</summary>
        [Key(5)] public int Track { get; set; }
        /// <summary>Source kind enum ordinal.</summary>
        [Key(6)] public int SourceKind { get; set; }
        /// <summary>Lowercase SHA-256 hex digest.</summary>
        [Key(7)] public string SourceSha256 { get; set; } = string.Empty;
        /// <summary>Suite enum ordinal.</summary>
        [Key(8)] public int Suite { get; set; }
        /// <summary>UTC timestamp.</summary>
        [Key(9)] public string TimestampUtc { get; set; } = string.Empty;
        /// <summary>Elo rating.</summary>
        [Key(10)] public double Elo { get; set; }
        /// <summary>95% uncertainty.</summary>
        [Key(11)] public double Uncertainty95 { get; set; }
        /// <summary>OpenSkill <c>mu</c>.</summary>
        [Key(12)] public double Mu { get; set; }
        /// <summary>OpenSkill <c>sigma</c>.</summary>
        [Key(13)] public double Sigma { get; set; }
        /// <summary>Conservative score.</summary>
        [Key(14)] public double ConservativeScore { get; set; }
        /// <summary>Rank.</summary>
        [Key(15)] public int Rank { get; set; }
        /// <summary>Total competitors.</summary>
        [Key(16)] public int TotalCompetitors { get; set; }
        /// <summary>Win percentage.</summary>
        [Key(17)] public double WinPct { get; set; }
        /// <summary>Average placement.</summary>
        [Key(18)] public double AvgPlace { get; set; }
        /// <summary>Average CPU ms per tick.</summary>
        [Key(19)] public double AvgCpuMsPerTick { get; set; }
        /// <summary>Max tick ms.</summary>
        [Key(20)] public double MaxTickMs { get; set; }
        /// <summary>Disqualified flag.</summary>
        [Key(21)] public bool Disqualified { get; set; }
        /// <summary>Status label.</summary>
        [Key(22)] public string Status { get; set; } = string.Empty;
        /// <summary>Generic numeric metrics.</summary>
        [Key(23)] public Dictionary<string, double> Metrics { get; set; } = new Dictionary<string, double>();
        /// <summary>Anchor cohort bot identifiers.</summary>
        [Key(24)] public string[] AnchorBots { get; set; } = Array.Empty<string>();
    }
}
