using System.Collections.Generic;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Durable persistence contract for Valhalla leagues, candidates, hypotheses, runs, replays, and submission cards.
    /// Implementations must enforce atomic CAS/batch semantics and scope all records by <c>(VerseId, LeagueId)</c>.
    /// </summary>
    public interface IValhallaStore
    {
        /// <summary>
        /// Create-only seed of an initial champion slot. Returns false if the slot already exists.
        /// </summary>
        bool SeedChampion(ChampionSlot seed);

        /// <summary>
        /// Loads all champions, candidates, and hypotheses for <paramref name="verseId"/> and <paramref name="leagueId"/>.
        /// </summary>
        LeagueRosterState GetRoster(string verseId, string leagueId);

        /// <summary>
        /// Atomically promotes <paramref name="nextChampion"/> and appends <paramref name="hypothesis"/>,
        /// verifying the current incumbent matches <paramref name="expectedIncumbentBotId"/>.
        /// </summary>
        bool TryPromoteChampion(
            string verseId,
            string leagueId,
            string architectureId,
            string strategyId,
            ChampionSlot nextChampion,
            string? expectedIncumbentBotId,
            HypothesisRecord hypothesis);

        /// <summary>
        /// Updates an incumbent champion's rating scores only when its active <c>BotId</c> equals <paramref name="expectedBotId"/>.
        /// </summary>
        bool RefreshIncumbentRating(
            string verseId,
            string leagueId,
            string architectureId,
            string strategyId,
            string expectedBotId,
            double conservativeScore,
            double elo,
            double mu,
            double sigma);

        /// <summary>Persists a candidate bot specification (idempotent when identical; throws if conflicting content exists).</summary>
        void SaveCandidate(BotCandidateSpec candidate);

        /// <summary>Retrieves a candidate bot specification by <paramref name="botId"/>, or null if absent.</summary>
        BotCandidateSpec? GetCandidate(string verseId, string leagueId, string botId);

        /// <summary>Lists all candidates in <paramref name="verseId"/> and <paramref name="leagueId"/>.</summary>
        IReadOnlyList<BotCandidateSpec> ListCandidates(string verseId, string leagueId);

        /// <summary>Appends a hypothesis record (idempotent when identical; throws if conflicting content exists).</summary>
        void AppendHypothesis(HypothesisRecord hypothesis);

        /// <summary>Lists all hypotheses in <paramref name="verseId"/> and <paramref name="leagueId"/>.</summary>
        IReadOnlyList<HypothesisRecord> ListHypotheses(string verseId, string leagueId);

        /// <summary>
        /// Atomically persists a benchmark run summary, its slot telemetry, and any inline fixture replays.
        /// </summary>
        void SaveRun(BenchmarkRunResult result);

        /// <summary>
        /// Retrieves a stored benchmark run by <paramref name="runId"/>, optionally rehydrating inline replays.
        /// </summary>
        BenchmarkRunResult? GetRun(string verseId, string leagueId, string runId, bool includeReplays = false);

        /// <summary>
        /// Lists stored run metadata summaries without deserializing per-fixture telemetry or replay payloads.
        /// </summary>
        IReadOnlyList<BenchmarkRunMetadata> ListRunSummaries(string verseId, string leagueId);

        /// <summary>Persists a single fixture replay envelope.</summary>
        void SaveReplay(string verseId, string leagueId, string runId, int fixtureIndex, ValhallaReplayEnvelope replay);

        /// <summary>Retrieves a single fixture replay envelope, or null if absent.</summary>
        ValhallaReplayEnvelope? GetReplay(string verseId, string leagueId, string runId, int fixtureIndex);

        /// <summary>Lists sorted fixture indices that have stored replays for <paramref name="runId"/>.</summary>
        IReadOnlyList<int> ListReplayFixtures(string verseId, string leagueId, string runId);

        /// <summary>Persists a benchmark submission report (idempotent when identical; throws if conflicting content exists).</summary>
        void SaveSubmission(BenchmarkSubmissionReport report);

        /// <summary>Retrieves a benchmark submission report by <paramref name="submissionId"/>, or null if absent.</summary>
        BenchmarkSubmissionReport? GetSubmission(string verseId, string leagueId, string submissionId);

        /// <summary>Lists all submission reports in <paramref name="verseId"/> and <paramref name="leagueId"/>.</summary>
        IReadOnlyList<BenchmarkSubmissionReport> ListSubmissions(string verseId, string leagueId);

        /// <summary>
        /// Pulls the latest committed state from durable storage so long-lived readers observe cross-instance writes.
        /// </summary>
        void Refresh();
    }
}
