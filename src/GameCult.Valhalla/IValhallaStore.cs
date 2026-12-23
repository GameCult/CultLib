using System.Collections.Generic;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Persistence boundary for Valhalla league rosters, candidates, hypotheses, benchmark runs, replays, and submission reports.
    /// </summary>
    public interface IValhallaStore
    {
        /// <summary>
        /// Saves or replaces a <see cref="ChampionSlot"/> directly in the roster for its verse.
        /// </summary>
        void SaveChampion(ChampionSlot champion);

        /// <summary>
        /// Returns the current <see cref="LeagueRosterState"/> for <paramref name="verseId"/>.
        /// </summary>
        LeagueRosterState GetRoster(string verseId);

        /// <summary>
        /// Atomically evaluates <see cref="PromotionGate.Evaluate"/> against the current durable incumbent
        /// for <paramref name="candidate"/>'s slot and promotes on pass, preserving displaced history.
        /// </summary>
        bool TryPromoteChampion(
            BotCandidateSpec candidate,
            BenchmarkRunResult evalRun,
            BenchmarkSuite suite,
            bool strictCpu,
            out PromotionVerdict verdict,
            double minLift = PromotionGate.DefaultMinConservativeLift,
            int minMatches = PromotionGate.DefaultMinEvalMatches,
            IReadOnlyList<string>? requiredScenarioIds = null,
            double minCompletionRate = PromotionGate.DefaultMinCompletionRate,
            string? evalRunId = null,
            string? nowUtc = null);

        /// <summary>
        /// Persists a candidate specification. Idempotent if the same <see cref="BotCandidateSpec.SourceSha256"/>
        /// already exists; throws if an existing candidate has a different content hash.
        /// </summary>
        void SaveCandidate(BotCandidateSpec candidate);

        /// <summary>
        /// Retrieves a saved candidate by <paramref name="verseId"/> and <paramref name="botId"/>, or null.
        /// </summary>
        BotCandidateSpec? GetCandidate(string verseId, string botId);

        /// <summary>
        /// Lists all candidates saved under <paramref name="verseId"/> ordered by <see cref="BotCandidateSpec.BotId"/>.
        /// </summary>
        IReadOnlyList<BotCandidateSpec> ListCandidates(string verseId);

        /// <summary>
        /// Appends a new <see cref="HypothesisRecord"/>. Throws if <see cref="HypothesisRecord.HypothesisId"/> already exists in the verse.
        /// </summary>
        void AppendHypothesis(HypothesisRecord record);

        /// <summary>
        /// Lists all hypothesis records under <paramref name="verseId"/>.
        /// </summary>
        IReadOnlyList<HypothesisRecord> ListHypotheses(string verseId);

        /// <summary>
        /// Persists a <see cref="BenchmarkRunResult"/> for its verse.
        /// </summary>
        void SaveRun(BenchmarkRunResult run);

        /// <summary>
        /// Retrieves a saved <see cref="BenchmarkRunResult"/> by <paramref name="verseId"/> and <paramref name="runId"/>, or null.
        /// </summary>
        BenchmarkRunResult? GetRun(string verseId, string runId);

        /// <summary>
        /// Lists metadata for all benchmark runs recorded under <paramref name="verseId"/>.
        /// </summary>
        IReadOnlyList<BenchmarkRunMetadata> ListRuns(string verseId);

        /// <summary>
        /// Persists a <see cref="ValhallaReplayEnvelope"/> for (<paramref name="verseId"/>, <paramref name="runId"/>, <paramref name="fixtureIndex"/>).
        /// </summary>
        void SaveReplay(string verseId, string runId, int fixtureIndex, ValhallaReplayEnvelope envelope);

        /// <summary>
        /// Retrieves a persisted <see cref="ValhallaReplayEnvelope"/>, or null if absent.
        /// </summary>
        ValhallaReplayEnvelope? GetReplay(string verseId, string runId, int fixtureIndex);

        /// <summary>
        /// Lists sorted fixture indices with stored replays for (<paramref name="verseId"/>, <paramref name="runId"/>).
        /// </summary>
        IReadOnlyList<int> ListReplayFixtures(string verseId, string runId);

        /// <summary>
        /// Persists a <see cref="BenchmarkSubmissionReport"/>.
        /// </summary>
        void SaveSubmission(BenchmarkSubmissionReport report);

        /// <summary>
        /// Retrieves a saved <see cref="BenchmarkSubmissionReport"/> by <paramref name="verseId"/> and <paramref name="submissionId"/>, or null.
        /// </summary>
        BenchmarkSubmissionReport? GetSubmission(string verseId, string submissionId);

        /// <summary>
        /// Lists all submission reports recorded under <paramref name="verseId"/>.
        /// </summary>
        IReadOnlyList<BenchmarkSubmissionReport> ListSubmissions(string verseId);
    }
}
